#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Every minted item used to get its own deep copy of the effective definition (stats, attack, defend, spell lists,
/// actions). The production zone minted ~100 items a second, almost all NPC equipment of the same few hundred
/// (low, high, QL) tuples, so items of one tuple now share one definition. The shared definition is read-only by
/// convention; the one writer (a stored stats blob) gets a private copy.
/// </summary>
[TestClass]
public sealed class ItemDefinitionCacheTests
{
    const int LowId = 1001;
    const int HighId = 1002;

    [TestMethod]
    public void ItemsOfOneTupleShareOneDefinition()
    {
        var builder = new ItemBuilder(Catalog(), new SilentLogger());

        Item a = builder.Create(LowId, HighId, 100, ItemSource.Other);
        Item b = builder.Create(LowId, HighId, 100, ItemSource.Other);
        ItemTemplate template = builder.CreateTemplate(LowId, HighId, 100);

        Assert.AreSame(a.Definition, b.Definition, "two items of one tuple share the definition");
        Assert.AreSame(a.Definition, template, "CreateTemplate hands out the same shared definition");
        Assert.AreEqual(1, builder.CachedDefinitionCount);
    }

    [TestMethod]
    public void AnotherQualityOrTemplateGetsItsOwnDefinition()
    {
        var builder = new ItemBuilder(Catalog(), new SilentLogger());

        Item ql100 = builder.Create(LowId, HighId, 100, ItemSource.Other);
        Item ql150 = builder.Create(LowId, HighId, 150, ItemSource.Other);
        Item single = builder.Create(LowId, LowId, 1, ItemSource.Other);

        Assert.AreNotSame(ql100.Definition, ql150.Definition);
        Assert.AreNotSame(ql100.Definition, single.Definition);
        Assert.AreEqual(100, ql100.Definition.Quality);
        Assert.AreEqual(150, ql150.Definition.Quality);
        Assert.AreEqual(3, builder.CachedDefinitionCount);
    }

    [TestMethod]
    public void TheSharedDefinitionIsWhatAFreshBuildGives()
    {
        var catalog = Catalog();
        var cached = new ItemBuilder(catalog, new SilentLogger());
        var fresh = new ItemBuilder(catalog, new SilentLogger());

        cached.Create(LowId, HighId, 100, ItemSource.Other);
        ItemTemplate shared = cached.Create(LowId, HighId, 100, ItemSource.Other).Definition;
        ItemTemplate rebuilt = fresh.CreateTemplate(LowId, HighId, 100);

        CollectionAssert.AreEquivalent(new List<KeyValuePair<CharacterStat, int>>(rebuilt.Stats), new List<KeyValuePair<CharacterStat, int>>(shared.Stats));
        CollectionAssert.AreEquivalent(new List<KeyValuePair<CharacterStat, int>>(rebuilt.Attack), new List<KeyValuePair<CharacterStat, int>>(shared.Attack));
        Assert.AreEqual(rebuilt.Quality, shared.Quality);
        Assert.AreEqual(rebuilt.MultipleCount, shared.MultipleCount);
        Assert.AreEqual(rebuilt.SpellList.Count, shared.SpellList.Count);
        // Interpolation itself is unchanged: halfway between 10 and 110 at QL 100 of 1..200.
        Assert.AreEqual(60, shared.Stats[CharacterStat.Value]);
    }

    [TestMethod]
    public void AStoredStatsBlobGetsAPrivateCopyAndLeavesTheSharedDefinitionAlone()
    {
        var catalog = Catalog();
        var builder = new ItemBuilder(catalog, new SilentLogger());
        Item plain = builder.Create(LowId, HighId, 100, ItemSource.Other);

        byte[] blob = new byte[8];
        BitConverter.GetBytes((int)CharacterStat.Value).CopyTo(blob, 0);
        BitConverter.GetBytes(5).CopyTo(blob, 4);
        Item stored = builder.Create(LowId, HighId, 100, ItemSource.Other, stackCount: 1, instanceId: 77, identity: null, statsBlob: blob);
        Item plainAgain = builder.Create(LowId, HighId, 100, ItemSource.Other);

        Assert.AreNotSame(plain.Definition, stored.Definition, "the blob item owns its definition");
        Assert.AreEqual(5, stored.Definition.Stats[CharacterStat.Value]);
        Assert.AreEqual(60, plain.Definition.Stats[CharacterStat.Value], "the shared definition kept its value");
        Assert.AreSame(plain.Definition, plainAgain.Definition, "the shared definition is still the cached one");
        Assert.AreEqual(10, catalog.Require(LowId).Stats[CharacterStat.Value], "the catalog template is untouched");
        Assert.AreEqual(110, catalog.Require(HighId).Stats[CharacterStat.Value]);
    }

