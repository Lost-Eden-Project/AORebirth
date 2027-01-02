namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Threading;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Teams;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The raid a playfield copy is, from its first boss kill on. Its number names it for good: a copy's id goes to the next
    /// team, the raid's does not, and it is stored with the characters' locks.
    /// </summary>
    public sealed class RaidInstance(int id, DateTime lockedUntilUtc)
    {
        long _lockedUntilTicks = lockedUntilUtc.Ticks;

        public int Id { get; } = id;

        public DateTime LockedUntilUtc => new(Volatile.Read(ref _lockedUntilTicks), DateTimeKind.Utc);

        public bool IsLocked(DateTime nowUtc) => LockedUntilUtc > nowUtc;

        /// <summary>Another boss died: the lock starts over. Never shortened. On the copy's tick.</summary>
        internal void Extend(DateTime untilUtc)
        {
            if (untilUtc > LockedUntilUtc)
                Volatile.Write(ref _lockedUntilTicks, untilUtc.Ticks);
        }
    }

    /// <summary>
    /// Raid locks (<see cref="PlayfieldRule.RaidLockHours"/>). A boss (<see cref="NpcFeature.Boss"/>) killed in a private copy
    /// locks everyone in it to that copy's raid for the rule's hours, and every further boss starts the hours over, as retail's
    /// Temple of Three Winds and Subway raids did. Locked characters may come back to their own raid, whose copy stays as they
    /// left it, and are refused by every other copy of the playfield.
    /// <para>
    /// EXPLOIT guard: whoever comes in later is locked too, so nobody waits outside for the kill and then loots; nothing in a
    /// locked raid's copy is looted without its lock (<see cref="MayLoot"/>); a lock is never replaced by another raid's; and a
    /// character locked elsewhere is refused at the door and by a summon, and put out of a copy it got into any other way.
    /// Only those the copy belongs to are locked: whoever logs in where a stranger's raid is now is put out by
    /// <see cref="TeamPlayfieldGuard"/> and owes it nothing. The locks are the characters', stored, and outlive the copy: one
    /// whose copy is gone (a server restart) keeps its characters out until it runs out or staff take it off (.raidlock).
    /// </para>
    /// </summary>
    public static class RaidLockGuard
    {
        /// <summary>How often a player at a door that refuses them, or being put out, is told (and moved) again.</summary>
        internal static readonly TimeSpan NoticeEvery = TimeSpan.FromSeconds(5);

        // ------------------------------------------------------------------ getting a lock

        /// <summary><paramref name="npc"/> was killed (not despawned, not a pet). On its playfield's tick.</summary>
        internal static void OnKilled(NpcCharacter npc)
        {
            if (npc.Playfield is not { } copy || !TeamPlayfieldCopies.IsTeamCopy(copy.Identity.Instance)
                || !npc.HasFeature(NpcFeature.Boss) || PlayfieldRuleCatalog.Of(copy).RaidLockHours is not (> 0 and var hours))
                return;

            DateTime now = DateTime.UtcNow;
            // Whole seconds: the client counts in them, and a zone swap hands the time over in milliseconds.
            DateTime until = now.AddHours(hours);
            until = until.AddTicks(-(until.Ticks % TimeSpan.TicksPerSecond));
            if (copy.Raid is { } raid)
                raid.Extend(until);
            else
                copy.Raid = raid = new RaidInstance(RandomNumberGenerator.GetInt32(1, int.MaxValue), until);

            var here = new List<Player>();
            copy.GetRequiredService<DynelRegistry>().CopyPlayers(here);
            int locked = 0;
            foreach (Player player in here)
                if (Lock(player, copy, raid, now))
                    locked++;
            Utility.LogUtil.Debug(Utility.DebugInfoDetail.Engine, string.Format(CultureInfo.InvariantCulture,
                "Raid {0} in copy {1} of playfield {2}: {3} killed, {4} character(s) locked until {5:u}",
                raid.Id, copy.Identity.Instance, copy.ResourceId, npc.Name, locked, raid.LockedUntilUtc));
        }

        /// <summary>
        /// Whether <paramref name="npc"/> is a boss of a raid that locks: killed, it is gone for good from this copy
        /// (EXPLOIT guard: the copy stays loaded for hours, and a boss that came back in it could be farmed there).
        /// </summary>
        internal static bool DiesOnce(NpcCharacter npc, Playfield copy)
            => !npc.LeftAlive && TeamPlayfieldCopies.IsTeamCopy(copy.Identity.Instance) && npc.HasFeature(NpcFeature.Boss)
                && PlayfieldRuleCatalog.Of(copy).RaidLockHours > 0;

        /// <summary>
        /// Locks the player to the raid, unless they are locked to another one or the copy is not theirs (they are about to
        /// be put out). True when they are newly locked, or for longer.
        /// </summary>
        static bool Lock(Player player, Playfield copy, RaidInstance raid, DateTime now)
        {
            bool had = player.RaidLocks.TryGet(copy.ResourceId, now, out RaidLockRecord held);
            if (had && (held.RaidId != raid.Id || held.ExpiresAtUtcTicks == raid.LockedUntilUtc.Ticks)
                || !TeamPlayfieldGuard.IsHolder(player, copy)
                || !player.RaidLocks.Set(copy.ResourceId, raid.Id, raid.LockedUntilUtc))
                return false;
            copy.GetService<InventoryFlushService>()?.NotifyDirty(player);
            Tell(player, string.Format(CultureInfo.InvariantCulture,
                had ? "Your raid lock on {0} now lasts {1}." : "You now have a raid lock on {0} for {1}.",
                NameOf(copy, copy.ResourceId), TimeText(raid.LockedUntilUtc - now)));
            return true;
        }

        /// <summary>
        /// Whether the player may loot where they stand: everything in a locked raid's copy is for those with its lock (and
        /// staff). Nobody gets to a body in the moments before they are put out.
        /// </summary>
        internal static bool MayLoot(Player player, DateTime nowUtc)
            => player.Playfield is not { Raid: { } raid } copy || !raid.IsLocked(nowUtc) || player.IsGm
                || PlayfieldRuleCatalog.Of(copy).RaidLockHours <= 0
                || player.RaidLocks.TryGet(copy.ResourceId, nowUtc, out RaidLockRecord held) && held.RaidId == raid.Id;

        // ------------------------------------------------------------------ being inside

        /// <summary>From the playfield's tick.</summary>
        public static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc)
            => Tick(playfield, players, nowUtc, static (player, exit) =>
                ItemUseFunctions.TeleportTo(player, exit.Playfield, new Vector3(exit.X, exit.Y, exit.Z)));

        /// <summary>
        /// Everyone whose copy it is gets its raid's lock, and whoever is locked to another raid of this playfield is
        /// put out at the copy's exit. Staff stay, and so do the dead.
        /// </summary>
        internal static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc,
            Action<Player, Configuration.GameplayLocation> eject)
        {
            if (players.Count == 0 || !TeamPlayfieldCopies.IsTeamCopy(playfield.Identity.Instance))
                return;
            PlayfieldRule rule = PlayfieldRuleCatalog.Of(playfield);
            if (rule.RaidLockHours <= 0 || rule.Copies is not { } copies)
                return;

            RaidInstance? raid = playfield.Raid;
            bool isLocked = raid?.IsLocked(nowUtc) == true;
            for (int i = 0; i < players.Count; i++)
            {
                Player player = players[i];
                if (!ReferenceEquals(player.Playfield, playfield))
                    continue;
                if (!player.RaidLocks.TryGet(playfield.ResourceId, nowUtc, out RaidLockRecord held) || held.RaidId == raid?.Id)
                {
                    if (isLocked)
                        Lock(player, playfield, raid!, nowUtc);
                    continue;
                }

                if (player.IsGm || player.IsDead || player.Session is not { IsTransferring: false }
                    || !player.RaidLocks.TryPutOut(nowUtc, NoticeEvery))
                    continue;
                Tell(player, Refusal(playfield, held, nowUtc, "This copy is another raid's."));
                eject(player, copies.Exit);
            }
        }

        // ------------------------------------------------------------------ getting in

        /// <summary>
        /// Whether <paramref name="player"/>, who enters copies of <paramref name="place"/> as <paramref name="holder"/>, may
        /// go in by a door or terminal. <paramref name="copy"/> is the copy of the raid they are locked to, or 0 for whichever
        /// is their holder's. A raid that broke up and formed a new team gets its copy back; a raid that still exists keeps
        /// it. They are told when they may not. On the player's tick.
        /// </summary>
        internal static bool MayEnter(Player player, Playfield source, PlayfieldManager playfields, int place, int holder,
            PlayfieldRule rule, DateTime nowUtc, out int copy)
        {
            copy = 0;
            if (rule.RaidLockHours <= 0 || rule.Copies is not { } copies)
                return true;

            bool IsLoaded(int id) => playfields.TryGet(id, out _);
            int own = TeamPlayfieldCopies.CopyOf(holder, place);
            if (!player.RaidLocks.TryGet(place, nowUtc, out RaidLockRecord held))
            {
                // The raid's time is up and its copy is about to go: what they would find is the old one, its bosses dead.
                if (own == 0 || !playfields.TryGet(own, out Playfield? old) || old.Raid is not { } over || over.IsLocked(nowUtc)
                    || old.GetRequiredService<DynelRegistry>().HasPlayers())
                    return true;
                Refuse(player, nowUtc, "Your last raid in " + NameOf(source, place) + " is closing. Try again in a minute.");
                return false;
            }

            int theirs = FindCopy(playfields, place, held.RaidId);
            if (theirs == 0)
            {
                Refuse(player, nowUtc, Refusal(source, held, nowUtc, "Your raid's copy is gone."));
                return false;
            }

            if (own != theirs)
            {
                int from = TeamPlayfieldCopies.HolderOf(theirs);
                bool free = from == 0 || from == TeamPlayfieldCopies.SoloHolder(player.Identity.Instance)
                    // Another character's own copy (a negative holder) is never free; a team's is once it has no member left.
                    || from > 0 && source.GetService<TeamService>()?.HasHolder(from, copies.Per) != true;
                if (!free || !TeamPlayfieldCopies.TryHandOver(theirs, from, holder, IsLoaded, nowUtc))
                {
                    Refuse(player, nowUtc, Refusal(source, held, nowUtc,
                        free ? "Your team has another copy." : "Your raid's copy belongs to another team now."));
                    return false;
                }
            }

            copy = theirs;
            return true;
        }

        /// <summary>
        /// Why a summon may not take <paramref name="player"/> to <paramref name="destination"/>, for its caster; null when it
        /// may. Not with another raid's lock, and not without this one's: a summon asks nobody, and it would lock them.
        /// </summary>
        internal static string? SummonRefusal(Player player, Playfield destination, DateTime nowUtc)
        {
            if (!TeamPlayfieldCopies.IsTeamCopy(destination.Identity.Instance) || PlayfieldRuleCatalog.Of(destination).RaidLockHours <= 0)
                return null;
            if (player.RaidLocks.TryGet(destination.ResourceId, nowUtc, out RaidLockRecord held))
                return held.RaidId == destination.Raid?.Id ? null
                    : player.Name + " has a raid lock on another copy of " + NameOf(destination, destination.ResourceId) + ".";
            return destination.Raid?.IsLocked(nowUtc) != true ? null
                : player.Name + " has no lock on your raid yet and has to come in through the entrance.";
        }

        /// <summary>The running copy of <paramref name="place"/> that is raid <paramref name="raidId"/>; 0 when none is.</summary>
        static int FindCopy(PlayfieldManager playfields, int place, int raidId)
        {
            for (int slot = 1; slot <= TeamPlayfieldCopies.MaxSlot; slot++)
                if (TeamPlayfieldCopies.TryCreate(place, slot, out int id) && playfields.TryGet(id, out Playfield? copy) && copy.Raid?.Id == raidId)
                    return id;
            return 0;
        }

        // ------------------------------------------------------------------ zone swaps

        const string HandOverKey = "raid|";

        /// <summary>
        /// The raid as a row among the dead spawn points a zone swap hands to the new instance: the copy goes on there with
        /// the same dead bosses, so it stays the raid its characters are locked to, and its holder's.
        /// </summary>
        internal static AORebirth.World.Contracts.V1.SpawnPointState? ToHandOver(Playfield copy)
            => copy.Raid is not { } raid ? null : new AORebirth.World.Contracts.V1.SpawnPointState
            {
                Key = HandOverKey + raid.Id.ToString(CultureInfo.InvariantCulture) + "|"
                    + TeamPlayfieldCopies.HolderOf(copy.Identity.Instance).ToString(CultureInfo.InvariantCulture),
                NextSpawnUnixMs = new DateTimeOffset(raid.LockedUntilUtc).ToUnixTimeMilliseconds()
            };

        /// <summary>Takes the raid out of a handed-over row; false when the row is a spawn point.</summary>
        internal static bool TryTakeHandOver(Playfield copy, AORebirth.World.Contracts.V1.SpawnPointState row)
        {
            if (row.Key == null || !row.Key.StartsWith(HandOverKey, StringComparison.Ordinal)
                || row.Key.Split('|') is not [_, string number, string team]
                || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                || !int.TryParse(team, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int holder))
                return false;
            // Before anyone is at the door: a member who was removed could otherwise take it as nobody's.
            TeamPlayfieldCopies.TryAdopt(holder, copy.Identity.Instance, DateTime.UtcNow);
            copy.Raid ??= new RaidInstance(id, DateTimeOffset.FromUnixTimeMilliseconds(row.NextSpawnUnixMs).UtcDateTime);
            return true;
        }

        // ------------------------------------------------------------------ telling

        /// <summary>
        /// Answers the raid window's Raid Locks button (RaidCmd 6): the client prints the list, naming each playfield and the
        /// raid's number and counting down to Expires on the server clock of the GameTime message (unix seconds). It reads
        /// neither type; no capture has a list with a lock in it to compare them with.
        /// </summary>
        internal static void SendList(Player player, DateTime nowUtc)
            => player.Session?.Send(new RaidMessage
            {
                Identity = player.Identity,
                Command = RaidMessage.LocksCommand,
                Locks = player.RaidLocks.Active(nowUtc).Select(held => new RaidLock
                {
                    Unknown1 = (int)IdentityType.Playfield,
                    Id = held.PlayfieldId,
                    Unknown2 = (int)IdentityType.Playfield,
                    Value = (uint)held.RaidId,
                    Expires = GameClock.UnixSeconds(new DateTime(held.ExpiresAtUtcTicks, DateTimeKind.Utc))
                }).ToArray()
            });

        static string Refusal(Playfield at, RaidLockRecord held, DateTime now, string why)
            => string.Format(CultureInfo.InvariantCulture, "You have a raid lock on {0} for another {1}. {2}",
                NameOf(at, held.PlayfieldId), TimeText(new DateTime(held.ExpiresAtUtcTicks, DateTimeKind.Utc) - now), why);

        static void Refuse(Player player, DateTime now, string text)
        {
            if (player.RaidLocks.TryNotice(now, NoticeEvery))
                Tell(player, text);
        }

        static void Tell(Player player, string text)
            => player.Session?.Send(new ChatTextMessage { Identity = player.Identity, Text = text, Unknown1 = 0, Unknown2 = 0 });

        internal static string NameOf(Playfield at, int playfieldId)
            => at.GetService<IGameData>()?.GetPlayfieldMetaData(playfieldId)?.PlayfieldName is { Length: > 0 } name
                ? name : "playfield " + playfieldId.ToString(CultureInfo.InvariantCulture);

        /// <summary>"3h 59m", "12m", "40s"; rounded up, so a lock just set reads its full length.</summary>
        internal static string TimeText(TimeSpan left)
        {
            if (left <= TimeSpan.FromMinutes(1))
                return Math.Max(1, (int)Math.Ceiling(left.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + "s";
            int minutes = (int)Math.Ceiling(left.TotalMinutes);
            string rest = (minutes % 60).ToString(CultureInfo.InvariantCulture) + "m";
            return minutes < 60 ? rest : (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h" + (minutes % 60 == 0 ? "" : " " + rest);
        }
    }
}
