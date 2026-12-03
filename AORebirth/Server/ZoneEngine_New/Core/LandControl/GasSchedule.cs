namespace ZoneEngine_New.Core.LandControl
{
    using System;

    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// A planted site's suppression gas, as a pure function of its plant time, timing group, its organization's attack
    /// penalty and the time: nothing to schedule, so nothing drifts or is lost in a restart. The cycle is retail's
    /// (patch 18.8.15): 75% from the cycle's start for 18 hours, 25% for 5, 5% for 1; a newly planted site is at 25% for
    /// its first hour whatever its cycle says. The penalty rule is the one the
    /// tower bots measured on retail (Nadybot GasInfo): an organization that attacks a site has its own sites at 25% (or
    /// lower) until the first hour mark of each site's plant minute and second at least an hour after its last attack.
    /// </summary>
    public static class GasSchedule
    {
        const int SecondsPerDay = 86400;
        const int SecondsPerHour = 3600;

        /// <summary>Seconds into the UTC day at which the site's 75% starts.</summary>
        public static int CycleStartSecondOfDay(DateTime plantedUtc, SiteTiming timing, LandControlRules rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            int plantOffset = SecondOfDay(plantedUtc);
            return timing switch
            {
                SiteTiming.StaticEurope => (rules.StaticEuropeHourUtc * SecondsPerHour + plantOffset % SecondsPerHour) % SecondsPerDay,
                SiteTiming.StaticUS => (rules.StaticUSHourUtc * SecondsPerHour + plantOffset % SecondsPerHour) % SecondsPerDay,
                _ => plantOffset,
            };
        }

        /// <summary>The site's own gas at <paramref name="nowUtc"/>, without any penalty.</summary>
        public static FightMode RegularMode(DateTime plantedUtc, SiteTiming timing, DateTime nowUtc, LandControlRules rules)
            => ModeAt(SecondsIntoCycle(plantedUtc, timing, nowUtc, rules), rules);

        /// <summary>When a site planted at <paramref name="plantedUtc"/> leaves its first <see cref="LandControlRules.PlantSideHours"/> at 25%.</summary>
        public static DateTime PlantSideEnd(DateTime plantedUtc, LandControlRules rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            return TruncateToSecond(plantedUtc).AddHours(rules.PlantSideHours);
        }

        /// <summary>
        /// The site's gas at <paramref name="nowUtc"/>: 25% for its first hours after planting whatever its cycle says,
        /// then its own, or 25% while its organization's attack penalty runs and its own is higher (75%).
        /// </summary>
        public static FightMode Mode(DateTime plantedUtc, SiteTiming timing, DateTime? penaltyUntilUtc, DateTime nowUtc, LandControlRules rules)
        {
            if (nowUtc < PlantSideEnd(plantedUtc, rules))
                return FightMode.Side;
            FightMode regular = RegularMode(plantedUtc, timing, nowUtc, rules);
            return regular == FightMode.Normal && penaltyUntilUtc is { } until && until > nowUtc ? FightMode.Side : regular;
        }

        /// <summary>When the site's own gas next changes, after <paramref name="nowUtc"/>.</summary>
        public static DateTime NextRegularChange(DateTime plantedUtc, SiteTiming timing, DateTime nowUtc, LandControlRules rules)
        {
            int into = SecondsIntoCycle(plantedUtc, timing, nowUtc, rules);
            int closed = rules.GasClosedHours * SecondsPerHour;
            int side = closed + rules.GasSideHours * SecondsPerHour;
            int next = into < closed ? closed : into < side ? side : SecondsPerDay;
            return TruncateToSecond(nowUtc).AddSeconds(next - into);
        }

        /// <summary>
        /// When the gas the site shows next changes (the end of its plant hours, its own change, or the penalty's end
        /// while it raises 75% to 25%).
        /// </summary>
        public static DateTime NextChange(DateTime plantedUtc, SiteTiming timing, DateTime? penaltyUntilUtc, DateTime nowUtc, LandControlRules rules)
        {
            DateTime plantSideEnd = PlantSideEnd(plantedUtc, rules);
            if (nowUtc < plantSideEnd)
            {
                // The plant hours end; if the site is still at 25% then (its own 25%, or a penalty), the change comes later.
                return Mode(plantedUtc, timing, penaltyUntilUtc, plantSideEnd, rules) != FightMode.Side
                    ? plantSideEnd
                    : NextChange(plantedUtc, timing, penaltyUntilUtc, plantSideEnd, rules);
            }

            DateTime regular = NextRegularChange(plantedUtc, timing, nowUtc, rules);
            if (penaltyUntilUtc is { } until && until > nowUtc && until < regular
                && RegularMode(plantedUtc, timing, nowUtc, rules) == FightMode.Normal)
                return until;
            return regular;
        }

        /// <summary>
        /// When the attack penalty an attack at <paramref name="attackUtc"/> puts on a site planted at
        /// <paramref name="plantedUtc"/> ends: the first hour mark of the site's plant minute and second that is at least
        /// <see cref="LandControlRules.AttackPenaltyHours"/> after the attack.
        /// </summary>
        public static DateTime PenaltyEnd(DateTime plantedUtc, DateTime attackUtc, LandControlRules rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            DateTime attack = TruncateToSecond(attackUtc);
            DateTime hourStart = new DateTime(attack.Year, attack.Month, attack.Day, attack.Hour, 0, 0, DateTimeKind.Utc);
            int siteOffset = SecondOfDay(plantedUtc) % SecondsPerHour;
            DateTime earliest = attack.AddHours(rules.AttackPenaltyHours);
            DateTime end = hourStart.AddSeconds(siteOffset);
            while (end < earliest)
                end = end.AddHours(1);
            return end;
        }

        /// <summary>The gas percent the client shows for a mode (75, 25, 5).</summary>
        public static int Percent(FightMode mode) => mode switch
        {
            FightMode.NoFight => 100,
            FightMode.Normal => 75,
            FightMode.Side => 25,
            FightMode.Organization => 5,
            _ => 0,
        };

        static FightMode ModeAt(int secondsIntoCycle, LandControlRules rules)
        {
            int closed = rules.GasClosedHours * SecondsPerHour;
            int side = closed + rules.GasSideHours * SecondsPerHour;
            return secondsIntoCycle < closed ? FightMode.Normal : secondsIntoCycle < side ? FightMode.Side : FightMode.Organization;
        }

        static int SecondsIntoCycle(DateTime plantedUtc, SiteTiming timing, DateTime nowUtc, LandControlRules rules)
        {
            int start = CycleStartSecondOfDay(plantedUtc, timing, rules);
            return ((SecondOfDay(nowUtc) - start) % SecondsPerDay + SecondsPerDay) % SecondsPerDay;
        }

        static int SecondOfDay(DateTime utc) => (int)(utc.TimeOfDay.Ticks / TimeSpan.TicksPerSecond);

        static DateTime TruncateToSecond(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }
}