    [TestMethod]
    public void ACatalogReloadIsNoticedOnTheNextLookup()
    {
        var catalog = Catalog();
        var builder = new ItemBuilder(catalog, new SilentLogger());
        ItemTemplate before = builder.CreateTemplate(LowId, LowId, 1);
        Assert.AreEqual(10, before.Stats[CharacterStat.Value]);

        // items.dat reloaded: the catalog holds new template objects.
        catalog.Replace(LowId, Template(LowId, 1, value: 42));

        ItemTemplate after = builder.CreateTemplate(LowId, LowId, 1);
        Assert.AreNotSame(before, after);
        Assert.AreEqual(42, after.Stats[CharacterStat.Value]);
        Assert.AreSame(after, builder.CreateTemplate(LowId, LowId, 1), "and the new one is cached in turn");
    }

    [TestMethod]
    public void AnUnknownTemplateIsCachedToo()
    {
        var builder = new ItemBuilder(Catalog(), new SilentLogger());
        Item a = builder.Create(555555, 555555, 1, ItemSource.Other);
        Item b = builder.Create(555555, 555555, 1, ItemSource.Other);
        Assert.AreSame(a.Definition, b.Definition);
        Assert.AreEqual("Unknown 555555", a.Name);
    }

    [TestMethod]
    public void ManyThreadsMintingTheSameTupleEndWithOneSharedDefinition()
    {
        var builder = new ItemBuilder(Catalog(), new SilentLogger());
        var definitions = new ItemTemplate[8 * 500];
        Parallel.For(0, 8, thread =>
        {
            for (int i = 0; i < 500; i++)
                definitions[thread * 500 + i] = builder.Create(LowId, HighId, 100, ItemSource.Other).Definition;
        });

        // A race may build the definition more than once, but once the cache holds one, everyone gets that one.
        ItemTemplate settled = builder.CreateTemplate(LowId, HighId, 100);
        Assert.AreSame(settled, builder.Create(LowId, HighId, 100, ItemSource.Other).Definition);
        foreach (ItemTemplate definition in definitions)
            Assert.AreEqual(60, definition.Stats[CharacterStat.Value]);
        Assert.AreEqual(1, builder.CachedDefinitionCount);
    }

    /// <summary>
    /// A login builds its items' definitions before the playfield's tick applies them: the tick finds every one ready and
    /// gives the character exactly what it would have. An item nothing knows does not fail the login.
    /// </summary>
    [TestMethod]
    public void ALoginsItemDefinitionsAreReadyBeforeTheTickNeedsThem()
    {
        var builder = new ItemBuilder(Catalog(), new SilentLogger());
        var hydrator = new PlayerHydrator(builder, new ZoneEngine_New.Core.GameData.GameDataStore(new SilentLogger()));
        static ItemInstanceRecord Row(int instance, int low, int high) => new() { InstanceId = instance, LowId = low, HighId = high, Quality = 100, StackCount = 1 };
        ItemInstanceRecord sword = Row(7, LowId, HighId);
        var hydration = new CharacterHydrationResult
        {
            Items = [sword, Row(8, LowId, HighId), Row(9, 555555, 555555)],
            ActiveNanos = [new ActiveNanoRecord { NanoId = LowId }],
        };

        hydrator.PrepareDefinitions(hydration);
        int prepared = builder.CachedDefinitionCount;
        Assert.AreEqual(3, prepared, "one per different item and nano");

        foreach (ItemInstanceRecord row in hydration.Items)
            Assert.IsTrue(builder.TryFromInstanceRecord(row, out Item _));
        Assert.IsTrue(builder.TryFromInstanceRecord(sword, out Item item));
        Assert.AreEqual((7, 1, 60), (item.InstanceId, item.StackCount, item.Definition.Stats[CharacterStat.Value]));
        Assert.AreEqual(prepared, builder.CachedDefinitionCount, "the tick builds none");
    }

    static ReloadableCatalog Catalog()
        => new ReloadableCatalog()
            .Replace(LowId, Template(LowId, 1, value: 10))
            .Replace(HighId, Template(HighId, 200, value: 110));

    static ItemTemplate Template(int id, int quality, int value)
        => new()
        {
            Id = id,
            Name = "Test item " + id,
            Quality = quality,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Value] = value, [CharacterStat.ItemClass] = 1 },
            Attack = new Dictionary<CharacterStat, int> { [(CharacterStat)102] = 100 },
            SpellList = new Dictionary<AORebirth.Enums.EventType, List<ItemSpell>>
            {
                [AORebirth.Enums.EventType.OnWear] = [new ItemSpell { FunctionType = 53045, Arguments = [1, quality] }]
            }
        };

    sealed class ReloadableCatalog : IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _templates = new();

        public ReloadableCatalog Replace(int id, ItemTemplate template)
        {
            _templates[id] = template;
            return this;
        }

        public bool TryGet(int aoid, out ItemTemplate template) => _templates.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => _templates[aoid];
    }

    sealed class SilentLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
