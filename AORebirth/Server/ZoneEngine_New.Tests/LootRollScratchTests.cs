#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;

namespace ZoneEngine_New.Tests;

/// <summary>
/// A corpse's loot roll runs on the playfield tick and used to allocate a list, a closure and a visit set per table
/// row; it now works from per-thread scratch and a shared chance roller. These pin the roll's results (window, capacity,
/// equipment spawns) and that many playfield threads rolling at once stay correct.
/// </summary>
[TestClass]
public sealed class LootRollScratchTests
{
    /// <summary>Discs at fixed QLs 30, 60, 80 and 100 (the last one Special), beside one family scaling QL 1..200.</summary>
    const string Catalog = """
        {
          "INDI": { "Children": ["4P3X", "D060", "D080", "D100"] },
          "4P3X": { "Templates": [30030] },
          "D060": { "Templates": [30060] },
          "D080": { "Templates": [30080] },
          "D100": { "Templates": [30100] },
          "SCAL": { "Templates": [40001, 40200] },
          "MIXD": { "Children": ["4P3X", "SCAL"] },
          "SNCP": { "Children": ["NC03", "NC07"], "SpawnAll": true },
          "NC03": { "Templates": [50003] },
          "NC07": { "Templates": [50007] }
        }
        """;

    static readonly (int Id, int Quality, int Flags)[] Templates =
    [
        (30030, 30, 0), (30060, 60, 0), (30080, 80, 0), (30100, 100, (int)ItemFlags.Special),
        (40001, 1, 0), (40200, 200, 0), (50003, 3, 0), (50007, 7, 0)
    ];

    [TestMethod]
    public void ARollOnlyDropsFamiliesTheWindowAllows()
    {
        HashItemMinter minter = Minter();
        var rolled = new List<(int LowId, int HighId, int Quality)>();
        var seen = new HashSet<int>();
        for (int i = 0; i < 400; i++)
        {
            rolled.Clear();
            minter.RollSpawnIds("INDI", 50, 90, 70, rolled);
            Assert.AreEqual(1, rolled.Count, "one family per roll of a plain category");
            seen.Add(rolled[0].LowId);
            Assert.IsTrue(rolled[0].Quality is >= 50 and <= 90 || rolled[0].LowId == 30100, "QL inside the window (a Special family ignores it)");
        }

        CollectionAssert.DoesNotContain(seen.ToList(), 30030, "QL 30 is below the window");
        CollectionAssert.Contains(seen.ToList(), 30060);
        CollectionAssert.Contains(seen.ToList(), 30080);
        CollectionAssert.Contains(seen.ToList(), 30100);
    }

    [TestMethod]
    public void IgnoreLevelLetsEveryFamilyDropAtTheRollClampedIntoItsRange()
    {
        HashItemMinter minter = Minter();
        var rolled = new List<(int LowId, int HighId, int Quality)>();
        var seen = new HashSet<int>();
        for (int i = 0; i < 400; i++)
        {
            rolled.Clear();
            minter.RollSpawnIds("MIXD", 150, 150, 150, rolled, ignoreLevel: true);
            Assert.AreEqual(1, rolled.Count);
            seen.Add(rolled[0].LowId);
            if (rolled[0].LowId == 30030)
                Assert.AreEqual(30, rolled[0].Quality, "a fixed-QL disc drops at its own QL");
            else
                Assert.AreEqual(150, rolled[0].Quality, "the scaling family drops at the roll");
        }

        CollectionAssert.Contains(seen.ToList(), 30030);
        CollectionAssert.Contains(seen.ToList(), 40001);
    }

    [TestMethod]
    public void ASpawnAllCategoryStillDropsEveryBranch()
    {
        HashItemMinter minter = Minter();
        var rolled = new List<(int LowId, int HighId, int Quality)>();
        minter.RollSpawnIds("SNCP", 1, 10, 5, rolled);
        CollectionAssert.AreEquivalent(new[] { 50003, 50007 }, rolled.Select(r => r.LowId).ToArray());
    }

    [TestMethod]
    public void EightPlayfieldThreadsRollingAtOnceAllGetCorrectResults()
    {
        HashItemMinter minter = Minter();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.For(0, 8, thread =>
        {
            var rolled = new List<(int LowId, int HighId, int Quality)>();
            for (int i = 0; i < 3000; i++)
            {
                rolled.Clear();
                // Two windows interleaved on every thread: the per-thread window must not leak between calls.
                bool low = (i & 1) == 0;
                minter.RollSpawnIds("INDI", low ? 20 : 70, low ? 40 : 90, low ? 30 : 80, rolled);
                if (rolled.Count != 1)
                {
                    failures.Add("thread " + thread + " roll " + i + ": " + rolled.Count + " results");
                    continue;
                }

                int expectedLow = low ? 30030 : 0;
                if (low && rolled[0].LowId is not (30030 or 30100))
                    failures.Add("thread " + thread + " roll " + i + ": low window gave " + rolled[0].LowId);
                if (!low && rolled[0].LowId is not (30080 or 30100))
                    failures.Add("thread " + thread + " roll " + i + ": high window gave " + rolled[0].LowId);
                _ = expectedLow;
            }
        });

        Assert.AreEqual(0, failures.Count, string.Join("\n", failures.Take(5)));
    }

