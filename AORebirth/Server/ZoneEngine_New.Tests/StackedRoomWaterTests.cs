namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using N3Lite;
using N3Lite.Liquids;
using N3Lite.Surfaces;

using Path = System.IO.Path;

/// <summary>
/// Team request 243: on a slope of Bio MARE (1941) a player was lifted some 25 m, into the room above. The boxes of stacked
/// rooms overlap, the server took the point for the upper room's, and that room's stream pulled the player up to its surface.
/// The client asks whose floor the point is above (<see cref="DungeonRoomFloor"/>). Runs on the runtime GameData
/// (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
public sealed class StackedRoomWaterTests
{
    const int BioMare = 1941;

    static string Data()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, GameDataPaths.PlayfieldRoomsRelativePath(BioMare))))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Playfields).");
        return root!;
    }

    static PlayfieldCollisionSet Collision(string root, int playfield)
    {
        Assert.IsTrue(DungeonCollisionBuilder.TryBuildStatic(root, playfield, out DungeonWorldLayout? layout));
        return layout!.Collision;
    }

    static (float Y, LiquidMedium Medium) Closest(DungeonRoomLiquidSurface surface, float x, float y, float z)
    {
        var medium = new LiquidMedium();
        surface.CalculateClosestPoint(new Vec3(x, y, z), out Vec3 closest, out _, null!, medium);
        return (closest.Y, medium);
    }

    /// <summary>The same rooms and water without the floors: what the server went by before.</summary>
    static DungeonRoomWaterSet WithoutFloors(DungeonRoomWaterSet set) => new(set.Rooms, set.Water, []);

    [DataTestMethod]
    [DataRow(180.44f, 23.01f, 114.35f, DisplayName = "the reported spot")]
    [DataRow(181.5f, 23.01f, 114.5f)]
    [DataRow(181.5f, 23.01f, 115.5f)]
    public void TheSlopeUnderTheStreamIsDry(float x, float y, float z)
    {
        DungeonRoomWaterSet set = Collision(Data(), BioMare).RoomWater!;

        (float lifted, LiquidMedium stream) = Closest(new DungeonRoomLiquidSurface(new FlatSurface(23.00f), WithoutFloors(set)), x, y, z);
        Assert.AreEqual(49.3f, stream.Height, 0.1f, "by the boxes alone the spot is in the stream 26 m above it");
        Assert.IsTrue(lifted > 47f, "and the player is lifted up to it");

        (float closest, LiquidMedium medium) = Closest(new DungeonRoomLiquidSurface(new FlatSurface(23.00f), set), x, y, z);
        Assert.AreEqual(23.00f, closest, 0.001f, "the player stays on the ground");
        Assert.AreEqual(LiquidZones.NoLiquid, medium.Height, "and is not in water");
    }

    /// <summary>
    /// Every dungeon with water, standing on every floor tile of every room: no water of a room overhead reaches down, and
    /// where a room had its own water it still has the same.
    /// </summary>
    [TestMethod]
    public void EveryRoomKeepsItsOwnWaterAndNoOthers()
    {
        string root = Data();
        var wrong = new ConcurrentBag<string>();
        int dungeons = 0, wet = 0;
        // The building-block sets have no door to another room; nobody walks them.
        int[] ids = [.. Directory.EnumerateDirectories(Path.Combine(root, GameDataPaths.PlayfieldsFolderName))
            .Select(Path.GetFileName).Where(name => int.TryParse(name, out _)).Select(name => int.Parse(name!, CultureInfo.InvariantCulture))
            .Where(id => File.Exists(Path.Combine(root, GameDataPaths.PlayfieldRoomsRelativePath(id))) && !DungeonPlayfieldKinds.IsStyleTemplate(root, id)
                && File.Exists(Path.Combine(root, GameDataPaths.PlayfieldsFolderName, id.ToString(CultureInfo.InvariantCulture), "Water.dat")))];
        Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = 6 }, id =>
        {
            if (!DungeonCollisionBuilder.TryBuildStatic(root, id, out DungeonWorldLayout? layout) || layout!.Collision.RoomWater is not { } set)
                return;
            Interlocked.Increment(ref dungeons);
            var ground = new FlatSurface(0f);
            var now = new DungeonRoomLiquidSurface(ground, set);
            var before = new DungeonRoomLiquidSurface(ground, WithoutFloors(set));
            HashSet<int> withWater = [.. set.Water.Select(water => water.Room)];
            foreach (DungeonRoomFloor room in set.Floors)
            {
                DungeonRoomBounds bounds = set.Rooms.Single(b => b.Index == room.Room);
                for (float x = bounds.Min.X + 0.5f; x < bounds.Max.X; x += 1f)
                    for (float z = bounds.Min.Z + 0.5f; z < bounds.Max.Z; z += 1f)
                    {
                        if (!room.TryHeightAt(new System.Numerics.Vector3(x, 0f, z), out float floor))
                            continue;
                        ground.Height = floor;
                        float water = Closest(now, x, floor + 0.05f, z).Medium.Height;
                        string spot = $"{id} room {room.Room} ({x:F1}, {floor:F1}, {z:F1}): water at {water:F1}";
                        // No room's water is this deep: it is the one of the floor above.
                        if (water - floor > 15f)
                            wrong.Add(spot + ", far overhead");
                        float had = Closest(before, x, floor + 0.05f, z).Medium.Height;
                        if (withWater.Contains(room.Room) && had != LiquidZones.NoLiquid && had != water)
                            wrong.Add(spot + $", was {had:F1}");
                        if (water != LiquidZones.NoLiquid)
                            Interlocked.Increment(ref wet);
                    }
            }
        });

        Assert.AreEqual(0, wrong.Count, wrong.Count + ": " + string.Join("; ", wrong.Take(12)));
        Assert.IsTrue(dungeons >= 30 && wet > 10_000, $"{dungeons} dungeons with water, {wet} spots in it");
    }

    /// <summary>Level ground, so only the water decides.</summary>
    sealed class FlatSurface(float height) : ISurface
    {
        internal float Height { get; set; } = height;

        public bool GetLineIntersection(Vec3 start, Vec3 end, out Vec3 hit, out Vec3 normal, bool clipToBounds, object locality)
        {
            hit = end;
            normal = new Vec3(0f, 1f, 0f);
            return false;
        }

        public bool VetoPosition(ref Vec3 position, object locality, Vec3 previous) => false;

        public void CalculateClosestPoint(Vec3 point, out Vec3 closest, out Vec3 normal, object locality)
            => CalculateClosestPoint(point, out closest, out normal, locality, null!);

        public void CalculateClosestPoint(Vec3 point, out Vec3 closest, out Vec3 normal, object locality, LiquidMedium medium)
        {
            closest = new Vec3(point.X, Height, point.Z);
            normal = new Vec3(0f, 1f, 0f);
        }
    }
}
