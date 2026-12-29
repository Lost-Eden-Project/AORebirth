namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AODB.Common.RDBObjects;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using EventType = AORebirth.Enums.EventType;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The Crypt of Home (4805) levers bring in real monsters. Live defect: the placed objects' spawn hashes were read
/// backwards (NECR as RCEN) and their positions dropped, so a pulled lever put the "To Be Determined" placeholder on the
/// player. Expected monsters, levels, spots and delays: retail capture 2026-12-28 (20261228-163955Z.log). Runs on the
/// private GameData; Inconclusive without it.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class CryptLeverSpawnTests
{
    const int Crypt = 4805;
    const int AdonisAbyss = 4873;
    const uint ThroneHallSwitch = 0xC00312C5;
    const uint SewerLever = 0xC00512C5;
    const uint DoorLever = 0xC00712C5;

    static readonly Lazy<GameDataStore> Data = new(() => new GameDataStore(new StubLogger()));

    [TestMethod]
    [DataRow(ThroneHallSwitch, "Necromancer", 90, 205939, 5, new[] { 304, 34, 225, 304, 34, 217 })]
    [DataRow(SewerLever, "Awakened Pit Demon", 80, 205943, 0, new[] { 271, 33, 280 })]
    [DataRow(DoorLever, "Eclipser", 70, 205925, 5, new[] { 215, 62, 157 })]
    public void ALeverBringsInItsRetailMonstersAtTheirSpots(
        uint lever, string name, int level, int monsterData, int delaySeconds, int[] spots)
    {
        using var world = new World();
        world.Pull(lever, world.First);
        if (delaySeconds > 0)
        {
            world.Advance(delaySeconds - 0.5);
            Assert.AreEqual(0, world.Npcs.Length, "Retail brings them in " + delaySeconds + " s after the pull.");
        }
        world.Advance(3);

        NpcCharacter[] npcs = world.Npcs;
        Assert.AreEqual(spots.Length / 3, npcs.Length);
        for (int i = 0; i < npcs.Length; i++)
        {
            Assert.AreEqual(name, npcs[i].Name);
            Assert.IsFalse(npcs[i].MobTemplate!.UnresolvedPlaceholder);
            Assert.IsTrue(npcs[i].Attackable);
            Assert.AreEqual(level, npcs[i].Stats.GetOrZero(CharacterStat.Level));
            Assert.AreEqual(monsterData, npcs[i].Stats.GetOrZero(CharacterStat.MonsterData));
            Assert.IsTrue(npcs[i].DespawnAtMs > Environment.TickCount64 + 500_000, "They stay 600 s, then leave.");
        }

        CollectionAssert.AreEquivalent(
            Enumerable.Range(0, spots.Length / 3).Select(i => (spots[i * 3], spots[(i * 3) + 1], spots[(i * 3) + 2])).ToArray(),
            npcs.Select(npc => ((int)Math.Round(npc.Position.x), (int)Math.Round(npc.Position.y), (int)Math.Round(npc.Position.z))).ToArray());
    }

    /// <summary>Exploit: uses packed into one tick, before the lever's own disable is consumed, each spawned a lootable monster.</summary>
    [TestMethod]
    public void ManyPullsInOneTickBringInOneMonster()
    {
        using var world = new World();
        Assert.IsTrue(world.TryPull(SewerLever, world.First));
        for (int i = 0; i < 20; i++)
        {
            Assert.IsFalse(world.TryPull(SewerLever, world.First));
            Assert.IsFalse(world.TryPull(SewerLever, world.Second));
        }
        world.Advance(3);
        Assert.IsFalse(world.TryPull(SewerLever, world.Second), "Still disabled until its authored 20 s reset.");
        Assert.AreEqual(1, world.Npcs.Length);

        world.Advance(22);
        Assert.IsTrue(world.TryPull(SewerLever, world.Second), "The lever works again after its reset.");
        world.Advance(1);
        Assert.AreEqual(2, world.Npcs.Length);
    }

    [TestMethod]
    public void EveryCryptPlacementHasARealTemplate()
    {
        PlayfieldSpawnsData spawns = System.Text.Json.JsonSerializer.Deserialize<PlayfieldSpawnsData>(
            File.ReadAllText(Path.Combine(Root(), "Playfields", Crypt.ToString(), "Spawns.json")),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.IsTrue(spawns.Spawns!.Count() > 100);
        string[] missing = spawns.Spawns!.Select(entry => entry.HashText!).Distinct()
            .Where(hash => !Data.Value.HasMobTemplate(hash)).ToArray();
        Assert.AreEqual(0, missing.Length, string.Join(",", missing));
    }

    /// <summary>Five Slotherians erupt at five spots, one row each, differing only in position.</summary>
    [TestMethod]
    public void RowsThatDifferOnlyInPositionKeepTheirOwnSpots()
    {
        Root();
        PlayfieldDynel pad = Data.Value.ReadUnroutedPlayfieldDynels(AdonisAbyss)!.Dynels
            .Single(dynel => unchecked((uint)dynel.IdentityInstance) == 0xC0061309
                && dynel.IdentityType == (int)IdentityType.Terminal);
        List<ItemSpell> rows = DynelEventSpells.ReadWalkIn(pad)!.Where(row => row.Is(FunctionType.SpawnMonster2)).ToList();
        CollectionAssert.AreEqual(
            new[] { "OTHE 1 1921 61 376", "OTHE 1 1919 61 376", "OTHE 1 1920 61 377", "OTHE 1 1920 61 375", "OTHE 1 1922 61 377" },
            rows.Select(row => string.Join(" ", row.Arguments.Where((_, i) => i is 0 or >= 3))).ToArray());
        Assert.IsTrue(Data.Value.HasMobTemplate("OTHE"));
    }

    static string Root()
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        if (!File.Exists(Path.Combine(root, "Playfields", Crypt.ToString(), "Dynels.dat"))
            || !File.Exists(Path.Combine(root, StaticObjectStateMachineCatalog.FileName)))
            Assert.Inconclusive("No Crypt of Home content under " + root + " (set AO_REBIRTH_GAMEDATA_PATH to the private GameData).");
        return root;
    }

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>The crypt's real placed objects, state machines and NPC templates with the real trigger and spawn services.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly PlayfieldWorldSimulation _simulation;
        readonly AreaTriggerService _triggers;
        readonly Playfield _playfield = Blank<Playfield>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;

        internal World()
        {
            string root = Root();
            GameDataStore data = Data.Value;
            var items = new StubItemBuilder();
            var catalog = new StubCatalog();
            Field(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = Crypt });
            Field(_playfield, "<ResourceId>k__BackingField", Crypt);
            Field(_playfield, "<Geometry>k__BackingField",
                new PlayfieldGeometryData { Dynels = data.ReadUnroutedPlayfieldDynels(Crypt) });
            Field(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(_playfield, "_lifecycleSync", new Lock());
            _locality = new PlayfieldLocality(Crypt, null);
            _simulation = PlayfieldWorldSimulation.Create(Crypt, new PlayfieldGeometryData(), null,
                DestinationsCatalog.Instance, data, new StubLogger());
            SpawnService spawns = null!;
            _services = new ServiceCollection()
                .AddSingleton(_playfield).AddSingleton(_registry).AddSingleton(_locality)
                .AddSingleton<IGameData>(data).AddSingleton<Core.Logging.IZoneLogger>(new StubLogger())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(items).AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new WorldSimulationAccess { Instance = _simulation })
                .AddSingleton(new NpcContentActivationService(_playfield, _registry, _locality, items, catalog, data))
                .AddSingleton(new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } })
                .AddSingleton(StaticObjectStateMachineCatalog.Load(root))
                .AddSingleton<AreaTriggerService>()
                .AddSingleton(_ => spawns)
                .BuildServiceProvider();
            Field(_playfield, "_serviceProvider", _services);
            spawns = new SpawnService(_services, _registry, new StubLogger(), _playfield, Blank<PlayfieldManager>(), data, items,
                new HashItemMinter(data, catalog, items), Blank<InventoryFlushService>(), Blank<TradeService>(),
                Blank<CharacterSnapshotService>());
            _triggers = _services.GetRequiredService<AreaTriggerService>();
            Assert.IsTrue(spawns.LoadStaticDynels() > 0);
            First = AddPlayer(1);
            Second = AddPlayer(2);
        }

        internal Player First { get; }
        internal Player Second { get; }
        internal NpcCharacter[] Npcs => _registry.Dynels().OfType<NpcCharacter>().ToArray();

        Player AddPlayer(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = _playfield;
            _registry.Register(player);
            _locality.RegisterDynel(player);
            return player;
        }

        internal bool TryPull(uint lever, Player player)
        {
            StaticDynel control = _registry.Dynels().OfType<StaticDynel>().Single(dynel =>
                dynel.Identity.Type == IdentityType.Terminal && unchecked((uint)dynel.Identity.Instance) == lever);
            player.Position = new Vector3(control.Position.x, control.Position.y, control.Position.z);
            return control.TryUse(player);
        }

        internal void Pull(uint lever, Player player) => Assert.IsTrue(TryPull(lever, player), "The pull was refused.");

        internal void Advance(double seconds)
        {
            for (int i = 0; i < (int)Math.Ceiling(seconds / 0.05); i++)
                _triggers.Tick(0.05);
        }

        public void Dispose()
        {
            _triggers.Dispose();
            _simulation.Dispose();
            _services.Dispose();
        }
    }
}
