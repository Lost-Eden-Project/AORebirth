namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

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
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using EventType = AORebirth.Enums.EventType;
using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Live report (Defense Drone Tower, DFDR, PF 6123): its hidden helper DDT Mine Leet lays Alien Mines (287850, NOES)
/// with NpcScripts SpawnWorldItem. The mine's OnEnter runs Fear on the character stepping on it (ApplyOn Wearer, npcfamily
/// == 0) and Set TimeExist 0 on itself (ApplyOn User). The mines appeared but walking over one did nothing and it stayed:
/// a script-placed item was a plain dropped item with no walk-in pad, so its OnEnter never ran.
/// </summary>
[TestClass]
public sealed class ScriptedWorldItemTriggerTests
{
    const string MineHash = "MINE";
    const string LayerHash = "DNLT";
    const string FixedLayerHash = "DNLF";
    const string DigHash = "DIGS";
    const string DigLayerHash = "DNLD";
    const int MineTemplate = 900101;
    const int DigTemplate = 900102;
    static readonly Vector3 LayerSite = new(20f, 0f, 20f);

    [TestMethod]
    public void AMineTheScriptLaysFiresOnThePlayerSteppingOnItAndRemovesItself()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter layer = world.AddLayer();
        layer.Scripts!.Tick(Environment.TickCount64);

        WorldItem[] mines = world.Mines();
        Assert.AreEqual(2, mines.Length, "The script lays both mines.");
        Assert.AreEqual(2, world.Simulation.VicinityTriggerCount, "Each mine gets its own walk-in pad.");

        Player player = world.AddPlayer(1);
        world.WalkOnto(player, mines[0].Position);

        Assert.AreEqual(1, world.Session(player).Texts, "The mine's OnEnter ran on the player who stepped on it.");
        Assert.AreEqual(0, player.Stats.GetOrZero(CharacterStat.TimeExist), "Its self Set TimeExist never lands on the player.");
        Assert.IsNull(mines[0].Playfield, "The mine removes itself.");
        Assert.IsFalse(world.Registry.TryGet(mines[0].Identity, out _));
        Assert.AreSame(world.Playfield, mines[1].Playfield, "The other mine stays armed.");
        Assert.AreEqual(1, world.Simulation.VicinityTriggerCount, "The set-off mine's pad goes with it.");

        // Walking back over the spot does nothing more: the mine and its pad are gone.
        world.WalkOnto(player, mines[0].Position);
        Assert.AreEqual(1, world.Session(player).Texts);

