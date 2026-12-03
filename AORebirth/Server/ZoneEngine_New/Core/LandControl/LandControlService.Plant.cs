namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Organizations;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    public sealed partial class LandControlService
    {
        /// <summary>
        /// The tower build refusals' LDB 507 texts (aodb text.mdb category 507; Gamecode.dll 0x10129965 maps the client's
        /// result bits to these keys).
        /// </summary>
        internal static class BuildText
        {
            public const int Category = 507;
            /// <summary>"You have successfully built a new tower."</summary>
            public const int Built = 173058612;
            /// <summary>"Land control is not allowed in this district."</summary>
            public const int NoLandControl = 77694884;
            /// <summary>"You are trying to build too close to another tower."</summary>
            public const int TooClose = 119666357;
            /// <summary>"You cannot place a tower here. The area of effect from this tower overlaps with 3 other effects. Move to another spot."</summary>
            public const int TooManyEffects = 236429923;
            /// <summary>"The area is unstable. You cannot build a tower now."</summary>
            public const int Unstable = 19058661;
            /// <summary>"You need to be a member of an organization to build a tower."</summary>
            public const int NotMember = 45410946;
            /// <summary>"You can not place a tower here. Another organization controls this area."</summary>
            public const int OtherOrganization = 96322805;
            /// <summary>"Your organization rank does not allow you to build a controller."</summary>
            public const int RankTooLow = 112571019;
            /// <summary>"You can not place a tower here, as your organization has no controller in this area."</summary>
            public const int NoController = 77073173;
            /// <summary>"You must have the "Notum Wars" booster pack installed to build landcontrol towers."</summary>
            public const int NeedsExpansion = 227013842;
            /// <summary>"There already is a controller in this area. Destroy that first to place another."</summary>
            public const int AlreadyController = 204107045;
            /// <summary>"The Quality Level of the Controller is outside the level range of this area! The lowest ... %u and the highest %u."</summary>
            public const int ControllerLevel = 99004953;
            /// <summary>"This position is not suitable for placing a tower."</summary>
            public const int BadPosition = 115922734;
            /// <summary>"No more towers can be built in this area."</summary>
            public const int TowerLimit = 91048564;
            /// <summary>"Your organization can't have any more active controllers."</summary>
            public const int ControllerLimit = 246682036;
            /// <summary>"Your organization can't have any more controllers of this type."</summary>
            public const int ControllerTypeLimit = 68317620;
            /// <summary>"You can not settle any more permanent towers at your level."</summary>
            public const int PersonalLimit = 107062452;
            /// <summary>"You can't build a tower that is outside the level range of this district."</summary>
            public const int DistrictLevel = 88758034;
            /// <summary>"You don't meet the skill requirement to build another controller."</summary>
            public const int SkillCheck = 100446316;
            /// <summary>"Your organization has just lost the area, and must wait %u %s before you can place another controller here."</summary>
            public const int LostAreaWait = 117310593;
            /// <summary>"minutes"</summary>
            public const int Minutes = 67488435;
            /// <summary>"Oops. An unknown error occured while placing this tower."</summary>
            public const int UnknownError = 166313474;

            /// <summary>"The defense shield is not enabled."</summary>
            public const int ShieldNotEnabled = 64087156;
            /// <summary>"The defense shield disabler item will have to be of at least the Quality Level of the controller in this district."</summary>
            public const int DisablerQuality = 35264956;
            /// <summary>"You are too high level to engage in a fight with this tower."</summary>
            public const int TooHighLevel = 73417228;
            /// <summary>"This item has to be used in a district with a controller belonging to another organization."</summary>
            public const int NeedsOtherController = 178651879;
            /// <summary>"This item is not usable in 75% suppression gas."</summary>
            public const int Not75Gas = 180544675;
        }

        // ------------------------------------------------------------------------------------------------ planting

        /// <summary>CharacterAction 0xAF: the client asks for a tower item's build check list (Gamecode.dll N3Msg_RequestChecklist 0x10029668).</summary>
        public const CharacterActionType ChecklistAction = (CharacterActionType)0xAF;

        /// <summary>
        /// OnUse LandControlCreate (53173) of a tower item: plant it where the planter stands. On the tick. True when the
        /// request was accepted (the item is taken later, once the place is reserved).
        /// </summary>
        public bool Plant(Player player, Item item, Identity slot)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            if (!Enabled || player.Session == null || player.IsDead || player.IsPersistenceQuarantined
                || player.Playfield is not PlayfieldInstance playfield)
                return false;

            if (!TryBuildRequest(player, item, out TowerPlacementRequest request))
                return false;
            if (!TrySiteAt(playfield, player, out LandControlSite site))
            {
                SendBuild(player, BuildText.NoLandControl);
                return false;
            }

            // One item plants one tower, from the main inventory; a stack would be retired whole.
            if (slot.Type != IdentityType.Inventory || !player.Inventory.IsHydrated
                || !player.Inventory.Inventory.Content.TryGetValue(slot.Instance, out Item? held) || !ReferenceEquals(held, item)
                || item.StackCount != 1 || item.Locked || item.InstanceId <= 0 || _trades.TryGetSession(player, out _))
            {
                SendText(player, "The tower item must be in your inventory (one item, not a stack).");
                return false;
            }

            TowerBuildRefusal refusals = CheckOnTick(request, site);
            if (refusals != TowerBuildRefusal.None)
            {
                SendRefusal(player, site, refusals);
                return false;
            }

            if (!BeginWork(player))
            {
                SendText(player, "Your earlier tower request is still being handled.");
                return false;
            }

            int instanceId = item.InstanceId;
            ControllerPermission permission = ControllerPermissionFromRows();
            Queue(site.Key, () =>
            {
                TowerReserveResult reserved;
                try
                {
                    reserved = _store.ReserveTower(site, request, FamilyOf, Rules, permission);
                }
                catch
                {
                    EndWork(player);
                    Dispatch(player, () => SendBuild(player, BuildText.UnknownError));
                    throw;
                }

                if (!reserved.Reserved)
                {
                    EndWork(player);
                    Refresh(site.PlayfieldId, site.Site);
                    Dispatch(player, () => SendRefusal(player, site, reserved.Refusals));
                    return;
                }

                Publish(reserved.State!);
                long towerId = reserved.TowerId;
                DispatchOrElse(player, () => TakeTowerItem(player, site, towerId, slot, instanceId),
                    () => AbandonTower(player, site, towerId), TickStepTimeout);
            });
            return true;
        }

        /// <summary>
        /// The build check list (CharacterAction 0xAF, the Tower Build Menu's item slot): every refusal the item would meet
        /// here, told as the first one, or the success text. On the tick.
        /// </summary>
        public void CheckBuild(Player player, Identity itemIdentity)
        {
            if (!Enabled || player.Session == null || player.Playfield is not PlayfieldInstance playfield
                || !player.Inventory.IsHydrated || !player.Inventory.TryGetUseItem(itemIdentity, out Item? item) || item == null)
                return;
            if (!TryBuildRequest(player, item, out TowerPlacementRequest request))
                return;
            if (!TrySiteAt(playfield, player, out LandControlSite site))
            {
                SendBuild(player, BuildText.NoLandControl);
                return;
            }

            TowerBuildRefusal refusals = CheckOnTick(request, site);
            if (refusals == TowerBuildRefusal.None)
                SendText(player, "A tower can be built here.");
            else
                SendRefusal(player, site, refusals);
        }

        /// <summary>Requirement operator IsTowerCreateAllowed (80): the client always passes it; the plant itself tells why it can not.</summary>
        public bool IsTowerCreateAllowed(Player player) => Enabled && player.Playfield is PlayfieldInstance;

        bool TryBuildRequest(Player player, Item item, out TowerPlacementRequest request)
        {
            request = null!;
            int towerType = item.GetStat(CharacterStat.TowerType);
            if (towerType <= 0 || towerType == Cities.CityService.AnySide)
                return false;
            // A tower is its item's NPC template: an item whose hash has none would plant a site row nothing stands on.
            if (!TryTowerTemplate(item.LowId, item.Quality, out _, out int npcHash, out _))
            {
                _logger.Warn("Land control tower item has no NPC template item=" + item.LowId + " hash=" + (CityHashText(npcHash) ?? "none"));
                SendBuild(player, BuildText.UnknownError);
                return false;
            }

            int organizationId = player.Organization?.Id ?? 0;
            bool mayPlantController = organizationId > 0
                && _organizations.TryGetStanding(organizationId, player.Identity.Instance, out GoverningForm form, out int rank, out bool leader)
                && Rules.CanPlantController(form, rank, leader);
            request = new TowerPlacementRequest(
                player.Identity.Instance,
                player.Stats.GetOrOne(CharacterStat.Level),
                player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base),
                organizationId,
                mayPlantController,
                towerType,
                item.LowId,
                item.HighId,
                item.Quality,
                FamilyOf(item.LowId),
                (float)player.Position.x,
                (float)player.Position.y,
                (float)player.Position.z);
            return true;
        }

        /// <summary>
        /// The build rules against the cache, and where the tower would stand: on a placeable tile of the client's land
        /// control map (BadPosition otherwise). The store checks the rules again under its locks; the ground does not move.
        /// </summary>
        TowerBuildRefusal CheckOnTick(TowerPlacementRequest request, LandControlSite site)
        {
            TowerBuildRefusal refusals = TowerPlacement.Check(request, site, SiteState(site.PlayfieldId, site.Site), SitesOf(request.OrganizationId),
                TowersOf(request.CharacterId), FamilyOf, Rules, DateTime.UtcNow);
            if (!_catalog.CanPlaceTowerAt(site.PlayfieldId, request.X, request.Z))
                refusals |= TowerBuildRefusal.BadPosition;
            return refusals;
        }

        /// <summary>The controller rank rule from a member's stored row, for the store's transaction.</summary>
        ControllerPermission ControllerPermissionFromRows()
        {
            OrganizationRules organizations = _gameData.Organizations;
            LandControlRules rules = Rules;
            return (form, storedRank, isLeader) =>
                organizations.Enabled
                && rules.CanPlantController(organizations.FormOf(form), organizations.EffectiveRank(form, storedRank, isLeader), isLeader);
        }

        /// <summary>
        /// On the planter's tick, the place reserved: the tower item is retired (memory now, its row in the planter's lane),
        /// and the tower is confirmed in the lane behind that retire. An item no longer where it was gives the place up.
        /// </summary>
        void TakeTowerItem(Player player, LandControlSite site, long towerId, Identity slot, int instanceId)
        {
            Container page = player.Inventory.Inventory;
            bool committed = false;
            if (!player.IsPersistenceQuarantined && player.Session != null && !_trades.TryGetSession(player, out _)
                && page.Content.TryGetValue(slot.Instance, out Item? item) && item.InstanceId == instanceId && !item.Locked
                && item.StackCount == 1)
            {
                var graveyard = new Identity { Type = IdentityType.None, Instance = player.Identity.Instance };
                committed = _inventory.TryCommit(player,
                    [new InventoryRowChange(item, graveyard, item.InstanceId, item.StackCount, Retired: true)],
                    () => page.Content.TryGetValue(slot.Instance, out Item? current) && ReferenceEquals(current, item)
                        && item.InstanceId == instanceId && !item.Locked && item.StackCount == 1,
                    () =>
                    {
                        page.Content.Remove(slot.Instance);
                        player.Session?.Send(new CharacterActionMessage
                        {
                            Identity = player.Identity, Action = CharacterActionType.DeleteItem, Target = slot
                        });
                    });
            }

            if (!committed)
            {
                AbandonTower(player, site, towerId);
                SendText(player, "The tower item must be in your inventory.");
                return;
            }

            // Behind the retire in the same lane: the tower never stands while its item is still stored.
            _flush.Enqueue(player, () =>
            {
                bool confirmed;
                try
                {
                    confirmed = _store.ConfirmTower(site.PlayfieldId, site.Site, towerId);
                }
                finally
                {
                    EndWork(player);
                }

                if (!confirmed)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                        "Land control tower reservation gone before its item was confirmed site={0} tower={1} character={2}",
                        site, towerId, player.Identity.Instance));
                    Dispatch(player, () => SendBuild(player, BuildText.UnknownError));
                }
                else
                {
                    _logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "Land control tower planted site={0} tower={1} character={2}", site, towerId, player.Identity.Instance));
                    Dispatch(player, () => SendBuild(player, BuildText.Built));
                }

                Refresh(site.PlayfieldId, site.Site);
            });
        }

        void AbandonTower(Player player, LandControlSite site, long towerId)
        {
            Queue(site.Key, () =>
            {
                try
                {
                    Publish(_store.AbandonTower(site.PlayfieldId, site.Site, towerId));
                }
                finally
                {
                    EndWork(player);
                }
            });
        }

        // ------------------------------------------------------------------------------------------------ feedback

        static void SendBuild(Player player, int id, params object[] args)
            => ClientFeedback.SendFormattedInCategory(player, BuildText.Category, id, args);

        void SendRefusal(Player player, LandControlSite site, TowerBuildRefusal refusals)
        {
            switch (TowerPlacement.First(refusals))
            {
                case TowerBuildRefusal.NoLandControl:
                case TowerBuildRefusal.Disabled:
                    SendBuild(player, BuildText.NoLandControl);
                    break;
                case TowerBuildRefusal.TooClose: SendBuild(player, BuildText.TooClose); break;
                case TowerBuildRefusal.TooManyEffects: SendBuild(player, BuildText.TooManyEffects); break;
                case TowerBuildRefusal.Unstable: SendBuild(player, BuildText.Unstable); break;
                case TowerBuildRefusal.NotMember: SendBuild(player, BuildText.NotMember); break;
                case TowerBuildRefusal.OtherOrganization: SendBuild(player, BuildText.OtherOrganization); break;
                case TowerBuildRefusal.RankTooLow: SendBuild(player, BuildText.RankTooLow); break;
                case TowerBuildRefusal.NoController: SendBuild(player, BuildText.NoController); break;
                case TowerBuildRefusal.NeedsExpansion: SendBuild(player, BuildText.NeedsExpansion); break;
                case TowerBuildRefusal.AlreadyController: SendBuild(player, BuildText.AlreadyController); break;
                case TowerBuildRefusal.ControllerLevel: SendBuild(player, BuildText.ControllerLevel, site.MinLevel, site.MaxLevel); break;
                case TowerBuildRefusal.BadPosition: SendBuild(player, BuildText.BadPosition); break;
                case TowerBuildRefusal.TowerLimit: SendBuild(player, BuildText.TowerLimit); break;
                case TowerBuildRefusal.ControllerLimit: SendBuild(player, BuildText.ControllerLimit); break;
                case TowerBuildRefusal.ControllerTypeLimit: SendBuild(player, BuildText.ControllerTypeLimit); break;
                case TowerBuildRefusal.PersonalLimit: SendBuild(player, BuildText.PersonalLimit); break;
                case TowerBuildRefusal.DistrictLevel: SendBuild(player, BuildText.DistrictLevel); break;
                case TowerBuildRefusal.SkillCheck: SendBuild(player, BuildText.SkillCheck); break;
                case TowerBuildRefusal.UniqueTower: SendText(player, "You already own a tower of this kind."); break;
                case TowerBuildRefusal.DefenceShield:
                    SendText(player, "The defense shield of this area is down. No towers can be built until the suppression gas returns to 75%.");
                    break;
                case TowerBuildRefusal.Flying: SendText(player, "You can not build a tower while flying."); break;
                case TowerBuildRefusal.ReplantDelay:
                    LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
                    DateTime ends = TowerPlacement.ReplantBlockedUntil(state, player.Organization?.Id ?? 0,
                        player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base), Rules) ?? DateTime.UtcNow;
                    int minutes = Math.Max(1, (int)Math.Ceiling((ends - DateTime.UtcNow).TotalMinutes));
                    SendText(player, string.Format(CultureInfo.InvariantCulture,
                        "This area was lost recently. You must wait {0} minutes before a controller can be placed here.", minutes));
                    break;
                default:
                    SendBuild(player, BuildText.UnknownError);
                    break;
            }
        }
    }
}
