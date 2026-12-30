namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;

using LostEden.Protocol.Netcode;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Playfield;

using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Shops, houses, the player market and the like have a ground floor on the server (team request 241). None of their doors
/// leads to another room, as in the building-block sets of the generated dungeons, and the server took them for one of those
/// and left their floor tiles out: 138 places, where a client whose position the server decides hung in the air. Runs on the
/// runtime GameData (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
public sealed class IndoorFloorTests
{
    const int PlayerMarket = 10001;
    const int AlienMindRoom = 6127;
    const float MarketFloor = 2.012f;
    const float GalleryHeight = 13.22f;

    static readonly Lazy<string?> Root = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        return !string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, GameDataPaths.PlayfieldRoomsRelativePath(PlayerMarket)))
            ? root
            : null;
    });

    static string Data()
    {
        if (Root.Value is { } root)
            return root;
        Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Playfields).");
        return string.Empty;
    }

    /// <summary>The place's collision as the server builds it (ACGPlayfield.Build).</summary>
    static PlayfieldCollisionSet ServerCollision(string root, int playfieldId)
        => DungeonPlayfieldBinder.WithDungeonCollision(playfieldId,
            new PlayfieldGeometryData { Collision = PlayfieldCollisionLoader.Load(root, playfieldId) },
            DungeonPlayfieldBinder.TryBuild(root, playfieldId, generator: null, new StubLogger())).Collision!;

    /// <summary>The place as the client has it: the model and the floor tiles, whatever the server makes of it.</summary>
    static PlayfieldCollisionSet ClientCollision(string root, int playfieldId)
    {
        Assert.IsTrue(DungeonCollisionBuilder.TryBuildStatic(root, playfieldId, out DungeonWorldLayout? layout));
        return layout!.Collision;
    }

    static List<CollisionTriangleMesh> FloorMeshes(PlayfieldCollisionSet collision)
        => collision.SurfaceMeshes.Where(mesh => mesh.Source?.StartsWith("ground-room", StringComparison.Ordinal) == true).ToList();

    [TestMethod]
    [DataRow(30.0, DisplayName = "a good connection")]
    [DataRow(110.0, DisplayName = "overseas")]
    public void AFallFromTheMarketsGalleryEndsOnItsFloor(double delay)
    {
        string root = Data();
        using var net = new MovementNetWorld(collision: ServerCollision(root, PlayerMarket), clientCollision: ClientCollision(root, PlayerMarket));
        // Beside the gallery over the open middle, where the character of the report hung.
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 54.11f, 65.14f, y: GalleryHeight),
            new MovementNetWorld.Network { DelayMs = delay });
        net.Run(0.5);
        client.Keys = new MoveAxes(1);
        net.Run(0.3);
        client.Keys = default;
        net.Run(6);

        Assert.AreEqual(MarketFloor, client.Of.Position.y, 0.05, "the server's body is on the market's floor");
        Assert.AreEqual(MarketFloor, client.Body.Position.Y, 0.05, "and so is the client's");
        Assert.IsTrue(client.Apart < 0.001, "the client is " + client.Apart + " m from the server");
        Assert.AreEqual(0.0, client.WorstCorrection, "nobody is pulled back up");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
        Assert.IsFalse(net.Log.Warnings.Any(line => line.Contains("No collision geometry", StringComparison.Ordinal)),
            string.Join("\n", net.Log.Warnings));
    }

    /// <summary>
    /// Every place of the GameData whose doors lead to no other room: the ray the void probe casts from over the middle of
    /// each floor tile finds ground, and never below the tile.
    /// </summary>
    [TestMethod]
    public void EveryFloorTileOfEveryPlaceWithoutLinkedRoomsHasGround()
    {
        string root = Data();
        var holes = new System.Collections.Concurrent.ConcurrentBag<string>();
        int places = 0, checkedTiles = 0;
        Parallel.ForEach(PlayfieldIds(root), new ParallelOptions { MaxDegreeOfParallelism = 6 }, id =>
        {
            // The building-block sets are no places: nobody walks them, and some of their rooms lie outside the grid.
            if (id is 320 or 322 or 324 or 331 or 362 or 382 or 386
                || !DungeonPlayfieldKinds.IsStyleTemplate(root, id)
                || !DungeonCollisionBuilder.TryBuildStatic(root, id, out DungeonWorldLayout? layout))
                return;
            List<CollisionTriangleMesh> floors = FloorMeshes(layout!.Collision);
            if (floors.Count == 0)
                return;

            System.Threading.Interlocked.Increment(ref places);
            PlayfieldSurface? surface = PlayfieldSurfaceFactory.Build(ServerCollision(root, id));
            int missing = 0, tiles = 0;
            foreach (CollisionTriangleMesh floor in floors)
            {
                for (int v = 0; v + 3 < floor.Vertices.Length; v += 4)
                {
                    NVector3 middle = (floor.Vertices[v] + floor.Vertices[v + 1] + floor.Vertices[v + 2] + floor.Vertices[v + 3]) / 4f;
                    float lowest = MathF.Min(MathF.Min(floor.Vertices[v].Y, floor.Vertices[v + 1].Y), MathF.Min(floor.Vertices[v + 2].Y, floor.Vertices[v + 3].Y));
                    tiles++;
                    if (surface == null
                        || !surface.Root.GetLineIntersection(
                            new N3Lite.Vec3(middle.X + 0.13f, middle.Y + MovementConfig.VoidProbeLift, middle.Z + 0.07f),
                            new N3Lite.Vec3(middle.X + 0.13f, middle.Y - MovementConfig.VoidProbeDepth, middle.Z + 0.07f),
                            out N3Lite.Vec3 hit, out _, false, null)
                        || hit.Y < lowest - 0.05f)
                        missing++;
                }
            }

            System.Threading.Interlocked.Add(ref checkedTiles, tiles);
            if (missing > 0)
                holes.Add(id + ": " + missing + " of " + tiles);
        });

        Assert.IsTrue(places > 100, "looked at " + places + " places");
        Assert.AreEqual(0, holes.Count, holes.Count + " places have floor tiles with no ground under them (" + checkedTiles + " tiles): "
            + string.Join("; ", holes.Order(StringComparer.Ordinal).Take(20)));
    }

    /// <summary>The floor comes on top of the model the loader already has, once each.</summary>
    [TestMethod]
    [DataRow(PlayerMarket)]
    [DataRow(1190)]
    [DataRow(4356)]
    [DataRow(4833)]
    public void ThePlacesModelIsInItsCollisionOnce(int playfieldId)
    {
        string root = Data();
        PlayfieldCollisionSet collision = ServerCollision(root, playfieldId);
        int model = PlayfieldCollisionLoader.Load(root, playfieldId).SurfaceMeshes.Sum(mesh => mesh.Triangles.Length);
        int floor = FloorMeshes(collision).Sum(mesh => mesh.Triangles.Length);
        Assert.IsTrue(floor > 0, "it has a floor");
        Assert.AreEqual(model + floor, collision.SurfaceMeshes.Sum(mesh => mesh.Triangles.Length));
    }

    /// <summary>
    /// The two rooms of the Alien Mind Room meet, but no door says so. Laid over the locality cells they would be two
    /// places: whoever stood in one would not be on the screen of anybody in the other.
    /// </summary>
    [TestMethod]
    public void PlayersInRoomsNoDoorLinksStillSeeEachOther()
    {
        string root = Data();
        Assert.IsTrue(DungeonCollisionBuilder.TryBuildStatic(root, AlienMindRoom, out DungeonWorldLayout? rooms));
        Assert.AreEqual(2, rooms!.Rooms.Count);
        NVector3 first = (rooms.Rooms[0].Min + rooms.Rooms[0].Max) / 2f, second = (rooms.Rooms[1].Min + rooms.Rooms[1].Max) / 2f;

        using var net = new MovementNetWorld(collision: ServerCollision(root, AlienMindRoom));
        if (DungeonPlayfieldBinder.TryBuild(root, AlienMindRoom, generator: null, new StubLogger()) is { } layout)
            net.Locality.ApplyDungeonRooms(layout);
        Player one = net.AddPlayer(100, first.X, first.Z, y: first.Y);
        Player other = net.AddPlayer(101, second.X, second.Z, y: second.Y);
        net.Connect(one);
        net.Connect(other);
        net.Run(1);

        Assert.IsTrue(net.Locality.IsVisibleTo(other, one), "the one in the first room sees the other");
        Assert.IsTrue(net.Locality.IsVisibleTo(one, other), "and is seen");
    }

    static IEnumerable<int> PlayfieldIds(string root)
        => Directory.GetDirectories(Path.Combine(root, GameDataPaths.PlayfieldsFolderName))
            .Select(path => int.TryParse(Path.GetFileName(path), out int id) ? id : 0).Where(id => id > 0);
}
