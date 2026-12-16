namespace ZoneEngine_New.Tests;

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
