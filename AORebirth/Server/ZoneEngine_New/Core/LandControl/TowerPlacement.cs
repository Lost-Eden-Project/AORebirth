namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// The tower build check's result, as the client's LandControl result mask (Gamecode.dll 0x10129965 maps each bit to
    /// its LDB 507 text, first set bit in <see cref="TowerPlacement.Priority"/> order wins; the GUI's build check list
    /// shows the rest). <see cref="ReplantDelay"/> is the server's own: retail told it with its own text.
    /// </summary>
    [Flags]
    public enum TowerBuildRefusal
    {
        None = 0,
        TooClose = 0x2,
        TooManyEffects = 0x4,
        NoLandControl = 0x8,
        Unstable = 0x10,
        NotMember = 0x20,
        OtherOrganization = 0x40,
        RankTooLow = 0x80,
        NoController = 0x100,
        NeedsExpansion = 0x200,
        AlreadyController = 0x400,
        ControllerLevel = 0x800,
        BadPosition = 0x1000,
        PeaceState = 0x2000,
        TowerLimit = 0x4000,
        ControllerLimit = 0x8000,
        ControllerTypeLimit = 0x10000,
        PersonalLimit = 0x20000,
        DistrictLevel = 0x40000,
        SkillCheck = 0x80000,
        UniqueTower = 0x100000,
        DefenceShield = 0x200000,
        Disabled = 0x400000,
        Flying = 0x800000,
        ReplantDelay = 0x1000000,
    }

    /// <summary>What a planter asks to build, and what the check needs to know about them.</summary>
    public sealed record TowerPlacementRequest(
        int CharacterId,
        int CharacterLevel,
        int Side,
        int OrganizationId,
        bool MayPlantController,
        int TowerType,
        int ItemLowId,
        int ItemHighId,
        int Quality,
        string Family,
        float X,
        float Y,
        float Z);

    /// <summary>
    /// The tower build rules, checked on the tick against the cache and again in the store under the site's and the
    /// organization's row locks, so two instances never both pass a build the rules allow only once.
    /// </summary>
    public static class TowerPlacement
    {
        /// <summary>The order the client tells refusals in (the first matching bit's text is shown).</summary>
        public static readonly TowerBuildRefusal[] Priority =
        [
            TowerBuildRefusal.NoLandControl, TowerBuildRefusal.TooClose, TowerBuildRefusal.TooManyEffects, TowerBuildRefusal.Unstable,
            TowerBuildRefusal.NotMember, TowerBuildRefusal.OtherOrganization, TowerBuildRefusal.RankTooLow, TowerBuildRefusal.NoController,
            TowerBuildRefusal.AlreadyController, TowerBuildRefusal.BadPosition, TowerBuildRefusal.TowerLimit, TowerBuildRefusal.NeedsExpansion,
            TowerBuildRefusal.ControllerLimit, TowerBuildRefusal.ControllerTypeLimit, TowerBuildRefusal.PersonalLimit,
            TowerBuildRefusal.ControllerLevel, TowerBuildRefusal.DistrictLevel, TowerBuildRefusal.SkillCheck,
            TowerBuildRefusal.UniqueTower, TowerBuildRefusal.DefenceShield, TowerBuildRefusal.Disabled, TowerBuildRefusal.Flying,
            TowerBuildRefusal.PeaceState, TowerBuildRefusal.ReplantDelay,
        ];

        /// <summary>The refusal the client would show for <paramref name="refusals"/>.</summary>
        public static TowerBuildRefusal First(TowerBuildRefusal refusals)
        {
            foreach (TowerBuildRefusal bit in Priority)
                if ((refusals & bit) != 0)
                    return bit;
            return TowerBuildRefusal.None;
        }

        /// <summary>
        /// Until when an organization of <paramref name="side"/> may not plant a controller on a freed site. A lost site
        /// waits <see cref="LandControlRules.ReplantDelay"/> for everyone and <see cref="LandControlRules.LoserReplantDelay"/>
        /// for its loser; a terminated one only its terminator (<see cref="LandControlRules.TerminatorReplantDelay"/>) and
        /// that side (<see cref="LandControlRules.TerminatorSideReplantDelay"/>). Null when nothing holds it back.
        /// </summary>
        public static DateTime? ReplantBlockedUntil(LandControlSiteState site, int organizationId, int side, LandControlRules rules)
        {
            if (site.IsOwned || site.LostAtUtc is not { } lost)
                return null;
            bool loser = site.LoserOrganizationId == organizationId && organizationId > 0;
            if (site.LostTerminated)
                return loser ? lost + rules.TerminatorReplantDelay : side == site.LoserSide ? lost + rules.TerminatorSideReplantDelay : null;
            return lost + (loser ? rules.LoserReplantDelay : rules.ReplantDelay);
        }

        /// <summary>
        /// Every rule the request breaks on <paramref name="site"/>.
        /// </summary>
        /// <param name="site">The site as cached or as locked.</param>
        /// <param name="organizationSites">The planter's organization's other sites (for the controller limits).</param>
        /// <param name="planterTowers">Every tower the planter owns on any site.</param>
        /// <param name="familyOf">The family (item name) of a tower item, for the "unique to me" rule.</param>
        public static TowerBuildRefusal Check(
            TowerPlacementRequest request,
            LandControlSite definition,
            LandControlSiteState site,
            IReadOnlyCollection<LandControlSiteState> organizationSites,
            IReadOnlyCollection<LandControlTower> planterTowers,
            Func<int, string> familyOf,
            LandControlRules rules,
            DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(site);
            ArgumentNullException.ThrowIfNull(familyOf);
            ArgumentNullException.ThrowIfNull(rules);
            TowerBuildRefusal refusals = TowerBuildRefusal.None;
            if (!definition.Enabled)
                refusals |= TowerBuildRefusal.Disabled;
            if (request.OrganizationId <= 0)
                return refusals | TowerBuildRefusal.NotMember;

            bool controller = request.TowerType == TowerTypes.Controller;
            if (request.Quality < definition.MinLevel || request.Quality > definition.MaxLevel)
                refusals |= controller ? TowerBuildRefusal.ControllerLevel : TowerBuildRefusal.DistrictLevel;

            // A control tower is not one of the planter's permanent towers: it neither counts toward nor meets the limit.
            if (!controller && planterTowers.Count(t => !t.IsController) >= rules.PersonalTowerLimitFor(request.CharacterLevel))
                refusals |= TowerBuildRefusal.PersonalLimit;
            // Nor is it unique to the planter: every control tower of a side shares one name, so a planter who stood one
            // (QL 215, Type VI) was refused the next (QL 200, Type V) as "a tower of this kind" (bug #959). How many sites
            // and which field types an organization holds is the controller limits' business below.
            if (!controller && planterTowers.Any(t => !t.IsController
                    && string.Equals(familyOf(t.ItemLowId), request.Family, StringComparison.Ordinal)))
                refusals |= TowerBuildRefusal.UniqueTower;

            if (controller)
            {
                if (!request.MayPlantController)
                    refusals |= TowerBuildRefusal.RankTooLow;
                if (site.IsOwned)
                    refusals |= site.OrganizationId == request.OrganizationId ? TowerBuildRefusal.AlreadyController : TowerBuildRefusal.OtherOrganization;
                if (ReplantBlockedUntil(site, request.OrganizationId, request.Side, rules) is { } until && until > nowUtc)
                    refusals |= TowerBuildRefusal.ReplantDelay;
                var others = organizationSites.Where(s => s.Key != site.Key && s.OrganizationId == request.OrganizationId).ToArray();
                if (others.Length >= rules.MaxSitesPerOrganization)
                    refusals |= TowerBuildRefusal.ControllerLimit;
                int type = rules.FieldTypeOf(request.Quality);
                if (others.Any(s => s.FieldType(rules) == type))
                    refusals |= TowerBuildRefusal.ControllerTypeLimit;
                return refusals;
            }

            if (!site.IsOwned || site.Controller is not { } standing)
                return refusals | TowerBuildRefusal.NoController;
            if (site.OrganizationId != request.OrganizationId)
                return refusals | TowerBuildRefusal.OtherOrganization;
            // Retail: once the shield is down the owners plant nothing until the site's gas is back at 75%.
            if (site.IsShieldDisabled(nowUtc, definition.Timing, rules))
                refusals |= TowerBuildRefusal.DefenceShield;
            if (site.TowerCount >= rules.MaxTowersPerSite)
                refusals |= TowerBuildRefusal.TowerLimit;
            if (standing.DistanceXZ(request.X, request.Z) > rules.MaxDistanceFromController)
                refusals |= TowerBuildRefusal.BadPosition;
            if (site.Towers.Any(t => t.DistanceXZ(request.X, request.Z) < rules.MinTowerDistance))
                refusals |= TowerBuildRefusal.TooClose;
            // Retail counts the tower type, not the item: three conductors overlap whatever skill each gives (bug #1225).
            int overlapping = site.Towers.Count(t => t.TowerType == request.TowerType
                && t.DistanceXZ(request.X, request.Z) < 2 * rules.VicinityRadius);
            if (overlapping >= rules.MaxOverlappingEffects)
                refusals |= TowerBuildRefusal.TooManyEffects;
            return refusals;
        }
    }
}