        world.WalkOnto(player, mines[1].Position);
        Assert.AreEqual(2, world.Session(player).Texts, "The second mine fires too.");
        Assert.AreEqual(0, world.Simulation.VicinityTriggerCount);
    }

    [TestMethod]
    public void TwoPlayersSteppingOnOneMineTogetherSetItOffOnce()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        world.AddLayer().Scripts!.Tick(Environment.TickCount64);
        WorldItem mine = world.Mines()[0];

        Player first = world.AddPlayer(1);
        Player second = world.AddPlayer(2);
        world.WalkOnto([first, second], mine.Position);

        Assert.AreEqual(1, world.Session(first).Texts + world.Session(second).Texts, "One mine, one firing.");
        Assert.IsNull(mine.Playfield);
    }

    [TestMethod]
    public void AMineLeavesWithItsPadWhenItsLifetimeEnds()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        world.AddLayer().Scripts!.Tick(Environment.TickCount64);
        WorldItem mine = world.Mines()[0];
        Assert.IsFalse(mine.CanBePickedUpBy(world.AddPlayer(1)), "A mine is no loot: its template cannot be carried.");

        // The expiry pass removes it the way a picked-up or expired world item goes.
        world.Spawns.DespawnStatic(mine);

        Assert.AreEqual(1, world.Simulation.VicinityTriggerCount, "Only the other mine's pad is left.");
        Player player = world.AddPlayer(2);
        world.WalkOnto(player, mine.Position);
        Assert.AreEqual(0, world.Session(player).Texts, "A removed mine cannot be set off.");
    }

    [TestMethod]
    public void APlayersOwnDropOfACollisionItemGetsNoPad()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player player = world.AddPlayer(1);
        Item item = world.ItemBuilder.CreateWithNewInstance(MineTemplate, MineTemplate, 1, ItemSource.Other);

        WorldItem dropped = world.Spawns.SpawnDroppedItem(item, LayerSite, new Quaternion(), player.Identity, TimeSpan.FromMinutes(5));

        Assert.AreEqual(0, world.Simulation.VicinityTriggerCount, "Only script-placed items arm their walk-in events.");
        world.WalkOnto(player, dropped.Position);
        Assert.AreEqual(0, world.Session(player).Texts);
        Assert.AreSame(world.Playfield, dropped.Playfield);
    }

    /// <summary>
    /// Script request (Faffy, 2026-11-14): an offset turns with the layer and moves with it, so a tower's mines rotate
    /// with its facing and Ground Chief Aune's cure cloud follows her teleports. At places the item on a fixed world
    /// spot whatever the spawner's position or facing.
    /// </summary>
    [TestMethod]
    public void MinesLaidAtFixedPointsLandThereWhereverTheLayerStandsOrFaces()
    {
        using var content = new Content();
        using var world = new World(content.Root);

        // Away from the mines' spots and turned a quarter about the vertical (facing +X instead of +Z).
        NpcCharacter layer = world.AddLayer(FixedLayerHash, new Vector3(60f, 0f, 60f), new Quaternion(0, 0.70710678, 0, 0.70710678));
        layer.Scripts!.Tick(Environment.TickCount64);

        WorldItem[] mines = world.Mines();
        Assert.AreEqual(2, mines.Length);
        AssertAt(new Vector3(30f, 0f, 10f), mines[0].Position, "The first mine is on its own grid point.");
        AssertAt(new Vector3(10f, 0f, 30f), mines[1].Position, "The second mine is on its own grid point.");
        Assert.AreEqual(2, world.Simulation.VicinityTriggerCount, "A fixed-point mine is armed like any script-laid one.");

        Player player = world.AddPlayer(1);
        world.WalkOnto(player, new Vector3(30f, 0f, 10f));
        Assert.AreEqual(1, world.Session(player).Texts, "Stepping on the fixed spot sets the mine off.");
        Assert.IsNull(mines[0].Playfield);
    }

    /// <summary>
    /// Bug #1244: "WhileInside" on a SpawnWorldItem reaches the pad, and only that item's: the mine beside it, laid
    /// without it, still goes off once.
    /// </summary>
    [TestMethod]
    public void AnItemLaidWithWhileInsideIsTheOnlyOneThatKeepsCasting()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter layer = world.AddLayer(DigLayerHash, LayerSite, new Quaternion(0, 0, 0, 1));

        layer.Scripts!.Tick(Environment.TickCount64);

        Assert.AreEqual(2, world.Simulation.VicinityTriggerCount);
        Assert.AreEqual(1, world.Simulation.WhileInsideTriggerCount);
        world.Spawns.DespawnStatic(world.Registry.Dynels().OfType<WorldItem>().Single(item => item.LowId == DigTemplate));
        Assert.AreEqual(0, world.Simulation.WhileInsideTriggerCount, "the pad goes with its item");
    }

    static void AssertAt(Vector3 expected, Vector3 actual, string message)
    {
        Assert.AreEqual(expected.x, actual.x, 0.01, message);
        Assert.AreEqual(expected.y, actual.y, 0.01, message);
        Assert.AreEqual(expected.z, actual.z, 0.01, message);
    }

    /// <summary>Alien Mine 287850's OnEnter as the item catalog maps it (ApplyOn 2 = Wearer, 1 = User), with the Fear
    /// cast swapped for a SystemText the test session can count.</summary>
    static ItemTemplate MineEvents()
    {
        static ItemRequirement NotAlien() => new()
        {
            StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 0
        };

        var template = new ItemTemplate { Id = MineTemplate, Quality = 1, Name = "Alien Mine" };
        template.Stats[CharacterStat.Can] = (int)CanFlags.Use;
        template.SpellList[EventType.OnEnter] =
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.SystemText, Target = (int)ItemTarget.Wearer, TickCount = 1,
                Arguments = ["You are feared.", 0, 0, 0, 0, 0],
                Requirements = [NotAlien()]
            },
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Set, Target = (int)ItemTarget.User, TickCount = 1,
                Arguments = [(int)CharacterStat.TimeExist, 0],
                Requirements = [NotAlien()]
            }
        ];
        return template;
    }

    static ItemTemplate DigEvents()
    {
        var template = new ItemTemplate { Id = DigTemplate, Quality = 1, Name = "Dig Spot" };
        template.Stats[CharacterStat.Can] = (int)CanFlags.Use;
        template.SpellList[EventType.OnEnter] =
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.CastNano, Target = (int)ItemTarget.Wearer, TickCount = 1,
                Arguments = [900103], Requirements = new List<ItemRequirement>()
            }
        ];
        return template;
    }

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    sealed class Content : IDisposable
    {
        internal const int PlayfieldId = 667;
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-scripted-mine-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            string scripts = Path.Combine(Root, NpcScriptCatalog.DirectoryName);
            Directory.CreateDirectory(scripts);
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]},"
                + "\"" + LayerHash + "\":{\"Templates\":[{\"Name\":\"DDT Mine Leet\",\"Level\":1,\"Stats\":{\"54\":1}}]},"
                + "\"" + DigLayerHash + "\":{\"Templates\":[{\"Name\":\"Dig Layer\",\"Level\":1,\"Stats\":{\"54\":1}}]},"
                + "\"" + FixedLayerHash + "\":{\"Templates\":[{\"Name\":\"DDT Mine Grid\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(Root, "ItemTemplates.json"),
                "{\"" + MineHash + "\":{\"Templates\":[" + MineTemplate + "," + MineTemplate + "]},"
                + "\"" + DigHash + "\":{\"Templates\":[" + DigTemplate + "," + DigTemplate + "]}}");
            File.WriteAllText(Path.Combine(scripts, "Test_MineLayer.json"),
                """
                {
                  "Id": "Test_MineLayer",
                  "Handlers": [
                    {
                      "On": "Spawned",
                      "Do": [
                        { "SpawnWorldItem": { "Item": "MINE", "Offset": [0, 0, 6], "LifetimeSeconds": 300 } },
                        { "SpawnWorldItem": { "Item": "MINE", "Offset": [0, 0, -6], "LifetimeSeconds": 300 } }
                      ]
                    }
                  ],
                  "Bindings": [ { "Hash": "DNLT", "Playfield": 667 } ]
                }
                """);
            File.WriteAllText(Path.Combine(scripts, "Test_DigLayer.json"),
                """
                {
                  "Id": "Test_DigLayer",
                  "Handlers": [
                    {
                      "On": "Spawned",
                      "Do": [
                        { "SpawnWorldItem": { "Item": "DIGS", "At": [30, 0, 10], "LifetimeSeconds": 3600, "WhileInside": true } },
                        { "SpawnWorldItem": { "Item": "MINE", "At": [10, 0, 30], "LifetimeSeconds": 300 } }
                      ]
                    }
                  ],
                  "Bindings": [ { "Hash": "DNLD", "Playfield": 667 } ]
                }
                """);
            File.WriteAllText(Path.Combine(scripts, "Test_FixedMines.json"),
                """
                {
                  "Id": "Test_FixedMines",
                  "Params": { "Spot": "Vector3" },
                  "Handlers": [
                    {
                      "On": "Spawned",
                      "Do": [
                        { "SpawnWorldItem": { "Item": "MINE", "At": [30, 0, 10], "LifetimeSeconds": 300 } },
                        { "SpawnWorldItem": { "Item": "MINE", "At": "$Spot", "LifetimeSeconds": 300 } }
                      ]
                    }
                  ],
                  "Bindings": [ { "Hash": "DNLF", "Playfield": 667, "Args": { "Spot": [10, 0, 30] } } ]
                }
                """);
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>An outdoor playfield with its soft triggers, as <see cref="VicinityTrapSelfDestructTests"/> builds one.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Dictionary<Player, Session> _sessions = new();
        readonly NpcScriptCatalog _scripts;

        internal World(string root)
        {
            const int id = Content.PlayfieldId;
            var settings = new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = id });
            Field(Playfield, "<ResourceId>k__BackingField", id);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Data = new GameDataStore(new Logger(), null, root);
            Locality = new PlayfieldLocality(id, new PlayfieldMetaData
            {
                SchemaVersion = 1,
                TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat,
                TilemapResource = 1,
                Width = 100,
                Height = 100,
                TileSize = 1f
            });
            Simulation = PlayfieldWorldSimulation.Create(id, new PlayfieldGeometryData(), null, DestinationsCatalog.Instance,
                Data, new Logger());
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, ItemBuilder);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, ItemBuilder, catalog, Data);
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(ItemBuilder).AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new WorldSimulationAccess { Instance = Simulation })
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings).AddSingleton(minter)
                .AddSingleton(_ => Spawns).AddSingleton(_ => System)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            Spawns = new SpawnService(_services, Registry, new Logger(), Playfield, Blank<PlayfieldManager>(),
                Data, ItemBuilder, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, Spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
            _scripts = new NpcScriptCatalog(Data, new Logger());
            Assert.AreEqual(0, _scripts.Result.Problems.Count(), string.Join("; ", _scripts.Result.Problems));
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal PlayfieldWorldSimulation Simulation { get; }
        internal SpawnService Spawns { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }
        internal Items ItemBuilder { get; } = new();

        internal Session Session(Player player) => _sessions[player];

        internal WorldItem[] Mines() => Registry.Dynels().OfType<WorldItem>().Where(item => item.LowId == MineTemplate)
            .OrderBy(item => item.Position.z).ToArray();

        /// <summary>DDT Mine Leet: an NPC of the bound hash, standing at the site and facing +Z, with its script attached.</summary>
        internal NpcCharacter AddLayer() => AddLayer(LayerHash, LayerSite, new Quaternion(0, 0, 0, 1));

        internal NpcCharacter AddLayer(string hash, Vector3 site, Quaternion facing)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 51001 }, ItemBuilder)
            {
                SpawnHash = hash
            };
            npc.Stats.Set(CharacterStat.MaxHealth, 100);
            npc.Stats.Set(CharacterStat.Health, 100);
            npc.Playfield = Playfield;
            npc.Position = site;
            npc.Rotation = facing;
            Registry.Register(npc);
            Assert.IsTrue(_scripts.TryAttach(npc, Content.PlayfieldId, null, null), "The layer binds the mine script.");
            return npc;
        }

        internal Player AddPlayer(int characterId)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = characterId }, new Logger(), ItemBuilder)
            {
                FirstName = "Mine" + characterId
            };
            player.Stats.Set(CharacterStat.Level, 110);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            var session = new Session();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Playfield;
            player.Position = new Vector3(LayerSite.x + 40, LayerSite.y, LayerSite.z);
            Registry.Register(player);
            _sessions[player] = session;
            return player;
        }

        internal void WalkOnto(Player player, Vector3 at) => WalkOnto([player], at);

        /// <summary>Every player is first seen away from the mine, then all step onto it within one soft-trigger tick.</summary>
        internal void WalkOnto(Player[] players, Vector3 at)
        {
            foreach (Player player in players)
                player.Position = new Vector3(LayerSite.x + 40, LayerSite.y, LayerSite.z);
            Simulation.TickSoftTriggers(Playfield, 0.1);
            foreach (Player player in players)
                player.Position = new Vector3(at.x, at.y, at.z);
            Simulation.TickSoftTriggers(Playfield, 0.1);
        }

        public void Dispose()
        {
            Simulation.Dispose();
            _services.Dispose();
        }
    }

    sealed class Session : IZoneSession
    {
        public int Texts { get; private set; }
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body)
        {
            // SystemText goes out as FormatFeedback 110/707.
            if (body.GetType().Name.Contains("Feedback", StringComparison.Ordinal))
                Texts++;
        }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but this test never uses.</summary>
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
            template = aoid == MineTemplate ? MineEvents() : aoid == DigTemplate ? DigEvents() : null!;
            return template != null;
        }

        public ItemTemplate Require(int aoid) => TryGet(aoid, out ItemTemplate template) ? template : throw new KeyNotFoundException(aoid.ToString());
    }

    internal sealed class Items : IItemBuilder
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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => lowId == MineTemplate ? MineEvents() : lowId == DigTemplate ? DigEvents() : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
