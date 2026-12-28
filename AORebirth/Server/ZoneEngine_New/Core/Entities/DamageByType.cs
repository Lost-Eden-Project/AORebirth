namespace ZoneEngine_New.Core.Entities
{
    using System;

    /// <summary>
    /// What an NPC has lost to each damage type (90-97, the AC stat ids), as the stock stats Percent&lt;Type&gt;Damage
    /// give it: the share of its max health, in whole percent rounded down. A function that writes the matching
    /// Track&lt;Type&gt;Damage starts that type again at 0. Urqhart the Absorber (team request #227) puts up a type's
    /// reflect shield (251931 to 251938) once its percent is above 5, and the shield's own Track write starts the next 6%.
    /// </summary>
    internal sealed class DamageByType
    {
        const int FirstType = 90;

        /// <summary>By damage type less <see cref="FirstType"/>.</summary>
        static readonly CharacterStat[] PercentStats =
        [
            CharacterStat.PercentProjectileDamage, CharacterStat.PercentMeleeDamage, CharacterStat.PercentEnergyDamage,
            CharacterStat.PercentChemicalDamage, CharacterStat.PercentRadiationDamage, CharacterStat.PercentColdDamage,
            CharacterStat.PercentPoisonDamage, CharacterStat.PercentFireDamage
        ];

        static readonly CharacterStat[] TrackStats =
        [
            CharacterStat.TrackProjectileDamage, CharacterStat.TrackMeleeDamage, CharacterStat.TrackEnergyDamage,
            CharacterStat.TrackChemicalDamage, CharacterStat.TrackRadiationDamage, CharacterStat.TrackColdDamage,
            CharacterStat.TrackPoisonDamage, CharacterStat.TrackFireDamage
        ];

        readonly long[] _taken = new long[PercentStats.Length];
        int _raised;

        /// <summary>Adds <paramref name="hpRemoved"/> of <paramref name="damageType"/>; a hit without a type counts for none.</summary>
        public void Add(StatCollection stats, int damageType, int hpRemoved)
        {
            int index = damageType - FirstType;
            int maxHealth = stats.GetOrZero(CharacterStat.MaxHealth);
            if ((uint)index >= (uint)_taken.Length || hpRemoved <= 0 || maxHealth <= 0)
                return;

            _taken[index] += hpRemoved;
            int percent = (int)Math.Min(int.MaxValue, _taken[index] * 100 / maxHealth);
            if (percent <= stats.GetOrZero(PercentStats[index]))
                return;

            // Server bookkeeping: never sent to the clients around it.
            stats.Set(PercentStats[index], percent, StatDetail.Base, dirty: false);
            _raised |= 1 << index;
        }

        /// <summary>A function wrote <paramref name="written"/>: when it is a Track stat, its type starts again at 0.</summary>
        public void Restart(StatCollection stats, CharacterStat written)
        {
            int index = Array.IndexOf(TrackStats, written);
            if (index >= 0)
                Clear(stats, index);
        }

        /// <summary>Every type starts again at 0: the NPC reset.</summary>
        public void Clear(StatCollection stats)
        {
            for (int i = 0; i < _taken.Length; i++)
                Clear(stats, i);
        }

        /// <summary>The types whose percent rose since the last call, for <see cref="Reads"/>; 0 when none did.</summary>
        public int TakeRaised()
        {
            int raised = _raised;
            _raised = 0;
            return raised;
        }

        /// <summary>Whether <paramref name="spell"/> asks for the percent of one of <paramref name="raised"/>'s types.</summary>
        public static bool Reads(Inventory.ItemSpell spell, int raised)
        {
            for (int i = 0; i < spell.Requirements.Count; i++)
            {
                int index = Array.IndexOf(PercentStats, (CharacterStat)spell.Requirements[i].StatNumber);
                if (index >= 0 && (raised & (1 << index)) != 0)
                    return true;
            }

            return false;
        }

        void Clear(StatCollection stats, int index)
        {
            _taken[index] = 0;
            _raised &= ~(1 << index);
            if (stats.GetOrZero(PercentStats[index]) != 0)
                stats.Set(PercentStats[index], 0, StatDetail.Base, dirty: false);
        }
    }
}
