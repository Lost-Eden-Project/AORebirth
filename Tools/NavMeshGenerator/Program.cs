using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;
using AORebirth.World.Pathfinding;

using DotRecast.Core.Numerics;

internal static class Program
{
    static int Main(string[] args)
    {
        try
        {
            Options options = Options.Parse(args);
            string gameData = string.IsNullOrWhiteSpace(options.GameDataRoot)
                ? ResolveRepoGameData()
                : options.GameDataRoot;
            if (!Directory.Exists(gameData))
                throw new DirectoryNotFoundException("GameData directory not found: " + gameData);
            Console.WriteLine("GAMEDATA " + gameData);

            string configPath = string.IsNullOrWhiteSpace(options.ConfigPath)
                ? NavMeshBuildSettings.DefaultPathBesideGameData(gameData)
                : options.ConfigPath;
            NavMeshBuildSettings settings = NavMeshBuildSettings.Load(configPath);
            Console.WriteLine("CONFIG " + configPath);

            var ids = new List<int>();
            if (options.PlayfieldId.HasValue)
            {
                ids.Add(options.PlayfieldId.Value);
            }
            else
            {
                string playfields = Path.Combine(gameData, GameDataPaths.PlayfieldsFolderName);
                if (!Directory.Exists(playfields))
                    throw new DirectoryNotFoundException("Playfields folder not found: " + playfields);

                string[] dirs = Directory.GetDirectories(playfields);
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (int.TryParse(Path.GetFileName(dirs[i]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                        && id > 0)
                        ids.Add(id);
                }

                ids.Sort();
            }

            int baked = 0;
            int skipped = 0;
            int failed = 0;
            int uncovered = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                if (DungeonPlayfieldKinds.IsStyleTemplate(gameData, id))
                {
                    Console.WriteLine("SKIP template playfield=" + id.ToString(CultureInfo.InvariantCulture));
                    skipped++;
                    continue;
                }

                string output = Path.Combine(gameData, GameDataPaths.PlayfieldNavMeshRelativePath(id));
                if (File.Exists(output) && !options.Overwrite)
                {
                    Console.WriteLine("SKIP exists playfield=" + id.ToString(CultureInfo.InvariantCulture));
                    skipped++;
                    continue;
                }

                try
                {
                    var collision = PlayfieldCollisionResolver.Resolve(gameData, id);
                    if (!collision.HasCollision)
                    {
                        Console.WriteLine("SKIP empty-collision playfield=" + id.ToString(CultureInfo.InvariantCulture));
                        skipped++;
                        continue;
                    }

                    IReadOnlyList<PlayfieldWaterEntry> water = NavMeshAreas.LoadPlayfieldWater(gameData, id);
                    long started = Stopwatch.GetTimestamp();
                    NavMeshBakeResult result = NavMeshBaker.Bake(collision, settings, water, options.Threads);
                    double bakeSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    NavMeshFile.Write(output, result);
                    Console.WriteLine(
                        "BAKE playfield="
                        + id.ToString(CultureInfo.InvariantCulture)
                        + " triangles="
                        + result.SourceTriangles.ToString(CultureInfo.InvariantCulture)
                        + " water="
                        + water.Count.ToString(CultureInfo.InvariantCulture)
                        + " tiles="
                        + result.TileCount.ToString(CultureInfo.InvariantCulture)
                        + " seconds="
                        + bakeSeconds.ToString("F1", CultureInfo.InvariantCulture)
                        + " bytes="
                        + new FileInfo(output).Length.ToString(CultureInfo.InvariantCulture));
                    if (result.DropLinks != null)
                    {
                        ReportDropLinks(id, result.DropLinks);
                        uncovered += AuditSpawnCoverage(gameData, id, result.DropLinks);
                    }

                    baked++;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(
                        "FAIL playfield="
                        + id.ToString(CultureInfo.InvariantCulture)
                        + " "
                        + exception.Message);
                    Console.Error.WriteLine(exception.StackTrace);
                    failed++;
                }
            }

            Console.WriteLine(
                "NAVMESH_GENERATE baked="
                + baked.ToString(CultureInfo.InvariantCulture)
                + " skipped="
                + skipped.ToString(CultureInfo.InvariantCulture)
                + " failed="
                + failed.ToString(CultureInfo.InvariantCulture));
            if (failed > 0)
            {
                Console.Error.WriteLine("NAVMESH_GENERATE=FAIL");
                return 1;
            }

            if (uncovered > 0 && options.RequireSpawnCoverage)
            {
                Console.Error.WriteLine("NAVMESH_GENERATE=FAIL spawn points on islands without a drop link: " + uncovered.ToString(CultureInfo.InvariantCulture));
                return 1;
            }

            Console.WriteLine("NAVMESH_GENERATE=PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("NAVMESH_GENERATE=FAIL " + exception.Message);
            return 1;
        }
    }

    static void ReportDropLinks(int playfieldId, NavMeshDropLinkReport report)
    {
        int[] h = report.DropHistogram;
        Console.WriteLine(
            "DROPLINKS playfield="
            + playfieldId.ToString(CultureInfo.InvariantCulture)
            + " components="
            + report.ComponentCount.ToString(CultureInfo.InvariantCulture)
            + " islands="
            + report.IslandCount.ToString(CultureInfo.InvariantCulture)
            + " linkedIslands="
            + report.LinkedIslands.ToString(CultureInfo.InvariantCulture)
            + " links="
            + report.Links.Count.ToString(CultureInfo.InvariantCulture)
            + " samples="
            + report.Samples.ToString(CultureInfo.InvariantCulture)
            + " rejectedFallLine="
            + report.RejectedFallLine.ToString(CultureInfo.InvariantCulture)
            + " (out="
            + report.RejectedFallLineOut.ToString(CultureInfo.InvariantCulture)
            + " down="
            + report.RejectedFallLineDown.ToString(CultureInfo.InvariantCulture)
            + ") notLower="
            + report.RejectedNotLower.ToString(CultureInfo.InvariantCulture)
            + " noSurface="
            + report.RejectedNoSurface.ToString(CultureInfo.InvariantCulture)
            + " drops[<1.5,<3,<6,<12,>=12]="
            + string.Join(",", Array.ConvertAll(h, static v => v.ToString(CultureInfo.InvariantCulture))));
        for (int i = 0; i < report.RejectedExamples.Count; i++)
            Console.WriteLine("  REJECTED " + report.RejectedExamples[i]);
    }

    /// <summary>
    /// Every spawn and district point of the playfield against the baked result: a point whose island has no drop
    /// link is listed and counted. The pass is mesh-wide, so this is an audit of the content, not what decides links.
    /// </summary>
    static int AuditSpawnCoverage(string gameData, int playfieldId, NavMeshDropLinkReport report)
    {
        var points = new List<RcVec3f>();
        foreach (string relative in new[] { GameDataPaths.PlayfieldSpawnsRelativePath(playfieldId), GameDataPaths.PlayfieldDistrictsRelativePath(playfieldId) })
        {
            string path = Path.Combine(gameData, relative);
            if (!File.Exists(path))
                continue;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            CollectPositions(document.RootElement, points);
        }

        if (points.Count == 0)
            return 0;

        int ground = 0, linked = 0, unlinked = 0, noPolygon = 0;
        var listed = new List<string>();
        for (int i = 0; i < points.Count; i++)
        {
            NavMeshPointStanding standing = report.Classify(points[i]);
            switch (standing.Kind)
            {
                case NavMeshStandingKind.Ground:
                    ground++;
                    break;
                case NavMeshStandingKind.LinkedIsland:
                    linked++;
                    break;
                case NavMeshStandingKind.UnlinkedIsland:
                    unlinked++;
                    if (listed.Count < 40)
                    {
                        listed.Add(
                            "  UNLINKED_SPAWN playfield=" + playfieldId.ToString(CultureInfo.InvariantCulture)
                            + " at=" + points[i].X.ToString("F1", CultureInfo.InvariantCulture)
                            + "," + points[i].Y.ToString("F1", CultureInfo.InvariantCulture)
                            + "," + points[i].Z.ToString("F1", CultureInfo.InvariantCulture)
                            + " islandPolys=" + standing.ComponentPolys.ToString(CultureInfo.InvariantCulture));
                    }

                    break;
                default:
                    noPolygon++;
                    break;
            }
        }

        Console.WriteLine(
            "SPAWNCOVERAGE playfield="
            + playfieldId.ToString(CultureInfo.InvariantCulture)
            + " points="
            + points.Count.ToString(CultureInfo.InvariantCulture)
            + " ground="
            + ground.ToString(CultureInfo.InvariantCulture)
            + " linkedIsland="
            + linked.ToString(CultureInfo.InvariantCulture)
            + " unlinkedIsland="
            + unlinked.ToString(CultureInfo.InvariantCulture)
            + " noPolygon="
            + noPolygon.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < listed.Count; i++)
            Console.WriteLine(listed[i]);
        return unlinked;
    }

    /// <summary>Every "position": [x, y, z] in the spawn or district file, whatever object holds it.</summary>
    static void CollectPositions(JsonElement element, List<RcVec3f> points)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals("position") && property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() == 3)
                {
                    float[] v = new float[3];
                    int n = 0;
                    foreach (JsonElement c in property.Value.EnumerateArray())
                        v[n++] = (float)c.GetDouble();
                    points.Add(new RcVec3f(v[0], v[1], v[2]));
                }
                else
                {
                    CollectPositions(property.Value, points);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement c in element.EnumerateArray())
                CollectPositions(c, points);
        }
    }

    static string ResolveRepoGameData()
    {
        string? dir = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(dir))
        {
            string gameData = Path.Combine(dir, "AORebirth", GameDataPaths.RootFolderName);
            if (File.Exists(Path.Combine(dir, "AGENTS.md")) && Directory.Exists(gameData))
                return Path.GetFullPath(gameData);

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not locate AORebirth/"
            + GameDataPaths.RootFolderName
            + " from "
            + Directory.GetCurrentDirectory()
            + ".");
    }
}

