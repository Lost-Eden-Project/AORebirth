namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Text.Json;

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
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A scripted WalkTo / RunTo whose point the NPC has no navmesh route to (team request 160). Live: Scheol Upper 4880,
    /// Sickly Chimera's <c>Scheol_SicklyChimera</c> ran <c>RunTo</c> to a point on another island; no route meant no path,
    /// so the stuck clock never ran, the handler waited for good, never spawned the Healthy Chimera or despawned, and
    /// every later collar hand-in was dropped as the runner was busy. The walk now ends as Stuck and the handler goes on,
    /// with one warning naming the program and point.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptNoRouteWalkTests
    {
        const int PlayfieldId = 900160;

        static NavMeshPathfinder? _finder;

        /// <summary>On the floor, below the plateau: the floor never routes up (no drop links in this bake).</summary>
        static Vector3 Floor => new(10, 0, 20);

        static Vector3 FloorFar => new(30, 0, 20);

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
                AgentMaxSlope = 60f,
                DropLinks = new NavMeshDropLinkSettings { Enabled = false }
            };
            _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(), settings)), settings);
        }

        [ClassCleanup]
        public static void Cleanup() => _finder?.Dispose();

        [TestMethod]
        [Timeout(10000)]
        public void ARunToOntoAnotherIslandEndsAsStuckAndTheHandlerGoesOn()
        {
            // The chimera's handler: walk off, then spawn and despawn (here: a stat the test can read).
            using var rig = new Rig("""
                [ { "RunTo": [20, 5, 20] }, { "SetStat": { "Stat": "Level", "Value": 77 } } ]
                """);

            rig.RunScript();
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "RunTo takes the movement lease.");
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Npc.Motor.HasPath, "No route up onto the plateau: nothing to walk.");
            Assert.AreNotEqual(default, rig.Brain.ScriptNoRouteSinceUtc, "The no-route clock started.");

            // Within the give-up time the walk is still held (a route may still open, as a door does).
            rig.Brain.Tick(1);
            rig.RunScript();
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "Held until the give-up time.");
            Assert.AreEqual(60, rig.Npc.Stats.GetOrZero(CharacterStat.Level), "The handler waits on the walk meanwhile.");

            // Past it, the walk ends as a stuck walk would, and the program carries on with its next op.
            rig.Brain.ScriptNoRouteSinceUtc = DateTime.UtcNow.AddSeconds(-(NpcAiRules.ScriptNoRouteGiveUpSeconds + 1));
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "The no-route walk gave the lease back.");

            rig.RunScript();
            Assert.AreEqual(77, rig.Npc.Stats.GetOrZero(CharacterStat.Level), "The handler went on past the RunTo.");
            Assert.AreEqual(1, rig.Logger.Warnings.Count, string.Join(" | ", rig.Logger.Warnings));
            StringAssert.Contains(rig.Logger.Warnings[0], "Test_NoRoute");
            StringAssert.Contains(rig.Logger.Warnings[0], "[20, 5, 20]");
        }

        [TestMethod]
        [Timeout(10000)]
        public void TheStuckHandlerRunsAndTheNoRouteWarningIsOncePerProgramAndNpc()
        {
            using var rig = new Rig(
                """[ { "RunTo": [20, 5, 20] }, { "RunTo": [21, 5, 21] }, { "SetStat": { "Stat": "Level", "Value": 77 } } ]""",
                """, { "On": "Stuck", "Interrupts": true, "Do": [ { "SetStat": { "Stat": "Side", "Value": 2 } } ] }""");

            for (int leg = 0; leg < 2; leg++)
            {
                for (int i = 0; i < 4 && !rig.Brain.ScriptHoldsMovement; i++)
                    rig.RunScript();
                if (leg == 1)
                    Assert.AreEqual(2, rig.Npc.Stats.GetOrZero(CharacterStat.Side), "The Stuck handler ran for the first leg.");
                rig.Brain.Tick(1);
                Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "Leg " + leg + " is held.");
                rig.Brain.ScriptNoRouteSinceUtc = DateTime.UtcNow.AddSeconds(-(NpcAiRules.ScriptNoRouteGiveUpSeconds + 1));
                rig.Brain.Tick(1);
                Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "Leg " + leg + " ended without a route.");
            }

            for (int i = 0; i < 4; i++)
                rig.RunScript();
            Assert.AreEqual(77, rig.Npc.Stats.GetOrZero(CharacterStat.Level), "Both legs ended and the handler finished.");
            Assert.AreEqual(1, rig.Logger.Warnings.Count, "One warning per program and NPC: " + string.Join(" | ", rig.Logger.Warnings));
        }

        [TestMethod]
        [Timeout(10000)]
        public void AReachableRunToStillWalksAndNeverStartsTheNoRouteClock()
        {
            using var rig = new Rig("""[ { "RunTo": [30, 0, 20] } ]""");

            rig.RunScript();
            rig.Brain.Tick(1);
            Assert.IsTrue(rig.Npc.Motor.HasPath, "A floor point is reached along the floor.");
            Assert.AreEqual(default, rig.Brain.ScriptNoRouteSinceUtc);

            rig.Npc.Position = NpcSpread.Destination(rig.Npc, FloorFar);
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "It arrives as before.");
            Assert.AreEqual(0, rig.Logger.Warnings.Count);
        }

        /// <summary>
        /// A route search that runs to its limit costs the most a search can (about 7 ms) and finds nothing. Live, one NPC
        /// ran it on every think. It now waits, longer each time, and searches at once when its destination has moved.
        /// </summary>
        [TestMethod]
        [Timeout(10000)]
        public void ARouteSearchThatRanToItsLimitIsNotRunAgainOnEveryThink()
        {
            using var rig = new Rig("[ { \"SetStat\": { \"Stat\": \"Level\", \"Value\": 61 } } ]");
            try
            {
                _finder!.SearchLimit = 1;
                rig.Brain.PathTo(FloorFar);
                Assert.AreEqual(PathSearchOutcome.IterationCap, _finder.LastOutcome, "The search gave up at its limit.");
                Assert.IsFalse(rig.Npc.Motor.HasPath);
                DateTime firstRetry = rig.Brain.CappedRouteRetryUtc;
                Assert.IsTrue(firstRetry > DateTime.UtcNow, "The next search waits.");

                for (int i = 0; i < 20; i++)
                    rig.Brain.PathTo(FloorFar);
                Assert.AreEqual(firstRetry, rig.Brain.CappedRouteRetryUtc, "Twenty more thinks search nothing.");

                rig.Brain.CappedRouteRetryUtc = DateTime.UtcNow.AddMilliseconds(-1);
                rig.Brain.PathTo(FloorFar);
                Assert.IsTrue(rig.Brain.CappedRouteRetryUtc > DateTime.UtcNow.AddSeconds(1.5), "The second wait is longer.");
                for (int i = 0; i < 12; i++)
                {
                    rig.Brain.CappedRouteRetryUtc = DateTime.UtcNow.AddMilliseconds(-1);
                    rig.Brain.PathTo(FloorFar);
                }
                Assert.IsTrue(rig.Brain.CappedRouteRetryUtc <= DateTime.UtcNow.AddSeconds(NpcAiRules.CappedRouteMaxWaitSeconds), "But never past the maximum.");

                // A fight that begins during the long wait, or is under way, does not leave it standing.
                rig.Brain.Hate.Add(new Identity { Type = IdentityType.SimpleChar, Instance = 77 }, 1);
                rig.Brain.PathTo(FloorFar);
                Assert.IsTrue(rig.Brain.CappedRouteRetryUtc <= DateTime.UtcNow.AddSeconds(NpcAiRules.CappedRouteMaxWaitInCombatSeconds));

                // A destination that moved is a new question, asked at once; and the NPC walks.
                _finder.SearchLimit = NavMeshPathfinder.SearchIterationCap;
                rig.Brain.PathTo(new Vector3(30, 0, 30));
                Assert.IsTrue(rig.Npc.Motor.HasPath, "It walks to where the destination is now.");
            }
            finally
            {
                _finder!.SearchLimit = NavMeshPathfinder.SearchIterationCap;
            }
        }

        /// <summary>After the wait the same destination is searched again, and a route that exists by then is walked.</summary>
        [TestMethod]
        [Timeout(10000)]
        public void ACappedRouteIsWalkedOnceASearchFindsIt()
        {
            using var rig = new Rig("[ { \"SetStat\": { \"Stat\": \"Level\", \"Value\": 61 } } ]");
            try
            {
                _finder!.SearchLimit = 1;
                rig.Brain.PathTo(FloorFar);
                _finder.SearchLimit = NavMeshPathfinder.SearchIterationCap;
                rig.Brain.PathTo(FloorFar);
                Assert.IsFalse(rig.Npc.Motor.HasPath, "Still waiting.");
                rig.Brain.CappedRouteRetryUtc = DateTime.UtcNow.AddMilliseconds(-1);
                rig.Brain.PathTo(FloorFar);
                Assert.IsTrue(rig.Npc.Motor.HasPath);
            }
            finally
            {
                _finder!.SearchLimit = NavMeshPathfinder.SearchIterationCap;
            }
        }

        /// <summary>A 40x40 floor at y 0 with a 6x6 plateau 5 m high in its middle (x,z 17..23): two islands.</summary>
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
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "plateau") },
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

        sealed class Rig : IDisposable
        {
            internal readonly NpcCharacter Npc;
            internal readonly NpcBrain Brain;
            internal readonly RecordingLogger Logger = new();
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            readonly NpcScriptRunner _runner;
            long _nowMs = Environment.TickCount64;

            internal Rig(string spawnedOps, string extraHandlers = "")
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new ReachMaps())
                    .AddSingleton<IZoneLogger>(Logger)
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("_pathfinder", _finder!);

                Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 9418278 }, new Items())
                {
                    Name = "Sickly Chimera",
                    Playfield = _playfield,
                    Position = Floor
                };
                Npc.Stats.Set(CharacterStat.Level, 60);
                Npc.Stats.Set(CharacterStat.MaxHealth, 100);
                Npc.Stats.Set(CharacterStat.Health, 100);
                _registry.Register(Npc);
                Brain = NpcBrain.Create(Npc, Floor);

                string json = """{ "Id": "Test_NoRoute", "Handlers": [ { "On": "Spawned", "Do": """ + spawnedOps + " }"
                    + extraHandlers + " ] }";
                using JsonDocument document = JsonDocument.Parse(json);
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(
                        NpcScriptedWalkPaceTests.RootOnlyGameData.Create(System.IO.Path.GetTempPath()))
                    .CompileProgram("Test_NoRoute.json", document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));

                _runner = new NpcScriptRunner(program, ScriptArgs.Empty, Npc);
                Npc.AttachScript(_runner);
                _runner.Raise(NpcScriptTrigger.Spawned);
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>One script tick, past any arrival poll the runner set.</summary>
            internal void RunScript()
            {
                _nowMs += 1000;
                _runner.Tick(Math.Max(_nowMs, Environment.TickCount64 + 1000));
            }

            public void Dispose() => _services.Dispose();
        }

        internal sealed class RecordingLogger : IZoneLogger
        {
            internal readonly List<string> Warnings = new();

            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) => Warnings.Add(message);
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }

        sealed class Items : IItemBuilder
        {
            int _next = 16000000;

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
