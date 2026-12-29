namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;
    using AORebirth.Enums;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Temporary items (<see cref="Item.ExpiresAtUtc"/>, from a SpawnItem's TimeExist) leave their owner once their time is
    /// up (bug #1036: grid armor, summoned weapons, the Inner Sanctum Pass and F-Grid's Data Receptacle never went away).
    /// The playfield tick checks each player at most once a second, over the pages a temporary item can be in: the
    /// inventory, overflow, the wear pages and a loaded bank. A temporary item cannot be put in a bag
    /// (InventoryMoveService), sold, mailed, put in a player shop or dropped (TradeRules.IsNoDrop, WorldItemTransfers); a
    /// trade hands it, clock and all, to another player's inventory or overflow. So it cannot leave those pages; one found
    /// in a loaded bag from before swaps were refused expires there. The clock runs only while its owner is online: the row holds the deadline while the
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

        /// <summary>Inventory id byte of an item update for the character's own slots (inventory and wear pages).</summary>
        const byte OwnSlots = 0x01;

        /// <summary>Inventory id byte of an item update for the overflow window.</summary>
        const byte OverflowSlots = 0x71;

        /// <summary>Slot byte: the client puts the item in the first free slot itself, with no other message (Gamecode 10047b5c).</summary>
        const byte NextFreeSlot = 0x6F;

        /// <summary>Stat 8 of an item update: the time left, in hundredths of a second, at least 1.</summary>
        internal static int TimeLeftHundredths(DateTime expiresAtUtc, DateTime nowUtc)
            => (int)Math.Clamp(Math.Ceiling((expiresAtUtc - nowUtc).TotalMilliseconds / 10), 1, int.MaxValue);

        /// <summary>
        /// True for an item the client is told about under its own identity, with its time left: a temporary one whose
        /// identity a SimpleItemFullUpdate (the receptacle is C73D, summoned armor C74E) or, for a weapon instance (C74A),
        /// a WeaponItemFullUpdate can carry. A bag has its own update.
        /// </summary>
        internal static bool IsAnnounced(Item item)
            => item.ExpiresAtUtc != null && item.Identity.Instance > 0
                && item.Identity.Type is not (IdentityType.None or IdentityType.Container)
                && (item.Identity.Type != IdentityType.WeaponInstance || item.IsWieldableCombatWeapon());

        /// <summary>
        /// Whether world entry announces the item worn or carried at <paramref name="placement"/> here. A weapon in a hand
        /// slot, worn or social, is not: the client wields what it is sent there, and the hand weapons have their own
        /// message (<see cref="Character.BuildWeaponInstanceMessages"/>).
        /// </summary>
        internal static bool IsAnnouncedAt(int placement, Item item)
            => IsAnnounced(item) && (item.Identity.Type != IdentityType.WeaponInstance
                || placement is not ((int)WeaponSlots.Righthand or (int)WeaponSlots.LeftHand or 0x3D or 0x3F));

        /// <summary>Slot flags of a slot bound to an object announced on its own: 0x02 without 0x01, as retail sends every one.</summary>
        internal static short BoundSlotFlags(short flags) => (short)((flags | 0x0002) & ~0x0001);

        /// <summary>
        /// World entry, after the character's SimpleCharFullUpdate and before FullCharacter: every temporary item in the
        /// inventory and on the wear pages at its own slot with the time it has left, under the identity FullCharacter's
        /// slot names (retail, Data Receptacle 160978, capture 2026-11-22: 01 57, stat 8 = 1600 then 200). The overflow
        /// window announces its own (<see cref="AnnounceOverflow"/>). A banked one, left from before the bank refused
        /// them, is not announced: the client's item update has no bank id and would put it in the inventory.
        /// </summary>
        public static void SendBeforeFullCharacter(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            PlayerInventory inventory = player.Inventory;
            // The client builds its world anew: it holds none of the items announced before.
            player.AnnouncedTemporaryItems.Clear();
            if (!inventory.IsHydrated || player.Session == null)
                return;
            foreach (Container page in new[] { inventory.Inventory, inventory.Equipment, inventory.Armor, inventory.Implant, inventory.Social })
                foreach (KeyValuePair<int, Item> entry in page.Content)
                    if (IsAnnouncedAt(entry.Key, entry.Value))
                        Announce(player, entry.Value, OwnSlots, (byte)entry.Key);
        }

        /// <summary>
        /// The temporary items in overflow, just before its window is sent: the window's slots name them by identity. Each
        /// is announced once per world entry, however often the window is sent, and the window replaces the client's whole
        /// overflow list, so none shows twice. An explicit slot is never sent here: the client would write it into the main inventory.
        /// </summary>
        internal static void AnnounceOverflow(Player player)
        {
            foreach (Item item in player.Inventory.Overflow.Content.Values)
                if (IsAnnounced(item))
                    Announce(player, item, OverflowSlots, NextFreeSlot);
        }

        /// <summary>
        /// Tells the client <paramref name="item"/>, just placed in the first free inventory slot, is there and how long
        /// it lasts, in place of AddTemplate. False when it cannot be told this way (not temporary, or a stack: the client
        /// counts an item added this way as one): send AddTemplate then.
        /// </summary>
        public static bool TrySendGranted(Player player, Item item)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            if (!IsAnnounced(item) || item.StackCount != 1)
                return false;
            Announce(player, item, OwnSlots, NextFreeSlot);
            return true;
        }

        /// <summary>
        /// Sends the item's update unless this client already holds it: a second weapon object under one identity
        /// mid-session has crashed the client (<see cref="Player.OnEquipmentChanged"/>).
        /// </summary>
        static void Announce(Player player, Item item, byte inventoryId, byte slot)
        {
            if (player.Session != null && player.AnnouncedTemporaryItems.Add(item.Identity))
                player.Session.Send(BuildUpdate(player, item, inventoryId, slot));
        }

        /// <summary>The item's full update as retail sends a held temporary item: stats 0, 23, 701, 702, 703, 412 and 8.</summary>
        static MessageBody BuildUpdate(Player player, Item item, byte inventoryId, byte slot)
        {
            if (item.Identity.Type == IdentityType.WeaponInstance)
                return player.BuildCarriedWeaponItemFullUpdate(item, inventoryId, slot);

            static GameTuple<Stat, int> Stat(CharacterStat id, int value) => new((Stat)id, value);
            return new SimpleItemFullUpdateMessage
            {
                Identity = item.Identity,
                Unknown = 0,
                Unknown1 = 0x0B,
                OwnerType = (int)player.Identity.Type,
                OwnerInstance = player.Identity.Instance,
                PlayfieldId = player.Playfield?.ClientPlayfieldId ?? 0,
                StateMachine = new Identity { Type = (IdentityType)0xF424F, Instance = 0 },
                Unknown2 = (short)((inventoryId << 8) | slot),
                Stats =
                [
                    Stat(CharacterStat.Flags, item.GetStat(CharacterStat.Flags)),
                    Stat(CharacterStat.StaticInstance, item.LowId),
                    Stat(CharacterStat.ACGItemLevel, item.Quality),
                    Stat(CharacterStat.ACGItemTemplateID, item.LowId),
                    Stat(CharacterStat.ACGItemTemplateID2, item.HighId),
                    Stat(CharacterStat.MultipleCount, item.StackCount),
                    Stat(CharacterStat.TimeExist, TimeLeftHundredths(item.ExpiresAtUtc!.Value, DateTime.UtcNow))
                ],
                Name = string.Empty
            };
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
