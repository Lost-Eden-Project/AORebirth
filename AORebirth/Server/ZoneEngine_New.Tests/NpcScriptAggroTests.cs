namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Text.Json;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Aggro script op (team request #96): a Kyr'Ozch Technician's dormant tower (Aggressiveness 0) wakes at a boss
    /// health threshold and attacks the player the boss is fighting, with the players around it on its hate list.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptAggroTests
    {
        [TestMethod]
        public void AggroCompilesWithATargetAndARadiusAndRefusesAnythingElse()
        {
            foreach (string target in new[] { "OwnerTarget", "Nearest", "RandomHostile" })
                Assert.IsNotNull(Compile("""{ "Target": """ + "\"" + target + "\"" + """, "Radius": 30 }""", out List<string> problems), string.Join("; ", problems));

            foreach (string operand in new[]
            {
                "\"Nearest\"", """{ "Radius": 30 }""", """{ "Target": "Nearest" }""", """{ "Target": "Farthest", "Radius": 30 }""",
                """{ "Target": "Nearest", "Radius": 0 }""", """{ "Target": "Nearest", "Radius": 101 }"""
            })
            {
                Assert.IsNull(Compile(operand, out List<string> problems), operand);
                Assert.IsTrue(problems.Exists(problem => problem.Contains("Aggro", StringComparison.Ordinal)), operand);
            }
        }

        [TestMethod]
        public void NearestWakesAnIdleNpcOnTheNearestPlayerWithEveryoneInRangeOnItsHateList()
        {
            using var world = new TowerWorld();
            Player near = world.Player(1, new Vector3(5, 0, 0));
            Player farther = world.Player(2, new Vector3(12, 0, 0));
            Player outside = world.Player(3, new Vector3(45, 0, 0));
            Player dead = world.Player(4, new Vector3(3, 0, 0));
            typeof(Character).GetField("_deathNotified", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dead, true);
            Assert.IsTrue(dead.IsDead);
            Assert.IsTrue(world.Tower.Brain!.Hate.IsEmpty, "The tower stands idle until it is woken.");

            world.Wake("Nearest");

            Assert.AreEqual(near.Identity, world.Tower.FightingTarget, "It attacks the nearest living player.");
            Assert.IsTrue(world.Tower.Brain.Hate.Contains(farther.Identity), "Everyone in range goes onto its hate list.");
            Assert.IsFalse(world.Tower.Brain.Hate.Contains(outside.Identity), "Nobody past the radius.");
            Assert.IsFalse(world.Tower.Brain.Hate.Contains(dead.Identity), "Nobody dead.");
            Assert.IsTrue(world.Tower.Brain.Hate.ThreatOf(near.Identity) > world.Tower.Brain.Hate.ThreatOf(farther.Identity),
                "The target leads the threat, so a player noticed in the same moment does not take it off.");
        }

        [TestMethod]
        public void OwnerTargetGoesForWhomTheSignallingBossFightsNotTheNearestPlayer()
        {
            using var world = new TowerWorld();
            Player near = world.Player(1, new Vector3(5, 0, 0));
            Player tank = world.Player(2, new Vector3(15, 0, 0));
            NpcCharacter boss = world.Npc(1002, new Vector3(16, 0, 0));
            boss.StartFighting(tank.Identity, 0);

            // The boss's Signal reached the tower: it is the tower's owner for OwnerTarget.
            world.Tower.SignalSender = boss;
            world.Wake("OwnerTarget");

            Assert.AreEqual(tank.Identity, world.Tower.FightingTarget, "Retail: the woken tower attacks the player the boss is fighting.");
            Assert.IsTrue(world.Tower.Brain!.Hate.Contains(near.Identity));
        }

        [TestMethod]
        public void OwnerTargetFallsBackToTheNearestWhenTheOwnerFightsNoOneInRange()
        {
            using var world = new TowerWorld();
            Player near = world.Player(1, new Vector3(5, 0, 0));
            Player away = world.Player(2, new Vector3(60, 0, 0));
            NpcCharacter boss = world.Npc(1002, new Vector3(58, 0, 0));
            boss.StartFighting(away.Identity, 0);
            world.Tower.SignalSender = boss;

            world.Wake("OwnerTarget");

            Assert.AreEqual(near.Identity, world.Tower.FightingTarget, "The boss's target is 60 m off, past the 30 m radius.");
            Assert.IsFalse(world.Tower.Brain!.Hate.Contains(away.Identity));
        }

        [TestMethod]
        public void TheSignalOpRecordsItsSenderOnTheReceiver()
        {
            using var world = new TowerWorld();
            NpcCharacter boss = world.Npc(1002, new Vector3(10, 0, 0));
            world.Tower.SpawnHash = "KYTW";
            NpcScriptProgram? program = Compile("""{ "Hash": "KYTW", "Radius": 30, "Event": 2 }""", out List<string> problems, op: "Signal",
                hasTemplate: hash => hash == "KYTW");
            Assert.IsNotNull(program, string.Join("; ", problems));
            boss.AttachScript(new NpcScriptRunner(program, ScriptArgs.Empty, boss));
            Player tank = world.Player(1, new Vector3(5, 0, 0));
            boss.StartFighting(tank.Identity, 0);

            // The tower's Aggro OwnerTarget handler listens on Signal 2; the boss's Signal op wakes it.
            NpcScriptProgram? tower = Compile("""{ "Target": "OwnerTarget", "Radius": 30 }""", out problems);
            Assert.IsNotNull(tower, string.Join("; ", problems));
            world.Tower.AttachScript(new NpcScriptRunner(tower, ScriptArgs.Empty, world.Tower));
            boss.Scripts!.Raise(NpcScriptTrigger.Signal, 2);
            long now = Environment.TickCount64;
            boss.Scripts.Tick(now);
            world.Tower.Scripts!.Tick(now + 100);

            Assert.AreSame(boss, world.Tower.SignalSender);
            Assert.AreEqual(tank.Identity, world.Tower.FightingTarget, "Woken by the boss's signal, it goes for the boss's target.");
        }

        [TestMethod]
        public void NobodyInRangeLeavesTheNpcIdle()
        {
            using var world = new TowerWorld();
            world.Player(1, new Vector3(50, 0, 0));

            world.Wake("RandomHostile");

            Assert.AreEqual(Identity.None, world.Tower.FightingTarget);
            Assert.IsTrue(world.Tower.Brain!.Hate.IsEmpty);
        }

        static NpcScriptProgram? Compile(string operand, out List<string> problems, string op = "Aggro", Func<string, bool>? hasTemplate = null)
        {
            string json = """{ "Id": "Test_Aggro", "Handlers": [ { "On": "Signal", "Event": 2, "Do": [ { """ + "\"" + op + "\": "
                + operand + """ } ] } ] }""";
            using JsonDocument document = JsonDocument.Parse(json);
            problems = new List<string>();
            return new NpcScriptCompiler(TemplatesOnlyGameData.Create(hasTemplate ?? (_ => false))).CompileProgram("Test_Aggro.json", document.RootElement, problems);
        }

        /// <summary>An <see cref="IGameData"/> that answers only HasMobTemplate and RootPath.</summary>
        public class TemplatesOnlyGameData : DispatchProxy
        {
            Func<string, bool> _has = _ => false;
            readonly string _root = Path.GetTempPath();

            public static IGameData Create(Func<string, bool> has)
            {
                IGameData proxy = Create<IGameData, TemplatesOnlyGameData>();
                ((TemplatesOnlyGameData)(object)proxy)._has = has;
                return proxy;
            }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                nameof(IGameData.HasMobTemplate) => _has((string)args![0]!),
                "get_" + nameof(IGameData.RootPath) => _root,
                _ => throw new NotSupportedException("The Aggro tests touched IGameData." + targetMethod?.Name)
            };
        }

        /// <summary>A tower NPC with a brain and an Aggro handler on Signal 2, on an indoor playfield built without its constructor.</summary>
        sealed class TowerWorld : IDisposable
        {
            const int PlayfieldId = 6123;
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            public TowerWorld()
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new GameplaySettings())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);

                Tower = Npc(1001, new Vector3(0, 0, 0));
                NpcBrain.Create(Tower, Tower.Position);
            }

            public NpcCharacter Tower { get; }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>The tower's script: Aggro on the boss's Signal 2, raised and ticked as on its cell tick.</summary>
            public void Wake(string target)
            {
                NpcScriptProgram? program = Compile("""{ "Target": """ + "\"" + target + "\"" + """, "Radius": 30 }""", out List<string> problems);
                Assert.IsNotNull(program, string.Join("; ", problems));
                Tower.AttachScript(new NpcScriptRunner(program, ScriptArgs.Empty, Tower));
                Tower.Scripts!.Raise(NpcScriptTrigger.Signal, 2);
                Tower.Scripts.Tick(Environment.TickCount64);
            }

            public Player Player(int id, Vector3 at)
            {
                var items = new Items();
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Tank" + id };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = _playfield;
                player.Position = at;
                player.Stats.Set(CharacterStat.Level, 200);
                player.Stats.Set(CharacterStat.MaxHealth, 10000);
                player.Stats.Set(CharacterStat.Health, 10000);
                _registry.Register(player);
                _locality.RegisterDynel(player);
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
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                npc.Stats.Set(CharacterStat.Level, 200);
                npc.Stats.Set(CharacterStat.MaxHealth, 100000);
                npc.Stats.Set(CharacterStat.Health, 100000);
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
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
