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
    /// Keeps a playfield copy (PlayfieldRules.json Copies) to its holder: every <see cref="CheckEvery"/> a copy's tick
    /// puts out, at the rule's exit, each character who has been there <see cref="Grace"/> without the copy being theirs
    /// (<see cref="TeamPlayfieldCopies.HolderFor"/>). That is whoever left or was removed from the team, was moved to
    /// another raid team, whose team broke up, or who logged in there without it. The shared playfield itself is entered
    /// only as copies, so everyone in it is put out. GMs and the dead stay. The grace covers a login, whose team arrives a
    /// moment after the character does.
    /// </summary>
    public static class TeamPlayfieldGuard
    {
        public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

        public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);

        /// <summary>Since when a character has been seen out of place, and when last; a gap restarts the grace.</summary>
        static readonly ConcurrentDictionary<int, (int Playfield, DateTime Since, DateTime LastSeen)> s_out = new();

        static readonly ConcurrentDictionary<int, DateTime> s_nextCheck = new();

        /// <summary>
        /// The playfield's copy rule: a copy's, or the listed playfield's own, or that of a door's shared instance of it
        /// (<see cref="ProxyPlayfieldIds"/>), which is entered only as copies too. False when it has none.
        /// </summary>
        public static bool TryGetRule(Playfield playfield, out PlayfieldCopyRule rule, out bool isCopy)
        {
            isCopy = TeamPlayfieldCopies.TryDecode(playfield.Identity.Instance, out _, out _);
            rule = PlayfieldRuleCatalog.Of(playfield).Copies!;
            return rule != null;
        }

        /// <summary>From the playfield's tick: checks its players at most every <see cref="CheckEvery"/>.</summary>
        public static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc)
            => Tick(playfield, players, nowUtc, Eject);

        /// <summary><see cref="Tick(Playfield, IReadOnlyList{Player}, DateTime)"/> with the put-out step given (tests).</summary>
        internal static void Tick(Playfield playfield, IReadOnlyList<Player> players, DateTime nowUtc,
            Action<Player, PlayfieldCopyRule> eject)
        {
            if (!TryGetRule(playfield, out PlayfieldCopyRule rule, out bool isCopy))
                return;
            int id = playfield.Identity.Instance;
            if (s_nextCheck.TryGetValue(id, out DateTime next) && nowUtc < next)
                return;
            s_nextCheck[id] = nowUtc + CheckEvery;

            TeamService? teams = playfield.GetService<TeamService>();
            for (int i = 0; i < players.Count; i++)
            {
                Player player = players[i];
                int character = player.Identity.Instance;
                if (!ReferenceEquals(player.Playfield, playfield) || player.Session is not { IsTransferring: false }
                    || player.IsGm || player.IsDead || Belongs(player, teams, id, isCopy, rule.Per, nowUtc))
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
                // Still in no team after the grace, in a copy nobody holds (TeamOrCharacter, after a restart): it is theirs.
                if (isCopy && TeamPlayfieldCopies.HolderFor(player, teams, rule.Per) is < 0 and var alone
                    && TeamPlayfieldCopies.TryAdopt(alone, id, nowUtc))
                    continue;
                eject(player, rule);
            }
        }

        /// <summary>
        /// Whether <paramref name="player"/> may stay: in a copy held by who they enter it as. A copy nobody holds here
        /// (built again by a login after a restart) is adopted by the first who belongs and holds no other. Under
        /// <see cref="PlayfieldCopyHolder.TeamOrCharacter"/> a player who came in alone also keeps their copy when they join
        /// a team inside, and one in no team adopts only after the grace: their team may still be on its way.
        /// </summary>
        public static bool Belongs(Player player, TeamService? teams, int playfieldId, bool isCopy, PlayfieldCopyHolder per, DateTime nowUtc)
        {
            if (!isCopy)
                return false;
            int holder = TeamPlayfieldCopies.HolderOf(playfieldId);
            int own = TeamPlayfieldCopies.HolderFor(player, teams, per);
            if (per == PlayfieldCopyHolder.TeamOrCharacter)
            {
                if (holder == TeamPlayfieldCopies.SoloHolder(player.Identity.Instance))
                    return true;
                if (holder == 0 && own < 0)
                    return false;
            }

            return own != 0 && (holder == own || (holder == 0 && TeamPlayfieldCopies.TryAdopt(own, playfieldId, nowUtc)));
        }

        /// <summary>
        /// Whether the copy is <paramref name="player"/>'s now: as <see cref="Belongs"/>, but a copy nobody holds is nobody's.
        /// </summary>
        internal static bool IsHolder(Player player, Playfield copy)
        {
            if (PlayfieldRuleCatalog.Of(copy).Copies is not { } rule
                || TeamPlayfieldCopies.HolderOf(copy.Identity.Instance) is not (not 0 and var holder))
                return false;
            return holder == TeamPlayfieldCopies.HolderFor(player, copy.GetService<TeamService>(), rule.Per)
                || (rule.Per == PlayfieldCopyHolder.TeamOrCharacter && holder == TeamPlayfieldCopies.SoloHolder(player.Identity.Instance));
        }

        static void Eject(Player player, PlayfieldCopyRule rule)
        {
            if (rule.Exit is not { IsValid: true } exit)
                return;
            Utility.LogUtil.Debug(Utility.DebugInfoDetail.Engine, string.Format(CultureInfo.InvariantCulture,
                "Playfield copy {0}: it is not character {1}'s; put out to playfield {2}",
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
