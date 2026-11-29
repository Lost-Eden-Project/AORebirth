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

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Spawns on ledges (4311 CIOG/SNOW, 4310 ATHL, 4542 Shunpike Dryad) stood on navmesh islands no route left, so a
    /// player below could never be reached: the NPC lost its chance and stood there. With baked drop links the ledge NPC
    /// routes down; the ground still never routes up, so a player on a ledge is as unreachable as before and a dropped
    /// NPC warps home rather than trying to climb.
    /// </summary>
    [TestClass]
    public sealed class LedgeDropTests
    {
        const int PlayfieldId = 900078;

        static NavMeshPathfinder? _finder;

        /// <summary>The same scene baked without drop links: a ledge the bake could not link.</summary>
        static NavMeshPathfinder? _unlinked;

        static Vector3 Top => new(20, 5, 20);

        static Vector3 Floor => new(10, 0, 20);

        [ClassInitialize]
        public static void Bake(TestContext _)
        {
            // The live NavAgent.json agent with the default drop-link pass.
            var settings = new NavMeshBuildSettings
            {
                CellSize = 0.13f,
                CellHeight = 0.15f,
                AgentRadius = 0.25f,
                AgentHeight = 0.5f,
                AgentMaxClimb = 0.3f,
                AgentMaxSlope = 60f
            };
            NavMeshBakeResult baked = NavMeshBaker.Bake(Scene(), settings);
            Assert.IsTrue(baked.DropLinks != null && baked.DropLinks.Links.Count > 0, "fixture: the plateau must get drop links");
            _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(baked), settings);

            var noLinks = new NavMeshBuildSettings
            {
                CellSize = 0.13f,
                CellHeight = 0.15f,
                AgentRadius = 0.25f,
                AgentHeight = 0.5f,
                AgentMaxClimb = 0.3f,
                AgentMaxSlope = 60f,
                DropLinks = new NavMeshDropLinkSettings { Enabled = false }
            };
            _unlinked = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(), noLinks)), noLinks);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            _finder?.Dispose();
            _unlinked?.Dispose();
        }

        [TestMethod]
        public void AnUnlinkedLedgeNpcRunsStraightAtAPlayerBelowAsADropAttempt()
        {
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter npc = world.Npc(3, Top);
            Player player = world.Player(1, Floor);
            NpcBrain brain = NpcBrain.Create(npc, Top);
            brain.Hate.Add(player.Identity, 10);

            Assert.IsTrue(brain.CanPathTo(player), "no route and no link, but the player is 5 m below and 10 m away: one drop attempt");
            Assert.IsTrue(brain.DropAttemptActive);

            brain.PathTo(player.Position);
            Assert.IsTrue(npc.Motor.HasPath, "the attempt runs the body straight at the player");
            var remaining = npc.Motor.CopyRemainingWaypoints();
            Assert.IsTrue(remaining.Length > 0);
            Assert.AreEqual(Floor.x, remaining[remaining.Length - 1].X, 0.5, "straight line ends at the player");
            Assert.AreEqual(Floor.z, remaining[remaining.Length - 1].Z, 0.5);
        }

        [TestMethod]
        public void ADropAttemptThatLandsSwitchesBackToTheNavmesh()
        {
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter npc = world.Npc(3, Top);
            Player player = world.Player(1, Floor);
            NpcBrain brain = NpcBrain.Create(npc, Top);
            brain.Hate.Add(player.Identity, 10);
            Assert.IsTrue(brain.CanPathTo(player));
            Assert.IsTrue(brain.DropAttemptActive);

            // The body has slid off the plateau onto the floor.
            npc.Position = new Vector3(15, 0, 20);
            Assert.IsTrue(brain.CanPathTo(player), "on the floor the player is reachable by walking");
            Assert.IsFalse(brain.DropAttemptActive, "the attempt ended when the body landed somewhere that reaches");

            brain.PathTo(player.Position);
            Assert.IsTrue(npc.Motor.HasPath);
            foreach (var point in npc.Motor.CopyRemainingWaypoints())
                Assert.IsTrue(point.Y < 1f, "the route is back on the floor mesh, got y " + point.Y);
        }

        [TestMethod]
        public void ADropAttemptThatStallsGivesUpAndIsNotRetriedAtOnce()
        {
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter npc = world.Npc(3, Top);
            Player player = world.Player(1, Floor);
            NpcBrain brain = NpcBrain.Create(npc, Top);
            brain.Hate.Add(player.Identity, 10);
            Assert.IsTrue(brain.CanPathTo(player));
            Assert.IsTrue(brain.DropAttemptActive);

            // Nothing moved for longer than the stall allowance.
            brain.DropProgressUtc = DateTime.UtcNow.AddSeconds(-(NpcAiRules.DropAttemptStallSeconds + 1));
            Assert.IsFalse(brain.CanPathTo(player), "no height lost: the attempt is given up");
            Assert.IsFalse(brain.DropAttemptActive);
            Assert.IsFalse(brain.CanPathTo(player), "and not retried within the cooldown");
            Assert.IsFalse(brain.DropAttemptActive);
        }

        [TestMethod]
        public void NoDropAttemptAtATargetAboveOrNotHated()
        {
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter npc = world.Npc(3, Floor);
            Player above = world.Player(1, Top);
            NpcBrain brain = NpcBrain.Create(npc, Floor);
            brain.Hate.Add(above.Identity, 10);
            Assert.IsFalse(brain.CanPathTo(above), "a target above is never a drop");
            Assert.IsFalse(brain.DropAttemptActive);

            using var quiet = new LedgeWorld(_unlinked!);
            NpcCharacter ledge = quiet.Npc(3, Top);
            Player stranger = quiet.Player(1, Floor);
            NpcBrain ledgeBrain = NpcBrain.Create(ledge, Top);
            Assert.IsFalse(ledgeBrain.CanPathTo(stranger), "a player it has no hate for is not run at");
            Assert.IsFalse(ledgeBrain.DropAttemptActive);
        }

        [TestMethod]
        public void ADropAttemptReachesAsFarAsTheNpcCanSeeWithinItsLeash()
        {
            // 25 m out and 5 m down, in view (the test world has no occluders): still a drop case.
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter ledge = world.Npc(3, Top);
            Player distant = world.Player(1, new Vector3(2, 0, 2));
            NpcBrain brain = NpcBrain.Create(ledge, Top);
            brain.Hate.Add(distant.Identity, 10);
            Assert.IsTrue(brain.CanPathTo(distant), "in sight and below: the ledge NPC runs at it");
            Assert.IsTrue(brain.DropAttemptActive);
        }

        [TestMethod]
        public void ATauntFromBeyondTheNoticeRangeMakesTheTaunterTheTarget()
        {
            // 38 m away: past the 30 m a quietly noticed enemy gets, inside the leash range a current target keeps.
            using var world = new LedgeWorld(_unlinked!);
            NpcCharacter npc = world.Npc(3, Top);
            Player taunter = world.Player(1, new Vector3(20 + 38, 0, 20));
            NpcBrain brain = NpcBrain.Create(npc, Top);

            brain.AddThreatFrom(taunter, 2000, ZoneEngine_New.Core.Configuration.SocialCall.Taunt);
            Assert.AreEqual(taunter.Identity, brain.CurrentTarget, "a taunt is a pull: the taunter is the target at once");
            Assert.IsTrue(brain.Hate.Contains(taunter.Identity));
        }

        [TestMethod]
        public void ALedgeNpcHasAChanceAgainstAPlayerBelowAndSetsOffDown()
        {
            using var world = new LedgeWorld(_finder!);
            NpcCharacter npc = world.Npc(3, Top);
            Player player = world.Player(1, Floor);
            NpcBrain brain = NpcBrain.Create(npc, Top);

            Assert.IsTrue(brain.CanPathTo(player), "the ledge NPC must have a route down to the player");

            brain.PathTo(player.Position);
            Assert.IsTrue(npc.Motor.HasPath, "the NPC sets off instead of standing on its ledge");
            var remaining = npc.Motor.CopyRemainingWaypoints();
            Assert.IsTrue(remaining.Length > 0);
            Assert.IsTrue(remaining[remaining.Length - 1].Y < 1f, "the route ends on the floor, got y " + remaining[remaining.Length - 1].Y);
        }

        [TestMethod]
        public void AFloorNpcHasNoChanceAgainstALedgeCamper()
        {
            using var world = new LedgeWorld(_finder!);
            NpcCharacter npc = world.Npc(3, Floor);
            Player player = world.Player(1, Top);
            NpcBrain brain = NpcBrain.Create(npc, Floor);

            Assert.IsFalse(brain.CanPathTo(player), "drop links are one way: the ground never routes up");
            Assert.IsFalse(brain.HasChance(player));
        }

        [TestMethod]
        public void ADroppedNpcWarpsHomeInsteadOfWalkingUp()
        {
            using var world = new LedgeWorld(_finder!);
            NpcCharacter npc = world.Npc(3, Floor);
            NpcBrain brain = NpcBrain.Create(npc, Top);

            Assert.IsFalse(brain.ReturnHome(), "no route home from the floor: the caller snaps the NPC home");
            brain.WarpHome();
            Assert.IsTrue(npc.Position.y > 4, "warped back onto the ledge, got y " + npc.Position.y);
            Assert.IsFalse(npc.Motor.HasPath);
        }

        [TestMethod]
        public void TwoNpcsOnTheSameLedgeStillReachEachOthersTarget()
        {
            using var world = new LedgeWorld(_finder!);
            NpcCharacter npc = world.Npc(3, new Vector3(18, 5, 18));
            Player player = world.Player(1, new Vector3(22, 5, 22));
            NpcBrain brain = NpcBrain.Create(npc, new Vector3(18, 5, 18));

            Assert.IsTrue(brain.CanPathTo(player), "a target on the NPC's own ledge is reached by walking");
        }

        /// <summary>A 40x40 floor at y 0 with a 6x6 plateau 5 m high in its middle (x,z 17..23).</summary>
        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            const float x0 = 17f, x1 = 23f, z0 = 17f, z1 = 23f, y1 = 5f;
            Quad(vertices, triangles, new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(vertices, triangles, new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));
            Quad(vertices, triangles, new(x0, 0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, 0, z0));
            Quad(vertices, triangles, new(x1, 0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, 0, z1));
            Quad(vertices, triangles, new(x1, 0, z1), new(x1, y1, z1), new(x0, y1, z1), new(x0, 0, z1));
            Quad(vertices, triangles, new(x0, 0, z1), new(x0, y1, z1), new(x0, y1, z0), new(x0, 0, z0));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "ledge") },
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

        sealed class LedgeWorld : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            public LedgeWorld(NavMeshPathfinder finder)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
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
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Ledge" };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = _playfield;
                player.Position = at;
                player.Stats.Set(CharacterStat.Level, 60);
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
                npc.Stats.Set(CharacterStat.Level, 60);
                npc.Stats.Set(CharacterStat.MaxHealth, 100);
                npc.Stats.Set(CharacterStat.Health, 100);
                _registry.Register(npc);
                return npc;
            }

            public void Dispose() => _services.Dispose();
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
