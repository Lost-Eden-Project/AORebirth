namespace ZoneEngine_New.Tests
{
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
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using NVector3 = System.Numerics.Vector3;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bugs #703 and #764: a pet summoned by an owner with its back to a wall, and a mission monster scattered around a
    /// point beside one, stood inside or behind the wall, where no player could attack it. The room is 40 x 40 with a wall
    /// across it at x 20 that leaves a way round at its far end, and floor on both sides: a spot behind the wall has a
    /// floor and even a walking route, so only sight tells it apart.
    /// </summary>
    [TestClass]
    public sealed class SpawnBesideTests
    {
        const int PlayfieldId = 900083;
        const float Wall = 20f;

        static NavMeshPathfinder? _finder;
        static PlayfieldCollisionSet? _scene;

        [ClassInitialize]
        public static void Bake(TestContext _)
        {
            var settings = new NavMeshBuildSettings
            {
                CellSize = 0.13f, CellHeight = 0.15f, AgentRadius = 0.25f, AgentHeight = 0.5f, AgentMaxClimb = 0.3f, AgentMaxSlope = 60f
            };
            _scene = Scene();
            _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(_scene, settings)), settings);
        }

        [ClassCleanup]
        public static void Cleanup() => _finder?.Dispose();

        [TestMethod]
        public void APetSummonedWithItsOwnersBackToAWallStandsOnTheOwnersSideOfIt()
        {
            using var zone = new Zone(_finder, _scene!);
            Assert.IsTrue(_finder!.TryCanReach(new NVector3(19.2f, 0, 10), new NVector3(20.9f, 0, 10)), "fixture: the far side can be walked to");
            for (int heading = 0; heading < 360; heading += 15)
            {
                NpcCharacter engineer = zone.Npc(new Vector3(19.2, 0, 10), heading);

                NpcCharacter pet = zone.Pets.Summon(engineer, "PETS", 200, 0)!;

                Assert.IsNotNull(pet, "the pet was summoned");
                Assert.IsTrue(pet.Position.x < Wall, "heading " + heading + ": the pet is behind the wall, x " + pet.Position.x);
                Assert.IsTrue(engineer.HasLineOfSightTo(pet), "heading " + heading + ": the engineer cannot see its pet");
            }
        }

        [TestMethod]
        public void APetInTheOpenKeepsItsFormationSpot()
        {
            using var zone = new Zone(_finder, _scene!);
            NpcCharacter engineer = zone.Npc(new Vector3(8, 0, 10), 40);
            Vector3 wanted = PetFormation.PointFor(engineer, 0);

            NpcCharacter pet = zone.Pets.Summon(engineer, "PETS", 200, 0)!;

            Assert.AreEqual(wanted.x, pet.Position.x, 0.01);
            Assert.AreEqual(wanted.z, pet.Position.z, 0.01);
        }

        [TestMethod]
        public void WithoutANavmeshSightAloneKeepsThePetOnTheOwnersSide()
        {
            using var zone = new Zone(null, _scene!);
            NpcCharacter engineer = zone.Npc(new Vector3(19.2, 0, 10), 270);
            NpcCharacter pet = zone.Pets.Summon(engineer, "PETS", 200, 0)!;
            Assert.IsTrue(pet.Position.x < Wall, "the pet is behind the wall, x " + pet.Position.x);
        }

        [TestMethod]
        public void MissionMonstersScatteredBesideAWallAllStandWhereTheirPointSeesThem()
        {
            using var zone = new Zone(_finder, _scene!);
            var district = new PlayfieldDistrictEntry { DistrictIndex = 1, RespawnChance = 100 };
            for (int i = 0; i < 60; i++)
                Assert.IsTrue(zone.Spawns.AddPlacedDistrictPoint("MOBS", district, new Vector3(19.6, 0, 10), 1f,
                    useDistrictLevels: false, respawns: false, requestedLevel: 200));

            zone.WakeEverything();

            NpcCharacter[] monsters = zone.Monsters();
            Assert.AreEqual(60, monsters.Length, "every monster spawned");
            Assert.AreEqual(0, monsters.Count(m => m.Position.x >= Wall), "monsters behind the wall");
            Assert.IsTrue(monsters.Select(m => Math.Round(m.Position.x, 2)).Distinct().Count() > 10, "they are still scattered");
        }

        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            Quad(vertices, triangles, new(Wall, 0, 0), new(Wall, 5, 0), new(Wall, 5, 34), new(Wall, 0, 34));
            Quad(vertices, triangles, new(Wall, 0, 34), new(Wall, 5, 34), new(Wall, 5, 0), new(Wall, 0, 0));
            return new PlayfieldCollisionSet(PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "wall") }, terrain: null);
        }

        static void Quad(List<NVector3> vertices, List<CollisionTriangle> triangles, NVector3 a, NVector3 b, NVector3 c, NVector3 d)
        {
            int start = vertices.Count;
            vertices.AddRange([a, b, c, d]);
            triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
            triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
        }

        sealed class Zone : IDisposable
        {
            readonly string _root = Path.Combine(Path.GetTempPath(), "spawn-beside-" + Guid.NewGuid().ToString("N"));
            readonly Playfield _playfield = Blank<Playfield>();
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality;
            readonly PlayfieldWorldSimulation _world;
            readonly StubItemBuilder _items = new();
            readonly ServiceProvider _services;
            int _next = 9001;

            internal Zone(NavMeshPathfinder? finder, PlayfieldCollisionSet scene)
            {
                Directory.CreateDirectory(Path.Combine(_root, "Playfields", PlayfieldId.ToString()));
                const string Body = "{\"Templates\":[{\"Name\":\"N\",\"Level\":200,\"Stats\":{\"54\":200,\"1\":100000,\"27\":100000}}]}";
                File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"), "{\"PETS\":" + Body + ",\"MOBS\":" + Body + "}");
                File.WriteAllText(Path.Combine(_root, "Playfields", PlayfieldId.ToString(), "Spawns.json"),
                    "{\"SchemaVersion\":1,\"PlayfieldId\":" + PlayfieldId + ",\"Spawns\":[]}");

                var logger = new StubLogger();
                var data = new GameDataStore(logger, null, _root);
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("<ResourceId>k__BackingField", PlayfieldId);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("_pathfinder", finder);

                _world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = scene }, null,
                    DestinationsCatalog.Instance, data, logger);
                _locality = new PlayfieldLocality(PlayfieldId, new PlayfieldMetaData
                {
                    SchemaVersion = 1, TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat, TilemapResource = 1,
                    Width = 100, Height = 100, TileSize = 1f
                });
                var templates = new NoTemplates();
                _services = new ServiceCollection()
                    .AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess { Instance = _world })
                    .AddSingleton(new GameplaySettings())
                    .AddSingleton(services => new SpawnService(services, _registry, logger, _playfield, Blank<PlayfieldManager>(), data, _items,
                        new HashItemMinter(data, templates, _items), Blank<InventoryFlushService>(),
                        Blank<ZoneEngine_New.Core.Trade.TradeService>(), Blank<CharacterSnapshotService>()))
                    .BuildServiceProvider();
                Set("_serviceProvider", _services);
                Pets = new PetService(_playfield, data, logger);
                Spawns = new HashSpawnSystem(_playfield, _services.GetRequiredService<SpawnService>(), data, logger);
                Spawns.Initialize(_locality);
            }

            internal PetService Pets { get; }

            internal HashSpawnSystem Spawns { get; }

            internal NpcCharacter Npc(Vector3 at, double headingDegrees)
            {
                double half = headingDegrees * Math.PI / 360.0;
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = _next++ }, _items)
                {
                    Name = "Engineer", Playfield = _playfield, Attackable = true, Position = at,
                    Rotation = new Quaternion(0, Math.Sin(half), 0, Math.Cos(half))
                };
                npc.Stats.Set(CharacterStat.Level, 200);
                npc.Stats.Set(CharacterStat.MaxHealth, 100000);
                npc.Stats.Set(CharacterStat.Health, 100000);
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                return npc;
            }

            /// <summary>The cells holding spawn points wake, as when a player comes near.</summary>
            internal void WakeEverything()
            {
                const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var points = (List<HashSpawnPoint>)typeof(HashSpawnSystem).GetField("_allPoints", Any)!.GetValue(Spawns)!;
                MethodInfo tick = typeof(HashSpawnSystem).GetMethod("OnCellTick", Any)!;
                // One point spawns per cell and tick.
                for (int i = 0; i < points.Count; i++)
                    foreach (int cell in points.Select(point => point.CellId).Distinct().ToArray())
                        tick.Invoke(Spawns, [cell]);
            }

            internal NpcCharacter[] Monsters() => [.. _registry.Dynels().OfType<NpcCharacter>()];

            public void Dispose()
            {
                _services.Dispose();
                _world.Dispose();
                Directory.Delete(_root, recursive: true);
            }

            static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

            void Set(string name, object? value)
                => (typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(name))
                    .SetValue(_playfield, value);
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
    }
}
