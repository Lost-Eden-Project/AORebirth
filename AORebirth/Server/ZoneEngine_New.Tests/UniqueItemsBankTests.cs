namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;

/// <summary>
/// A Unique in the bank, or inside a bag kept in the bank, counts as owned: a player used to bank one and loot, buy or
/// receive another. The bank and the pages of bags never opened load once, on the first check that needs them, in as
/// few reads as there are kinds of page; after that every check reads memory. Taking the only copy, or a bag holding
/// the only copy, out of the bank still works.
/// </summary>
[TestClass]
public sealed class UniqueItemsBankTests
{
    const int PlayerId = 111;
    const int UniqueId = 3000;

    static Item Unique(int instanceId) => TestWorld.CreateItem(lowId: UniqueId, highId: UniqueId, flags: ItemFlags.Unique,
        instanceId: instanceId, name: "Only One");

    [TestMethod]
    public void ABankedUniqueBlocksAnotherCopyAndTheBankLoadsOnce()
    {
        using var w = new World();
        w.BankRow(Unique(20), slot: 3);
        Item incoming = Unique(99);

        Assert.IsFalse(w.Player.Inventory.Bank.IsHydrated, "the bank is not loaded at login");
        Assert.IsTrue(UniqueItems.WouldDuplicate(w.Player, incoming, out string name), "the banked copy counts");
        Assert.AreEqual("Only One", name);
        Assert.IsTrue(TradeRules.WouldDuplicateUnique(w.Player, UniqueId, UniqueId), "the trade and shop rule reads the same set");
        Assert.AreEqual(1, w.Repository.BankReads, "the bank loaded for the check");
        Assert.IsTrue(w.Player.Inventory.Bank.IsHydrated);

        Assert.IsTrue(UniqueItems.WouldDuplicate(w.Player, incoming, out _));
        Assert.IsTrue(UniqueItems.Holds(w.Player, UniqueId, UniqueId));
        Assert.AreEqual(1, w.Repository.BankReads, "later checks read memory");
        Assert.AreEqual(0, w.Repository.ContainerReads + w.Repository.ContainerBatchReads, "no bags, no bag reads");
    }

    [TestMethod]
    public void AUniqueInsideAnUnopenedBankBagBlocksAnotherCopyAndEveryUnopenedBagLoadsInOneRead()
    {
        using var w = new World();
        Item bankBag = w.BankBagRow(21, slot: 0);
        w.ContainerRow(bankBag, Unique(22), placement: 4);
        Item carriedBag = w.CarriedBagRow(23, slot: 64);
        w.ContainerRow(carriedBag, TestWorld.CreateItem(instanceId: 24), placement: 0);
        Item incoming = Unique(99);

        Assert.IsTrue(UniqueItems.WouldDuplicate(w.Player, incoming, out string name), "the copy inside the banked bag counts");
        Assert.AreEqual("Only One", name);
        Assert.AreEqual(1, w.Repository.BankReads);
        Assert.AreEqual(1, w.Repository.ContainerBatchReads, "both unopened bags loaded together");
        Assert.AreEqual(0, w.Repository.ContainerReads, "no bag loaded on its own");
        Assert.IsTrue(w.Player.Inventory.IsBagHydrated(bankBag) && w.Player.Inventory.IsBagHydrated(carriedBag));
        Assert.IsTrue(w.Player.Inventory.TryGetBackpackPage(bankBag.Identity, out Container page) && page.Content[4].InstanceId == 22);
        Assert.IsFalse(page.IsOpen, "loading a page does not open the bag for the client");

        Assert.IsTrue(UniqueItems.WouldDuplicate(w.Player, incoming, out _));
        Assert.IsFalse(UniqueItems.Holds(w.Player, 4242, 4242), "a family nobody owns");
        Assert.AreEqual(1, w.Repository.BankReads, "later checks read memory");
        Assert.AreEqual(1, w.Repository.ContainerBatchReads);
        Assert.AreEqual(0, w.Repository.ContainerReads);
    }

    [TestMethod]
    public void WithdrawingTheOnlyCopyIsAllowedAndWithdrawingASecondCopyIsRefused()
    {
        using var w = new World();
        w.BankRow(Unique(20), slot: 3);
        var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);

