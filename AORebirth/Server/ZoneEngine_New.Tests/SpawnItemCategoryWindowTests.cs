#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Team request #41: an OnUse SpawnItem on a category (Personal Safe 156695 asks INDI at QL 80) only ever gave the children
/// reaching the top of the request, so a fixed-QL child below it (the Grid Armor Mk I disc 4P3X at QL 60) never came out.
/// The row's min..max QL is a window now: any family in it may come, none outside it, one item per row.
/// </summary>
[TestClass]
public sealed class SpawnItemCategoryWindowTests
{
    const int Rolls = 400;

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
          "HIGH": { "Children": ["D100", "D150"] },
          "D150": { "Templates": [30150] },
          "SNCP": { "Children": ["NC03", "NC07"], "SpawnAll": true },
          "NC03": { "Templates": [50003] },
          "NC07": { "Templates": [50007] },
          "SITU": { "Templates": [284300] }
        }
        """;

    static readonly (int Id, int Quality, int Flags)[] Templates =
    [
        (30030, 30, 0), (30060, 60, 0), (30080, 80, 0), (30100, 100, (int)ItemFlags.Special), (30150, 150, 0),
        (40001, 1, 0), (40200, 200, 0), (50003, 3, 0), (50007, 7, 0), (284300, 200, 0)
    ];

    [TestMethod]
    public void ACategoryAskedAtQl80GivesEveryChildUpToItAndNoneAbove()
    {
        HashItemMinter minter = Minter();
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            var minted = new List<Item>();
            minter.MintSpawnItem("INDI", 1, 80, ItemSource.Other, minted);
            Assert.AreEqual(1, minted.Count, "one item per row");
            Item item = minted[0];
            Assert.AreNotEqual(30100, item.LowId, "the QL 100 disc lies above the window, Special or not");
            Assert.AreEqual(item.LowId - 30000, item.Quality, "a fixed-QL disc comes at its own QL");
            seen.Add(item.LowId);
        }

        CollectionAssert.AreEquivalent(new[] { 30030, 30060, 30080 }, seen.ToArray(), "every disc the window allows comes out");
    }

    [TestMethod]
    public void OneFamilyAtManyQualitiesGivesTheAskedQualityOrItsTop()
    {
        HashItemMinter minter = Minter();
        var minted = new List<Item>();

        minter.MintSpawnItem("SCAL", 1, 80, ItemSource.Other, minted);
        minter.MintSpawnItem("SCAL", 1, 250, ItemSource.Other, minted);

        Assert.AreEqual(2, minted.Count);
        Assert.AreEqual(80, minted[0].Quality);
        Assert.AreEqual(200, minted[1].Quality);
    }

    [TestMethod]
    public void AWindowWithALowestQualityNeverGivesAFamilyEntirelyBelowIt()
    {
        HashItemMinter minter = Minter();
        var seen = new HashSet<int>();
        for (int i = 0; i < Rolls; i++)
        {
            var minted = new List<Item>();
            minter.MintSpawnItem("MIXD", 50, 80, ItemSource.Other, minted);
            Assert.AreEqual(1, minted.Count);
            Assert.AreNotEqual(30030, minted[0].LowId, "the QL 30 disc lies below min QL 50");
            Assert.AreEqual(80, minted[0].Quality, "the scaling family comes at the top of the window");
            seen.Add(minted[0].LowId);
        }

        seen.Clear();
        for (int i = 0; i < Rolls; i++)
        {
            var minted = new List<Item>();
            minter.MintSpawnItem("INDI", 50, 80, ItemSource.Other, minted);
            Assert.AreEqual(1, minted.Count);
            Assert.IsTrue(minted[0].Quality is >= 50 and <= 80, "QL " + minted[0].Quality);
            seen.Add(minted[0].LowId);
        }

        CollectionAssert.AreEquivalent(new[] { 30060, 30080 }, seen.ToArray());
    }

    [TestMethod]
    public void ACategoryEntirelyAboveTheWindowGivesNothing()
    {
        HashItemMinter minter = Minter();
        var minted = new List<Item>();

        minter.MintSpawnItem("HIGH", 1, 80, ItemSource.Other, minted);

        Assert.AreEqual(0, minted.Count, "two templates above the request: no only-template fallback either");
    }

    [TestMethod]
    public void TheSpawnAllLowQualityRuleAndTheOnlyTemplateFallbackStillHold()
    {
        HashItemMinter minter = Minter();
        var crystals = new List<Item>();
        var unit = new List<Item>();

        minter.MintSpawnItem("SNCP", 1, 1, ItemSource.Other, crystals);
        minter.MintSpawnItem("SITU", 1, 1, ItemSource.Other, unit);

        CollectionAssert.AreEquivalent(new[] { 3, 7 }, crystals.Select(item => item.Quality).ToArray(),
            "a SpawnAll leaf above the request mints at its lowest QL");
        Assert.AreEqual(200, unit.Single().Quality, "a hash with one template mints it at its own QL");
    }

    static HashItemMinter Minter()
        => new(HashData(HashItemCatalog.Parse(Catalog, new Random(1234))), new TemplateCatalog(), new Items());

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
