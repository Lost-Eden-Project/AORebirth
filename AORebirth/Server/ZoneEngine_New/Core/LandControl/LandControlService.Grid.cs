namespace ZoneEngine_New.Core.LandControl
{
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// One tower field the Grid's Exit to Controller offers an organization: the site and its standing control tower, as
    /// retail's row names it (the district, the controller's QL and the field type).
    /// </summary>
    internal sealed record GridTowerSite(LandControlSite Site, LandControlTower Controller, int ControllerQuality, int FieldType);

    public sealed partial class LandControlService
    {
        /// <summary>
        /// The tower fields <paramref name="organizationId"/> holds with a standing control tower, by this instance's cache,
        /// in playfield and site order: the Grid's Exit to Controller lists them.
        /// </summary>
        internal IReadOnlyList<GridTowerSite> GridSites(int organizationId)
        {
            if (!Enabled || organizationId <= 0)
                return [];
            var sites = new List<GridTowerSite>();
            foreach (LandControlSiteState state in SitesOf(organizationId).OrderBy(s => s.PlayfieldId).ThenBy(s => s.Site))
                if (TryGridSite(state, organizationId, out GridTowerSite site))
                    sites.Add(site);
            return sites;
        }

        /// <summary>
        /// The site as it is now, if <paramref name="organizationId"/> still holds it with the same standing control tower:
        /// a Grid answer only lands beside the controller that was offered.
        /// </summary>
        internal bool TryGridSite(int organizationId, int playfieldId, int site, long controllerId, out GridTowerSite current)
        {
            current = null!;
            return Enabled && organizationId > 0 && TryGridSite(SiteState(playfieldId, site), organizationId, out current)
                && current.Controller.TowerId == controllerId;
        }

        bool TryGridSite(LandControlSiteState state, int organizationId, out GridTowerSite site)
        {
            site = null!;
            if (state.OrganizationId != organizationId || !state.IsPlanted || state.Controller is not { Pending: false } controller
                || !_catalog.TryGetSite(state.PlayfieldId, state.Site, out LandControlSite definition) || !definition.Enabled)
                return false;
            site = new GridTowerSite(definition, controller, state.ControllerQuality, state.FieldType(_catalog.Rules));
            return true;
        }
    }
}
