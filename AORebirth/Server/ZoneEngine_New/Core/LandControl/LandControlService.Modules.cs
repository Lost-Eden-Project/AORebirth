namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Modules.World;

    using ZoneEngine_New.Core.Playfield;

    /// <summary>The tower sites as modules read them (module API 1.27 <see cref="ITowerSites"/>), from the site cache.</summary>
    public sealed partial class LandControlService
    {
        /// <summary>More gas changes than one day's cycle and a penalty hold: a schedule that never changes ends the search.</summary>
        const int MaxGasSteps = 8;

        /// <summary>Every site, or one playfield's, as of <paramref name="nowUtc"/>. From any thread.</summary>
        internal TowerSiteSnapshot ReadSites(int? playfieldId, DateTime nowUtc)
        {
            if (!Enabled)
                return new TowerSiteSnapshot(false, nowUtc, []);
            IEnumerable<LandControlSite> sites = playfieldId is { } id ? _catalog.SitesOn(id) : _catalog.Sites;
            return new TowerSiteSnapshot(true, nowUtc, sites.OrderBy(s => s.PlayfieldId).ThenBy(s => s.Site)
                .Select(s => ModuleSite(s, SiteState(s.PlayfieldId, s.Site), nowUtc)).ToArray());
        }

        TowerSiteInfo ModuleSite(LandControlSite site, LandControlSiteState state, DateTime nowUtc) => new(
            site.PlayfieldId,
            PlayfieldName(site.PlayfieldId),
            IsShadowlands(site.PlayfieldId),
            site.Site,
            (string.IsNullOrWhiteSpace(site.Name) ? site.District : site.Name).Trim(),
            site.MinLevel,
            site.MaxLevel,
            site.CentreX,
            site.CentreZ,
            site.Timing switch
            {
                SiteTiming.StaticUS => TowerSiteTiming.StaticUS,
                SiteTiming.StaticEurope => TowerSiteTiming.StaticEurope,
                _ => TowerSiteTiming.Dynamic
            },
            site.Enabled,
            site.Enabled ? ModuleControlTower(site, state, nowUtc) : null,
            site.Enabled ? ModuleVacancy(state) : null);

        ControlTowerInfo? ModuleControlTower(LandControlSite site, LandControlSiteState state, DateTime nowUtc)
        {
            if (!state.IsPlanted || state.PlantedAtUtc is not { } planted || state.Controller is not { } controller)
                return null;
            DateTime? penaltyUntil = state.PenaltyUntil(Rules) is { } until && until > nowUtc ? until : null;
            FightMode gas = GasSchedule.Mode(planted, site.Timing, penaltyUntil, nowUtc, Rules);
            (FightMode Mode, DateTime At)? next = NextGas(planted, site.Timing, penaltyUntil, gas, nowUtc);
            return new ControlTowerInfo(
                state.ControllerQuality,
                state.FieldType(Rules),
                state.OrganizationId ?? 0,
                state.OrganizationName,
                state.Side,
                controller.X,
                controller.Z,
                state.StandingTowers.Count(t => !t.IsController),
                planted,
                GasSchedule.Percent(gas),
                next is { } change ? GasSchedule.Percent(change.Mode) : null,
                next?.At,
                penaltyUntil,
                state.IsShieldDisabled(nowUtc, site.Timing, Rules));
        }

        /// <summary>
        /// The next time the gas really differs. <see cref="GasSchedule.NextChange"/> also stops where the site's own gas
        /// changes under a penalty that already shows the same 25%.
        /// </summary>
        (FightMode Mode, DateTime At)? NextGas(DateTime planted, SiteTiming timing, DateTime? penaltyUntil, FightMode gas, DateTime nowUtc)
        {
            DateTime at = nowUtc;
            for (int step = 0; step < MaxGasSteps; step++)
            {
                at = GasSchedule.NextChange(planted, timing, penaltyUntil, at, Rules);
                FightMode mode = GasSchedule.Mode(planted, timing, penaltyUntil, at, Rules);
                if (mode != gas)
                    return (mode, at);
            }

            return null;
        }

        /// <summary>The waits <see cref="TowerPlacement.ReplantBlockedUntil"/> enforces, for those the loss does not name and for all.</summary>
        TowerSiteVacancy? ModuleVacancy(LandControlSiteState state)
        {
            if (state.IsOwned || state.LostAtUtc is not { } lost)
                return null;
            DateTime others = state.LostTerminated ? lost : lost + Rules.ReplantDelay;
            DateTime loser = lost + (state.LostTerminated ? Rules.TerminatorReplantDelay : Rules.LoserReplantDelay);
            DateTime everyone = loser > others ? loser : others;
            if (state.LostTerminated && lost + Rules.TerminatorSideReplantDelay is var side && side > everyone)
                everyone = side;
            return new TowerSiteVacancy(lost, state.LostTerminated, state.LoserOrganizationId, state.LoserSide, others, everyone);
        }
    }
}
