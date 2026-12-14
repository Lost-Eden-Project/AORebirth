namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;
    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Temporary items (<see cref="Item.ExpiresAtUtc"/>, from a SpawnItem's TimeExist) leave their owner once their time is
    /// up (bug #1036: grid armor, summoned weapons, the Inner Sanctum Pass and F-Grid's Data Receptacle never went away).
    /// The playfield tick checks each player at most once a second, over the pages a temporary item can be in: the
    /// inventory, overflow, the wear pages and a loaded bank. A temporary item cannot be put in a bag
    /// (InventoryMoveService), traded, sold, put in a player shop or dropped (TradeRules.IsNoDrop, WorldItemTransfers), so
    /// it cannot leave those pages. The clock is wall time stored with the row: one that ran out while its owner was away
    /// goes on the first check after login.
    /// </summary>
    internal static class TemporaryItems
    {
        static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

        /// <summary>Removes every temporary item of <paramref name="player"/> whose time is up. Returns how many went.</summary>
        public static int ExpireDue(Player player, InventoryActionService actions, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(actions);
            if (nowUtc < player.NextTemporaryItemCheckUtc)
                return 0;
            player.NextTemporaryItemCheckUtc = nowUtc + CheckInterval;
            PlayerInventory inventory = player.Inventory;
            if (!inventory.IsHydrated || player.Session == null)
                return 0;

            List<(Container Page, int Slot, Item Item)>? due = null;
            Collect(inventory.Inventory, nowUtc, ref due);
            Collect(inventory.Overflow, nowUtc, ref due);
            Collect(inventory.Equipment, nowUtc, ref due);
            Collect(inventory.Armor, nowUtc, ref due);
            Collect(inventory.Implant, nowUtc, ref due);
            Collect(inventory.Social, nowUtc, ref due);
            if (inventory.Bank.IsHydrated)
                Collect(inventory.Bank, nowUtc, ref due);
            if (due == null)
                return 0;

            int removed = 0;
            foreach ((Container page, int slot, Item item) in due)
            {
                if (Expire(player, actions, page, slot, item))
                    removed++;
            }

            return removed;
        }

        static void Collect(Container? page, DateTime nowUtc, ref List<(Container, int, Item)>? due)
        {
            if (page == null)
                return;
            foreach (KeyValuePair<int, Item> entry in page.Content)
            {
                // A locked item is mid-move or mid-use, and a row not stored yet cannot be retired: next check.
                Item item = entry.Value;
                if (item.HasExpired(nowUtc) && !item.Locked && item.IsPersisted && item.InstanceId > 0)
                    (due ??= []).Add((page, entry.Key, item));
            }
        }

        /// <summary>
        /// Retires the item's row as a delete does (wear pages rebase and refresh the look there), then tells the client:
        /// a worn item first comes off as an unequip announces it, then the slot is dropped.
        /// </summary>
        static bool Expire(Player player, InventoryActionService actions, Container page, int slot, Item item)
        {
            var slotIdentity = new Identity { Type = page.Identity.Type, Instance = slot };
            bool worn = page.Identity.Type.IsWearPage();
            if (!actions.TryDelete(player, slotIdentity, item.InstanceId))
                return false;

            if (worn)
                InventoryMoveService.AnnounceWornRemoval(player, item, page, slot);
            player.Session?.Send(new CharacterActionMessage
            {
                Identity = player.Identity, Action = CharacterActionType.DeleteItem, Target = slotIdentity
            });
            return true;
        }
    }
}
