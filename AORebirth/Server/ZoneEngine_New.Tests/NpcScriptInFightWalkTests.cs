namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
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
    /// A scripted WalkTo / RunTo with <c>InFight</c> keeps going while the NPC has hate (team request 134). DB3: Darwelsi
    /// runs between his charges while the team hits him, and the Hands of the Colonel run on to the crates after the
    /// first hit. Before, the brain dropped any scripted walk on the first hate and the runner waited for the fight to
    /// end, so Darwelsi stood and fought and never blew up, and a hit Hand never reached its crate.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptInFightWalkTests
    {
        const int PlayfieldId = 900134;

        static NavMeshPathfinder? _finder;

        static Vector3 Start => new(10, 0, 20);

        static Vector3 Far => new(30, 0, 20);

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
        public void AnInFightRunToStartedInAFightKeepsGoingWithoutSwingingAndArrives()
        {
            using var rig = new Rig("""
                [ { "RunTo": { "To": [30, 0, 20], "InFight": true } }, { "SetStat": { "Stat": "Level", "Value": 77 } } ]
                """);
            rig.Hit();
            rig.Npc.SetFightingTarget(rig.Attacker.Identity);

            rig.RunScript();
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "An InFight walk takes the lease although the NPC has hate.");
            Assert.IsTrue(rig.Brain.ScriptWalksInFight);

            rig.Brain.Tick(1);
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "The brain keeps the walk through the fight.");
            Assert.IsTrue(rig.Npc.Motor.HasPath, "It runs the route instead of standing to fight.");
            Assert.AreEqual(0, rig.Npc.FightingTarget.Instance, "It does not swing at its target on the way.");
            Assert.IsFalse(rig.Brain.Hate.IsEmpty, "It keeps its hate: threat still counts.");

            // More hits on the way do not stop it.
            rig.Hit();
            rig.Brain.Tick(1);
            rig.RunScript();
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "Another hit does not take the walk away.");
            Assert.AreEqual(60, rig.Npc.Stats.GetOrZero(CharacterStat.Level), "The handler waits on the walk meanwhile.");

            // It arrives; the program goes on and the brain takes the fight back.
            rig.Npc.Position = NpcSpread.Destination(rig.Npc, Far);
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "The walk ended on arrival.");
            rig.RunScript();
            Assert.AreEqual(77, rig.Npc.Stats.GetOrZero(CharacterStat.Level), "The handler went on past the RunTo.");

            rig.Brain.Tick(1);
            Assert.AreEqual(rig.Attacker.Identity, rig.Brain.CurrentTarget, "After the walk the NPC goes back to its fight.");
        }

        [TestMethod]
        [Timeout(10000)]
        public void AnInFightWalkKeepsGoingWhenTheFirstHitLandsOnTheWay()
        {
            using var rig = new Rig("""[ { "RunTo": { "To": [30, 0, 20], "InFight": true } } ]""");

            rig.RunScript();
            rig.Brain.Tick(1);
            Assert.IsTrue(rig.Npc.Motor.HasPath, "Walking before the fight.");

            rig.Hit();
            rig.Brain.Tick(1);
            rig.RunScript();
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement, "The first hit does not stop a Hand on its way to the crate.");
            Assert.IsTrue(rig.Npc.Motor.HasPath);
            Assert.AreEqual(0, rig.Npc.FightingTarget.Instance);
        }

        [TestMethod]
        [Timeout(10000)]
        public void APlainRunToStillGivesWayToTheFightAndResumesAfterIt()
        {
            using var rig = new Rig("""[ { "RunTo": [30, 0, 20] } ]""");

            rig.RunScript();
            rig.Brain.Tick(1);
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement);

            rig.Hit();
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "Without InFight the fight takes the lease, as before.");
            rig.RunScript();
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "The runner waits for the fight to end before asking again.");
            Assert.IsFalse(rig.Brain.ScriptWalksInFight);
        }

        [TestMethod]
        [Timeout(10000)]
        public void ALeashStillEndsAnInFightWalk()
        {
            using var rig = new Rig("""[ { "RunTo": { "To": [30, 0, 20], "InFight": true } } ]""");
            rig.Hit();
            rig.RunScript();
            rig.Brain.Tick(1);
            Assert.IsTrue(rig.Brain.ScriptHoldsMovement);

            // Away from home, so the leash walks back over several thinks.
            rig.Npc.Position = new Vector3(22, 0, 20);
            rig.Brain.Evade();
            rig.Brain.Tick(1);
            Assert.IsFalse(rig.Brain.ScriptWalksInFight, "A leash home takes the walk away even from an InFight walk.");
            Assert.IsFalse(rig.Brain.CanScriptWalkInFight, "Nor may the program take it back while the NPC leashes.");
            rig.RunScript();
            Assert.IsFalse(rig.Brain.ScriptHoldsMovement, "The runner waits the leash out.");
        }

        [TestMethod]
        public void InFightCompilesToItsOwnMoveFlagNextToRunAndDirect()
        {
            NpcScriptProgram program = Rig.Compile("""
                [ { "RunTo": { "To": [30, 0, 20], "InFight": true, "Direct": true } }, { "WalkTo": [1, 0, 1] } ]
                """);
            ScriptOp[] moves = program.Ops.Where(op => op.Code == ScriptOpCode.MoveTo).ToArray();
            Assert.AreEqual(2, moves.Length);
            Assert.AreEqual(1 | 2 | 4, moves[0].C, "Run, Direct and InFight.");
            Assert.AreEqual(0, moves[1].C, "A plain walk carries none.");
        }

        /// <summary>A 40x40 floor at y 0.</summary>
        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "floor") },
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
            internal readonly NpcCharacter Attacker;
            internal readonly NpcBrain Brain;
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            readonly NpcScriptRunner _runner;
            long _nowMs = Environment.TickCount64;

            internal Rig(string spawnedOps)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new ReachMaps())
                    .AddSingleton<IZoneLogger>(new NpcScriptNoRouteWalkTests.RecordingLogger())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("_pathfinder", _finder!);

                Npc = NewNpc(9413401, "Technological Officer Darwelsi", Start);
                Attacker = NewNpc(9413402, "Attacker", new Vector3(11, 0, 21));
                Brain = NpcBrain.Create(Npc, Start);

                _runner = new NpcScriptRunner(Compile(spawnedOps), ScriptArgs.Empty, Npc);
                Npc.AttachScript(_runner);
                _runner.Raise(NpcScriptTrigger.Spawned);
            }

            internal static NpcScriptProgram Compile(string spawnedOps)
            {
                string json = """{ "Id": "Test_InFight", "Handlers": [ { "On": "Spawned", "Do": """ + spawnedOps + " } ] }";
                using JsonDocument document = JsonDocument.Parse(json);
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(
                        NpcScriptedWalkPaceTests.RootOnlyGameData.Create(System.IO.Path.GetTempPath()))
                    .CompileProgram("Test_InFight.json", document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));
                return program;
            }

            NpcCharacter NewNpc(int instance, string name, Vector3 position)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new NoItems())
                {
                    Name = name,
                    Playfield = _playfield,
                    Position = position
                };
                npc.Stats.Set(CharacterStat.Level, 60);
                npc.Stats.Set(CharacterStat.MaxHealth, 100);
                npc.Stats.Set(CharacterStat.Health, 100);
                _registry.Register(npc);
                return npc;
            }

            /// <summary>The attacker hits the NPC: damage threat, as a landed attack gives.</summary>
            internal void Hit() => Brain.AddThreat(Attacker.Identity, 100f, fromDamage: true);

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>One script tick, past any arrival or busy poll the runner set.</summary>
            internal void RunScript()
            {
                _nowMs += 5000;
                _runner.Tick(Math.Max(_nowMs, Environment.TickCount64 + 5000));
            }

            public void Dispose() => _services.Dispose();
        }

        sealed class NoItems : IItemBuilder
        {
            public Item Create(int lowId, int highId, int quality, ItemSource source,
                int stackCount = 1, int instanceId = 0, Identity? identity = null, byte[]? statsBlob = null) => throw new NotSupportedException();

            public Item CreateWithNewInstance(int lowId, int highId, int quality,
                ItemSource source, int stackCount = 1) => throw new NotSupportedException();

            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => throw new NotSupportedException();

            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item)
                => throw new NotSupportedException();
        }
    }
}
