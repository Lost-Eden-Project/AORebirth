namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using AORebirth.Core.GameData;
using AORebirth.DungeonGenerator;
using AORebirth.World.Collision;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Every interior doorway of a generated dungeon can be walked through. An entrance template is modelled with a wall in
/// its way-in doorway, so one placed as an ordinary room seals whatever lies behind it.
/// </summary>
[TestClass]
public sealed class DungeonDoorwayPassageTests
{
    static string RuntimeRoot()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "Playfields", "362")))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the full GameData.");
        return root!;
    }

    /// <summary>A Third Pantheon mission whose room 14 (SL_TM_entrance_1_ICE) walled off room 15.</summary>
    [TestMethod]
    public void TheReportedPantheonMissionHasNoWalledDoorway()
    {
        string root = RuntimeRoot();
        AssertPassable(root, new DungeonGenerator(root), style: 362, seed: 867836749, size: 5);
    }

    [TestMethod]
    [DataRow(320)]
    [DataRow(321)]
    [DataRow(324)]
    [DataRow(341)]
    [DataRow(351)]
    [DataRow(362)]
    public void NoInteriorDoorwayIsWalledOff(int style)
    {
        string root = RuntimeRoot();
        var generator = new DungeonGenerator(root);
        for (int seed = 1; seed <= 12; seed++)
            AssertPassable(root, generator, style, seed, size: 4 + seed);
    }

    static void AssertPassable(string root, DungeonGenerator generator, int style, int seed, int size)
    {
        DungeonGenerationResult result = generator.Generate(new DungeonGenerationRequest
        {
            StyleId = style, Seed = seed, FloorCount = 1, FloorSize = size, FloorHeight = 64,
            UseFloorTransitions = true, Layout = DungeonLayoutKind.Planned
        });
        DungeonWorldLayout layout = DungeonCollisionBuilder.BuildLayout(root, result.Generator);
        var walled = new List<string>();
        foreach (DungeonDoorPlacement door in layout.Doors)
        {
            if (!door.IsExit && IsWalled(layout.Collision, door))
                walled.Add(result.Rooms[door.Room].Shape.Name + " - " + result.Rooms[door.LinkedRoom].Shape.Name + " at " + door.Position);
        }

        Assert.AreEqual(0, walled.Count, "Style " + style + " seed " + seed + " size " + size + ": " + string.Join("; ", walled));
    }

    /// <summary>No line at body height crosses the doorway, from 1.5 units before it to 1.5 past it.</summary>
    static bool IsWalled(PlayfieldCollisionSet collision, DungeonDoorPlacement door)
    {
        const float Reach = 1.5f;
        double yaw = door.YawDegrees * Math.PI / 180.0;
        var ahead = new Vector3((float)Math.Sin(yaw), 0f, (float)Math.Cos(yaw));
        var aside = new Vector3(ahead.Z, 0f, -ahead.X);
        foreach (float offset in new[] { -0.9f, -0.45f, 0.02f, 0.45f, 0.9f })
        {
            Vector3 from = door.Position + (aside * offset) + new Vector3(0f, 1.3f, 0f) - (ahead * Reach);
            if (!Crosses(collision, from, ahead, 2f * Reach))
                return false;
        }

        return true;
    }

    static bool Crosses(PlayfieldCollisionSet collision, Vector3 from, Vector3 direction, float length)
    {
        foreach (CollisionTriangleMesh mesh in collision.SurfaceMeshes)
            foreach (CollisionTriangle triangle in mesh.Triangles)
                if (Hits(from, direction, length, mesh.Vertices[triangle.A], mesh.Vertices[triangle.B], mesh.Vertices[triangle.C]))
                    return true;
        return false;
    }

    static bool Hits(Vector3 from, Vector3 direction, float length, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a;
        Vector3 p = Vector3.Cross(direction, ac);
        float determinant = Vector3.Dot(ab, p);
        if (MathF.Abs(determinant) < 1e-7f)
            return false;
        Vector3 s = from - a;
        float u = Vector3.Dot(s, p) / determinant;
        Vector3 q = Vector3.Cross(s, ab);
        float v = Vector3.Dot(direction, q) / determinant;
        float distance = Vector3.Dot(ac, q) / determinant;
        return u >= 0f && v >= 0f && u + v <= 1f && distance >= 0f && distance <= length;
    }
}
