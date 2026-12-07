#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;

namespace ZoneEngine_New.Tests;

/// <summary>
/// A boss's corpse loot comes from its worn Boss Modifier and Lootgiver items' OnWear SpawnItem hashes. The pick took only
/// the families reaching the highest QL at or below the roll, so a level 200 boss (window 150-250) dropped the one weapon
/// reaching past 200 on 40% of corpses and the four QL 179 discs on the rest, and the hundreds of other families in the
/// hash almost never. Every family whose QL range overlaps the window is now equally likely.
/// </summary>
[TestClass]
public sealed class EquipmentLootSpreadTests
{
    const int Rifle = 1001;
    const int RifleHigh = 1002;
    const int Pistol = 1003;
    const int PistolHigh = 1004;
    const int OldSword = 1005;
    const int OldSwordHigh = 1006;
    static readonly int[] Discs = [1011, 1012, 1013, 1014];

    const string Hashes = """
        {
          "BOSS": { "Children": ["RIFL", "PIST", "OLDS", "DSC1", "DSC2", "DSC3", "DSC4"] },
          "RIFL": { "Templates": [1001, 1002] },
          "PIST": { "Templates": [1003, 1004] },
          "OLDS": { "Templates": [1005, 1006] },
          "DSC1": { "Templates": [1011] },
          "DSC2": { "Templates": [1012] },
          "DSC3": { "Templates": [1013] },
          "DSC4": { "Templates": [1014] }
        }
        """;

    static readonly (int Id, int Quality)[] Qualities =
    [
        (Rifle, 1), (RifleHigh, 240),
        (Pistol, 1), (PistolHigh, 150),
        (OldSword, 1), (OldSwordHigh, 100),
        (1011, 179), (1012, 179), (1013, 179), (1014, 179)
    ];

    [TestMethod]
    public void ALevel200BossDropsEveryFamilyInItsWindowAboutEquallyOften()
    {
        HashItemMinter minter = Minter(Hashes, Qualities);
        Item[] worn = [Lootgiver("BOSS", 200)];
        const int corpses = 6000;
        var drops = new List<(int LowId, int HighId, int Quality)>();

        for (int i = 0; i < corpses; i++)
            EquipmentLoot.Roll(worn, minter, Corpse.LootCapacity, 25, drops);

        Assert.AreEqual(corpses, drops.Count, "one item per SpawnItem, every corpse");

        // Rifle 1-240, Pistol 1-150 and the four QL 179 discs overlap 150-250: six families, about 1000 drops each.
        var byFamily = drops.GroupBy(d => d.LowId).ToDictionary(g => g.Key, g => g.Count());
        foreach (int family in new[] { Rifle, Pistol }.Concat(Discs))
        {
            int count = byFamily.GetValueOrDefault(family);
            Assert.IsTrue(count is > 800 and < 1200, $"family {family} dropped {count} of {corpses}, expected about 1000");
        }

        Assert.IsFalse(byFamily.ContainsKey(OldSword), "a family topping out at QL 100 is below a QL 150-250 window");
    }

    [TestMethod]
    public void EachDropsAtTheRolledQualityClampedIntoItsOwnRange()
    {
        HashItemMinter minter = Minter(Hashes, Qualities);
        Item[] worn = [Lootgiver("BOSS", 200)];
        var drops = new List<(int LowId, int HighId, int Quality)>();

        for (int i = 0; i < 3000; i++)
            EquipmentLoot.Roll(worn, minter, Corpse.LootCapacity, 25, drops);

        foreach ((int lowId, int highId, int quality) in drops)
        {
            if (Discs.Contains(lowId))
                Assert.AreEqual(179, quality);
            else if (lowId == Pistol)
                Assert.AreEqual(150, quality, "the pistol only reaches the window's bottom");
            else
                Assert.IsTrue(lowId == Rifle && highId == RifleHigh && quality is >= 150 and <= 240, $"{lowId}/{highId} QL {quality}");
        }

        Assert.IsTrue(drops.Any(d => d.LowId == Rifle && d.Quality < 200), "the rifle rolls across the window, not only above 200");
    }

    [TestMethod]
    public void AHashEntirelyBelowTheWindowStillDropsItsHighestFamily()
    {
        HashItemMinter minter = Minter(
            """{ "LOWS": { "Children": ["OLDS"] }, "OLDS": { "Templates": [1005, 1006] } }""",
            (OldSword, 1), (OldSwordHigh, 100));
        var drops = new List<(int LowId, int HighId, int Quality)>();

        EquipmentLoot.Roll([Lootgiver("LOWS", 200)], minter, Corpse.LootCapacity, 25, drops);

        Assert.AreEqual((OldSword, OldSwordHigh, 100), drops.Single());
    }

    [TestMethod]
    public void TheCorpseCapacityStillLimitsTheDrops()
    {
        HashItemMinter minter = Minter(Hashes, Qualities);
        Item[] worn = Enumerable.Range(0, Corpse.LootCapacity + 3).Select(_ => Lootgiver("BOSS", 200)).ToArray();
        var drops = new List<(int LowId, int HighId, int Quality)>();

        EquipmentLoot.Roll(worn, minter, Corpse.LootCapacity, 25, drops);

        Assert.AreEqual(Corpse.LootCapacity, drops.Count);
    }

    /// <summary>A Lootgiver as items.dat has it: OnWear SpawnItem hash, QL, min 0, TimeExist, Flags 3.</summary>
    static Item Lootgiver(string hash, int quality)
    {
        var template = new ItemTemplate
        {
            Id = 202328,
            Name = "Lootgiver Type D",
            Quality = quality,
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnWear] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.SpawnItem, Target = (int)ItemTarget.User,
                        Arguments = [hash, quality, 0, -1, 3, 0, 0, 0]
                    }
                ]
            }
        };
        return new Item { LowId = 202328, HighId = 202328, Quality = quality, StackCount = 1, Definition = template };
    }

    static HashItemMinter Minter(string hashes, params (int Id, int Quality)[] templates)
        => new(HashData(HashItemCatalog.Parse(hashes)), new Templates(templates), new Items());

    static IGameData HashData(HashItemCatalog catalog) => Fake<IGameData>((method, args) =>
    {
        switch (method.Name)
        {
            case nameof(IGameData.CollectHashLeafInstances):
                catalog.CollectLeafInstances((string)args![0]!, (List<HashInstance>)args[1]!);
                return null;
            default:
                throw new AssertFailedException("Unexpected IGameData call " + method.Name);
        }
    });

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => throw new AssertFailedException("the roll builds no items");

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new AssertFailedException("the roll builds no items");

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates((int Id, int Quality)[] templates) : IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _byId = templates.ToDictionary(t => t.Id, t => new ItemTemplate { Id = t.Id, Quality = t.Quality });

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