    [TestMethod]
    public void AnItemTableRollRespectsRepeatsCapacityAndChance()
    {
        HashItemMinter minter = Minter();
        var table = new List<MobItemTableEntry>
        {
            new() { Hash = "D060", Chance = 100, Repeats = 3 },
            new() { Hash = "D080", Chance = 0, Repeats = 5 },
            new() { Hash = "SNCP", Chance = 100, Repeats = 1, IgnoreLevel = true }
        };

        var rolled = new List<(int LowId, int HighId, int Quality)>();
        LootableDynel.RollItemTable(table, 60, minter, capacity: 10, qualityVariancePercent: 0, rolled);
        Assert.AreEqual(3, rolled.Count(r => r.LowId == 30060), "three repeats at 100%");
        Assert.AreEqual(0, rolled.Count(r => r.LowId == 30080), "a 0% row never drops");
        Assert.AreEqual(2, rolled.Count(r => r.LowId is 50003 or 50007), "a SpawnAll row that ignores level gives both crystals");

        rolled.Clear();
        LootableDynel.RollItemTable(table, 60, minter, capacity: 2, qualityVariancePercent: 0, rolled);
        Assert.AreEqual(2, rolled.Count, "the corpse's capacity caps the roll");

        // Rolling into a list that already holds a drop keeps it and counts capacity from there.
        rolled.Clear();
        rolled.Add((1, 1, 1));
        LootableDynel.RollItemTable(table, 60, minter, capacity: 1, qualityVariancePercent: 0, rolled);
        Assert.AreEqual(2, rolled.Count);
        Assert.AreEqual((1, 1, 1), rolled[0]);
    }

    [TestMethod]
    public void EquipmentSpawnsComeFromOnWearSpawnItemFunctionsOnly()
    {
        HashItemMinter minter = Minter();
        var spawns = new ItemSpell { FunctionType = (int)FunctionType.SpawnItem, Arguments = ["D060", 60] };
        var other = new ItemSpell { FunctionType = (int)FunctionType.Hit, Arguments = [1, 2, 3, 4] };
        var onUse = new ItemSpell { FunctionType = (int)FunctionType.SpawnItem, Arguments = ["D080", 80] };
        var worn = new Item
        {
            LowId = 1, HighId = 1, Quality = 1, Source = ItemSource.Other,
            Definition = new ItemTemplate
            {
                Id = 1,
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnWear] = [other, spawns],
                    [EventType.OnUse] = [onUse]
                }
            }
        };

        var rolled = new List<(int LowId, int HighId, int Quality)>();
        EquipmentLoot.Roll([worn], minter, capacity: 5, qualityVariancePercent: 0, rolled);
        Assert.AreEqual(1, rolled.Count);
        Assert.AreEqual(30060, rolled[0].LowId);

        rolled.Clear();
        EquipmentLoot.Roll([worn, worn, worn], minter, capacity: 2, qualityVariancePercent: 0, rolled);
        Assert.AreEqual(2, rolled.Count, "capacity caps equipment spawns too");
    }

    static HashItemMinter Minter()
        => new(HashData(HashItemCatalog.Parse(Catalog)), new TemplateCatalog(), new Items());

    /// <summary>The hash part of <see cref="IGameData"/>, served from <paramref name="catalog"/>; anything else fails the test.</summary>
    static IGameData HashData(HashItemCatalog catalog) => Fake<IGameData>((method, args) =>
    {
        switch (method.Name)
        {
            case nameof(IGameData.IsSpawnAllItemHash):
                return catalog.IsSpawnAll((string)args![0]!);
            case nameof(IGameData.CollectHashLeafInstances):
                catalog.CollectLeafInstances((string)args![0]!, (List<HashInstance>)args[1]!);
                return null;
            case nameof(IGameData.CollectHashSpawns):
                catalog.CollectSpawns((string)args![0]!, (List<HashInstance>)args[1]!, args.Length > 2 ? (Func<string, string, bool>?)args[2] : null);
                return null;
            case nameof(IGameData.TryGetHashInstance):
            {
                bool found = catalog.TryGetInstance((string)args![0]!, out HashInstance instance);
                args[1] = instance;
                return found;
            }
            case nameof(IGameData.TryResolveHashInstance):
            {
                bool found = catalog.TryResolveInstance((string)args![0]!, out HashInstance instance);
                args[1] = instance;
                return found;
            }
            case nameof(IGameData.TryGetHashTemplate):
            {
                bool found = catalog.TryGetCategory((string)args![0]!, out IReadOnlyList<string> children);
                args[1] = children;
                return found;
            }
            default:
                throw new AssertFailedException("Unexpected IGameData call " + method.Name);
        }
    });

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

    sealed class TemplateCatalog : IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _byId =
            Templates.ToDictionary(t => t.Id, t => new ItemTemplate { Id = t.Id, Quality = t.Quality, Flags = t.Flags });

        public bool TryGet(int aoid, out ItemTemplate template) => _byId.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => _byId[aoid];
    }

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
}
