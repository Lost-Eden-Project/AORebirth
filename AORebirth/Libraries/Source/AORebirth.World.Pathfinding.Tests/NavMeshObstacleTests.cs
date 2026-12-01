namespace AORebirth.World.Pathfinding.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    using AORebirth.World.Collision;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Org city raids: the city playfield's navmesh is baked without the houses players plant, so aliens routed straight
    /// through them and stood against the walls. <see cref="NavMeshObstacles"/> rebuilds the tiles under a house from
    /// the playfield's collision plus the house and swaps them into the streamed mesh; routes go around.
    /// </summary>
    [TestClass]
    public sealed class NavMeshObstacleTests
    {
        // The live NavAgent.json agent.
        static readonly NavMeshBuildSettings Live = new()
        {
            CellSize = 0.13f,
            CellHeight = 0.15f,
            AgentRadius = 0.25f,
            AgentHeight = 0.5f,
            AgentMaxClimb = 0.3f,
            AgentMaxSlope = 60f
        };

        const int PlayfieldId = 900078;

        static readonly Vector3 West = new(10f, 0f, 30f);
        static readonly Vector3 East = new(50f, 0f, 30f);
        static readonly Vector3 Inside = new(30f, 0f, 30f);

        /// <summary>A 60x60 floor at y 0: about ten tiles a side at the live tile size.</summary>
        static PlayfieldCollisionSet Floor()
        {
            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(60, 0, 0), new(60, 0, 60), new(0, 0, 60));
            Quad(vertices, triangles, new(0, 0, 60), new(60, 0, 60), new(60, 0, 0), new(0, 0, 0));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "floor") },
                terrain: null);
        }

        /// <summary>The same 60x60 floor as a flat terrain heightfield (one 61x61 chunk, 1 m samples), no meshes.</summary>
        static PlayfieldCollisionSet TerrainFloor()
        {
            var heights = new float[61, 61];
            var terrain = new TerrainHeightfield(1f, 1f, 61, 1, new[] { new TerrainHeightChunk(heights, 0f, 0f) });
            return new PlayfieldCollisionSet(PlayfieldId, Array.Empty<CollisionTriangleMesh>(), terrain);
        }

        /// <summary>A house: a 4 m box with walls, standing on the floor over x0..x1 by z0..z1.</summary>
        static CollisionTriangleMesh House(float x0, float x1, float z0, float z1)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            Box(vertices, triangles, x0, x1, z0, z1, 0f, 4f);
            return new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "house");
        }

        static NavMeshPathfinder Load(PlayfieldCollisionSet collision)
        {
            NavMeshBakeResult baked = NavMeshBaker.Bake(collision, Live);
            return NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(baked), baked.Settings);
        }

        /// <summary>Rebuilds run inline and the swap runs inline: every Set/Remove is complete when it returns.</summary>
        static NavMeshObstacles Synchronous(NavMeshPathfinder finder, PlayfieldCollisionSet collision, List<string>? log = null)
            => new(finder, collision, null, work => work(), action => { action(); return true; }, log != null ? log.Add : null);

        static List<Vector3> Route(NavMeshPathfinder finder, Vector3 from, Vector3 to)
        {
            var waypoints = new List<Vector3>();
            Assert.IsTrue(finder.TryFindPath(from, to, waypoints), "no route " + from + " -> " + to + ": " + finder.LastOutcome);
            return waypoints;
        }

        static bool Straight(List<Vector3> route)
        {
            foreach (Vector3 p in route)
                if (MathF.Abs(p.Z - 30f) > 1f)
                    return false;
            return true;
        }

        static bool Enters(List<Vector3> route, float x0, float x1, float z0, float z1)
        {
            // Every leg of the route, sampled finely, stays out of the footprint.
            Vector3 previous = West;
            foreach (Vector3 p in route)
            {
                for (int s = 0; s <= 20; s++)
                {
                    Vector3 q = Vector3.Lerp(previous, p, s / 20f);
                    if (q.X > x0 && q.X < x1 && q.Z > z0 && q.Z < z1)
                        return true;
                }
                previous = p;
            }
            return false;
        }

        [TestMethod]
        public void House_RoutesAroundAndNeverInside()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            Assert.IsTrue(Straight(Route(finder, West, East)), "the empty floor should route straight");
            Assert.IsTrue(finder.TryCanReach(West, Inside));

            var log = new List<string>();
            using NavMeshObstacles obstacles = Synchronous(finder, floor, log);
            Assert.IsTrue(obstacles.Supported, obstacles.UnsupportedReason);
            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            Assert.AreEqual(0, log.Count, string.Join("; ", log));
            Assert.IsFalse(obstacles.Building);
            Assert.AreEqual(0, obstacles.DirtyTiles);
            Assert.IsTrue(finder.OverriddenTiles > 0, "tiles under the house must be rebuilt");
            Assert.IsTrue(finder.OverriddenTiles <= 36, "only the tiles around the house may be rebuilt, not " + finder.OverriddenTiles);

            List<Vector3> around = Route(finder, West, East);
            Assert.IsFalse(Straight(around), "the route must bend around the house");
            Assert.IsFalse(Enters(around, 24f, 36f, 24f, 36f), "the route must not cross the house");
            Assert.IsFalse(finder.TryCanReach(West, Inside), "nothing walks through the walls into the house");
        }

        [TestMethod]
        public void House_Removed_RestoresTheBakedTiles()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            using NavMeshObstacles obstacles = Synchronous(finder, floor);
            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            Assert.IsFalse(Straight(Route(finder, West, East)));

            Assert.IsTrue(obstacles.Remove(1));
            Assert.AreEqual(0, finder.OverriddenTiles, "with nothing in the way the file's tiles come back");
            Assert.IsTrue(Straight(Route(finder, West, East)));
            Assert.IsTrue(finder.TryCanReach(West, Inside));
            Assert.IsFalse(obstacles.Remove(1), "a second removal has nothing to remove");
        }

        [TestMethod]
        public void House_SurvivesTileEviction()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            using NavMeshObstacles obstacles = Synchronous(finder, floor);
            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            Assert.IsFalse(Straight(Route(finder, West, East)));

            // Every resident tile ages out; the next query loads the tiles again, the rebuilt ones from the override.
            finder.Streamer.Sweep(Environment.TickCount64 + NavMeshTileStreamer.KeepMs + 5_000);
            Assert.AreEqual(0, finder.Residency.LoadedTiles, "the sweep should have released every tile");
            List<Vector3> around = Route(finder, West, East);
            Assert.IsFalse(Straight(around));
            Assert.IsFalse(Enters(around, 24f, 36f, 24f, 36f));
        }

        [TestMethod]
        public void TwoHousesSharingTiles_RemovingOneKeepsTheOther()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            using NavMeshObstacles obstacles = Synchronous(finder, floor);
            Assert.IsTrue(obstacles.Set(1, new[] { House(22f, 30f, 24f, 36f) }));
            Assert.IsTrue(obstacles.Set(2, new[] { House(30f, 38f, 24f, 36f) }));
            Assert.IsFalse(Enters(Route(finder, West, East), 22f, 38f, 24f, 36f));

            Assert.IsTrue(obstacles.Remove(1));
            List<Vector3> around = Route(finder, West, East);
            Assert.IsFalse(Enters(around, 30f, 38f, 24f, 36f), "the second house still stands");
            Assert.IsTrue(finder.TryCanReach(West, new Vector3(26f, 0f, 30f)), "the first house's ground is open again");

            Assert.IsTrue(obstacles.Remove(2));
            Assert.AreEqual(0, finder.OverriddenTiles);
            Assert.IsTrue(Straight(Route(finder, West, East)));
        }

        [TestMethod]
        public void House_OnTerrain_RoutesAround()
        {
            PlayfieldCollisionSet floor = TerrainFloor();
            using NavMeshPathfinder finder = Load(floor);
            Assert.IsTrue(Straight(Route(finder, West, East)));

            using NavMeshObstacles obstacles = Synchronous(finder, floor);
            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            List<Vector3> around = Route(finder, West, East);
            Assert.IsFalse(Straight(around));
            Assert.IsFalse(Enters(around, 24f, 36f, 24f, 36f));
            // The terrain under and beside the house is still there: a point just outside the wall is on the mesh.
            Assert.IsTrue(finder.TryCanReach(West, new Vector3(22f, 0f, 30f)));
        }

        [TestMethod]
        public void ChangesWhileBuilding_AreRebuiltByTheNextJob()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            var jobs = new Queue<Action>();
            var swaps = new Queue<Action>();
            using var obstacles = new NavMeshObstacles(finder, floor, null, jobs.Enqueue, action => { swaps.Enqueue(action); return true; }, null);

            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            Assert.IsTrue(obstacles.Building);
            Assert.AreEqual(1, jobs.Count, "one job in flight");
            // A second house arrives while the first job runs: it waits for the next job rather than starting one.
            Assert.IsTrue(obstacles.Set(2, new[] { House(40f, 46f, 24f, 36f) }));
            Assert.AreEqual(1, jobs.Count);
            Assert.IsTrue(obstacles.DirtyTiles > 0);

            jobs.Dequeue()();
            Assert.AreEqual(1, swaps.Count);
            swaps.Dequeue()();
            Assert.IsTrue(obstacles.Building, "the dirty tiles start the next job");
            Assert.AreEqual(1, jobs.Count);
            jobs.Dequeue()();
            swaps.Dequeue()();
            Assert.IsFalse(obstacles.Building);
            Assert.AreEqual(0, obstacles.DirtyTiles);

            List<Vector3> around = Route(finder, West, East);
            Assert.IsFalse(Enters(around, 24f, 36f, 24f, 36f));
            Assert.IsFalse(Enters(around, 40f, 46f, 24f, 36f));
        }

        [TestMethod]
        public void Disposed_IgnoresLateSwaps()
        {
            PlayfieldCollisionSet floor = Floor();
            using NavMeshPathfinder finder = Load(floor);
            var jobs = new Queue<Action>();
            var swaps = new Queue<Action>();
            var obstacles = new NavMeshObstacles(finder, floor, null, jobs.Enqueue, action => { swaps.Enqueue(action); return true; }, null);
            Assert.IsTrue(obstacles.Set(1, new[] { House(24f, 36f, 24f, 36f) }));
            jobs.Dequeue()();
            obstacles.Dispose();
            swaps.Dequeue()();
            Assert.AreEqual(0, finder.OverriddenTiles, "a playfield that is gone takes no rebuilt tiles");
            Assert.IsFalse(obstacles.Set(2, new[] { House(40f, 46f, 24f, 36f) }));
        }

        static void Box(List<Vector3> vertices, List<CollisionTriangle> triangles, float x0, float x1, float z0, float z1, float y0, float y1)
        {
            // Top (both windings so the bake sees it whichever way Recast wants) and four walls.
            Quad(vertices, triangles, new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(vertices, triangles, new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));
            Quad(vertices, triangles, new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, y0, z0));
            Quad(vertices, triangles, new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));
            Quad(vertices, triangles, new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1), new(x0, y0, z1));
            Quad(vertices, triangles, new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0), new(x0, y0, z0));
        }

        static void Quad(List<Vector3> vertices, List<CollisionTriangle> triangles, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int start = vertices.Count;
            vertices.Add(a);
            vertices.Add(b);
            vertices.Add(c);
            vertices.Add(d);
            triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
            triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
        }
    }
}
