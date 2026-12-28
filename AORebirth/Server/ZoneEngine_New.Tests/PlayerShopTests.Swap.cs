namespace ZoneEngine_New.Tests;

using System.Threading;
using System.Threading.Tasks;
using System;
using System.Linq;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.PlayerShops;

/// <summary>
/// Player shops against a modified client and a zone swap: a flood of opens or changes that change nothing costs its
/// sender one view and the shop's other viewers nothing, a rename waits out its interval, and a shop that another zone
/// instance changed (the old instance during a swap) is read back from storage before anyone acts on it here, so no
/// buyer or owner is disconnected for acting on what this instance remembered.
/// </summary>
public sealed partial class PlayerShopTests
{
    [TestMethod]
    public void OpeningAShopOrAChangeThatChangesNothingAnswersOnlyItsSender()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        Assert.IsTrue(rig.A.TryUse(rig.Other));
        Assert.IsTrue(rig.A.TryUse(rig.Buyer));
        int otherViews = rig.Sent<PlayerShopViewMessage>(rig.Other).Count();
        int buyerViews = rig.Sent<PlayerShopViewMessage>(rig.Buyer).Count();

        for (int i = 0; i < 20; i++)
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Open));
        Assert.AreEqual(buyerViews + 20, rig.Sent<PlayerShopViewMessage>(rig.Buyer).Count(), "the opener sees the shop each time");
        Assert.AreEqual(otherViews, rig.Sent<PlayerShopViewMessage>(rig.Other).Count(), "another viewer is sent nothing for someone's open");

        PlayerShopListing listing = rig.ShopA.Listings.Values.Single();
        int names = rig.Sent<PlayerShopNameMessage>(rig.Other).Count();
        for (int i = 0; i < 20; i++)
        {
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.SetPrice, slot: listing.Slot, item: sword.InstanceId, price: 777));
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Rename, name: rig.ShopA.Name));
        }
        Assert.AreEqual(otherViews, rig.Sent<PlayerShopViewMessage>(rig.Other).Count(), "a price or name set to what it was changes nothing");
        Assert.AreEqual(names, rig.Sent<PlayerShopNameMessage>(rig.Other).Count(), "and labels nothing");

        // A real change still reaches every viewer.
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.SetPrice, slot: listing.Slot, item: sword.InstanceId, price: 800));
        Assert.AreEqual(otherViews + 1, rig.Sent<PlayerShopViewMessage>(rig.Other).Count());
        rig.Store();
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AShopIsRenamedAtMostOnceEachRenameInterval()
    {
        using var rig = new Rig();
        rig.RentA();
        int names = rig.Sent<PlayerShopNameMessage>(rig.Other).Count();

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Rename, name: "Alpha"));
        for (int i = 0; i < 20; i++)
            Assert.AreEqual(PlayerShopResult.Busy, rig.Act(rig.Owner, PlayerShopAction.Rename, name: i % 2 == 0 ? "Beta" : "Gamma"));
        rig.Store();
        Assert.AreEqual("Alpha", rig.ShopA.Name);
        Assert.AreEqual(names + 1, rig.Sent<PlayerShopNameMessage>(rig.Other).Count(), "the playfield is told one name, not a flood");

        rig.Now += TimeSpan.FromSeconds(PlayerShopService.RenameIntervalSeconds);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Rename, name: "Beta"));
        rig.Store();
        Assert.AreEqual("Beta", rig.Db.Shops[rig.ShopA.ShopId].Name);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// A zone swap: the new instance read every shop at its start while the old one still ran the market. A sale stored
    /// on the old instance after that is not in the new one's memory. Once the copy is built on the new instance, its
    /// shops are read back from storage before anyone can act there: the sold item is gone and its credits are in the
    /// balance, and nobody is disconnected for buying what the new instance remembered.
    /// </summary>
    [TestMethod]
    public void AMarketCopyBuiltHereReadsItsShopsBackBeforeAnyoneActs()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        Item shield = StockA(rig, Shield, 50, slot: 0x42);

        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        BuyA(rig, sword); // on the old instance, after the new one started
        rig.AssertStorageMatchesMemory();

        swapped.ReadBackCopy(PlayfieldId);
        Assert.IsTrue(swapped.TryGetShop(PlayfieldId, TerminalA, out PlayerShop shop));
        PlayerShopListing stale = shop.Listings.Values.Single(l => l.Item.InstanceId == sword.InstanceId);
        Assert.AreEqual(PlayerShopResult.Busy, Act(rig, swapped, rig.Other, PlayerShopAction.Buy, stale.Slot, sword.InstanceId, 777),
            "nothing is done at a shop until it is read back");
        Assert.AreEqual(PlayerShopResult.Busy, Act(rig, swapped, rig.Owner, PlayerShopAction.Withdraw, 0, 0, 0));

        swapped.Tick(rig.World);
        Assert.IsTrue(swapped.TryGetShop(PlayfieldId, TerminalA, out shop));
        Assert.IsFalse(shop.Locked || shop.RecoverFromStorage);
        Assert.AreEqual(shield.InstanceId, shop.Listings.Values.Single().Item.InstanceId, "the item sold on the old instance is gone");
        Assert.AreEqual(777, shop.Balance, "and its credits are in the balance");
        Assert.AreEqual(PlayerShopResult.Changed, Act(rig, swapped, rig.Other, PlayerShopAction.Buy, stale.Slot, sword.InstanceId, 777));
        Assert.IsFalse(rig.Other.IsPersistenceQuarantined, "a buyer is never disconnected for a stale listing");

        PlayerShopListing listed = shop.Listings.Values.Single();
        Assert.AreEqual(PlayerShopResult.Done, Act(rig, swapped, rig.Other, PlayerShopAction.Buy, listed.Slot, shield.InstanceId, 50));
        Assert.AreEqual(PlayerShopResult.Done, Act(rig, swapped, rig.Owner, PlayerShopAction.Withdraw, 0, 0, 0));
        rig.Store();
        swapped.Tick(rig.World);
        Assert.IsFalse(rig.Other.IsPersistenceQuarantined || rig.Owner.IsPersistenceQuarantined, rig.Log.Problems);
        Assert.AreEqual(50, shop.Balance, "only the stored sale is withdrawable, once");
        Assert.AreEqual(50, rig.Db.Shops[shop.ShopId].Balance);
        Assert.AreEqual(StartCash - rig.Rules.RentCost + 777, rig.Db.Cash[OwnerId]);
        Assert.AreEqual(rig.Cash(rig.Owner), rig.Db.Cash[OwnerId]);
        Assert.AreEqual(rig.Cash(rig.Other), rig.Db.Cash[OtherId]);
        Assert.AreEqual(((int)IdentityType.Inventory, OtherId), (rig.Db.Items[shield.InstanceId].Type, rig.Db.Items[shield.InstanceId].Instance));
        Assert.AreEqual(0, rig.Db.Prices.Count);
    }

    /// <summary>
    /// A zone swap with a lapsed shop: its owner takes an item back on the old instance after the new one started. Using
    /// a booth for it on the new instance reads it back first, so the item already taken is not offered again and taking
    /// it twice is refused, not stored and not a disconnect.
    /// </summary>
    [TestMethod]
    public void ALapsedShopIsReadBackWhenItsOwnerFirstUsesABoothForItHere()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        Item shield = StockA(rig, Shield, 50, slot: 0x42);
        PlayerShop old = Lapse(rig);

        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        PlayerShopListing taken = old.Listings.Values.Single(l => ReferenceEquals(l.Item, sword));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Unstock, slot: taken.Slot, item: sword.InstanceId, terminal: rig.B));
        rig.Store();
        rig.AssertStorageMatchesMemory();

        swapped.Open(rig.Owner, rig.B);
        PlayerShopViewMessage view = rig.LastView(rig.Owner);
        Assert.AreEqual(PlayerShopState.Lapsed, view.State);
        Assert.AreEqual(shield.InstanceId, view.Items.Single().ItemInstance, "the item already taken back is not offered again");

        Assert.AreEqual(PlayerShopResult.Changed, Act(rig, swapped, rig.Owner, PlayerShopAction.Unstock, taken.Slot, sword.InstanceId, 0, rig.B));
        rig.Store();
        Assert.IsFalse(rig.Owner.IsPersistenceQuarantined, rig.Log.Problems);
        Assert.AreEqual(1, rig.Owner.Inventory.Inventory.Content.Values.Count(item => item.InstanceId == sword.InstanceId), "taken once");
        Assert.AreEqual(((int)IdentityType.Inventory, OwnerId), (rig.Db.Items[sword.InstanceId].Type, rig.Db.Items[sword.InstanceId].Instance));
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// A booth rented and stocked on the old instance after the new one started: once the copy runs on the new one, the
    /// booth is that shop's there too, not for rent, and its owner still reaches the item in it.
    /// </summary>
    [TestMethod]
    public void AShopRentedOnTheOldInstanceDuringASwapIsKnownWhenItsCopyIsBuiltHere()
    {
        using var rig = new Rig();
        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);

        swapped.ReadBackCopy(PlayfieldId);
        Assert.AreEqual(PlayerShopResult.Busy, Act(rig, swapped, rig.Buyer, PlayerShopAction.Buy, 0, sword.InstanceId, 777));
        swapped.Tick(rig.World);

        Assert.IsTrue(swapped.TryGetShop(PlayfieldId, TerminalA, out PlayerShop shop), "the booth is not for rent");
        Assert.IsTrue(swapped.TryGetShopOf(rig.Owner, out PlayerShop owned));
        Assert.AreSame(shop, owned);
        PlayerShopListing listing = shop.Listings.Values.Single();
        Assert.AreEqual(sword.InstanceId, listing.Item.InstanceId);
        Assert.AreEqual(PlayerShopResult.Done, Act(rig, swapped, rig.Owner, PlayerShopAction.Unstock, listing.Slot, sword.InstanceId, 0));
        rig.Store();
        swapped.Tick(rig.World);
        Assert.IsFalse(rig.Owner.IsPersistenceQuarantined, rig.Log.Problems);
        Assert.AreEqual(((int)IdentityType.Inventory, OwnerId), (rig.Db.Items[sword.InstanceId].Type, rig.Db.Items[sword.InstanceId].Instance));
        Assert.AreEqual(1, rig.Owner.Inventory.Inventory.Content.Values.Count(item => item.InstanceId == sword.InstanceId), "taken once");
    }

    /// <summary>
    /// A market copy with many shops reads them back over several ticks: 63 reads in its first tick held it for 176 ms.
    /// Each shop still waiting refuses every action, and once read it holds exactly what storage does.
    /// </summary>
    [TestMethod]
    public void AFullMarketCopyReadsItsShopsBackAFewATickAndNoneIsUsedBeforeItIsRead()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.B));
        rig.Store();
        Item shield = rig.Give(rig.Other, 0x41, Shield);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Stock, slot: 0x41, price: 50, terminal: rig.B));
        rig.Store();

        PlayerShopService swapped = rig.NewService();
        swapped.ReadBackBudget = TimeSpan.Zero; // One read a tick: the least any budget gives.
        swapped.Start();
        BuyA(rig, sword); // on the old instance, after the new one started
        swapped.ReadBackCopy(PlayfieldId);
        PlayerShop[] shops = [Shop(TerminalA), Shop(TerminalB)];

        swapped.Tick(rig.World);
        Assert.AreEqual(1, shops.Count(shop => shop.RecoverFromStorage), "one read in the first tick");
        bool waitingIsA = shops[0].RecoverFromStorage;
        Assert.AreEqual(PlayerShopResult.Busy, waitingIsA
            ? Act(rig, swapped, rig.Buyer, PlayerShopAction.Buy, shops[0].Listings.Values.Single().Slot, sword.InstanceId, 777)
            : Act(rig, swapped, rig.Buyer, PlayerShopAction.Buy, shops[1].Listings.Values.Single().Slot, shield.InstanceId, 50, rig.B),
            "the shop still waiting sells nothing");
        Assert.AreEqual(PlayerShopResult.Busy, waitingIsA
            ? Act(rig, swapped, rig.Owner, PlayerShopAction.Withdraw, 0, 0, 0)
            : Act(rig, swapped, rig.Other, PlayerShopAction.Withdraw, 0, 0, 0, rig.B), "and pays nothing out");

        swapped.Tick(rig.World);
        Assert.IsFalse(shops.Any(shop => shop.RecoverFromStorage || shop.Locked), rig.Log.Problems);
        Assert.AreEqual(0, Shop(TerminalA).Listings.Count, "the item sold on the old instance is gone");
        Assert.AreEqual(777, Shop(TerminalA).Balance);
        Assert.AreEqual(shield.InstanceId, Shop(TerminalB).Listings.Values.Single().Item.InstanceId);
        Assert.AreEqual(PlayerShopResult.Done, Act(rig, swapped, rig.Owner, PlayerShopAction.Withdraw, 0, 0, 0));
        rig.Store();
        Assert.AreEqual(0, rig.Db.Shops[Shop(TerminalA).ShopId].Balance, "paid out once");
        Assert.AreEqual(rig.Cash(rig.Owner), rig.Db.Cash[OwnerId]);

        PlayerShop Shop(int terminal) => swapped.TryGetShop(PlayfieldId, terminal, out PlayerShop shop) ? shop : throw new AssertFailedException("No shop");
    }

    /// <summary>
    /// A copy rebuilt in place is ticked by its old and its new playfield for a while. Only one of them reads a shop back,
    /// and nobody buys there until it is read: a second, older reading after a sale put the sold item up again and forgot
    /// what the shop earned.
    /// </summary>
    [TestMethod]
    [Timeout(20000)]
    public void TwoTicksOfARebuiltCopyReadAShopBackOnceAndASaleIsNotUndone()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        var repository = new SnapshotRepository(rig.Db);
        PlayerShopService shops = rig.NewService(repository);
        shops.Start();
        shops.ReadBackCopy(PlayfieldId, running: true);
        Assert.IsTrue(shops.TryGetShop(PlayfieldId, TerminalA, out PlayerShop shop));

        using var reading = new ManualResetEventSlim(false);
        using var answer = new ManualResetEventSlim(false);
        int reads = 0;
        repository.AfterRead = () => { Interlocked.Increment(ref reads); reading.Set(); answer.Wait(); };
        Task oldTick = Task.Run(() => shops.Tick(rig.World));
        reading.Wait();
        Task newTick = Task.Run(() => shops.Tick(rig.World));
        Assert.IsTrue(newTick.Wait(5000), "the other playfield's tick goes on");
        Assert.AreEqual(1, reads);
        Assert.AreEqual(PlayerShopResult.Busy, Act(rig, shops, rig.Buyer, PlayerShopAction.Buy, 0, sword.InstanceId, 777));
        answer.Set();
        oldTick.Wait();
        repository.AfterRead = null;

        Assert.AreEqual(PlayerShopResult.Done, Act(rig, shops, rig.Buyer, PlayerShopAction.Buy, shop.Listings.Values.Single().Slot, sword.InstanceId, 777));
        rig.Store();
        shops.Tick(rig.World);
        Assert.IsFalse(shop.Locked, rig.Log.Problems);
        Assert.AreEqual(0, shop.Listings.Count);
        Assert.AreEqual(777, shop.Balance);
        Assert.AreEqual(777, rig.Db.Shops[shop.ShopId].Balance);
    }

    /// <summary>A shop given up on the old instance leaves its booth free on the new one, for whoever rented it next.</summary>
    [TestMethod]
    public void ABoothGivenUpAndRentedAgainOnTheOldInstanceIsTheNewTenantsHere()
    {
        using var rig = new Rig();
        rig.RentA();
        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        int givenUp = rig.ShopA.ShopId;
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Abandon));
        rig.Store();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Rent, price: rig.Rules.RentCost));
        rig.Store();

        swapped.ReadBackCopy(PlayfieldId);
        swapped.Tick(rig.World);

        Assert.IsTrue(swapped.TryGetShop(PlayfieldId, TerminalA, out PlayerShop shop));
        Assert.AreNotEqual(givenUp, shop.ShopId);
        Assert.IsFalse(shop.Locked);
        Assert.IsTrue(swapped.TryGetShopOf(rig.Other, out PlayerShop others));
        Assert.AreSame(shop, others);
        Assert.IsFalse(swapped.TryGetShopOf(rig.Owner, out _), "the former tenant may rent again");
    }

    /// <summary>A copy rebuilt in place still runs here: a rent stored after storage was read is not forgotten.</summary>
    [TestMethod]
    public void RebuildingARunningCopyForgetsNoShop()
    {
        using var rig = new Rig();
        rig.RentA();
        MemoryDb.ShopRow row = rig.Db.Shops[rig.ShopA.ShopId];
        int id = rig.ShopA.ShopId;
        rig.Db.Shops.Remove(id); // what a read begun before the rent stored saw
        rig.Shops.ReadBackCopy(PlayfieldId, running: true);
        rig.Db.Shops[id] = row;
        rig.Shops.Tick(rig.World);
        Assert.AreEqual(id, rig.ShopA.ShopId);
        Assert.IsTrue(rig.Shops.TryGetShopOf(rig.Owner, out _));
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Two instances run a copy for a moment during a swap: rent paid on one is not lapsed by the other's stale memory,
    /// and a lapse both decide is stored once. Neither takes a credit.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RentRunningOutOnTwoInstancesEndsAsStorageHasIt(bool paidOnTheOldOne)
    {
        using var rig = new Rig();
        rig.RentA();
        BuyA(rig, StockA(rig, Sword, 777));
        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        int id = rig.ShopA.ShopId;
        long due = rig.ShopA.PaidUntil;
        if (paidOnTheOldOne)
        {
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
            rig.Store();
        }

        rig.Now = DateTimeOffset.FromUnixTimeSeconds(due + 1);
        for (int i = 0; i < 4; i++)
        {
            rig.Shops.Tick(rig.World);
            swapped.Tick(rig.World);
            Assert.IsTrue(rig.Shops.RentWritesIdle().Wait(10000) && swapped.RentWritesIdle().Wait(10000));
        }

        Assert.AreEqual(paidOnTheOldOne ? PlayfieldId : 0, rig.Db.Shops[id].PlayfieldId);
        Assert.AreEqual(777, rig.Db.Shops[id].Balance);
        foreach (PlayerShopService service in new[] { rig.Shops, swapped })
        {
            Assert.IsTrue(service.TryGetShopById(id, out PlayerShop shop));
            Assert.IsFalse(shop.Locked);
            Assert.AreEqual(!paidOnTheOldOne, shop.IsLapsed);
            Assert.AreEqual(777, shop.Balance);
            Assert.AreEqual(rig.Db.Shops[id].PaidUntil, shop.PaidUntil);
        }
    }

    /// <summary>A shop that moved booths, or lapsed, on the old instance stands here as storage has it.</summary>
    [TestMethod]
    public void AShopThatLapsedOnTheOldInstanceIsLapsedHereWhenItsCopyIsBuilt()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        PlayerShopService swapped = rig.NewService();
        swapped.Start();
        Lapse(rig);

        swapped.ReadBackCopy(PlayfieldId);
        swapped.Tick(rig.World);

        Assert.IsFalse(swapped.TryGetShop(PlayfieldId, TerminalA, out _), "its booth is free");
        swapped.Open(rig.Owner, rig.B);
        PlayerShopViewMessage view = rig.LastView(rig.Owner);
        Assert.AreEqual(PlayerShopState.Lapsed, view.State);
        Assert.AreEqual(sword.InstanceId, view.Items.Single().ItemInstance);
    }

    /// <summary>An action at <paramref name="shops"/> (another zone instance's service), as the action message on the tick.</summary>
    static PlayerShopResult Act(Rig rig, PlayerShopService shops, Player player, PlayerShopAction action, int slot, int item, int price,
        PlayerShopTerminal? terminal = null)
    {
        int before = rig.Sent<PlayerShopResultMessage>(player).Count();
        shops.Handle(player, new PlayerShopActionMessage
        {
            Identity = player.Identity,
            Terminal = (terminal ?? rig.A).Identity,
            Action = action,
            Slot = slot,
            ItemInstance = item,
            Price = price
        });
        PlayerShopResultMessage[] results = rig.Sent<PlayerShopResultMessage>(player).ToArray();
        return results.Length > before ? results[^1].Result : PlayerShopResult.CannotUse;
    }
}
