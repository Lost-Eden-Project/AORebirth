namespace ZoneEngine_New.Core.Ai
{
    using System;
    using System.Collections.Generic;

    using LostEden.Protocol.GameData;
    using ZoneEngine_New.Core.Helpers;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    public readonly struct HateEntry
    {
        public HateEntry(Identity identity, float threat)
        {
            Identity = identity;
            Threat = threat;
        }

        public Identity Identity { get; }

        public float Threat { get; }
    }

    /// <summary>Per-NPC threat table. Keyed by identity so Type+Instance stay unique.</summary>
    public sealed class HateList
    {
        readonly Dictionary<ulong, HateEntry> _entries = new();

        // When the NPC last saw each entry (the out-of-sight leash counts from here). Kept apart from _entries so
        // marking a sighting while the leash and target choice enumerate the entries does not touch that dictionary.
        readonly Dictionary<ulong, DateTime> _lastSeenUtc = new();

        public int Count => _entries.Count;

        public bool IsEmpty => _entries.Count == 0;

        public void Add(Identity identity, float amount)
        {
            if (identity.Instance == 0 || amount <= 0f)
                return;

            ulong key = identity.Long();
            if (_entries.TryGetValue(key, out HateEntry existing))
            {
                _entries[key] = new HateEntry(existing.Identity, existing.Threat + amount);
                return;
            }

            _entries[key] = new HateEntry(identity, amount);
            // A new enemy counts as just seen: one hated from out of sight (a call for help) gets the whole
            // out-of-sight window to be found.
            _lastSeenUtc[key] = DateTime.UtcNow;
        }

        /// <summary>The NPC sees (or senses close by) <paramref name="identity"/> at <paramref name="now"/>.</summary>
        public void MarkSeen(Identity identity, DateTime now)
        {
            ulong key = identity.Long();
            if (identity.Instance != 0 && _entries.ContainsKey(key))
                _lastSeenUtc[key] = now;
        }

        /// <summary>Starts everyone's out-of-sight count again at <paramref name="now"/>.</summary>
        public void MarkAllSeen(DateTime now)
        {
            foreach (ulong key in _entries.Keys)
                _lastSeenUtc[key] = now;
        }

        /// <summary>When the NPC last saw <paramref name="identity"/>; default when it is not on the list.</summary>
        public DateTime LastSeenUtc(Identity identity)
            => identity.Instance != 0 && _lastSeenUtc.TryGetValue(identity.Long(), out DateTime seen) ? seen : default;

        public bool Contains(Identity identity)
            => identity.Instance != 0 && _entries.ContainsKey(identity.Long());

        public float ThreatOf(Identity identity)
            => identity.Instance != 0 && _entries.TryGetValue(identity.Long(), out HateEntry entry)
                ? entry.Threat
                : 0f;

        public void Remove(Identity identity)
        {
            if (identity.Instance == 0)
                return;
            _entries.Remove(identity.Long());
            _lastSeenUtc.Remove(identity.Long());
        }

        public void Clear()
        {
            _entries.Clear();
            _lastSeenUtc.Clear();
        }

        /// <summary>The entries, as the dictionary's own collection so a foreach over it does not allocate.</summary>
        public Dictionary<ulong, HateEntry>.ValueCollection Entries => _entries.Values;
    }

    public static class NpcAiRules
    {
        public const float NearbyRange = 30f;

        /// <summary>
        /// BreedHostility proximity aggro radius. Separate from <see cref="NearbyRange"/>, which is how far a
        /// new attacker can be for the NPC to fight back: shrinking that would leash an NPC nuked from range.
        /// </summary>
        public const float ProximityAggroRange = 7.5f;

        public const float ArriveHomeMeters = 1.5f;

        /// <summary>A patrolling or wandering NPC stands this long after its last Knubot chat closes, then moves on.</summary>
        public const double ConversationLingerSeconds = 3;

        /// <summary>
        /// A complete nav path whose last point is this close in XZ does not count as a chase
        /// chance when the target is still out of LOS or attack range.
        /// </summary>
        public const float PathEndGiveUpMeters = 1.5f;

        /// <summary>
        /// A target counts as reachable only by a route that stays within this distance of the target. A target that
        /// needs a longer detour (a rock top reached from the far side of a hill) is unreachable for a chase, and the
        /// NPC leashes and resets as for any unreachable target.
        /// </summary>
        public const float ReachRadiusMeters = 60f;

        /// <summary>
        /// How often an NPC brain thinks (aggro scan, target choice, chase and leash decisions, nano choice). Movement and
        /// combat swings still run every playfield tick. Brains are staggered so they spread across ticks.
        /// </summary>
        public const double BrainThinkSeconds = 0.5;

        /// <summary>
        /// Polygons a target's reach map may flood before it is too costly to answer. An NPC whose target's map passes
        /// this resets at once instead of searching again.
        /// </summary>
        public const int ReachMapMaxPolys = 4096;

        /// <summary>
        /// ...and only when the last point is within this height of the NPC. A path ending right above
        /// or below, on another floor, still has a ramp or stairs to walk.
        /// </summary>
        public const float PathEndGiveUpHeightMeters = 2f;

        /// <summary>Stuck-warps in a row without real progress before the NPC evades home and resets.</summary>
        public const int MaxStuckWarps = 2;

        /// <summary>
        /// The longest an NPC waits before it searches again for a route whose search ran to its limit
        /// (<see cref="NpcBrain"/> doubles the wait from one second).
        /// </summary>
        public const int CappedRouteMaxWaitSeconds = 8;

        /// <summary>The same with somebody on the hate list: a target that steps to where a route exists is soon chased.</summary>
        public const double CappedRouteMaxWaitInCombatSeconds = 2;

        /// <summary>How far either end of such a route has to move for the search to be worth running at once.</summary>
        public const float CappedRouteForgetMeters = 5f;

        /// <summary>
        /// A scripted walk that plans no route at all (its point is on another navmesh island, or off the mesh) never
        /// moves, so the stuck clock never starts. After this long without a route it ends as Stuck, about as long as a
        /// stuck walk takes to give up through its warps.
        /// </summary>
        public const double ScriptNoRouteGiveUpSeconds = NpcFollowTarget.PathStuckWarpSeconds * (MaxStuckWarps + 1);

        /// <summary>
        /// A hated target the navmesh cannot reach, standing at least this much lower than the NPC and in its line of
        /// sight within engage range, gets one direct drop attempt: the NPC runs straight at it off its ledge instead
        /// of giving up (a spawn on an island the bake could not link).
        /// </summary>
        public const float DropAttemptMinDescentMeters = 1f;

        /// <summary>A drop attempt whose body has not moved this far since its last progress is stalled.</summary>
        public const float DropAttemptProgressMeters = 0.5f;

        /// <summary>Seconds without movement before a drop attempt is given up.</summary>
        public const double DropAttemptStallSeconds = 3;

        /// <summary>A drop attempt never runs longer than this, however much it keeps sliding.</summary>
        public const double DropAttemptMaxSeconds = 10;

        /// <summary>After a failed attempt the target is not tried again from a drop for this long.</summary>
        public const double DropAttemptCooldownSeconds = 30;

        /// <summary>Hold chase this long after the last real chance so a jump over cover does not leash.</summary>
        public const double NoChanceGraceSeconds = 2;

        public const float ProximityHate = 1f;

        public static bool IsWithinNoChanceGrace(DateTime lastChanceUtc, DateTime now)
        {
            if (lastChanceUtc == default)
                return false;
            return (now - lastChanceUtc).TotalSeconds < NoChanceGraceSeconds;
        }

        public static bool IsProximityHostile(int breedHostility) => breedHostility > 0;

        /// <summary>
        /// Unprovoked aggro range from the NPC's own stats: ProximityRangeIndoors (484) on an indoor playfield,
        /// ProximityRangeOutdoors (454) outdoors, scaled by Gameplay.json proximityAggro.indoorRangePercent /
        /// outdoorRangePercent. <see cref="ProximityAggroRange"/> (unscaled) when the NPC has none.
        /// </summary>
        public static float ProximityAggroRangeFor(
            ZoneEngine_New.Core.Entities.StatCollection stats,
            bool indoor,
            ZoneEngine_New.Core.Configuration.GameplayProximityAggro? rules)
            => ScaledProximityRange(
                stats.GetOrZero(indoor ? CharacterStat.ProximityRangeIndoors : CharacterStat.ProximityRangeOutdoors),
                indoor,
                rules);

        /// <summary>Same, read through <paramref name="stats"/>.</summary>
        public static float ProximityAggroRangeFor(
            Func<CharacterStat, int> stats,
            bool indoor,
            ZoneEngine_New.Core.Configuration.GameplayProximityAggro? rules)
            => ScaledProximityRange(
                stats(indoor ? CharacterStat.ProximityRangeIndoors : CharacterStat.ProximityRangeOutdoors),
                indoor,
                rules);

        static float ScaledProximityRange(int range, bool indoor, ZoneEngine_New.Core.Configuration.GameplayProximityAggro? rules)
        {
            if (range <= 0)
                return ProximityAggroRange;
            float percent = rules == null ? 100f : indoor ? rules.IndoorRangePercent : rules.OutdoorRangePercent;
            return range * percent / 100f;
        }

        /// <summary>
        /// Faction rule for unprovoked aggro (Side stat): a Neutral NPC never starts a fight, and a Clan or Omni NPC
        /// never starts one with a character of its own side or a Neutral. Monster-side NPCs are not limited by side.
        /// </summary>
        public static bool SideAllowsProximityAggro(int npcSide, int targetSide)
        {
            if (npcSide == (int)Side.Neutral)
                return false;

            if (npcSide == (int)Side.Clan || npcSide == (int)Side.OmniTek)
                return targetSide != npcSide && targetSide != (int)Side.Neutral;

            return true;
        }

        /// <summary>Clan against Omni, either way round.</summary>
        public static bool IsOpposingFaction(int npcSide, int targetSide)
            => (npcSide == (int)Side.Clan && targetSide == (int)Side.OmniTek)
               || (npcSide == (int)Side.OmniTek && targetSide == (int)Side.Clan);

        /// <summary>
        /// A new target must be within <see cref="NearbyRange"/>, or the longest weapon reach
        /// (<see cref="Entities.CharacterWeapon.MaxAttackRange"/>) if that is further: a ranged attacker hitting from
        /// 31-40 m must not go unanswered. The target already being chased keeps out to the playfield's
        /// <paramref name="leashRange"/>: a route around a wall can carry the NPC past that range, and dropping it there
        /// leashes, walks back into range and chases again.
        /// </summary>
        public static float EngageRange(bool isCurrentTarget, float leashRange)
            => isCurrentTarget ? leashRange : Math.Max(NearbyRange, Entities.CharacterWeapon.MaxAttackRange);

        public static bool IsNearby(Vector3 from, Vector3 to, float range)
            => Vector3.Abs(to - from) <= range;

        public static bool ShouldLeash(
            HateList hate,
            Vector3? home,
            Vector3 npcPosition,
            float leashRange,
            Func<Identity, bool> isEngageable)
        {
            ArgumentNullException.ThrowIfNull(hate);
            ArgumentNullException.ThrowIfNull(isEngageable);

            if (home is not null && Vector3.Abs(npcPosition - home) > leashRange)
                return true;

            // Empty list is idle/patrol, not a leash. Leash only after hate exists but nobody is nearby.
            if (hate.IsEmpty)
                return false;

            foreach (HateEntry entry in hate.Entries)
            {
                if (isEngageable(entry.Identity))
                    return false;
            }

            return true;
        }

        public static bool TryHighestNearby(
            HateList hate,
            Func<Identity, bool> isValidNearby,
            out Identity identity,
            out float threat)
        {
            ArgumentNullException.ThrowIfNull(hate);
            ArgumentNullException.ThrowIfNull(isValidNearby);

            identity = Identity.None;
            threat = 0f;
            bool found = false;

            foreach (HateEntry entry in hate.Entries)
            {
                if (!isValidNearby(entry.Identity))
                    continue;
                if (found && entry.Threat <= threat)
                    continue;

                identity = entry.Identity;
                threat = entry.Threat;
                found = true;
            }

            return found;
        }
    }
}
