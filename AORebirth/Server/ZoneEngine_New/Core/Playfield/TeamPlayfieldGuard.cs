namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Teams;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Keeps a team playfield (TeamPlayfields.json) to its team: every <see cref="CheckEvery"/> a copy's tick
    /// puts out, at the rule's exit, each character who has been there <see cref="Grace"/> without being in the copy's
    /// team. That is whoever left or was removed from the team, whose team broke up, or who logged in there
    /// without it. The shared playfield itself is entered only as copies, so everyone in it is put out. GMs and the dead
    /// stay. The grace covers a login, whose team arrives a moment after the character does.
    /// </summary>
    public static class TeamPlayfieldGuard
    {
        public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

        public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);

        /// <summary>Since when a character has been seen out of place, and when last; a gap restarts the grace.</summary>
        static readonly ConcurrentDictionary<int, (int Playfield, DateTime Since, DateTime LastSeen)> s_out = new();

        static readonly ConcurrentDictionary<int, DateTime> s_nextCheck = new();

        /// <summary>The playfield's TeamPlayfields.json rule: a copy's, or the listed playfield's own.</summary>
        public static bool TryGetRule(Playfield playfield, out TeamPlayfieldRule rule, out bool isCopy)
        {
            rule = null!;
            int id = playfield.Identity.Instance;
            isCopy = TeamPlayfieldCopies.TryDecode(id, out int resource, out _);
            // Not a copy: the listed playfield itself, or a door's shared instance of it (ProxyPlayfieldIds), which is
            // entered only as copies too.
            if (!isCopy)
                resource = playfield.ResourceId;
            return playfield.GetService<TeamPlayfieldCatalog>() is { Count: > 0 } rules && rules.TryGet(resource, out rule);
        }

        /// <summary>From the playfield's tick: checks its players at most every <see cref="CheckEvery"/>.</summary>
        public static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc)
            => Tick(playfield, players, nowUtc, Eject);

        /// <summary><see cref="Tick(Playfield, IReadOnlyList{Player}, DateTime)"/> with the put-out step given (tests).</summary>
        internal static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc,
            Action<Player, TeamPlayfieldRule> eject)
        {
            int id = playfield.Identity.Instance;
            if (!TeamPlayfieldCopies.IsTeamCopy(id) && playfield.GetService<TeamPlayfieldCatalog>() is not { Count: > 0 })
                return;
            if (!TryGetRule(playfield, out TeamPlayfieldRule rule, out bool isCopy))
                return;
            if (s_nextCheck.TryGetValue(id, out DateTime next) && nowUtc < next)
                return;
            s_nextCheck[id] = nowUtc + CheckEvery;

            TeamService? teams = playfield.GetService<TeamService>();
            for (int i = 0; i < players.Count; i++)
            {
                Player player = players[i];
                int character = player.Identity.Instance;
                if (!ReferenceEquals(player.Playfield, playfield) || player.Session is not { IsTransferring: false }
                    || player.IsGm || player.IsDead || Belongs(player, teams, id, isCopy, rule.Solo, nowUtc))
                {
                    s_out.TryRemove(character, out _);
                    continue;
                }

                (int Playfield, DateTime Since, DateTime LastSeen) seen = s_out.TryGetValue(character, out var known)
                    && known.Playfield == id && nowUtc - known.LastSeen <= CheckEvery + CheckEvery + CheckEvery
                        ? (id, known.Since, nowUtc)
                        : (id, nowUtc, nowUtc);
                if (nowUtc - seen.Since < Grace)
                {
                    s_out[character] = seen;
                    continue;
                }

                s_out.TryRemove(character, out _);
                eject(player, rule);
            }
        }

        /// <summary>
        /// Whether <paramref name="player"/> may stay: in a copy, as a member of the team holding it. A copy nobody holds
        /// here (built again by a login after a restart) is adopted by the first member's team that holds no other.
        /// </summary>
        public static bool Belongs(Player player, TeamService? teams, int playfieldId, bool isCopy, DateTime nowUtc)
            => Belongs(player, teams, playfieldId, isCopy, solo: false, nowUtc);

        /// <summary>
        /// <see cref="Belongs(Player, TeamService?, int, bool, DateTime)"/>; in a solo copy (<paramref name="solo"/>) only
        /// the character holding it belongs, and a copy nobody holds is adopted by the first character holding no other.
        /// </summary>
        public static bool Belongs(Player player, TeamService? teams, int playfieldId, bool isCopy, bool solo, DateTime nowUtc)
        {
            if (!isCopy)
                return false;
            int teamId;
            if (solo)
                teamId = TeamPlayfieldCopies.SoloHolder(player.Identity.Instance);
            else if (teams == null || !teams.TryGetTeamId(player, out teamId, out _))
                return false;
            int holder = TeamPlayfieldCopies.HolderOf(playfieldId);
            return holder == teamId || (holder == 0 && TeamPlayfieldCopies.TryAdopt(teamId, playfieldId, nowUtc));
        }

        static void Eject(Player player, TeamPlayfieldRule rule)
        {
            if (rule.Exit is not { IsValid: true } exit)
                return;
            Utility.LogUtil.Debug(Utility.DebugInfoDetail.Engine, string.Format(CultureInfo.InvariantCulture,
                "Team playfield {0}: character {1} is not in its team; put out to playfield {2}",
                player.Playfield?.Identity.Instance ?? 0, player.Identity.Instance, exit.Playfield));
            ItemUseFunctions.TeleportTo(player, exit.Playfield, new Vector3(exit.X, exit.Y, exit.Z));
        }

        /// <summary>Tests: forgets every check time and grace.</summary>
        internal static void Reset()
        {
            s_out.Clear();
            s_nextCheck.Clear();
        }
    }
}
