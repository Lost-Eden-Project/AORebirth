namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Script request: RemoveNano takes a named nano off the NPC (a boss tower dropping its shield 287856 once its adds
/// are down), its fighting target, or every player on its playfield, as a strip does: an uncancellable entry goes too,
/// recipients without it and every other entry are left alone, and nothing leaks to another playfield.
/// </summary>
[TestClass]
public sealed class NpcScriptRemoveNanoTests
{
    const int Shield = 287856;
    const int Other = 287857;

    [TestMethod]
    [Timeout(5000)]
    public void ABareIdStripsTheNpcsOwnUncancellableShieldAndKeepsItsOtherBuffs()
    {
        using var rig = new Rig("""[ { "RemoveNano": 287856 } ]""");
        Land(rig.Npc, Shield);
        Land(rig.Npc, Other);

        rig.Run();

        Assert.IsFalse(rig.Npc.TryGetBuff(Shield, out _), "The shield is gone though it cannot be cancelled.");
        Assert.IsTrue(rig.Npc.TryGetBuff(Other, out _), "Only the named nano is removed.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void PlayfieldStripsEveryPlayerHereAndNobodyOnAnotherPlayfield()
    {
        using var rig = new Rig("""[ { "RemoveNano": { "Nano": 287856, "Target": "Playfield" } } ]""");
        Player near = rig.Player(1, 5);
        Player far = rig.Player(2, 400);
        Player without = rig.Player(3, 10);
        using var elsewhere = new Rig("""[ { "Wait": 1000 } ]""");
        Player stranger = elsewhere.Player(4, 5);
        Land(near, Shield);
        Land(near, Other);
        Land(far, Shield);
        Land(stranger, Shield);
        Land(rig.Npc, Shield);

        rig.Run();

        Assert.IsFalse(near.TryGetBuff(Shield, out _), "A nearby player loses it.");
        Assert.IsTrue(near.TryGetBuff(Other, out _), "Their other buffs stay.");
        Assert.IsFalse(far.TryGetBuff(Shield, out _), "Distance does not matter on the playfield.");
        Assert.AreEqual(0, without.Buffs.Count, "A player without it is untouched.");
        Assert.IsTrue(stranger.TryGetBuff(Shield, out _), "A player on another playfield keeps it.");
        Assert.IsTrue(rig.Npc.TryGetBuff(Shield, out _), "Target Playfield is the players, not the NPC.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void TargetStripsOnlyTheFightingTarget()
    {
        using var rig = new Rig("""[ { "RemoveNano": { "Nano": "$Debuff", "Target": "Target" } } ]""",
            """, "Params": { "Debuff": "Int" }""", new ScriptArgs(Array.Empty<Vector3[]?>(), [Shield], Array.Empty<string?>()));
        Player tank = rig.Player(1, 3);
        Player healer = rig.Player(2, 6);
        Land(tank, Shield);
        Land(healer, Shield);
        rig.Brain.Hate.Add(tank.Identity, 500f);
        rig.Npc.SetFightingTarget(tank.Identity);
        rig.Brain.SetCurrentTarget(tank.Identity);

        rig.Run();

        Assert.IsFalse(tank.TryGetBuff(Shield, out _), "The target loses the nano named by the param.");
        Assert.IsTrue(healer.TryGetBuff(Shield, out _), "Another player keeps it.");
    }

    /// <summary>
    /// Technician Rik-Rak's cage (bug #1128): the player it was put around stays stunned for 300 s unless its death
    /// lets them out. Only that cage's player: somebody in another cage stays in it.
    /// </summary>
    [TestMethod]
    [Timeout(5000)]
    public void SpawnedOnStripsOnlyTheCharacterTheNpcWasPutOn()
    {
        using var rig = new Rig("""[ { "RemoveNano": { "Nano": 287856, "Target": "SpawnedOn" } } ]""");
        Player caged = rig.Player(1, 0);
        Player inAnotherCage = rig.Player(2, 5);
        Land(caged, Shield);
        Land(caged, Other);
        Land(inAnotherCage, Shield);
        rig.Npc.SpawnedOn = caged.Identity;

        rig.Run();

        Assert.IsFalse(caged.TryGetBuff(Shield, out _), "The cage's own player is let out.");
        Assert.IsTrue(caged.TryGetBuff(Other, out _), "Only the named nano is removed.");
        Assert.IsTrue(inAnotherCage.TryGetBuff(Shield, out _), "Another cage's player stays in it.");
    }

    /// <summary>The cage's player has left the playfield, or nothing spawned the NPC on anyone: nobody is touched.</summary>
    [TestMethod]
    [Timeout(5000)]
    [DataRow(true)]
    [DataRow(false)]
    public void SpawnedOnDoesNothingWhenThatCharacterIsNotHere(bool left)
    {
        using var rig = new Rig("""[ { "RemoveNano": { "Nano": 287856, "Target": "SpawnedOn" } } ]""");
        using var elsewhere = new Rig("""[ { "Wait": 1000 } ]""");
        Player here = rig.Player(1, 5);
        Player gone = elsewhere.Player(2, 5);
        Land(here, Shield);
        Land(gone, Shield);
        if (left)
            rig.Npc.SpawnedOn = gone.Identity;

        rig.Run();

        Assert.IsTrue(here.TryGetBuff(Shield, out _));
        Assert.IsTrue(gone.TryGetBuff(Shield, out _));
    }

    [TestMethod]
    public void RemoveNanoCompilesItsFormsAndRejectsBadOnes()
    {
        Assert.IsNotNull(Compile("""[ { "RemoveNano": 287856 } ]""", out List<string> problems), string.Join("; ", problems));
        Assert.IsNotNull(Compile("""[ { "RemoveNano": { "Nano": 287856, "Target": "Playfield" } } ]""", out problems),
            string.Join("; ", problems));
        Assert.IsNotNull(Compile("""[ { "RemoveNano": { "Nano": 287856, "Target": "SpawnedOn" } } ]""", out problems),
            string.Join("; ", problems));
        Assert.IsNull(Compile("""[ { "CastNano": { "Nano": 287856, "Target": "SpawnedOn" } } ]""", out _),
            "SpawnedOn is RemoveNano's.");

        Assert.IsNull(Compile("""[ { "RemoveNano": 0 } ]""", out _), "Not a nano id.");
        Assert.IsNull(Compile("""[ { "RemoveNano": { "Target": "Self" } } ]""", out _), "Object form without Nano.");
        Assert.IsNull(Compile("""[ { "RemoveNano": { "Nano": 287856, "Target": "RandomHostile" } } ]""", out _),
            "Only Self, Target, Playfield and SpawnedOn.");
    }

    static void Land(Character owner, int nanoId)
    {
        owner.Stats.Set(CharacterStat.MaxNCU, 100);
        Assert.AreEqual(BuffApplyDecision.Apply,
            owner.TryApplyBuff(TestNanos.Create(nanoId, canCancel: false), owner.Identity, DateTime.UtcNow, out _, out _));
    }

    static NpcScriptProgram? Compile(string spawnedOps, out List<string> problems, string extra = "")
    {
        string json = """{ "Id": "Test_RemoveNano", "Handlers": [ { "On": "Spawned", "Do": """ + spawnedOps + " } ]" + extra + " }";
        using JsonDocument document = JsonDocument.Parse(json);
        problems = new List<string>();
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(System.IO.Path.GetTempPath()))
            .CompileProgram("Test_RemoveNano.json", document.RootElement, problems);
    }

    sealed class Rig : IDisposable
    {
        internal readonly NpcCharacter Npc;
        internal readonly NpcBrain Brain;
        readonly NpcScriptRunner _runner;
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Playfield _playfield;
        readonly StubItemBuilder _items = new StubItemBuilder()
            .Add(TestNanos.Create(Shield, canCancel: false))
            .Add(TestNanos.Create(Other, canCancel: false));
        long _nowMs = Environment.TickCount64;
        bool _started;

        internal Rig(string spawnedOps, string extra = "", ScriptArgs? args = null)
        {
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton<WorldSimulationAccess>()
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .BuildServiceProvider();
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, _services);
            typeof(Playfield).GetField("_lifecycleSync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, new Lock());
            typeof(Playfield).GetField("_pendingStatRebases", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, new ConcurrentDictionary<Character, byte>());

            Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7001 }, _items)
            {
                Name = "Tower",
                Playfield = _playfield,
                Position = new Vector3(0, 0, 0)
            };
            Npc.Stats.Set(CharacterStat.Level, 200);
            Npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            Npc.Stats.Set(CharacterStat.Health, 1000);
            _registry.Register(Npc);
            Brain = NpcBrain.Create(Npc, Npc.Position);

            NpcScriptProgram? program = Compile(spawnedOps, out List<string> problems, extra);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, args ?? ScriptArgs.Empty, Npc);
            Npc.AttachScript(_runner);
        }

        internal Player Player(int id, double x)
        {
            Player player = TestWorld.CreatePlayer(id);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = _playfield;
            player.Position = new Vector3(x, 0, 0);
            _registry.Register(player);
            return player;
        }

        internal void Run()
        {
            if (!_started)
            {
                _started = true;
                _runner.Raise(NpcScriptTrigger.Spawned);
            }

            _nowMs += 1000;
            _runner.Tick(Math.Max(_nowMs, Environment.TickCount64 + 1000));
        }

        public void Dispose() => _services.Dispose();
    }
}