        w.OpenBank();
        Item banked = w.Player.Inventory.Bank.Content[3];
        Withdraw(w, moves, bankSlot: 3, inventorySlot: 70);
        Assert.AreSame(banked, w.Player.Inventory.Inventory.Content[70], "the only copy comes out of the bank");
        Assert.IsFalse(w.Player.Inventory.Bank.Content.ContainsKey(3));
        w.Flush.HardFlush(w.Player);
        Assert.AreEqual((int)IdentityType.Inventory, w.Persistence.Rows[20].ContainerType, "stored where held");

        // Two copies from before the rule (one banked, one carried): the banked one stays in the bank.
        Item second = w.BankRow(Unique(25), slot: 5);
        Withdraw(w, moves, bankSlot: 5, inventorySlot: 71);
        Assert.AreSame(second, w.Player.Inventory.Bank.Content[5], "a second copy may not join the carried one");
        Assert.IsFalse(w.Player.Inventory.Inventory.Content.ContainsKey(71));
        w.Flush.HardFlush(w.Player);
        Assert.AreEqual((int)IdentityType.BankByRef, w.Persistence.Rows[25].ContainerType, "storage still holds it in the bank");
        Assert.IsFalse(w.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void WithdrawingABankBagThatHoldsTheOnlyCopyIsAllowed()
    {
        using var w = new World();
        w.ContainerRow(w.BankBagRow(21, slot: 0), Unique(22), placement: 4);
        var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);
        w.OpenBank();
        Item bankBag = w.Player.Inventory.Bank.Content[0];

        // The bag's interior is loaded by the check itself and must not count against the bag that carries it.
        Withdraw(w, moves, bankSlot: 0, inventorySlot: 70);
        Assert.AreSame(bankBag, w.Player.Inventory.Inventory.Content[70], "the bag and its only copy come out together");
        Assert.IsTrue(w.Player.Inventory.IsBagHydrated(bankBag));

        // Back in the bank, and out again with the page already loaded: still the only copy.
        Deposit(w, moves, inventorySlot: 70);
        Assert.IsTrue(w.Player.Inventory.Bank.Content.Values.Contains(bankBag));
        int slot = w.Player.Inventory.Bank.Content.Single(pair => ReferenceEquals(pair.Value, bankBag)).Key;
        Withdraw(w, moves, bankSlot: slot, inventorySlot: 72);
        Assert.AreSame(bankBag, w.Player.Inventory.Inventory.Content[72]);

        // A second copy carried: the bag with its copy inside stays banked.
        Deposit(w, moves, inventorySlot: 72);
        slot = w.Player.Inventory.Bank.Content.Single(pair => ReferenceEquals(pair.Value, bankBag)).Key;
        w.Carried(Unique(30), slot: 65);
        Withdraw(w, moves, bankSlot: slot, inventorySlot: 73);
        Assert.AreSame(bankBag, w.Player.Inventory.Bank.Content[slot], "the bag holding a second copy stays in the bank");
        Assert.IsFalse(w.Player.Inventory.Inventory.Content.ContainsKey(73));
        w.Flush.HardFlush(w.Player);
        Assert.AreEqual((int)IdentityType.BankByRef, w.Persistence.Rows[21].ContainerType);
        Assert.AreEqual(21, w.Persistence.Rows[22].ContainerInstance, "the copy never left the bag");
        Assert.IsFalse(w.Player.IsPersistenceQuarantined);
    }

    /// <summary>
    /// Bug 1130: a bag kept in the bank with a Unique inside, and another copy of it banked from before the bank counted.
    /// Nothing of the kind is carried, so the bag comes out; the loose copy then stays banked while the bag is carried,
    /// and comes out once the bag is back in the bank. Moving between the player's own pages never adds a copy.
    /// </summary>
    [TestMethod]
    public void ABankBagComesOutWhileAnotherCopyIsStillInTheBank()
    {
        using var w = new World();
        w.ContainerRow(w.BankBagRow(21, slot: 0), Unique(22), placement: 4);
        Item loose = w.BankRow(Unique(25), slot: 5);
        var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);
        w.OpenBank();
        Item bankBag = w.Player.Inventory.Bank.Content[0];
        loose = w.Player.Inventory.Bank.Content[5];

