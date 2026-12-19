namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.PlayerShops;

/// <summary>
/// What a shop sold, on its owner's path: a sale stored in the buyer's lane tells an online owner at once, an owner who
/// was away is told at their next login, each sale is told once, and the owner pages through the shop's kept sales at its
/// booth. Only stored sales are ever told or shown, and the history is bounded in storage and in memory.
/// </summary>
public sealed partial class PlayerShopTests
{
    [TestMethod]
    public void AnOnlineOwnerIsToldWhatSoldOnceTheSaleIsStored()
    {
        using var rig = new Rig();
        rig.Names.Names[1000] = "Sword of Testing";
        rig.RentA();
        Item sword = rig.Give(rig.Owner, 0x41, 1000, stack: 3, quality: 120);
        rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 250_000);
        rig.Store();

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: 0, item: sword.InstanceId, price: 250_000));
        Assert.AreEqual(0, SoldLines(rig).Length, "nothing is told before the sale is stored");
        Assert.AreEqual(0, rig.ShopA.Sales.Count, "nothing is in the history before the sale is stored");

        rig.Store();
        string told = SoldLines(rig).Single();
        StringAssert.Contains(told, "Your shop \"Owner's Shop\" sold 3x Sword of Testing (QL 120) to Buyer for 250,000 credits");
        PlayerShopSaleRecord sale = rig.ShopA.Sales.Single();
        Assert.AreEqual((BuyerId, "Buyer", 1000, 120, 3, 250_000), (sale.BuyerId, sale.BuyerName, sale.LowId, sale.Quality, sale.StackCount, sale.Price));
        Assert.IsTrue(rig.Db.Sales.Single().Notified, "the told sale is marked told");

        // Later ticks, another sale's claim and a relog never tell it again.
        rig.Store();
        rig.Shops.OnPlayerRegistered(rig.Owner);
        Assert.AreEqual(1, SoldLines(rig).Length);
        Assert.AreEqual(0, SoldLines(rig, rig.Buyer).Length, "the buyer is not told of the owner's sale");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AnOwnerWhoWasAwayIsToldAtTheirNextLoginOnce()
    {
        using var rig = new Rig();
        rig.Names.Names[1000] = "Sword of Testing";
        rig.RentA();
        var items = new List<Item>();
        for (int i = 0; i < 7; i++)
        {
            items.Add(rig.Give(rig.Owner, 0x41 + i, 1000));
            rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41 + i, price: 1_000 + i);
        }
        rig.Store();

        rig.Offline.Add(OwnerId);
        rig.Offline.Add(AltId); // Nobody of the account is online to tell.
        foreach (PlayerShopListing listing in rig.ShopA.Listings.Values.ToArray())
        {
            rig.Now = rig.Now.AddSeconds(1);
            Assert.AreEqual(PlayerShopResult.Done,
                rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: listing.Slot, item: listing.Item.InstanceId, price: listing.Price));
            rig.Store();
        }
        Assert.AreEqual(0, SoldLines(rig).Length, "an owner who is away is not told");
        Assert.IsTrue(rig.Db.Sales.All(row => !row.Notified));

        rig.Offline.Remove(OwnerId);
        rig.Shops.OnPlayerRegistered(rig.Owner);
        string[] told = SoldLines(rig);
        Assert.AreEqual(1, told.Length, "one summary line, then the newest sales one by one");
        StringAssert.Contains(told[0], "While you were away, your shop \"Owner's Shop\" sold 7 items for 7,021 credits:");
        string text = Text(rig, rig.Owner);
        Assert.AreEqual(PlayerShopService.NoticeLines, text.Split('\n').Count(line => line.Contains("Sword of Testing (QL 100) to Buyer for", StringComparison.Ordinal)));
        StringAssert.Contains(text, "1,006 credits", "the newest sale is named");
        StringAssert.Contains(text, "and 2 more");
        Assert.IsTrue(rig.Db.Sales.All(row => row.Notified));

        // A second login, or an arrival from another instance, tells nothing again.
        int lines = Text(rig, rig.Owner).Length;
        rig.Shops.OnPlayerRegistered(rig.Owner);
        Assert.AreEqual(lines, Text(rig, rig.Owner).Length);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void ASaleThatIsNotStoredIsNeitherToldNorKept()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = rig.Give(rig.Owner, 0x41, 1000);
        rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 900);
        rig.Store();

        rig.Db.Refuse = batch => batch.PlayerShop?.Kind == PlayerShopWriteKind.Sale;
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: 0, item: sword.InstanceId, price: 900));
        rig.Store();
        Assert.IsTrue(rig.Buyer.IsPersistenceQuarantined);
        Assert.AreEqual(0, rig.Db.Sales.Count, "the refused sale left no row");
        Assert.AreEqual(0, rig.ShopA.Sales.Count, "nor a history entry");
        Assert.AreEqual(0, SoldLines(rig).Length, "nor a notice");
        rig.Db.Refuse = null;

        // The read-back shop sells it again: that sale, once, is what the owner hears and sees.
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Buy, slot: 0, item: sword.InstanceId, price: 900));
        rig.Store();
        Assert.AreEqual(1, SoldLines(rig).Length);
        StringAssert.Contains(SoldLines(rig)[0], "to Other for 900 credits");
        Assert.AreEqual(OtherId, rig.ShopA.Sales.Single().BuyerId);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void TheOwnerPagesThroughTheShopsSalesNewestFirst()
    {
        using var rig = new Rig();
        rig.RentA();
        const int Sold = PlayerShopService.HistoryPageSize + 2;
        for (int i = 0; i < Sold; i++)
        {
            rig.Give(rig.Owner, 0x41, 3000 + i);
            rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 100 + i);
            rig.Store();
        }
        for (int i = 0; i < Sold; i++)
        {
            PlayerShopListing listing = rig.ShopA.Listings.Values.Single(l => l.Price == 100 + i);
            Player buyer = i % 2 == 0 ? rig.Buyer : rig.Other;
            rig.Now = rig.Now.AddSeconds(1);
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(buyer, PlayerShopAction.Buy, slot: listing.Slot, item: listing.Item.InstanceId, price: listing.Price));
            rig.Store();
        }

        // Only the owner sees what the shop sold and to whom.
        Assert.AreEqual(PlayerShopResult.NotOwner, rig.Act(rig.Buyer, PlayerShopAction.History));
        Assert.AreEqual(0, rig.Sent<PlayerShopHistoryMessage>(rig.Buyer).Count());

        int views = rig.Sent<PlayerShopViewMessage>(rig.Owner).Count();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.History, slot: 0));
        PlayerShopHistoryMessage first = rig.Sent<PlayerShopHistoryMessage>(rig.Owner).Last();
        Assert.AreEqual((0, Sold, rig.Rules.SalesHistory), (first.Offset, first.Total, first.Kept));
        Assert.AreEqual(PlayerShopService.HistoryPageSize, first.Sales.Count);
        Assert.AreEqual(100 + Sold - 1, first.Sales[0].Price, "newest first");
        Assert.AreEqual(3000 + Sold - 1, first.Sales[0].LowId);
        Assert.AreEqual("Buyer", first.Sales[0].BuyerName);
        Assert.AreEqual((int)rig.Now.ToUnixTimeSeconds(), first.Sales[0].SoldAt);
        Assert.IsTrue(first.Sales.Zip(first.Sales.Skip(1)).All(pair => pair.First.SoldAt > pair.Second.SoldAt));
        Assert.AreEqual(views, rig.Sent<PlayerShopViewMessage>(rig.Owner).Count(), "a history page sends no view");

        // At once again: too fast, refused without a line in chat.
        Assert.AreEqual(PlayerShopResult.Busy, rig.Act(rig.Owner, PlayerShopAction.History, slot: PlayerShopService.HistoryPageSize));
        Thread.Sleep(300);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.History, slot: PlayerShopService.HistoryPageSize));
        PlayerShopHistoryMessage second = rig.Sent<PlayerShopHistoryMessage>(rig.Owner).Last();
        Assert.AreEqual((PlayerShopService.HistoryPageSize, 2), (second.Offset, second.Sales.Count));
        Assert.AreEqual(100, second.Sales[^1].Price, "the oldest sale is last");

        Thread.Sleep(300);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.History, slot: int.MaxValue));
        PlayerShopHistoryMessage past = rig.Sent<PlayerShopHistoryMessage>(rig.Owner).Last();
        Assert.AreEqual((Sold, 0), (past.Offset, past.Sales.Count), "past the end is an empty page");
        Thread.Sleep(300);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.History, slot: -5));
        Assert.AreEqual(0, rig.Sent<PlayerShopHistoryMessage>(rig.Owner).Last().Offset, "a negative offset reads from the newest");

        // A restart reads the same history back from storage.
        PlayerShopService reloaded = rig.NewService();
        reloaded.Start();
        Assert.IsTrue(reloaded.TryGetShop(PlayfieldId, TerminalA, out PlayerShop shop));
        CollectionAssert.AreEqual(rig.ShopA.Sales.ToList(), shop.Sales.ToList());
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AShopKeepsOnlyItsNewestSalesAndGivingItUpDeletesThem()
    {
        var settings = new GameplaySettings { PlayerShops = new GameplayPlayerShops { SalesHistory = 3 } };
        using var rig = new Rig(settings: settings);
        rig.RentA();
        for (int i = 0; i < 5; i++)
        {
            Item item = rig.Give(rig.Owner, 0x41, 4000 + i);
            rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 10 + i);
            rig.Store();
            rig.Now = rig.Now.AddSeconds(1);
            Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: rig.ShopA.Listings.Keys.Single(),
                item: item.InstanceId, price: 10 + i));
            rig.Store();
        }
        CollectionAssert.AreEqual(new[] { 14, 13, 12 }, rig.ShopA.Sales.Select(sale => sale.Price).ToArray(), "the newest three, newest first");
        CollectionAssert.AreEquivalent(new[] { 12, 13, 14 }, rig.Db.Sales.Select(row => row.Sale.Price).ToArray(), "storage pruned the same");
        rig.AssertStorageMatchesMemory();

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Withdraw));
        rig.Store();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Abandon));
        rig.Store();
        Assert.AreEqual(0, rig.Db.Sales.Count, "the given-up shop's sales are gone");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void TheOwnerOfALapsedShopStillSeesWhatItSold()
    {
        using var rig = new Rig();
        rig.RentA();
        Item sword = rig.Give(rig.Owner, 0x41, 1000);
        rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 500);
        rig.Store();
        rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: 0, item: sword.InstanceId, price: 500);
        rig.Store();

        // Its balance cannot pay the rent: it lapses, and its owner comes back to the free booth.
        PlayerShop shop = rig.ShopA;
        rig.PassDue(shop);
        rig.Shops.Tick(rig.World);
        rig.StoreRent();
        Assert.IsTrue(shop.IsLapsed);
        Assert.IsTrue(rig.A.TryUse(rig.Owner));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.History));
        Assert.AreEqual(500, rig.Sent<PlayerShopHistoryMessage>(rig.Owner).Last().Sales.Single().Price);
        rig.AssertStorageMatchesMemory();
    }

    static string Text(Rig rig, Player player) => string.Join("\n", rig.Sent<FormatFeedbackMessage>(player).Select(m => m.Message));

    /// <summary>The chat lines telling of a sale (one per notice).</summary>
    static string[] SoldLines(Rig rig, Player? player = null)
        => rig.Sent<FormatFeedbackMessage>(player ?? rig.Owner).Select(m => m.Message).Where(m => m.Contains(" sold ", StringComparison.Ordinal)).ToArray();
}
