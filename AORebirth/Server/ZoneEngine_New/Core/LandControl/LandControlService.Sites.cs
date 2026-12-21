namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using SiteEntry = LostEden.Protocol.Messages.N3Messages.LandControlSite;

    /// <summary>
    /// The planet-wide tower field view for updated clients (<see cref="LandControlSitesMessage"/>): after a client's
    /// hello it is sent every site of its planet (Rubi-Ka or the Shadowlands, by the playfield it stands in), one
    /// playfield per message, with each Control Tower's position, QL, owner, gas and the seconds to the gas's next
    /// change; after that, each site that changes, alone, whatever playfield the client is in. A site switched off in
    /// LandControl.json (Enabled false) is sent closed (<see cref="SiteEntry.DisabledFlag"/>), so the client draws its
    /// district as ground where nothing may stand and leaves it off the planet map. Every instance builds the
    /// view from its own cache of every site (the database is the authority, <see cref="Sync"/> follows other
    /// instances' changes), so a client sees the whole planet from any zone.
    /// </summary>
    public sealed partial class LandControlService
    {
        /// <summary>What each site was last shown as planet-wide (<see cref="GasCode"/>): a change is sent to every viewer.</summary>
        readonly ConcurrentDictionary<(int, int), int> _siteGasShown = new();

        /// <summary>Whether <paramref name="playfieldId"/> is in the Shadowlands, by its metadata (no metadata: Rubi-Ka).</summary>
        internal bool IsShadowlands(int playfieldId)
            => PlayfieldEntryFlags.ExpansionPlayfield(_gameData.GetPlayfieldMetaData(playfieldId)) == 1;

        /// <summary>Whether <paramref name="player"/> reads land control sites: in play, on an updated client.</summary>
        static bool ReadsSites(Player player, out PlayfieldInstance playfield)
        {
            playfield = null!;
            if (player.Session == null || !player.SpeaksExtendedMessages || player.Playfield is not PlayfieldInstance here || here.IsDisposed)
                return false;
            playfield = here;
            return true;
        }

        /// <summary>
        /// Every site of the player's planet, to a client that said hello: one message per playfield that has sites, the
        /// first with <see cref="LandControlSitesMessage.ClearAllFlag"/>; a planet without sites gets one empty message
        /// that clears what the client held. On the player's tick.
        /// </summary>
        public void SendSites(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!Enabled || !ReadsSites(player, out PlayfieldInstance here))
                return;
            foreach (LandControlSitesMessage message in SitesFor(player, here, DateTime.UtcNow))
                player.Session?.Send(message);
        }

        /// <summary>The messages <see cref="SendSites"/> sends <paramref name="player"/>, standing on <paramref name="here"/>.</summary>
        internal List<LandControlSitesMessage> SitesFor(Player player, PlayfieldInstance here, DateTime nowUtc)
        {
            var messages = new List<LandControlSitesMessage>();
            bool shadowlands = IsShadowlands(here.ResourceId);
            foreach (int playfieldId in _catalog.Sites.Select(s => s.PlayfieldId).Distinct().OrderBy(id => id))
            {
                if (IsShadowlands(playfieldId) != shadowlands)
                    continue;
                List<SiteEntry> entries = _catalog.SitesOn(playfieldId)
                    .Select(s => Entry(s, SiteState(s.PlayfieldId, s.Site), nowUtc, here)).ToList();
                for (int i = 0; i < entries.Count; i += LandControlSitesMessage.MaxSites)
                    messages.Add(new LandControlSitesMessage
                    {
                        Identity = player.Identity,
                        Playfield = playfieldId,
                        // The first chunk replaces the client's list of the playfield; later chunks (more than 64 sites) add to it.
                        Flags = i > 0 ? 0 : LandControlSitesMessage.WholeListFlag | (messages.Count == 0 ? LandControlSitesMessage.ClearAllFlag : 0),
                        Sites = entries.Skip(i).Take(LandControlSitesMessage.MaxSites).ToList(),
                    });
            }

            if (messages.Count == 0)
                messages.Add(new LandControlSitesMessage { Identity = player.Identity, Playfield = here.ResourceId, Flags = LandControlSitesMessage.ClearAllFlag });
            return messages;
        }

        /// <summary>
        /// One site as the client shows it: its field and position (the Control Tower's while one is planted, else the
        /// site's centre), and while planted its owner, QL, gas, seconds to the next gas change and flags. A closed site
        /// (Enabled false) is its field and centre with <see cref="SiteEntry.DisabledFlag"/>, whatever it holds. The controller's
        /// SimpleChar is named only on the viewer's own playfield (<paramref name="here"/>, whose towers this instance
        /// runs); elsewhere it is 0:0. On <paramref name="here"/>'s tick.
        /// </summary>
        SiteEntry Entry(LandControlSite site, LandControlSiteState state, DateTime nowUtc, PlayfieldInstance here)
        {
            var entry = new SiteEntry
            {
                Id = site.PlayfieldId * 1000 + site.Site,
                Name = (string.IsNullOrWhiteSpace(site.Name) ? site.District : site.Name).Trim(),
                MinQl = site.MinLevel,
                MaxQl = site.MaxLevel,
                X = site.CentreX,
                Z = site.CentreZ,
                SecondsToChange = -1,
            };
            if (!site.Enabled)
            {
                entry.Flags = SiteEntry.DisabledFlag;
                return entry;
            }
            if (!state.IsPlanted || state.PlantedAtUtc is not { } planted || state.Controller is not { } controller)
                return entry;
            entry.X = controller.X;
            entry.Z = controller.Z;
            entry.ControllerQl = state.ControllerQuality;
            entry.OrgId = state.OrganizationId ?? 0;
            entry.OrgName = state.OrganizationName;
            entry.Side = state.Side;
            DateTime? penaltyUntil = state.PenaltyUntil(Rules);
            entry.Gas = (int)state.GasAt(nowUtc, site.Timing, Rules);
            DateTime next = GasSchedule.NextChange(planted, site.Timing, penaltyUntil, nowUtc, Rules);
            entry.SecondsToChange = (int)Math.Max(0, Math.Ceiling((next - nowUtc).TotalSeconds));
            int flags = 0;
            if (penaltyUntil is { } until && until > nowUtc)
                flags |= SiteEntry.AttackPenaltyFlag;
            if (state.IsShieldDisabled(nowUtc, site.Timing, Rules))
                flags |= SiteEntry.ShieldDownFlag;
            entry.Flags = flags;
            if (here.ResourceId == site.PlayfieldId && _fixtures.TryGetValue(here, out PlayfieldTowers? fixtures)
                && fixtures.Towers.TryGetValue(controller.TowerId, out TowerNpc? npc) && !npc.IsDead && npc.Playfield != null)
                entry.Controller = npc.Identity;
            return entry;
        }

        /// <summary>
        /// What <see cref="_siteGasShown"/> records for a site: <see cref="ClosedCode"/> while it is switched off, its gas
        /// while planted, -1 while not. A LandControl.json reload that closes or opens a site moves the code, so the next
        /// gas tick sends the site.
        /// </summary>
        int GasCode(LandControlSite site, LandControlSiteState state, DateTime nowUtc)
            => !site.Enabled ? ClosedCode : state.IsPlanted ? (int)state.GasAt(nowUtc, site.Timing, Rules) : -1;

        /// <summary><see cref="GasCode"/> of a closed site.</summary>
        const int ClosedCode = -2;

        /// <summary>Records every site's gas as shown now, so the first gas tick sends only changes. At start.</summary>
        void PrimeSiteGas()
        {
            DateTime now = DateTime.UtcNow;
            foreach (LandControlSite site in _catalog.Sites)
                _siteGasShown[site.Key] = GasCode(site, SiteState(site.PlayfieldId, site.Site), now);
        }

        /// <summary>
        /// The gas cycle, planet-wide: every site whose gas (or open or closed state) changed since it was last shown goes to
        /// every viewer of its planet.
        /// </summary>
        void SiteGasTick(DateTime nowUtc)
        {
            foreach (LandControlSite site in _catalog.Sites)
            {
                int code = GasCode(site, SiteState(site.PlayfieldId, site.Site), nowUtc);
                if (_siteGasShown.TryGetValue(site.Key, out int shown) && shown == code)
                    continue;
                _siteGasShown[site.Key] = code;
                BroadcastSite(site);
            }
        }

        /// <summary>
        /// A published site change (planted, lost, terminated, attacked, its shield): the site goes to every viewer of its
        /// planet. A closed site shows none of that, so it is not sent again.
        /// </summary>
        void BroadcastSite(LandControlSiteState state)
        {
            if (!_catalog.TryGetSite(state.PlayfieldId, state.Site, out LandControlSite site) || !site.Enabled)
                return;
            _siteGasShown[site.Key] = GasCode(site, state, DateTime.UtcNow);
            BroadcastSite(site);
        }

        /// <summary>
        /// The site, as cached when each message is built, to every updated client on its planet here: on each viewer's
        /// own tick, so the controller's SimpleChar can be named on its playfield. Off the tick.
        /// </summary>
        void BroadcastSite(LandControlSite site)
        {
            if (!Enabled)
                return;
            bool shadowlands = IsShadowlands(site.PlayfieldId);
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (!ReadsSites(player, out PlayfieldInstance here) || IsShadowlands(here.ResourceId) != shadowlands)
                    continue;
                Dispatch(player, () =>
                {
                    if (!ReadsSites(player, out PlayfieldInstance now))
                        return;
                    player.Session?.Send(new LandControlSitesMessage
                    {
                        Identity = player.Identity,
                        Playfield = site.PlayfieldId,
                        Sites = [Entry(site, SiteState(site.PlayfieldId, site.Site), DateTime.UtcNow, now)],
                    });
                });
            }
        }
    }
}