        Withdraw(w, moves, bankSlot: 0, inventorySlot: 70);
        Assert.AreSame(bankBag, w.Player.Inventory.Inventory.Content[70], "a banked copy does not keep the bag in the bank");
        Assert.IsTrue(UniqueItems.Holds(w.Player, UniqueId, UniqueId), "both copies are still owned: loot and trades are refused");

        Withdraw(w, moves, bankSlot: 5, inventorySlot: 71);
        Assert.AreSame(loose, w.Player.Inventory.Bank.Content[5], "the loose copy may not join the one carried in the bag");
        Assert.IsFalse(w.Player.Inventory.Inventory.Content.ContainsKey(71));

        Deposit(w, moves, inventorySlot: 70);
        Assert.IsTrue(w.Player.Inventory.Bank.Content.Values.Contains(bankBag));
        Withdraw(w, moves, bankSlot: 5, inventorySlot: 71);
        Assert.AreSame(loose, w.Player.Inventory.Inventory.Content[71], "with the bag banked again the loose copy comes out");

        w.Flush.HardFlush(w.Player);
        Assert.AreEqual((int)IdentityType.BankByRef, w.Persistence.Rows[21].ContainerType, "the bag is stored in the bank");
        Assert.AreEqual(21, w.Persistence.Rows[22].ContainerInstance, "its copy never left the bag");
        Assert.AreEqual((int)IdentityType.Inventory, w.Persistence.Rows[25].ContainerType, "the loose copy is stored where held");
        Assert.AreEqual(2, w.Persistence.Rows.Values.Count(row => row.LowId == UniqueId), "no copy gained or lost");
        Assert.IsFalse(w.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void WithoutAStoreToLoadFromTheCheckReadsWhatIsInMemory()
    {
        using var w = new World(canLoadBags: false);
        Item incoming = Unique(99);
        Assert.IsFalse(UniqueItems.WouldDuplicate(w.Player, incoming, out _), "nothing loaded, nothing owned");
        Assert.IsFalse(w.Player.Inventory.Bank.IsHydrated);

        w.OpenBank();
        Assert.IsTrue(w.Player.Inventory.Bank.Add(2, Unique(20)));
        Assert.IsTrue(UniqueItems.WouldDuplicate(w.Player, incoming, out _), "the loaded bank counts");
    }

    /// <summary>
    /// The bank stayed usable from anywhere once it had been opened: its contents are kept in memory, and that was the
    /// only thing asked. Now the player has to be at the terminal they opened it at.
    /// </summary>
    [TestMethod]
    public void TheBankIsUsableOnlyAtTheTerminalItWasOpenedAt()
    {
        using var w = new World();
        Item stored = w.BankRow(TestWorld.CreateItem(instanceId: 25), 3);
        Item carried = w.Carried(TestWorld.CreateItem(instanceId: 26), 64);
        var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);
        var terminal = new PlayfieldStaticDynel(new Identity { Type = IdentityType.Terminal, Instance = 77 },
            new ItemTemplate { Id = 77, Quality = 1, Name = "Bank Terminal" })
        {
            Playfield = w.Player.Playfield, Position = new AORebirth.Core.Vector.Vector3(100, 10, 100)
        };
        w.Player.Position = new AORebirth.Core.Vector.Vector3(101, 10, 100);
        w.OpenBankAt(terminal);
        Item loaded = w.Player.Inventory.Bank.Content[3];

        w.Player.Position = new AORebirth.Core.Vector.Vector3(400, 10, 100);
        Withdraw(w, moves, 3, 65);
        Deposit(w, moves, 64);
        Assert.IsFalse(w.Actions.TryDelete(w.Player, new Identity { Type = IdentityType.BankByRef, Instance = 3 }, 25));
        Assert.AreSame(loaded, w.Player.Inventory.Bank.Content[3], "nothing leaves the bank from across the zone");
        Assert.AreSame(carried, w.Player.Inventory.Inventory.Content[64], "nothing goes in either");

        w.Player.Position = new AORebirth.Core.Vector.Vector3(101, 10, 100);
        Withdraw(w, moves, 3, 65);
        Deposit(w, moves, 64);
        Assert.AreSame(loaded, w.Player.Inventory.Inventory.Content[65], "back at the terminal it works, without using it again");
        Assert.IsTrue(w.Player.Inventory.Bank.Content.Values.Contains(carried));
    }

