namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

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
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// District camps answer a call for help (team request 147). Live, Varmint Woods (600) district 9 "Main Rhinoman
/// Village": attacking the Rhinoman Warchief brought no other Rhinoman, where retail brings the camp at once. Districts.json
/// carries no AssistanceRadius, and socialAggro.defaultRadius is 0, so every district NPC called with 0 m. District
/// spawns now call with socialAggro.districtDefaultRadius; a Spawns.json point keeps its own AssistanceRadius, 0 included.
/// </summary>
[TestClass]
public sealed class DistrictCallForHelpTests
{
    const string Hash = "RH04";
    const int PlayfieldId = 600;
    static readonly float[][] Camp = [[20f, 0f, 20f], [26f, 0f, 20f], [32f, 0f, 24f]];
    static readonly float[][] FixedPair = [[70f, 0f, 70f], [76f, 0f, 70f]];

    [TestMethod]
    public void HittingOneRhinomanOfTheVillageBringsTheRest()
    {
        using var content = new Content();
        using var world = new World(content.Root, districtRadius: 16);
        NpcCharacter[] camp = world.SpawnedAt(Camp);
        Player player = world.AddPlayer(1, new Vector3(10, 0, 20));

        camp[0].Brain!.AddThreatFrom(player, 50f, fromDamage: true);

        Assert.IsTrue(camp.All(rhinoman => rhinoman.Brain!.Hate.Contains(player.Identity)),
            "every Rhinoman of the village within 16 m answers its kin");
    }

    [TestMethod]
    public void ADistrictCallStillEndsAtTheDistrictRadius()
    {
        using var content = new Content();
        using var world = new World(content.Root, districtRadius: 8);
        NpcCharacter[] camp = world.SpawnedAt(Camp);
        Player player = world.AddPlayer(1, new Vector3(10, 0, 20));

        camp[0].Brain!.AddThreatFrom(player, 50f, fromDamage: true);

        Assert.IsTrue(camp[1].Brain!.Hate.Contains(player.Identity), "6 m off: inside 8 m");
        Assert.IsFalse(camp[2].Brain!.Hate.Contains(player.Identity), "12.6 m off: past 8 m");
    }

    [TestMethod]
    public void WithNoDistrictRadiusTheVillageStaysOutAsBefore()
    {
        using var content = new Content();
        using var world = new World(content.Root, districtRadius: 0);
        NpcCharacter[] camp = world.SpawnedAt(Camp);
        Player player = world.AddPlayer(1, new Vector3(10, 0, 20));

        camp[0].Brain!.AddThreatFrom(player, 50f, fromDamage: true);

        Assert.IsFalse(camp.Skip(1).Any(rhinoman => rhinoman.Brain!.Hate.Contains(player.Identity)));
    }

    [TestMethod]
    public void ASpawnsJsonPointWithNoRadiusStillNeverCalls()
    {
        using var content = new Content();
        using var world = new World(content.Root, districtRadius: 16);
        NpcCharacter[] pair = world.SpawnedAt(FixedPair);
        Player player = world.AddPlayer(1, new Vector3(60, 0, 70));

        pair[0].Brain!.AddThreatFrom(player, 50f, fromDamage: true);

        Assert.IsFalse(pair[1].Brain!.Hate.Contains(player.Identity), "AssistanceRadius 0 on a fixed point is still no call");
    }

    [TestMethod]
    public void TheShippedConfigGivesDistrictsTheCommonestRetailRadius()
    {
        GameplaySocialAggro shipped = GameplaySettings.Load(ShippedGameplayConfig()).SocialAggro;

        Assert.AreEqual(0f, shipped.RadiusFor(0), "a fixed point with no radius still calls nobody");
        Assert.AreEqual(16f, shipped.RadiusFor(0, district: true), "a district NPC calls 16 m (3,784 retail points carry 16)");
        Assert.AreEqual(20f, shipped.RadiusFor(20, district: true), "a point's own radius still wins");
        Assert.AreEqual(10f, shipped.RadiusFor(0, guards: true, district: true), "a guard answering a guard keeps its own default");
    }

