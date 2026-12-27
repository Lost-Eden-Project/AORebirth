namespace ZoneEngine_New.Core.Factions
{
    using System;
    using System.Collections.Generic;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;

    /// <summary>
    /// Shadowlands kill faction (Gameplay.json factions), as retail's sided-mob info packets and recorded kills show it.
    /// A monster carries a negative value on each faction it belongs to and the same amount, positive, on each opposing
    /// faction (Guardian of Shadow positive only). A kill raises every standing the monster carries positive toward that
    /// value and lowers every standing it carries negative: two up and two down on a two-faction monster.
    /// </summary>
    public static class KillFaction
    {
        /// <summary>
        /// <paramref name="victim"/>'s value for faction <paramref name="stat"/>: positive for a standing its kill raises
        /// (the most it raises it to), negative for a faction it belongs to, 0 for neither or unset.
        /// </summary>
        public static int MobValue(Character victim, int stat)
        {
            int value = victim.Stats.GetOrZero((CharacterStat)stat);
            return StatCollection.IsUnset(value) ? 0 : value;
        }

        /// <summary><paramref name="victim"/> carries any of the <see cref="GameplayFactions.Stats"/>: its kill moves a standing.</summary>
        public static bool IsSided(GameplayFactions rules, Character victim)
        {
            IReadOnlyList<int> stats = rules.Stats;
            for (int i = 0; i < stats.Count; i++)
            {
                if (MobValue(victim, stats[i]) != 0)
                    return true;
            }

            return false;
        }

        /// <summary><paramref name="monster"/> belongs to a faction: it carries one of the <see cref="GameplayFactions.Stats"/> negative.</summary>
        public static bool BelongsToFaction(GameplayFactions rules, Character monster)
        {
            IReadOnlyList<int> stats = rules.Stats;
            for (int i = 0; i < stats.Count; i++)
            {
                if (MobValue(monster, stats[i]) < 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Points one kill adds to <paramref name="standing"/> toward <paramref name="mobValue"/>: the distance divided by
        /// <see cref="GameplayFactions.GainDistanceDivisor"/> (rounded down), but no more than
        /// <see cref="GameplayFactions.GainStandingPercent"/> of the standing's size or <see cref="GameplayFactions.MinGain"/>,
        /// whichever is more, so a deep dislike is worked off as fast as a standing that high is built; never past <see cref="GameplayFactions.MaxStanding"/>. Repeated kills stop at
        /// value - (divisor - 1), where the distance divides to 0.
        /// NOTE: no retail kill from below 0 is recorded (lowest is 5); reading the size there mirrors <see cref="Loss"/>.
        /// </summary>
        public static int Gain(GameplayFactions rules, int mobValue, int standing)
        {
            long distance = (long)mobValue - standing;
            if (mobValue <= 0 || distance <= 0)
                return 0;

            long byDistance = distance / rules.GainDistanceDivisor;
            long byStanding = Math.Max(rules.MinGain, (long)Math.Floor(Math.Abs((long)standing) * rules.GainStandingPercent / 100));
            long gain = Math.Min(byDistance, byStanding);
            gain = Math.Min(gain, (long)rules.MaxStanding - standing);
            return gain <= 0 ? 0 : (int)gain;
        }

        /// <summary>
        /// Points one kill takes from <paramref name="standing"/> with a faction the monster belongs to:
        /// <see cref="GameplayFactions.LossStandingPercent"/> of the standing's size (rounded down), at least
        /// <see cref="GameplayFactions.MinLoss"/>; never below <see cref="GameplayFactions.MinStanding"/>, and a standing
        /// already under it (set by hand) is not raised.
        /// </summary>
        public static int Loss(GameplayFactions rules, int standing)
        {
            long size = Math.Abs((long)standing);
            long loss = Math.Max(rules.MinLoss, (long)Math.Floor(size * rules.LossStandingPercent / 100));
            loss = Math.Min(loss, (long)standing - rules.MinStanding);
            return loss <= 0 ? 0 : (int)loss;
        }

        /// <summary>
        /// Percent (0-100) of a Shadowlands kill's Shadow Knowledge <paramref name="recipient"/> earns: the recipient's
        /// standing with their own side's faction (<see cref="GameplayFactions.ShadowKnowledgeStandings"/>: Clan The
        /// Redeemed, Omni The Unredeemed, Neutral Guardian of Shadow), whatever the monster's faction, linear from 0 at no
        /// standing to 100 at <see cref="GameplayFactions.MaxStanding"/>. <paramref name="factionStat"/> is that standing's
        /// stat, 0 (and all of the SK) for a side with none.
        /// NOTE: the linear curve is a stand-in until live's faction scale is known.
        /// </summary>
        public static int ShadowKnowledgePercent(GameplayFactions rules, Character recipient, out int factionStat)
        {
            factionStat = rules.ShadowKnowledgeStandings.ForSide(recipient.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base));
            if (factionStat == 0 || rules.MaxStanding <= 0)
                return 100;

            long standing = Math.Max(0, recipient.Stats.GetOrZero((CharacterStat)factionStat, StatDetail.Base));
            return (int)Math.Clamp(standing * 100 / rules.MaxStanding, 0, 100);
        }

        /// <summary>
        /// <paramref name="monster"/> attacks <paramref name="player"/> on sight for faction: the player's standing with a
        /// faction the monster belongs to is at or below <see cref="GameplayFactions.HostileAt"/> ("Disliked by" and worse on
        /// the client's scale). False for a monster that belongs to no faction.
        /// </summary>
        public static bool IsHostileTo(GameplayFactions rules, Character monster, Character player)
        {
            IReadOnlyList<int> stats = rules.Stats;
            for (int i = 0; i < stats.Count; i++)
            {
                if (MobValue(monster, stats[i]) < 0
                    && player.Stats.GetOrZero((CharacterStat)stats[i], StatDetail.Base) <= rules.HostileAt)
                    return true;
            }

            return false;
        }

        /// <summary>Index of the highest rank whose Min is at or below <paramref name="standing"/>; -1 below them all.</summary>
        public static int RankIndex(IReadOnlyList<GameplayFactionRank> ranks, int standing)
        {
            int index = -1;
            for (int i = 0; i < ranks.Count && ranks[i].Min <= standing; i++)
                index = i;
            return index;
        }

        /// <summary>
        /// Applies one kill of <paramref name="victim"/> to <paramref name="player"/>: every standing the monster carries
        /// positive gains (<see cref="Gain"/>), then every one it carries negative loses (<see cref="Loss"/>), each with
        /// its client line and any rank change.
        /// </summary>
        public static void Apply(Player player, GameplayFactions rules, Character victim)
        {
            IReadOnlyList<int> stats = rules.Stats;
            for (int i = 0; i < stats.Count; i++)
            {
                int value = MobValue(victim, stats[i]);
                if (value > 0)
                    Move(player, rules, stats[i], Gain(rules, value, Standing(player, stats[i])));
            }

            for (int i = 0; i < stats.Count; i++)
            {
                if (MobValue(victim, stats[i]) < 0)
                    Move(player, rules, stats[i], -Loss(rules, Standing(player, stats[i])));
            }
        }

        static int Standing(Player player, int stat)
        {
            int standing = player.Stats.GetOrZero((CharacterStat)stat, StatDetail.Base);
            return StatCollection.IsUnset(standing) ? 0 : standing;
        }

        static void Move(Player player, GameplayFactions rules, int stat, int change)
        {
            if (change == 0)
                return;

            // Standings go to the player's own client only, not to everyone nearby (no dirty flag, so no broadcast);
            // saving follows the base change.
            int before = Standing(player, stat);
            int after = before + change;
            player.Stats.Set((CharacterStat)stat, after, StatDetail.Base);
            player.SendOwnStat((CharacterStat)stat, after);

            ClientFeedback.SendFormattedInCategory(player, ClientFeedback.FactionCategoryId,
                change > 0 ? ClientFeedback.FactionGained : ClientFeedback.FactionLost, FactionName(stat), Math.Abs(change));
            TellRankChange(player, rules.Ranks, stat, before, after);
        }

        static ClientFeedback.TextReference FactionName(int stat) => new(ClientFeedback.FactionNameCategoryId, stat);

        static void TellRankChange(Player player, IReadOnlyList<GameplayFactionRank> ranks, int stat, int before, int after)
        {
            int from = RankIndex(ranks, before);
            int to = RankIndex(ranks, after);
            if (to == from || to < 0)
                return;

            bool raised = to > from;
            ClientFeedback.SendFormattedInCategory(player, ClientFeedback.FactionCategoryId,
                raised ? ClientFeedback.FactionRankRaised : ClientFeedback.FactionRankLowered,
                FactionName(stat), raised ? ranks[to].Raised : ranks[to].Lowered);
        }
    }
}
