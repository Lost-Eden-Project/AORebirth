#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Team request #154: since the SpawnItem row became a min..max window (request #41), a container whose row QL follows its
/// own QL gave items from QL 1 up, because nearly every row's min QL is 0. A QL 260 Soul Capsule gave a QL 15 spirit. A
/// container with a QL range (its low and high ids differ in QL) now gives from loot.containerQualityBelowPercent (25) under
/// the row's QL up to it, never above (retail: QL 250 capsules gave 240-250, QL 300 ones 290-300); a one-id container (the
/// Collector chests, constant QL 300) still gives any child its window allows. Only a random-loot row (Flags 3, bit 2 set,
/// as every one of these containers carries) rolls that way; a fixed row (Flags 1: Unpolluted Crystal, Nano Input Hoods)
/// gives exactly the QL it asks. Each test uses the container from the inventory the way a client Use does.
/// </summary>
[TestClass]
public sealed class SpawnItemQualityRangeTests
{
    const int CharacterId = 7402;
    const int Placement = 64;
    const int Rolls = 300;

    const int CapsuleLow = 236635;
    const int CapsuleHigh = 238946;
    const int SafeLow = 156696;
    const int SafeHigh = 156695;
    const int BronzeChest = 286438;
    const int HoodLow = 248813;
    const int HoodHigh = 248814;
    const int UnpollutedCrystalLow = 235298;
    const int UnpollutedCrystalHigh = 235299;
    const int PurifiedCrystalLow = 229603;
    const int PurifiedCrystalHigh = 229604;

    /// <summary>SpawnItem Flags of a random loot roll into the inventory (Soul Capsule, Personal Safe, Collector chests).</summary>
    const int RandomLootRow = 3;

    /// <summary>SpawnItem Flags of a fixed item into the inventory (Unpolluted Crystal, Nano Input Hoods).</summary>
    const int FixedRow = 1;

    /// <summary>Spirits at one fixed QL each (template id 90000 + QL), as the capsule's 5D6N ladder holds them.</summary>
    static readonly int[] SpiritQualities = [1, 5, 15, 100, 186, 187, 220, 240, 250, 260, 300];

    /// <summary>Safe discs at fixed QLs (id 30000 + QL); the Grid Armor Mk I disc 4P3X is the QL 60 one.</summary>
    static readonly int[] DiscQualities = [30, 59, 60, 80, 100, 101];

    /// <summary>Collector chest children: QL 1 boxes beside QL 84, 200 and 300 items (id 60000 + QL).</summary>
    static readonly int[] CollectorQualities = [1, 84, 200, 300];

    [TestMethod]
    public void AQl250SoulCapsuleGivesSpiritsFromAQuarterBelowItsQlUpToItAndNeverAbove()
    {
        using var rig = new Rig(Catalog("5D6N", SpiritQualities, 90000), SpiritTemplates());
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            Item spirit = rig.UseContainer(CapsuleLow, CapsuleHigh, 250, "5D6N", rowQuality: 250, RandomLootRow);
            Assert.IsTrue(spirit.Quality is >= 187 and <= 250, "QL 250 capsule gave a QL " + spirit.Quality + " spirit");
            Assert.AreEqual(90000 + spirit.Quality, spirit.LowId, "a spirit comes at its own QL");
            seen.Add(spirit.Quality);
        }

