namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// One tower as stored: the tower item it was planted from (its create item: the PersonalModifier and
    /// OnFriendlyInVicinity events are on it), where it stands and who planted it. Pending while the planter's item is
    /// still being taken; it stands once confirmed.
    /// </summary>
    public sealed record LandControlTower(
        long TowerId,
        int TowerType,
        int ItemLowId,
        int ItemHighId,
        int Quality,
        float X,
        float Y,
        float Z,
        int PlantedBy,
        bool Pending,
        DateTime CreatedAtUtc)
    {
        public bool IsController => TowerType == TowerTypes.Controller;

        /// <summary>Whether the character may take this one tower down with /tower terminate: a standing tower they planted, no controller.</summary>
        public bool MayBeTerminatedBy(int characterId) => !IsController && !Pending && PlantedBy == characterId;

        public float DistanceXZ(float x, float z) => MathF.Sqrt((X - x) * (X - x) + (Z - z) * (Z - z));
    }

    /// <summary>
    /// A tower site as stored, immutable: its owner, its controller's quality and plant time (the field type and the gas
    /// cycle), the owning organization's latest attack (its penalty), its shield and its towers. Replaced whole on every
    /// change; <see cref="Version"/> orders the copies.
    /// </summary>
    public sealed class LandControlSiteState
    {
        public LandControlSiteState(int playfieldId, int site)
        {
            PlayfieldId = playfieldId;
            Site = site;
        }

        public int PlayfieldId { get; }

        public int Site { get; }

        public int? OrganizationId { get; init; }

        public string OrganizationName { get; init; } = string.Empty;

        /// <summary>The owner's side when the controller was planted (0 neutral, 1 clan, 2 omni).</summary>
        public int Side { get; init; }

        public int ControllerQuality { get; init; }

        public DateTime? PlantedAtUtc { get; init; }

        public int? PlantedBy { get; init; }

        /// <summary>The owning organization's latest attack on another site (the attack penalty's start).</summary>
        public DateTime? LastOrgAttackUtc { get; init; }

        public DateTime? ShieldDisabledAtUtc { get; init; }

        public int? ShieldDisabledBy { get; init; }

        public DateTime? LostAtUtc { get; init; }

        public int? LoserOrganizationId { get; init; }

        /// <summary>Whether the site was freed by its owners terminating their controller (the terminator's replant rules), not lost.</summary>
        public bool LostTerminated { get; init; }

        /// <summary>The side of the organization that lost or terminated the site.</summary>
        public int LoserSide { get; init; }

        public long Version { get; init; }

        public IReadOnlyList<LandControlTower> Towers { get; init; } = [];

        public (int PlayfieldId, int Site) Key => (PlayfieldId, Site);

        /// <summary>Whether an organization holds the site (its controller confirmed or still being planted).</summary>
        public bool IsOwned => OrganizationId is > 0;

        /// <summary>Whether the site's controller stands (planted and confirmed).</summary>
        public bool IsPlanted => IsOwned && PlantedAtUtc != null && Controller is { Pending: false };

        public LandControlTower? Controller => Towers.FirstOrDefault(t => t.IsController);

        public IEnumerable<LandControlTower> StandingTowers => Towers.Where(t => !t.Pending);

        /// <summary>The towers other than the controller, pending ones included (they hold their place).</summary>
        public int TowerCount => Towers.Count(t => !t.IsController);

        /// <summary>
        /// The gas the site shows now: the district's own (75%) while nobody holds it, else its cycle with the attack penalty.
        /// </summary>
        public FightMode GasAt(DateTime nowUtc, SiteTiming timing, LandControlRules rules)
        {
            if (!IsPlanted || PlantedAtUtc is not { } planted)
                return FightMode.Normal;
            return GasSchedule.Mode(planted, timing, PenaltyUntil(rules), nowUtc, rules);
        }

        /// <summary>When the owner's attack penalty on this site ends; null without one.</summary>
        public DateTime? PenaltyUntil(LandControlRules rules)
            => IsPlanted && PlantedAtUtc is { } planted && LastOrgAttackUtc is { } attack && attack >= planted
                ? GasSchedule.PenaltyEnd(planted, attack, rules)
                : null;

        /// <summary>Whether the shield is down: an Emergency Defense Shield Neutralizer took it and the gas has not been back at 75% since.</summary>
        public bool IsShieldDisabled(DateTime nowUtc, SiteTiming timing, LandControlRules rules)
        {
            if (ShieldDisabledAtUtc is not { } disabled || !IsPlanted || PlantedAtUtc is not { } planted)
                return false;
            // Down until the first moment since it was taken that the site's gas stood at 75%.
            DateTime check = disabled;
            while (check < nowUtc)
            {
                if (GasSchedule.Mode(planted, timing, PenaltyUntil(rules), check, rules) == FightMode.Normal)
                    return false;
                check = GasSchedule.NextChange(planted, timing, PenaltyUntil(rules), check, rules);
            }

            return GasSchedule.Mode(planted, timing, PenaltyUntil(rules), nowUtc, rules) != FightMode.Normal;
        }

        /// <summary>
        /// Whether the owners may terminate their controller now: during the first <see cref="LandControlRules.TerminateWindowHours"/>
        /// of the 75% gas that follows the 5% (the cycle's start).
        /// </summary>
        public bool InTerminateWindow(DateTime nowUtc, SiteTiming timing, LandControlRules rules)
        {
            if (!IsPlanted || PlantedAtUtc is not { } planted)
                return false;
            int start = GasSchedule.CycleStartSecondOfDay(planted, timing, rules);
            int now = (int)(nowUtc.TimeOfDay.Ticks / TimeSpan.TicksPerSecond);
            int into = ((now - start) % 86400 + 86400) % 86400;
            // The 75% that started now must follow a 5% period of this controller: it began after the plant.
            DateTime cycleStart = nowUtc.AddSeconds(-into);
            return into < rules.TerminateWindowHours * 3600 && cycleStart > planted;
        }

        /// <summary>The field type (I..VII) the controller's quality gives.</summary>
        public int FieldType(LandControlRules rules) => rules.FieldTypeOf(ControllerQuality);
    }
}
