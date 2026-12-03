namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;
    using AORebirth.World.Collision;
    using AORebirth.World.Pathfinding;

    using GroveGames.BehaviourTree.Nodes;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Lost Eden 2026-12-02: a player kiting a train of hecklers kept jumping, and the whole train stalled at every hop.
    /// The top of a jump (5 m up) is past the floor snap, so the chase judged the target where it hung in the air: no
    /// route ends there, the shared reach map called it off the mesh, every NPC braked at the end of its segment and
    /// waited for the landing. A jumping target is chased where it comes down; a target standing on a rock top is not.
    /// </summary>
    [TestClass]
    public sealed class JumpingKiteChaseTests
    {
        const int PlayfieldId = 900079;

        /// <summary>The live NavAgent.json agent: a target is on the mesh within 0.8 m of a polygon.</summary>
        static readonly NavMeshBuildSettings Agent = new()
        {
            CellSize = 0.13f,
            CellHeight = 0.15f,
            AgentRadius = 0.25f,
            AgentHeight = 0.5f,
            AgentMaxClimb = 0.3f,
            AgentMaxSlope = 60f
        };

        static NavMeshPathfinder? _finder;

        /// <summary>A kiter 20 m ahead of the NPC, at the top of a 5 m hop over open ground.</summary>
        static Vector3 MidJump => new(30, 5, 8);

        static Vector3 NpcStart => new(10, 0, 8);

        [ClassInitialize]
        public static void Bake(TestContext _)
            => _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(), Agent)), Agent);

        [ClassCleanup]
        public static void Cleanup() => _finder?.Dispose();

        [TestMethod]
        public void AJumpingTargetIsChasedWhereItComesDown()
        {
            using var world = new KiteWorld(_finder!);
            Player kiter = world.Player(1, MidJump);

            Vector3 feet = kiter.Motor.ChaseFeet();
            Assert.AreEqual(0.0, feet.y, 0.05, "the floor under the hop, got y " + feet.y);
            Assert.AreEqual(MidJump.x, feet.x, 1e-6);
            Assert.AreEqual(MidJump.z, feet.z, 1e-6);
            Assert.AreEqual(5.0, kiter.Position.y, 1e-6, "the kiter's own position is left alone");
        }

        [TestMethod]
        public void ATrainNeverGivesUpOnAJumpingKiter()
        {
            using var world = new KiteWorld(_finder!);
            NpcCharacter npc = world.Npc(3, NpcStart);
            Player kiter = world.Player(1, MidJump);
            NpcBrain brain = NpcBrain.Create(npc, NpcStart);
            brain.Hate.Add(kiter.Identity, 100);

            Assert.IsTrue(brain.CanPathTo(kiter), "the kiter is mid-hop over open ground, not out of reach");
            Assert.IsTrue(brain.HasChance(kiter));
        }

        [TestMethod]
        public void ATrainKeepsRunningWhileItsKiterIsInTheAir()
        {
            using var world = new KiteWorld(_finder!);
            NpcCharacter npc = world.Npc(3, NpcStart);
            Player kiter = world.Player(1, MidJump);
            NpcBrain brain = NpcBrain.Create(npc, NpcStart);
            brain.Hate.Add(kiter.Identity, 100);

            // The chase as the behaviour tree runs it: out of reach, no path yet.
            var chase = new MoveTowardTargetNode(brain);
            Assert.AreEqual(NodeState.Running, chase.Evaluate(0.5f), "the NPC keeps chasing instead of dropping the fight");
            Assert.IsTrue(npc.Motor.HasPath, "the NPC sets off at the hop instead of standing still");

            var remaining = npc.Motor.CopyRemainingWaypoints();
            Assert.IsTrue(remaining.Length > 0);
            foreach (var point in remaining)
                Assert.IsTrue(point.Y < 1f, "the route runs along the ground, got y " + point.Y);
            Assert.IsTrue(remaining[remaining.Length - 1].X > NpcStart.x + 5, "the route heads for the kiter");
        }

        [TestMethod]
        public void APackStillFansOutAroundAJumpingKiter()
        {
            using var world = new KiteWorld(_finder!);
            Player kiter = world.Player(1, MidJump);
            NpcCharacter a = world.Npc(3, NpcStart);
            NpcCharacter b = world.Npc(4, new Vector3(10, 0, 12));
            NpcBrain brainA = NpcBrain.Create(a, a.Position);
            NpcBrain brainB = NpcBrain.Create(b, b.Position);

            Vector3 pointA = brainA.ApproachPoint(kiter);
            Vector3 pointB = brainB.ApproachPoint(kiter);
            Assert.AreEqual(0.0, pointA.y, 0.05, "the approach point is on the ground, got y " + pointA.y);
            Assert.AreEqual(0.0, pointB.y, 0.05, "the approach point is on the ground, got y " + pointB.y);
            Assert.IsTrue(HorizontalDistance(pointA, MidJump) > 1.0, "a spread point beside the kiter, not the kiter itself");
            Assert.IsTrue(HorizontalDistance(pointA, pointB) > 0.5, "two NPCs do not stack on one point");

            // Landing does not leave them stuck on the kiter's exact spot for the rest of the fight.
            kiter.Position = new Vector3(MidJump.x, 0, MidJump.z);
            Assert.IsTrue(HorizontalDistance(brainA.ApproachPoint(kiter), MidJump) > 1.0);
        }

        [TestMethod]
        public void ARockTopCamperIsStillOutOfReachEvenWhileJumping()
        {
            using var world = new KiteWorld(_finder!);
            NpcCharacter npc = world.Npc(3, NpcStart);
            NpcBrain brain = NpcBrain.Create(npc, NpcStart);
            Player camper = world.Player(1, new Vector3(20, 5, 28));
            brain.Hate.Add(camper.Identity, 100);

            Assert.AreEqual(5.0, camper.Motor.ChaseFeet().y, 0.05, "standing on the rock is standing there");
            Assert.IsFalse(brain.CanPathTo(camper), "the ground never routes up onto the rock");

            camper.Position = new Vector3(20, 8, 28);
            Assert.AreEqual(5.0, camper.Motor.ChaseFeet().y, 0.05, "a hop on the rock comes down on the rock");
            Assert.IsFalse(brain.CanPathTo(camper), "jumping on the rock does not make it reachable");
        }

        static double HorizontalDistance(Vector3 a, Vector3 b)
        {
            double dx = a.x - b.x;
            double dz = a.z - b.z;
            return Math.Sqrt((dx * dx) + (dz * dz));
        }

        /// <summary>A 40x40 floor at y 0 with a 6x6 rock 5 m high near one edge (x 17..23, z 25..31).</summary>
        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            const float x0 = 17f, x1 = 23f, z0 = 25f, z1 = 31f, y1 = 5f;
            Quad(vertices, triangles, new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(vertices, triangles, new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));
            Quad(vertices, triangles, new(x0, 0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, 0, z0));
            Quad(vertices, triangles, new(x1, 0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, 0, z1));
            Quad(vertices, triangles, new(x1, 0, z1), new(x1, y1, z1), new(x0, y1, z1), new(x0, 0, z1));
            Quad(vertices, triangles, new(x0, 0, z1), new(x0, y1, z1), new(x0, y1, z0), new(x0, 0, z0));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "kite") },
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

        /// <summary>The ledge-test playfield with the scene's collision loaded, so floors snap and rays land.</summary>
        sealed class KiteWorld : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            readonly PlayfieldWorldSimulation _world;

            public KiteWorld(NavMeshPathfinder finder)
            {
                var logger = new Logger();
                var data = new GameDataStore(logger);
                DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
                _world = PlayfieldWorldSimulation.Create(
                    PlayfieldId,
                    new PlayfieldGeometryData { Collision = Scene() },
                    meta: null,
                    DestinationsCatalog.Instance,
                    data,
                    logger);
                var access = new WorldSimulationAccess { Instance = _world };
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(access)
                    .AddSingleton(new ReachMaps())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("_pathfinder", finder);
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            public Player Player(int id, Vector3 at)
            {
                var items = new Items();
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Kiter" };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = _playfield;
                player.Position = at;
                player.Stats.Set(CharacterStat.Level, 150);
                player.Stats.Set(CharacterStat.MaxHealth, 100);
                player.Stats.Set(CharacterStat.Health, 100);
                _registry.Register(player);
                return player;
            }

            public NpcCharacter Npc(int id, Vector3 at)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at
                };
                npc.Stats.Set(CharacterStat.Level, 150);
                npc.Stats.Set(CharacterStat.MaxHealth, 100);
                npc.Stats.Set(CharacterStat.Health, 100);
                _registry.Register(npc);
                return npc;
            }

            public void Dispose()
            {
                _services.Dispose();
                _world.Dispose();
            }
        }

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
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
    }
}
