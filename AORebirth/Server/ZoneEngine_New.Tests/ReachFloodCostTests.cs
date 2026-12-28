namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

using AORebirth.World.Pathfinding;

using DotRecast.Core.Numerics;
using DotRecast.Detour;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;

/// <summary>
/// The flood behind every "can I reach this enemy?" answer. At the last stop of Sheila Marlene's escort in Alappaa it
/// took about 8 ms per enemy, and one Glacial Spinetooth asked for several in a single think, so ticks ran over their 31 ms.
/// It has to give the answers Detour's own flood gives, for a fraction of the time.
/// </summary>
[TestClass]
public sealed class ReachFloodCostTests
{
    const int Alappaa = 4336;

    /// <summary>The five stops of the escort where a wave comes in, the staircase tunnel and the prison.</summary>
    static readonly Vector3[] Targets =
    [
        new(355.8f, 31.1f, 198.7f), new(314.6f, 31.1f, 363.2f), new(373.3f, 31.1f, 340.3f), new(421.7f, 31.1f, 312.4f),
        new(433.7f, 31.1f, 238.0f), new(254f, 15.2f, 390f), new(217f, 31.1f, 264f)
    ];

    static readonly DtQueryDefaultFilter Filter = new(0xFFFF, NavMeshDropLinks.PolyFlag, NavMeshAreas.Costs(1f));

    [TestMethod]
    [Timeout(60000)]
    public void TheFloodReachesWhatDetoursOwnFloodReachesAtTheSameWalk()
    {
        using NavMeshPathfinder finder = Load();
        foreach (Vector3 target in Targets)
        {
            Dictionary<long, float> expected = Detour(finder, target, out _);
            ReachMap map = finder.BuildReachMap(target, NpcAiRules.ReachRadiusMeters, NpcAiRules.ReachMapMaxPolys);

            Assert.AreEqual(ReachMapKind.Flooded, map.Kind, "at " + target);
            Assert.IsTrue(expected.Count > 20, "a flood worth comparing at " + target + ": " + expected.Count);
            Assert.AreEqual(expected.Count, map.PolyCount, "polygons at " + target);
            foreach ((long polygon, float walk) in expected)
            {
                Assert.IsTrue(map.TryGetCost(polygon, out float cost), "a polygon is missing at " + target);
                Assert.AreEqual(walk, cost, 0f, "walk at " + target);
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public void AFloodPastItsLimitIsTooLargeAndOneExactlyAtItIsNot()
    {
        using NavMeshPathfinder finder = Load();
        int polygons = finder.BuildReachMap(Targets[0], NpcAiRules.ReachRadiusMeters, NpcAiRules.ReachMapMaxPolys).PolyCount;

        Assert.AreEqual(ReachMapKind.Flooded, finder.BuildReachMap(Targets[0], NpcAiRules.ReachRadiusMeters, polygons).Kind);
        ReachMap over = finder.BuildReachMap(Targets[0], NpcAiRules.ReachRadiusMeters, polygons - 1);
        Assert.AreEqual(ReachMapKind.TooLarge, over.Kind);
        Assert.AreEqual(polygons, over.PolyCount, "It stops at the first polygon too many.");
        // The scratch state of a flood that stopped early does not leak into the next.
        Assert.AreEqual(polygons, finder.BuildReachMap(Targets[0], NpcAiRules.ReachRadiusMeters, NpcAiRules.ReachMapMaxPolys).PolyCount);
    }

    /// <summary>Measured against Detour's flood on the same machine in the same moment, best of many, so load does not decide it.</summary>
    [TestMethod]
    [Timeout(60000)]
    public void AFloodAtTheLastWaveCostsAFractionOfDetours()
    {
        using NavMeshPathfinder finder = Load();
        double detour = double.MaxValue, ours = double.MaxValue;
        for (int i = 0; i < 60; i++)
        {
            Detour(finder, Targets[0], out double ms);
            detour = Math.Min(detour, ms);
            long started = Stopwatch.GetTimestamp();
            finder.BuildReachMap(Targets[0], NpcAiRules.ReachRadiusMeters, NpcAiRules.ReachMapMaxPolys);
            ours = Math.Min(ours, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        Console.WriteLine($"Detour {detour:0.00} ms, ours {ours:0.00} ms");
        Assert.IsTrue(ours < detour / 3, $"Detour {detour:0.00} ms, ours {ours:0.00} ms");
    }

    static Dictionary<long, float> Detour(NavMeshPathfinder finder, Vector3 target, out double ms)
    {
        // Loads the tiles and finds where the map's target stands.
        Vector3 end = finder.BuildReachMap(target, NpcAiRules.ReachRadiusMeters, NpcAiRules.ReachMapMaxPolys).EndPoint;
        var query = new DtNavMeshQuery(finder.Streamer.Mesh);
        var at = new RcVec3f(end.X, end.Y, end.Z);
        query.FindNearestPoly(at, new RcVec3f(1f, 1f, 1f), Filter, out long start, out _, out _);
        const int Room = 16384;
        long[] polygons = new long[Room], parents = new long[Room];
        float[] walks = new float[Room];
        long started = Stopwatch.GetTimestamp();
        query.FindPolysAroundCircle(start, at, NpcAiRules.ReachRadiusMeters, Filter, polygons, parents, walks, out int count, Room);
        ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var found = new Dictionary<long, float>(count);
        for (int i = 0; i < count; i++)
            found[polygons[i]] = walks[i];
        return found;
    }

    static NavMeshPathfinder Load()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        if (string.IsNullOrWhiteSpace(root) || !NavMeshPathfinder.TryLoad(root, Alappaa, out NavMeshPathfinder? finder) || finder == null)
        {
            Assert.Inconclusive("Needs the private GameData's playfield " + Alappaa + " (AO_REBIRTH_GAMEDATA_PATH).");
            throw new InvalidOperationException();
        }

        return finder;
    }
}
