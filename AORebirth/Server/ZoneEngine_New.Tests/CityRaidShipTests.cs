namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>
/// City raid ships (Missions.json cityRaidShip, style 382): builds the ship a won raid opens the way CityRaidShipService
/// does (DungeonLayoutGenerator, the collision layout, QuestDungeonPlayfield.AddDistrictSpawns) against the runtime
/// GameData (AO_REBIRTH_GAMEDATA_PATH), and checks the boss room's director program against the built geometry.
/// </summary>
[TestClass]
public sealed class CityRaidShipTests
{
    const int PlayfieldId = 0x0FF00382;
    const int Seeds = 10;
    const string BossRoom = "AI_bossroom";

    /// <summary>One quality in each layout band (1-99: one floor and the boss floor; 100-300: two and the boss floor).</summary>
    static readonly (int Quality, int Floors)[] Qualities = [(20, 2), (150, 3), (220, 3)];

    static readonly Lazy<GameDataStore?> Runtime = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "Missions", "Missions.json")))
            return null;
        return new GameDataStore(new Logger(), null, root);
    });

    [TestMethod]
    public void EveryShipEndsInTheBossRoomOnItsLastFloor()
    {
        GameDataStore data = Data();
        foreach ((int quality, int floors) in Qualities)
        {
            for (int seed = 1; seed <= Seeds; seed++)
            {
                (DungeonLayout layout, DungeonWorldLayout dungeon) = Ship(data, quality, seed);
                string at = "QL " + quality + " seed " + seed;
                Assert.AreEqual(floors - 1, layout.FloorTransitions.Count, at + ": lifts");
                int[] bosses = dungeon.Placements.Where(p => p.Template.Name == BossRoom).Select(p => p.Index).ToArray();
                Assert.AreEqual(1, bosses.Length, at + ": boss rooms");
                Assert.AreEqual(bosses[0], layout.FloorTransitions[^1].To.RoomIndex, at + ": the last lift does not land in the boss room");
                Assert.IsTrue(dungeon.Placements[bosses[0]].Placed.Y > dungeon.Placements.Where(p => p.Index != bosses[0]).Max(p => p.Placed.Y) - 1f,
                    at + ": the boss room is not on the top floor");
            }
        }
    }

    [TestMethod]
    public void TheCorridorsHoldEnsignsAndTheBossRoomNone()
    {
        GameDataStore data = Data();
        int ensigns = 0;
        foreach ((int quality, _) in Qualities)
        {
            for (int seed = 1; seed <= Seeds; seed++)
            {
                (DungeonLayout layout, DungeonWorldLayout dungeon) = Ship(data, quality, seed);
                Assert.IsTrue(layout.Population.Excludes(BossRoom));
                HashSet<(int Room, int Point)> used = Populate(data, layout, dungeon, quality);
                Assert.IsTrue(used.Count > 0, "QL " + quality + " seed " + seed + " placed no ensigns.");
                int boss = dungeon.Placements.First(p => p.Template.Name == BossRoom).Index;
                Assert.IsFalse(used.Any(u => u.Room == boss), "QL " + quality + " seed " + seed + ": the boss room got corridor ensigns.");
                ensigns += used.Count;
            }
        }
        Assert.IsTrue(ensigns > 0);
    }

    /// <summary>
    /// The officers' death items (stock AI2_FP_1_001 .. AI2_BG_1_001, and the Technician's 15.9_New_Ship_Boss_001): for
    /// each officer, the next officer's offset from where it was spawned, then every other spawn offset of its item
    /// variants (the ensign waves). The ladder starts with the Fighter Pilot at the director's spot.
    /// </summary>
    static readonly (float X, float Z, float[] Others)[] Ladder =
    [
        (9, -15, [7, -17, 7, -13, 7, -15]),
        (-19, 0, [-17, 2, -16, 0, -17, -2]),
        (19, 9, [17, 7, 17, 11, 16, 9, 0, 0, 19, 0, 10, -15]),
        (-19, 0, [-19, 0, 0, 0, -17, -2, -16, 0, -17, 2, -4, 1, -8, 2, -12, 1, -16, 0]),
        (19, 11, [0, 11, 5, 11, 10, 11, 14, 11]),
        (-19, 0, [0, 0, -14, 0, -5, 0, -10, 0, -19, 2, -19, -2, -17, 0, -16, 0]),
        (19, 10, [17, 8, 17, 12, 19, 8, 19, 12, 0, 0]),
        (-19, 0, [0, 0, -17, -2, -17, 2, -19, -2, -19, 2, 0, -30, 0, -21, 0, -10, -19, -30, -19, -21, -19, -10]),
        (10, 27, []),
    ];

    /// <summary>Every spawn of the death-item ladder and the Recruitment Director, in the director's frame.</summary>
    static List<System.Numerics.Vector3> LadderOffsets()
    {
        var found = new List<System.Numerics.Vector3> { new(0, 0, 40) };
        float x = 0, z = 0;
        foreach ((float stepX, float stepZ, float[] others) in Ladder)
        {
            for (int i = 0; i < others.Length; i += 2)
                found.Add(new System.Numerics.Vector3(x + others[i], 0, z + others[i + 1]));
            x += stepX;
            z += stepZ;
            found.Add(new System.Numerics.Vector3(x, 0, z));
        }
        return found;
    }

    /// <summary>
    /// The director stands at the population's room point, turned with the room as SpawnRoomNpcs turns it; every spawn
    /// of its program and of the officers' death items (offsets in its frame, as the runner and the room-frame item
    /// spawns turn them) lands on the boss room's floor.
    /// </summary>
    [TestMethod]
    public void EveryBossRoomSpawnStandsOnTheBossRoomFloor()
    {
        GameDataStore data = Data();
        DungeonRoomNpc director = Ship(data, 220, 1).Layout.Population.RoomNpcs!.Single(n => n.Room == BossRoom);
        Assert.AreEqual("RSDR", director.Hash);
        Assert.IsTrue(director.ServerOnly);
        List<System.Numerics.Vector3> offsets = ScriptOffsets(data, "RaidShip_Director.json");
        Assert.IsTrue(offsets.Count > 40, "The director program names " + offsets.Count + " offsets.");
        offsets = offsets.Concat(LadderOffsets()).Distinct().ToList();
        // The Fleet Admiral stands 42 m ahead of the director, as in both ladder captures.
        Assert.IsTrue(offsets.Contains(new System.Numerics.Vector3(0, 0, 42)));

        var facings = new HashSet<int>();
        foreach ((int quality, _) in Qualities)
        {
            for (int seed = 1; seed <= Seeds; seed++)
            {
                (DungeonLayout layout, DungeonWorldLayout dungeon) = Ship(data, quality, seed);
                DungeonRoomPlacement boss = dungeon.Placements.First(p => p.Template.Name == BossRoom);
                int turns = (boss.Facing - boss.Template.TemplateFacing) & 3;
                facings.Add(turns);
                System.Numerics.Vector3 stand = boss.TransformTemplatePoint(new System.Numerics.Vector3(director.Position![0], director.Position[1], director.Position[2]));
                var rotation = DungeonLayout.YawHeading((director.Heading + turns * 90f) * MathF.PI / 180f);
                DungeonRoomBounds bounds = dungeon.Rooms.First(r => r.Index == boss.Index);
                foreach (System.Numerics.Vector3 offset in offsets.Prepend(System.Numerics.Vector3.Zero))
                {
                    var turned = (AORebirth.Core.Vector.Vector3)rotation.RotateVector3(new AORebirth.Core.Vector.Vector3(offset.X, offset.Y, offset.Z));
                    var at = new System.Numerics.Vector3(stand.X + turned.xf, stand.Y + turned.yf, stand.Z + turned.zf);
                    string where = "QL " + quality + " seed " + seed + " offset " + offset + " at " + at;
                    Assert.IsTrue(FloorBelow(dungeon.Collision, at, out float floor), where + ": no floor below");
                    Assert.IsTrue(at.Y - floor is > -0.5f and < 1.5f, where + ": floor " + floor);
                    Assert.IsTrue(bounds.Contains(new System.Numerics.Vector3(at.X, floor + 0.5f, at.Z)), where + ": outside the boss room");
                }
            }
        }
        Assert.IsTrue(facings.Count > 0);
    }

    [TestMethod]
    public void EveryShipNpcHasALevelFromOneToThreeHundred()
    {
        GameDataStore data = Data();
        string[] hashes = ["RSDR", "RSEN", "RSCC", "MDKN", "HOGU", "ALRE", "REDC", "FG4S", "ARBBRL", "ARZXBU",
            // The officers' death items' spawns: families resolve to a random child that has the level's band.
            "A_LE", "A_CA", "A_LI", "AILU", "I_CA", "AI_C", "A_CO", "AIGN", "A_AM", "DVVH", "LRQV", "ZKFS", "OBXM", "VQXW"];
        foreach (string hash in hashes)
            foreach (int level in new[] { 1, 10, 20, 25, 30, 50, 90, 130, 195, 220, 273, 300 })
                Assert.IsTrue(data.TryResolveMobTemplate(hash, level, out _), hash + " at " + level);
    }

    /// <summary>Every SpawnNpc / SpawnWorldItem Offset of a program.</summary>
    static List<System.Numerics.Vector3> ScriptOffsets(GameDataStore data, string file)
    {
        var found = new List<System.Numerics.Vector3>();
        JsonNode root = JsonNode.Parse(File.ReadAllText(Path.Combine(data.RootPath, "NpcScripts", file)))!;
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach ((string key, JsonNode? value) in obj)
                    {
                        if ((key == "SpawnNpc" || key == "SpawnWorldItem") && value?["Offset"] is JsonArray offset)
                            found.Add(new System.Numerics.Vector3((float)offset[0]!, (float)offset[1]!, (float)offset[2]!));
                        Walk(value);
                    }
                    break;
                case JsonArray array:
                    foreach (JsonNode? item in array)
                        Walk(item);
                    break;
            }
        }
        Walk(root);
        return found.Distinct().ToList();
    }

    /// <summary>The highest collision surface under <paramref name="at"/> within 3 m above it and 4 m below.</summary>
    static bool FloorBelow(PlayfieldCollisionSet collision, System.Numerics.Vector3 at, out float floor)
    {
        floor = float.NegativeInfinity;
        float top = at.Y + 3f, bottom = at.Y - 4f;
        foreach (CollisionTriangleMesh mesh in collision.SurfaceMeshes)
        {
            foreach (CollisionTriangle triangle in mesh.Triangles)
            {
                System.Numerics.Vector3 a = mesh.Vertices[triangle.A], b = mesh.Vertices[triangle.B], c = mesh.Vertices[triangle.C];
                if (!HeightAt(a, b, c, at.X, at.Z, out float y) || y > top || y < bottom)
                    continue;
                floor = Math.Max(floor, y);
            }
        }
        return !float.IsNegativeInfinity(floor);
    }

    static bool HeightAt(System.Numerics.Vector3 a, System.Numerics.Vector3 b, System.Numerics.Vector3 c, float x, float z, out float y)
    {
        y = 0;
        float d = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
        if (MathF.Abs(d) < 1e-6f)
            return false;
        float u = ((b.Z - c.Z) * (x - c.X) + (c.X - b.X) * (z - c.Z)) / d;
        float v = ((c.Z - a.Z) * (x - c.X) + (a.X - c.X) * (z - c.Z)) / d;
        float w = 1 - u - v;
        if (u < -1e-4f || v < -1e-4f || w < -1e-4f)
            return false;
        y = u * a.Y + v * b.Y + w * c.Y;
        return true;
    }

    static (DungeonLayout Layout, DungeonWorldLayout Dungeon) Ship(GameDataStore data, int quality, int seed)
    {
        var generator = new DungeonLayoutGenerator(data, new Logger());
        Assert.IsTrue(generator.IsAvailable, "The dungeon generator is unavailable: " + string.Join(" | ", Problems.TakeLast(5)));
        MissionDefinition ship = generator.Mission("cityRaidShip") ?? throw new AssertFailedException("Missions.json has no cityRaidShip mission.");
        ResolvedDungeon resolved = generator.Resolve(ship.Dungeon, quality, out string? problem)
            ?? throw new AssertFailedException("cityRaidShip does not resolve at QL " + quality + ": " + problem);
        var parameters = new QuestDungeonParameters
        {
            Seed = seed, Quality = quality, Mission = "cityRaidShip", EntranceType = (int)IdentityType.Door, EntranceInstance = 0x7F000001
        };
        Assert.IsTrue(generator.ConfigureNewDungeon(parameters, resolved, tokenReward: false, playerSide: 0, out string? configure), configure);
        Assert.IsTrue(generator.TryGenerate(parameters, out DungeonLayout layout), "QL " + quality + " seed " + seed + " did not generate.");
        return (layout, DungeonCollisionBuilder.BuildLayout(data.RootPath, layout.Generator));
    }

    /// <summary>Runs the dungeon's own population spawn (AddDistrictSpawns) and returns the district points it used.</summary>
    static HashSet<(int Room, int Point)> Populate(GameDataStore data, DungeonLayout layout, DungeonWorldLayout dungeon, int quality)
    {
        var logger = new Logger();
        var playfield = (QuestDungeonPlayfield)RuntimeHelpers.GetUninitializedObject(typeof(QuestDungeonPlayfield));
        var locality = new PlayfieldLocality(PlayfieldId, null);
        locality.ApplyDungeonRooms(dungeon);
        var spawns = new HashSpawnSystem(playfield, Blank<SpawnService>(), data, logger);
        Set(typeof(HashSpawnSystem), spawns, "_grid", locality.Grid);
        ServiceProvider services = new ServiceCollection().AddSingleton(spawns).BuildServiceProvider();

        Set(typeof(Playfield), playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
        Set(typeof(Playfield), playfield, "_serviceProvider", services);
        Set(typeof(Playfield), playfield, "_gameData", data);
        Set(typeof(Playfield), playfield, "_logger", logger);
        Set(typeof(Playfield), playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
        Set(typeof(Playfield), playfield, "_lifecycleSync", new System.Threading.Lock());
        Set(typeof(AcgDungeonPlayfield), playfield, "<Layout>k__BackingField", layout);
        Set(typeof(AcgDungeonPlayfield), playfield, "<Quality>k__BackingField", quality);
        Set(typeof(QuestDungeonPlayfield), playfield, "<QuestId>k__BackingField", "GSHIP");
        Set(typeof(QuestDungeonPlayfield), playfield, "_usedPoints", new HashSet<(int Room, int Point)>());

        typeof(QuestDungeonPlayfield).GetMethod("AddDistrictSpawns", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(playfield, [dungeon]);
        return (HashSet<(int Room, int Point)>)typeof(QuestDungeonPlayfield)
            .GetField("_usedPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(playfield)!;
    }

    static GameDataStore Data()
    {
        if (Runtime.Value is not { } data || !Directory.Exists(Path.Combine(data.RootPath, "Dungeons")))
        {
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Missions.json, Dungeons).");
            throw new InvalidOperationException();
        }
        return data;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(Type type, object target, string field, object value)
        => (type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(type.Name, field)).SetValue(target, value);

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => Problems.Enqueue(message);
        public void Error(string message) => Problems.Enqueue(message);
        public void Error(Exception exception, string message) => Problems.Enqueue(message + ": " + exception.Message);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    /// <summary>Warnings and errors the engine logged, for the assert messages.</summary>
    static readonly ConcurrentQueue<string> Problems = new();
}
