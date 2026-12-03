namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Text;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    public sealed partial class LandControlService
    {
        /// <summary>GM <c>.tower info</c>: the site the GM stands in.</summary>
        internal string DescribeSiteAt(PlayfieldInstance playfield, Player gm)
        {
            if (!TrySiteAt(playfield, gm, out LandControlSite site))
                return "You are not in a land control area.";
            return Describe(site, detailed: true);
        }

        /// <summary>GM <c>.tower list</c>: every site of the playfield.</summary>
        internal string DescribePlayfield(PlayfieldInstance playfield)
        {
            var text = new StringBuilder();
            foreach (LandControlSite site in _catalog.SitesOn(playfield.ResourceId))
                text.AppendLine(Describe(site, detailed: false));
            return text.Length == 0 ? "This playfield has no tower sites." : text.ToString();
        }

        string Describe(LandControlSite site, bool detailed)
        {
            LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
            DateTime now = DateTime.UtcNow;
            var text = new StringBuilder();
            text.AppendFormat(CultureInfo.InvariantCulture, "Site {0} '{1}' QL {2}-{3} {4}{5}", site.Site, site.Name, site.MinLevel, site.MaxLevel,
                site.Timing, site.Enabled ? string.Empty : " (disabled)");
            if (!state.IsOwned)
            {
                text.Append(" - free");
                if (state.LostAtUtc is { } lost)
                    text.AppendFormat(CultureInfo.InvariantCulture, ", lost {0:yyyy-MM-dd HH:mm} UTC by org {1}", lost, state.LoserOrganizationId);
                return text.ToString();
            }

            FightMode gas = state.GasAt(now, site.Timing, Rules);
            text.AppendFormat(CultureInfo.InvariantCulture, " - {0} ({1}, org {2}) CT QL {3} type {4}, gas {5}%",
                state.OrganizationName, SideName(state.Side), state.OrganizationId, state.ControllerQuality, state.FieldType(Rules),
                GasSchedule.Percent(gas));
            if (!detailed)
                return text.ToString();
            if (state.PlantedAtUtc is { } planted)
            {
                DateTime? penalty = state.PenaltyUntil(Rules);
                DateTime next = GasSchedule.NextChange(planted, site.Timing, penalty, now, Rules);
                text.AppendFormat(CultureInfo.InvariantCulture, "\nPlanted {0:yyyy-MM-dd HH:mm:ss} UTC; gas changes {1:HH:mm:ss} UTC", planted, next);
                if (penalty is { } until && until > now)
                    text.AppendFormat(CultureInfo.InvariantCulture, "; attack penalty until {0:HH:mm:ss} UTC", until);
            }
            else
            {
                text.Append("\nController still being planted.");
            }

            text.AppendFormat(CultureInfo.InvariantCulture, "\nShield {0}; towers {1} (+ controller) of {2}",
                state.IsShieldDisabled(now, site.Timing, Rules) ? "DOWN" : "up", state.TowerCount, Rules.MaxTowersPerSite);
            foreach (LandControlTower tower in state.Towers)
                text.AppendFormat(CultureInfo.InvariantCulture, "\n  #{0} {1} QL {2} by {3}{4} at ({5:0},{6:0})", tower.TowerId,
                    FamilyOf(tower.ItemLowId), tower.Quality, tower.PlantedBy, tower.Pending ? " pending" : string.Empty, tower.X, tower.Z);
            return text.ToString();
        }

        /// <summary>GM <c>.tower release</c>: frees the site the GM stands in.</summary>
        internal string GmRelease(PlayfieldInstance playfield, Player gm)
        {
            if (!TrySiteAt(playfield, gm, out LandControlSite site))
                return "You are not in a land control area.";
            if (!SiteState(site.PlayfieldId, site.Site).IsOwned)
                return "Nobody holds this site.";
            Queue(site.Key, () =>
            {
                if (_store.Release(site.PlayfieldId, site.Site) is { } released)
                    Publish(released);
            });
            return "Site " + site.Site + " '" + site.Name + "' is being released.";
        }
    }
}