        CollectionAssert.AreEquivalent(new[] { 187, 220, 240, 250 }, seen.ToArray(), "every spirit in the window comes out");
    }

    [TestMethod]
    public void AQl80SafeRowGivesItsQl60DiscAndNothingBelowSixtyOrAboveEighty()
    {
        using var rig = new Rig(Catalog("INDI", DiscQualities, 30000), DiscTemplates());
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            // A QL 100 safe asks its INDI row at QL 80 (low/high pair 30 / 80).
            Item disc = rig.UseContainer(SafeLow, SafeHigh, 100, "INDI", rowQuality: 80, RandomLootRow);
            Assert.IsTrue(disc.Quality is >= 60 and <= 80, "QL 80 safe row gave a QL " + disc.Quality + " disc");
            seen.Add(disc.Quality);
        }

        CollectionAssert.AreEquivalent(new[] { 60, 80 }, seen.ToArray(), "the QL 60 disc stays in the window, the QL 100 one above it never comes");
    }

    [TestMethod]
    public void ACollectorChestStillGivesItsQl1ItemsBesideItsHighOnes()
    {
        using var rig = new Rig(Catalog("7LEH", CollectorQualities, 60000), CollectorTemplates());
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            Item item = rig.UseContainer(BronzeChest, BronzeChest, 1, "7LEH", rowQuality: 300, RandomLootRow);
            seen.Add(item.Quality);
        }

        CollectionAssert.AreEquivalent(CollectorQualities, seen.ToArray(), "a one-id chest gives any child, QL 1 included");
    }

    [TestMethod]
    public void ARangedContainerWithNothingNearItsQlStillGivesFromItsRowWindow()
    {
        // A QL 250 capsule whose hash only reaches QL 100: nothing in 187..250, so the row's 1..250 applies as before.
        int[] low = [1, 15, 100];
        using var rig = new Rig(Catalog("5D6N", low, 90000), SpiritTemplates());
        for (int i = 0; i < 50; i++)
        {
            Item spirit = rig.UseContainer(CapsuleLow, CapsuleHigh, 250, "5D6N", rowQuality: 250, RandomLootRow);
            CollectionAssert.Contains(low, spirit.Quality);
        }
    }

    [TestMethod]
    public void ANanoInputHoodGivesItselfAtExactlyTheQlItsRowAsks()
    {
        // Bug #1070: Phasing Nano Input Hood 248813/248814 (QL 1/220) asks its own family PHNA at its QL + 1, then destroys
        // itself. Its row is a fixed one (Flags 1), so the container window does not apply: QL 150 gives QL 151, every time.
        using var rig = new Rig("{ \"PHNA\": { \"Templates\": [248813, 248814] } }",
            [.. Containers, (HoodLow, 1), (HoodHigh, 220)]);
        for (int i = 0; i < 50; i++)
        {
            Item hood = rig.UseContainer(HoodLow, HoodHigh, 150, "PHNA", rowQuality: 151, FixedRow);
            Assert.AreEqual(151, hood.Quality, "a QL 150 hood gave a QL " + hood.Quality + " hood");
            Assert.AreEqual(HoodLow, hood.LowId);
            Assert.AreEqual(HoodHigh, hood.HighId);
        }
    }

    [TestMethod]
    public void AnUnpollutedCrystalGivesAPurifiedCrystalAtExactlyItsOwnQl()
    {
        // Unpolluted Crystal 235298/235299 (QL 1/300) asks PRCR, the Purified Crystal 229603/229604, at its own QL with a
        // fixed row (Flags 1). The hash holds a different item, which the old hash-holds-the-item rule missed: a QL 250
        // crystal rolled QL 187-250. It gives QL 250, every time.
        using var rig = new Rig("{ \"PRCR\": { \"Templates\": [229603, 229604] } }",
            [.. Containers, (UnpollutedCrystalLow, 1), (UnpollutedCrystalHigh, 300), (PurifiedCrystalLow, 1), (PurifiedCrystalHigh, 300)]);
        for (int i = 0; i < 50; i++)
        {
            Item crystal = rig.UseContainer(UnpollutedCrystalLow, UnpollutedCrystalHigh, 250, "PRCR", rowQuality: 250, FixedRow);
            Assert.AreEqual(250, crystal.Quality, "a QL 250 Unpolluted Crystal gave a QL " + crystal.Quality + " Purified Crystal");
            Assert.AreEqual(PurifiedCrystalLow, crystal.LowId);
            Assert.AreEqual(PurifiedCrystalHigh, crystal.HighId);
        }
    }

    [TestMethod]
    public void ARandomLootRowWhoseHashHoldsTheContainerItselfStillRolls()
    {
        // The Flags bit decides, not whether the hash holds the container: a QL 250 capsule whose 5D6N ladder also holds the
        // capsule's own ids still rolls its random-loot row from a quarter below its QL.
        using var rig = new Rig(Catalog("5D6N", SpiritQualities, 90000).Replace("\"L001\": { \"Templates\": [90001] }",
            "\"L001\": { \"Templates\": [90001] }, \"SELF\": { \"Templates\": [236635, 238946] }").Replace("\"Children\": [", "\"Children\": [\"SELF\", "),
            SpiritTemplates());
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            Item item = rig.UseContainer(CapsuleLow, CapsuleHigh, 250, "5D6N", rowQuality: 250, RandomLootRow);
            Assert.IsTrue(item.Quality is >= 187 and <= 250, "QL 250 capsule gave a QL " + item.Quality + " item");
            seen.Add(item.Quality);
        }

        Assert.IsTrue(seen.Count > 1, "a random-loot row rolls, it does not give one fixed QL");
    }

    static string Catalog(string hash, int[] qualities, int idBase)
    {
        IEnumerable<string> leaves = qualities.Select(ql => $"\"L{ql:D3}\": {{ \"Templates\": [{idBase + ql}] }}");
        string children = string.Join(", ", qualities.Select(ql => $"\"L{ql:D3}\""));
        return $"{{ \"{hash}\": {{ \"Children\": [{children}] }}, {string.Join(", ", leaves)} }}";
    }

    static (int Id, int Quality)[] Containers =>
        [(CapsuleLow, 1), (CapsuleHigh, 300), (SafeLow, 40), (SafeHigh, 100), (BronzeChest, 1)];

    static (int Id, int Quality)[] SpiritTemplates()
        => Containers.Concat(SpiritQualities.Select(ql => (90000 + ql, ql))).ToArray();

    static (int Id, int Quality)[] DiscTemplates()
        => Containers.Concat(DiscQualities.Select(ql => (30000 + ql, ql))).ToArray();

    static (int Id, int Quality)[] CollectorTemplates()
        => Containers.Concat(CollectorQualities.Select(ql => (60000 + ql, ql))).ToArray();

    static Identity Slot => new() { Type = IdentityType.Inventory, Instance = Placement };

    /// <summary>The hash part of <see cref="IGameData"/>, served from <paramref name="catalog"/>; anything else fails the test.</summary>
    static IGameData HashData(HashItemCatalog catalog) => Fake<IGameData>((method, args) =>
    {
        switch (method.Name)
        {
            case nameof(IGameData.IsSpawnAllItemHash):
                return false;
            case nameof(IGameData.CanResolveItemHash):
                return catalog.CanResolveItem((string)args![0]!);
            case nameof(IGameData.CollectHashLeafInstances):
                catalog.CollectLeafInstances((string)args![0]!, (List<HashInstance>)args[1]!);
                return null;
            case nameof(IGameData.CollectHashSpawns):
                catalog.CollectSpawns((string)args![0]!, (List<HashInstance>)args[1]!, args.Length > 2 ? (Func<string, string, bool>?)args[2] : null);
                return null;
            case nameof(IGameData.TryResolveHashInstance):
            {
                bool found = catalog.TryResolveInstance((string)args![0]!, out HashInstance instance);
                args[1] = instance;
                return found;
            }
            default:
                throw new AssertFailedException("Unexpected IGameData call " + method.Name);
        }
    });

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly ItemUseService Uses;
        readonly Session _session = new();
        readonly Playfield _world = Blank<Playfield>();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        int _nextInstance = 650001;

        internal Rig(string hashes, params (int Id, int Quality)[] templates)
        {
            var items = new Items();
            var catalog = new Templates(templates);
            IGameData data = HashData(HashItemCatalog.Parse(hashes));

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, items) { FirstName = "Opener" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, items);
            Player.Stats.Set(CharacterStat.Level, 200);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.EnterOnline(_session);

            var registry = new DynelRegistry();
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4582 });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Player.Playfield = _world;
            Player.Position = new Vector3(100f, 10f, 100f);
            registry.Register(Player);

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => id == CharacterId ? Player : null, () => [Player], persistence, Log);
            var moves = new InventoryMoveService(Log, _flush, new InventoryActionService(persistence, _flush, new Ids(), Log));
            Uses = new ItemUseService(_world, Log, moves, Fake<IInventoryRepository>(), items);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4582, null))
                .AddSingleton(_flush)
                .AddSingleton(moves)
                .AddSingleton(Uses)
                .AddSingleton(data)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new HashItemMinter(data, catalog, items))
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
        }

        /// <summary>
        /// Puts a container of ids <paramref name="lowId"/>/<paramref name="highId"/> at QL <paramref name="quality"/> in the
        /// inventory, its OnUse SpawnItem row asking <paramref name="hash"/> at <paramref name="rowQuality"/>, min 0, Flags
        /// <paramref name="flags"/> (bit 1 into the inventory, bit 2 a random loot roll), then DestroyItem; uses it as a client Use does and returns (and takes back out) the one item
        /// it gave, so the next roll starts from an empty inventory.
        /// </summary>
        internal Item UseContainer(int lowId, int highId, int quality, string hash, int rowQuality, int flags)
        {
            var template = new ItemTemplate
            {
                Id = lowId,
                Name = "Container",
                Quality = quality,
                Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = (int)CanFlags.Use },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.SpawnItem, Target = (int)ItemTarget.User,
                            Arguments = [hash, rowQuality, 0, 0, flags, 0, 0, 0]
                        },
                        new ItemSpell { FunctionType = (int)FunctionType.DestroyItem, Target = (int)ItemTarget.User, Arguments = [] }
                    ]
                }
            };
            var container = new Item { LowId = lowId, HighId = highId, Quality = quality, StackCount = 1, Definition = template };
            container.AssignInstanceId(_nextInstance++);
            Assert.IsTrue(Player.Inventory.Inventory.Add(Placement, container));

            Assert.IsTrue(Player.Inventory.TryGetUseItem(Slot, out Item used));
            Assert.AreEqual(ItemUseStart.Executed, Uses.TryBegin(Player, Slot, used), Log.Problems);

            KeyValuePair<int, Item>[] carried = Player.Inventory.Inventory.Content.ToArray();
            Assert.IsFalse(carried.Any(entry => ReferenceEquals(entry.Value, container)), "the container is used up");
            Assert.AreEqual(1, carried.Length, "one row gives one item");
            Assert.AreEqual(0, Player.Inventory.Overflow.Content.Count);
            Player.Inventory.Inventory.Remove(carried[0].Key);
            return carried[0].Value;
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
    }

    sealed class Items : IItemBuilder
    {
        int _next = 700000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates((int Id, int Quality)[] templates) : IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _byId = templates.ToDictionary(t => t.Id, t => new ItemTemplate { Id = t.Id, Quality = t.Quality });

        public bool TryGet(int aoid, out ItemTemplate template) => _byId.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => _byId[aoid];
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>, or fails the test when there is none.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
