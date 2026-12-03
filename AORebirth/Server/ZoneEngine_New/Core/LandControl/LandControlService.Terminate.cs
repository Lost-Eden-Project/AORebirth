namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Globalization;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    public sealed partial class LandControlService
    {
        /// <summary>"You volunteered to remove your controller from this area. You will have to wait %u %s before you can place another controller here." (507)</summary>
        const int TerminatedText = 206524449;

        /// <summary>
        /// /tower terminate: the owners take their own controller (and so every tower of the site) down where the player
        /// stands. Retail: only by the ranks that may plant a controller, only in the first hour after the site's 5% gas
        /// ends; the organization may not plant there for 2 hours and its side for 1; the loss is announced to everyone.
        /// On the tick.
        /// </summary>
        public void Terminate(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!Enabled || player.Session == null || player.IsDead || player.Playfield is not PlayfieldInstance playfield)
                return;
            if (!TrySiteAt(playfield, player, out LandControlSite site))
            {
                SendBuild(player, BuildText.NoLandControl);
                return;
            }

            int organizationId = player.Organization?.Id ?? 0;
            LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
            if (organizationId <= 0 || !state.IsPlanted || state.OrganizationId != organizationId)
            {
                SendText(player, "Your organization has no controller in this area.");
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (!state.InTerminateWindow(now, site.Timing, Rules))
            {
                SendText(player, TerminateWindowText(state, site, now));
                return;
            }

            if (!BeginWork(player))
                return;
            int characterId = player.Identity.Instance;
            string organizationName = player.Organization?.Name ?? state.OrganizationName;
            int side = state.Side;
            ControllerPermission permission = ControllerPermissionFromRows();
            Queue(site.Key, () =>
            {
                TowerTerminateResult result;
                try
                {
                    result = _store.Terminate(site, organizationId, characterId, Rules, permission);
                }
                finally
                {
                    EndWork(player);
                }

                if (result.State != null)
                    Publish(result.State);
                switch (result.Status)
                {
                    case TowerTerminateStatus.Terminated:
                        _logger.Info(string.Format(CultureInfo.InvariantCulture, "Land control controller terminated site={0} org={1} character={2}",
                            site, organizationId, characterId));
                        Dispatch(player, () => SendBuild(player, TerminatedText, Rules.TerminatorReplantDelayMinutes,
                            new ClientFeedback.TextReference(BuildText.Category, BuildText.Minutes)));
                        TellOrganization(organizationId, string.Format(CultureInfo.InvariantCulture,
                            "{0} terminated your organization's controller in {1} ({2}).", player.Name, site.Name, PlayfieldName(site.PlayfieldId)));
                        AnnounceOutcome(string.Format(CultureInfo.InvariantCulture, "Notum Wars Update: The {0} organization {1} lost their base in {2}.",
                            SideName(side), organizationName, PlayfieldName(site.PlayfieldId)));
                        break;
                    case TowerTerminateStatus.RankTooLow:
                        Dispatch(player, () => SendBuild(player, BuildText.RankTooLow));
                        break;
                    case TowerTerminateStatus.OutsideWindow when result.State != null:
                        Dispatch(player, () => SendText(player, TerminateWindowText(result.State, site, DateTime.UtcNow)));
                        break;
                    default:
                        Dispatch(player, () => SendText(player, "Your organization has no controller in this area."));
                        break;
                }
            });
        }

        /// <summary>When the owners may terminate next: the first hour of the site's next 75% that follows a 5% of this controller.</summary>
        string TerminateWindowText(LandControlSiteState state, LandControlSite site, DateTime nowUtc)
        {
            string when = string.Empty;
            if (state.PlantedAtUtc is { } planted)
            {
                int start = GasSchedule.CycleStartSecondOfDay(planted, site.Timing, Rules);
                DateTime next = nowUtc.Date.AddSeconds(start);
                while (next <= nowUtc || next <= planted)
                    next = next.AddDays(1);
                when = string.Format(CultureInfo.InvariantCulture, " The next chance is at {0:HH:mm} UTC.", next);
            }

            return string.Format(CultureInfo.InvariantCulture,
                "A controller can only be terminated during the first {0} hour(s) after the area's 5% suppression gas ends.{1}",
                Rules.TerminateWindowHours, when);
        }
    }
}
