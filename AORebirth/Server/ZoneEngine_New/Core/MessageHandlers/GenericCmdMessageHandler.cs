namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;

    public sealed class GenericCmdMessageHandler : IMessageHandler<GenericCmdMessage>
    {
        private readonly IInventoryRepository _inventoryRepository;
        private readonly IItemBuilder _items;
        private readonly Quests.Dungeons.QuestDungeonService? _dungeons;
        private readonly Quests.Dungeons.Static.StaticDungeonService? _staticDungeons;
        private readonly Tradeskills.TradeskillService? _tradeskills;

        public GenericCmdMessageHandler(IInventoryRepository inventoryRepository, IItemBuilder items,
            Quests.Dungeons.QuestDungeonService? dungeons = null,
            Tradeskills.TradeskillService? tradeskills = null,
            Quests.Dungeons.Static.StaticDungeonService? staticDungeons = null)
        {
            _dungeons = dungeons;
            _staticDungeons = staticDungeons;
            _tradeskills = tradeskills;
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            ArgumentNullException.ThrowIfNull(items);
            _inventoryRepository = inventoryRepository;
            _items = items;
        }

        public Type MessageBodyType => typeof(GenericCmdMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((GenericCmdMessage)body, session);
        }

        public void Handle(GenericCmdMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            Player? player = session.Player;
            if (session.State != SessionState.InPlay)
            {
                player?.Logger.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GenericCmd ignored: session not InPlay state={0} action={1}({2}) target={3}",
                        session.State,
                        message.Action,
                        (int)message.Action,
                        FormatTargets(message)));
                return;
            }

            if (player == null || player.IsDead || player.IsPersistenceQuarantined
                || !ReferenceEquals(player.Session, session) || message.Identity != player.Identity)
            {
                player?.Logger.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GenericCmd ignored: player={0} dead={1} action={2}({3}) target={4}",
                        player == null ? "null" : player.Identity.Instance.ToString(CultureInfo.InvariantCulture),
                        player?.IsDead,
                        message.Action,
                        (int)message.Action,
                        FormatTargets(message)));
                return;
            }

            Playfield? playfield = player.Playfield;
            if (playfield == null)
            {
                Deny(session, message, player, "playfield is null");
                return;
            }

            player.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd recv char={0} n3={1} action={2}({3}) temp1={4} count={5} temp4={6} user={7} targets={8}",
                    player.Identity.Instance,
                    message.Identity,
                    message.Action,
                    (int)message.Action,
                    message.Temp1,
                    message.Count,
                    message.Temp4,
                    message.User,
                    FormatTargets(message)));

            LogUtil.Debug(
                DebugInfoDetail.Network,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd action={0}({1}) target={2} character={3}",
                    message.Action,
                    (int)message.Action,
                    FormatTargets(message),
                    player.Identity.Instance));

            // Before anything is used, dropped on something or opened: fear leaves the player nothing to do.
            if (player.IsFeared)
            {
                Deny(session, message, player, "feared");
                return;
            }

            switch (message.Action)
            {
                case GenericCmdAction.Use:
                    HandleUse(message, session, player, playfield);
                    break;

                case GenericCmdAction.UseItemOnItem:
                    if (message.Source is not { } source)
                    {
                        Deny(session, message, player, "missing item slot");
                        break;
                    }
                    // An item is never used on itself.
                    if (source == message.Target)
                    {
                        Deny(session, message, player, "item used on itself");
                        break;
                    }
                    if (_dungeons != null)
                    {
                        bool committed = _dungeons.TryUseGeneratedMissionItem(player, source, message.Target, out bool handled);
                        if (handled)
                        {
                            // Retail action 5 acknowledges the original source slot and exact target unchanged.
                            if (committed)
                            {
                                player.BreakSneak();
                                Acknowledge(session, message, Identity.None);
                            }
                            else if (!player.IsPersistenceQuarantined && session.State == SessionState.InPlay)
                                Deny(session, message, player, "accepted mission item/target is not eligible");
                            break;
                        }
                    }
                    if (TryGetBreakAndEnter(player, playfield, source, message.Target, out IBreakAndEnterTarget lockable, out _))
                    {
                        // A pick that opens the lock gets "Lockpicking successful." from the server (the client has no
                        // success text of its own) and the ack; a failed pick (0x65, "Lockpicking failed.") is refused.
                        // Every lock, door or chest, is a Breaking and Entry contest; the pick only has to be in hand.
                        int rating = player.Stats.GetOrZero(CharacterStat.BreakingEntry);
                        BreakAndEnterResult picked = lockable.TryBreakAndEnter(player, rating);
                        // Working on a lock gives a sneaker away, whether it opens or not.
                        if (picked is BreakAndEnterResult.Unlocked or BreakAndEnterResult.Failed)
                            player.BreakSneak();
                        switch (picked)
                        {
                            case BreakAndEnterResult.Unlocked:
                                ClientFeedback.Send(player, ClientFeedback.LockpickingSuccessful);
                                Acknowledge(session, message, message.Target);
                                break;
                            case BreakAndEnterResult.Failed:
                                Deny(session, message);
                                break;
                            default:
                                Deny(session, message, player, "break and enter target is not locked or out of reach");
                                break;
                        }
                    }
                    else if (_dungeons?.TryDuplicate(player, source, message.Target) == true)
                        Acknowledge(session, message, message.Target);
                    else if (TryReloadFromDrop(player, source, message.Target, out bool reloaded))
                    {
                        // Ammo dropped on a worn gun (N3Msg_UseItemOnItem, client checks 1006940f): Reload answers it.
                        if (reloaded)
                            Acknowledge(session, message, message.Target);
                        else
                            Deny(session, message);
                    }
                    else if (message.Target.Type == IdentityType.CityController
                             && playfield.GetService<Cities.CityService>() is { } cities
                             && cities.TryRecharge(player, playfield, source, message.Target))
                    {
                        player.BreakSneak();
                        Acknowledge(session, message, message.Target);
                    }
                    else if (TryUseItemOnItem(player, playfield, source, message.Target, out IReadOnlyList<UnmetRequirement>? unmet))
                    {
                        // An item used on a world object gives a sneaker away; one used on another carried item does not.
                        if (message.Target.Type is not (IdentityType.Inventory or IdentityType.Backpack) && !IsWearPage(message.Target.Type))
                            player.BreakSneak();
                        Acknowledge(session, message, message.Target);
                    }
                    else if (_tradeskills != null
                        && _tradeskills.TryCombineDrag(player, source, message.Target) is var combine
                        && combine != Tradeskills.TradeskillService.CombineOutcome.NoRecipe)
                    {
                        // A tradeskill recipe: combined, or refused with its own feedback.
                        if (combine == Tradeskills.TradeskillService.CombineOutcome.Combined)
                            Acknowledge(session, message, message.Target);
                        else
                            Deny(session, message);
                    }
                    else
                    {
                        // Nothing else took the drop: name the checks the player failed.
                        if (unmet != null)
                            RequirementFeedback.SendUnmet(player, unmet);
                        Deny(session, message, player, unmet != null
                            ? "item-on-target requirements not met"
                            : "no accepted item-on-target interaction");
                    }
                    break;

                case GenericCmdAction.UseItemOnCharacter:
                    if (message.Source is not { } itemSlot)
                        Deny(session, message, player, "missing item slot or target character");
                    else if (TryUseItemOnCharacter(player, playfield, itemSlot, message.Target, out string refusal))
                    {
                        player.BreakSneak();
                        Acknowledge(session, message, Identity.None);
                    }
                    else
                        Deny(session, message, player, refusal);
                    break;

                default:
                    player.Logger.Warn(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Deserialized but unhandled GenericCmd action={0}({1}) character={2} targets={3}",
                            message.Action,
                            (int)message.Action,
                            player.Identity.Instance,
                            FormatTargets(message)));
                    Deny(session, message, player, "unhandled action " + message.Action);
                    break;
            }
        }

        void HandleUse(GenericCmdMessage message, IZoneSession session, Player player, Playfield playfield)
        {
            Identity target = message.Target;

            player.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd Use route char={0} targetType={1}({2}/0x{2:X}) inst={3} targetCount={4}",
                    player.Identity.Instance,
                    target.Type,
                    (int)target.Type,
                    target.Instance,
                    message.Source.HasValue ? 2 : 1));

            switch (target.Type)
            {
                case IdentityType.Inventory:
                case IdentityType.WeaponPage:
                case IdentityType.ArmorPage:
                case IdentityType.ImplantPage:
                case IdentityType.SocialPage:
                case IdentityType.Backpack:
                    HandleUseInventoryItem(message, session, player, playfield, target);
                    break;

                // Picking up an open bag: the client asks to close it with a Use on the bag's own container, and opens it
                // again only once the close has been confirmed (without it, it took a close and a second open).
                case IdentityType.Container when player.Inventory.TryGetBackpackPage(target, out Container bag):
                    Item.CloseBackpack(player, bag, target);
                    Acknowledge(session, message, target);
                    break;

                default:
                    player.Logger.Info(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "GenericCmd Use treating {0} as world dynel (not Inventory or a wear page)",
                            target.Type));
                    HandleUseWorldDynel(message, session, player, playfield, target);
                    break;
            }
        }

        void HandleUseInventoryItem(
            GenericCmdMessage message,
            IZoneSession session,
            Player player,
            Playfield playfield,
            Identity target)
        {
            if (!player.Inventory.IsHydrated)
            {
                Deny(session, message, player, "inventory not hydrated");
                return;
            }

            if (!player.Inventory.TryGetUseItem(target, out Item item))
            {
                Deny(
                    session,
                    message,
                    player,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "item not found on page {0} slot={1}. {2}",
                        target.Type,
                        target.Instance,
                        FormatPageSlots(player, target.Type)));
                return;
            }

            player.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd Use inventory item char={0} slot={1}:{2} name={3} low={4} high={5} ql={6} instanceId={7} itemIdentity={8} locked={9} can=0x{10:X} canUse={11} itemClass={12}({13})",
                    player.Identity.Instance,
                    target.Type,
                    target.Instance,
                    item.Name,
                    item.LowId,
                    item.HighId,
                    item.Quality,
                    item.InstanceId,
                    item.Identity,
                    item.Locked,
                    item.GetStat(CharacterStat.Can),
                    item.Can(CanFlags.Use),
                    (ItemClass)item.GetStat(CharacterStat.ItemClass),
                    item.GetStat(CharacterStat.ItemClass)));

            // Equipped items may be used unless the use would spend or destroy them.
            if (target.Type.IsWearPage() && item.DestroysOnUse)
            {
                Modules.ModuleHooks.ActionAttempted(player, AORebirth.Modules.Events.PlayerActionKind.ItemUse, item.LowId,
                    AORebirth.Modules.Events.PlayerActionOutcome.Refused, AORebirth.Modules.Events.ActionRefusal.State, item,
                    detail: "equipped item consumed on use");
                Deny(session, message, player, "equipped item is consumed or destroyed on use; unequip it first");
                return;
            }

            ItemUseService uses = playfield.GetRequiredService<ItemUseService>();
            ItemUseStart start = uses.TryBegin(player, target, item);
            if (start == ItemUseStart.Rejected)
            {
                Deny(session, message, player, uses.IsQueueFull(player.Identity.Instance)
                    ? "Use failed: action queue is full"
                    : DescribeInventoryUseFailure(player, item));
                return;
            }

            player.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd Use inventory item {5} char={0} name={1} itemIdentity={2} slot={3}:{4}",
                    player.Identity.Instance,
                    item.Name,
                    item.Identity,
                    target.Type,
                    target.Instance,
                    start == ItemUseStart.Started ? "delayed" : "succeeded"));
            Acknowledge(session, message, target);
        }

        void HandleUseWorldDynel(
            GenericCmdMessage message,
            IZoneSession session,
            Player player,
            Playfield playfield,
            Identity target)
        {
            if (target.Instance == 0)
            {
                Deny(session, message, player, "use target instance=0");
                return;
            }

            // A carried mission key for a quest dungeon behind this entrance takes the use; without one, a static dungeon
            // behind it does.
            if (_dungeons?.TryEnter(player, target) == true || _staticDungeons?.TryEnter(player, target) == true
                || playfield.GetService<Cities.CityRaidShipService>()?.TryEnter(player, target) == true)
            {
                Acknowledge(session, message, target);
                return;
            }

            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel))
            {
                Deny(session, message, player, "dynel not in registry: " + target);
                return;
            }

            // A world item the player may carry is picked up on Use, exactly as a ClientGetItem would: live, Dark Ruins
            // Solo (4335), Use on the Spirit Energy Bottle 281352 at spawn point SREY moved it into the inventory
            // (LiveCapture 2026-11-28 01:46:10, team request 50). Its OnUse belongs to the carried bottle.
            if (dynel is WorldItem worldItem and not MissionObjectiveItem && worldItem.CanBePickedUpBy(player))
            {
                if (playfield.GetService<InventoryActionService>() is not { } actions
                    || !WorldItemTransfers.TryPickup(player, worldItem, actions, _items,
                        playfield.GetService<Logging.IZoneLogger>()))
                {
                    Deny(session, message, player, "pickup on use refused for " + target);
                    return;
                }

                Acknowledge(session, message, target);
                return;
            }

            // A quest dungeon's item is picked up on Use too (a right click), with every check of the pick-up itself; a
            // terminal mission's Find Item still completes on the select only (team request 223).
            if (dynel is MissionObjectiveItem objective
                && playfield.GetService<Quests.QuestService>()?.IsPickedUpOnUse(player, objective) == true)
            {
                double distance = objective.GetEdgeDistanceTo(player);
                bool collected = objective.TryPickup(player);
                player.Logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "Mission pickup on use actor={0} target={1} quest={2} edgeDistance={3} collected={4}",
                    player.Identity, target, objective.Binding.QuestId, distance, collected));
                if (collected)
                    Acknowledge(session, message, target);
                else
                    Deny(session, message, player, "mission pickup on use refused for " + target);
                return;
            }

            if (dynel is not IUsableDynel usable)
            {
                Deny(
                    session,
                    message,
                    player,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "dynel {0} is {1}, not IUsableDynel",
                        target,
                        dynel?.GetType().Name ?? "null"));
                return;
            }

            // EXPLOIT guard: using anything in the world (a chest, a corpse, a door, a terminal, a vendor) gives a sneaker
            // away, or a dungeon could be looted past its monsters unseen. Closing one's own open loot does not.
            bool closesLoot = usable is LootableDynel { IsOpen: true };
            if (!usable.TryUse(player))
            {
                Deny(
                    session,
                    message,
                    player,
                    "TryUse failed on " + target);
                return;
            }

            if (!closesLoot)
                player.BreakSneak();
            Acknowledge(session, message, dynel.Identity);

            // Live shows a corpse opener's Use to everyone nearby (capture 2026-10-27T14:09:34Z: another player's two
            // Use acks, Temp1 1 and Temp4 1, on corpse C76A:01045812, and nothing else about it until it despawned). Each
            // client adds a corpse's Cash itself when it opens it, so that ack is what tells the others the credits are gone.
            if (dynel is Corpse)
                playfield.GetRequiredService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>()
                    .Announce(player, Reply(message, dynel.Identity, temp1: 1, corpseUse: true), includeSelf: false);
        }

        /// <summary>
        /// True when <paramref name="target"/> is one of the player's worn guns and <paramref name="sourceSlot"/> a main
        /// inventory or carried-bag slot: the drop is a reload from that stack. <paramref name="reloaded"/> says whether it happened.
        /// </summary>
        static bool TryReloadFromDrop(Player player, Identity sourceSlot, Identity target, out bool reloaded)
        {
            reloaded = false;
            if (sourceSlot.Type is not (IdentityType.Inventory or IdentityType.Backpack) || !player.Inventory.IsHydrated
                || !WeaponAmmo.TryGetArmedWeapon(player, target, out CharacterWeapon weapon)
                || !WeaponAmmo.UsesAmmo(weapon.Item))
                return false;

            WeaponAmmo.ReloadResult result = WeaponAmmo.TryReload(player, weapon, sourceSlot);
            switch (result)
            {
                case WeaponAmmo.ReloadResult.AlreadyReloading:
                    ClientFeedback.Send(player, "Feedback_AlreadyReloading");
                    break;
                case WeaponAmmo.ReloadResult.AmmoMismatch:
                    ClientFeedback.Send(player, "Feedback_AmmoMismatch");
                    break;
                case WeaponAmmo.ReloadResult.AlreadyFull:
                    // "%s is already fully loaded." takes the weapon's name: a plain Feedback prints a literal "%s".
                    ClientFeedback.SendFormatted(player, ClientFeedback.AlreadyFullyLoaded, weapon.Item.Name ?? string.Empty);
                    break;
            }

            reloaded = result == WeaponAmmo.ReloadResult.Reloaded;
            return true;
        }

        /// <summary>
        /// Target's OnUseItemOn functions. Criteria stat 273 is the used item's low id, so a
        /// statue can teleport for the right key and reject everything else. <paramref name="unmet"/> holds the checks that
        /// refused the player, the target's UseItemOnItem requirements or the criteria of the functions written for the
        /// used item, when nothing used it (empty: refused, but no single check can be named).
        /// </summary>
        bool TryUseItemOnItem(Player player, Playfield playfield, Identity sourceSlot, Identity target,
            out IReadOnlyList<UnmetRequirement>? unmet)
        {
            unmet = null;
            // The used item comes from the inventory, a carried bag (packed Backpack handle/slot) or a wear page, as a
            // plain use does: a garden key is worn in a HUD slot and picked up from there onto its statue.
            bool worn = IsWearPage(sourceSlot.Type);
            if (!player.Inventory.IsHydrated
                || !(worn || sourceSlot.Type is IdentityType.Inventory or IdentityType.Backpack))
                return false;
            if (!player.Inventory.TryGetUseItem(sourceSlot, out Item source) || source.Locked)
                return false;

            ItemTemplate? template = null;
            StaticDynel? usedObject = null;
            bool questUsed = false;
            if (playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel) && dynel is StaticDynel staticDynel)
            {
                if (staticDynel.Playfield == null
                    || player.Playfield == null
                    || staticDynel.Playfield.Identity.Instance != player.Playfield.Identity.Instance
                    || staticDynel.GetEdgeDistanceTo(player) > LootableDynel.OpenRange)
                    return false;

                // EscortItem steps take their item from the main inventory only. Nothing is consumed: the world item
                // stays for every other holder of the step.
                questUsed = sourceSlot.Type == IdentityType.Inventory
                    && playfield.GetService<Quests.QuestService>()?.OnItemUsedOnWorldItem(player, source, staticDynel) == true;
                // Completing a step can hand out items, so the used item is looked up again before any functions run.
                if (questUsed && (!player.Inventory.TryGetUseItem(sourceSlot, out Item current) || !ReferenceEquals(current, source)
                    || source.Locked))
                    return true;

                template = staticDynel.Template;
                usedObject = staticDynel;
            }
            else if (!worn && player.Inventory.TryGetUseItem(target, out Item targetItem))
            {
                // Same reach as a plain use: carried pages and bags, never the bank or overflow; a locked item is never used on.
                if (targetItem.Locked || ReferenceEquals(targetItem, source))
                    return false;
                template = targetItem.Definition;
            }

            if (template == null)
                return false;
            // A worn item goes only on a world item, and ExecuteSpells refuses one the world item would use up.
            if (!template.SpellList.ContainsKey(EventType.OnUseItemOn))
                return questUsed;
            if (!template.MeetsActionRequirements(stat => player.Stats.Get(stat), ActionType.UseItemOnItem))
            {
                if (!questUsed)
                    unmet = template.UnmetActionRequirements(stat => player.Stats.Get(stat), ActionType.UseItemOnItem);
                return questUsed;
            }

            // A world object's own User rows act on it; one that ends it (the Empty Power Core Slot's Set TimeExist 0 once
            // the Power Core goes in) takes it out after the functions ran, so nothing can be used on it again.
            var criteria = new SpellCriteria
            {
                SecondaryItemTemplate = source.LowId,
                Subject = source,
                SubjectSlot = sourceSlot,
                UsedObject = usedObject
            };
            bool used = player.MindControl.RunOwnOrder(
                () => template.ExecuteSpells(EventType.OnUseItemOn, player, _inventoryRepository, _items, criteria));
            UsedObjectRows.EndIfUsedUp(criteria);
            if (used)
                return true;
            // The functions written for this item refused it on their own checks (a statue's GOS standing for its key).
            if (!questUsed)
                unmet = template.UnmetUseItemOnCriteria(player, null, criteria);
            return questUsed;
        }

        /// <summary>
        /// An inventory item used on a character this client can see: UseItemOnCharacter quest steps on that NPC complete,
        /// and the item's own OnUseItemOn functions run on the character. The item stays unless a function destroys it.
        /// </summary>
        bool TryUseItemOnCharacter(Player player, Playfield playfield, Identity sourceSlot, Identity target, out string refusal)
        {
            if (!player.Inventory.IsHydrated || sourceSlot.Type is not (IdentityType.Inventory or IdentityType.Backpack))
            {
                refusal = "item is not in the inventory or a carried bag";
                return false;
            }
            if (!player.Inventory.TryGetUseItem(sourceSlot, out Item item) || item.Locked)
            {
                refusal = "item not found in slot or locked";
                return false;
            }
            // Only a living character on this playfield that this client was actually sent, so a spoofed identity cannot complete it.
            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel) || dynel is not Character character
                || character.IsDead || !ReferenceEquals(character.Playfield, playfield)
                || !playfield.GetRequiredService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>().IsVisibleTo(character, player))
            {
                refusal = "target is not a living character visible to the player";
                return false;
            }

            bool used = character is NpcCharacter npc
                && playfield.GetService<Quests.QuestService>()?.OnItemUsedOnNpc(player, item, npc) == true;

            ItemTemplate template = item.Definition;
            bool hasFunctions = template.SpellList.ContainsKey(EventType.OnUseItemOn);
            bool meets = hasFunctions
                && template.MeetsActionRequirements(stat => player.Stats.Get(stat), ActionType.UseItemOnCharacter);
            // Completing a step can hand out items, so the item is looked up again before its functions run.
            if (meets && player.Inventory.TryGetUseItem(sourceSlot, out Item current) && ReferenceEquals(current, item) && !item.Locked)
            {
                used |= player.MindControl.RunOwnOrder(() => template.ExecuteSpells(
                    EventType.OnUseItemOn,
                    character,
                    _inventoryRepository,
                    _items,
                    new SpellCriteria
                    {
                        SecondaryItemTemplate = item.LowId,
                        Subject = item,
                        SubjectSlot = sourceSlot
                    },
                    source: player));
            }

            if (!used && hasFunctions && !meets)
            {
                // The item's own checks refused it: tell the player which.
                RequirementFeedback.SendIfUnmet(player, template, ActionType.UseItemOnCharacter);
                refusal = "item-on-character requirements not met";
                return false;
            }

            refusal = "no active quest step or item function for this item on this character";
            return used;
        }

        static string FormatTargets(GenericCmdMessage message)
        {
            Identity[] identities = message.Source is { } source ? [source, message.Target] : [message.Target];
            var text = new StringBuilder();
            for (int i = 0; i < identities.Length; i++)
            {
                if (i > 0)
                    text.Append("; ");

                Identity id = identities[i];
                text.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "[{0}] {1}({2}/0x{2:X}) inst={3}",
                    i,
                    id.Type,
                    (int)id.Type,
                    id.Instance);
            }

            return text.ToString();
        }

        static bool IsWearPage(IdentityType type)
            => type is IdentityType.WeaponPage or IdentityType.ArmorPage or IdentityType.ImplantPage or IdentityType.SocialPage;

        static string FormatPageSlots(Player player, IdentityType pageType)
        {
            Container? page = pageType switch
            {
                IdentityType.Inventory => player.Inventory.Inventory,
                IdentityType.WeaponPage => player.Inventory.Equipment,
                IdentityType.ArmorPage => player.Inventory.Armor,
                IdentityType.ImplantPage => player.Inventory.Implant,
                IdentityType.SocialPage => player.Inventory.Social,
                IdentityType.BankByRef => player.Inventory.Bank,
                _ => null
            };

            if (page == null)
                return "no page for type " + pageType;

            if (page.Content.Count == 0)
                return "page empty";

            var text = new StringBuilder("occupied=");
            bool first = true;
            foreach (var slot in page.Content)
            {
                if (!first)
                    text.Append(", ");
                first = false;
                text.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0}:{1}[{2}]",
                    slot.Key,
                    slot.Value.Name,
                    slot.Value.Identity);
            }

            return text.ToString();
        }

        static string DescribeInventoryUseFailure(Player player, Item item)
        {
            if (player.Session == null)
                return "Use failed: player.Session is null";

            if (player.Playfield == null)
                return "Use failed: player.Playfield is null";

            if (!player.Inventory.IsHydrated)
                return "Use failed: inventory not hydrated";

            if (item.Locked)
                return "Use failed: item is locked";

            bool isContainer = item.Identity.Type == IdentityType.Container && item.Identity.Instance != 0;
            bool canUse = item.Can(CanFlags.Use);
            int can = item.GetStat(CharacterStat.Can);

            if (!isContainer && !canUse)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Use failed: not a container identity ({0}) and Can lacks Use (Can=0x{1:X})",
                    item.Identity,
                    can);
            }

            if (isContainer && !canUse)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Use failed: container identity {0} but Can lacks Use (Can=0x{1:X})",
                    item.Identity,
                    can);
            }

            if (!canUse)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Use failed: Can lacks Use (Identity={0} Can=0x{1:X})",
                    item.Identity,
                    can);
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "Use failed: OnUse spells returned false (Identity={0} canUse={1} isContainer={2})",
                item.Identity,
                canUse,
                isContainer);
        }

        /// <summary>
        /// Break and Enter: an item with CanFlags.BreakAndEnter (a lock pick) from the player's inventory or a carried bag, used on a
        /// lockable door or chest on the player's playfield. The item is not used up.
        /// </summary>
        static bool TryGetBreakAndEnter(Player player, Playfield playfield, Identity slot, Identity target, out IBreakAndEnterTarget lockable,
            out Item pick)
        {
            lockable = null!;
            pick = null!;
            // The pick comes from the inventory or a carried bag, and is not locked (mid-move or trade).
            if (slot.Type is not (IdentityType.Inventory or IdentityType.Backpack) || !player.Inventory.IsHydrated
                || !player.Inventory.TryGetUseItem(slot, out Item item) || item.Locked || !item.Can(CanFlags.BreakAndEnter))
                return false;

            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel) || dynel is not IBreakAndEnterTarget found)
                return false;

            lockable = found;
            pick = item;
            return true;
        }

        static void Acknowledge(IZoneSession session, GenericCmdMessage message, Identity target, bool corpseUse = false)
        {
            session.Player?.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd ack temp1=1 action={0} target={1}",
                    message.Action,
                    target));
            session.Send(Reply(message, target, temp1: 1, corpseUse));
        }

        static void Deny(IZoneSession session, GenericCmdMessage message)
        {
            session.Send(Reply(message, Identity.None, temp1: 2));
        }

        static void Deny(IZoneSession session, GenericCmdMessage message, Player player, string reason)
        {
            player.Logger.Warn(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GenericCmd Use denied char={0} action={1} target={2}: {3}",
                    player.Identity.Instance,
                    message.Action,
                    FormatTargets(message),
                    reason));
            Deny(session, message);
        }

        internal static GenericCmdMessage Reply(GenericCmdMessage message, Identity targetOverride, int temp1, bool corpseUse = false)
        {
            // The override replaces the first identity the client sent: the item slot when there is one, else the target.
            Identity? source = message.Source;
            Identity target = message.Target;
            if (targetOverride != Identity.None)
            {
                if (source.HasValue)
                    source = targetOverride;
                else
                    target = targetOverride;
            }

            return new GenericCmdMessage
            {
                Identity = message.Identity,
                Temp1 = temp1,
                Count = message.Count,
                Action = message.Action,
                Temp4 = corpseUse ? 1 : message.Temp4,
                User = message.User,
                Source = source,
                Target = target,
                Unknown = 0
            };
        }
    }
}
