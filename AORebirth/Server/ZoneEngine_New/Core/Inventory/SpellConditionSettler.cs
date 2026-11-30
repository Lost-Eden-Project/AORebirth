namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Tests passive spell conditions (worn items, perks, buffs, city advantages) against the stats a bonus rebuild ends
    /// on. A rebuild applies its layers in order and trickle-down last, so a condition tested mid-rebuild saw neither the
    /// later layers nor trickle: Zazen Stance 287559's "BiologicalMetamorphosis &gt; 849" missed Nano Comp's +20 whenever
    /// Comp sat after it in the buff list (team request 49). The rebuild records each condition's answer; while one
    /// disagrees with the stats the rebuild ended on, it runs again with every condition reading those final values. The
    /// answers then follow the final stats only, whatever the cast order, layer order or zone.
    /// </summary>
    public sealed class SpellConditionSettler
    {
        /// <summary>
        /// Extra rebuilds allowed for the conditions to settle. Each one only re-reads final values, so a condition can
        /// only keep flipping when a spell moves the very stat it tests across its own threshold; the cap ends that.
        /// </summary>
        public const int MaxSettlingPasses = 4;

        readonly Dictionary<CharacterStat, int> _finalStats = new();
        readonly List<TestedCondition> _tested = new();
        bool _readFinalStats;

        readonly record struct TestedCondition(
            IReadOnlyList<ItemRequirement> Requirements, Func<ItemRequirement, bool?>? Resolve, bool Met);

        /// <summary>Extra rebuilds the last <see cref="Rebuild"/> needed, for tests.</summary>
        internal int LastSettlingPasses { get; private set; }

        /// <summary>
        /// Runs <paramref name="rebuild"/> (one complete bonus rebuild of <paramref name="stats"/>, clearing the bonus layer
        /// first) until every conditional spell it applied agrees with the final stats. A rebuild nested inside another
        /// on the same stats runs once and leaves the settling to the outer one.
        /// </summary>
        public void Rebuild(StatCollection stats, Action rebuild)
        {
            ArgumentNullException.ThrowIfNull(stats);
            ArgumentNullException.ThrowIfNull(rebuild);

            if (stats.SpellConditions != null)
            {
                rebuild();
                return;
            }

            stats.SpellConditions = this;
            try
            {
                _readFinalStats = false;
                _tested.Clear();
                rebuild();
                int pass = 0;
                for (; pass < MaxSettlingPasses && !AgreesWith(stats); pass++)
                {
                    ReadFinalStatsOf(stats);
                    rebuild();
                }

                LastSettlingPasses = pass;
            }
            finally
            {
                stats.SpellConditions = null;
                _readFinalStats = false;
                _tested.Clear();
                _finalStats.Clear();
            }
        }

        /// <summary>Answers one spell's conditions for the running rebuild and records the answer.</summary>
        internal bool Test(IReadOnlyList<ItemRequirement> requirements, StatCollection stats, Func<ItemRequirement, bool?>? resolve)
        {
            bool met = ItemTemplate.MeetsRequirements(requirements, stat => Read(stats, stat), resolve);
            _tested.Add(new TestedCondition(requirements, resolve, met));
            return met;
        }

        int Read(StatCollection stats, CharacterStat stat)
            => _readFinalStats && _finalStats.TryGetValue(stat, out int value) ? value : stats.Get(stat);

        bool AgreesWith(StatCollection stats)
        {
            foreach (TestedCondition condition in _tested)
                if (ItemTemplate.MeetsRequirements(condition.Requirements, stat => stats.Get(stat), condition.Resolve) != condition.Met)
                    return false;
            return true;
        }

        void ReadFinalStatsOf(StatCollection stats)
        {
            _finalStats.Clear();
            foreach (var entry in stats.GetEntries())
                _finalStats[entry.Stat] = entry.Full;
            _tested.Clear();
            _readFinalStats = true;
        }
    }
}
