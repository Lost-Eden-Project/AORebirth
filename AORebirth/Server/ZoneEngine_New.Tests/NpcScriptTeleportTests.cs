namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.NpcScripts;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Script request (Faffy, 2026-11-14): Teleport moves the NPC itself at once. Spirit Goddess (SPGO, pf 4335) jumps to an
/// intermediate point and then her chamber altar five times a fight; Ground Chief Aune (GNCE, pf 6055) jumps to one of
/// eight walkway points about nine times a fight. Both do it mid-combat, so the jump must keep the fight (target and
/// hate) and, with SetHome, must not leash her straight back to where she stood.
/// </summary>
[TestClass]
public sealed class NpcScriptTeleportTests
{
    static readonly Vector3 Start = new(0, 0, 0);
    static readonly Identity Attacker = new() { Type = IdentityType.SimpleChar, Instance = 4335001 };

    [TestMethod]
    [Timeout(5000)]
    public void AuneJumpsToAWalkwayPointMidFightAndKeepsHerTargetAndHate()
    {
        var rig = new Rig("""[ { "Teleport": { "To": "$Walkway[3]", "SetHome": true } } ]""", Walkway());
        rig.EnterFight();

        rig.Run();

        Vector3 landing = Walkway()[3];
        AssertAt(landing, rig.Npc.Position, "She stands on walkway point 3 at once.");
        Assert.IsTrue(rig.Brain.Hate.Contains(Attacker), "Her hate list survives the jump.");
        Assert.AreEqual(Attacker.Instance, rig.Npc.FightingTarget.Instance, "She is still fighting the same player.");
        Assert.IsNotNull(rig.Brain.Home, "She has a home.");
        AssertAt(landing, rig.Brain.Home!, "SetHome: her home moved with her, so the leash measures from the walkway.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void WithoutSetHomeTheHomeStaysWhereItWas()
    {
        var rig = new Rig("""[ { "Teleport": [60, 0, 0] } ]""");

        rig.Run();

        AssertAt(new Vector3(60, 0, 0), rig.Npc.Position, "The bare point form teleports.");
        AssertAt(Start, rig.Brain.Home!, "Without SetHome the home is the spawn point still.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void TheGoddessGoesToTheIntermediatePointWaitsAndThenTheAltarWithoutBlocking()
    {
        // Spirit Goddess: intermediate point, 4 s, chamber altar. Teleport does not block; the Wait does.
        var rig = new Rig("""
            [ { "Teleport": { "To": [10, 0, 10], "SetHome": true } }, { "Wait": 4000 },
              { "Teleport": { "To": [30, 0, 30], "SetHome": true } }, { "SetVar": { "Var": 0, "Value": 1 } } ]
            """);
        rig.EnterFight();

        rig.Run();
        AssertAt(new Vector3(10, 0, 10), rig.Npc.Position, "The first jump is to the intermediate point.");

        rig.Run(5000);
        AssertAt(new Vector3(30, 0, 30), rig.Npc.Position, "After the wait she is at the altar.");
        AssertAt(new Vector3(30, 0, 30), rig.Brain.Home!);
        Assert.IsTrue(rig.Brain.Hate.Contains(Attacker), "Two jumps later the fight is still on.");
    }

    [TestMethod]
    public void TeleportCompilesItsFormsAndRejectsAMissingTo()
    {
        Assert.IsNotNull(Compile("""[ { "Teleport": "Home" } ]""", out List<string> problems), string.Join("; ", problems));
        Assert.IsNotNull(Compile("""[ { "Teleport": { "To": [1, 2, 3] } } ]""", out problems), string.Join("; ", problems));

        Assert.IsNull(Compile("""[ { "Teleport": { "SetHome": true } } ]""", out problems), "Object form without To.");
        Assert.IsNull(Compile("""[ { "Teleport": "Nowhere" } ]""", out _), "Not a move point.");
    }

    [TestMethod]
    public void ATeleportingProgramCannotBeAFeatureOverlay()
    {
        NpcScriptProgram program = Compile("""[ { "Teleport": [1, 0, 1] } ]""", out List<string> problems)!;
        Assert.IsNotNull(program, string.Join("; ", problems));
        Assert.IsTrue(program.HasMovement, "Teleport moves the NPC, so only its own binding may run it.");
    }

    [TestMethod]
    public void SpawnWorldItemTakesAtOrOffsetButNotBoth()
    {
        const string item = "\"Item\": \"$Cloud\", \"LifetimeSeconds\": 60";
        Assert.IsNotNull(Compile("[ { \"SpawnWorldItem\": { " + item + ", \"At\": [1, 0, 1] } } ]", out List<string> problems, CloudParam),
            string.Join("; ", problems));
        Assert.IsNotNull(Compile("[ { \"SpawnWorldItem\": { " + item + ", \"At\": \"$Spot\" } } ]", out problems, CloudParam),
            string.Join("; ", problems));
        Assert.IsNull(Compile("[ { \"SpawnWorldItem\": { " + item + ", \"At\": [1, 0, 1], \"Offset\": [0, 0, 1] } } ]", out _, CloudParam),
            "At and Offset together is an error.");
    }

    const string CloudParam = """, "Params": { "Cloud": "ItemHash", "Spot": "Vector3" }""";

    static NpcScriptProgram? Compile(string spawnedOps, out List<string> problems, string extra = "")
    {
        string json = """{ "Id": "Test_Teleport", "Handlers": [ { "On": "Spawned", "Do": """ + spawnedOps + " } ]" + extra + " }";
        using JsonDocument document = JsonDocument.Parse(json);
        problems = new List<string>();
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(System.IO.Path.GetTempPath()))
            .CompileProgram("Test_Teleport.json", document.RootElement, problems);
    }

    static Vector3[] Walkway() =>
    [
        new(100, 5, 100), new(110, 5, 100), new(120, 5, 100), new(130, 5, 110),
        new(130, 5, 120), new(120, 5, 130), new(110, 5, 130), new(100, 5, 120)
    ];

    static void AssertAt(Vector3 expected, Vector3 actual, string message = "")
    {
        Assert.AreEqual(expected.x, actual.x, 0.01, message);
        Assert.AreEqual(expected.y, actual.y, 0.01, message);
        Assert.AreEqual(expected.z, actual.z, 0.01, message);
    }

    sealed class Rig
    {
        internal readonly NpcCharacter Npc;
        internal readonly NpcBrain Brain;
        readonly NpcScriptRunner _runner;
        long _nowMs = Environment.TickCount64;

        internal Rig(string spawnedOps, Vector3[]? walkway = null)
        {
            Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 6055001 }, new Items())
            {
                Name = "Ground Chief Aune"
            };
            Npc.Stats.Set(CharacterStat.Level, 200);
            Npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            Npc.Stats.Set(CharacterStat.Health, 1000);
            Npc.Position = new Vector3(Start.x, Start.y, Start.z);
            Brain = NpcBrain.Create(Npc, Npc.Position);

            string extra = walkway == null ? string.Empty : """, "Params": { "Walkway": "Vector3[]" }""";
            NpcScriptProgram? program = Compile(spawnedOps, out List<string> problems, extra);
            Assert.IsNotNull(program, string.Join("; ", problems));

            ScriptArgs args = walkway == null
                ? ScriptArgs.Empty
                : new ScriptArgs([walkway], Array.Empty<int>(), Array.Empty<string?>());
            _runner = new NpcScriptRunner(program, args, Npc);
            Npc.AttachScript(_runner);
        }

        /// <summary>Puts a player on her hate list and her on that player, as a fight in progress.</summary>
        internal void EnterFight()
        {
            Brain.Hate.Add(Attacker, 500f);
            Npc.SetFightingTarget(Attacker);
        }

        /// <summary>Starts the Spawned handler on the first call, then one script tick <paramref name="advanceMs"/> later.</summary>
        internal void Run(int advanceMs = 0)
        {
            if (!_started)
            {
                _started = true;
                _runner.Raise(NpcScriptTrigger.Spawned);
            }

            _nowMs += 1000 + advanceMs;
            _runner.Tick(Math.Max(_nowMs, Environment.TickCount64 + 1000 + advanceMs));
        }

        bool _started;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 60550000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
