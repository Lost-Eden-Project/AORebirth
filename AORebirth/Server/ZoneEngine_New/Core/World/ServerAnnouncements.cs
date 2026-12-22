namespace ZoneEngine_New.Core.World
{
    using System;

    using AORebirth.World.Contracts.V1;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// Chat lines to every player online, on this zone instance and, through World, on the others: what the Announcement
    /// function (53244) on a world boss's nano says ("Father Time is no longer immortal.").
    /// </summary>
    public sealed class ServerAnnouncements
    {
        const string AnnounceCommand = "world.announce";

        /// <summary>
        /// The same line is not said again within this time: a boss spawns anew each time its empty playfield loads again, so
        /// one player going in and out could otherwise repeat its line to everyone.
        /// </summary>
        internal static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(15);

        readonly System.Threading.Lock _sync = new();
        readonly System.Collections.Generic.Dictionary<string, DateTime> _saidUtc = new(StringComparer.Ordinal);

        readonly Lazy<PlayfieldManager> _playfields;
        readonly WorldCommands? _commands;
        readonly IZoneLogger _logger;

        public ServerAnnouncements(Lazy<PlayfieldManager> playfields, IZoneLogger logger, WorldCommands? commands = null)
        {
            _playfields = playfields ?? throw new ArgumentNullException(nameof(playfields));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _commands = commands;
            _commands?.Register(AnnounceCommand, OnAnnounceElsewhere);
        }

        public void Announce(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            if (!MaySay(text, DateTime.UtcNow))
                return;
            _logger.Info("Announcement: " + text);
            AnnounceHere(text);
            _ = _commands?.BroadcastAsync(AnnounceCommand, text);
        }

        internal bool MaySay(string text, DateTime nowUtc)
        {
            lock (_sync)
            {
                if (_saidUtc.TryGetValue(text, out DateTime last) && nowUtc - last < RepeatAfter)
                    return false;
                _saidUtc[text] = nowUtc;
                return true;
            }
        }

        void OnAnnounceElsewhere(InstanceCommand command)
        {
            if (command.Arguments.Count > 0)
                AnnounceHere(command.Arguments[0]);
        }

        void AnnounceHere(string text)
        {
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (player.Session == null || player.Playfield is not { } playfield)
                    continue;

                playfield.DispatchPlayerProjection(player, () => player.Session?.Send(new ChatTextMessage
                {
                    Identity = player.Identity,
                    Text = text,
                    Unknown1 = 0,
                    Unknown2 = 0
                }));
            }
        }
    }
}
