namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Modules.Events;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Modules;

    /// <summary>
    /// The overflow window's side of giving a player an item: the client message that puts an item there, letting a new item
    /// push out the oldest past the Gameplay.json capacity, and sending the saved window again to a fresh client.
    /// </summary>
    public static class OverflowGrants
    {
        /// <summary>ContainerAddItem placement for "the next free slot" (the client numbers overflow first-free).</summary>
        const int NextFreeSlotMarker = 0x6F;

        /// <summary>
        /// The overflow window's size in its InventoryUpdate: retail sends 20 (capture 2026-10-18T20:05:29Z, a declined
        /// trade landing in overflow). A window holding a later slot is sent large enough to include it.
        /// </summary>
        const int WindowSlots = 20;

        /// <summary>SlotnumberInMainInventory of the overflow window's InventoryUpdate (retail: 0x6E, its own type).</summary>
        const int WindowPlacement = 0x6E;

        /// <summary>
        /// Client to server: the Lost Eden client's /overflow asks for its overflow window. CharacterAction with this
        /// action id (50001, the Lost Eden CharacterAction range from 50000 up, far past any stock action; the stock
        /// client never sends it), Identity = the player, everything else 0. The client closes the window on zoning;
        /// this reopens it.
        /// </summary>
        public const CharacterActionType OpenWindowAction = (CharacterActionType)50001;

        /// <summary>The shortest gap between two honoured /overflow requests from one player.</summary>
        static readonly TimeSpan OpenRequestInterval = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The client asked for its overflow window (<see cref="OpenWindowAction"/>): it is sent again as it stands, even
        /// empty, at most once per <see cref="OpenRequestInterval"/>.
        /// </summary>
        public static void OpenRequested(Player player, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (nowUtc - player.LastOverflowOpenUtc < OpenRequestInterval)
                return;
            player.LastOverflowOpenUtc = nowUtc;
            SendWindow(player);
        }

        /// <summary>
        /// Opens (or refreshes) the client's overflow window with everything in it: InventoryUpdate of the overflow page,
        /// as retail sends after a declined trade's item lands there (BagIdentity = the player, slot number 0x6E).
        /// Without it the client never shows the window.
        /// </summary>
        public static void SendWindow(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (player.Session == null || !player.Inventory.IsHydrated)
                return;

            Container overflow = player.Inventory.Overflow;
            InventoryUpdateMessage window = overflow.BuildInventoryUpdateMessage(player.Identity, player.Identity, WindowPlacement);
            int highest = overflow.Content.Count == 0 ? -1 : overflow.Content.Keys.Max();
            window.Unknown1 = Math.Max(WindowSlots, highest + 1);
            foreach (InventorySlot slot in window.Items)
                if (TemporaryItems.IsAnnounced(overflow.Content[slot.Placement]))
                    slot.Flags = TemporaryItems.BoundSlotFlags(slot.Flags);
            TemporaryItems.AnnounceOverflow(player);
            player.Session.Send(window);
        }

        /// <summary>
        /// A declined trade's item from trade-window slot <paramref name="tradeSlot"/> lands in overflow slot
        /// <paramref name="overflowSlot"/>: retail's ContainerAddItem from the trade window (type 0x6C) into the overflow
        /// window (capture 2026-10-18T20:05:29Z). Follow with <see cref="Show"/>, which sends the window.
        /// </summary>
        public static void SendFromTrade(Player player, int tradeSlot, int overflowSlot)
        {
            ArgumentNullException.ThrowIfNull(player);
            player.Session?.Send(new ContainerAddItem
            {
                Identity = player.Identity,
                Unknown = 0,
                Source = new Identity { Type = IdentityType.KnuBotTradeWindow, Instance = tradeSlot },
                Target = new Identity { Type = IdentityType.OverflowWindow, Instance = 0 },
                Slot = overflowSlot
            });
        }

        /// <summary>
        /// The most items overflow and an open trade window hold together, so that the window can always be closed back into
        /// overflow: one less than the page's slots, which leaves a single reward a slot before it pushes out the oldest.
        /// </summary>
        internal const int MostWithTable = PlayerInventory.OverflowCapacity - 1;

        /// <summary>
        /// How many items <paramref name="player"/>'s overflow keeps now (<see cref="ConfiguredCapacity"/>), less while a trade
        /// window holds so much that overflow could not take it back beside them.
        /// </summary>
        public static int Capacity(Player player)
            => Math.Min(ConfiguredCapacity(player), MostWithTable - (player.Inventory.OnTable?.Count ?? 0));

        /// <summary>Gameplay.json inventory.overflowCapacity, at most <see cref="MostWithTable"/>.</summary>
        public static int ConfiguredCapacity(Player player)
            => Math.Min(MostWithTable, player.Playfield?.GetService<GameplaySettings>()?.Inventory.OverflowCapacity
                ?? GameplayInventory.DefaultOverflowCapacity);

        /// <summary>
        /// The overflow placement the client gives the next item it is told about (TemplateAction Overflow, or an item
        /// update into the window): its first empty placement from 0 (stock 1004d68c -> 1002a371(0) -> 1002aa8a), which
        /// the overflow page mirrors because it fills first-free too. 0 when the page is full.
        /// </summary>
        public static int NextClientPlacement(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            int free = player.Inventory.Overflow.FindFreeSlot();
            return free < 0 ? 0 : free;
        }

        /// <summary>
        /// Tells the client <paramref name="item"/> arrived in its overflow window at <paramref name="placement"/>, the
        /// overflow slot it holds there (it fills first-free, as the client does): TemplateAction Overflow, then
        /// ContainerAddItem from that placement into the next free inventory slot.
        /// </summary>
        public static void Send(Player player, Item item)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            int placement = player.Inventory.Overflow.Content.FirstOrDefault(entry => ReferenceEquals(entry.Value, item)) is { Value: not null } held
                ? held.Key
                : NextClientPlacement(player);
            SendArrival(player, item, placement);
        }

        /// <summary>
        /// TemplateAction Overflow, which the client places at its first empty overflow placement
        /// (<see cref="NextClientPlacement"/>), then ContainerAddItem moving overflow <paramref name="placement"/> into
        /// the next free inventory slot. The ContainerAddItem moves whatever the client holds at that placement, so it
        /// must name the one the new item took, not 0 (rubi-ka.org team request 10: with an older item at 0 that one
        /// moved instead).
        /// </summary>
        public static void SendArrival(Player player, Item item, int placement)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            if (player.Session == null)
                return;

            player.Session.Send(new TemplateActionMessage
            {
                Identity = player.Identity,
                Unknown = 0,
                ItemLowId = item.LowId,
                ItemHighId = item.HighId,
                Quality = item.Quality,
                Count = item.StackCount,
                Action = TemplateActionType.Overflow,
                // As captured; the client ignores it and takes its first empty placement.
                Placement = new Identity { Type = IdentityType.OverflowWindow, Instance = 0 },
                Unknown3 = 0,
                Unknown4 = 0
            });
            player.Session.Send(new ContainerAddItem
            {
                Identity = player.Identity,
                Unknown = 0,
                Source = new Identity { Type = IdentityType.OverflowWindow, Instance = placement },
                Target = new Identity { Type = IdentityType.OverflowWindow, Instance = player.Identity.Instance },
                Slot = NextFreeSlotMarker
            });
        }

        /// <summary>
        /// After a grant put <paramref name="added"/> new items into <paramref name="player"/>'s overflow and told the client:
        /// each pushes out the oldest one past the capacity, so never more than <paramref name="added"/> go, and a window a
        /// cancelled trade left over its capacity loses nothing else (request 217). Those are deleted (their rows retired),
        /// logged with <paramref name="cause"/>, and removed from the client's window with DeleteItem, the reply the client
        /// gets for deleting an overflow item itself; then the window is sent (<see cref="SendWindow"/>). With 0 it is only
        /// shown.
        /// </summary>
        public static void Trim(Player player, int added, string cause)
        {
            ArgumentNullException.ThrowIfNull(player);
            var graveyard = new Identity { Type = IdentityType.None, Instance = player.Identity.Instance };
            List<(Item Item, int Slot)> removed = added > 0 ? player.Inventory.TrimOverflow(Capacity(player), added, graveyard) : [];
            foreach ((Item gone, int slot) in removed)
            {
                player.Logger?.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Overflow destroyed character={0} instance={1} item={2}/{3} ql={4} count={5} cause={6}",
                    player.Identity.Instance, gone.InstanceId, gone.LowId, gone.HighId, gone.Quality, gone.StackCount, cause));
                ModuleHooks.ItemMoved(player, gone, ModuleHooks.Place(ItemPlaceKind.Inventory), ModuleHooks.Place(ItemPlaceKind.Destroyed));
                player.Session?.Send(new CharacterActionMessage
                {
                    Identity = player.Identity,
                    Unknown = 0,
                    Action = CharacterActionType.DeleteItem,
                    Unknown1 = 0,
                    Target = new Identity { Type = IdentityType.OverflowWindow, Instance = slot },
                    Parameter1 = 0,
                    Parameter2 = 0,
                    Unknown2 = string.Empty
                });
            }

            if (removed.Count > 0)
                player.Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
            Show(player);
        }

        /// <summary>Sends the overflow window when there is something in it; nothing in it is ever destroyed here.</summary>
        public static void Show(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (player.Inventory.IsHydrated && player.Inventory.Overflow.Content.Count > 0)
                SendWindow(player);
        }

        /// <summary>
        /// A client that just logged in (or reconnected) has an empty overflow window: it gets the saved one again, packed
        /// from slot 0, in one InventoryUpdate. One loaded over its capacity (a cancelled trade) keeps everything.
        /// </summary>
        public static void Resend(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!player.Inventory.IsHydrated || player.Inventory.Overflow.Content.Count == 0)
                return;

            player.Inventory.PackOverflow();
            // The whole window in one InventoryUpdate, as retail shows overflow.
            SendWindow(player);
            player.Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
        }
    }
}
