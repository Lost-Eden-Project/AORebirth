namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.PlayerShops;

/// <summary>
/// A shop belongs to the renter's login account: every character of the account runs it and is told of its sales, none
/// of them buys from it, and the account has one shop however many characters try to rent (in memory and in storage,
/// as another zone instance's rent). A shop rented by a character before accounts is only emptied and given up.
/// </summary>
public sealed partial class PlayerShopTests
{
    [TestMethod]
    public void AnotherCharacterOfTheAccountRunsTheShop()
    {
        using var rig = new Rig();
        rig.Names.Names[1000] = "Sword of Testing";
        rig.RentA();
        Assert.AreEqual(OwnerAccount, rig.Db.Shops[rig.ShopA.ShopId].Account, "the row holds the renter's account");
        Assert.AreEqual(OwnerId, rig.Db.Shops[rig.ShopA.ShopId].OwnerId, "the renting character stays the label's name");

        Assert.IsTrue(rig.A.TryUse(rig.Alt));
        Assert.AreEqual(PlayerShopState.Owner, rig.LastView(rig.Alt).State, "another character of the account sees its own shop");
        Assert.IsTrue(rig.A.TryUse(rig.Buyer));
        Assert.AreEqual(PlayerShopState.Customer, rig.LastView(rig.Buyer).State);

        Item sword = rig.Give(rig.Alt, 0x41, 1000);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Stock, slot: 0x41, price: 500));
        rig.Store();
        PlayerShopListing listing = rig.ShopA.Listings.Values.Single();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.SetPrice, slot: listing.Slot, item: sword.InstanceId, price: 700));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Rename, name: "Family Business"));
        rig.Store();
        Assert.AreEqual("Family Business", rig.Db.Shops[rig.ShopA.ShopId].Name);

        Assert.AreEqual(PlayerShopResult.NotOwner, rig.Act(rig.Alt, PlayerShopAction.Buy, slot: listing.Slot, item: sword.InstanceId, price: 700),
            "nobody buys from their own account's shop");
        Assert.AreEqual(PlayerShopResult.NotOwner, rig.Act(rig.Owner, PlayerShopAction.Buy, slot: listing.Slot, item: sword.InstanceId, price: 700));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: listing.Slot, item: sword.InstanceId, price: 700));
        rig.Store();
        Assert.AreSame(sword, rig.Buyer.Inventory.Inventory.Content.Values.Single());
        StringAssert.Contains(SoldLines(rig).Single(), "Your shop \"Family Business\" sold");
        Assert.AreEqual(0, SoldLines(rig, rig.Alt).Length, "a sale is told once, to one character of the account");

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Withdraw, price: 0));
        rig.Store();
        Assert.AreEqual(StartCash + 700, rig.Cash(rig.Alt));
        Assert.AreEqual(0, rig.ShopA.Balance);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.History));
        Assert.AreEqual(PlayerShopResult.NotOwner, rig.Act(rig.Buyer, PlayerShopAction.History));
        rig.AssertStorageMatchesMemory();

        // The renter still runs it too: what one character of the account stocks, another takes back; either may give it up.
        Item spare = rig.Give(rig.Owner, 0x45, 1001);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x45, price: 50));
        rig.Store();
        PlayerShopListing spareListing = rig.ShopA.Listings.Values.Single();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Unstock, slot: spareListing.Slot, item: spare.InstanceId));
        rig.Store();
        Assert.AreSame(spare, rig.Alt.Inventory.Inventory.Content.Values.Single(), "the item came back to the character who took it, the same instance");
        Assert.AreEqual(0, rig.Owner.Inventory.Inventory.Content.Count);
        rig.AssertStorageMatchesMemory();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Abandon));
        rig.Store();
        Assert.IsFalse(rig.Shops.TryGetShopOf(rig.Owner, out _));
        Assert.IsFalse(rig.Shops.TryGetShopOf(rig.Alt, out _));
        Assert.AreEqual(0, rig.Db.Shops.Count);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AnAccountRentsOneShopHoweverManyCharactersTry()
    {
        using var rig = new Rig();
        rig.RentA();
        Assert.AreEqual(PlayerShopResult.AlreadyOwnShop, rig.Act(rig.Alt, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.B));
        Assert.AreEqual(StartCash, rig.Cash(rig.Alt), "a refused rent costs nothing");
        Assert.IsFalse(rig.Shops.TryGetShop(PlayfieldId, TerminalB, out _));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.B), "another account rents it");
        rig.Store();
        Assert.AreEqual(2, rig.Db.Shops.Count);
        rig.AssertStorageMatchesMemory();

        // A lapsed shop still counts: the account reopens it instead of renting another.
        Lapse(rig);
        Assert.AreEqual(PlayerShopResult.AlreadyOwnShop, rig.Act(rig.Alt, PlayerShopAction.Rent, price: rig.Rules.RentCost));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Reopen, price: rig.Rules.RentCost), "any character of the account reopens it");
        rig.Store();
        Assert.IsTrue(rig.Shops.TryGetShop(PlayfieldId, TerminalA, out PlayerShop reopened) && !reopened.IsLapsed);
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Two characters of one account rent on two zone instances at once: this instance's memory passes, the other's rent
    /// stores first, and storage's one-shop-per-account key refuses this one. The booth is released and nothing is charged.
    /// </summary>
    [TestMethod]
    public void ARentStoredByAnotherInstanceForTheAccountIsRefusedAndTheBoothReleased()
    {
        using var rig = new Rig();
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Rent, price: rig.Rules.RentCost));
        Assert.IsTrue(rig.ShopA.Opening);
        rig.Db.Shops[999_001] = new MemoryDb.ShopRow(AltId, PlayfieldId, TerminalB, "Alt's Shop", 0, rig.Now.ToUnixTimeSeconds() + 1000, OwnerAccount);
        rig.Store();

        Assert.IsTrue(rig.Owner.IsPersistenceQuarantined, "the refused rent reloads the renter from storage");
        Assert.IsFalse(rig.Shops.TryGetShop(PlayfieldId, TerminalA, out _), "the booth is for rent again once the claim is read back");
        Assert.AreEqual(1, rig.Db.Shops.Count, "storage holds the account's one shop");
        Assert.AreEqual(StartCash, rig.Db.Cash[OwnerId], "no rent was taken");
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Rent, price: rig.Rules.RentCost), "someone else can rent it");
        rig.Store();
        Assert.IsTrue(rig.Shops.TryGetShopOf(rig.Other, out PlayerShop shop) && !shop.Locked);
    }

    [TestMethod]
    public void ACharacterOfTheAccountIsToldOfSalesWhenTheRenterIsAway()
    {
        using var rig = new Rig();
        rig.Names.Names[1000] = "Sword of Testing";
        rig.RentA();
        Item first = rig.Give(rig.Owner, 0x41, 1000);
        Item second = rig.Give(rig.Owner, 0x42, 1000);
        rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x41, price: 100);
        rig.Act(rig.Owner, PlayerShopAction.Stock, slot: 0x42, price: 200);
        rig.Store();

        rig.Offline.Add(OwnerId);
        PlayerShopListing one = rig.ShopA.Listings.Values.Single(l => l.Item == first);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Buyer, PlayerShopAction.Buy, slot: one.Slot, item: first.InstanceId, price: 100));
        rig.Store();
        StringAssert.Contains(SoldLines(rig, rig.Alt).Single(), "Your shop \"Owner's Shop\" sold Sword of Testing (QL 100) to Buyer for 100 credits",
            "the character online is told at once");
        Assert.AreEqual(0, SoldLines(rig).Length);
        Assert.IsTrue(rig.Db.Sales.Single().Notified);

        rig.Offline.Add(AltId);
        PlayerShopListing two = rig.ShopA.Listings.Values.Single(l => l.Item == second);
        rig.Now = rig.Now.AddSeconds(1);
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Other, PlayerShopAction.Buy, slot: two.Slot, item: second.InstanceId, price: 200));
        rig.Store();
        Assert.AreEqual(1, SoldLines(rig, rig.Alt).Length, "nobody of the account is online to tell");
        Assert.IsFalse(rig.Db.Sales.Last().Notified);

        rig.Offline.Remove(AltId);
        rig.Shops.OnPlayerRegistered(rig.Alt);
        string[] told = SoldLines(rig, rig.Alt);
        Assert.AreEqual(2, told.Length);
        StringAssert.Contains(told[1], "While you were away, your shop \"Owner's Shop\" sold Sword of Testing (QL 100) to Other for 200 credits");
        Assert.IsTrue(rig.Db.Sales.All(row => row.Notified));
        rig.Offline.Remove(OwnerId);
        rig.Shops.OnPlayerRegistered(rig.Owner);
        Assert.AreEqual(0, SoldLines(rig).Length, "a sale is told once, whichever character of the account");
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// A shop rented by a character before shops were account-wide (its row holds no account; its migration lapsed it):
    /// only that character sees it, and only to take its items and credits back and give it up. Its account rents a shop of
    /// its own beside it. One that somehow still holds a booth loads locked.
    /// </summary>
    [TestMethod]
    public void AShopFromBeforeAccountsIsOnlyEmptiedAndGivenUp()
    {
        const int OldShop = 5000;
        const int OldItem = 650_001;
        using var rig = new Rig(seed: r =>
        {
            r.Names.Names[1000] = "Sword of Testing";
            r.Db.Shops[OldShop] = new MemoryDb.ShopRow(OwnerId, 0, 0, "Owner's Old Shop", 500, 1);
            r.Db.Seed(new ItemInstanceRecord
            {
                InstanceId = OldItem, ContainerType = (int)IdentityType.PlayerShopInventory, ContainerInstance = OldShop, ContainerPlacement = 0,
                LowId = 1000, HighId = 1000, Quality = 100, StackCount = 1, Source = ItemSource.Loot
            });
            r.Db.Prices[OldItem] = (OldShop, 123);
            r.Db.Shops[OldShop + 1] = new MemoryDb.ShopRow(OtherId, PlayfieldId, TerminalB, "Other's Old Shop", 0, 1);
        });
        Assert.IsTrue(rig.Shops.TryGetCharacterOnlyShopOf(OwnerId, out PlayerShop old));
        Assert.IsTrue(old.IsCharacterOnly && old.IsLapsed);
        Assert.IsFalse(rig.Shops.TryGetShopOf(rig.Alt, out _), "it is not the account's shop");
        Assert.IsTrue(rig.Shops.TryGetShop(PlayfieldId, TerminalB, out PlayerShop held) && held.Locked, "a character-only shop at a booth loads locked");

        Assert.IsTrue(rig.A.TryUse(rig.Alt));
        Assert.AreEqual(PlayerShopState.ForRent, rig.LastView(rig.Alt).State, "another character of the account does not see it");
        Assert.AreEqual(PlayerShopResult.NotAvailable, rig.Act(rig.Alt, PlayerShopAction.Unstock, slot: 0, item: OldItem));
        Assert.IsTrue(rig.A.TryUse(rig.Owner));
        Assert.AreEqual(PlayerShopState.Lapsed, rig.LastView(rig.Owner).State);
        Assert.AreEqual(PlayerShopResult.Lapsed, rig.Act(rig.Owner, PlayerShopAction.Reopen, price: rig.Rules.RentCost), "it never reopens");
        Assert.AreEqual(PlayerShopResult.Lapsed, rig.Act(rig.Owner, PlayerShopAction.PayRent, price: rig.Rules.RentCost));
        Assert.AreEqual(PlayerShopResult.Lapsed, rig.Act(rig.Owner, PlayerShopAction.Rename, name: "New Name"));
        Assert.AreEqual(StartCash, rig.Cash(rig.Owner));

        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Unstock, slot: 0, item: OldItem));
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Withdraw, price: 0));
        rig.Store();
        Assert.AreEqual(1, rig.Owner.Inventory.Inventory.Content.Values.Count(item => item.InstanceId == OldItem), "the item came back");
        Assert.AreEqual(StartCash + 500, rig.Cash(rig.Owner));
        Assert.AreEqual(0, rig.Db.Shops[OldShop].Balance);

        // Its account rents a shop of its own beside it (at another booth, where nothing is left to reclaim).
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Alt, PlayerShopAction.Rent, price: rig.Rules.RentCost, terminal: rig.A));
        rig.Store();
        Assert.IsTrue(rig.Shops.TryGetShopOf(rig.Owner, out PlayerShop account) && !account.IsCharacterOnly && !account.IsLapsed);
        Assert.IsTrue(rig.A.TryUse(rig.Owner));
        Assert.AreEqual(PlayerShopState.Owner, rig.LastView(rig.Owner).State, "at the account's booth the renter sees the account's shop");
        rig.AssertStorageMatchesMemory();

        // The old shop is given up at a free booth; the account's shop stays.
        PlayerShopTerminal c = rig.ExtraTerminal(unchecked((int)0xC0021104), new AORebirth.Core.Vector.Vector3(104, 10, 100));
        Assert.IsTrue(c.TryUse(rig.Owner));
        Assert.AreEqual(PlayerShopState.Lapsed, rig.LastView(rig.Owner).State, "at a free booth the old shop is still there to give up");
        Assert.AreEqual(PlayerShopResult.Done, rig.Act(rig.Owner, PlayerShopAction.Abandon, terminal: c));
        rig.Store();
        Assert.IsFalse(rig.Shops.TryGetCharacterOnlyShopOf(OwnerId, out _));
        Assert.IsFalse(rig.Db.Shops.ContainsKey(OldShop));
        Assert.IsTrue(rig.Shops.TryGetShopOf(rig.Owner, out PlayerShop kept) && ReferenceEquals(kept, account));
        rig.AssertStorageMatchesMemory();
    }
}