    [TestMethod]
    public void ABankOpenedByACarriedItemWorksAnywhereUntilThePlayerLeavesTheZone()
    {
        using var w = new World();
        w.BankRow(TestWorld.CreateItem(instanceId: 25), 3);
        var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);
        w.OpenBankAt(null);
        w.Player.Position = new AORebirth.Core.Vector.Vector3(400, 10, 100);
        Withdraw(w, moves, 3, 65);
        Assert.IsTrue(w.Player.Inventory.Inventory.Content.ContainsKey(65), "a portable bank has no terminal to stay at");

        ZoneEngine_New.Core.Playfield.Playfield here = w.Player.Playfield!;
        w.Player.Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        Assert.IsFalse(BankAccess.IsOpen(w.Player), "another zone: open it again");
        w.Player.MarkServerInPlay(System.DateTime.UtcNow);
        w.Player.Playfield = here;
        Assert.IsFalse(BankAccess.IsOpen(w.Player), "coming back does not open it");
    }

    static void Withdraw(World w, InventoryMoveService moves, int bankSlot, int inventorySlot) =>
        moves.Handle(w.Player, new ClientMoveItemToInventory
        {
            Identity = w.Player.Identity,
            SourceContainer = new Identity { Type = IdentityType.BankByRef, Instance = bankSlot },
            Slot = inventorySlot
        });

    static void Deposit(World w, InventoryMoveService moves, int inventorySlot) =>
        moves.Handle(w.Player, new ClientContainerAddItem
        {
            Source = new Identity { Type = IdentityType.Inventory, Instance = inventorySlot },
            Target = new Identity { Type = IdentityType.BankByRef, Instance = PlayerId }
        });

    /// <summary>A player on a playfield whose store serves bank rows and bag contents, counting every read.</summary>
    sealed class World : IDisposable
    {
        public readonly Player Player = TestWorld.CreatePlayer(PlayerId);
        public readonly InventoryBagDeleteGuardTests.Session Session = new();
        public readonly InventoryBagDeleteGuardTests.Persistence Persistence = new();
        public readonly InventoryBagDeleteGuardTests.Ids Ids = new();
        public readonly InventoryFlushService Flush;
        public readonly InventoryActionService Actions;
        public readonly OwnedRows Repository = new();
        readonly RecordItems _items = new();
        readonly ServiceProvider _services;

        public World(bool canLoadBags = true)
        {
            Player.Session = Session;
            Session.BindPlayer(Player);
            Player.Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, new Lock());
            typeof(PlayfieldManager).GetField("_playersByCharacterId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, new Dictionary<int, Player>());
            Flush = new InventoryFlushService(new Lazy<PlayfieldManager>(() => manager), new Coalesce(Persistence), new StubLogger());
            var services = new ServiceCollection()
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(Flush);
            if (canLoadBags)
                services.AddSingleton<IInventoryRepository>(Repository).AddSingleton<IItemBuilder>(_items);
            _services = services.BuildServiceProvider();
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Player.Playfield, _services);
            Actions = new InventoryActionService(Persistence, Flush, Ids, new StubLogger());
        }

        /// <summary>The bank as OpenBank loads it, from its rows.</summary>
        public void OpenBank() => OpenBankAt(null);

        /// <summary>Runs the OpenBank function as a use of <paramref name="terminal"/>, or of something carried, does.</summary>
        public void OpenBankAt(StaticDynel? terminal)
            => Assert.IsTrue(ItemUseFunctions.TryExecute(1, Player, Player, new ItemSpell { FunctionType = (int)FunctionType.OpenBank },
                Repository, _items, new SpellCriteria { UsedObject = terminal }));

        /// <summary>A stored item carried in the inventory slot.</summary>
        public Item Carried(Item item, int slot)
        {
            Assert.IsTrue(Player.Inventory.Inventory.Add(slot, item));
            Persistence.Rows[item.InstanceId] = item.ToRecord(Player.Inventory.Inventory.Identity, slot, 1);
            return item;
        }

        /// <summary>A stored item in the bank slot: a row the bank loads, and already on the page when the bank is loaded.</summary>
        public Item BankRow(Item item, int slot)
        {
            ItemInstanceRecord row = item.ToRecord(Player.Inventory.Bank.Identity, slot, 1);
            Persistence.Rows[item.InstanceId] = row;
            Repository.Bank.Add(row);
            if (Player.Inventory.Bank.IsHydrated)
                Assert.IsTrue(Player.Inventory.Bank.Add(slot, item));
            return item;
        }

        /// <summary>A stored bag in the bank slot, never opened (no page).</summary>
        public Item BankBagRow(int id, int slot) => BankRow(Bag(id), slot);

        /// <summary>A stored bag carried in the inventory slot, never opened (no page).</summary>
        public Item CarriedBagRow(int id, int slot) => Carried(Bag(id), slot);

        /// <summary>A stored item inside the bag: what loading the bag's page finds.</summary>
        public void ContainerRow(Item bag, Item content, int placement)
        {
            ItemInstanceRecord row = content.ToRecord(bag.Identity, placement, 1);
            Persistence.Rows[content.InstanceId] = row;
            if (!Repository.Containers.TryGetValue(bag.Identity.Instance, out List<ItemInstanceRecord>? rows))
                Repository.Containers[bag.Identity.Instance] = rows = [];
            rows.Add(row);
        }

        static Item Bag(int id)
        {
            Item bag = TestWorld.CreateItem(instanceId: id, lowId: 99228, highId: 99228, name: "Bag");
            bag.Identity = new Identity { Type = IdentityType.Container, Instance = id };
            return bag;
        }

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class Coalesce(InventoryBagDeleteGuardTests.Persistence rows) : ICharacterCoalesceCommit
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
            => rows.ApplyFlush(inserts, updates);
    }

    /// <summary>Bank rows and bag contents as stored, each read counted; every write fails (nothing else reaches the database here).</summary>
    sealed class OwnedRows : IInventoryRepository
    {
        public readonly List<ItemInstanceRecord> Bank = [];
        public readonly Dictionary<int, List<ItemInstanceRecord>> Containers = new();
        public int BankReads;
        public int ContainerReads;
        public int ContainerBatchReads;

        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int id) => throw new NotSupportedException();

        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int id)
        {
            BankReads++;
            return Bank.ToArray();
        }

        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int id)
        {
            ContainerReads++;
            return Containers.TryGetValue(id, out List<ItemInstanceRecord>? rows) ? rows : [];
        }

        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(IReadOnlyList<int> ids)
        {
            ContainerBatchReads++;
            var rows = new List<ItemInstanceRecord>();
            foreach (int id in ids)
            {
                if (Containers.TryGetValue(id, out List<ItemInstanceRecord>? stored))
                    rows.AddRange(stored);
            }

            return rows;
        }

        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int id, int type, int owner, int placement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
            => throw new NotSupportedException();
    }

    /// <summary>The stub builder, plus items read back from their stored rows; a bag row comes back as a bag, a Unique as a Unique.</summary>
    sealed class RecordItems : IItemBuilder
    {
        readonly StubItemBuilder _stub = new();
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => _stub.Create(lowId, highId, quality, source, stackCount, instanceId, identity, statsBlob);
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => _stub.CreateWithNewInstance(lowId, highId, quality, source, stackCount);
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => _stub.CreateTemplate(lowId, highId, quality);
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item)
        {
            // As the real builder resolves the template: the Unique family carries its flag back from storage.
            item = TestWorld.CreateItem(lowId: row.LowId, highId: row.HighId, quality: row.Quality,
                flags: row.LowId == UniqueId ? ItemFlags.Unique : 0, instanceId: row.InstanceId, name: row.LowId == UniqueId ? "Only One" : "Item",
                stackCount: Math.Max(1, row.StackCount));
            if (row.ItemType == (int)IdentityType.Container)
                item.Identity = new Identity { Type = IdentityType.Container, Instance = row.InstanceId };

            return true;
        }
    }
}
