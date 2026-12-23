namespace ZoneEngine_New.Core.Helpers
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using LostEden.Protocol.GameData;

    public enum AwardCredit
    {
        Shared,
        Full
    }

    /// <summary>
    /// Fight-scoped player HP-removed ledger. Today one player is one bucket;
    /// a later team id can group records without changing death or loot stamping.
    /// </summary>
    public sealed class KillRewardResolver
    {
        public const int MinimumContributionPercent = 20;

        /// <summary>
        /// When NPCs (a guard) dealt this share of all damage or more, nobody earns anything from the kill: no XP and
        /// no loot. Below it, XP is reduced by the NPCs' share (<see cref="DivideByGroup"/>).
        /// </summary>
        public const int NpcForfeitPercent = 50;

        readonly Dictionary<int, int> _damage = new();
        readonly Dictionary<int, Identity> _identities = new();
        readonly Dictionary<int, int> _firstCreditOrder = new();
        // Damagers that are NPCs (a guard, an NPC that hates this one): their damage counts in the total, so the
        // players' share is what they really did, but it never earns anyone anything.
        readonly HashSet<int> _npcDamagers = new();
        // Each player's team (0: none), its members and their own level at their latest hit: who left or logged out is judged by what they were.
        readonly Dictionary<int, (long Team, IReadOnlyList<int> Members, int Level)> _standing = new();
        int _nextOrder;

        /// <summary>Damage a player (or a player's pet, credited to its owner) did.</summary>
        public void Record(Identity identity, int hpRemoved) => Record(identity, hpRemoved, isPlayer: true);

        public void Record(Identity identity, int hpRemoved, bool isPlayer)
        {
            int instance = identity.Instance;
            if (instance == 0 || hpRemoved <= 0)
                return;

            if (!_damage.TryGetValue(instance, out int current))
            {
                _identities[instance] = identity;
                _firstCreditOrder[instance] = _nextOrder++;
                _damage[instance] = hpRemoved;
                if (!isPlayer)
                    _npcDamagers.Add(instance);
                return;
            }

            _damage[instance] = current + hpRemoved;
        }

        public void Clear()
        {
            _damage.Clear();
            _identities.Clear();
            _firstCreditOrder.Clear();
            _npcDamagers.Clear();
            _standing.Clear();
            _nextOrder = 0;
        }

        public void RecordStanding(int instance, long team, IReadOnlyList<int> members, int level)
            => _standing[instance] = (team, members, level);

        /// <summary>The player's team key, its members and their own level at their latest hit; none when never recorded.</summary>
        public (long Team, IReadOnlyList<int> Members, int Level) StandingOf(int instance)
            => _standing.TryGetValue(instance, out var standing) ? standing : (0, [], 0);

        /// <summary>Whether these players together dealt <see cref="MinimumContributionPercent"/> or more of all damage.</summary>
        public bool IsMajorPart(IEnumerable<int> instances)
        {
            long total = 0;
            foreach (int damage in _damage.Values)
                total += damage;
            long part = 0;
            foreach (int instance in instances)
                part += _damage.GetValueOrDefault(instance);
            return part > 0 && part * 100L >= total * MinimumContributionPercent;
        }

        bool IsPlayerDamager(int instance) => !_npcDamagers.Contains(instance);

        /// <summary>
        /// False when NPCs dealt <see cref="NpcForfeitPercent"/> or more of all damage (pets count as their player
        /// owners, not as NPCs). A death with no NPC damage always passes.
        /// </summary>
        bool PlayersCarriedNpcAssistedKill()
        {
            if (_npcDamagers.Count == 0)
                return true;

            long total = 0;
            long npcTotal = 0;
            foreach (KeyValuePair<int, int> pair in _damage)
            {
                total += pair.Value;
                if (!IsPlayerDamager(pair.Key))
                    npcTotal += pair.Value;
            }

            return total <= 0 || npcTotal * 100L < total * NpcForfeitPercent;
        }

        public bool TryGetLootWinner(out Identity identity)
        {
            identity = Identity.None;
            int bestDamage = 0;
            int bestOrder = int.MaxValue;
            int winner = 0;

            foreach (KeyValuePair<int, int> pair in _damage)
            {
                int order = _firstCreditOrder[pair.Key];
                if (pair.Value < bestDamage)
                    continue;
                if (pair.Value == bestDamage && order >= bestOrder)
                    continue;

                bestDamage = pair.Value;
                bestOrder = order;
                winner = pair.Key;
            }

            // An NPC that did the most damage holds no loot rights, and nobody else gets them either.
            if (winner == 0 || !IsPlayerDamager(winner))
                return false;

            identity = _identities[winner];
            return true;
        }

        /// <summary>
        /// False when NPCs did the killing: NPCs dealt <see cref="NpcForfeitPercent"/> or more of all damage, or no
        /// player (a pet counts as its owner) reached
        /// <see cref="MinimumContributionPercent"/> of all damage, the same bar as "you did not do enough damage" for
        /// experience. The corpse then carries no rolled loot and no credits. A death with no NPC damage, or with no
        /// recorded damage at all, keeps its spoils.
        /// </summary>
        public bool PlayersEarnedSpoils()
        {
            if (_npcDamagers.Count == 0)
                return true;
            if (!PlayersCarriedNpcAssistedKill())
                return false;

            long total = 0;
            foreach (int damage in _damage.Values)
                total += damage;
            if (total <= 0)
                return true;

            foreach (KeyValuePair<int, int> pair in _damage)
            {
                if (IsPlayerDamager(pair.Key) && pair.Value * 100L >= total * MinimumContributionPercent)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The players with kill credit, out of those <paramref name="isPresent"/> accepts (alive and on the playfield at
        /// the kill): each with <see cref="MinimumContributionPercent"/> of all damage, or, when no present player reached
        /// it, the present player(s) with the most. A qualifier who died or left before the kill does not take the credit
        /// with them: the living players who fought it still get it.
        /// </summary>
        public List<int> GetQualifyingPlayerInstances(Func<int, bool> isPresent)
        {
            ArgumentNullException.ThrowIfNull(isPresent);

            var qualifiers = new List<int>();
            if (_damage.Count == 0)
                return qualifiers;

            long total = 0;
            foreach (int damage in _damage.Values)
                total += damage;

            if (total <= 0)
                return qualifiers;

            // A guard that did most of the work leaves nobody with kill credit: no XP, alien XP, title or kill quest.
            if (!PlayersCarriedNpcAssistedKill())
                return qualifiers;

            var present = new List<KeyValuePair<int, int>>(_damage.Count);
            foreach (KeyValuePair<int, int> pair in _damage)
            {
                if (IsPlayerDamager(pair.Key) && isPresent(pair.Key))
                    present.Add(pair);
            }

            for (int i = 0; i < present.Count; i++)
            {
                if (present[i].Value * 100L >= total * MinimumContributionPercent)
                    qualifiers.Add(present[i].Key);
            }

            if (qualifiers.Count > 0)
                return qualifiers;

            int max = 0;
            for (int i = 0; i < present.Count; i++)
                max = Math.Max(max, present[i].Value);

            if (max == 0)
                return qualifiers;
            for (int i = 0; i < present.Count; i++)
            {
                if (present[i].Value == max)
                    qualifiers.Add(present[i].Key);
            }

            return qualifiers;
        }

        public bool TryGetIdentity(int playerInstance, out Identity identity)
            => _identities.TryGetValue(playerInstance, out identity);

        /// <summary>Every player with recorded damage.</summary>
        public List<int> GetDamagerInstances()
        {
            var players = new List<int>(_damage.Count);
            foreach (int instance in _damage.Keys)
                if (IsPlayerDamager(instance))
                    players.Add(instance);
            return players;
        }

        /// <summary>
        /// Splits <paramref name="pool"/> between award groups: a team pools its members' damage, a player outside a team
        /// is a group of one (<paramref name="groupOf"/> gives the key). A group needs <see cref="MinimumContributionPercent"/>
        /// of all damage dealt; with no group over it, the highest group takes the pool. Each group is named by its highest
        /// present damager; the caller splits a group's amount between its members, so a teammate's own damage does not
        /// change their cut.
        /// <para>
        /// EXPLOIT guard: a damager who is not in <paramref name="present"/> (left, died) still counts, and a group with
        /// nobody present keeps its share unpaid. A strong helper outside the team who stepped away before the kill gave the
        /// one they helped the whole pool; now it is worth what it would have been had they stayed. When that pays nobody
        /// present, because an absent group did nearly everything, the highest present group gets the part it did itself.
        /// </para>
        /// </summary>
        public List<GroupShare> DivideByGroup(int pool, IReadOnlyList<int> present, Func<int, long> groupOf)
        {
            ArgumentNullException.ThrowIfNull(present);
            ArgumentNullException.ThrowIfNull(groupOf);

            var shares = new List<GroupShare>();
            if (pool <= 0 || present.Count == 0)
                return shares;

            long total = 0;
            long playerTotal = 0;
            foreach (KeyValuePair<int, int> pair in _damage)
            {
                total += pair.Value;
                if (IsPlayerDamager(pair.Key))
                    playerTotal += pair.Value;
            }
            if (total <= 0 || playerTotal <= 0 || !PlayersCarriedNpcAssistedKill())
                return shares;

            // Players earn only for the part of the kill they did: NPC damage (a guard finishing what a player tagged)
            // takes its share of the pool with it.
            pool = (int)(pool * playerTotal / total);
            if (pool <= 0)
                return shares;

            // Group key -> pooled damage and its highest damager (ties to the earliest).
            var groups = new Dictionary<long, (long Damage, int Lead, int LeadDamage, int LeadOrder)>();
            // Nobody present: no lead (0).
            var here = new HashSet<int>(present);
            foreach ((int instance, int damage) in _damage)
            {
                if (damage <= 0 || !IsPlayerDamager(instance))
                    continue;

                int order = _firstCreditOrder.TryGetValue(instance, out int recorded) ? recorded : int.MaxValue;
                long key = groupOf(instance);
                bool isHere = here.Contains(instance);
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = isHere ? (damage, instance, damage, order) : (damage, 0, 0, int.MaxValue);
                    continue;
                }
                if (!isHere)
                {
                    groups[key] = group with { Damage = group.Damage + damage };
                    continue;
                }

                bool leads = damage > group.LeadDamage || (damage == group.LeadDamage && order < group.LeadOrder);
                groups[key] = leads
                    ? (group.Damage + damage, instance, damage, order)
                    : (group.Damage + damage, group.Lead, group.LeadDamage, group.LeadOrder);
            }

            if (groups.Count == 0)
                return shares;

            long highestKey = 0;
            long highestDamage = -1;
            foreach (KeyValuePair<long, (long Damage, int Lead, int LeadDamage, int LeadOrder)> pair in groups)
            {
                if (pair.Value.Damage > highestDamage)
                {
                    highestDamage = pair.Value.Damage;
                    highestKey = pair.Key;
                }
            }

            var qualifying = new List<long>();
            long qualifyingDamage = 0;
            foreach (KeyValuePair<long, (long Damage, int Lead, int LeadDamage, int LeadOrder)> pair in groups)
            {
                if (pair.Value.Damage * 100 < total * MinimumContributionPercent)
                    continue;
                qualifying.Add(pair.Key);
                qualifyingDamage += pair.Value.Damage;
            }

            if (qualifying.Count == 0)
            {
                qualifying.Add(highestKey);
                qualifyingDamage = highestDamage;
            }

            int assigned = 0;
            int highestIndex = -1;
            for (int i = 0; i < qualifying.Count; i++)
            {
                var group = groups[qualifying[i]];
                int amount = (int)(pool * group.Damage / qualifyingDamage);
                assigned += amount;
                if (group.Lead == 0)
                    continue;
                if (qualifying[i] == highestKey)
                    highestIndex = shares.Count;
                shares.Add(new GroupShare(group.Lead, amount));
            }

            if (shares.Count == 0)
            {
                var best = groups.Values.Where(group => group.Lead != 0).MaxBy(group => group.Damage);
                if (best.Lead != 0 && (int)(pool * best.Damage / playerTotal) is > 0 and int own)
                    shares.Add(new GroupShare(best.Lead, own));
                return shares;
            }

            // What rounding left over.
            int leftover = pool - assigned;
            if (leftover > 0)
            {
                int index = highestIndex >= 0 ? highestIndex : 0;
                shares[index] = new GroupShare(shares[index].LeadInstance, shares[index].Amount + leftover);
            }

            return shares;
        }

        public List<AwardShare> Divide(int pool, IReadOnlyList<int> recipients, AwardCredit credit)
        {
            if (credit == AwardCredit.Full)
                return FullAward(pool, recipients);

            return SplitAward(pool, recipients);
        }

        public List<AwardShare> SplitAward(int pool, IReadOnlyList<int> recipients)
        {
            var shares = new List<AwardShare>();
            if (pool <= 0 || recipients.Count == 0)
                return shares;

            long qualifyingDamage = 0;
            int highestInstance = 0;
            int highestDamage = -1;
            int highestOrder = int.MaxValue;

            for (int i = 0; i < recipients.Count; i++)
            {
                int instance = recipients[i];
                if (!_damage.TryGetValue(instance, out int damage) || damage <= 0)
                    continue;

                qualifyingDamage += damage;
                int order = _firstCreditOrder.TryGetValue(instance, out int recorded) ? recorded : int.MaxValue;
                if (damage < highestDamage)
                    continue;
                if (damage == highestDamage && order >= highestOrder)
                    continue;

                highestDamage = damage;
                highestOrder = order;
                highestInstance = instance;
            }

            if (qualifyingDamage <= 0)
                return shares;

            int assigned = 0;
            for (int i = 0; i < recipients.Count; i++)
            {
                int instance = recipients[i];
                if (!_damage.TryGetValue(instance, out int damage) || damage <= 0)
                    continue;

                int amount = (int)(pool * (long)damage / qualifyingDamage);
                shares.Add(new AwardShare(instance, amount));
                assigned += amount;
            }

            int leftover = pool - assigned;
            if (leftover <= 0 || highestInstance == 0)
                return shares;

            for (int i = 0; i < shares.Count; i++)
            {
                if (shares[i].PlayerInstance != highestInstance)
                    continue;

                shares[i] = new AwardShare(highestInstance, shares[i].Amount + leftover);
                break;
            }

            return shares;
        }

        List<AwardShare> FullAward(int pool, IReadOnlyList<int> recipients)
        {
            var shares = new List<AwardShare>();
            if (pool <= 0 || recipients.Count == 0)
                return shares;

            for (int i = 0; i < recipients.Count; i++)
            {
                int instance = recipients[i];
                if (!_damage.TryGetValue(instance, out int damage) || damage <= 0)
                    continue;

                shares.Add(new AwardShare(instance, pool));
            }

            return shares;
        }
    }

    /// <summary>An award group's amount, named by the group's highest damager.</summary>
    public readonly struct GroupShare
    {
        public GroupShare(int leadInstance, int amount)
        {
            LeadInstance = leadInstance;
            Amount = amount;
        }

        public int LeadInstance { get; }

        public int Amount { get; }
    }

    public readonly struct AwardShare
    {
        public AwardShare(int playerInstance, int amount)
        {
            PlayerInstance = playerInstance;
            Amount = amount;
        }

        public int PlayerInstance { get; }

        public int Amount { get; }
    }
}
