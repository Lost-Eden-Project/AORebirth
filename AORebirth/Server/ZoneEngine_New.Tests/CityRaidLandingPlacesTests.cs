namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;
using AORebirth.World.Pathfinding;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.WorldSimulation;

using Path = System.IO.Path;
using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Where the alien ship of every city for sale lands on the runtime GameData (rubi-ka.org bug #1289: on a building plot,
/// so the aliens came out in or on a house and never reached the players). The landings an admin set by hand are the
/// measure: 52 to 98 m from the controller, 6 m or more off every plot, on open walkable ground, with a nearly straight
/// walk to the controller that crosses no plot.
/// </summary>
[TestClass]
public sealed class CityRaidLandingPlacesTests
{
    const float TileMeters = 4f;

    /// <summary>The waves come out up to this far from the landing (CityRaid_Director.json, SpawnNpc Radius).</summary>
    const float SpawnRadius = 4f;

    /// <summary>Most of the walk to the controller that may lie on plots.</summary>
    const float MostMetersOverPlots = 10f;

    /// <summary>Plots surround these controllers: every way to them crosses some. 595's was set by an admin.</summary>
    static readonly HashSet<(int, int)> Enclosed = [(585, 2), (585, 3), (595, 0), (4894, 6)];

    [DataTestMethod]
    [DataRow(550)]
    [DataRow(585)]
    [DataRow(595)]
    [DataRow(620)]
    [DataRow(625)]
    [DataRow(687)]
    [DataRow(716)]
    [DataRow(717)]
    [DataRow(4894)]
    [DataRow(6101)]
    [DataRow(6102)]
    public void EveryCitysRaidLandsOffThePlotsWithAWalkToTheController(int playfieldId)
    {
        string root = Root(playfieldId);
        var catalog = new CityCatalog(root);
        Assert.IsTrue(catalog.RaidLandings.Reload().Ok);
        Assert.IsTrue(catalog.TryGetPlayfield(playfieldId, out CityPlayfieldDefinition city));
        Vector3 scripted = ScriptLanding(root);
        Assert.IsTrue(NavMeshPathfinder.TryLoad(root, playfieldId, out NavMeshPathfinder? paths) && paths != null);
        using NavMeshPathfinder walks = paths;
        TerrainHeightfield? terrain = PlayfieldCollisionLoader.Load(root, playfieldId)?.Terrain;
        List<ZoneTriggerVolume> water = Water(root, playfieldId);

        Dictionary<int, NVector3> placed = new GameDataStore(new StubLogger()).ReadUnroutedPlayfieldDynels(playfieldId)!.Dynels
            .Where(d => CityController.IsCityControllerType((LostEden.Protocol.GameData.IdentityType)d.IdentityType))
            .ToDictionary(d => d.IdentityInstance, d => new NVector3(d.Position.X, d.Position.Y, d.Position.Z));
        HashSet<(int X, int Z)> plots = city.Controllers.SelectMany(Plots).ToHashSet();

        var wrong = new List<string>();
        int cities = 0;
        foreach (CityControllerDefinition controller in city.Controllers.Where(c => c.BuildableTiles > 0 && placed.ContainsKey(c.DynelInstance)))
        {
            cities++;
            NVector3 at = placed[controller.DynelInstance];
            NVector3 landing;
            if (catalog.RaidLandings.TryGet(playfieldId, controller.Index, out Vector3 set))
                landing = new NVector3(set.xf, set.yf, set.zf);
            else
            {
                landing = at + new NVector3(scripted.xf, scripted.yf, scripted.zf);
                if (terrain != null && terrain.TryGetHeight(landing.X, landing.Z, out float ground))
                    landing.Y = ground;
            }

            if (Problem() is { } problem)
                wrong.Add(controller.Index + " at " + landing + ": " + problem);

            string? Problem()
            {
                float gap = Gap(plots, landing);
                if (gap <= SpawnRadius)
                    return "the waves come out on a plot (" + gap + " m from one)";
                if (water.Any(w => w.UnderWater(landing.X, landing.Y - 0.3f, landing.Z)))
                    return "under water";
                if (!walks.IsDestinationOnMesh(landing))
                    return "not on walkable ground";
                if (placed.Values.Any(other => NVector3.Distance(other, landing) < NVector3.Distance(at, landing) - 0.01f))
                    return "nearer to another city's controller";
                var route = new List<NVector3>();
                if (!walks.TryFindPath(landing, at, route) || NVector3.Distance(route[^1], at) > 6f)
                    return "no walk to the controller";
                float over = OverPlots(plots, landing, route);
                return over > MostMetersOverPlots && !Enclosed.Contains((playfieldId, controller.Index))
                    ? "the walk to the controller crosses " + over + " m of plots"
                    : null;
            }
        }

        Assert.IsTrue(cities > 0, "no city on " + playfieldId);
        Assert.AreEqual(0, wrong.Count, wrong.Count + " of " + cities + " cities on " + playfieldId + ":\n" + string.Join("\n", wrong));
    }

    static string Root(int playfieldId)
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, CityRaidLandings.FileName))
            || !File.Exists(Path.Combine(root, "Playfields", playfieldId.ToString(), "Navmesh.dat")))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Playfields).");
        return root!;
    }

    /// <summary>The landing of a city without its own: the raid director script's, an offset from the controller.</summary>
    static Vector3 ScriptLanding(string root)
    {
        using JsonDocument script = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "NpcScripts", "CityRaid_Director.json")));
        float[] offset = script.RootElement.GetProperty("Bindings")[0].GetProperty("Args").GetProperty(CityRaidLandings.ScriptParameter)
            .EnumerateArray().Select(v => v.GetSingle()).ToArray();
        return new Vector3(offset[0], offset[1], offset[2]);
    }

    static IEnumerable<(int, int)> Plots(CityControllerDefinition controller)
        => from zone in controller.Zones
           from x in Enumerable.Range(0, CityZone.Tiles)
           from z in Enumerable.Range(0, CityZone.Tiles)
           where zone.IsBuildable(x, z)
           select (zone.OriginTileX + x, zone.OriginTileZ + z);

    /// <summary>Metres from <paramref name="at"/> to the nearest plot, 40 when none is that near.</summary>
    static float Gap(HashSet<(int X, int Z)> plots, NVector3 at)
    {
        const int Reach = 10;
        int tileX = Tile(at.X), tileZ = Tile(at.Z);
        float nearest = Reach * TileMeters;
        for (int x = tileX - Reach; x <= tileX + Reach; x++)
            for (int z = tileZ - Reach; z <= tileZ + Reach; z++)
                if (plots.Contains((x, z)))
                {
                    float dx = MathF.Max(0, MathF.Max(x * TileMeters - at.X, at.X - (x + 1) * TileMeters));
                    float dz = MathF.Max(0, MathF.Max(z * TileMeters - at.Z, at.Z - (z + 1) * TileMeters));
                    nearest = MathF.Min(nearest, MathF.Sqrt(dx * dx + dz * dz));
                }
        return nearest;
    }

    static float OverPlots(HashSet<(int X, int Z)> plots, NVector3 from, List<NVector3> route)
    {
        float over = 0;
        foreach (NVector3 to in route)
        {
            float length = NVector3.Distance(from, to);
            int steps = Math.Max(1, (int)length);
            for (int i = 0; i < steps; i++)
            {
                NVector3 at = NVector3.Lerp(from, to, (i + 0.5f) / steps);
                if (plots.Contains((Tile(at.X), Tile(at.Z))))
                    over += length / steps;
            }
            from = to;
        }
        return over;
    }

    static int Tile(float meters) => (int)MathF.Floor(meters / TileMeters);

    static List<ZoneTriggerVolume> Water(string root, int playfieldId)
    {
        string path = GameDataPaths.ResolveFile(root, GameDataPaths.PlayfieldWaterRelativePath(playfieldId));
        return !File.Exists(path)
            ? []
            : PlayfieldWaterDat.Parse(File.ReadAllBytes(path), out _).Where(w => w.Vertices != null && w.Triangles != null)
                .Select(w => new ZoneTriggerVolume
                {
                    WaterTriangles = w.Triangles!.SelectMany(i => new[] { w.Vertices![i * 3], w.Vertices[i * 3 + 1], w.Vertices[i * 3 + 2] }).ToArray()
                }).ToList();
    }
}
