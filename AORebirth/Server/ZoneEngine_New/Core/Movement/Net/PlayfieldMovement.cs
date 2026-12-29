namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using LostEden.Protocol.Messages.N3Messages;
    using LostEden.Protocol.Netcode;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    /// <summary>
    /// The movement netcode of one playfield: who on it speaks the movement messages, and the snapshots that tell each of
    /// them where the characters around it are. Everything on the playfield's own thread.
    /// </summary>
    public sealed class PlayfieldMovement
    {
        /// <summary>Snapshots a second: one every other tick.</summary>
        const double SnapshotIntervalMs = 62.5;

        /// <summary>Ticks do not come at exact times: this much early is on time.</summary>
        const double TickSlackMs = 8.0;

        /// <summary>Near characters come with every snapshot, those further away less often: the eye forgives more there.</summary>
        const double NearMeters = 25.0;
        const double MiddleMeters = 60.0;

        /// <summary>A character that came to rest is sent again four times in the first second, then once a second.</summary>
        const int QuickRepeats = 4;
        const int MostRepeats = 7;

        /// <summary>A client that walks an NPC along its path by itself only hears now and then where the server has it.</summary>
        const double PathCheckMs = 1000.0;

        /// <summary>Without news a snapshot still goes out once a second: the client's clock and round-trip time live on it.</summary>
        const double QuietIntervalMs = 1000.0;

        const int MostEntriesPerPacket = (MovementDatagramCodec.MaxPayload - MovementSnapshotMessage.HeaderLength) / SnapshotEntry.MaxLength;

        readonly Playfield _playfield;
        readonly MovementService _service;
        readonly List<Character> _around = new();
        readonly List<(double Priority, SnapshotViewer.Shown Shown, SnapshotEntry Entry)> _due = new();
        // Reused for every snapshot: the session writes a message out before Send returns.
        readonly MovementSnapshotMessage _message = new();
        long _tick;
        double _nextErrorMs;

        internal PlayfieldMovement(Playfield playfield, MovementService service)
        {
            _playfield = playfield;
            _service = service;
        }

        internal double NowMs => _service.NowMs;

        /// <summary>The clock every movement message is stamped with.</summary>
        internal uint ServerTime => _service.ServerTime;

        internal MovementMetrics Metrics => _service.Metrics;

        internal int LagCompensationMs => _service.Settings.LagCompensationMs;

        /// <summary>Someone here draws others from snapshots: where characters were is kept for them.</summary>
        internal bool HasViewers { get; private set; }

        /// <summary>
        /// The mode this playfield runs in now. Without collision geometry the server has no ground to stand a player on,
        /// so the client decides there whatever is configured.
        /// </summary>
        public MovementMode Mode
        {
            get
            {
                MovementMode mode = _service.ModeOf(_playfield.Identity.Instance, _playfield.ResourceId);
                return mode != MovementMode.Legacy && _playfield.WorldAccess.Instance?.Surface == null ? MovementMode.Legacy : mode;
            }
        }

        /// <summary>
        /// The client speaks the movement messages: it is told how movement works here and where its character is to begin.
        /// Said again on the same connection (a respawn rebuilds the client's character) everything starts over.
        /// </summary>
        internal void OnHello(Player player, IZoneSession session, MovementHelloMessage hello)
        {
            bool speaks = hello.Version == MovementNetcode.Version;
            MovementFeatures features = FeaturesFor(hello);
            player.Movement?.End();
            var link = new MovementLink(player, session, this, speaks ? Mode : MovementMode.Legacy,
                speaks ? features : MovementFeatures.None, speaks);
            if (speaks && (hello.Features & MovementFeatures.Datagrams) != 0)
                link.Datagrams = _service.Datagrams?.Open(player, session);
            player.Movement = link;
            HasViewers |= link.DrawsSnapshots;
            session.Send(BuildSetup(link));
            if (link.Mode != MovementMode.Legacy)
                link.SendFirstState();
        }

        MovementFeatures FeaturesFor(MovementHelloMessage hello)
        {
            // A client that walks NPCs by itself checks them against its snapshots: the one needs the other.
            if (!_service.Settings.Snapshots || (hello.Features & MovementFeatures.Snapshots) == 0)
                return MovementFeatures.None;
            return MovementFeatures.Snapshots
                | (_service.Settings.TimedNpcPaths ? hello.Features & MovementFeatures.TimedPaths : MovementFeatures.None);
        }

        internal MovementSetupMessage BuildSetup(MovementLink link)
        {
            var setup = new MovementSetupMessage
            {
                Identity = link.Session.Player?.Identity ?? default,
                Mode = link.Mode,
                Features = link.Features,
                ServerTime = ServerTime
            };
            if (link.Datagrams is { } peer)
            {
                setup.Features |= MovementFeatures.Datagrams;
                setup.DatagramPort = peer.AdvertisedPort;
                setup.ConnectionNumber = peer.ConnectionNumber;
                setup.Key = peer.Key;
            }

            return setup;
        }

        /// <summary>Once a tick, after everything moved and everyone was shown to whom they came near.</summary>
        internal void Tick(List<Player> players)
        {
            _tick++;
            bool viewers = false;
            MovementMode mode = default;
            bool modeKnown = false;
            double now = NowMs;
            foreach (Player player in players)
            {
                if (player.Movement is not { } link || link.Session.State != SessionState.InPlay
                    || !ReferenceEquals(player.Playfield, _playfield))
                    continue;
                if (!modeKnown)
                {
                    mode = Mode;
                    modeKnown = true;
                }

                viewers |= link.DrawsSnapshots;
                try
                {
                    if (link.Speaks)
                        link.SetMode(mode);
                    link.Tick();
                    if (link.Mode != MovementMode.Legacy || link.DrawsSnapshots)
                        SendSnapshot(player, link, now);
                }
                catch (Exception exception)
                {
                    // One connection's trouble is not everyone else's on the playfield.
                    if (now < _nextErrorMs)
                        continue;
                    _nextErrorMs = now + 1000.0;
                    player.Logger.Error(exception, "Movement of character="
                        + player.Identity.Instance.ToString(CultureInfo.InvariantCulture) + " failed.");
                }
            }

            HasViewers = viewers;
        }

        void SendSnapshot(Player player, MovementLink link, double now)
        {
            SnapshotViewer viewer = link.Viewer;
            if (now < viewer.NextMs - TickSlackMs)
                return;
            // Half of the viewers' turns fall between the others', so that a crowd that came at once does not all fall into one tick.
            viewer.NextMs = viewer.NextMs == 0.0 && (player.Identity.Instance & 1) != 0
                ? now + (SnapshotIntervalMs / 2.0)
                : Math.Max(viewer.NextMs + SnapshotIntervalMs, now);

            _due.Clear();
            if (link.DrawsSnapshots || link.ServerMoves)
                CollectDue(player, link, now);
            if (_due.Count == 0 && viewer.Acknowledged == link.Taken && link.Waiting == 0 && now - viewer.SentMs < QuietIntervalMs)
                return;

            int most = (int)((viewer.Allowance(now, _service.Settings.SnapshotKbitPerSecond * 125.0) - MovementSnapshotMessage.HeaderLength)
                / SnapshotEntry.MaxLength);
            most = Math.Max(most, 1);
            if (_due.Count > most)
            {
                // Those that have waited longest for their turn, by their own measure, go first.
                _due.Sort(static (a, b) => b.Priority.CompareTo(a.Priority));
                _due.RemoveRange(most, _due.Count - most);
            }

            int sent = 0;
            do
            {
                int count = Math.Min(_due.Count - sent, MostEntriesPerPacket);
                _message.Identity = player.Identity;
                _message.ServerTime = ServerTime;
                _message.Placement = link.Placement;
                _message.State = link.State;
                _message.CommandTaken = link.Taken;
                _message.CommandsWaiting = (byte)Math.Min(link.Waiting, byte.MaxValue);
                (_message.ClientTime, _message.ClientTimeHeldMs) = link.EchoTime(now);
                _message.Entries.Clear();
                for (int i = sent; i < sent + count; i++)
                {
                    (_, SnapshotViewer.Shown shown, SnapshotEntry entry) = _due[i];
                    shown.Repeats = shown.Sent && Same(shown.Entry, entry) ? shown.Repeats + 1 : 0;
                    shown.Entry = entry;
                    // The turns of far characters, which come less often, are spread the same way from their first on.
                    shown.SentMs = shown.Sent ? now : now - ((entry.Character & 3) * SnapshotIntervalMs);
                    shown.Sent = true;
                    _message.Entries.Add(entry);
                }

                if (link.Datagrams is not { } peer || !peer.IsAlive(now) || !peer.Send(MovementDatagramKind.Snapshot, _message.WritePayload))
                    link.Session.Send(_message);
                int bytes = MovementSnapshotMessage.HeaderLength + (count * SnapshotEntry.MaxLength);
                viewer.Spend(bytes);
                Metrics.Snapshot(count, bytes);
                sent += count;
            }
            while (sent < _due.Count);

            viewer.Acknowledged = link.Taken;
            viewer.SentMs = now;
        }

        void CollectDue(Player player, MovementLink link, double now)
        {
            SnapshotViewer viewer = link.Viewer;
            viewer.BeginRound();
            _around.Clear();
            if (link.DrawsSnapshots)
                _playfield.GetRequiredService<PlayfieldLocality>().CollectVisibleCharacters(player, _around);
            // Whoever the server moves is told where by nothing else, whatever its client draws the others from.
            if (link.ServerMoves)
                _around.Add(player);

            AORebirth.Core.Vector.Vector3 at = player.Position;
            foreach (Character character in _around)
            {
                SnapshotEntry entry = character.Motor.BuildSnapshotEntry(_tick, now);
                entry.Own = ReferenceEquals(character, player);
                SnapshotViewer.Shown shown = viewer.For(entry.Character);
                double interval;
                if (!shown.Sent || shown.Entry.Placement != entry.Placement)
                    interval = 0.0;
                else if (entry.OnPath && shown.Entry.OnPath && link.DrawsTimedPaths)
                    interval = PathCheckMs;
                else if (!Same(shown.Entry, entry))
                {
                    AORebirth.Core.Vector.Vector3 there = character.Position;
                    double dx = there.x - at.x, dz = there.z - at.z;
                    double squared = (dx * dx) + (dz * dz);
                    interval = squared <= NearMeters * NearMeters ? SnapshotIntervalMs
                        : squared <= MiddleMeters * MiddleMeters ? SnapshotIntervalMs * 2.0 : SnapshotIntervalMs * 4.0;
                }
                else if (shown.Repeats >= MostRepeats)
                    continue;
                else
                    interval = shown.Repeats < QuickRepeats ? 250.0 : 1000.0;

                double since = now - shown.SentMs;
                if (interval > 0.0 && since < interval - TickSlackMs)
                    continue;
                _due.Add((interval <= 0.0 ? double.PositiveInfinity : since / interval, shown, entry));
            }
        }

        /// <summary>Nothing of it changed but its age.</summary>
        static bool Same(in SnapshotEntry a, in SnapshotEntry b)
            => a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.Yaw == b.Yaw && a.Pitch == b.Pitch && a.Mode == b.Mode
                && a.Axes == b.Axes && a.Airborne == b.Airborne && a.OnPath == b.OnPath && a.Own == b.Own
                && a.Placement == b.Placement;

        /// <summary>
        /// The NPC set out on a new path, stopped, or changed its speed on the way: the clients that walk NPCs by
        /// themselves get the path as it is from here on.
        /// </summary>
        internal void AnnounceTimedPath(Character character)
        {
            if (!HasViewers || character.IsPlayer || character.Playfield?.GetService<PlayfieldLocality>() is not { } locality)
                return;
            NpcPathMessage? path = null;
            locality.ForEachObserver(character, observer =>
            {
                if (observer.Movement is { DrawsTimedPaths: true } link)
                    link.Session.Send(path ??= character.Motor.BuildTimedPath(ServerTime));
            });
        }

        /// <summary>
        /// <paramref name="source"/> was just spawned on the viewer's client: its next snapshot carries it whole, and an
        /// NPC that is walking is walked from here on.
        /// </summary>
        internal void OnShown(Player viewer, Dynel source)
        {
            if (viewer.Movement is not { DrawsSnapshots: true } link || source is not Character character)
                return;
            link.Viewer.Forget(character.Identity.Instance);
            if (link.DrawsTimedPaths && !character.IsPlayer && character.Motor.HasPath)
                link.Session.Send(character.Motor.BuildTimedPath(ServerTime));
        }

        /// <summary>A move or follow of another character, which a client that draws snapshots has no use for.</summary>
        internal static bool IsDrawnFromSnapshots(Player recipient, LostEden.Protocol.Messages.MessageBody message)
            => message is CharDCMoveMessage or FollowTargetMessage && recipient.Movement is { DrawsSnapshots: true };
    }
}
