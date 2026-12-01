namespace ZoneEngine_New.Core.Nanos
{
    using System;
    using System.Collections.Generic;

    public enum BuffApplyDecision
    {
        /// <summary>Nothing in NCU conflicts; add the buff.</summary>
        Apply,

        /// <summary>Existing entries must leave first (recast, or weaker nanos on a shared nano line).</summary>
        Replace,

        /// <summary>The nano has no duration, so it never enters NCU.</summary>
        RefusedNotABuff,

        /// <summary>A nano sharing a line with a higher stacking order is already up.</summary>
        RefusedStrainStronger,

        /// <summary>The target does not have enough free NCU.</summary>
        RefusedNotEnoughNcu,
    }

    /// <summary>
    /// Strain, stacking and NCU decision for landing one nano on one target. Pure: it reads the
    /// current NCU list and answers what should happen, and never mutates anything.
    /// </summary>
    public static class BuffApplyRules
    {
        /// <summary>
        /// Decides whether <paramref name="spell"/> can land. Friendly buffs must fit
        /// <paramref name="maxNcu"/> unless they ignore NCU; hostile nanos never consume it.
        /// A nano conflicts with every running buff it shares a nano line with (<see cref="NanoSpell.StackingLines"/>):
        /// one with a higher stacking order refuses it, and the rest all leave when it lands, so a composite
        /// replaces each single-line nano it covers. A child that takes no NCU (<see cref="NanoSpell.IgnoresNcu"/>) is
        /// left out of that against the buff that launches it (<see cref="NanoSpell.LaunchesNano"/>): Refresh Outfit
        /// (Team) 223241 (line 588, order 11) team-casts its nano-heal 216580 (line 588, order 10, NoRemoveNoNCUFriendly)
        /// on the land and every 8 s, and on the caster, where the parent runs, the child must land beside it rather than
        /// be refused by it or replace it. A child that does take NCU still meets its launcher: Umbral Wrangler 235271
        /// (line 220, order 200) team-casts its +skill wrangle 235054 (line 220, order 100), which the parent refuses on
        /// the trader, as its text says ("the trader does not gain the benefits", bugs #793, #800, #807, #827).
        /// <paramref name="replaced"/> lists the leaving buffs on <see cref="BuffApplyDecision.Replace"/>; otherwise it is empty.
        /// </summary>
        public static BuffApplyDecision Evaluate(
            NanoSpell spell,
            IReadOnlyList<Buff> active,
            int maxNcu,
            out IReadOnlyList<Buff> replaced)
        {
            ArgumentNullException.ThrowIfNull(spell);
            ArgumentNullException.ThrowIfNull(active);

            replaced = [];
            if (!spell.IsBuff)
                return BuffApplyDecision.RefusedNotABuff;

            List<Buff>? leaving = null;
            int usedNcu = 0;
            int freedNcu = 0;
            for (int i = 0; i < active.Count; i++)
            {
                Buff buff = active[i];
                if (buff.ConsumesNcu)
                    usedNcu += buff.NcuCost;

                // A recast refreshes itself and never loses the stacking comparison.
                if (buff.Id != spell.Id)
                {
                    if (!spell.SharesStackingLine(buff) || LandsBesideItsLauncher(spell, buff))
                        continue;

                    if (buff.StackingOrder > spell.StackingOrder)
                        return BuffApplyDecision.RefusedStrainStronger;
                }

                (leaving ??= new List<Buff>(1)).Add(buff);
                if (buff.ConsumesNcu)
                    freedNcu += buff.NcuCost;
            }

            if (spell.ConsumesNcu && usedNcu - freedNcu + spell.NcuCost > maxNcu)
                return BuffApplyDecision.RefusedNotEnoughNcu;

            if (leaving == null)
                return BuffApplyDecision.Apply;

            replaced = leaving;
            return BuffApplyDecision.Replace;
        }

        /// <summary>
        /// True when a buff in <paramref name="active"/> launches <paramref name="spell"/> and, sharing a line with it,
        /// outranks it: <see cref="Evaluate"/> refuses the child there. A team nano skips such a member (the Umbral
        /// trader) rather than land a refusal on it every refresh.
        /// </summary>
        public static bool IsRefusedByItsLauncher(NanoSpell spell, IReadOnlyList<Buff> active)
        {
            ArgumentNullException.ThrowIfNull(spell);
            ArgumentNullException.ThrowIfNull(active);
            if (!spell.IsBuff)
                return false;

            for (int i = 0; i < active.Count; i++)
            {
                Buff buff = active[i];
                if (buff.Id != spell.Id
                    && buff.LaunchesNano(spell.Id)
                    && !LandsBesideItsLauncher(spell, buff)
                    && spell.SharesStackingLine(buff)
                    && buff.StackingOrder > spell.StackingOrder)
                    return true;
            }

            return false;
        }

        /// <summary>A child that takes no NCU runs beside the buff that launches it (Refresh Outfit 216580).</summary>
        static bool LandsBesideItsLauncher(NanoSpell spell, Buff launcher)
            => spell.IgnoresNcu && launcher.LaunchesNano(spell.Id);
    }
}
