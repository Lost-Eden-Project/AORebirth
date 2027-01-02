namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A trade's queued commit (Knubot hand-in, shop sale) takes the player's dirty inventory when it runs in the lane. A
/// quest reward the same tick pays is published before its insert runs: it counts as persisted and its move into a
/// slot is dirty, while its insert is queued behind the trade. Live v0.13.6 wrote that move as an update of a row that
/// did not exist yet ("UpdateLocations found no row"), quarantined the character and closed the session on every
/// quest trade-in (Antonio Stacklund MWTD, Elsa Oosta IIG3, Drake Rodriguez EQ8Z). The reward here is queued exactly as
/// <c>QuestService.CompleteTemplate</c> queues it: grant plan, commit enqueued, published before the commit, marked
/// stored by the commit. The store refuses what MySQL refuses: an update of a missing row, a second insert of one.
/// </summary>
[TestClass]
public sealed class TradeQueuedInsertOrderTests
{
    const int CharacterId = 1105;
    const int PartnerId = 1106;
    const int ChestId = 777000;
    const int NpcId = 1035686;

    [TestMethod]
    public void KnubotHandInAheadOfAQueuedQuestRewardStoresBoth()
    {
        using var rig = new Rig();
        Item belt = rig.Carried(51222001, persisted: true);
        TradeSession knubot = rig.OpenKnubot();
        rig.OfferToKnubot(knubot, belt);

        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0));
        Item reward = rig.QueueQuestReward();

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(belt, (int)rig.Npc.Identity.Type, NpcId, belt.InstanceId);
        rig.AssertStoredWhereHeld(reward);
    }

    [TestMethod]
    public void HandingInARewardWhoseInsertIsStillQueuedInsertsThenRetiresIt()
    {
        using var rig = new Rig();
        Item first = rig.QueueQuestReward();
        TradeSession knubot = rig.OpenKnubot();
        rig.OfferToKnubot(knubot, first);

        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0));
        Item next = rig.QueueQuestReward();

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(first, (int)rig.Npc.Identity.Type, NpcId, first.InstanceId);
        rig.AssertStoredWhereHeld(next);
    }

    [TestMethod]
    public void HandingInAFreshlyLootedItemNeverWritesItsRow()
    {
        using var rig = new Rig();
        Item looted = rig.Carried(51222002, persisted: false);
        TradeSession knubot = rig.OpenKnubot();
        rig.OfferToKnubot(knubot, looted);

        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0));
        Item reward = rig.QueueQuestReward();

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        Assert.IsFalse(rig.Store.Has(looted.InstanceId), "A handed-in item that was never stored gets no row.");
        rig.AssertStoredWhereHeld(reward);
    }

    /// <summary>An item offered before its first save kept its old slot in the pending insert, so refilling that slot failed the save.</summary>
    [TestMethod]
    public void RefillingTheSlotOfAFreshlyLootedOfferedItemStoresBoth()
    {
        using var rig = new Rig();
        Item offered = rig.Carried(51222101, persisted: false);
        lock (rig.Player.PersistenceGate)
            rig.Player.Inventory.MarkDirty(offered, rig.Player.Inventory.Inventory, rig.SlotOf(offered));
        int slot = rig.SlotOf(offered);
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, offered));
        Item refill = rig.Carried(51222102, persisted: false);
        Assert.AreEqual(slot, rig.SlotOf(refill), "the refill takes the slot the offer left");
        lock (rig.Player.PersistenceGate)
            rig.Player.Inventory.MarkDirty(refill, rig.Player.Inventory.Inventory, slot);

        rig.Flush.HardFlush(rig.Player);

        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        rig.AssertStoredWhereHeld(refill);
        Assert.IsTrue(rig.Store.Has(offered.InstanceId));
        rig.CommitPlayerTrade(trade);
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);
        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, offered);
    }

    [TestMethod]
    public void SellingAFreshlyLootedItemAheadOfAQueuedRewardStoresTheReward()
    {
        using var rig = new Rig();
        Item looted = rig.Carried(51222003, persisted: false);
        TradeSession shop = rig.OpenShop();
        rig.OfferToShop(shop, looted);

        rig.CommitShop(shop);
        Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");
        Item reward = rig.QueueQuestReward();

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        Assert.IsFalse(rig.Store.Has(looted.InstanceId), "A sold item that was never stored gets no row.");
        rig.AssertStoredWhereHeld(reward);
    }

    [TestMethod]
    public void SellingARewardWhoseInsertIsStillQueuedInsertsThenRetiresIt()
    {
        using var rig = new Rig();
        Item reward = rig.QueueQuestReward();
        TradeSession shop = rig.OpenShop();
        rig.OfferToShop(shop, reward);

        rig.CommitShop(shop);
        Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(reward, (int)shop.Machine!.Identity.Type, shop.Machine.Identity.Instance, reward.InstanceId);
    }

    [TestMethod]
    public void FiftyItemsSellToAShopInOneGoAndTheFiftyFirstStaysCarried()
    {
        using var rig = new Rig();
        TradeSession shop = rig.OpenShop();
        var stored = new List<Item>();
        var looted = new List<Item>();
        Assert.AreEqual(50, TradeOffer.Capacity);
        for (int i = 0; i < TradeOffer.Capacity; i++)
        {
            // Stored and freshly looted alike; each offer frees its slot for the next item, as a bag refills it.
            Item item = rig.Carried(51500000 + i, persisted: i % 2 == 0);
            Assert.IsTrue(rig.TryOffer(rig.Player, shop, item), "item " + (i + 1) + " goes on the table");
            (item.IsPersisted ? stored : looted).Add(item);
        }

        Item kept = rig.Carried(51500050, persisted: true);
        Assert.IsFalse(rig.TryOffer(rig.Player, shop, kept), "the 51st item does not fit");
        Assert.IsFalse(kept.Locked, "the 51st item stays usable");
        Assert.AreEqual(TradeOffer.Capacity, shop.InitiatorOffer.Count);

        rig.CommitShop(shop);
        Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");
        Item reward = rig.QueueQuestReward();

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        foreach (Item item in stored)
            rig.Store.AssertRow(item, (int)shop.Machine!.Identity.Type, shop.Machine.Identity.Instance, item.InstanceId);
        foreach (Item item in looted)
            Assert.IsFalse(rig.Store.Has(item.InstanceId), "A sold item that was never stored gets no row.");
        Assert.AreSame(rig.Player, rig.Holder(kept), "the player still holds the 51st item");
        rig.AssertStoredWhereHeld(kept);
        rig.AssertStoredWhereHeld(reward);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void PlayerTradeAheadOfAQueuedQuestRewardStoresBoth()
    {
        using var rig = new Rig();
        Item given = rig.Carried(rig.Player, 51222004, persisted: true);
        Item returned = rig.Carried(rig.Partner, 51222005, persisted: false);

        rig.TradeWithPartner(given, returned);
        // Both lanes hold the joint commit; each side's reward is queued behind it.
        Item reward = rig.QueueQuestReward(rig.Player);
        Item partnerReward = rig.QueueQuestReward(rig.Partner);

        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, given);
        rig.AssertStoredWhereHeld(rig.Player, returned);
        rig.AssertStoredWhereHeld(rig.Player, reward);
        rig.AssertStoredWhereHeld(rig.Partner, partnerReward);
    }

    [TestMethod]
    public void TradingARewardWhoseInsertIsStillQueuedStoresItWithTheReceiver()
    {
        using var rig = new Rig();
        Item reward = rig.QueueQuestReward(rig.Player);

        rig.TradeWithPartner(reward, null);
        Item next = rig.QueueQuestReward(rig.Partner);

        rig.Flush.HardFlush(rig.Partner);
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, reward);
        rig.AssertStoredWhereHeld(rig.Partner, next);
    }

    [TestMethod]
    public void InventoryActionAheadOfAQueuedQuestRewardStoresBoth()
    {
        using var rig = new Rig();
        Item looted = rig.Carried(rig.Player, 51222006, persisted: false);
        Item kept = rig.Carried(rig.Player, 51222007, persisted: true);

        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        Assert.IsTrue(rig.Delete(rig.Player, looted), "the delete applied");
        Item reward = rig.QueueQuestReward(rig.Player);

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRetired(looted);
        rig.AssertStoredWhereHeld(rig.Player, kept);
        rig.AssertStoredWhereHeld(rig.Player, reward);
    }

    [TestMethod]
    public void DeletingARewardWhoseInsertIsStillQueuedInsertsThenRetiresIt()
    {
        using var rig = new Rig();
        Item reward = rig.QueueQuestReward(rig.Player);
        Assert.IsTrue(rig.Delete(rig.Player, reward), "the delete applied");
        Item next = rig.QueueQuestReward(rig.Player);

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(reward, (int)IdentityType.None, CharacterId, reward.InstanceId);
        rig.AssertStoredWhereHeld(rig.Player, next);
    }

    // The mirror case. A commit planned while an item was never stored drops it (a hand-in, sale or delete). If a lane
    // action queued ahead of that commit took the item's pending insert, the row was written. The commit then wrote
    // nothing for it, so the row stayed on the player's page: the item came back on the next login after it was handed
    // in, sold (credits paid) or traded away (a duplicate insert).

    [TestMethod]
    public void HandingInAFreshlyLootedItemBehindAnotherQueuedActionLeavesNoLiveRow()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222008, persisted: true);
        Item looted = rig.Carried(rig.Player, 51222009, persisted: false);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        TradeSession knubot = rig.OpenKnubot();
        rig.OfferToKnubot(knubot, looted);
        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0));

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRetired(looted);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void MovingAFreshlyLootedItemTwiceBehindAnotherQueuedActionStoresItWhereItIs()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222016, persisted: true);
        Item looted = rig.Carried(rig.Player, 51222017, persisted: false);
        rig.DirtyMove(rig.Player, looted);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the first move applied");
        Assert.IsTrue(rig.ActionMove(rig.Player, looted), "the second move applied");

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// A sale queued ahead of an inventory action used to take the dirty inventory and store the item's newest move.
    /// The action then wrote the older place it had planned on top of it, so storage held the item where it no longer was.
    /// </summary>
    [TestMethod]
    public void AMoveMadeAfterAQueuedActionIsNotOverwrittenByThatActionsOlderPlace()
    {
        using var rig = new Rig();
        Item sold = rig.Carried(rig.Player, 51222018, persisted: true);
        Item moved = rig.Carried(rig.Player, 51222019, persisted: true);
        TradeSession shop = rig.OpenShop();
        rig.OfferToShop(shop, sold);
        rig.CommitShop(shop);
        Assert.IsTrue(rig.ActionMove(rig.Player, moved), "the move applied");
        rig.DirtyMove(rig.Player, moved);

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Player, moved);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Taking an item out of a mission chest queues its row's move to the player off the tick. The same ordering holds
    /// there: an action queued ahead of that take must not store a later move of the item first, or the take's older
    /// place overwrites it and a relog finds the item where the player no longer has it.
    /// </summary>
    [TestMethod]
    public void AChestTakeQueuedBehindAnotherActionIsNotOverwrittenByItsOlderPlace()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222020, persisted: true);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        Item taken = rig.TakeFromChest(rig.Player, 51222021);
        rig.DirtyMove(rig.Player, taken);

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Player, taken);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void SellingAFreshlyLootedItemBehindAnotherQueuedActionLeavesNoLiveRow()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222010, persisted: true);
        Item looted = rig.Carried(rig.Player, 51222011, persisted: false);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        TradeSession shop = rig.OpenShop();
        rig.OfferToShop(shop, looted);
        rig.CommitShop(shop);
        Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRetired(looted);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void DeletingAFreshlyLootedItemBehindAnotherQueuedActionLeavesNoLiveRow()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222012, persisted: true);
        Item looted = rig.Carried(rig.Player, 51222013, persisted: false);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        Assert.IsTrue(rig.Delete(rig.Player, looted), "the delete applied");

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRetired(looted);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void TradingAFreshlyLootedItemBehindAnotherQueuedActionInsertsItOnceForTheReceiver()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(rig.Player, 51222014, persisted: true);
        Item looted = rig.Carried(rig.Player, 51222015, persisted: false);
        Assert.IsTrue(rig.ActionMove(rig.Player, kept), "the move applied");
        rig.TradeWithPartner(looted, null);

        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, looted);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Team request 8 (bug #648, Shuttleport hand-ins): an item dragged into the Give Item window from an open bag was
    /// refused with a return the client answers by moving its copy into its first free main-inventory slot, while the
    /// server kept the item in the bag; from then on every action naming either slot reached the wrong item until the
    /// player zoned. The client allows the drag, so the server takes the item from the bag, as it does from the inventory.
    /// </summary>
    [TestMethod]
    public void KnubotAddFromAnOpenBagTakesTheItemFromTheBag()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222010);
        TradeSession knubot = rig.OpenKnubot();
        rig.TakeContainerAdds();

        rig.OfferToKnubotFromBag(knubot, bagged);

        Assert.AreSame(bagged, knubot.InitiatorOffer.Items.Values.Single(), "the item is on the table");
        Assert.AreEqual(0, rig.Bag.Content.Count, "the bag slot is empty, as it is on the client");
        Assert.AreEqual(0, rig.TakeContainerAdds().Length, "the client's own move stands; nothing is sent back");

        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0));
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(bagged, (int)rig.Npc.Identity.Type, NpcId, bagged.InstanceId);
    }

    /// <summary>The client takes an item back out of the window into its main inventory, wherever it came from; so does the server.</summary>
    [TestMethod]
    public void KnubotItemFromABagTakenBackOutOfTheWindowLandsInTheMainInventory()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222011);
        TradeSession knubot = rig.OpenKnubot();
        rig.OfferToKnubotFromBag(knubot, bagged);

        rig.RemoveFromKnubot(knubot, knubot.InitiatorOffer.Items.Single().Key);

        Assert.AreEqual(0, knubot.InitiatorOffer.Count);
        Assert.AreEqual(rig.Player.Inventory.Inventory.FindFreeSlot() - 1, rig.SlotOf(bagged), "the first free main-inventory slot");
        Assert.AreEqual(0, rig.Bag.Content.Count);
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(bagged);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>An item goes on a player trade's table straight out of an open bag; the partner ends up holding it, stored under them.</summary>
    [TestMethod]
    public void ItemOfferedFromABagReachesThePartner()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222030);
        TradeSession trade = rig.OpenPlayerTrade();

        Assert.IsTrue(rig.TryOfferFromBag(trade, bagged), "the item is on the table");
        Assert.AreEqual(0, rig.Bag.Content.Count, "the bag slot is empty, as it is on the client");
        Item reward = rig.QueueQuestReward(rig.Player);

        rig.CommitPlayerTrade(trade);
        Assert.AreSame(rig.Partner, rig.Holder(bagged), "the partner holds it");
        Assert.AreSame(rig.Player, rig.Holder(rig.BagItem), "the bag stays with the giver");
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, bagged);
        rig.AssertStoredWhereHeld(rig.Player, reward);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Security Pass - Research Dome 1 (251978) is temporary but not NoDrop, and was refused as a NoDrop item. It trades
    /// with its clock: stored with the receiver's row whichever lane runs first (the giver's own pending write of the
    /// deadline is dropped with the item), and it still runs out there.
    /// </summary>
    [TestMethod]
    [DataRow(true, true, DisplayName = "stored, giver's lane first")]
    [DataRow(true, false, DisplayName = "stored, receiver's lane first")]
    [DataRow(false, true, DisplayName = "never stored, giver's lane first")]
    [DataRow(false, false, DisplayName = "never stored, receiver's lane first")]
    public void ATemporaryItemTradesWithItsClockAndRunsOutAtTheReceiver(bool persisted, bool giverFirst)
    {
        using var rig = new Rig();
        Item pass = rig.Carried(rig.Player, 51222040, persisted);
        DateTime expires = DateTime.UtcNow.AddMinutes(10);
        pass.ExpiresAtUtc = expires;
        // This login's deadline still waits to be stored, as right after a login.
        rig.Player.Inventory.MarkDirty(pass, rig.Player.Inventory.Inventory,
            rig.Player.Inventory.Inventory.Content.Single(entry => ReferenceEquals(entry.Value, pass)).Key);
        TradeSession trade = rig.OpenPlayerTrade();

        Assert.IsTrue(rig.TryOffer(rig.Player, trade, pass), "a temporary item without the NoDrop flag is offered");
        rig.CommitPlayerTrade(trade);
        Assert.AreSame(rig.Partner, rig.Holder(pass));
        rig.Flush.HardFlush(giverFirst ? rig.Player : rig.Partner);
        rig.Flush.HardFlush(giverFirst ? rig.Partner : rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(rig.Partner, pass);
        rig.AssertStorageMatchesMemory();
        Assert.AreEqual(expires, pass.ExpiresAtUtc, "the trade gives no time back");
        Assert.AreEqual(expires.Ticks, rig.Store.Expiry(pass.InstanceId), "the receiver's row holds the deadline");

        Assert.AreEqual(1, TemporaryItems.ExpireDue(rig.Partner, rig.Actions, expires));
        rig.Flush.HardFlush(rig.Partner);
        rig.AssertHealthy();
        rig.Store.AssertRetired(pass);
    }

    /// <summary>A temporary item that is NoDrop stays, a shop takes none at all, and one that ran out on the table is not handed over.</summary>
    [TestMethod]
    public void ATemporaryItemIsRefusedWhenNoDropOrSoldOrOutOfTime()
    {
        using var rig = new Rig();
        Container carried = rig.Player.Inventory.Inventory;
        int boundSlot = carried.FindFreeSlot();
        Item bound = TestWorld.CreateItem(lowId: 3001, highId: 3001, flags: ItemFlags.NoDrop, instanceId: 51222041, name: "Bound");
        Assert.IsTrue(carried.Add(boundSlot, bound));
        rig.Store.Seed(bound, (int)carried.Identity.Type, rig.Player.Identity.Instance, boundSlot);
        bound.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        Item pass = rig.Carried(rig.Player, 51222042, persisted: true);
        pass.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        Item sold = rig.Carried(rig.Partner, 51222043, persisted: true);
        sold.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        Assert.IsTrue(TradeRules.HasNoDropFlag(bound), "fixture: NoDrop");
        Assert.IsFalse(TradeRules.HasNoDropFlag(pass), "fixture: not NoDrop");
        Assert.IsTrue(TradeRules.IsNoDrop(sold), "vendors, mail and player shops still refuse it");

        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsFalse(rig.TryOffer(rig.Player, trade, bound), "NoDrop stays with its owner");
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, pass));
        pass.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        rig.CommitPlayerTrade(trade);
        Assert.IsFalse(rig.Partner.Inventory.Inventory.Content.ContainsValue(pass), "its time ran out on the table");
        rig.TakeBack(trade, pass);
        Assert.AreSame(rig.Player, rig.Holder(pass));
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);
        rig.AssertNoFailure();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>The trade window shows no time left, so the partner is told it before paying for an item about to vanish.</summary>
    [TestMethod]
    public void ThePartnerIsToldHowLongAnOfferedTemporaryItemLasts()
    {
        using var rig = new Rig();
        Item lasting = rig.Carried(rig.Player, 51222045, persisted: true);
        Item pass = rig.Carried(rig.Player, 51222046, persisted: true);
        pass.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(3725);
        TradeSession trade = rig.OpenPlayerTrade();

        Assert.IsTrue(rig.TryOffer(rig.Player, trade, lasting));
        Assert.IsFalse(rig.PartnerSession.Sent.OfType<ChatTextMessage>().Any(), "nothing to tell about a lasting item");
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, pass));
        StringAssert.Contains(rig.PartnerSession.Sent.OfType<ChatTextMessage>().Single().Text, "is temporary: it lasts another 1h 2m ");
    }

    /// <summary>A bag with a temporary item in it (from before bags refused them) is not traded whole.</summary>
    [TestMethod]
    public void ABagHoldingATemporaryItemIsNotTraded()
    {
        using var rig = new Rig();
        rig.InBag(51222047).ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        TradeSession trade = rig.OpenPlayerTrade();

        Assert.IsFalse(rig.TryOffer(rig.Player, trade, rig.BagItem));
        Assert.AreSame(rig.Player, rig.Holder(rig.BagItem));
    }

    /// <summary>A shop's window refuses a temporary item, as before.</summary>
    [TestMethod]
    public void ATemporaryItemIsNotSoldToAShop()
    {
        using var rig = new Rig();
        Item pass = rig.Carried(rig.Player, 51222044, persisted: true);
        pass.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        TradeSession shop = rig.OpenShop();

        Assert.IsFalse(rig.TryOffer(rig.Player, shop, pass));
        Assert.AreSame(rig.Player, rig.Holder(pass));
    }

    /// <summary>An item out of a bag sells to a shop like a carried one.</summary>
    [TestMethod]
    public void ItemOfferedFromABagSellsToAShop()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222031);
        TradeSession shop = rig.OpenShop();

        Assert.IsTrue(rig.TryOfferFromBag(shop, bagged), "the item is on the table");
        Assert.AreEqual(0, rig.Bag.Content.Count);

        rig.CommitShop(shop);
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(bagged, (int)shop.Machine!.Identity.Type, shop.Machine.Identity.Instance, bagged.InstanceId);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Bug #878: an empty bag sells to a shop, as live's do. Its row is retired to the shop like any sold item, the
    /// player keeps no page for it, and a quest reward queued behind the sale is stored where it is held.
    /// </summary>
    [TestMethod]
    public void AnEmptyBagSellsToAShop()
    {
        using var rig = new Rig();
        Item bag = rig.BagItem;
        TradeSession shop = rig.OpenShop();

        Assert.IsTrue(rig.TryOffer(rig.Player, shop, bag), "the empty bag goes on the table");
        rig.CommitShop(shop);
        Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");
        Item reward = rig.QueueQuestReward();

        Assert.IsNull(rig.Holder(bag), "the player no longer holds the bag");
        Assert.IsFalse(rig.Player.Inventory.TryGetBackpackPage(bag.Identity, out _), "the sold bag leaves no page behind");
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.Store.AssertRow(bag, (int)shop.Machine!.Identity.Type, shop.Machine.Identity.Instance, bag.InstanceId);
        rig.AssertStoredWhereHeld(reward);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Bug #878: a bag with anything in it stays with the player, with the client's own line; its item stays inside,
    /// stored under the bag, and nothing is queued.
    /// </summary>
    [TestMethod]
    public void ABagWithAnItemInsideIsNotSoldToAShop()
    {
        using var rig = new Rig();
        Item inside = rig.InBag(51222161);
        int insideSlot = rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, inside)).Key;
        Item bag = rig.BagItem;
        TradeSession shop = rig.OpenShop();
        rig.TakeSent();

        Assert.IsFalse(rig.TryOffer(rig.Player, shop, bag), "a bag holding an item stays off the table");

        Assert.IsTrue(rig.TakeSent().OfType<FeedbackMessage>().Any(message => message.MessageId == ClientFeedback.ContainerMustBeEmptyToSell),
            "the player is told the container must be empty");
        Assert.AreSame(rig.Player, rig.Holder(bag));
        Assert.IsFalse(bag.Locked, "the bag stays usable");
        Assert.AreSame(inside, rig.Bag.Content[insideSlot], "the item stays in the bag");
        Assert.IsFalse(rig.Player.Lane.HasQueuedWork);
        rig.Store.AssertRow(inside, (int)IdentityType.Container, rig.Bag.Identity.Instance, insideSlot);
        rig.AssertNoFailure();
    }

    /// <summary>
    /// Bug #878, the exploit guard: an item that reaches a bag already on the shop's table (by any path) refuses the sale
    /// at commit. Retiring the bag would leave that item's row under a bag nobody holds: lost on relog, or a second copy
    /// if the row were ever read again. The bag stays on the table, the item stays inside, nothing is written, no credits.
    /// </summary>
    [TestMethod]
    public void AnItemThatReachesAnOfferedBagRefusesTheSaleAtCommit()
    {
        using var rig = new Rig();
        Item bag = rig.BagItem;
        TradeSession shop = rig.OpenShop();
        Assert.IsTrue(rig.TryOffer(rig.Player, shop, bag), "the empty bag goes on the table");
        int cash = rig.Player.Stats.GetOrZero(CharacterStat.Cash);

        Item inside = rig.InBag(51222162);
        int insideSlot = rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, inside)).Key;
        rig.TakeSent();
        rig.CommitShop(shop);

        Assert.AreSame(bag, shop.InitiatorOffer.Items.Values.Single(), "the sale did not go through: the bag is still on the table");
        Assert.IsTrue(rig.TakeSent().OfType<FeedbackMessage>().Any(message => message.MessageId == ClientFeedback.ContainerMustBeEmptyToSell));
        Assert.AreEqual(cash, rig.Player.Stats.GetOrZero(CharacterStat.Cash), "no credits for a refused sale");
        Assert.IsTrue(rig.Player.Inventory.TryGetBackpackPage(bag.Identity, out Container page) && ReferenceEquals(page, rig.Bag),
            "the owner keeps the bag's page");
        Assert.AreSame(inside, rig.Bag.Content[insideSlot]);
        Assert.IsFalse(rig.Player.Lane.HasQueuedWork, "nothing was queued");
        rig.Store.AssertRow(inside, (int)IdentityType.Container, rig.Bag.Identity.Instance, insideSlot);
        rig.AssertNoFailure();
    }

    /// <summary>The client takes an item back out of the window into its main inventory, wherever it came from; so does the server.</summary>
    [TestMethod]
    public void ItemFromABagTakenBackOutOfTheTradeWindowLandsInTheMainInventory()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222032);
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOfferFromBag(trade, bagged));

        rig.TakeBack(trade, bagged);

        Assert.AreEqual(0, trade.InitiatorOffer.Count);
        Assert.AreEqual(rig.Player.Inventory.Inventory.FindFreeSlot() - 1, rig.SlotOf(bagged), "the first free main-inventory slot");
        Assert.AreEqual(0, rig.Bag.Content.Count);
        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStoredWhereHeld(bagged);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// A bag one of whose items is on the table does not go on the table whole: that item's row still sits under the bag
    /// until the lane writes its parked row, and the receiver's first open of the bag would load it a second time. Once
    /// the item is back in the main inventory the bag may go.
    /// </summary>
    [TestMethod]
    public void ABagWhoseItemIsOnTheTableIsNotOfferedWhole()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222033);
        Item kept = rig.InBag(51222034);
        Item bag = rig.BagItem;
        int keptSlot = rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, kept)).Key;
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOfferFromBag(trade, bagged));

        Assert.IsFalse(rig.TryOffer(rig.Player, trade, bag), "the bag stays");
        Assert.AreSame(rig.Player, rig.Holder(bag));
        Assert.IsFalse(bag.Locked, "the bag stays usable");

        rig.TakeBack(trade, bagged);
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bag), "with its item back in the main inventory, the bag goes");
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bagged), "and so does the item, now from the main inventory");

        rig.CommitPlayerTrade(trade);
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);

        rig.AssertHealthy();
        Assert.AreSame(rig.Partner, rig.Holder(bagged));
        Assert.AreSame(rig.Partner, rig.Holder(bag));
        rig.AssertStoredWhereHeld(rig.Partner, bagged);
        rig.AssertStoredWhereHeld(rig.Partner, bag);
        rig.Store.AssertRow(kept, (int)IdentityType.Container, rig.Bag.Identity.Instance, keptSlot);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>A locked item in a bag (a pending equip, a timed use) is not put on the table; nothing is sent, the client never moved it.</summary>
    [TestMethod]
    public void ALockedItemInABagIsNotOffered()
    {
        using var rig = new Rig();
        Item bagged = rig.InBag(51222035);
        int bagSlot = rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, bagged)).Key;
        bagged.Locked = true;
        TradeSession trade = rig.OpenPlayerTrade();
        rig.TakeSent();

        Assert.IsFalse(rig.TryOfferFromBag(trade, bagged));

        Assert.AreSame(bagged, rig.Bag.Content[bagSlot], "the server did not move it");
        Assert.AreEqual(0, rig.TakeSent().Length, "no echo: the client keeps it in the bag");
        rig.AssertNoFailure();
    }

    /// <summary>
    /// The client moves a locked item into its window as well. The server keeps a locked item where it is, so the
    /// client's copy is walked back: the return (which the client always answers by taking the item into its first free
    /// main-inventory slot) and then the ordinary move acknowledgement from that slot to the server's slot.
    /// </summary>
    [TestMethod]
    public void KnubotAddOfALockedItemWalksTheClientCopyBackToTheServerSlot()
    {
        using var rig = new Rig();
        Item gap = rig.Carried(51222012, persisted: true);
        Item locked = rig.Carried(51222013, persisted: true);
        int gapSlot = rig.SlotOf(gap);
        int lockedSlot = rig.SlotOf(locked);
        Assert.IsTrue(rig.Delete(rig.Player, gap), "the earlier slot is free again");
        locked.Locked = true;
        TradeSession knubot = rig.OpenKnubot();
        rig.TakeContainerAdds();

        rig.OfferToKnubot(knubot, locked);

        Assert.AreEqual(0, knubot.InitiatorOffer.Count, "a locked item is not taken");
        Assert.AreSame(locked, rig.Player.Inventory.Inventory.Content[lockedSlot], "the server did not move it");
        ContainerAddItem[] told = rig.TakeContainerAdds();
        Assert.AreEqual(2, told.Length, "the return, then the move to the server's slot");
        Assert.AreEqual(IdentityType.KnuBotTradeWindow, told[0].Source.Type);
        Assert.AreEqual(0, told[0].Source.Instance, "the window index the client put it in");
        Assert.AreEqual(0x6F, told[0].Slot);
        Assert.IsTrue(told[1].Source == new Identity { Type = IdentityType.Inventory, Instance = gapSlot }, "from the client's first free slot");
        Assert.IsTrue(told[1].Target == rig.Player.Identity);
        Assert.AreEqual(lockedSlot, told[1].Slot, "to where the server holds it");

        locked.Locked = false;
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>With no free slot before the item's own, the client's return already lands it where the server holds it.</summary>
    [TestMethod]
    public void KnubotAddOfALockedItemWithNoEarlierGapNeedsOnlyTheReturn()
    {
        using var rig = new Rig();
        Item locked = rig.Carried(51222016, persisted: true);
        locked.Locked = true;
        TradeSession knubot = rig.OpenKnubot();
        rig.TakeContainerAdds();

        rig.OfferToKnubot(knubot, locked);

        ContainerAddItem[] told = rig.TakeContainerAdds();
        Assert.AreEqual(1, told.Length);
        Assert.AreEqual(IdentityType.KnuBotTradeWindow, told[0].Source.Type);
        Assert.AreEqual(0x6F, told[0].Slot);
        Assert.AreSame(locked, rig.Player.Inventory.Inventory.Content[rig.SlotOf(locked)]);
        locked.Locked = false;
        rig.AssertHealthy();
    }

    /// <summary>
    /// A locked bag item stays in the bag at its slot: the client's copy is returned (first free main-inventory slot),
    /// deleted from that slot, and the open bag's contents are sent again, so a gap below the item's slot cannot put
    /// the copy in the wrong bag slot.
    /// </summary>
    [TestMethod]
    public void KnubotAddOfALockedBagItemReturnsTheCopyAndShowsTheBagAsItIs()
    {
        using var rig = new Rig();
        Item gone = rig.InBag(51222019);
        Item bagged = rig.InBag(51222017);
        int bagSlot = rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, bagged)).Key;
        Assert.IsTrue(rig.Bag.Remove(rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, gone)).Key) != null, "a gap below the item");
        bagged.Locked = true;
        TradeSession knubot = rig.OpenKnubot();
        rig.TakeSent();

        rig.OfferToKnubotFromBag(knubot, bagged);

        Assert.AreEqual(0, knubot.InitiatorOffer.Count);
        Assert.AreSame(bagged, rig.Bag.Content[bagSlot], "the server did not move it");
        MessageBody[] told = rig.TakeSent();
        Assert.AreEqual(3, told.Length, "the return, the delete of the landed copy, the bag's contents");
        var back = (ContainerAddItem)told[0];
        Assert.AreEqual(IdentityType.KnuBotTradeWindow, back.Source.Type);
        Assert.AreEqual(0x6F, back.Slot);
        var delete = (CharacterActionMessage)told[1];
        Assert.AreEqual(CharacterActionType.DeleteItem, delete.Action);
        Assert.IsTrue(delete.Target == new Identity { Type = IdentityType.Inventory, Instance = rig.Player.Inventory.Inventory.FindFreeSlot() },
            "the client's first free main-inventory slot, where its copy landed");
        var contents = (InventoryUpdateMessage)told[2];
        Assert.IsTrue(contents.InventoryIdentity == rig.Bag.Identity);
        Assert.AreEqual(Rig.BagHandle, contents.Handle);
        Assert.AreEqual(1, contents.Items.Length);
        Assert.AreEqual(bagSlot, contents.Items[0].Placement, "the item at its real bag slot");
        Assert.AreEqual(bagged.LowId, contents.Items[0].ItemLowId);
        bagged.Locked = false;
        rig.AssertHealthy();
    }

    /// <summary>An add naming an empty server slot: the client's copy is sent where the client will put it; nothing on the server moves.</summary>
    [TestMethod]
    public void KnubotAddNamingAnEmptySlotOnlyReturnsTheClientCopy()
    {
        using var rig = new Rig();
        Item kept = rig.Carried(51222018, persisted: true);
        TradeSession knubot = rig.OpenKnubot();
        rig.TakeContainerAdds();

        rig.OfferToKnubotAt(knubot, new Identity { Type = IdentityType.Inventory, Instance = rig.SlotOf(kept) + 5 });

        Assert.AreEqual(0, knubot.InitiatorOffer.Count);
        ContainerAddItem[] told = rig.TakeContainerAdds();
        Assert.AreEqual(1, told.Length);
        Assert.AreEqual(IdentityType.KnuBotTradeWindow, told[0].Source.Type);
        Assert.AreEqual(0x6F, told[0].Slot);
        Assert.AreSame(kept, rig.Player.Inventory.Inventory.Content[rig.SlotOf(kept)]);
        rig.AssertHealthy();
    }

    /// <summary>
    /// Every queued commit in random order against everything else that queues, moves or dirties an item, with the lanes
    /// driven at random points. This catches an ordering hole that no case above names. Whatever the interleaving, no
    /// write may reach a row ahead of its insert, nothing is quarantined, and storage ends exactly where memory holds each
    /// item. A failure names the seed and the steps that led to it.
    /// </summary>
    /// <summary>
    /// LE-02: a trade's joint commit sits in both lanes. When the giver's lane fails terminally ahead of it (here the
    /// database refuses an earlier retire, as it refuses retiring a bag with rows) and is discarded, the joint never
    /// runs. The partner's memory shows a trade storage will never hold, so the partner is quarantined at once and its
    /// lane emptied, instead of playing on unsaved until a forced save failed hours later.
    /// </summary>
    /// <summary>
    /// A Unique the receiver keeps in the bank counts as owned: the offer is refused, and a copy banked after the offer
    /// is caught at the commit, so the trade never hands over a second one. Storage ends where memory is either way.
    /// </summary>
    [TestMethod]
    public void AUniqueTheReceiverKeepsInTheBankRefusesTheTradeAtTheOfferAndAtTheCommit()
    {
        using (var rig = new Rig())
        {
            Item given = rig.CarriedUnique(rig.Player, 51222010);
            rig.BankedUnique(rig.Partner, 51222011);
            TradeSession session = rig.OpenPlayerTrade();

            Assert.IsFalse(rig.TryOffer(rig.Player, session, given), "the partner owns one in the bank: refused at the offer");
            Assert.AreSame(rig.Player, rig.Holder(given));
            rig.AssertStorageMatchesMemory();
        }

        using (var rig = new Rig())
        {
            Item given = rig.CarriedUnique(rig.Player, 51222012);
            TradeSession session = rig.OpenPlayerTrade();
            Assert.IsTrue(rig.TryOffer(rig.Player, session, given), "nothing owned yet: the offer stands");
            rig.BankedUnique(rig.Partner, 51222013);

            rig.CommitPlayerTrade(session);
            Assert.IsTrue(session.OfferFor(rig.Player).Items.Values.Any(offered => ReferenceEquals(offered, given)),
                "banked after the offer: the commit refuses it and the item stays on the table");
            Assert.AreEqual(0, rig.Partner.Inventory.Inventory.Content.Count, "the partner received nothing");
            rig.TakeBack(session, given);
            Assert.AreSame(rig.Player, rig.Holder(given));
            rig.Flush.HardFlush(rig.Player);
            rig.Flush.HardFlush(rig.Partner);
            rig.AssertNoFailure();
            rig.AssertStoredWhereHeld(rig.Player, given);
            rig.AssertStorageMatchesMemory();
        }
    }

    [TestMethod]
    public void ADiscardedLaneAbandonsItsTradeAndQuarantinesThePartnerAtOnce()
    {
        using var rig = new Rig();
        Item doomed = rig.Carried(51222101, persisted: true);
        Item given = rig.Carried(51222102, persisted: true);
        Item returned = rig.Carried(rig.Partner, 51222103, persisted: true);
        int givenSlot = rig.SlotOf(given);
        int returnedSlot = rig.Partner.Inventory.Inventory.Content.Single(pair => ReferenceEquals(pair.Value, returned)).Key;
        rig.Store.Refuse = batch => batch.Locations.Any(location => location.InstanceId == doomed.InstanceId);

        Assert.IsTrue(rig.Delete(rig.Player, doomed), "the delete is applied in memory and queued");
        rig.TradeWithPartner(given, returned);
        Assert.IsTrue(rig.Partner.Lane.HasQueuedWork, "the joint sits in the partner's lane");

        Assert.ThrowsExactly<InvalidOperationException>(() => rig.Flush.HardFlush(rig.Player));

        Assert.IsTrue(rig.Player.IsPersistenceQuarantined);
        Assert.IsTrue(rig.Partner.IsPersistenceQuarantined, "the partner's memory shows a trade that will never be stored");
        Assert.AreEqual(SessionState.Closed, rig.PartnerSession.State, "the partner reloads from storage");
        Assert.IsFalse(rig.Player.Lane.HasQueuedWork);
        Assert.IsFalse(rig.Partner.Lane.HasQueuedWork, "the abandoned joint is gone from the partner's lane");
        // Storage never saw the trade or the delete: a relog loads every item where it was.
        rig.Store.AssertRow(doomed, (int)IdentityType.Inventory, CharacterId, rig.Store.Rows().Single(row => row.Key == doomed.InstanceId).Value.Slot);
        rig.Store.AssertRow(given, (int)IdentityType.Inventory, CharacterId, givenSlot);
        rig.Store.AssertRow(returned, (int)IdentityType.Inventory, PartnerId, returnedSlot);
        // A later hard flush of the partner writes nothing from its stale memory.
        rig.Flush.HardFlush(rig.Partner);
        rig.Store.AssertRow(returned, (int)IdentityType.Inventory, PartnerId, returnedSlot);
    }

    /// <summary>
    /// LE-03: taking a worn item off into a bag is delayed by its equip delay. While that move is pending the bag is
    /// locked, so it cannot be put on the trade table; the move then completes into the bag, which is still the player's.
    /// </summary>
    [TestMethod]
    public void ABagReceivingAPendingUnequipCannotBeOfferedUntilTheMoveCompletes()
    {
        using var rig = new Rig();
        InventoryMoveService moves = rig.Moves();
        Item worn = rig.Worn(51222111);
        Item bag = rig.BagItem;
        TradeSession trade = rig.OpenPlayerTrade();

        rig.UnequipIntoBag(moves, worn);
        Assert.IsTrue(moves.HasPending(CharacterId), "the unequip waits for its equip delay");
        Assert.IsTrue(worn.Locked);
        Assert.IsTrue(bag.Locked, "the destination bag is locked while the move is pending");
        Assert.IsFalse(rig.TryOffer(rig.Player, trade, bag), "a locked bag cannot be put on the table");

        moves.Tick(rig.Player.Playfield!, 60);
        Assert.IsFalse(moves.HasPending(CharacterId));
        Assert.IsFalse(bag.Locked, "the bag is free again once the move completed");
        Assert.IsTrue(rig.Bag.Content.Values.Any(item => ReferenceEquals(item, worn)), "the item landed in the bag");
        Assert.IsFalse(rig.Player.Inventory.Armor.Content.Values.Any(item => ReferenceEquals(item, worn)));
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bag), "the bag can be offered afterwards");
        rig.Flush.HardFlush(rig.Player);
        rig.Store.AssertRow(worn, (int)IdentityType.Container, rig.Bag.Identity.Instance,
            rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, worn)).Key);
        rig.AssertNoFailure();
    }

    /// <summary>
    /// LE-03 the other way round: a bag already on the table (locked by the offer) takes no unequip, so the trade that
    /// follows carries the bag as it was offered and the worn item stays worn.
    /// </summary>
    [TestMethod]
    public void AnOfferedBagTakesNoPendingUnequipAndTradesAsOffered()
    {
        using var rig = new Rig();
        InventoryMoveService moves = rig.Moves();
        Item worn = rig.Worn(51222121);
        Item bag = rig.BagItem;
        int wornSlot = rig.Player.Inventory.Armor.Offset;
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bag), "the free bag goes on the table");

        rig.UnequipIntoBag(moves, worn);
        Assert.IsFalse(moves.HasPending(CharacterId), "a bag on the table takes nothing");
        Assert.AreSame(worn, rig.Player.Inventory.Armor.Content[wornSlot], "the item stays worn");
        Assert.IsFalse(worn.Locked);

        rig.CommitPlayerTrade(trade);

        Assert.AreSame(rig.Partner, rig.Holder(bag), "the bag changed hands as offered");
        Assert.IsFalse(rig.Player.Inventory.TryGetBackpackPage(bag.Identity, out _), "the giver no longer has the bag's page");
        Assert.IsTrue(rig.Partner.Inventory.TryGetBackpackPage(bag.Identity, out Container moved) && ReferenceEquals(moved, rig.Bag), "it went with the bag");
        moves.Tick(rig.Player.Playfield!, 60);
        Assert.AreSame(worn, rig.Player.Inventory.Armor.Content[wornSlot]);
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);
        rig.Store.AssertRow(worn, (int)IdentityType.ArmorPage, CharacterId, wornSlot);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// LE-03: an item inside an offered bag that becomes locked after the offer (an equip from inside the bag is
    /// pending) refuses the trade at commit, not only at the offer; the row is never written under another player's bag.
    /// </summary>
    [TestMethod]
    public void ATradeIsRefusedAtCommitWhenAnItemInsideTheOfferedBagBecameLocked()
    {
        using var rig = new Rig();
        Item inside = rig.InBag(51222141);
        Item bag = rig.BagItem;
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bag), "the bag goes on the table");

        inside.Locked = true; // a pending equip from inside the bag, as InventoryMoveService locks it
        rig.CommitPlayerTrade(trade);

        Assert.IsTrue(trade.InitiatorOffer.Items.Values.Any(item => ReferenceEquals(item, bag)), "the trade did not go through: the bag is still on the table");
        Assert.AreNotSame(rig.Partner, rig.Holder(bag), "the partner never received the bag");
        Assert.IsTrue(rig.Player.Inventory.TryGetBackpackPage(bag.Identity, out Container page) && ReferenceEquals(page, rig.Bag),
            "the owner keeps the bag's page");
        Assert.IsTrue(rig.Bag.Content.Values.Any(item => ReferenceEquals(item, inside)));
        Assert.IsFalse(rig.Partner.Lane.HasQueuedWork, "no joint commit was queued");
        rig.Store.AssertRow(inside, (int)IdentityType.Container, rig.Bag.Identity.Instance,
            rig.Bag.Content.Single(pair => ReferenceEquals(pair.Value, inside)).Key);
        rig.Store.AssertRow(bag, (int)IdentityType.Inventory, CharacterId, rig.Store.Rows().Single(row => row.Key == bag.InstanceId).Value.Slot);
    }

    /// <summary>
    /// LE-03, the last line of defence: a pending move whose destination page is no longer the player's (the bag changed
    /// hands by any path) is dropped at completion. The item stays where it was and no row is written under a page
    /// another player now holds.
    /// </summary>
    [TestMethod]
    public void APendingMoveIntoABagThatLeftThePlayerIsDroppedAtCompletion()
    {
        using var rig = new Rig();
        InventoryMoveService moves = rig.Moves();
        Item worn = rig.Worn(51222131);
        Item bag = rig.BagItem;
        Container bagPage = rig.Bag;
        int wornSlot = rig.Player.Inventory.Armor.Offset;

        rig.UnequipIntoBag(moves, worn);
        Assert.IsTrue(moves.HasPending(CharacterId));
        // The bag changes hands: the giver's page is forgotten, as a committed trade forgets it.
        rig.Player.Inventory.ForgetBackpackPage(bag.Identity);

        moves.Tick(rig.Player.Playfield!, 60);

        Assert.IsFalse(moves.HasPending(CharacterId));
        Assert.AreSame(worn, rig.Player.Inventory.Armor.Content[wornSlot], "the item stays worn");
        Assert.AreEqual(0, bagPage.Content.Count, "nothing landed in the page that left");
        Assert.IsFalse(worn.Locked);
        rig.Flush.HardFlush(rig.Player);
        rig.Store.AssertRow(worn, (int)IdentityType.ArmorPage, CharacterId, wornSlot);
    }

    /// <summary>
    /// EXPLOIT: an item taken out of a bag just before the bag is traded. The receiver opened the bag before the database
    /// caught up, loaded the old row and both players held the item. The page now goes with the bag, so there is one copy.
    /// </summary>
    [TestMethod]
    public void ABagTradedRightAfterAnItemLeftItHoldsNoSecondCopyForTheReceiver()
    {
        using var rig = new Rig();
        Item kept = rig.InBag(51222201);
        Item taken = rig.InBag(51222202);
        Item bag = rig.BagItem;
        rig.BagToInventory(rig.Player, taken);
        TradeSession trade = rig.OpenPlayerTrade();
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, bag));
        rig.CommitPlayerTrade(trade);

        // Nothing has reached the database yet: the row of the taken item still says "in the bag".
        rig.Store.AssertRow(taken, (int)IdentityType.Container, rig.Bag.Identity.Instance, rig.Store.Rows().Single(row => row.Key == taken.InstanceId).Value.Slot);
        Assert.IsTrue(rig.Partner.Inventory.TryGetBackpackPage(bag.Identity, out Container page) && page.IsHydrated,
            "the receiver never loads the bag from rows that are behind");
        Assert.IsTrue(page.Content.Values.Any(item => ReferenceEquals(item, kept)));
        Assert.IsFalse(page.Content.Values.Any(item => item.InstanceId == taken.InstanceId), "a second copy");
        Assert.IsFalse(page.IsOpen);
        Assert.AreEqual(0, page.InventoryHandle, "the receiver's client is introduced to it on first use");
        Assert.AreSame(bag, page.LinkedItem);
        Assert.IsFalse(rig.Player.Inventory.TryGetBackpackPage(bag.Identity, out _), "the giver can no longer reach into it");

        rig.Flush.HardFlush(rig.Partner);
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// EXPLOIT: X is deleted, then Y is deleted and Z moved into Y's slot, before the lane runs. X's transaction used to
    /// take Z's move with it while Y's row still held the slot; the database refused and the character was thrown out,
    /// rolled back to storage, on demand.
    /// </summary>
    [TestMethod]
    public void ASlotEmptiedByALaterQueuedActionIsNotFilledInStorageAheadOfIt()
    {
        using var rig = new Rig();
        Item moved = rig.Carried(51222211, persisted: true);
        Item vacates = rig.Carried(51222212, persisted: true);
        Item first = rig.Carried(51222213, persisted: true);
        int slot = rig.SlotOf(vacates);
        Assert.IsTrue(rig.Delete(rig.Player, first));
        Assert.IsTrue(rig.Delete(rig.Player, vacates));
        rig.DirtyMove(rig.Player, moved);
        Assert.AreEqual(slot, rig.SlotOf(moved), "the emptied slot is the first free one");

        rig.Flush.HardFlush(rig.Player);

        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// EXPLOIT: a used item's credits or experience reached storage in a stat checkpoint while its removal still waited for
    /// the inventory flush: a crash in between gave the item back and kept the reward. Both are one transaction now.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ACheckpointStoresCashOnlyTogetherWithTheItemItCameFrom(bool rewardSync)
    {
        using var rig = new Rig();
        Item used = rig.Carried(51222501, persisted: true);
        int slot = rig.Player.Inventory.Inventory.Content.Single(pair => ReferenceEquals(pair.Value, used)).Key;
        rig.Player.Stats.Set(CharacterStat.Cash, 6000, StatDetail.Base);
        rig.InventoryToBag(rig.Player, used);
        Item looted = rig.Carried(51222502, persisted: false);

        if (rewardSync)
            rig.SyncStat(rig.Player, CharacterStat.Cash, 6000);
        else
            rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        Assert.AreEqual(6000, rig.Store.Stat(CharacterId, CharacterStat.Cash));
        Assert.AreEqual(0, rig.Store.StatsWrittenAlone, "no write stored the cash without the inventory change made before it");
        Assert.AreNotEqual((int)IdentityType.Inventory, rig.Store.Rows().Single(row => row.Key == used.InstanceId).Value.Type, "slot " + slot);
        Assert.IsTrue(rig.Store.Has(looted.InstanceId));
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// The combined write's stats land, then a later step of the same lane entry fails and is tried again: the rows it
    /// already stored are not inserted twice, and nothing is lost when the write itself is what failed.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ACheckpointTriedAgainStoresItsRowsOnce(bool rowsLandedFirst)
    {
        using var rig = new Rig();
        Item looted = rig.Carried(51222601, persisted: false);
        rig.Player.Stats.Set(CharacterStat.Cash, 7000, StatDetail.Base);
        if (rowsLandedFirst)
            rig.Store.FailCheckpoints = 1;
        else
            rig.Store.FailBatches = 1;

        // Somewhere to resume: the location is stored after the rows and stats, so it can be the step that fails.
        using var none = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        rig.Player.Playfield = BarePlayfield.Create(4582, none);

        rig.Checkpoint(rig.Player);
        Assert.ThrowsException<TimeoutException>(() => rig.Flush.HardFlush(rig.Player));
        Assert.AreEqual(rowsLandedFirst, rig.Store.Has(looted.InstanceId), "fixture: which step failed");
        rig.Flush.HardFlush(rig.Player);

        Assert.AreEqual(0, rig.Store.FailBatches + rig.Store.FailCheckpoints, "fixture: the write failed once");
        Assert.AreEqual(7000, rig.Store.Stat(CharacterId, CharacterStat.Cash));
        rig.AssertStorageMatchesMemory();
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    /// <summary>
    /// EXPLOIT: an item bought through a used item ("Hit Cash -50" and "SpawnItem") was stored by the lane's own flush
    /// moments later, its cost only by a checkpoint seconds after: a crash in between kept the item and the credits. The
    /// writer now leaves the rows to the checkpoint, which stores both in one transaction.
    /// </summary>
    [TestMethod]
    public void TheWriterNeverStoresABoughtItemAheadOfItsCost()
    {
        using var rig = new Rig();
        using var writer = new InventoryFlushService(id => id == CharacterId ? rig.Player : null, () => [], rig.Store, rig.Log);
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        rig.Player.Stats.Set(CharacterStat.Cash, 950, StatDetail.Base);
        Item bought = rig.Carried(51222701, persisted: false);
        int writtenAlone = rig.Store.StatsWrittenAlone;
        writer.NotifyDirty(rig.Player);
        Thread.Sleep(1000);
        Assert.IsFalse(rig.Store.Has(bought.InstanceId), "the item is not stored while its cost is not");

        // The next tick: the checkpoint the writer asked for is due at once, not after its usual quiet period.
        rig.Snapshots.CheckpointIfDue(rig.Player, writer);
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Store.Has(bought.InstanceId), 5000));
        Assert.AreEqual(950, rig.Store.Stat(CharacterId, CharacterStat.Cash));
        Assert.AreEqual(writtenAlone, rig.Store.StatsWrittenAlone);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// EXPLOIT: every other save that takes the dirty rows (another item's delete, a trade, a chest take, a zone change)
    /// stored the bought item without its cost as well. A crash after any single write must never leave one without the other.
    /// </summary>
    [TestMethod]
    [DataRow("delete")]
    [DataRow("chest")]
    [DataRow("trade")]
    [DataRow("trade the bought item")]
    [DataRow("npc trade")]
    [DataRow("zone")]
    public void NoSaveStoresABoughtItemWithoutItsCost(string route)
    {
        using var rig = new Rig();
        Item other = rig.Carried(51222901, persisted: true);
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        rig.Player.Stats.Set(CharacterStat.Cash, 950, StatDetail.Base);
        Item bought = rig.Carried(51222902, persisted: false);
        var torn = new List<string>();
        int writes = 0;
        rig.Store.Written = () =>
        {
            writes++;
            if (rig.Store.Has(bought.InstanceId) != (rig.Store.Stat(CharacterId, CharacterStat.Cash) == 950))
                torn.Add("write " + writes);
        };
        switch (route)
        {
            case "delete": Assert.IsTrue(rig.Delete(rig.Player, other)); break;
            case "chest": rig.TakeFromChest(rig.Player, 51222903); break;
            case "trade": rig.TradeWithPartner(other, null); break;
            case "trade the bought item": rig.TradeWithPartner(bought, null); break;
            case "npc trade": rig.OfferToKnubot(rig.OpenKnubot(), other); Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 0)); break;
        }
        rig.Flush.HardFlush(rig.Player);
        rig.Flush.HardFlush(rig.Partner);

        Assert.IsTrue(writes > 0 && rig.Store.Has(bought.InstanceId), "fixture: it was stored");
        Assert.AreEqual(string.Empty, string.Join(", ", torn));
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// EXPLOIT: a trade raised the stored credits without the checkpoint's baseline knowing. Spending exactly that much on a
    /// bought item then looked like no change: the item was stored, the spending never.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CreditsBackAtTheirOldAmountAfterATradeAreStillStored(bool throughTheAction)
    {
        using var rig = new Rig();
        Item sold = rig.Carried(51222921, persisted: true);
        rig.Player.Stats.Set(CharacterStat.Cash, 1000, StatDetail.Base);
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        rig.OfferToKnubot(rig.OpenKnubot(), sold);
        Assert.IsTrue(rig.Trades.TryCommitKnubot(rig.Player, rig.Npc, 50));
        rig.Flush.HardFlush(rig.Player, onOwnTick: false);
        Assert.AreEqual(950, rig.Store.Stat(CharacterId, CharacterStat.Cash), "fixture: the trade stored its credits");

        rig.Player.Stats.Set(CharacterStat.Cash, 1000, StatDetail.Base);
        Item bought = rig.Carried(51222922, persisted: false);
        if (throughTheAction)
            Assert.IsTrue(rig.Delete(rig.Player, bought));
        else
            rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);
        Assert.AreEqual(1000, rig.Store.Stat(CharacterId, CharacterStat.Cash));
        rig.AssertHealthy();
    }

    /// <summary>
    /// EXPLOIT: a chest settles its takers' saves from its own playfield's tick, where a taker's stats can not be read. It
    /// stores what is queued and leaves an item bought since to the taker's own checkpoint.
    /// </summary>
    [TestMethod]
    public void AFlushFromAnotherPlayfieldLeavesABoughtItemToItsCheckpoint()
    {
        using var rig = new Rig();
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);
        Item taken = rig.TakeFromChest(rig.Player, 51222931);
        rig.Player.Stats.Set(CharacterStat.Cash, 950, StatDetail.Base);
        Item bought = rig.Carried(51222932, persisted: false);

        rig.Flush.HardFlush(rig.Player, onOwnTick: false);
        Assert.AreEqual((int)IdentityType.Inventory, rig.Store.Rows().Single(row => row.Key == taken.InstanceId).Value.Type, "the take is stored");
        Assert.IsFalse(rig.Store.Has(bought.InstanceId), "not without its cost");

        rig.Flush.HardFlush(rig.Player);
        Assert.IsTrue(rig.Store.Has(bought.InstanceId));
        Assert.AreEqual(950, rig.Store.Stat(CharacterId, CharacterStat.Cash));
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// The stats a delete stores alongside are those of its own moment: a reward stored in between, ahead of it in the
    /// lane, is not put back to the credits from before it.
    /// </summary>
    [TestMethod]
    public void StatsStoredWithAnActionNeverOverwriteNewerOnes()
    {
        using var rig = new Rig();
        Item other = rig.Carried(51222911, persisted: true);
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        rig.Player.Stats.Set(CharacterStat.Cash, 950, StatDetail.Base);
        // As a quest reward commits: storage is paid in the lane, memory after it.
        rig.Flush.Enqueue(rig.Player, () =>
        {
            var paid = new List<StatRecord> { new() { StatId = (int)CharacterStat.Cash, StatValue = 5950 } };
            rig.Store.SaveOnlineCheckpoint(CharacterId, null, paid);
            lock (rig.Player.PersistenceGate)
                rig.Player.SaveState.MarkCommitted(rig.Player.SaveState.NextSequence(), paid, location: null);
        });
        Assert.IsTrue(rig.Delete(rig.Player, other));
        var cash = new List<int>();
        rig.Store.Written = () => cash.Add(rig.Store.Stat(CharacterId, CharacterStat.Cash));
        rig.Player.Stats.Set(CharacterStat.Cash, 5950, StatDetail.Base);
        rig.Flush.HardFlush(rig.Player);

        Assert.IsTrue(cash.Count > 0 && cash.All(value => value == 5950), string.Join(",", cash));
        rig.AssertHealthy();
    }

    /// <summary>A character whose tick takes no checkpoint still gets its items saved, and items without a stat change do not wait.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TheWriterStoresItemsWithoutACheckpointWhenNoneComes(bool statsChanged)
    {
        using var rig = new Rig();
        using var writer = new InventoryFlushService(id => id == CharacterId ? rig.Player : null, () => [], rig.Store, rig.Log)
            { CheckpointWaitMilliseconds = 1000 };
        rig.Checkpoint(rig.Player);
        rig.Flush.HardFlush(rig.Player);

        if (statsChanged)
            rig.Player.Stats.Set(CharacterStat.Cash, 950, StatDetail.Base);
        Item looted = rig.Carried(51222801, persisted: false);
        writer.NotifyDirty(rig.Player);
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Store.Has(looted.InstanceId), statsChanged ? 8000 : 1800));
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// The client places everything it received at once and folds the merging stacks in after that, so an item behind a
    /// merged stack lands past the slot that stack was parked in (team request 219: armor and ring one slot off).
    /// </summary>
    [TestMethod]
    public void ItemsBehindAMergedStackLandWhereTheClientPlacesThem()
    {
        using var rig = new Rig();
        Item stack = rig.CarriedStack(rig.Partner, 51223001, 6000, 100);
        rig.Carried(rig.Partner, 51223002, persisted: true);
        Item ammo = rig.CarriedStack(rig.Player, 51223003, 6000, 40);
        Item armor = rig.Carried(rig.Player, 51223004, persisted: true);
        Item ring = rig.Carried(rig.Player, 51223005, persisted: true);
        int first = rig.Partner.Inventory.Inventory.Offset;

        rig.TradeAsTheClientSeesIt([ammo, armor, ring], []);

        Assert.AreEqual(140, stack.StackCount);
        Assert.AreEqual(first + 3, rig.SlotOn(rig.Partner, armor));
        Assert.AreEqual(first + 4, rig.SlotOn(rig.Partner, ring));
        rig.Store.AssertRetired(ammo);
    }

    /// <summary>Each merging stack is parked in a slot of its own: a shared source slot left the second one on the client.</summary>
    [TestMethod]
    public void TwoMergedStacksEachNameTheSlotTheClientParkedThemIn()
    {
        using var rig = new Rig();
        Item stack = rig.CarriedStack(rig.Partner, 51223001, 6000, 100);
        Item ammo = rig.CarriedStack(rig.Player, 51223003, 6000, 40);
        Item more = rig.CarriedStack(rig.Player, 51223004, 6000, 7);

        rig.TradeAsTheClientSeesIt([ammo, more], []);

        Assert.AreEqual(147, stack.StackCount);
        rig.Store.AssertRetired(ammo);
        rig.Store.AssertRetired(more);
    }

    /// <summary>With one free slot the client can park only one merging stack; the next goes to overflow, whole and stored.</summary>
    [TestMethod]
    public void AMergingStackWithNoSlotToParkInGoesToOverflow()
    {
        using var rig = new Rig();
        Item stack = rig.CarriedStack(rig.Partner, 51223001, 6000, 100);
        Container page = rig.Partner.Inventory.Inventory;
        for (int id = 51224000; page.Capacity - page.Content.Count > 1; id++)
            rig.Carried(rig.Partner, id, persisted: true);
        Item ammo = rig.CarriedStack(rig.Player, 51223003, 6000, 40);
        Item more = rig.CarriedStack(rig.Player, 51223004, 6000, 7);

        rig.TradeAsTheClientSeesIt([ammo, more], []);

        Assert.AreEqual(140, stack.StackCount);
        Assert.AreEqual(7, more.StackCount);
        Assert.AreSame(more, rig.Partner.Inventory.Overflow.Content.Values.Single());
        rig.Store.AssertRetired(ammo);
    }

    /// <summary>
    /// A trade that would push the receiver's overflow past what it keeps is refused: the trim would delete an item, one
    /// the receiver already had or one just traded.
    /// </summary>
    [TestMethod]
    [DataRow(20, 2)]
    [DataRow(0, 22)]
    public void ATradeThatWouldTrimTheOverflowIsRefusedAndNothingIsLost(int inOverflow, int stacks)
    {
        using var rig = new Rig();
        Assert.AreEqual(20, OverflowGrants.Capacity(rig.Partner));
        Item stack = rig.CarriedStack(rig.Partner, 51223001, 6000, 100);
        Container page = rig.Partner.Inventory.Inventory;
        for (int id = 51224000; page.Capacity - page.Content.Count > 1; id++)
            rig.Carried(rig.Partner, id, persisted: true);
        Container overflow = rig.Partner.Inventory.Overflow;
        for (int i = 0; i < inOverflow; i++)
        {
            Item held = TestWorld.CreateItem(instanceId: 51225000 + i);
            Assert.IsTrue(overflow.Add(overflow.Offset + i, held));
            rig.Store.Seed(held, (int)overflow.Identity.Type, rig.Partner.Identity.Instance, overflow.Offset + i);
        }
        TradeSession trade = rig.OpenPlayerTrade();
        for (int i = 0; i < stacks; i++)
            Assert.IsTrue(rig.TryOffer(rig.Player, trade, rig.CarriedStack(rig.Player, 51226000 + i, 6000, 5)));

        rig.CommitPlayerTrade(trade);

        Assert.AreEqual(stacks, trade.InitiatorOffer.Count, "the stacks are still on the table");
        Assert.AreEqual(100, stack.StackCount);
        Assert.AreEqual(inOverflow, overflow.Content.Count);

        // One fewer fits exactly.
        rig.TakeOffTheTable(rig.Player, trade, stacks - 1);
        rig.CommitAsTheClientSeesIt(trade);
        Assert.AreEqual(105, stack.StackCount);
        Assert.AreEqual(20, overflow.Content.Count);
    }

    /// <summary>A shop sends each item's AddTemplate and JoinItems before the next item, so the slot a merged stack was parked in is free again.</summary>
    [TestMethod]
    public void AShopPurchaseBehindAMergedStackTakesTheSlotItWasParkedIn()
    {
        using var rig = new Rig();
        rig.CarriedStack(rig.Player, 51223001, 6000, 100);
        Item ammo = TestWorld.CreateItem(lowId: 6000, highId: 6000, instanceId: 51223002, persisted: false, can: CanFlags.Stackable, stackCount: 5);
        Item other = TestWorld.CreateItem(instanceId: 51223003, persisted: false);
        MethodInfo plan = typeof(TradeService).GetMethod("TryPlanDeliveries", BindingFlags.Static | BindingFlags.NonPublic)!;
        var deliveries = (System.Collections.IList)Activator.CreateInstance(plan.GetParameters()[2].ParameterType)!;

        // Type.Missing: the default the shop paths use.
        Assert.IsTrue((bool)plan.Invoke(null, BindingFlags.OptionalParamBinding | BindingFlags.InvokeMethod, null,
            [new[] { ammo, other }, rig.Player, deliveries, Type.Missing], null)!);

        int free = rig.Player.Inventory.Inventory.Offset + 1;
        CollectionAssert.AreEqual(new[] { free, free },
            deliveries.Cast<object>().Select(d => (int)d.GetType().GetProperty("Slot")!.GetValue(d)!).ToArray());
    }

    /// <summary>Items taken off the table and put back fill its slots again out of order; the client still places by trade slot.</summary>
    [TestMethod]
    public void ItemsPutBackOnTheTableArePlacedByTradeSlot()
    {
        using var rig = new Rig();
        Item[] items = [.. Enumerable.Range(0, 4).Select(i => rig.Carried(rig.Player, 51223010 + i, persisted: true))];
        TradeSession trade = rig.OpenPlayerTrade();
        foreach (Item item in items)
            Assert.IsTrue(rig.TryOffer(rig.Player, trade, item));
        rig.TakeOffTheTable(rig.Player, trade, 0);
        rig.TakeOffTheTable(rig.Player, trade, 1);
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, items[0]));
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, items[1]));

        rig.CommitAsTheClientSeesIt(trade);

        int first = rig.Partner.Inventory.Inventory.Offset;
        for (int i = 0; i < items.Length; i++)
            Assert.AreEqual(first + i, rig.SlotOn(rig.Partner, items[i]));
    }

    /// <summary>Both sides trade random stacks and items: slots, counts and stored rows match the client's, and nothing is made or lost.</summary>
    [TestMethod]
    public void RandomPlayerTradesLeaveTheClientsSlotsOnTheServer()
    {
        for (int seed = 1; seed <= 200; seed++)
        {
            using var rig = new Rig();
            var random = new Random(seed);
            int id = 51230000;
            foreach (Player player in new[] { rig.Player, rig.Partner })
                for (int i = random.Next(4, 26); i > 0; i--)
                    if (random.Next(2) == 0)
                        rig.CarriedStack(player, id++, 6000 + random.Next(3), random.Next(5) == 0 ? 49990 : random.Next(1, 100));
                    else
                        rig.Carried(player, id++, persisted: true);

            Item[] Some(Player player) => [.. player.Inventory.Inventory.Content.Values.OrderBy(_ => random.Next()).Take(random.Next(0, 9))];
            try
            {
                rig.TradeAsTheClientSeesIt(Some(rig.Player), Some(rig.Partner));
            }
            catch (Exception exception)
            {
                throw new AssertFailedException("seed " + seed + ": " + exception.Message, exception);
            }
        }
    }

    // Team request 217: a trade window closed with a bagful on the table. Items out of a bag free no inventory slot, so with a
    // full inventory they come back to overflow, and overflow was cut to its capacity (20) right after: the rest was deleted.

    /// <summary>
    /// A bagful and more goes on the table with the inventory full, and the window closes without a deal: every item is in
    /// overflow, in the order it lay on the table, on top of what overflow held already.
    /// </summary>
    [DataTestMethod]
    [DataRow("shop", 0)]
    [DataRow("shop", 20)]
    [DataRow("player", 0)]
    [DataRow("player", 20)]
    [DataRow("knubot", 0)]
    [DataRow("knubot", 20)]
    public void ACancelledTradeWithABagfulOnTheTableDestroysNothing(string kind, int waiting)
    {
        using var rig = new Rig();
        List<Item> before = rig.FillOverflow(waiting);
        rig.FillBagAndInventory();
        TradeSession trade = rig.OpenTrade(kind);
        List<Item> offered = rig.OfferTheBag(trade);
        rig.RefillBag();
        offered.AddRange(rig.OfferTheBag(trade));
        Assert.AreEqual(2 * rig.Bag.Capacity, offered.Count, "two bagfuls are on the table");
        rig.TakeSent();

        rig.Trades.Cancel(rig.Player, "out of range");

        CollectionAssert.AreEqual(before.Concat(offered).Select(item => item.InstanceId).ToArray(),
            rig.Player.Inventory.Overflow.EnumerateSlots().Select(pair => pair.Value.InstanceId).ToArray());
        Assert.IsFalse(rig.TakeSent().OfType<CharacterActionMessage>().Any(m => m.Action == CharacterActionType.DeleteItem));
        Assert.AreEqual(0, rig.Log.Destroyed.Count);
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
        foreach (Item item in offered)
            rig.AssertStoredWhereHeld(item);

        // The next login sends all of it again, packed from slot 0, and destroys nothing either.
        OverflowGrants.Resend(rig.Player);
        Assert.AreEqual(before.Count + offered.Count, rig.Player.Inventory.Overflow.Content.Count);
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>A reward into a window that holds more than its capacity pushes out one item, the oldest, and the log says so.</summary>
    [TestMethod]
    public void ARewardIntoAnOverfullWindowPushesOutOneItemOnly()
    {
        using var rig = new Rig();
        List<Item> waiting = rig.FillOverflow(5);
        rig.FillBagAndInventory();
        TradeSession trade = rig.OpenTrade("player");
        List<Item> offered = rig.OfferTheBag(trade);
        rig.Trades.Cancel(rig.Player, "declined");

        Item reward = rig.QueueQuestReward();

        CollectionAssert.AreEquivalent(waiting.Skip(1).Concat(offered).Append(reward).Select(item => item.InstanceId).ToArray(),
            rig.Player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId).ToArray());
        string line = rig.Log.Destroyed.Single();
        StringAssert.Contains(line, "character=" + CharacterId + " instance=" + waiting[0].InstanceId + " item=5000/5000");
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.Store.AssertRetired(waiting[0]);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>At its capacity the window works as before: one in, the oldest out. Under it, nothing goes.</summary>
    [TestMethod]
    public void ARewardIntoAFullWindowStillPushesOutTheOldest()
    {
        using var rig = new Rig();
        List<Item> waiting = rig.FillOverflow(19);
        rig.FillBagAndInventory();
        rig.QueueQuestReward();
        Assert.AreEqual(20, rig.Player.Inventory.Overflow.Content.Count);
        Assert.AreEqual(0, rig.Log.Destroyed.Count, "the 20th fits");

        rig.QueueQuestReward();
        Assert.AreEqual(20, rig.Player.Inventory.Overflow.Content.Count);
        Assert.IsNull(rig.Holder(waiting[0]), "the 21st pushes out the oldest");
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Exploit review of request 217: the slots offered items leave are refilled from a bag while the window is open, the
    /// window is closed, and again. Once overflow had no slot left either, the items were in no page at all until the next
    /// login: storage without limit, which the Unique rule did not see. Now the table takes only what overflow can hold.
    /// </summary>
    [DataTestMethod]
    [DataRow("shop", 0)]
    [DataRow("player", 0)]
    [DataRow("knubot", 0)]
    [DataRow("shop", 20)]
    [DataRow("player", 20)]
    [DataRow("knubot", 20)]
    public void RefillingTheInventoryWhileTradesAreClosedHidesNothing(string kind, int waiting)
    {
        using var rig = new Rig();
        rig.FillOverflow(waiting);
        rig.FillBagAndInventory();
        bool refused = false;
        for (int round = 0; round < 6; round++)
        {
            TradeSession trade = rig.OpenTrade(kind);
            HashSet<int> expected = [.. rig.Everything(trade)];
            foreach (Item item in rig.Player.Inventory.Inventory.Content.Values.Where(item => !InventoryMoveService.IsBagItem(item)).ToArray())
            {
                int onTable = trade.OfferFor(rig.Player).Count;
                if (kind == "knubot")
                    rig.OfferToKnubot(trade, item);
                else
                    rig.TryOffer(rig.Player, trade, item);
                bool taken = trade.OfferFor(rig.Player).Count > onTable;
                Assert.AreEqual(!taken, rig.Player.Inventory.Inventory.Content.ContainsValue(item) && !item.Locked, "refused, it stays free to use");
                refused |= !taken;
            }
            expected.UnionWith(rig.FillInventory().Select(item => item.InstanceId));

            rig.Trades.Cancel(rig.Player, "declined");

            Assert.IsTrue(expected.SetEquals(rig.Everything(null)), "round " + round + ": every item is in a page");
            Assert.IsTrue(rig.Player.Inventory.Overflow.Content.Count < PlayerInventory.OverflowCapacity, "a reward still finds a slot");
            Assert.AreEqual(0, rig.Log.Destroyed.Count);
            rig.Flush.HardFlush(rig.Player);
            rig.AssertHealthy();
            rig.AssertStorageMatchesMemory();
        }
        Assert.IsTrue(refused, "overflow was filled as far as trades may fill it");

        int held = rig.Player.Inventory.Overflow.Content.Count;
        Item reward = rig.QueueQuestReward();
        Assert.IsNotNull(rig.Holder(reward));
        Assert.AreEqual(held, rig.Player.Inventory.Overflow.Content.Count, "one in, the oldest out");
        Assert.AreEqual(1, rig.Log.Destroyed.Count);
    }

    /// <summary>
    /// Fifty items on the table, the inventory filled again and rewards arriving: overflow keeps only what leaves room for the
    /// table, so closing the window finds a place for all fifty.
    /// </summary>
    [DataTestMethod]
    [DataRow("shop")]
    [DataRow("player")]
    [DataRow("knubot")]
    public void RewardsDuringALargeTradeLeaveRoomForTheTable(string kind)
    {
        using var rig = new Rig();
        rig.FillBagAndInventory();
        TradeSession trade = rig.OpenTrade(kind);
        List<Item> offered = rig.OfferTheBag(trade);
        for (int i = 0; offered.Count < TradeOffer.Capacity; i++)
        {
            rig.RefillBag();
            Item item = rig.Bag.Content.Values.First();
            Assert.IsTrue(rig.OfferFromBag(kind, trade, item), "item " + (offered.Count + 1) + " goes on the table");
            offered.Add(item);
        }
        Item[] rewards = [.. Enumerable.Range(0, 25).Select(_ => rig.QueueQuestReward())];
        Assert.AreEqual(63 - TradeOffer.Capacity, rig.Player.Inventory.Overflow.Content.Count);

        rig.Trades.Cancel(rig.Player, "declined");

        foreach (Item item in offered.Concat(rewards.TakeLast(63 - TradeOffer.Capacity)))
            Assert.AreSame(rig.Player, rig.Holder(item));
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>A bag item refused for want of room stays in its bag, and emptying overflow lets it go on the table.</summary>
    [TestMethod]
    public void ATableTakesMoreAgainOnceOverflowIsEmptied()
    {
        using var rig = new Rig();
        rig.FillBagAndInventory();
        for (int round = 0; round < 3; round++)
        {
            TradeSession closed = rig.OpenTrade("player");
            foreach (Item item in rig.Bag.Content.Values.ToArray())
                rig.TryOfferFromBag(closed, item);
            rig.Trades.Cancel(rig.Player, "declined");
            rig.RefillBag();
        }
        Assert.AreEqual(PlayerInventory.OverflowCapacity - 1, rig.Player.Inventory.Overflow.Content.Count);

        TradeSession trade = rig.OpenTrade("player");
        Item bagged = rig.Bag.Content.Values.First();
        Assert.IsFalse(rig.TryOfferFromBag(trade, bagged));
        Assert.IsTrue(rig.Bag.Content.ContainsValue(bagged) && !bagged.Locked, "it stays in the bag, free to use");

        Assert.IsTrue(rig.Delete(rig.Player, rig.Player.Inventory.Inventory.Content.Values.First(item => !InventoryMoveService.IsBagItem(item))));
        rig.OverflowToInventory(rig.Player.Inventory.Overflow.Content.Values.First());
        Assert.IsTrue(rig.TryOfferFromBag(trade, bagged));
        rig.Trades.Cancel(rig.Player, "declined");
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Items taken off the table and others put on: what is left comes back in the order it lies there, the order the client
    /// puts its own copies back in. In another order the two disagree on which slot holds what.
    /// </summary>
    [TestMethod]
    public void AClosedTradePutsItemsBackInTheOrderTheyLieOnTheTable()
    {
        using var rig = new Rig();
        Item[] items = [.. Enumerable.Range(0, 6).Select(i => rig.Carried(51510000 + i, persisted: true))];
        TradeSession trade = rig.OpenTrade("player");
        foreach (Item item in items.Take(5))
            Assert.IsTrue(rig.TryOffer(rig.Player, trade, item));
        rig.TakeBack(trade, items[1]);
        rig.TakeBack(trade, items[3]);
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, items[5]));
        Assert.IsTrue(rig.TryOffer(rig.Player, trade, items[3]));
        int[] table = [.. trade.OfferFor(rig.Player).Items.OrderBy(pair => pair.Key).Select(pair => pair.Value.InstanceId)];
        int[] free = [.. Enumerable.Range(rig.Player.Inventory.Inventory.Offset, 30)
            .Where(slot => !rig.Player.Inventory.Inventory.Content.ContainsKey(slot)).Take(table.Length)];

        rig.Trades.Cancel(rig.Player, "declined");

        CollectionAssert.AreEqual(table, free.Select(slot => rig.Player.Inventory.Inventory.Content[slot].InstanceId).ToArray());
        rig.Flush.HardFlush(rig.Player);
        rig.AssertHealthy();
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Bag and inventory items on and off the tables of all three kinds of trade, the slots they left filled again, windows
    /// closed at any moment, overflow emptied now and then, rewards landing in between and the lane run at random points:
    /// nobody gains or loses an item but those a reward pushed out, overflow always has a slot for the next one, and what is
    /// stored is what is held.
    /// </summary>
    [TestMethod]
    public void RandomCancelledTradesWithAFullInventoryLoseAndMakeNothing()
    {
        for (int seed = 1; seed <= 150; seed++)
        {
            using var rig = new Rig();
            var random = new Random(seed);
            var steps = new List<string>();
            try
            {
                rig.FillOverflow(random.Next(0, 21));
                rig.FillBagAndInventory();
                TradeSession? trade = null;
                string kind = string.Empty;
                HashSet<int> Held() => [.. rig.Everything(trade)];
                HashSet<int> expected = Held();
                for (int step = 0; step < 120; step++)
                {
                    Item[] onTable = trade == null ? [] : [.. trade.OfferFor(rig.Player).Items.Values];
                    Item[] carried = [.. rig.Player.Inventory.Inventory.Content.Values.Where(item => !InventoryMoveService.IsBagItem(item))];
                    bool fits = rig.Player.Inventory.Overflow.Content.Count + onTable.Length + 1 < PlayerInventory.OverflowCapacity;
                    switch (random.Next(10))
                    {
                        case 0 when trade == null:
                            trade = rig.OpenTrade(kind = new[] { "shop", "player", "knubot" }[random.Next(3)]);
                            steps.Add("open " + kind);
                            break;
                        case 1 or 2 when trade != null && onTable.Length < TradeOffer.Capacity && rig.Bag.Content.Count > 0:
                            Assert.AreEqual(fits, rig.OfferFromBag(kind, trade, rig.Bag.Content.Values.ElementAt(random.Next(rig.Bag.Content.Count))));
                            steps.Add("offer from bag " + fits);
                            break;
                        case 3 when trade != null && onTable.Length < TradeOffer.Capacity && carried.Length > 0:
                            Item given = carried[random.Next(carried.Length)];
                            if (kind == "knubot")
                                rig.OfferToKnubot(trade, given);
                            else
                                Assert.AreEqual(fits, rig.TryOffer(rig.Player, trade, given));
                            steps.Add("offer carried " + fits);
                            break;
                        case 4 when trade != null && kind != "knubot" && onTable.Length > 0
                                && rig.Player.Inventory.Inventory.FindFreeSlot() >= 0:
                            rig.TakeBack(trade, onTable[random.Next(onTable.Length)]);
                            steps.Add("take back");
                            break;
                        case 5 when trade != null && random.Next(3) == 0:
                            rig.Trades.Cancel(rig.Player, "out of range");
                            trade = null;
                            steps.Add("close " + kind);
                            break;
                        case 6 when carried.Length > 0 && rig.Bag.FindFreeSlot() >= 0:
                            rig.InventoryToBag(rig.Player, carried[random.Next(carried.Length)]);
                            steps.Add("into bag");
                            break;
                        case 7 when random.Next(6) == 0:
                            int destroyed = rig.Log.Destroyed.Count;
                            int full = rig.Player.Inventory.Overflow.Content.Count;
                            Item reward = rig.QueueQuestReward();
                            expected.Add(reward.InstanceId);
                            foreach (string line in rig.Log.Destroyed.Skip(destroyed))
                                expected.Remove(int.Parse(Regex.Match(line, "instance=(\\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                            Assert.IsTrue(rig.Log.Destroyed.Count - destroyed <= (full >= Math.Min(20, 63 - onTable.Length) ? 1 : 0), "a reward pushes out one at most, and only from a full window");
                            steps.Add("reward");
                            break;
                        case 8 when rig.Player.Inventory.Overflow.Content.Count > 0 && rig.Player.Inventory.Inventory.FindFreeSlot() >= 0:
                            rig.OverflowToInventory(rig.Player.Inventory.Overflow.Content.Values.ElementAt(random.Next(rig.Player.Inventory.Overflow.Content.Count)));
                            steps.Add("out of overflow");
                            break;
                        case 9 when random.Next(3) == 0:
                            expected.UnionWith(rig.FillInventory().Select(item => item.InstanceId));
                            steps.Add("fill the inventory");
                            break;
                    }
                    if (random.Next(5) == 0)
                        rig.Flush.HardFlush(rig.Player);
                    Assert.IsTrue(expected.SetEquals(Held()), "after " + steps.LastOrDefault() + ": lost "
                        + string.Join(",", expected.Except(Held())) + " gained " + string.Join(",", Held().Except(expected)));
                    Assert.IsTrue(rig.Player.Inventory.Overflow.Content.Count + (trade?.OfferFor(rig.Player).Count ?? 0) < PlayerInventory.OverflowCapacity,
                        "overflow can take the whole table back, and has a slot for the next reward");
                }

                rig.Trades.Cancel(rig.Player, "left");
                trade = null;
                rig.Flush.HardFlush(rig.Player);
                Assert.IsTrue(expected.SetEquals(Held()), "at the end");
                rig.AssertHealthy();
                rig.AssertStorageMatchesMemory();
            }
            catch (Exception exception)
            {
                throw new AssertFailedException("seed " + seed + " after: " + string.Join(", ", steps) + Environment.NewLine + exception.Message, exception);
            }
        }
    }

    [TestMethod]
    public void RandomInterleavingsOfQueuedCommitsKeepStorageInStepWithMemory()
    {
        for (int seed = 1; seed <= 300; seed++)
        {
            var steps = new List<string>();
            try
            {
                using var rig = new Rig();
                var random = new Random(seed);
                _ = rig.Bag; // seeded in storage directly, so before anything else moves
                for (int step = 0; step < 150; step++)
                {
                    steps.Add(rig.RandomStep(random));
                    rig.AssertNoFailure();
                }
                rig.Flush.HardFlush(rig.Player);
                rig.Flush.HardFlush(rig.Partner);
                rig.AssertHealthy();
                rig.AssertStorageMatchesMemory();
            }
            catch (Exception exception)
            {
                throw new AssertFailedException("seed " + seed + " after: " + string.Join(", ", steps)
                    + Environment.NewLine + exception.Message, exception);
            }
        }
    }

    /// <summary>
    /// An item may count as persisted ahead of its row's insert only when that insert is already fixed in a queued
    /// transaction (<c>InventoryWriteSet.Capture</c> on the tick, or a reward's parked rows). A new place that sets
    /// <c>Item.IsPersisted</c> fails here until it is reviewed.
    /// </summary>
    [TestMethod]
    public void EveryPlaceThatMarksAnItemPersistedIsReviewed()
    {
        // File under ZoneEngine_New -> assignments to IsPersisted, and whether it marks items ahead of a queued insert.
        var reviewed = new Dictionary<string, (int Count, bool AheadOfInsert)>(StringComparer.Ordinal)
        {
            ["Core/Inventory/InventoryActionService.cs"] = (1, true),        // TryCommit: the plan's inserts, captured.
            ["Core/Inventory/InventoryGrantPlan.cs"] = (3, false),           // Publish behind its queued parked insert; PublishParkedAfterCommit and MarkStored: stored.
            ["Core/Trade/TradeService.cs"] = (2, true),                      // PlanRows: the plan's inserts, captured; ApplyDeliveries.
            ["Core/Inventory/InventoryMoveService.cs"] = (1, false),         // A rescaled item keeps its instance id and state.
            ["Core/Inventory/ItemBuilder.cs"] = (1, false),                  // Built from a stored row.
            ["Core/Inventory/PlayerInventory.cs"] = (1, false),              // MarkNewlyPersisted: in the snapshot being written.
            ["Core/Quests/Dungeons/MissionChestPopulation.cs"] = (1, false), // Rebuilt from the chest's stored rows.
        };

        var problems = new List<string>();
        Dictionary<string, int> found = CountInEngineSource(new Regex(@"\.IsPersisted\s*=(?!=)"));
        foreach ((string file, int count) in found)
        {
            int known = reviewed.TryGetValue(file, out var entry) ? entry.Count : 0;
            if (known != count)
                problems.Add(file + " sets IsPersisted " + count + " time(s); reviewed " + known);
        }
        foreach (string file in reviewed.Keys.Where(file => !found.ContainsKey(file)))
            problems.Add(file + " no longer sets IsPersisted; drop it from the reviewed list");
        foreach (string file in reviewed.Where(pair => pair.Value.AheadOfInsert && found.ContainsKey(pair.Key)).Select(pair => pair.Key))
            if (!CapturesAtPlan(file))
                problems.Add(file + " marks items persisted ahead of their insert but no longer captures its writes on the tick (InventoryWriteSet.Capture)");

        Assert.AreEqual(0, problems.Count, "A write queued ahead of an item's insert turns its move into an update of a missing"
            + " row, which quarantines the character. Review each change:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Each commit queued in a player's lane that writes item rows must fix them on the tick, together with everything
    /// dirty then (<c>InventoryWriteSet.Capture</c>). Deciding rows when the lane runs mixes in later changes, whose slots
    /// may still be taken in storage. A new queued commit fails here until it is reviewed.
    /// </summary>
    [TestMethod]
    public void EveryQueuedLaneCommitIsReviewed()
    {
        // File under ZoneEngine_New -> lane commits queued there, and whether they write item rows planned on the tick.
        var reviewed = new Dictionary<string, (int Count, bool WritesPlannedItemRows)>(StringComparer.Ordinal)
        {
            ["Core/Inventory/InventoryActionService.cs"] = (2, true),      // Shared-source relocation; TryCommit.
            ["Core/Trade/TradeService.cs"] = (3, true),                    // Player trade (joint), sale, Knubot hand-in.
            ["Core/Trade/TradeService.Purchase.cs"] = (1, true),           // Purchase: PlanRows.
            ["Core/Quests/QuestService.Completion.cs"] = (4, true),        // Rewards through InventoryGrantPlan (parked rows, then
                                                                           // PublishBeforeCommit); mission transactions and
                                                                           // stat mutations write no item rows.
            ["Core/Quests/QuestService.cs"] = (1, false),                  // Quest state row.
            ["Core/Organizations/OrganizationService.Bank.cs"] = (2, false), // Cash and the org bank; the inventory rows
                                                                             // stored with it are CaptureSync's.
            ["Core/Modules/ZoneModuleActions.Operations.cs"] = (1, false), // A module's stat; rows are CaptureSync's.
            ["Core/Cities/CityService.cs"] = (1, false),                   // A house's confirmation behind the house item's
                                                                           // retire (TryCommit, already queued). A district is
                                                                           // paid from the org bank in its claim transaction.
            ["Core/LandControl/LandControlService.Plant.cs"] = (1, false), // A tower's confirmation behind the tower item's
                                                                           // retire (TryCommit, already queued).
            ["Core/LandControl/LandControlService.Contracts.cs"] = (1, false), // A contract's confirmation behind the
                                                                               // advantage item's retire (TryCommit, already queued).
        };

        var problems = new List<string>();
        Dictionary<string, int> found = CountInEngineSource(new Regex(@"\b_?flush\.Enqueue(Joint)?\("));
        foreach ((string file, int count) in found)
        {
            int known = reviewed.TryGetValue(file, out var entry) ? entry.Count : 0;
            if (known != count)
                problems.Add(file + " queues " + count + " lane commit(s); reviewed " + known);
        }
        foreach (string file in reviewed.Keys.Where(file => !found.ContainsKey(file)))
            problems.Add(file + " no longer queues lane commits; drop it from the reviewed list");
        foreach (string file in reviewed.Where(pair => pair.Value.WritesPlannedItemRows && found.ContainsKey(pair.Key)).Select(pair => pair.Key))
            if (!CapturesAtPlan(file) && !File.ReadAllText(Path.Combine(EngineRoot(), file)).Contains("PublishBeforeCommit(", StringComparison.Ordinal))
                problems.Add(file + " queues commits that write item rows but does not capture them on the tick (InventoryWriteSet.Capture)");

        Assert.AreEqual(0, problems.Count, "A lane commit that writes item rows it did not fix on the tick"
            + " can write a slot another row still holds. Review each change:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    /// <summary>Dirty inventory is taken in two places only: a plan's capture, and the lane's flush once nothing is queued.</summary>
    [TestMethod]
    public void DirtyInventoryIsTakenOnlyByAPlansCaptureAndTheLanesFlush()
    {
        Dictionary<string, int> found = CountInEngineSource(new Regex(@"Inventory\.TakeDirty\(\)"));
        CollectionAssert.AreEquivalent(
            new[] { "Core/Inventory/InventoryWriteSet.cs=1", "Core/Inventory/InventoryFlushService.cs=1" },
            found.Where(pair => pair.Key.Contains("Inventory", StringComparison.Ordinal)).Select(pair => pair.Key + "=" + pair.Value).ToArray());
    }

    static bool CapturesAtPlan(string file)
    {
        string text = File.ReadAllText(Path.Combine(EngineRoot(), file));
        return text.Contains("InventoryWriteSet.Capture(", StringComparison.Ordinal) || text.Contains("PlanRows(", StringComparison.Ordinal);
    }

    static Dictionary<string, int> CountInEngineSource(Regex pattern)
    {
        string root = EngineRoot();
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith("bin/", StringComparison.Ordinal) || relative.StartsWith("obj/", StringComparison.Ordinal))
                continue;
            int count = pattern.Matches(File.ReadAllText(file)).Count;
            if (count > 0)
                found[relative] = count;
        }
        Assert.IsTrue(found.Count > 0, "No engine source found under " + root);
        return found;
    }

    static string EngineRoot() => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "ZoneEngine_New"));

    static string SourceFile([CallerFilePath] string path = "") => path;

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Player Partner;
        internal readonly NpcCharacter Npc;
        internal readonly Session Session = new();
        internal readonly Session PartnerSession = new();
        internal readonly Store Store = new();
        internal readonly Logger Log = new();
        internal readonly InventoryFlushService Flush;
        internal readonly TradeService Trades;
        internal readonly InventoryActionService Actions;
        readonly Items _items = new();
        int _nextLooted = 51400000;

        internal Rig()
        {
            Player = Online(CharacterId, "Lane", Session);
            Partner = Online(PartnerId, "Partner", PartnerSession);
            Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = NpcId }, _items) { Name = "Quest Giver" };

            // No writer ever finds a player: a lane runs only when the test drives it with a hard flush.
            Flush = new InventoryFlushService(_ => null, () => [Player, Partner], Store, Log) { Snapshots = Snapshots };
            IGameData data = DispatchProxy.Create<IGameData, Refuse>();
            var templates = new Templates();
            var ids = new Ids();
            Trades = new TradeService(Log, data, templates, new HashItemMinter(data, templates, _items), ids, Flush, Store);
            Actions = new InventoryActionService(Store, Flush, ids, Log);
        }

        Player Online(int id, string name, Session session)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Cash, 1000);
            player.EnterOnline(session);
            return player;
        }

        CharacterSnapshotService? _snapshots;
        long _checkpointAt = Environment.TickCount64;

        internal CharacterSnapshotService Snapshots
            => _snapshots ??= new CharacterSnapshotService(Store, Store, Log, world: null, inventory: Store);

        /// <summary>The tick's checkpoint, due now: base stats queued in the lane.</summary>
        internal void Checkpoint(Player player)
        {
            _checkpointAt += CharacterSnapshotService.CheckpointIntervalMilliseconds * 2;
            Snapshots.CheckpointIfDue(player, Flush, _checkpointAt);
        }

        /// <summary>A stat stored ahead of a reward or an org bank payment, queued as those queue it.</summary>
        internal void SyncStat(Player player, CharacterStat stat, int value)
        {
            lock (player.PersistenceGate)
            {
                CharacterSnapshotService.StatSync sync = Snapshots.CaptureSync(player, [new StatRecord { StatId = (int)stat, StatValue = value }]);
                Flush.Enqueue(player, () => Snapshots.SyncStats(player, sync));
            }
        }

        internal Item Carried(int instanceId, bool persisted) => Carried(Player, instanceId, persisted);

        /// <summary>An item in the next free inventory slot: stored (its row seeded), or freshly looted (a dirty insert).</summary>
        internal Item Carried(Player player, int instanceId, bool persisted)
        {
            Container page = player.Inventory.Inventory;
            int slot = page.FindFreeSlot();
            Assert.IsTrue(slot >= 0, "a free slot");
            Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: instanceId);
            item.IsPersisted = persisted;
            Assert.IsTrue(page.Add(slot, item));
            if (persisted)
                Store.Seed(item, (int)page.Identity.Type, player.Identity.Instance, slot);
            else
                player.Inventory.MarkDirty(item, page, slot);
            return item;
        }

        /// <summary>
        /// A take from a mission chest, as <c>InventoryMoveService.TakeSharedLoot</c> applies it under the gate: the row's
        /// move to the player is queued first (locking the chest row as last seen), then the item moves in memory.
        /// </summary>
        internal Item TakeFromChest(Player player, int instanceId)
        {
            Container page = player.Inventory.Inventory;
            int slot = page.FindFreeSlot();
            Assert.IsTrue(slot >= 0, "a free slot");
            Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: instanceId);
            item.IsPersisted = true;
            var chest = new Identity { Type = IdentityType.Container, Instance = ChestId };
            Store.Seed(item, (int)chest.Type, ChestId, instanceId);
            lock (player.PersistenceGate)
            {
                Actions.QueueSharedSourceRelocation(player, item, item.ToRecord(chest, instanceId, item.StackCount), page.Identity, slot);
                Assert.IsTrue(page.Add(slot, item));
            }
            return item;
        }

        /// <summary>A stored Unique (family 3000) in the next free inventory slot.</summary>
        internal Item CarriedUnique(Player player, int instanceId)
        {
            Container page = player.Inventory.Inventory;
            int slot = page.FindFreeSlot();
            Item item = TestWorld.CreateItem(lowId: 3000, highId: 3000, flags: ItemFlags.Unique, instanceId: instanceId, name: "Only One");
            Assert.IsTrue(page.Add(slot, item));
            Store.Seed(item, (int)page.Identity.Type, player.Identity.Instance, slot);
            return item;
        }

        /// <summary>A stored Unique (family 3000) in the player's bank, the bank loaded as OpenBank leaves it.</summary>
        internal Item BankedUnique(Player player, int instanceId)
        {
            Container bank = player.Inventory.Bank;
            bank.IsHydrated = true;
            BankAccess.Open(player, terminal: null);
            int slot = bank.FindFreeSlot();
            Item item = TestWorld.CreateItem(lowId: 3000, highId: 3000, flags: ItemFlags.Unique, instanceId: instanceId, name: "Only One");
            Assert.IsTrue(bank.Add(slot, item));
            Store.Seed(item, (int)bank.Identity.Type, player.Identity.Instance, slot);
            return item;
        }

        int _nextFiller = 51600000;

        /// <summary>Stored items in overflow's first slots, oldest first.</summary>
        internal List<Item> FillOverflow(int count)
        {
            var items = new List<Item>();
            for (int i = 0; i < count; i++)
            {
                Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: _nextFiller++);
                item.IsPersisted = true;
                Assert.IsTrue(Player.Inventory.TryAddToOverflow(item, out Container page, out int slot));
                Store.Seed(item, (int)page.Identity.Type, Player.Identity.Instance, slot);
                items.Add(item);
            }
            return items;
        }

        /// <summary>A full open bag, and stored items in every other inventory slot.</summary>
        internal void FillBagAndInventory()
        {
            RefillBag();
            FillInventory();
        }

        /// <summary>New stored items in every free inventory slot.</summary>
        internal List<Item> FillInventory()
        {
            var items = new List<Item>();
            while (Player.Inventory.Inventory.FindFreeSlot() >= 0)
                items.Add(Carried(_nextFiller++, persisted: true));
            return items;
        }

        internal void RefillBag()
        {
            while (Bag.FindFreeSlot() >= 0)
                InBag(_nextFiller++);
        }

        /// <summary>A registered trade with a shop, the partner or an NPC.</summary>
        internal TradeSession OpenTrade(string kind)
        {
            switch (kind)
            {
                case "player":
                    return OpenPlayerTrade();
                case "knubot":
                    return OpenKnubot();
                default:
                    TradeSession shop = OpenShop();
                    Invoke("Register", Player, shop);
                    return shop;
            }
        }

        /// <summary>Puts a bag item on the table as that kind of trade's client does; true when the server took it.</summary>
        internal bool OfferFromBag(string kind, TradeSession trade, Item item)
        {
            if (kind != "knubot")
                return TryOfferFromBag(trade, item);
            OfferToKnubotFromBag(trade, item);
            return trade.OfferFor(Player).Items.Values.Any(offered => ReferenceEquals(offered, item));
        }

        /// <summary>Every item of the bag onto the table, in bag order.</summary>
        internal List<Item> OfferTheBag(TradeSession trade)
        {
            List<Item> items = [.. Bag.Content.OrderBy(pair => pair.Key).Select(pair => pair.Value)];
            foreach (Item item in items)
                Assert.IsTrue(OfferFromBag(trade.Kind == TradeKind.Knubot ? "knubot" : "other", trade, item), "item " + item.InstanceId + " is on the table");
            return items;
        }

        /// <summary>The instance of every item the player holds anywhere, each once.</summary>
        internal IEnumerable<int> Everything(TradeSession? trade)
        {
            int[] all = [.. Player.Inventory.Inventory.Content.Values.Concat(Player.Inventory.Overflow.Content.Values).Concat(Bag.Content.Values)
                .Concat(trade?.OfferFor(Player).Items.Values ?? []).Select(item => item.InstanceId)];
            Assert.AreEqual(all.Length, all.Distinct().Count(), "no item is in two places");
            return all;
        }

        /// <summary>A plain move out of overflow, stored by the coalesced flush.</summary>
        internal void OverflowToInventory(Item item)
        {
            Container overflow = Player.Inventory.Overflow, page = Player.Inventory.Inventory;
            int to = page.FindFreeSlot();
            overflow.Content.Remove(overflow.Content.Single(pair => ReferenceEquals(pair.Value, item)).Key);
            Assert.IsTrue(page.Add(to, item));
            Player.Inventory.MarkDirty(item, page, to);
        }

        internal Item QueueQuestReward() => QueueQuestReward(Player);

        /// <summary>
        /// A quest reward, queued as <c>QuestService.CompleteTemplate</c> queues it (under the gate, as a Knubot line's
        /// effects run): the commit inserting its parked row is enqueued, the item published into its slot before that
        /// commit runs, and the commit marks it stored.
        /// </summary>
        internal Item QueueQuestReward(Player player)
        {
            Item reward = _items.CreateWithNewInstance(6000, 6000, 1, ItemSource.Quest);
            lock (player.PersistenceGate)
            {
                Assert.IsTrue(InventoryGrantPlan.TryCreate(player, [reward], out InventoryGrantPlan grant, allowOverflow: true));
                IReadOnlyList<ItemInstanceRecord> parked = grant.ParkedRows();
                Flush.Enqueue(player, () =>
                {
                    Store.Insert(parked);
                    grant.MarkStored();
                });
                Assert.IsTrue(grant.PublishBeforeCommit());
            }
            return reward;
        }

        /// <summary>A player trade between the two, committed as both sides accepting does: one joint commit in both lanes.</summary>
        internal void TradeWithPartner(Item? given, Item? returned)
        {
            var session = new TradeSession(new Identity { Type = IdentityType.TradeWindow, Instance = 93 }, TradeKind.Player,
                Player, Partner, machine: null);
            Invoke("Register", Player, session);
            Invoke("Register", Partner, session);
            if (given != null)
                Offer(Player, session, given);
            if (returned != null)
                Offer(Partner, session, returned);
            Invoke("CommitPlayerTrade", session);
            Assert.IsTrue(given == null || Holder(given) == Partner, "the partner holds what was given");
            Assert.IsTrue(returned == null || Holder(returned) == Player, "the player holds what was returned");
        }

        /// <summary>A stored stack of a stackable template in the next free inventory slot.</summary>
        internal Item CarriedStack(Player player, int instanceId, int template, int count)
        {
            Container page = player.Inventory.Inventory;
            int slot = page.FindFreeSlot();
            Item item = TestWorld.CreateItem(lowId: template, highId: template, instanceId: instanceId, can: CanFlags.Stackable, stackCount: count);
            Assert.IsTrue(page.Add(slot, item));
            Store.Seed(item, (int)page.Identity.Type, player.Identity.Instance, slot);
            return item;
        }

        internal int SlotOn(Player player, Item item) => SlotOf(player, item);

        internal void TakeOffTheTable(Player player, TradeSession session, int tradeSlot)
        {
            Invoke("HandleRemoveItem", player, session, new TradeMessage
            {
                Identity = player.Identity, Action = TradeAction.RemoveItem, Target = player.Identity,
                Container = new Identity { Type = IdentityType.TradeWindow, Instance = tradeSlot }
            });
            Assert.IsFalse(session.OfferFor(player).Items.ContainsKey(tradeSlot), "the item is off the table");
        }

        internal void TradeAsTheClientSeesIt(Item[] given, Item[] returned)
        {
            TradeSession session = OpenPlayerTrade();
            foreach (Item item in given)
                Offer(Player, session, item);
            foreach (Item item in returned)
                Offer(Partner, session, item);
            CommitAsTheClientSeesIt(session);
        }

        /// <summary>
        /// Commits the trade and plays it on both clients: every item of the other side into the first free slot, in trade
        /// slot order and all at once, then each JoinItems sent. The server must hold, and store, the same slots and counts.
        /// </summary>
        internal void CommitAsTheClientSeesIt(TradeSession session)
        {
            var clients = new List<(Player Player, Session Session, Dictionary<int, (int Id, int Template, int Count)> Slots, List<int> Overflow)>();
            foreach ((Player player, Session wire, Player other) in new[] { (Player, Session, Partner), (Partner, PartnerSession, Player) })
            {
                Container page = player.Inventory.Inventory;
                var slots = page.Content.ToDictionary(pair => pair.Key, pair => (pair.Value.InstanceId, pair.Value.LowId, pair.Value.StackCount));
                List<int> overflow = [.. player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId)];
                foreach (Item item in session.OfferFor(other).Items.OrderBy(pair => pair.Key).Select(pair => pair.Value))
                {
                    int slot = page.Offset;
                    while (slots.ContainsKey(slot))
                        slot++;
                    if (slot < page.Offset + page.Capacity)
                        slots.Add(slot, (item.InstanceId, item.LowId, item.StackCount));
                    else
                        overflow.Add(item.InstanceId);
                }
                clients.Add((player, wire, slots, overflow));
                wire.Sent.Clear();
            }

            CommitPlayerTrade(session);

            foreach ((Player player, Session wire, var slots, List<int> overflow) in clients)
            {
                foreach (CharacterActionMessage join in wire.Sent.OfType<CharacterActionMessage>().Where(m => m.Action == CharacterActionType.JoinItems))
                {
                    Assert.IsTrue(slots.Remove(join.Parameter2, out var parked), "the client holds a stack in the source slot " + join.Parameter2);
                    var target = slots[join.Target.Instance];
                    Assert.AreEqual(target.Template, parked.Template, "the client joins two of a kind");
                    slots[join.Target.Instance] = target with { Count = target.Count + parked.Count };
                }
                CollectionAssert.AreEquivalent(
                    slots.Select(pair => (pair.Key, pair.Value.Id, pair.Value.Count)).ToArray(),
                    player.Inventory.Inventory.Content.Select(pair => (pair.Key, pair.Value.InstanceId, pair.Value.StackCount)).ToArray(),
                    "character " + player.Identity.Instance + ": the server's slots are the client's");
                CollectionAssert.AreEquivalent(overflow, player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId).ToArray());
            }

            Flush.HardFlush(Player);
            Flush.HardFlush(Partner);
            AssertHealthy();
            AssertStorageMatchesMemory();
            foreach (Player player in new[] { Player, Partner })
                foreach (Item item in player.Inventory.Inventory.Content.Values.Concat(player.Inventory.Overflow.Content.Values))
                    Assert.AreEqual(item.StackCount, Store.Count(item.InstanceId), "stored count of item " + item.InstanceId);
        }

        /// <summary>A move to another free slot committed through <see cref="InventoryActionService.TryCommit"/>.</summary>
        internal bool ActionMove(Player player, Item item)
        {
            Container page = player.Inventory.Inventory;
            int from = SlotOf(player, item);
            int to = page.FindFreeSlot();
            return to >= 0 && Actions.TryCommit(player, [new InventoryRowChange(item, page.Identity, to, item.StackCount)],
                () => page.Content.TryGetValue(from, out Item? current) && ReferenceEquals(current, item) && !page.Content.ContainsKey(to),
                () =>
                {
                    page.Content.Remove(from);
                    Assert.IsTrue(page.Add(to, item));
                });
        }

        /// <summary>A plain move to another free slot, stored by the coalesced flush as a dirty entry.</summary>
        internal void DirtyMove(Player player, Item item)
        {
            Container page = player.Inventory.Inventory;
            int to = page.FindFreeSlot();
            if (to < 0)
                return;
            page.Content.Remove(SlotOf(player, item));
            Assert.IsTrue(page.Add(to, item));
            player.Inventory.MarkDirty(item, page, to);
        }

        internal bool Delete(Player player, Item item)
            => Actions.TryDelete(player, new Identity { Type = IdentityType.Inventory, Instance = SlotOf(player, item) }, item.InstanceId);

        /// <summary>One random step of the interleaving soak; returns what it did.</summary>
        internal string RandomStep(Random random)
        {
            Player who = random.Next(3) == 0 ? Partner : Player;
            string side = who == Player ? "P" : "Q";
            int free = who.Inventory.Inventory.Capacity - who.Inventory.Inventory.Content.Count;
            Item? held = Pick(random, who);
            switch (random.Next(16))
            {
                case 0 when free > 4:
                    Carried(who, Interlocked.Increment(ref _nextLooted), persisted: false);
                    return side + " loot";
                case 1 when free > 4:
                    QueueQuestReward(who);
                    return side + " reward";
                case 2 when held != null && who == Player:
                {
                    TradeSession knubot = OpenKnubot();
                    OfferToKnubot(knubot, held);
                    Assert.IsTrue(Trades.TryCommitKnubot(Player, Npc, 0), "the hand-in went through");
                    if (random.Next(2) == 0 && free > 4)
                    {
                        QueueQuestReward(Player);
                        return "P hand-in " + held.InstanceId + " + reward";
                    }
                    return "P hand-in " + held.InstanceId;
                }
                case 3 when held != null && who == Player:
                {
                    TradeSession shop = OpenShop();
                    OfferToShop(shop, held);
                    CommitShop(shop);
                    Assert.AreEqual(0, shop.InitiatorOffer.Count, "the sale went through");
                    return "P sell " + held.InstanceId;
                }
                case 4 when PlayerTradeFits():
                {
                    Item? given = random.Next(4) == 0 ? null : Pick(random, Player);
                    Item? returned = random.Next(3) == 0 ? Pick(random, Partner) : null;
                    if (given == null && returned == null)
                        return "-";
                    TradeWithPartner(given, returned);
                    return "trade " + (given?.InstanceId ?? 0) + "/" + (returned?.InstanceId ?? 0);
                }
                case 5 when held != null && free > 0:
                    ActionMove(who, held);
                    return side + " action-move " + held.InstanceId;
                case 6 when held != null:
                    Assert.IsTrue(Delete(who, held), "the delete applied");
                    return side + " delete " + held.InstanceId;
                case 7 when held != null && free > 0:
                    DirtyMove(who, held);
                    return side + " move " + held.InstanceId;
                case 8:
                    Flush.HardFlush(who);
                    return side + " flush";
                case 9 when free > 4:
                    TakeFromChest(who, Interlocked.Increment(ref _nextLooted));
                    return side + " chest-take";
                case 10 when who == Player && HoldsBag(Player) && Bag.FindFreeSlot() >= 0:
                {
                    OpenBag(Player);
                    // Handed in straight from an open bag, or taken back out of the window into the main inventory.
                    Item bagged = LootIntoBag(Interlocked.Increment(ref _nextLooted));
                    TradeSession knubot = OpenKnubot();
                    OfferToKnubotFromBag(knubot, bagged);
                    Assert.IsTrue(knubot.InitiatorOffer.Items.Values.Any(offered => ReferenceEquals(offered, bagged)), "the bag item is on the table");
                    if (random.Next(2) == 0 || free == 0)
                    {
                        Assert.IsTrue(Trades.TryCommitKnubot(Player, Npc, 0), "the hand-in went through");
                        return "P bag hand-in " + bagged.InstanceId;
                    }
                    Invoke("RemoveKnubotItem", Player, knubot, knubot.InitiatorOffer, knubot.InitiatorOffer.Items.Single(pair => ReferenceEquals(pair.Value, bagged)).Key);
                    Assert.AreSame(Player, Holder(bagged), "the item came back into the main inventory, where the client puts it");
                    Invoke("Unregister", Player);
                    return "P bag take-back " + bagged.InstanceId;
                }
                case 11:
                case 15:
                {
                    // Credits earned, then the periodic save or a reward's: the inventory changes so far go with them.
                    int cash = who.Stats.GetOrZero(CharacterStat.Cash) + random.Next(1, 50);
                    who.Stats.Set(CharacterStat.Cash, cash, StatDetail.Base);
                    if (random.Next(2) == 0)
                        Checkpoint(who);
                    else
                        SyncStat(who, CharacterStat.Cash, cash);
                    return side + " stats";
                }
                case 12 when held != null && HoldsBag(who) && Bag.FindFreeSlot() >= 0:
                    InventoryToBag(who, held);
                    return side + " into bag " + held.InstanceId;
                case 13 when free > 0 && HoldsBag(who) && Bag.Content.Count > 0:
                {
                    Item inside = Bag.Content.Values.ElementAt(random.Next(Bag.Content.Count));
                    BagToInventory(who, inside);
                    return side + " out of bag " + inside.InstanceId;
                }
                case 14 when PlayerTradeFits():
                {
                    Player giver = HoldsBag(Player) ? Player : Partner;
                    TradeSession trade = OpenPlayerTrade();
                    Assert.IsTrue(TryOffer(giver, trade, giver.Inventory.Inventory.Content.Values.Single(item => item.InstanceId == BagId)), "the bag is offered");
                    CommitPlayerTrade(trade);
                    Assert.IsFalse(HoldsBag(giver), "the bag changed hands");
                    return (giver == Player ? "P" : "Q") + " trades the bag";
                }
                default:
                    return "-";
            }
        }

        bool HoldsBag(Player player)
        {
            _ = Bag;
            return player.Inventory.Inventory.Content.Values.Any(item => item.InstanceId == BagId);
        }

        void OpenBag(Player player)
        {
            Bag.IsOpen = true;
            Bag.InventoryHandle = BagHandle;
            player.Inventory.RegisterBackpackHandle(BagHandle, Bag.Identity);
        }

        /// <summary>A plain move between the inventory and the bag, stored by the coalesced flush.</summary>
        internal void InventoryToBag(Player player, Item item)
        {
            int to = Bag.FindFreeSlot();
            player.Inventory.Inventory.Content.Remove(SlotOf(player, item));
            Assert.IsTrue(Bag.Add(to, item));
            player.Inventory.MarkDirty(item, Bag, to);
        }

        internal void BagToInventory(Player player, Item item)
        {
            Container page = player.Inventory.Inventory;
            int to = page.FindFreeSlot();
            Bag.Content.Remove(Bag.Content.Single(pair => ReferenceEquals(pair.Value, item)).Key);
            Assert.IsTrue(page.Add(to, item));
            player.Inventory.MarkDirty(item, page, to);
        }

        bool PlayerTradeFits()
            => Player.Inventory.Inventory.Capacity - Player.Inventory.Inventory.Content.Count > 4
                && Partner.Inventory.Inventory.Capacity - Partner.Inventory.Inventory.Content.Count > 4;

        /// <summary>A carried item other than the open bag, which the bag steps need in place.</summary>
        static Item? Pick(Random random, Player player)
        {
            Item[] items = player.Inventory.Inventory.Content.Values.Where(item => !InventoryMoveService.IsBagItem(item)).ToArray();
            return items.Length == 0 ? null : items[random.Next(items.Length)];
        }

        internal Player? Holder(Item item)
        {
            foreach (Player player in new[] { Player, Partner })
                foreach (Container page in new[] { player.Inventory.Inventory, player.Inventory.Overflow })
                    if (page.Content.Values.Any(held => ReferenceEquals(held, item)))
                        return player;
            return null;
        }

        internal TradeSession OpenKnubot()
        {
            var session = new TradeSession(Identity.None, TradeKind.Knubot, Player, partner: null, machine: null, Npc);
            Invoke("Register", Player, session);
            return session;
        }

        internal void OfferToKnubot(TradeSession session, Item item)
            => Invoke("AddKnubotItem", Player, session, session.InitiatorOffer,
                new Identity { Type = IdentityType.Inventory, Instance = SlotOf(item) });

        /// <summary>The add the client sends for a slot of an open bag: the bag's handle in the high 16 bits, the slot below.</summary>
        internal void OfferToKnubotFromBag(TradeSession session, Item item)
        {
            int slot = Bag.Content.Single(pair => ReferenceEquals(pair.Value, item)).Key;
            Invoke("AddKnubotItem", Player, session, session.InitiatorOffer,
                new Identity { Type = IdentityType.Backpack, Instance = (BagHandle << 16) | slot });
        }

        /// <summary>The trade-window add the client sends for a slot of the open bag; true when the server put the item on the table.</summary>
        internal bool TryOfferFromBag(TradeSession session, Item item)
        {
            int slot = Bag.Content.Single(pair => ReferenceEquals(pair.Value, item)).Key;
            Invoke("HandleAddItem", Player, session, new TradeMessage
            {
                Identity = Player.Identity, Action = TradeAction.AddItem, Target = Player.Identity,
                Container = new Identity { Type = IdentityType.Backpack, Instance = (BagHandle << 16) | slot }
            });
            return session.OfferFor(Player).Items.Values.Any(offered => ReferenceEquals(offered, item));
        }

        /// <summary>The client's remove of an item from its side of the trade window.</summary>
        internal void TakeBack(TradeSession session, Item item)
        {
            int tradeSlot = session.OfferFor(Player).Items.Single(pair => ReferenceEquals(pair.Value, item)).Key;
            Invoke("HandleRemoveItem", Player, session, new TradeMessage
            {
                Identity = Player.Identity, Action = TradeAction.RemoveItem, Target = Player.Identity,
                Container = new Identity { Type = IdentityType.TradeWindow, Instance = tradeSlot }
            });
        }

        internal const int BagHandle = 3;
        const int BagId = 51222900;
        Container? _bag;

        /// <summary>A carried, open bag the client knows by <see cref="BagHandle"/>.</summary>
        internal Container Bag
        {
            get
            {
                if (_bag != null)
                    return _bag;
                var bagIdentity = new Identity { Type = IdentityType.Container, Instance = BagId };
                Container inventory = Player.Inventory.Inventory;
                int slot = inventory.FindFreeSlot();
                Item bag = _items.Create(99228, 99228, 1, ItemSource.Loot, instanceId: BagId, identity: bagIdentity);
                bag.IsPersisted = true;
                Assert.IsTrue(inventory.Add(slot, bag));
                Store.Seed(bag, (int)inventory.Identity.Type, Player.Identity.Instance, slot);
                _bag = Player.Inventory.GetOrCreateBackpackPage(bag, bagIdentity, new Identity { Type = IdentityType.Inventory, Instance = slot });
                _bag.IsHydrated = true;
                _bag.IsOpen = true;
                _bag.InventoryHandle = BagHandle;
                Player.Inventory.RegisterBackpackHandle(BagHandle, bagIdentity);
                return _bag;
            }
        }

        /// <summary>A stored item in the bag's next free slot.</summary>
        internal Item InBag(int instanceId)
        {
            Container bag = Bag;
            int slot = bag.FindFreeSlot();
            Assert.IsTrue(slot >= 0, "a free bag slot");
            Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: instanceId);
            item.IsPersisted = true;
            Assert.IsTrue(bag.Add(slot, item));
            Store.Seed(item, (int)bag.Identity.Type, bag.Identity.Instance, slot);
            return item;
        }

        /// <summary>A freshly looted item in the bag's next free slot: its insert is dirty.</summary>
        Item LootIntoBag(int instanceId)
        {
            int slot = Bag.FindFreeSlot();
            Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: instanceId);
            Assert.IsTrue(Bag.Add(slot, item));
            Player.Inventory.MarkDirty(item, Bag, slot);
            return item;
        }

        /// <summary>Everything the client was told since the last call, oldest first.</summary>
        internal MessageBody[] TakeSent()
        {
            MessageBody[] sent = Session.Sent.ToArray();
            Session.Sent.Clear();
            return sent;
        }

        /// <summary>The ContainerAddItem frames the client was told since the last call, oldest first.</summary>
        internal ContainerAddItem[] TakeContainerAdds()
        {
            ContainerAddItem[] adds = Session.Sent.OfType<ContainerAddItem>().ToArray();
            Session.Sent.Clear();
            return adds;
        }

        internal TradeSession OpenShop()
        {
            var machine = new VendingMachine(new Identity { Type = IdentityType.VendingMachine, Instance = 91 }, new ItemTemplate { Id = 9000 });
            machine.Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            machine.Stats.Set(CharacterStat.BuyModifier, 50);
            machine.Stats.Set(CharacterStat.SellModifier, 100);
            return new TradeSession(new Identity { Type = IdentityType.TradeWindow, Instance = 92 }, TradeKind.Shop, Player, null, machine);
        }

        internal void OfferToShop(TradeSession session, Item item)
        {
            int slot = SlotOf(item);
            Invoke("HandleAddItem", Player, session, new TradeMessage
            {
                Identity = Player.Identity, Action = TradeAction.AddItem, Target = Player.Identity,
                Container = new Identity { Type = IdentityType.Inventory, Instance = slot }
            });
            Assert.AreSame(item, session.InitiatorOffer.Items.Values.Single(), "the item is on the table");
        }

        internal void CommitShop(TradeSession session) => Invoke("CommitShop", Player, session);

        /// <summary>Nothing failed so far: no error logged, nobody quarantined or disconnected.</summary>
        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, Log.Problems);
            foreach ((Player player, Session session) in new[] { (Player, Session), (Partner, PartnerSession) })
            {
                Assert.IsFalse(player.IsPersistenceQuarantined, "character " + player.Identity.Instance + " must not be quarantined.");
                Assert.AreNotEqual(SessionState.Closed, session.State, "character " + player.Identity.Instance + "'s session must stay open.");
            }
        }

        internal void AssertHealthy()
        {
            AssertNoFailure();
            foreach (Player player in new[] { Player, Partner })
            {
                Assert.IsFalse(player.Lane.HasQueuedWork, "Everything queued for " + "character " + player.Identity.Instance + " ran.");
                Assert.IsFalse(player.Inventory.HasDirtyEntries, "Every dirty entry of " + "character " + player.Identity.Instance + " was written once its insert had run.");
            }
        }

        internal void AssertStoredWhereHeld(Item item) => AssertStoredWhereHeld(Player, item);

        /// <summary>The item's row is where the player holds it now (its move out of the parked insert row landed).</summary>
        internal void AssertStoredWhereHeld(Player player, Item item)
        {
            foreach (Container page in new[] { player.Inventory.Inventory, player.Inventory.Overflow })
                foreach (KeyValuePair<int, Item> held in page.Content)
                    if (ReferenceEquals(held.Value, item))
                    {
                        Store.AssertRow(item, (int)page.Identity.Type, page.Identity.Instance, held.Key);
                        return;
                    }
            Assert.Fail("character " + player.Identity.Instance + " does not hold item " + item.InstanceId + ".");
        }

        /// <summary>
        /// Storage is what a relog would load: a row for each item either player holds, where it is held, and no row left
        /// on either player's pages for an item they no longer hold.
        /// </summary>
        internal void AssertStorageMatchesMemory()
        {
            foreach (Player player in new[] { Player, Partner })
            {
                var pages = new[] { player.Inventory.Inventory, player.Inventory.Overflow };
                foreach (Container page in pages)
                    foreach (Item item in page.Content.Values)
                        AssertStoredWhereHeld(player, item);
                if (_bag != null && player.Inventory.TryGetBackpackPage(_bag.Identity, out Container inBag))
                {
                    foreach ((int slot, Item item) in inBag.Content)
                        Store.AssertRow(item, (int)IdentityType.Container, _bag.Identity.Instance, slot);
                    foreach ((int id, (int Type, int Owner, int Slot) row) in Store.Rows())
                        if (row.Type == (int)IdentityType.Container && row.Owner == _bag.Identity.Instance)
                            Assert.IsTrue(inBag.Content.TryGetValue(row.Slot, out Item? held) && held.InstanceId == id,
                                "Row of item " + id + " sits in the bag's slot " + row.Slot + ", which does not hold it: " + Store.History(id));
                }
                foreach ((int id, (int Type, int Owner, int Slot) row) in Store.Rows())
                {
                    Container? page = pages.FirstOrDefault(p => (int)p.Identity.Type == row.Type && p.Identity.Instance == row.Owner);
                    if (page == null && row.Type == (int)IdentityType.OverflowWindow && row.Owner == player.Identity.Instance)
                        Assert.Fail("Item " + id + " is still parked: its move out of the reward insert never landed.");
                    if (page != null)
                        Assert.IsTrue(page.Content.TryGetValue(row.Slot, out Item? held) && held.InstanceId == id,
                            "Row of item " + id + " sits on character " + player.Identity.Instance + "'s page slot " + row.Slot
                                + ", which does not hold it: " + Store.History(id));
                }
            }
        }

        internal int SlotOf(Item item) => SlotOf(Player, item);

        /// <summary>A player trade session with both registered and nothing on the table yet.</summary>
        internal TradeSession OpenPlayerTrade()
        {
            var session = new TradeSession(new Identity { Type = IdentityType.TradeWindow, Instance = 94 }, TradeKind.Player,
                Player, Partner, machine: null);
            Invoke("Register", Player, session);
            Invoke("Register", Partner, session);
            return session;
        }

        /// <summary>The client's add of a carried item to the table; true when the server put it there.</summary>
        internal bool TryOffer(Player player, TradeSession session, Item item)
        {
            int slot = SlotOf(player, item);
            Invoke("HandleAddItem", player, session, new TradeMessage
            {
                Identity = player.Identity, Action = TradeAction.AddItem, Target = player.Identity,
                Container = new Identity { Type = IdentityType.Inventory, Instance = slot }
            });
            return session.OfferFor(player).Items.Values.Any(offered => ReferenceEquals(offered, item));
        }

        internal void CommitPlayerTrade(TradeSession session) => Invoke("CommitPlayerTrade", session);

        /// <summary>The move service over this rig's flush and actions, with the player on a playfield so moves run.</summary>
        internal InventoryMoveService Moves()
        {
            Player.Playfield ??= (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            return new InventoryMoveService(Log, Flush, Actions);
        }

        /// <summary>A stored item worn on the armor page's first slot.</summary>
        internal Item Worn(int instanceId)
        {
            Container armor = Player.Inventory.Armor;
            int slot = armor.Offset;
            Item item = _items.Create(5000, 5000, 1, ItemSource.Loot, instanceId: instanceId);
            item.IsPersisted = true;
            Assert.IsTrue(armor.Add(slot, item), "the armor slot is free");
            Store.Seed(item, (int)armor.Identity.Type, Player.Identity.Instance, slot);
            return item;
        }

        /// <summary>The client's ContainerAddItem taking the worn item off into the open bag.</summary>
        internal void UnequipIntoBag(InventoryMoveService moves, Item worn)
        {
            Container armor = Player.Inventory.Armor;
            int slot = armor.Content.Single(pair => ReferenceEquals(pair.Value, worn)).Key;
            moves.Handle(Player, new ClientContainerAddItem
            {
                Identity = Player.Identity,
                Source = new Identity { Type = armor.Identity.Type, Instance = slot },
                Target = Bag.Identity
            });
        }

        internal Item BagItem
        {
            get
            {
                _ = Bag;
                return Player.Inventory.Inventory.Content.Values.Single(item => item.InstanceId == BagId);
            }
        }

        internal void OfferToKnubotAt(TradeSession session, Identity source)
            => Invoke("AddKnubotItem", Player, session, session.InitiatorOffer, source);

        internal void RemoveFromKnubot(TradeSession session, int tradeSlot)
            => Invoke("RemoveKnubotItem", Player, session, session.InitiatorOffer, tradeSlot);

        static int SlotOf(Player player, Item item) => player.Inventory.Inventory.Content.Single(pair => ReferenceEquals(pair.Value, item)).Key;

        void Offer(Player player, TradeSession session, Item item)
        {
            int slot = SlotOf(player, item);
            Invoke("HandleAddItem", player, session, new TradeMessage
            {
                Identity = player.Identity, Action = TradeAction.AddItem, Target = player.Identity,
                Container = new Identity { Type = IdentityType.Inventory, Instance = slot }
            });
            Assert.IsTrue(session.OfferFor(player).Items.Values.Any(offered => ReferenceEquals(offered, item)), "the item is on the table");
        }

        void Invoke(string method, params object[] args)
            => typeof(TradeService).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Trades, args);

        public void Dispose() => Flush.Dispose();
    }

    /// <summary>item_instances as the MySQL DAO writes it: location updates are staged first, on rows that must exist.</summary>
    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence, ICharacterRepository, IStatRepository
    {
        readonly Dictionary<(int Character, int Stat), int> _stats = new();

        /// <summary>Stat writes that carried no inventory rows while rows were still waiting (nothing written before them).</summary>
        internal int StatsWrittenAlone;

        internal int Stat(int character, CharacterStat stat)
        {
            lock (_sync)
                return _stats.GetValueOrDefault((character, (int)stat));
        }

        void WriteStats(int character, IReadOnlyList<StatRecord> stats)
        {
            lock (_sync)
                foreach (StatRecord stat in stats)
                    _stats[(character, stat.StatId)] = stat.StatValue;
        }

        public bool SaveOnlineCheckpoint(int characterId, CharacterRecord? location, IReadOnlyList<StatRecord> stats)
        {
            if (FailCheckpoints > 0)
            {
                FailCheckpoints--;
                throw new TimeoutException("The database did not answer.");
            }
            if (_batches == 0 && stats.Count > 0)
                StatsWrittenAlone++;
            WriteStats(characterId, stats);
            Written?.Invoke();
            return true;
        }

        public CharacterRecord? GetById(int characterId) => throw new NotSupportedException();
        public void SetOnline(int characterId) => throw new NotSupportedException();
        public void SetOffline(int characterId) => throw new NotSupportedException();
        public void SaveLocation(CharacterRecord character, int online) => throw new NotSupportedException();
        public void SaveSnapshot(CharacterRecord character, int online, IReadOnlyList<StatRecord> stats) => throw new NotSupportedException();
        public IReadOnlyList<StatRecord> GetForCharacter(int characterId) => throw new NotSupportedException();
        public void UpsertForCharacter(int characterId, IReadOnlyList<StatRecord> stats) => throw new NotSupportedException();

        readonly object _sync = new();
        readonly Dictionary<int, (int Type, int Owner, int Slot)> _rows = new();
        readonly Dictionary<int, int> _counts = new();
        readonly Dictionary<int, long> _expiries = new();

        /// <summary>The expiry the item's row holds, null for a lasting one (an update without one keeps it, as the DAO's COALESCE).</summary>
        internal long? Expiry(int instanceId)
        {
            lock (_sync)
                return _expiries.TryGetValue(instanceId, out long ticks) ? ticks : null;
        }
        readonly Dictionary<int, List<string>> _history = new();
        int _batches;

        /// <summary>Every write of the item's row, in order, for a failure message.</summary>
        internal string History(int instanceId)
        {
            lock (_sync)
                return _history.TryGetValue(instanceId, out List<string>? writes) ? string.Join(" -> ", writes) : "never written";
        }

        void Note(int instanceId, string write)
        {
            if (!_history.TryGetValue(instanceId, out List<string>? writes))
                _history[instanceId] = writes = [];
            writes.Add(write);
        }

        internal KeyValuePair<int, (int Type, int Owner, int Slot)>[] Rows()
        {
            lock (_sync)
                return [.. _rows];
        }

        internal void Seed(Item item, int type, int owner, int slot)
        {
            lock (_sync)
            {
                _rows.Add(item.InstanceId, (type, owner, slot));
                _counts[item.InstanceId] = item.StackCount;
                Note(item.InstanceId, "seeded " + (type, owner, slot));
            }
        }

        /// <summary>The stack size the item's row holds.</summary>
        internal int Count(int instanceId)
        {
            lock (_sync)
                return _counts[instanceId];
        }

        internal bool Has(int instanceId)
        {
            lock (_sync)
                return _rows.ContainsKey(instanceId);
        }

        internal void AssertRow(Item item, int type, int owner, int slot)
        {
            lock (_sync)
            {
                Assert.IsTrue(_rows.TryGetValue(item.InstanceId, out var row), "No row for item " + item.InstanceId + ".");
                Assert.AreEqual((type, owner, slot), row, "Row of item " + item.InstanceId + ": " + History(item.InstanceId));
            }
        }

        /// <summary>
        /// The item is gone from every page and bag: an earlier queued action may already have carried its insert, in
        /// which case its row is retired to a graveyard.
        /// </summary>
        internal void AssertRetired(Item item)
        {
            lock (_sync)
                Assert.IsTrue(!_rows.TryGetValue(item.InstanceId, out var row) || row.Type != (int)IdentityType.Inventory
                    && row.Type != (int)IdentityType.OverflowWindow && row.Type != (int)IdentityType.Container,
                    "Item " + item.InstanceId + " can still be loaded: " + History(item.InstanceId));
        }

        internal void Insert(IReadOnlyList<ItemInstanceRecord> rows) => Write(rows, []);

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            Write(inserts, updates);
            Written?.Invoke();
        }

        public void Persist(TradePersistenceBatch batch)
        {
            Write(batch.Inserts, batch.Updates);
            foreach (TradeCharacterWrite character in batch.Characters)
                WriteStats(character.CharacterId, [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = character.Cash }, .. character.Stats]);
            Written?.Invoke();
        }

        /// <summary>Runs after every write of rows or stats: what a crash right then would leave stored.</summary>
        internal Action? Written;

        /// <summary>A batch the database refuses outright (a container retired with rows in it): a terminal failure.</summary>
        internal Func<InventoryMutationBatch, bool>? Refuse;

        /// <summary>So many writes fail in a way worth trying again.</summary>
        internal int FailBatches, FailCheckpoints;

        /// <summary>As the DAO: a shared source row must still be exactly where this server last saw it, or the take fails.</summary>
        public void Persist(InventoryMutationBatch batch)
        {
            if (Refuse?.Invoke(batch) == true)
                throw new InvalidOperationException("Cannot retire a nonempty item container.");
            if (FailBatches > 0)
            {
                FailBatches--;
                throw new TimeoutException("The database did not answer.");
            }
            lock (_sync)
            {
                foreach (ItemInstanceRecord expected in batch.ExpectedSources)
                    if (!_rows.TryGetValue(expected.InstanceId, out var row)
                        || row != (expected.ContainerType, expected.ContainerInstance, expected.ContainerPlacement))
                        throw new InvalidOperationException("Shared source row changed for InstanceId=" + expected.InstanceId
                            + ": " + History(expected.InstanceId));
                Write(batch.Inserts, batch.Locations);
                WriteStats(batch.CharacterId, batch.FinalStats);
            }
            Written?.Invoke();
        }

        void Write(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
        {
            lock (_sync)
            {
                foreach (ItemLocationUpdate update in updates)
                    if (!_rows.ContainsKey(update.InstanceId))
                        throw new InvalidOperationException("UpdateLocations found no row for InstanceId=" + update.InstanceId);
                foreach (ItemInstanceRecord insert in inserts)
                    if (_rows.ContainsKey(insert.InstanceId))
                        throw new InvalidOperationException("Duplicate insert for InstanceId=" + insert.InstanceId);
                // UX_item_instances_location: the DAO stages its own batch's rows out of the way, so only a row the batch
                // does not move can hold a place it writes.
                var moving = new HashSet<int>(updates.Select(update => update.InstanceId));
                var taken = new Dictionary<(int Type, int Owner, int Slot), int>();
                foreach ((int id, (int Type, int Owner, int Slot) row) in _rows)
                    if (!moving.Contains(id))
                        taken[row] = id;
                foreach ((int id, (int Type, int Owner, int Slot) place) in inserts
                    .Select(row => (row.InstanceId, (row.ContainerType, row.ContainerInstance, row.ContainerPlacement)))
                    .Concat(updates.Select(row => (row.InstanceId, (row.ContainerType, row.ContainerInstance, row.ContainerPlacement)))))
                    if (!taken.TryAdd(place, id))
                        throw new InvalidOperationException("Duplicate entry " + place + " for item " + id + ", held by item " + taken[place]
                            + ": " + History(taken[place]));
                int batch = ++_batches;
                foreach (ItemInstanceRecord insert in inserts)
                {
                    _rows[insert.InstanceId] = (insert.ContainerType, insert.ContainerInstance, insert.ContainerPlacement);
                    _counts[insert.InstanceId] = insert.StackCount;
                    if (insert.ExpiresAtUtcTicks is long inserted)
                        _expiries[insert.InstanceId] = inserted;
                    Note(insert.InstanceId, "#" + batch + " insert " + _rows[insert.InstanceId]);
                }
                foreach (ItemLocationUpdate update in updates)
                {
                    _rows[update.InstanceId] = (update.ContainerType, update.ContainerInstance, update.ContainerPlacement);
                    if (update.StackCount is int count)
                        _counts[update.InstanceId] = count;
                    if (update.ExpiresAtUtcTicks is long updated)
                        _expiries[update.InstanceId] = updated;
                    Note(update.InstanceId, "#" + batch + " update " + _rows[update.InstanceId]);
                }
            }
        }
    }

    /// <summary>A stand-in for game data the trade paths under test never read; any read fails the test.</summary>
    public class Refuse : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotSupportedException("Game data is not part of this test: " + targetMethod?.Name);
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        /// <summary>The line of every item pushed out of overflow.</summary>
        internal readonly List<string> Destroyed = [];

        public void Debug(string message) { }
        public void Info(string message)
        {
            if (message.StartsWith("Overflow destroyed ", StringComparison.Ordinal))
                lock (_sync)
                    Destroyed.Add(message);
        }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        /// <summary>What the client was told, in order.</summary>
        internal readonly List<MessageBody> Sent = [];

        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 51222700;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 51300000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
