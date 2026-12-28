namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>
/// Bug #984: dying in an RK mission and coming back in brought every chest back, the opened and emptied ones too, empty.
/// A chest opened and emptied still despawns on the playfield's tick, and now its mission run records it; the next build of
/// the dungeon leaves out each recorded chest that still has no stored item rows. A recorded chest whose rows are still
/// stored (a take that never reached storage) comes back with them, and an unopened empty chest (a Shadow Rift) stays.
/// The chest rig of <see cref="ChestNeedGreedTests"/>: takes run through the engine's move handler and the player's commit lane.
/// </summary>
public sealed partial class ChestNeedGreedTests
{
    const string MissionQuest = "984N";
    const long MissionAssigned = 638_000_000_000_000_000;
    const int RiftChest = 52190002, UnstoredChest = 52190003, UntouchedChest = 52190004;

    [TestMethod]
    public void MissionChestsOpenedAndEmptiedStayGoneWhenTheDungeonIsBuiltAgain()
    {
        using var rig = new Rig();
        var flags = MissionFlags.Create(LeaderId);
        flags.Set(MissionChestPopulationFlags.Key(MissionAssigned), string.Join(",", ChestId, RiftChest, UnstoredChest, UntouchedChest));
        Item sword = rig.Stock(0, 51500021);
        rig.Store.Seed(rig.Transient(51500023), (int)IdentityType.Container, UnstoredChest, 0);
        var rows = new ChestRows(rig.Store);

        // The first build places every chest.
        MissionChestPopulation first = MissionPopulation(flags);
        IReadOnlySet<int> none = first.ReadEmptied();
        Assert.AreEqual(0, none.Count);
        Assert.AreSame(rig.Chest, first.Prepare(rig.Chest, none, rows, rows));
        rig.Service<PlayfieldLocality>().RegisterDynel(rig.Chest);
        Chest rift = PlaceMissionChest(rig, first, RiftChest, none, rows)!;
        Chest unstored = PlaceMissionChest(rig, first, UnstoredChest, none, rows)!;
        Chest untouched = PlaceMissionChest(rig, first, UntouchedChest, none, rows)!;
        Assert.IsNotNull(rift); Assert.IsNotNull(unstored); Assert.IsNotNull(untouched);

        // The player loots the sword; its row moves to them through their commit lane, after the chest has gone.
        Assert.IsTrue(rig.Chest.TryUse(rig.Leader));
        Assert.IsTrue(rig.TryTake(rig.Leader, 0));
        // The empty rift is opened and goes, as any opened empty chest does.
        Assert.IsTrue(rift.TryUse(rig.Leader));
        // A take the game showed but whose write never reached storage: the row is still the chest's.
        Assert.IsTrue(unstored.TryUse(rig.Leader));
        Assert.AreEqual(1, unstored.Loot.Content.Count);
        unstored.Loot.Content.Clear();
        unstored.NotifyLootChanged();

        foreach (Chest chest in new[] { rig.Chest, rift, unstored })
            EmptyDespawnDue(chest);
        rig.Service<SpawnService>().Tick();
        foreach (Chest chest in new[] { rig.Chest, rift, unstored })
            Assert.IsFalse(rig.Registry.TryGet(chest.Identity, out _), chest.Identity.Instance + " despawned");
        Assert.IsTrue(rig.Registry.TryGet(untouched.Identity, out _), "An unopened chest stays.");
        rig.Flush.HardFlush(rig.Leader);
        rig.Store.AssertRow(sword, (int)IdentityType.Inventory, LeaderId, rig.Leader.Inventory.Inventory.Content.Single().Key);

        // The player dies and comes back in: the dungeon is torn down and built again.
        rig.Service<SpawnService>().DespawnLootable(untouched);
        MissionChestPopulation second = MissionPopulation(flags);
        IReadOnlySet<int> emptied = second.ReadEmptied();
        CollectionAssert.AreEquivalent(new[] { ChestId, RiftChest, UnstoredChest }, emptied.ToArray());
        Assert.IsNull(PlaceMissionChest(rig, second, ChestId, emptied, rows), "The looted chest stays gone.");
        Assert.IsNull(PlaceMissionChest(rig, second, RiftChest, emptied, rows), "An opened rift cannot be opened again.");
        Chest? back = PlaceMissionChest(rig, second, UnstoredChest, emptied, rows);
        Assert.IsNotNull(back, "A chest whose item is still stored is not lost.");
        Assert.AreEqual(51500023, back.Loot.Content.Values.Single().InstanceId);
        Assert.IsNotNull(PlaceMissionChest(rig, second, UntouchedChest, emptied, rows), "An unopened chest comes back.");
        Assert.IsFalse(rig.Registry.TryGet(new Identity { Type = IdentityType.Container, Instance = ChestId }, out _));
        Assert.AreEqual(sword.InstanceId, rig.Leader.Inventory.Inventory.Content.Values.Single().InstanceId,
            "The sword is held once, by the player.");

        // Emptied again after the rebuild: recorded once.
        Assert.IsTrue(back.TryUse(rig.Leader));
        TakeFrom(rig, back, 0);
        rig.Flush.HardFlush(rig.Leader);
        EmptyDespawnDue(back);
        rig.Service<SpawnService>().Tick();
        Assert.IsFalse(rig.Registry.TryGet(back.Identity, out _));
        MissionChestPopulation third = MissionPopulation(flags);
        third.WaitForEmptiedWrites();
        Assert.AreEqual(3, flags.Get(MissionChestPopulationFlags.EmptiedKey(MissionAssigned))!.Split(',').Length);
        Assert.IsNull(PlaceMissionChest(rig, third, UnstoredChest, third.ReadEmptied(), rows));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AnEndedMissionRecordsNoEmptiedChest()
    {
        var flags = MissionFlags.Create(LeaderId);
        var chest = new Chest(new Identity { Type = IdentityType.Container, Instance = RiftChest });

        // The run's chest population is already gone from storage.
        MissionChestPopulation ended = MissionPopulation(flags);
        ended.MarkEmptied(chest);
        ended.WaitForEmptiedWrites();
        Assert.IsNull(flags.Get(MissionChestPopulationFlags.EmptiedKey(MissionAssigned)));

        flags.Set(MissionChestPopulationFlags.Key(MissionAssigned), RiftChest.ToString());
        MissionChestPopulation retired = MissionPopulation(flags);
        retired.Retire();
        retired.MarkEmptied(chest);
        retired.WaitForEmptiedWrites();
        Assert.IsNull(flags.Get(MissionChestPopulationFlags.EmptiedKey(MissionAssigned)));

        // A failed write keeps the tick running and is logged; the chest comes back empty on a later build, as before.
        flags.FailSaves = true;
        var log = new Logger();
        var failing = new MissionChestPopulation(flags.Dao, LeaderId, MissionQuest, MissionAssigned, MissionParameters(), new Items(), log);
        failing.MarkEmptied(chest);
        failing.WaitForEmptiedWrites();
        Assert.IsNull(flags.Get(MissionChestPopulationFlags.EmptiedKey(MissionAssigned)));
        StringAssert.Contains(log.Problems, "was emptied but not recorded");
    }

    /// <summary>
    /// The tick that despawns emptied chests does not wait for storage (33 ms live), a dungeon built again meanwhile waits
    /// for the records and leaves those chests out (also a Shadow Rift whose dungeon stopped before it was written, or its
    /// blessing could be had again), and a mission that ends first gets none.
    /// </summary>
    [TestMethod]
    [Timeout(20000)]
    public void EmptiedChestsAreRecordedOffTheTickAndTheNextBuildWaitsForThem()
    {
        var flags = MissionFlags.Create(LeaderId);
        flags.Set(MissionChestPopulationFlags.Key(MissionAssigned), string.Join(",", RiftChest, UnstoredChest));
        using var storage = new System.Threading.ManualResetEventSlim(false);
        flags.HoldStorage = storage;
        MissionChestPopulation first = MissionPopulation(flags);

        first.MarkEmptied(new Chest(new Identity { Type = IdentityType.Container, Instance = RiftChest }));
        first.MarkEmptied(new Chest(new Identity { Type = IdentityType.Container, Instance = UnstoredChest }));
        Assert.IsNull(flags.Get(MissionChestPopulationFlags.EmptiedKey(MissionAssigned)), "the tick went on while storage was busy");

        System.Threading.Tasks.Task<IReadOnlySet<int>> rebuilt = System.Threading.Tasks.Task.Run(() => MissionPopulation(flags).ReadEmptied());
        Assert.IsFalse(rebuilt.Wait(100), "the next build waits for them");
        storage.Set();
        CollectionAssert.AreEquivalent(new[] { RiftChest, UnstoredChest }, rebuilt.Result.ToArray());

        storage.Reset();
        first.MarkEmptied(new Chest(new Identity { Type = IdentityType.Container, Instance = UntouchedChest }));
        first.Retire();
        storage.Set();
        Assert.IsTrue(MissionPopulation(flags).ReadEmptied().Contains(UntouchedChest), "the stopped dungeon's last chest is recorded");

        const long ended = 4242;
        var over = new MissionChestPopulation(flags.Dao, LeaderId, MissionQuest, ended, MissionParameters(), new Items(), new Logger());
        over.MarkEmptied(new Chest(new Identity { Type = IdentityType.Container, Instance = UntouchedChest }));
        over.WaitForEmptiedWrites();
        Assert.IsNull(flags.Get(MissionChestPopulationFlags.EmptiedKey(ended)), "a run whose chests are retired records nothing");
    }

    static MissionChestPopulation MissionPopulation(MissionFlags flags)
        => new(flags.Dao, LeaderId, MissionQuest, MissionAssigned, MissionParameters(), new Items(), new Logger());

    static QuestDungeonParameters MissionParameters()
        => new() { Quality = 50, Seed = 984, Dungeon = new ResolvedDungeon { Chests = new DungeonChestBlock() } };

    /// <summary>One chest of a build, set up as MissionChestPopulation.Populate sets it up, and placed when it is kept.</summary>
    static Chest? PlaceMissionChest(Rig rig, MissionChestPopulation population, int container, IReadOnlySet<int> emptied, ChestRows rows)
    {
        var chest = new Chest(new Identity { Type = IdentityType.Container, Instance = container })
        {
            SpawnDefinition = rig.Chest.SpawnDefinition,
            Playfield = rig.Playfield,
            Position = rig.Leader.Position
        };
        if (population.Prepare(chest, emptied, rows, rows) == null)
            return null;
        Assert.IsTrue(rig.Registry.TryRegister(chest));
        rig.Service<PlayfieldLocality>().RegisterDynel(chest);
        return chest;
    }

    /// <summary>The player drags the chest slot's item to their inventory, through the engine's move handler.</summary>
    static void TakeFrom(Rig rig, Chest chest, int slot)
    {
        Assert.AreEqual(rig.Leader.Identity, chest.OpenerIdentity);
        new InventoryMoveService(rig.Log, rig.Flush, rig.Actions).Handle(rig.Leader, new ClientMoveItemToInventory
        {
            Identity = rig.Leader.Identity,
            SourceContainer = new Identity { Type = IdentityType.Backpack, Instance = (chest.InventoryHandle << 16) | slot },
            Slot = 0x6F
        });
        Assert.IsFalse(chest.Loot.Content.ContainsKey(slot));
    }

    static void EmptyDespawnDue(Chest chest)
    {
        typeof(LootableDynel).GetField("_emptyDespawnAtUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(chest, (DateTime?)DateTime.UtcNow.AddMinutes(-1));
        Assert.IsTrue(chest.ShouldDespawnEmpty, chest.Identity.Instance + " is opened and empty");
    }

    /// <summary>The chest container rows of the rig's store, as the inventory repository reads them.</summary>
    sealed class ChestRows(Store store) : IInventoryRepository, IItemTemplateCatalog
    {
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId)
            => store.Rows().Where(row => row.Value.Type == (int)IdentityType.Container && row.Value.Owner == containerInstanceId)
                .Select(row => new ItemInstanceRecord
                {
                    InstanceId = row.Key, ContainerType = row.Value.Type, ContainerInstance = row.Value.Owner,
                    ContainerPlacement = row.Value.Slot, ItemType = (int)IdentityType.WeaponInstance,
                    LowId = 5100 + row.Value.Slot, HighId = 5100 + row.Value.Slot, Quality = 50, StackCount = 1, Source = ItemSource.Loot
                }).ToList();

        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = new ItemTemplate { Id = aoid, Quality = 50 };
            return true;
        }

        public ItemTemplate Require(int aoid) => new() { Id = aoid, Quality = 50 };

        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => throw new NotSupportedException();
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
            => throw new NotSupportedException();
    }

