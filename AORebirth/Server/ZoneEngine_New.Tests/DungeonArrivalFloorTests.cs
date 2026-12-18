namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.DungeonGenerator;
using AORebirth.World.Collision;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A generated dungeon's arrival point stands on its floor (team request 166). The generator puts the spawn at the
/// entrance room's lowest ground tile; in a city raid ship's entrance room (style 382) the floor at the spawn is 1.42 m
/// above that, so every raid arrived inside the floor, and a player whose position the server asserted stayed there
/// ("No collision geometry below ... holding altitude"). The arrival is now the floor the dungeon's collision has at the
/// spawn. Runs on the runtime GameData (AO_REBIRTH_GAMEDATA_PATH); the city raid ship needs data that maps its entrance.
/// </summary>
[TestClass]
public sealed class DungeonArrivalFloorTests
{
    const int PlayfieldId = 0x0FF00166;

    static readonly Lazy<GameDataStore?> Runtime = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "Dungeons")))
            return null;
        return new GameDataStore(new Logger(), null, root);
    });

    /// <summary>
    /// The mission styles' arrivals stand on their floor and move no more than the gap they had: centimetres, and the
    /// mothership's 0.22 m (near enough that the void probe found it, so it never trapped anyone).
    /// </summary>
    [TestMethod]
    [DataRow(320, 0.1)]
    [DataRow(321, 0.1)]
    [DataRow(324, 0.1)]
    [DataRow(341, 0.1)]
    [DataRow(351, 0.1)]
    [DataRow(362, 0.1)]
    [DataRow(386, 0.3)]
    public void AMissionStylesArrivalStandsOnItsFloor(int style, double mostLift)
    {
        double highestLift = Arrivals(Data(), style, floorSize: 5);
        Assert.IsTrue(highestLift < mostLift, "style " + style + " moved its arrival " + highestLift + " m.");
    }

    [TestMethod]
    public void TheCityRaidShipArrivesOnItsEntranceRoomFloorNotInsideIt()
    {
        GameDataStore data = Data();
        double highestLift;
        try
        {
            highestLift = Arrivals(data, style: 382, floorSize: 7);
        }
        catch (InvalidDataException unmapped)
        {
            Assert.Inconclusive("This GameData has no city raid ship entrance (live LostEden_GameData has it): " + unmapped.Message);
            return;
        }
        // The defect: the spawn is 1.42 m under the floor, where the void probe cannot see the floor above it.
        Assert.IsTrue(highestLift is > 1.3 and < 1.5, "the city raid ship's arrival rises 1.42 m onto its floor: " + highestLift);
    }

    /// <summary>
    /// Generates the style's layouts for 12 seeds, checks each arrival stands on the floor at its spawn, and returns the
    /// most any arrival rose above its spawn.
    /// </summary>
    static double Arrivals(GameDataStore data, int style, int floorSize)
    {
        var generator = new DungeonGenerator(data.RootPath);
        double highestLift = 0;
        for (int seed = 1; seed <= 12; seed++)
        {
            DungeonGenerationResult result = generator.Generate(new DungeonGenerationRequest
            {
                StyleId = style, Seed = seed, FloorCount = 1, FloorSize = floorSize, FloorHeight = 128, BossFloor = false,
                UseFloorTransitions = false, LockedDoorChancePercent = 0, BuildingInstance = unchecked((int)0xC00010F4),
                Layout = DungeonLayoutKind.Planned
            });
            DungeonWorldLayout dungeon = DungeonCollisionBuilder.BuildLayout(data.RootPath, result.Generator);
            using PlayfieldWorldSimulation world = PlayfieldWorldSimulation.Create(PlayfieldId,
                new PlayfieldGeometryData { Collision = dungeon.Collision }, null, DestinationsCatalog.Instance, data, new Logger());
            var spawn = new Vector3(result.Spawn.X, result.Spawn.Y, result.Spawn.Z);

            Vector3 arrival = AcgDungeonPlayfield.GroundedSpawn(world, spawn);

            string where = "style " + style + " seed " + seed + " spawn " + spawn + " arrival " + arrival;
            Assert.AreEqual(spawn.x, arrival.x, where);
            Assert.AreEqual(spawn.z, arrival.z, where);
            Assert.IsTrue(arrival.y - spawn.y is > -0.5 and < 2.5, "the arrival moves onto the floor at the spawn: " + where);
            // The motor's void probe (CharacterMotor.HasGeometryBelow) from the arrival finds the floor it stands on.
            Assert.IsTrue(world.TryRaycastDown(new Vector3(arrival.x, arrival.y + MovementConfig.VoidProbeLift, arrival.z),
                MovementConfig.VoidProbeDepth, out Vector3 below), "nothing under the arrival: " + where);
            Assert.IsTrue(Math.Abs(below.y - arrival.y) < 0.05, "the floor under the arrival is " + below.y + ": " + where);
            highestLift = Math.Max(highestLift, arrival.y - spawn.y);
        }

        return highestLift;
    }

    static GameDataStore Data() => Runtime.Value ?? throw Inconclusive();

    [TestMethod]
    public void ATransferCarryingTheLayoutsSpawnLandsOnTheArrivalAndAnyOtherLandingIsKept()
    {
        var spawn = new Vector3(2.5, 20.006, 185);
        var arrival = new Vector3(2.5, 21.425, 185);
        var layout = new DungeonLayout(null!, default, [], spawn, 1, null);
        var playfield = (QuestDungeonPlayfield)RuntimeHelpers.GetUninitializedObject(typeof(QuestDungeonPlayfield));
        typeof(AcgDungeonPlayfield).GetField("<Layout>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(playfield, layout);
        typeof(AcgDungeonPlayfield).GetField("<ArrivalSpawn>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(playfield, arrival);

        Vector3 landed = playfield.ArrivalFor(new Vector3(2.5, 20.006, 185));
        Assert.AreEqual(arrival.y, landed.y, "the layout's spawn, as another zone generated it, lands on the floor");

        var elsewhere = new Vector3(40, 8, 60);
        Assert.AreSame(elsewhere, playfield.ArrivalFor(elsewhere), "an exit device or teleport keeps its own landing");
    }

    static Exception Inconclusive()
    {
        Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Dungeons).");
        return new InvalidOperationException();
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
}
