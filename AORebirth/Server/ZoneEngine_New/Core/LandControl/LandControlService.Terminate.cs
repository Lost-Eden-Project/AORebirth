namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Globalization;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Playfield;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    public sealed partial class LandControlService
    {
        /// <summary>"You volunteered to remove your controller from this area. You will have to wait %u %s before you can place another controller here." (507)</summary>
        const int TerminatedText = 206524449;

        /// <summary>
        /// An updated client's land control action (<see cref="LandControlActionMessage"/>): terminate names the Control
        /// Tower NPC's own identity (never its far-away dummy). Every outcome is answered with a
        /// <see cref="LandControlResultMessage"/> after the same chat line the site's own terminate gives. On the tick.
        /// </summary>
        public void HandleAction(Player player, LandControlActionMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (message.Action != LandControlAction.Terminate)
            {
                Answer(player, message.Action, LandControlResult.CannotUse);
                return;
            }

            Terminate(player, message.Tower, answer: true);
        }

        /// <summary>
        /// The ChatCmd <c>/tower terminate</c> a client sends with the selected tower as its target: the same rules as
        /// <see cref="HandleAction"/> (the real Control Tower NPC, the player in its area, an owning rank in the window),
        /// answered with the chat lines only. On the tick.
        /// </summary>
        public void TerminateTarget(Player player, Identity tower) => Terminate(player, tower, answer: false);

        /// <summary>
        /// /tower terminate: the owners take their own controller (and so every tower of the site) down where the player
        /// stands. Retail: only by the ranks that may plant a controller, only in the first hour after the site's 5% gas
        /// ends; the organization may not plant there for 2 hours and its side for 1; the loss is announced to everyone.
        /// On the tick.
        /// </summary>
        public void Terminate(Player player) => Terminate(player, tower: null, answer: false);

        /// <summary>
        /// Terminate where the player stands, or the Control Tower a client names: that tower must be the controller of the
        /// site the player stands in. With <paramref name="answer"/> a client action is also answered with its result.
        /// </summary>
        void Terminate(Player player, Identity? tower, bool answer)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!Enabled || player.Session == null || player.IsDead || player.Playfield is not PlayfieldInstance playfield)
            {
                if (answer)
                    Answer(player, LandControlAction.Terminate, LandControlResult.CannotUse);
                return;
            }

            LandControlSite site;
            if (tower is { } named)
            {
                if (!TryControllerSite(playfield, named, out site))
                {
                    SendText(player, "That is not a Control Tower.");
                    Answer(player, LandControlAction.Terminate, LandControlResult.NotAControlTower);
                    return;
                }

                if (!TrySiteAt(playfield, player, out LandControlSite standing) || standing.Key != site.Key)
                {
                    SendText(player, "You must stand in the Control Tower's area to terminate it.");
                    Answer(player, LandControlAction.Terminate, LandControlResult.TooFar);
                    return;
                }
            }
            else if (!TrySiteAt(playfield, player, out site))
            {
                SendBuild(player, BuildText.NoLandControl);
                return;
            }

            int organizationId = player.Organization?.Id ?? 0;
            LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
            if (organizationId <= 0 || !state.IsPlanted || state.OrganizationId != organizationId)
            {
                SendText(player, "Your organization has no controller in this area.");
                if (answer)
                    Answer(player, LandControlAction.Terminate, LandControlResult.NotYourOrganization);
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (!state.InTerminateWindow(now, site.Timing, Rules))
            {
                SendText(player, TerminateWindowText(state, site, now));
                if (answer)
                    Answer(player, LandControlAction.Terminate, LandControlResult.NotNow);
                return;
            }

            if (!BeginWork(player))
            {
                if (answer)
                    Answer(player, LandControlAction.Terminate, LandControlResult.CannotUse);
                return;
            }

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
                        Dispatch(player, () =>
                        {
                            SendBuild(player, TerminatedText, Rules.TerminatorReplantDelayMinutes,
                                new ClientFeedback.TextReference(BuildText.Category, BuildText.Minutes));
                            if (answer)
                                Answer(player, LandControlAction.Terminate, LandControlResult.Done);
                        });
                        TellOrganization(organizationId, string.Format(CultureInfo.InvariantCulture,
                            "{0} terminated your organization's controller in {1} ({2}).", player.Name, site.Name, PlayfieldName(site.PlayfieldId)));
                        AnnounceOutcome(string.Format(CultureInfo.InvariantCulture, "Notum Wars Update: The {0} organization {1} lost their base in {2}.",
                            SideName(side), organizationName, PlayfieldName(site.PlayfieldId)));
                        break;
                    case TowerTerminateStatus.RankTooLow:
                        Dispatch(player, () =>
                        {
                            SendBuild(player, BuildText.RankTooLow);
                            if (answer)
                                Answer(player, LandControlAction.Terminate, LandControlResult.RankTooLow);
                        });
                        break;
                    case TowerTerminateStatus.OutsideWindow when result.State != null:
                        Dispatch(player, () =>
                        {
                            SendText(player, TerminateWindowText(result.State, site, DateTime.UtcNow));
                            if (answer)
                                Answer(player, LandControlAction.Terminate, LandControlResult.NotNow);
                        });
                        break;
                    default:
                        Dispatch(player, () =>
                        {
                            SendText(player, "Your organization has no controller in this area.");
                            if (answer)
                                Answer(player, LandControlAction.Terminate, LandControlResult.NotYourOrganization);
                        });
                        break;
                }
            });
        }

        /// <summary>
        /// The site whose standing controller <paramref name="tower"/> is: the real Control Tower NPC on the player's
        /// playfield, never the dummy (<see cref="ProxyIdentity"/>) a client draws for it far away. False for any other
        /// identity, another tower type, or a controller the site no longer has.
        /// </summary>
        bool TryControllerSite(PlayfieldInstance playfield, Identity tower, out LandControlSite site)
        {
            site = null!;
            if (playfield.GetService<DynelRegistry>() is not { } dynels || !dynels.TryGet(tower, out Dynel? dynel)
                || dynel is not TowerNpc { IsController: true, IsDead: false, Retired: false } npc || !ReferenceEquals(npc.Service, this)
                || npc.PlayfieldId != playfield.ResourceId)
                return false;
            LandControlSiteState state = SiteState(npc.PlayfieldId, npc.Site);
            if (!state.IsPlanted || state.Controller?.TowerId != npc.TowerId)
                return false;
            foreach (LandControlSite candidate in _catalog.SitesOn(playfield.ResourceId))
                if (candidate.Site == npc.Site)
                {
                    site = candidate;
                    return true;
                }

            return false;
        }

        /// <summary>How a client's land control action went, to a client that reads it (it said hello). Its chat line went already.</summary>
        static void Answer(Player player, LandControlAction action, LandControlResult result)
        {
            if (!player.SpeaksExtendedMessages)
                return;
            player.Session?.Send(new LandControlResultMessage
            {
                Identity = player.Identity,
                Action = action,
                Result = result,
                Text = string.Empty,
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