    static string ShippedGameplayConfig([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Config", "Gameplay.json"));

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    static object GetField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    static void Invoke(object target, string name, object argument)
        => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, [argument]);

    /// <summary>Three Rhinomen in one district of 600, and two more on fixed Spawns.json points with no radius.</summary>
    sealed class Content : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-district-call-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            string folder = Path.Combine(Root, "Playfields", PlayfieldId.ToString());
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"" + Hash + "\":{\"Templates\":[{\"Name\":\"Rhinoman Warchief\",\"Level\":20,\"Stats\":{\"54\":20,\"1\":1000,\"27\":1000}}]}}");
            File.WriteAllText(Path.Combine(folder, "Spawns.json"), JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1,
                PlayfieldId = PlayfieldId,
                Spawns = FixedPair.Select(at => new PlayfieldSpawnEntry
                {
                    HashText = Hash, Position = at, Radius = 0, MinLevel = 20, MaxLevel = 20, RespawnChance = 100,
                    RespawnTime = 600, AssistanceRadius = 0
                }).ToArray()
            }));
            File.WriteAllText(Path.Combine(folder, "Districts.json"), JsonSerializer.Serialize(new PlayfieldDistrictsData
            {
                SchemaVersion = 1,
                Districts =
                [
                    new PlayfieldDistrictEntry
                    {
                        DistrictIndex = 9, Name = "Main Rhinoman Village", NpcMinLevel = 20, NpcMaxLevel = 20,
                        RespawnChance = 100, RespawnTime = 600,
                        SpawnInfos = [new PlayfieldDistrictSpawnInfo { HashText = Hash, Count = Camp.Length }],
                        SpawnPoints = Camp.Select(at => new PlayfieldDistrictSpawnPoint { Position = at, Radius = 0 }).ToArray()
                    }
                ]
            }));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>An outdoor playfield with hash and district spawning, as <c>VicinityTrapSelfDestructTests</c> builds one.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Items _items = new();

        internal World(string root, float districtRadius)
        {
            var settings = new GameplaySettings
            {
                StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 },
                SocialAggro = new GameplaySocialAggro
                {
                    DefaultRadius = 0, DistrictDefaultRadius = districtRadius, MaxRadius = 30, RequireLineOfSight = false
                }
            };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Field(Playfield, "<ResourceId>k__BackingField", PlayfieldId);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Field(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Data = new GameDataStore(new Logger(), null, root);
            Locality = new PlayfieldLocality(PlayfieldId, new PlayfieldMetaData
            {
                SchemaVersion = 1,
                TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat,
                TilemapResource = 1,
                Width = 100,
                Height = 100,
                TileSize = 1f
            });
            Simulation = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData(), null, DestinationsCatalog.Instance,
                Data, new Logger());
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, _items);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, _items, catalog, Data);
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new WorldSimulationAccess { Instance = Simulation })
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings)
                .AddSingleton(_ => Spawns).AddSingleton(_ => System)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            Spawns = new SpawnService(_services, Registry, new Logger(), Playfield, Blank<PlayfieldManager>(),
                Data, _items, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, Spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
            foreach (HashSpawnPoint point in (List<HashSpawnPoint>)GetField(System, "_allPoints"))
                Invoke(System, "OnCellTick", point.CellId);
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal PlayfieldWorldSimulation Simulation { get; }
        internal SpawnService Spawns { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }

        /// <summary>
        /// The NPC standing on each of <paramref name="sites"/>, made a hostile monster of one side and clan. Each has its
        /// brain bound to the point it spawned from, as the spawn system leaves it.
        /// </summary>
        internal NpcCharacter[] SpawnedAt(float[][] sites)
        {
            NpcCharacter[] all = Registry.Dynels().OfType<NpcCharacter>().ToArray();
            var found = new NpcCharacter[sites.Length];
            for (int i = 0; i < sites.Length; i++)
            {
                float[] at = sites[i];
                found[i] = all.Single(npc => Math.Abs(npc.Position.x - at[0]) < 0.01 && Math.Abs(npc.Position.z - at[2]) < 0.01);
                found[i].Attackable = true;
                found[i].Stats.Set(CharacterStat.Side, 3);
                found[i].Stats.Set(CharacterStat.BreedHostility, 100);
                Assert.IsNotNull(found[i].Brain, "a spawned monster has its brain");
            }

            return found;
        }

        internal Player AddPlayer(int characterId, Vector3 at)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = characterId }, new Logger(), _items)
            {
                FirstName = "Caller" + characterId
            };
            player.Stats.Set(CharacterStat.Level, 20);
            player.Stats.Set(CharacterStat.MaxHealth, 1000);
            player.Stats.Set(CharacterStat.Health, 1000);
            player.Playfield = Playfield;
            player.Position = at;
            Registry.Register(player);
            return player;
        }

        public void Dispose()
        {
            Simulation.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but this camp never uses.</summary>
    class NullProxy<T> : DispatchProxy where T : class
    {
        internal static T Create() => DispatchProxy.Create<T, NullProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? returnType = targetMethod?.ReturnType;
            return returnType == null || returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
        }
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) => Console.WriteLine("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Catalog : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
    }

    sealed class Items : IItemBuilder
    {
        int _next = 600000;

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
}
