namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.PlayerShops;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The player market on the players' path: shops rented only in market copies, rent only its owner
/// pays, a shop whose paid time runs out lapsing (its booth freed, its items and credits kept for its owner to reclaim or
/// reopen), paying ahead, the copy the market door opens, and the Market Terminal's search and travel. Every test ends
/// with storage equal to memory, and the race tests store the rent writer and the lanes in both orders.
/// </summary>
public sealed partial class PlayerShopTests
{
    const int Sword = 1000;
    const int Shield = 1001;

    int Period(Rig rig) => (int)rig.Rules.RentPeriod.TotalSeconds;

    /// <summary>Stocks a new item of the owner's at terminal A and stores it; returns the item.</summary>
    static Item StockA(Rig rig, int lowId, int price, int slot = 0x41)
    {
        Item item = rig.Give(rig.Owner, slot, lowId);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: slot, price: price));
        rig.Store();
        return item;
    }

    /// <summary>The buyer buys the item from terminal A and it is stored: the shop's balance holds the price.</summary>
    static void BuyA(Rig rig, Item item)
    {
        PlayerShopListing listing = rig.ShopA.Listings.Values.Single(l => ReferenceEquals(l.Item, item));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: listing.Slot, item: item.InstanceId, price: listing.Price));
        rig.Store();
    }

    /// <summary>A shop's paid time runs out, and the lapse is stored.</summary>
    static PlayerShop Lapse(Rig rig)
    {
        PlayerShop shop = rig.ShopA;
        rig.PassDue(shop);
        rig.Store();
        Assert.IsTrue(shop.Lapsing, "the lapse is decided on the copy's tick");
        rig.StoreRent();
        Assert.IsTrue(shop.IsLapsed, "the lapse is stored; " + rig.Log.Problems);
        return shop;
    }

    [TestMethod]
    public void ABoothOutsideAMarketCopyIsNotRented()
    {
        using var rig = new Rig(MarketPlayfield);
        Assert.AreEqual(PlayerShopResult.NotAvailable, rig.Act(rig.Owner, PlayerShopAction.Rent, price: rig.Rules.RentCost));
        rig.Store();
        Assert.AreEqual(StartCash, rig.Cash(rig.Owner));
        Assert.AreEqual(0, rig.Db.Shops.Count);
    }

    [TestMethod]
    public void RentingPaysTheFirstPeriodAndTheOwnerIsShownTheRent()
    {
        using var rig = new Rig();
        rig.RentA();
        PlayerShop shop = rig.ShopA;
        Assert.AreEqual(rig.Now.ToUnixTimeSeconds() + Period(rig), shop.PaidUntil);

        Assert.IsTrue(rig.A.TryUse(rig.Owner));
        PlayerShopRentMessage rent = rig.Sent<PlayerShopRentMessage>(rig.Owner).Last();
        Assert.AreEqual(rig.Rules.RentCost, rent.Rent);
        Assert.AreEqual(Period(rig), rent.PeriodSeconds);
        Assert.AreEqual(Period(rig), rent.PaidSeconds);
        Assert.AreEqual(Period(rig) * rig.Rules.MaxPrepaidPeriods, rent.MaxPaidSeconds);
        Assert.IsFalse(rent.Lapsed);
        Assert.IsTrue(rig.A.TryUse(rig.Buyer));
        Assert.IsFalse(rig.Sent<PlayerShopRentMessage>(rig.Buyer).Any(), "only the owner is shown the rent");
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>Rent is the owner's to pay: a full balance does not keep the shop open, and none of it is taken.</summary>
    [TestMethod]
    public void AShopWhosePaidTimeRunsOutClosesHoweverMuchItsBalanceHolds()
    {
        using var rig = new Rig();
        rig.RentA();
        int balance = 3 * rig.Rules.RentCost;
        BuyA(rig, StockA(rig, Sword, balance));
        Item kept = StockA(rig, Shield, 50, slot: 0x42);

        PlayerShop shop = Lapse(rig);

        Assert.AreEqual(balance, shop.Balance, "no rent comes out of the sales");
        Assert.AreEqual(balance, rig.Db.Shops[shop.ShopId].Balance);
        Assert.AreSame(kept, shop.Listings.Values.Single().Item);
        Assert.IsFalse(rig.Shops.TryGetShop(PlayfieldId, TerminalA, out _), "its booth is free");
        rig.AssertStorageMatchesMemory();

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Withdraw, price: 0, terminal: rig.B));
        rig.Store();
        Assert.AreEqual(StartCash - rig.Rules.RentCost + balance, rig.Cash(rig.Owner), "the owner takes every credit back");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void ARentPaidByTheOwnerKeepsTheShopOpenAnotherPeriod()
    {
        using var rig = new Rig();
        rig.RentA();
        PlayerShop shop = rig.ShopA;
        long paid = shop.PaidUntil;
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
        rig.Store();

        rig.Now = DateTimeOffset.FromUnixTimeSeconds(paid);
        rig.Store();
        rig.StoreRent();
        Assert.IsFalse(shop.IsLapsed || shop.Lapsing);
        rig.PassDue(shop);
        rig.Store();
        rig.StoreRent();
        Assert.IsTrue(shop.IsLapsed, "and no longer");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AShopThatCannotPayItsRentLapsesFreesItsBoothAndKeepsItsItemsAndCredits()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        BuyA(rig, StockA(rig, Shield, 50, slot: 0x42));
        PlayerShop shop = rig.ShopA;
        rig.PassDue(shop);
        rig.Store();
        Assert.IsTrue(shop.Lapsing);
        PlayerShopListing listing = shop.Listings.Values.Single();
        Assert.AreEqual(PlayerShopResult.Busy, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: listing.Slot, item: sword.InstanceId, price: 777),
            "nothing is bought from a shop while it lapses");

        rig.StoreRent();
        Assert.IsTrue(shop.IsLapsed);
        Assert.IsFalse(rig.Shops.TryGetShop(PlayfieldId, TerminalA, out _), "its booth is free");
        Assert.IsTrue(rig.Sent<PlayerShopNameMessage>(rig.Other).Last(m => m.Terminal.Instance == TerminalA).ShopName.Length == 0, "the booth's label clears");
        rig.AssertStorageMatchesMemory();

        // Someone else rents the freed booth.
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Rent, price: rig.Rules.RentCost));
        rig.Store();

        // The owner sees their closed shop at any free booth, and may only reclaim it or reopen it.
        Assert.IsTrue(rig.B.TryUse(rig.Owner));
        PlayerShopViewMessage view = rig.LastView(rig.Owner);
        Assert.AreEqual(PlayerShopState.Lapsed, view.State);
        Assert.AreEqual(sword.InstanceId, view.Items.Single().ItemInstance);
        Assert.AreEqual(50, view.Balance);
        Assert.IsTrue(rig.Sent<PlayerShopRentMessage>(rig.Owner).Last().Lapsed);
        Assert.IsTrue(rig.B.TryUse(rig.Other));
        Assert.AreEqual(PlayerShopState.ForRent, rig.LastView(rig.Other).State, "nobody else sees a closed shop");
        rig.Give(rig.Owner, 0x43, 1002);
        Assert.AreEqual(PlayerShopResult.Lapsed, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x43, price: 10, terminal: rig.B));
        Assert.AreEqual(PlayerShopResult.Lapsed, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost, terminal: rig.B));
        Assert.AreEqual(PlayerShopResult.AlreadyOwnShop, rig.Act(rig.Owner, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.B));

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Unstock, slot: listing.Slot, item: sword.InstanceId, terminal: rig.B));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Withdraw, price: 0, terminal: rig.B));
        rig.Store();
        Assert.IsTrue(rig.Owner.Inventory.Inventory.Content.Values.Contains(sword), "the item came back, the same instance");
        Assert.AreEqual(StartCash - rig.Rules.RentCost + 50, rig.Cash(rig.Owner));
        rig.AssertStorageMatchesMemory();

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Abandon, terminal: rig.B));
        rig.Store();
        Assert.IsFalse(rig.Shops.TryGetShopOf(rig.Owner, out _));
        Assert.IsFalse(rig.Shops.TryGetShopById(shop.ShopId, out _));
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void ReopeningALapsedShopAtAFreeBoothTakesOneRentAndBringsItsItems()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = StockA(rig, Sword, 777);
        PlayerShop shop = Lapse(rig);

        Assert.AreEqual(PlayerShopResult.Changed, rig.Act(rig.Owner, PlayerShopAction.Reopen, price: rig.Rules.RentCost - 1, terminal: rig.B));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Reopen, price: rig.Rules.RentCost, terminal: rig.B));
        Assert.AreEqual(StartCash - 2 * rig.Rules.RentCost, rig.Cash(rig.Owner));
        Assert.AreEqual(PlayerShopResult.NotAvailable, rig.Act(rig.Owner, PlayerShopAction.Reopen, price: rig.Rules.RentCost, terminal: rig.B),
            "a second reopen never charges again");
        rig.Store();

        Assert.IsTrue(rig.Shops.TryGetShop(PlayfieldId, TerminalB, out PlayerShop reopened));
        Assert.AreSame(shop, reopened);
        Assert.IsFalse(shop.IsLapsed || shop.Opening);
        Assert.AreEqual(rig.Now.ToUnixTimeSeconds() + Period(rig), shop.PaidUntil);
        Assert.AreSame(sword, shop.Listings.Values.Single().Item);
        Assert.IsTrue(rig.B.TryUse(rig.Buyer));
        Assert.AreEqual(PlayerShopState.Customer, rig.LastView(rig.Buyer).State);
        Assert.AreEqual(1, rig.LastView(rig.Buyer).Items.Count);
        Assert.AreEqual(StartCash - 2 * rig.Rules.RentCost, rig.Db.Cash[OwnerId]);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void ALapsedShopIsStillTheOwnersAfterARestart()
    {
        using var rig = new Rig();
        rig.RentA();
        StockA(rig, Sword, 777);
        PlayerShop shop = Lapse(rig);

        PlayerShopService reloaded = rig.NewService();
        reloaded.Start();
        Assert.IsTrue(reloaded.TryGetShopOf(rig.Owner, out PlayerShop loaded));
        Assert.IsTrue(loaded.IsLapsed);
        Assert.AreEqual(shop.ShopId, loaded.ShopId);
        Assert.AreEqual(1, loaded.Count);
        Assert.AreEqual(shop.PaidUntil, loaded.PaidUntil);
        Assert.IsFalse(reloaded.TryGetShop(PlayfieldId, TerminalA, out _));
    }

    [TestMethod]
    public void PayingAheadStopsAtTheMostPeriodsAllowed()
    {
        using var rig = new Rig();
        rig.RentA();
        PlayerShop shop = rig.ShopA;
        for (int paid = 1; paid < rig.Rules.MaxPrepaidPeriods; paid++)
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
        Assert.AreEqual(PlayerShopResult.PaidAhead, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
        Assert.AreEqual(PlayerShopResult.NotOwner, rig.Act(rig.Buyer, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
        rig.Store();
        Assert.AreEqual(rig.Now.ToUnixTimeSeconds() + (long)Period(rig) * rig.Rules.MaxPrepaidPeriods, shop.PaidUntil);
        Assert.AreEqual(StartCash - rig.Rules.RentCost * rig.Rules.MaxPrepaidPeriods, rig.Cash(rig.Owner));
        Assert.AreEqual(StartCash, rig.Cash(rig.Buyer));
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// The rent writer and the owner's lane store independently: a payment or withdrawal still on its way holds the lapse
    /// off until it is stored, so the lapse never overtakes it and no credit is made or lost.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AnOwnersPaymentOrWithdrawalOnItsWayIsStoredBeforeAnyLapse(bool pays)
    {
        using var rig = new Rig();
        rig.RentA();
        int rent = rig.Rules.RentCost;
        BuyA(rig, StockA(rig, Sword, 2 * rent + 7));
        PlayerShop shop = rig.ShopA;
        rig.Now = DateTimeOffset.FromUnixTimeSeconds(shop.PaidUntil - 1);
        Assert.AreEqual(PlayerShopResult.Done, pays
            ? rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rent)
            : rig.Act(rig.Owner, PlayerShopAction.Withdraw, price: 0));

        rig.Now += TimeSpan.FromSeconds(1);
        rig.Store();
        rig.StoreRent();
        rig.Store();
        rig.StoreRent();

        Assert.AreEqual(!pays, shop.IsLapsed);
        Assert.IsFalse(shop.Locked, rig.Log.Problems);
        Assert.IsFalse(rig.Owner.IsPersistenceQuarantined);
        rig.AssertStorageMatchesMemory();
        long credits = (long)rig.Cash(rig.Owner) + rig.Cash(rig.Buyer) + shop.Balance;
        Assert.AreEqual(2L * StartCash - (pays ? 2 : 1) * rent, credits, "only rent the owner paid left the players' hands");
    }

    [TestMethod]
    public void ARefusedLapseLocksTheShopUntilItIsReadBackFromStorage()
    {
        using var rig = new Rig();
        rig.RentA();
        BuyA(rig, StockA(rig, Sword, 7));
        PlayerShop shop = rig.ShopA;
        int refusals = 1;
        rig.Db.RefuseRent = _ => refusals-- > 0;

        rig.PassDue(shop);
        rig.Store();
        Assert.IsTrue(rig.Shops.RentWritesIdle().Wait(TimeSpan.FromSeconds(10)));
        Assert.AreNotEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Withdraw, price: 0),
            "nothing is withdrawn until the shop is read back");

        // The tick learns the lapse was refused, reads the shop back, and lapses it again.
        rig.Shops.Tick(rig.World);
        StringAssert.Contains(rig.Log.Problems, "rent Lapse was not stored");
        rig.StoreRent();
        Assert.IsFalse(shop.Locked, rig.Log.Problems);
        Assert.IsTrue(shop.IsLapsed);
        Assert.AreEqual(7, shop.Balance);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void TheMarketDoorTakesAnOwnerToTheirShopsCopyAndANewcomerToTheFirstCopyWithAFreeBooth()
    {
        var market = new PlayerMarkets.Market(MarketPlayfield, TerminalA, new[] { TerminalA, TerminalB });
        using var rig = new Rig();
        Assert.IsTrue(rig.Shops.TryChooseMarketCopy(rig.Other, market, out int copy));
        Assert.AreEqual(PlayfieldId, copy, "an empty market opens its first copy");

        rig.RentA();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.B));
        rig.Store();
        Assert.IsTrue(rig.Shops.TryChooseMarketCopy(rig.Other, market, out copy));
        Assert.AreEqual(PlayfieldId + 1, copy, "every booth in the first copy is rented");
        Assert.IsTrue(rig.Shops.TryChooseMarketCopy(rig.Owner, market, out copy));
        Assert.AreEqual(PlayfieldId, copy, "an owner goes to their own shop's copy");

        // A shop whose rent is due and that cannot pay it is about to free its booth.
        rig.PassDue(rig.ShopA);
        Assert.IsTrue(rig.Shops.TryChooseMarketCopy(rig.Other, market, out copy));
        Assert.AreEqual(PlayfieldId, copy);
        Lapse(rig);
        Assert.IsTrue(rig.Shops.TryChooseMarketCopy(rig.Owner, market, out copy));
        Assert.AreEqual(PlayfieldId, copy, "the owner of a lapsed shop goes where a booth is free to reopen it");
        rig.StoreRent();
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AMarketSearchFindsStoredListingsByNameAndHidesPendingOnes()
    {
        using var rig = new Rig();
        rig.Names.Names[Sword] = "Sword of Testing";
        rig.Names.Names[Shield] = "Shield";
        PlayerMarketTerminal terminal = rig.MarketTerminal(unchecked((int)0xC0050320), new Vector3(101, 10, 101));
        Assert.IsTrue(terminal.TryUse(rig.Buyer));
        PlayerMarketOpenMessage open = rig.Sent<PlayerMarketOpenMessage>(rig.Buyer).Single();
        Assert.AreEqual(PlayerMarketResultsMessage.MaxEntries, open.PageSize);

        rig.RentA();
        Item sword = StockA(rig, Sword, 1234);
        rig.Give(rig.Owner, 0x42, Shield);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x42, price: 99));
        rig.Shops.Tick(rig.World);

        rig.Shops.Search(rig.Buyer, new PlayerMarketSearchMessage { Identity = rig.Buyer.Identity, Terminal = terminal.Identity, Text = "sword" });
        PlayerMarketResultsMessage results = rig.Sent<PlayerMarketResultsMessage>(rig.Buyer).Last();
        Assert.AreEqual(1, results.Total);
        PlayerMarketEntry entry = results.Entries.Single();
        Assert.AreEqual((rig.ShopA.ShopId, "Owner's Shop", "Owner", Sword, 1234), (entry.ShopId, entry.ShopName, entry.OwnerName, entry.LowId, entry.Price));

        rig.Shops.Search(rig.Other, new PlayerMarketSearchMessage { Identity = rig.Other.Identity, Terminal = terminal.Identity, Text = "shield" });
        Assert.AreEqual(0, rig.Sent<PlayerMarketResultsMessage>(rig.Other).Last().Total, "a listing whose stock is not stored is not offered");
        rig.Store();
        rig.Shops.Search(rig.Owner, new PlayerMarketSearchMessage { Identity = rig.Owner.Identity, Terminal = terminal.Identity, Text = "" });
        Assert.AreEqual(2, rig.Sent<PlayerMarketResultsMessage>(rig.Owner).Last().Total);

        rig.Shops.Search(rig.Buyer, new PlayerMarketSearchMessage { Identity = rig.Buyer.Identity, Terminal = terminal.Identity, Text = "<font>" });
        Assert.AreEqual(PlayerMarketResult.BadText, rig.Sent<PlayerMarketResultMessage>(rig.Buyer).Last().Result);
        Assert.AreSame(sword, rig.ShopA.Listings.Values.Single(l => l.Item.LowId == Sword).Item);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AMarketSearchFiltersByItemTypeQualityAndPrice()
    {
        const int Polish = 1002;
        using var rig = new Rig();
        rig.Names.Names[Sword] = "Sword of Testing";
        rig.Names.Names[Shield] = "Shield";
        rig.Names.Names[Polish] = "Sword Polish";
        rig.Names.Classes[Sword] = AORebirth.Enums.ItemClass.Weapon;
        rig.Names.Classes[Shield] = AORebirth.Enums.ItemClass.Armor;
        PlayerMarketTerminal terminal = rig.MarketTerminal(unchecked((int)0xC0050320), new Vector3(101, 10, 101));

        rig.RentA();
        rig.Give(rig.Owner, 0x41, Sword, quality: 100);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 1234));
        rig.Give(rig.Owner, 0x42, Shield, quality: 50);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x42, price: 99));
        rig.Give(rig.Owner, 0x43, Polish, quality: 200);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x43, price: 50000));
        rig.Store();
        rig.Shops.Tick(rig.World);

        // Each search is a fresh searcher: one player may search only every half second.
        int next = 900100;
        int[] Find(string text = "", int itemClass = PlayerMarketSearchMessage.AnyItemClass, int minQl = 0, int maxQl = 0, int minPrice = 0,
            int maxPrice = 0)
        {
            Player searcher = rig.Online(next, "Searcher" + next++);
            rig.Shops.Search(searcher, new PlayerMarketSearchMessage
            {
                Identity = searcher.Identity, Terminal = terminal.Identity, Text = text, ItemClass = itemClass,
                MinQuality = minQl, MaxQuality = maxQl, MinPrice = minPrice, MaxPrice = maxPrice
            });
            PlayerMarketResultsMessage results = rig.Sent<PlayerMarketResultsMessage>(searcher).Last();
            Assert.AreEqual(results.Entries.Count, results.Total);
            return results.Entries.Select(e => e.LowId).OrderBy(i => i).ToArray();
        }

        CollectionAssert.AreEqual(new[] { Sword, Shield, Polish }, Find(), "no filters: everything");
        CollectionAssert.AreEqual(new[] { Sword }, Find(itemClass: (int)AORebirth.Enums.ItemClass.Weapon));
        CollectionAssert.AreEqual(new[] { Polish }, Find(itemClass: (int)AORebirth.Enums.ItemClass.Misc), "an item without a class is Misc");
        CollectionAssert.AreEqual(new int[0], Find(itemClass: (int)AORebirth.Enums.ItemClass.Implant));
        CollectionAssert.AreEqual(new[] { Sword }, Find(minQl: 100, maxQl: 150), "the QL range holds both ends");
        CollectionAssert.AreEqual(new[] { Sword, Polish }, Find(minQl: 100), "a highest QL of 0 has no upper limit");
        CollectionAssert.AreEqual(new[] { Shield }, Find(maxQl: 99));
        CollectionAssert.AreEqual(new[] { Sword }, Find(minPrice: 100, maxPrice: 1234));
        CollectionAssert.AreEqual(new[] { Shield }, Find(maxPrice: 99));
        CollectionAssert.AreEqual(new[] { Sword, Shield, Polish }, Find(minQl: -5, minPrice: -1, maxPrice: -1), "negative limits are none");
        CollectionAssert.AreEqual(new int[0], Find(minQl: 150, maxQl: 100), "a range that is empty finds nothing");
        CollectionAssert.AreEqual(new[] { Polish }, Find(text: "sword", itemClass: (int)AORebirth.Enums.ItemClass.Misc), "name and type together");
        CollectionAssert.AreEqual(new[] { Sword }, Find(text: "sword", minPrice: 1000, maxPrice: 2000), "name and price together");

        Assert.AreEqual(3, rig.ShopA.Listings.Count, "searching changes nothing");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AMarketSearchHasAClusterTypeAndKeepsSymbiantsWithImplants()
    {
        const int Implant = 1011, Symbiant = 1012, Cluster = 1013, Terminal = 1014, Misc = 1015;
        using var rig = new Rig();
        rig.Names.Names[Implant] = "Right-Wrist Implant: Sneak Atck, Bright";
        rig.Names.Names[Symbiant] = "Active Ocular Symbiant, Artillery Unit Aban";
        rig.Names.Names[Cluster] = "Melee Ener Cluster - Faded (Right-Wrist)";
        rig.Names.Names[Terminal] = "Bright Nano Clusters - Basic";
        rig.Names.Names[Misc] = "Sword Polish";
        // The item data gives implants and symbiants ItemClass Implant (3), and clusters no class at all (Misc).
        rig.Names.Classes[Implant] = AORebirth.Enums.ItemClass.Implant;
        rig.Names.Classes[Symbiant] = AORebirth.Enums.ItemClass.Implant;
        PlayerMarketTerminal terminal = rig.MarketTerminal(unchecked((int)0xC0050320), new Vector3(101, 10, 101));

        rig.RentA();
        int slot = 0x41;
        foreach (int item in new[] { Implant, Symbiant, Cluster, Terminal, Misc })
        {
            rig.Give(rig.Owner, slot, item);
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: slot++, price: 100));
        }
        rig.Store();
        rig.Shops.Tick(rig.World);

        int next = 900200;
        int[] Find(int itemClass, string text = "")
        {
            Player searcher = rig.Online(next, "Searcher" + next++);
            rig.Shops.Search(searcher, new PlayerMarketSearchMessage
            {
                Identity = searcher.Identity, Terminal = terminal.Identity, Text = text, ItemClass = itemClass
            });
            PlayerMarketResultsMessage results = rig.Sent<PlayerMarketResultsMessage>(searcher).Last();
            return results.Entries.Select(e => e.LowId).OrderBy(i => i).ToArray();
        }

        CollectionAssert.AreEqual(new[] { Implant, Symbiant }, Find((int)AORebirth.Enums.ItemClass.Implant), "symbiants search as implants");
        CollectionAssert.AreEqual(new[] { Cluster }, Find(PlayerMarketTerminal.ClusterSearchClass), "a graded implant cluster, not a cluster-named misc item");
        CollectionAssert.AreEqual(new[] { Terminal, Misc }, Find((int)AORebirth.Enums.ItemClass.Misc), "clusters leave Misc");
        CollectionAssert.AreEqual(new[] { Cluster }, Find(PlayerMarketTerminal.ClusterSearchClass, "melee"), "name and cluster type together");
        CollectionAssert.AreEqual(new[] { Implant, Symbiant, Cluster, Terminal, Misc }, Find(PlayerMarketSearchMessage.AnyItemClass));

        Assert.AreEqual(5, rig.ShopA.Listings.Count, "searching changes nothing");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AMarketSearchForgivesTyposWordOrderAndAbbreviationsAndListsCloserMatchesFirst()
    {
        const int Symbiant = 1021, Cluster = 1022, Sword = 1023, Sward = 1024, Shield = 1025, NanoCluster = 1026, NanoResist = 1027;
        using var rig = new Rig();
        rig.Names.Names[Symbiant] = "Active Ocular Symbiant, Artillery Unit Aban";
        rig.Names.Names[Cluster] = "Melee Ener Cluster - Faded (Right-Wrist)";
        rig.Names.Names[Sword] = "Sword of Testing";
        rig.Names.Names[Sward] = "Sward Polish";
        rig.Names.Names[Shield] = "Shield";
        rig.Names.Names[NanoCluster] = "The Bright NanoCluster";
        rig.Names.Names[NanoResist] = "Bright Nano Resist";
        PlayerMarketTerminal terminal = rig.MarketTerminal(unchecked((int)0xC0050320), new Vector3(101, 10, 101));

        rig.RentA();
        int slot = 0x41;
        foreach (int item in new[] { Symbiant, Cluster, Sword, Sward, Shield, NanoCluster, NanoResist })
        {
            rig.Give(rig.Owner, slot, item);
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: slot++, price: 100));
        }
        rig.Store();
        rig.Shops.Tick(rig.World);

        int next = 900300;
        int[] Find(string text)
        {
            Player searcher = rig.Online(next, "Searcher" + next++);
            rig.Shops.Search(searcher, new PlayerMarketSearchMessage { Identity = searcher.Identity, Terminal = terminal.Identity, Text = text });
            PlayerMarketResultsMessage results = rig.Sent<PlayerMarketResultsMessage>(searcher).Last();
            Assert.AreEqual(results.Entries.Count, results.Total);
            return results.Entries.Select(e => e.LowId).ToArray();
        }

        CollectionAssert.AreEqual(new[] { Symbiant }, Find("symbaint"), "two letters swapped");
        CollectionAssert.AreEqual(new[] { Symbiant }, Find("artilery"), "a letter left out");
        CollectionAssert.AreEqual(new[] { Symbiant }, Find("simbiant ocular"), "a wrong letter, words in any order");
        CollectionAssert.AreEqual(new[] { Symbiant }, Find("symb"), "the start of a word");
        CollectionAssert.AreEqual(new[] { Symbiant }, Find("ocular active"), "words in any order");
        CollectionAssert.AreEqual(new[] { Cluster }, Find("melee energy cluster"), "the item data's abbreviation of a whole word");
        CollectionAssert.AreEqual(new[] { Cluster }, Find("right wrist faded"));
        CollectionAssert.AreEqual(new[] { Shield }, Find("shild"));
        CollectionAssert.AreEqual(new[] { Sword, Sward }, Find("sword"), "the exact name before the near one, though Sward sorts first");
        CollectionAssert.AreEqual(new[] { Sword }, Find("sword testing"), "every word has to match");
        CollectionAssert.AreEqual(new int[0], Find("swd"), "a short word gets no typos");
        CollectionAssert.AreEqual(new int[0], Find("ocular dragon"));
        CollectionAssert.AreEqual(new[] { NanoCluster, NanoResist }, Find("bright nanoclster"),
            "one typo before an abbreviation (Nano), though Bright Nano Resist sorts first");

        Assert.AreEqual(7, rig.ShopA.Listings.Count, "searching changes nothing");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void TravelIsRefusedOutOfReachOrToAShopThatIsNotOpen()
    {
        using var rig = new Rig();
        PlayerMarketTerminal near = rig.MarketTerminal(unchecked((int)0xC0050320), new Vector3(101, 10, 101));
        PlayerMarketTerminal far = rig.MarketTerminal(unchecked((int)0xC0060320), new Vector3(300, 10, 300));
        rig.RentA();
        StockA(rig, Sword, 1234);
        int shopId = rig.ShopA.ShopId;

        PlayerMarketResult Travel(PlayerMarketTerminal terminal, int shop)
        {
            rig.Shops.Travel(rig.Buyer, new PlayerMarketTravelMessage { Identity = rig.Buyer.Identity, Terminal = terminal.Identity, ShopId = shop });
            return rig.Sent<PlayerMarketResultMessage>(rig.Buyer).Last().Result;
        }

        Assert.AreEqual(PlayerMarketResult.TooFar, Travel(far, shopId));
        Assert.AreEqual(PlayerMarketResult.ShopGone, Travel(near, 424242));
        Assert.AreEqual(PlayerMarketResult.Done, Travel(near, shopId), "already in the shop's copy: nothing to do");
        Assert.AreSame(rig.World, rig.Buyer.Playfield);
        Lapse(rig);
        Assert.AreEqual(PlayerMarketResult.ShopGone, Travel(near, shopId), "a lapsed shop is not open");
        Assert.AreEqual(0, rig.Buyer.Stats.GetOrZero(CharacterStat.ExternalDoorInstance), "a refused travel records no way back");
    }

    [TestMethod]
    public void AnOwnerIsWarnedAtLoginWhenTheirShopLapsedOrItsRentIsDueUnpaid()
    {
        using var rig = new Rig();
        rig.RentA();
        BuyA(rig, StockA(rig, Sword, 3 * rig.Rules.RentCost));
        int Warnings() => rig.Sent<FormatFeedbackMessage>(rig.Owner).Count();

        int before = Warnings();
        rig.Shops.SendNames(rig.Owner);
        Assert.AreEqual(before, Warnings(), "a shop paid up for the period is no news");

        rig.Now = DateTimeOffset.FromUnixTimeSeconds(rig.ShopA.PaidUntil - 3600);
        rig.Shops.SendNames(rig.Owner);
        Assert.IsTrue(Warnings() > before, "paid time about to run out, whatever the balance holds");
        int warned = Warnings();
        rig.Shops.SendNames(rig.Owner);
        Assert.AreEqual(warned, Warnings(), "warned at most hourly");

        Lapse(rig);
        rig.Now = rig.Now.AddHours(2);
        rig.Shops.SendNames(rig.Owner);
        Assert.IsTrue(Warnings() > warned, "a lapsed shop's owner is told where to reclaim it");
    }
}