    /// <summary>The owner-locked mission transaction's flags, in memory, saved at the version they were read.</summary>
    public class MissionFlags : DispatchProxy
    {
        readonly Dictionary<string, MissionFlagData> _flags = new();
        int _owner;
        internal bool FailSaves;
        internal System.Threading.ManualResetEventSlim? HoldStorage;

        internal IMissionDao Dao => (IMissionDao)(object)this;

        internal static MissionFlags Create(int owner)
        {
            var flags = (MissionFlags)(object)DispatchProxy.Create<IMissionDao, MissionFlags>();
            flags._owner = owner;
            return flags;
        }

        internal void Set(string key, string value)
            => _flags[key] = new MissionFlagData { CharacterId = _owner, QuestId = MissionQuest, FlagKey = key, Value = value, Version = 1 };

        internal string? Get(string key) => _flags.TryGetValue(key, out var flag) ? flag.Value : null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IMissionDao.Execute) && args!.Length == 2 && args[0] is int owner && owner == _owner)
            {
                HoldStorage?.Wait();
                try { return ((Delegate)args[1]!).DynamicInvoke(Transaction.Create(this)); }
                catch (TargetInvocationException exception) when (exception.InnerException != null) { throw exception.InnerException; }
            }
            throw new AssertFailedException("Unexpected call " + targetMethod.Name);
        }

        internal MissionFlagData? GetFlag(MissionKeyData key, string flagKey)
        {
            Assert.AreEqual(_owner, key.CharacterId);
            Assert.AreEqual(MissionQuest, key.QuestId);
            return _flags.TryGetValue(flagKey, out var flag) ? flag.Clone() : null;
        }

        internal void SaveFlag(MissionKeyData key, MissionFlagData flag)
        {
            if (FailSaves)
                throw new InvalidOperationException("mission flag write failed");
            Assert.AreEqual(_owner, key.CharacterId);
            Assert.AreEqual(MissionQuest, key.QuestId);
            long stored = _flags.TryGetValue(flag.FlagKey, out var current) ? current.Version : 0;
            Assert.AreEqual(stored, flag.Version, "The flag is saved at the version it was read.");
            MissionFlagData saved = flag.Clone();
            saved.Version = stored + 1;
            _flags[flag.FlagKey] = saved;
        }
    }

    public class Transaction : DispatchProxy
    {
        MissionFlags _flags = null!;

        internal static IMissionDaoTransaction Create(MissionFlags flags)
        {
            IMissionDaoTransaction transaction = DispatchProxy.Create<IMissionDaoTransaction, Transaction>();
            ((Transaction)(object)transaction)._flags = flags;
            return transaction;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IMissionDaoTransaction.GetFlag):
                    return _flags.GetFlag((MissionKeyData)args![0]!, (string)args[1]!);
                case nameof(IMissionDaoTransaction.SaveFlag):
                    _flags.SaveFlag((MissionKeyData)args![0]!, (MissionFlagData)args[1]!);
                    return null;
                default:
                    throw new AssertFailedException("Unexpected call " + targetMethod.Name);
            }
        }
    }
}