internal sealed class Options
{
    public string GameDataRoot { get; init; } = "";

    public string ConfigPath { get; init; } = "";

    public int? PlayfieldId { get; init; }

    public bool Overwrite { get; init; }

    /// <summary>Fail the run when any spawn or district point stands on an island with no drop link.</summary>
    public bool RequireSpawnCoverage { get; init; }

    /// <summary>Recast tile workers per bake; every logical core unless --threads says otherwise.</summary>
    public int Threads { get; init; } = Environment.ProcessorCount;

    public static Options Parse(string[] args)
    {
        string gameData = "";
        string configPath = "";
        int? playfield = null;
        bool overwrite = false;
        bool requireCoverage = false;
        int threads = Environment.ProcessorCount;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--overwrite")
            {
                overwrite = true;
                continue;
            }

            if (args[i] == "--require-spawn-coverage")
            {
                requireCoverage = true;
                continue;
            }

            if (i + 1 >= args.Length)
                throw new ArgumentException("Incomplete option " + args[i]);

            if (args[i] == "--game-data")
            {
                gameData = Path.GetFullPath(args[++i]);
                continue;
            }

            if (args[i] == "--config")
            {
                configPath = Path.GetFullPath(args[++i]);
                continue;
            }

            if (args[i] == "--playfield")
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0)
                    throw new ArgumentException("Expected a positive --playfield id.");
                playfield = id;
                continue;
            }

            if (args[i] == "--threads")
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads <= 0)
                    throw new ArgumentException("Expected a positive --threads count.");
                continue;
            }

            throw new ArgumentException("Unknown option " + args[i]);
        }

        return new Options
        {
            GameDataRoot = gameData,
            ConfigPath = configPath,
            PlayfieldId = playfield,
            Overwrite = overwrite,
            RequireSpawnCoverage = requireCoverage,
            Threads = threads
        };
    }
}
