namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Text.Json;
    using System.Threading;

    using AORebirth.World.Collision;
    using AORebirth.World.Pathfinding;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Inventory.Dat;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using NVector3 = System.Numerics.Vector3;
    using Playfield = ZoneEngine_New.Core.Playfield.Playfield;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A boss's SpawnNpc adds land where the boss could walk to (team request #145): an Offset or a Radius ring that
    /// reaches into a pillar, a wall or onto an island the boss cannot reach is moved to the nearest spot it can, and
    /// an authored At is placed as written. The scene is two floors with a gap between them: the boss stands on the
    /// first; the second is navmesh the boss has no route to.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptSpawnPlacementTests
    {
        const int PlayfieldId = 900079;

        static NavMeshPathfinder? _finder;

        static Vector3 Boss => new(20, 0, 20);

        [ClassInitialize]
        public static void Bake(TestContext _)
        {
            var settings = new NavMeshBuildSettings
            {
                CellSize = 0.13f,
                CellHeight = 0.15f,
                AgentRadius = 0.25f,
                AgentHeight = 0.5f,
                AgentMaxClimb = 0.3f,
                AgentMaxSlope = 60f
            };
            _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(), settings)), settings);
        }

        [ClassCleanup]
        public static void Cleanup() => _finder?.Dispose();

        [TestMethod]
        public void APointTheOwnerReachesIsKeptAndAnIslandOrGapPointComesBackToTheOwnersFloor()
        {
            NavMeshPathfinder finder = _finder!;
            Assert.IsTrue(finder.TryCanReach(new NVector3(20, 0, 20), new NVector3(30, 0, 20)), "fixture: the first floor is walkable");
            Assert.IsFalse(finder.TryCanReach(new NVector3(20, 0, 20), new NVector3(70, 0, 20)), "fixture: the island is navmesh with no route from the first floor");

            Vector3 fine = NpcScriptRunner.ReachableFromOwner(finder, Boss, new Vector3(30, 0, 25));
            Assert.AreEqual(30, fine.x, 0.001);
            Assert.AreEqual(25, fine.z, 0.001);

            Vector3 fromIsland = NpcScriptRunner.ReachableFromOwner(finder, Boss, new Vector3(70, 0, 20));
            Assert.IsTrue(fromIsland.x <= 40.5, "an island point comes back onto the owner's floor, got x " + fromIsland.x);
            Assert.IsTrue(fromIsland.x > Boss.x, "on the owner's side of the gap, toward the wanted point, not on the owner");
            Assert.IsTrue(finder.TryCanReach(new NVector3(20, 0, 20), new NVector3(fromIsland.xf, fromIsland.yf, fromIsland.zf)));

            Vector3 fromGap = NpcScriptRunner.ReachableFromOwner(finder, Boss, new Vector3(50, 0, 20));
            Assert.IsTrue(fromGap.x <= 40.5 && fromGap.x > Boss.x, "a point in the gap (no mesh at all) lands on the floor edge, got x " + fromGap.x);

            Vector3 hopeless = NpcScriptRunner.ReachableFromOwner(finder, Boss, new Vector3(20, 0, 95));
            Assert.AreEqual(Boss.x, hopeless.x, 0.001, "nothing reachable near the point or halfway: the owner's own feet");
            Assert.AreEqual(Boss.z, hopeless.z, 0.001);
        }

        [TestMethod]
        public void AnOffsetOntoTheIslandLandsTheAddOnTheBossesFloorAndAnAuthoredAtStaysWhereItIsWritten()
        {
            using var zone = new Zone(_finder!);

            NpcCharacter offsetAdd = zone.Spawn("""{ "Hash": "ADDS", "Offset": [50, 0, 0], "DespawnWithOwner": false }""");
            Assert.IsTrue(offsetAdd.Position.x <= 40.5, "the add the boss called is on its own floor, not inside the island, got x " + offsetAdd.Position.x);
            Assert.IsTrue(offsetAdd.Position.x > Boss.x, "and toward where it was wanted, got x " + offsetAdd.Position.x);

            NpcCharacter authored = zone.Spawn("""{ "Hash": "ADDS", "At": [70, 0, 20], "DespawnWithOwner": false }""");
            Assert.AreEqual(70, authored.Position.x, 0.5, "an authored At is placed as written, even on the island");
            Assert.AreEqual(20, authored.Position.z, 0.5);

            NpcCharacter reachable = zone.Spawn("""{ "Hash": "ADDS", "Offset": [10, 0, 0], "DespawnWithOwner": false }""");
            Assert.AreEqual(30, reachable.Position.x, 0.5, "a reachable offset is not moved");
        }

        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            // The boss's floor, 0..40, and the island, 60..100, with 20 m of nothing between them.
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            Quad(vertices, triangles, new(60, 0, 0), new(100, 0, 0), new(100, 0, 40), new(60, 0, 40));
            Quad(vertices, triangles, new(60, 0, 40), new(100, 0, 40), new(100, 0, 0), new(60, 0, 0));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "island") },
                terrain: null);
        }

        static void Quad(List<NVector3> vertices, List<CollisionTriangle> triangles, NVector3 a, NVector3 b, NVector3 c, NVector3 d)
        {
            int start = vertices.Count;
            vertices.Add(a);
            vertices.Add(b);
            vertices.Add(c);
            vertices.Add(d);
            triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
            triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
        }

        /// <summary>A playfield with the baked mesh and a real SpawnService over a GameData root holding one add template.</summary>
        sealed class Zone : IDisposable
        {
            readonly string _root = Path.Combine(Path.GetTempPath(), "script-spawn-placement-" + Guid.NewGuid().ToString("N"));
            readonly Playfield _playfield = Blank<Playfield>();
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly GameDataStore _data;
            readonly NpcCharacter _boss;
            int _next = 1;

            internal Zone(NavMeshPathfinder finder)
            {
                Directory.CreateDirectory(Path.Combine(_root, "Playfields", PlayfieldId.ToString()));
                File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"),
                    "{\"ADDS\":{\"Templates\":[{\"Name\":\"Add\",\"Level\":200,\"Stats\":{\"54\":200,\"1\":100000,\"27\":100000}}]}}");
                File.WriteAllText(Path.Combine(_root, "Playfields", PlayfieldId.ToString(), "Spawns.json"),
                    "{\"SchemaVersion\":1,\"PlayfieldId\":" + PlayfieldId + ",\"Spawns\":[]}");

                var logger = new QuietLogger();
                _data = new GameDataStore(logger, null, _root);
                Set(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set(_playfield, "<ResourceId>k__BackingField", PlayfieldId);
                Set(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set(_playfield, "_lifecycleSync", new Lock());
                Set(_playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
                Set(_playfield, "_pathfinder", finder);

                var locality = new PlayfieldLocality(PlayfieldId, _data.GetPlayfieldMetaData(PlayfieldId));
                var items = new StubItemBuilder();
                var templates = new NoTemplates();
                _services = new ServiceCollection()
                    .AddSingleton(_registry).AddSingleton(locality).AddSingleton<IGameData>(_data)
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton<IItemBuilder>(items).AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new GameplaySettings())
                    .AddSingleton(services => new SpawnService(services, _registry, logger, _playfield, Blank<PlayfieldManager>(), _data, items,
                        new HashItemMinter(_data, templates, items), Blank<InventoryFlushService>(),
                        Blank<ZoneEngine_New.Core.Trade.TradeService>(), Blank<CharacterSnapshotService>()))
                    .BuildServiceProvider();
                Set(_playfield, "_serviceProvider", _services);

                _boss = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 9001 }, items)
                {
                    Name = "Boss",
                    Playfield = _playfield,
                    Attackable = true,
                    Position = Boss,
                    Rotation = new Quaternion(0, 0, 0, 1)
                };
                _boss.Stats.Set(CharacterStat.Level, 200);
                _boss.Stats.Set(CharacterStat.MaxHealth, 100000);
                _boss.Stats.Set(CharacterStat.Health, 100000);
                _registry.Register(_boss);
                locality.RegisterDynel(_boss);
            }

            /// <summary>The boss runs a one-handler program whose Spawned handler is the given SpawnNpc; the add it brings.</summary>
            internal NpcCharacter Spawn(string spawnNpc)
            {
                string id = "Test_Placement" + _next++;
                string json = """{ "Id": """ + "\"" + id + "\"" + """, "Handlers": [ { "On": "Spawned", "Do": [ { "SpawnNpc": """ + spawnNpc + " } ] } ] }";
                using JsonDocument document = JsonDocument.Parse(json);
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(_data).CompileProgram(id + ".json", document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));

                var before = new HashSet<NpcCharacter>(_registry.Dynels().OfType<NpcCharacter>());
                var runner = new NpcScriptRunner(program, ScriptArgs.Empty, _boss);
                runner.Raise(NpcScriptTrigger.Spawned);
                runner.Tick(Environment.TickCount64 + 1);
                NpcCharacter add = _registry.Dynels().OfType<NpcCharacter>().Single(npc => !before.Contains(npc));
                Assert.AreSame(_boss, add.ScriptOwner);
                return add;
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, recursive: true);
            }

            static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

            static void Set(object target, string name, object value)
                => (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(target.GetType().Name, name))
                    .SetValue(target, value);
        }

        sealed class NoTemplates : IItemTemplateCatalog
        {
            public bool TryGet(int aoid, out ItemTemplate template)
            {
                template = null!;
                return false;
            }

            public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
        }

        sealed class QuietLogger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
