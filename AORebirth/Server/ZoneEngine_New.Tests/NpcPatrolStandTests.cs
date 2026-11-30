namespace ZoneEngine_New.Tests;

using System.Collections.Generic;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.NpcScripts;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Movement.Patrol.StandSeconds (team request 43). Live stock patrols stand a fixed time at some waypoints before the
/// next leg: five of sixteen South of Elysium Callous Mortiigs (pf 4540) stood 11-30 s at their route ends, the same
/// every lap; the other eleven walked straight on. A waypoint without a stand time walks on exactly as before.
/// </summary>
[TestClass]
public sealed class NpcPatrolStandTests
{
    static readonly Vector3[] Route = [new Vector3(10, 0, 0), new Vector3(10, 0, 30)];

    [TestMethod]
    [Timeout(5000)]
    public void APatrolStandsAtAWaypointForItsStandTimeThenWalksTheNextLeg()
    {
        NpcCharacter npc = CreateNpc();
        npc.Position = NpcSpread.Destination(npc, Route[0]);
        NpcBrain brain = Patroller(npc, [2.0, 0]);
        Vector3 first = NpcSpread.Destination(npc, Route[0]);
        Vector3 second = NpcSpread.Destination(npc, Route[1]);

        brain.Tick(1);
        Assert.AreEqual(1, brain.PatrolIndex, "Arrival moves the cursor on to the next leg.");
        Assert.IsTrue(brain.PatrolStandRemaining > 0, "It stands at the waypoint it reached.");
        AssertAt(first, brain.PatrolAnchor, "The leash measures from where it stands.");
        Assert.IsFalse(npc.Motor.HasPath, "No leg is walked while it stands.");

        brain.Tick(1);
        Assert.IsTrue(brain.PatrolStandRemaining > 0, "Still standing one second in.");
        AssertAt(first, brain.PatrolAnchor, "Still anchored where it stands.");
        AssertAt(first, npc.Position, "It has not moved.");

        brain.Tick(1);
        Assert.AreEqual(0, brain.PatrolStandRemaining, "Two seconds stood: the next leg starts.");
        AssertAt(second, brain.PatrolAnchor, "It heads for the next waypoint.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AWaypointWithoutAStandTimeWalksStraightOn()
    {
        NpcCharacter npc = CreateNpc();
        npc.Position = NpcSpread.Destination(npc, Route[1]);
        NpcBrain brain = Patroller(npc, [2.0, 0]);
        // Heading for the second waypoint and standing on it.
        SetIndex(brain, 1);

        brain.Tick(1);
        Assert.AreEqual(0, brain.PatrolIndex);
        Assert.AreEqual(0, brain.PatrolStandRemaining, "Stand time 0 does not stand.");
        AssertAt(NpcSpread.Destination(npc, Route[0]), brain.PatrolAnchor, "The next leg starts on arrival.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void APatrolWithoutStandTimesWalksStraightOnAsBefore()
    {
        NpcCharacter npc = CreateNpc();
        npc.Position = NpcSpread.Destination(npc, Route[0]);
        NpcBrain brain = Patroller(npc, null);

        brain.Tick(1);
        Assert.AreEqual(1, brain.PatrolIndex);
        Assert.AreEqual(0, brain.PatrolStandRemaining);
        AssertAt(NpcSpread.Destination(npc, Route[1]), brain.PatrolAnchor, "It heads for the next waypoint.");
    }

    [TestMethod]
    [Timeout(5000)]
    public void HateDuringAStandStillLeashesAndDropsTheStand()
    {
        NpcCharacter npc = CreateNpc();
        npc.Position = NpcSpread.Destination(npc, Route[0]);
        NpcBrain brain = Patroller(npc, [30.0, 0]);

        brain.Tick(1);
        Assert.IsTrue(brain.PatrolStandRemaining > 0);

        // Hate with nobody nearby leashes: a stand must not hold the root on the patrol.
        brain.AddThreat(new Identity { Type = IdentityType.SimpleChar, Instance = 4260 }, 10f);
        brain.Tick(1);

        Assert.IsTrue(brain.Hate.IsEmpty);
        Assert.AreEqual(0, brain.PatrolStandRemaining, "An interrupted stand is dropped, not resumed somewhere else.");
    }

    [TestMethod]
    public void TheBindingCompilesStandSecondsPerWaypoint()
    {
        ScriptPatrol patrol = CompilePatrol("""{ "Waypoints": [[1,0,1],[2,0,2],[3,0,3]], "StandSeconds": [21, 0, 30.5] }""");
        CollectionAssert.AreEqual(new[] { 21.0, 0, 30.5 }, patrol.StandSeconds);
    }

    [TestMethod]
    public void ABindingWithoutStandSecondsOrAllZeroStandsNowhere()
    {
        Assert.IsNull(CompilePatrol("""{ "Waypoints": [[1,0,1],[2,0,2]] }""").StandSeconds);
        Assert.IsNull(CompilePatrol("""{ "Waypoints": [[1,0,1],[2,0,2]], "StandSeconds": [0, 0] }""").StandSeconds);
    }

    [TestMethod]
    public void StandSecondsOfTheWrongLengthOrNegativeAreRejected()
    {
        foreach (string bad in new[]
                 {
                     """{ "Waypoints": [[1,0,1],[2,0,2]], "StandSeconds": [21] }""",
                     """{ "Waypoints": [[1,0,1],[2,0,2]], "StandSeconds": [21, -1] }""",
                     """{ "Waypoints": [[1,0,1],[2,0,2]], "StandSeconds": [21, "x"] }""",
                     """{ "Waypoints": [[1,0,1],[2,0,2]], "StandSeconds": 21 }""",
                 })
        {
            var problems = new List<string>();
            Assert.IsNull(CompileBinding(bad, problems), bad);
            Assert.IsTrue(problems.Exists(p => p.Contains("StandSeconds")), bad + ": " + string.Join("; ", problems));
        }
    }

    static ScriptPatrol CompilePatrol(string patrolJson)
    {
        var problems = new List<string>();
        NpcScriptBinding? binding = CompileBinding(patrolJson, problems);
        Assert.IsNotNull(binding, string.Join("; ", problems));
        Assert.IsNotNull(binding.Patrol);
        return binding.Patrol;
    }

    static NpcScriptBinding? CompileBinding(string patrolJson, List<string> problems)
    {
        using JsonDocument document = JsonDocument.Parse(
            """{ "SpawnPoint": "CLMG@522.0,6.7,617.7", "Playfield": 4540, "Movement": { "Patrol": """ + patrolJson + " } }");
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(System.IO.Path.GetTempPath()))
            .CompileBinding("Test_PatrolStand.bindings.json", 0, document.RootElement, null, problems);
    }

    static void AssertAt(Vector3 expected, Vector3? actual, string message)
    {
        Assert.IsNotNull(actual, message);
        Vector3 at = actual!;
        double dx = at.x - expected.x, dy = at.y - expected.y, dz = at.z - expected.z;
        Assert.IsTrue(dx * dx + dy * dy + dz * dz < 0.01f, message + $" (expected {expected.x},{expected.y},{expected.z}; was {at.x},{at.y},{at.z})");
    }

    static void SetIndex(NpcBrain brain, int index)
        => typeof(NpcBrain).GetProperty(nameof(NpcBrain.PatrolIndex), System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .SetValue(brain, index);

    static NpcBrain Patroller(NpcCharacter npc, double[]? stand)
    {
        NpcBrain brain = NpcBrain.Create(npc, npc.Position);
        brain.PatrolWaypoints = Route;
        brain.PatrolStandSeconds = stand;
        brain.PatrolEnabled = true;
        return brain;
    }

    static NpcCharacter CreateNpc(int instance = 1201)
        => new(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder());
}
