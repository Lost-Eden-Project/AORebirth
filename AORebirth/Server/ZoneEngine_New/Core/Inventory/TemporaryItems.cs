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
    /// it cannot leave those pages; one found in a loaded bag from before swaps were refused expires there. The clock runs only while its owner is online: the row holds the deadline while the
    /// owner plays (a crash never gives time back), and a logout stores the time left instead
    /// (<see cref="PauseForLogout"/>), which the next login counts from then (<see cref="ResolveStored"/>), as buffs do.
    /// </summary>
    internal static class TemporaryItems
    {
        static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

        /// <summary>
        /// A stored value below this is the time left at logout, at or above it a UTC deadline: a deadline is never before
        /// 2000, and no temporary item lasts anywhere near two thousand years.
        /// </summary>
        static readonly long PausedLimitTicks = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        /// <summary>The stored value for an item paused at logout with <paramref name="remaining"/> left (at least one tick).</summary>
        public static long StoredPaused(TimeSpan remaining) => Math.Clamp(remaining.Ticks, 1, PausedLimitTicks - 1);

        /// <summary>
        /// The deadline a stored value means at <paramref name="nowUtc"/>: a paused one (<paramref name="resumed"/>) runs
        /// out its time left from then, a deadline stays as stored.
        /// </summary>
        public static DateTime ResolveStored(long storedTicks, DateTime nowUtc, out bool resumed)
        {
            resumed = storedTicks < PausedLimitTicks;
            return resumed ? nowUtc + TimeSpan.FromTicks(Math.Max(1, storedTicks)) : new DateTime(storedTicks, DateTimeKind.Utc);
        }

        /// <summary>
        /// Logging out: every temporary item on the pages it can be in stores the time it has left, so its clock stops
        /// while the character is offline. Call before the logout's final flush; the player is gone afterwards.
        /// </summary>
        public static void PauseForLogout(Player player, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(player);
            PlayerInventory inventory = player.Inventory;
            if (!inventory.IsHydrated)
                return;
            foreach (Container? page in Pages(inventory))
            {
                if (page == null)
                    continue;
                foreach (KeyValuePair<int, Item> entry in page.Content)
                {
                    Item item = entry.Value;
                    if (item.ExpiresAtUtc is not DateTime expires || item.InstanceId <= 0)
                        continue;
                    // Set before MarkDirty: the flush reads it under the same dirty gate.
                    TimeSpan remaining = expires - nowUtc;
                    item.ExpiryPausedRemaining = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                    inventory.MarkDirty(item, page, entry.Key);
                }
            }
        }

        /// <summary>
        /// Whether <paramref name="item"/> may be put on <paramref name="page"/>: a temporary item only where its time is
        /// watched, so never into a bag or the bank, whichever way it gets there (a move, or a swap with what is there).
        /// </summary>
        public static bool MayEnter(Item? item, Container page)
        {
            ArgumentNullException.ThrowIfNull(page);
            return item?.ExpiresAtUtc == null || page.Identity.Type.IsWearPage()
                || page.Identity.Type is IdentityType.Inventory or IdentityType.OverflowWindow;
        }

        /// <summary>The pages a temporary item is found on, with the loaded bags one was swapped into before that was refused.</summary>
        static IEnumerable<Container?> Pages(PlayerInventory inventory)
        {
            yield return inventory.Inventory;
            yield return inventory.Overflow;
            yield return inventory.Equipment;
            yield return inventory.Armor;
            yield return inventory.Implant;
            yield return inventory.Social;
            if (inventory.Bank.IsHydrated)
                yield return inventory.Bank;
            foreach (Container bag in inventory.BagsLoadedWithTemporaryItems)
                yield return bag;
        }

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
            bool resumed = false;
            foreach (Container? page in Pages(inventory))
                Collect(inventory, page, nowUtc, ref due, ref resumed);
            if (resumed)
                player.Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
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

        static void Collect(PlayerInventory inventory, Container? page, DateTime nowUtc, ref List<(Container, int, Item)>? due,
            ref bool resumed)
        {
            if (page == null)
                return;
            foreach (KeyValuePair<int, Item> entry in page.Content)
            {
                // A locked item is mid-move or mid-use, and a row not stored yet cannot be retired: next check.
                Item item = entry.Value;
                if (item.Locked || item.InstanceId <= 0)
                    continue;
                if (item.HasExpired(nowUtc) && item.IsPersisted)
                {
                    (due ??= []).Add((page, entry.Key, item));
                    continue;
                }
                // Its row still holds the time it had left at logout: store this login's deadline, or a crash or a zone
                // change would load that time left again and give back the time played since.
                if (item.ExpiryResumedFromPause)
                {
                    item.ExpiryResumedFromPause = false;
                    inventory.MarkDirty(item, page, entry.Key);
                    resumed = true;
                }
            }
        }

        /// <summary>
        /// Retires the item's row as a delete does (wear pages rebase and refresh the look there), then tells the client:
        /// a worn item first comes off as an unequip announces it, then the slot is dropped.
        /// </summary>
        static bool Expire(Player player, InventoryActionService actions, Container page, int slot, Item item)
        {
            Identity slotIdentity = InventoryMoveService.IsBagPage(page)
                ? new Identity { Type = IdentityType.Backpack, Instance = unchecked((page.InventoryHandle << 16) | slot) }
                : new Identity { Type = page.Identity.Type, Instance = slot };
            bool worn = page.Identity.Type.IsWearPage();
            if (!actions.TryRetire(player, page, slot, item))
                return false;

            if (worn)
                InventoryMoveService.AnnounceWornRemoval(player, item, page, slot);
            // A bag the client has not opened in this zone has no handle, and nothing to drop on the client.
            if (InventoryMoveService.IsBagPage(page) && page.InventoryHandle == 0)
                return true;
            player.Session?.Send(new CharacterActionMessage
            {
                Identity = player.Identity, Action = CharacterActionType.DeleteItem, Target = slotIdentity
            });
            return true;
        }
    }
}
