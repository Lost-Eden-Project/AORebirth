namespace AORebirth.World.Pathfinding.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    using AORebirth.World.Collision;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Ledge spawns (4311 CIOG/SNOW, 4310 ATHL, 4542 Shunpike Dryad): an NPC on a navmesh island could never route down
    /// to a player. The bake now adds one-way drop links from every island edge onto lower ground, the island table
    /// treats them as directed edges, and reach floods never cross them.
    /// </summary>
    [TestClass]
    public sealed class NavMeshDropLinkTests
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

        static readonly NavMeshBuildSettings NoLinks = new()
        {
            CellSize = 0.13f,
            CellHeight = 0.15f,
            AgentRadius = 0.25f,
            AgentHeight = 0.5f,
            AgentMaxClimb = 0.3f,
            AgentMaxSlope = 60f,
            DropLinks = new NavMeshDropLinkSettings { Enabled = false }
        };

        const int PlayfieldId = 900077;

        /// <summary>A 40x40 floor at y 0 with a 6x6 plateau of the given height in its middle (x,z 17..23).</summary>
        static PlayfieldCollisionSet PlateauScene(float height, bool roof = false, bool shelf = false)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            // Both windings: Recast keeps only up-facing triangles, and the quad helper's facing depends on vertex order.
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            Box(vertices, triangles, 17f, 23f, 17f, 23f, 0f, height);
            if (shelf)
                Box(vertices, triangles, 23f, 26f, 17f, 23f, 0f, height * 0.5f);
            if (roof)
            {
                // A parapet on the plateau's east edge: a 3 m wall standing on the top at x 23, so the fall line out
                // from that edge is blocked while the other three edges stay open.
                Quad(vertices, triangles, new(23, height, 17), new(23, height + 3f, 17), new(23, height + 3f, 23), new(23, height, 23));
                Quad(vertices, triangles, new(23, height, 23), new(23, height + 3f, 23), new(23, height + 3f, 17), new(23, height, 17));
            }

            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "plateau") },
                terrain: null);
        }

        static NavMeshPathfinder Load(NavMeshBakeResult baked)
            => NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(baked), baked.Settings);

        static Vector3 Top => new(20f, 5f, 20f);

        static Vector3 Floor => new(10f, 0f, 20f);

        [TestMethod]
        public void Bake_PlateauOnFloor_LinksTheIslandDown()
        {
            NavMeshBakeResult baked = NavMeshBaker.Bake(PlateauScene(5f), Live);
            Assert.IsNotNull(baked.DropLinks);
            // Floor, plateau top, and the patch of floor enclosed inside the plateau's walls.
            Assert.IsTrue(baked.DropLinks!.ComponentCount >= 2, "components " + baked.DropLinks.ComponentCount);
            Assert.IsTrue(baked.DropLinks.Links.Count >= 4, "a 6x6 top has four edges to drop from, got " + baked.DropLinks.Links.Count);
            foreach (NavMeshDropLink link in baked.DropLinks.Links)
            {
                Assert.IsTrue(link.Drop > 4f && link.Drop < 6f, "drop " + link.Drop);
                Assert.IsTrue(link.Start.Y > 4f, "start on the top");
                Assert.IsTrue(link.End.Y < 1f, "landing on the floor");
            }

            NavMeshPointStanding top = baked.DropLinks.Classify(new DotRecast.Core.Numerics.RcVec3f(20f, 5.2f, 20f));
            Assert.AreEqual(NavMeshStandingKind.LinkedIsland, top.Kind);
            NavMeshPointStanding floor = baked.DropLinks.Classify(new DotRecast.Core.Numerics.RcVec3f(10f, 0.4f, 20f));
            Assert.AreEqual(NavMeshStandingKind.Ground, floor.Kind);
        }

        [TestMethod]
        public void Load_PlateauMesh_RoutesDownButNeverUp()
        {
            using NavMeshPathfinder finder = Load(NavMeshBaker.Bake(PlateauScene(5f), Live));
            Assert.IsTrue(finder.IslandCheckEnabled, "islands stay pre-checked with links present");
            Assert.IsTrue(finder.DropLinkCount >= 4, "links resolved at load: " + finder.DropLinkCount);
            Assert.AreEqual(0, finder.UnresolvedDropLinks);

            var waypoints = new List<Vector3>();
            Assert.IsTrue(finder.TryFindPath(Top, Floor, waypoints), "top -> floor: " + finder.LastOutcome);
            Assert.AreEqual(1, finder.LastDropHops, "one hop down");
            Assert.IsTrue(waypoints[waypoints.Count - 1].Y < 1f, "route ends on the floor");
            bool descends = false;
            for (int i = 1; i < waypoints.Count; i++)
                descends |= waypoints[i - 1].Y > 4f && waypoints[i].Y < 1f;
            Assert.IsTrue(descends, "a waypoint on the top is followed by one on the floor");

            Assert.IsFalse(finder.TryFindPath(Floor, Top, waypoints), "floor -> top must fail");
            Assert.AreEqual(PathSearchOutcome.Disconnected, finder.LastOutcome, "answered from the island table, no search");
            Assert.IsTrue(finder.TryCanReach(Top, Floor));
            Assert.IsFalse(finder.TryCanReach(Floor, Top));
        }

        [TestMethod]
        public void Reach_LedgeWalkerReachesFloorTarget_FloorWalkerNeverReachesLedgeTarget()
        {
            using NavMeshPathfinder finder = Load(NavMeshBaker.Bake(PlateauScene(5f), Live));

            ReachMap floorTarget = finder.BuildReachMap(Floor, 60f, 4096);
            Assert.AreEqual(ReachMapKind.Flooded, floorTarget.Kind);
            Assert.AreEqual(ReachAnswer.Reachable, finder.Reaches(floorTarget, Top), "a ledge NPC drops to a player on the floor");
            Assert.IsTrue(finder.TryGetWalkDistance(floorTarget, Top, out float meters));
            // Flood cost at the landing plus the drop; the walk across the ledge to the link start is not counted.
            Assert.IsTrue(meters > 5f && meters < 40f, "walk plus drop, got " + meters);

            ReachMap topTarget = finder.BuildReachMap(Top, 60f, 4096);
            Assert.AreEqual(ReachMapKind.Flooded, topTarget.Kind);
            Assert.IsTrue(topTarget.PolyCount < 40, "the flood from the ledge must not run down the links onto the floor: " + topTarget.PolyCount);
            Assert.AreEqual(ReachAnswer.Unreachable, finder.Reaches(topTarget, Floor), "a floor NPC cannot reach a ledge camper");
            Assert.AreEqual(ReachAnswer.Reachable, finder.Reaches(topTarget, new Vector3(18f, 5f, 18f)), "another NPC on the same ledge can");
        }

        [TestMethod]
        public void Wander_PointsOnTheLedgeStayOnTheLedge()
        {
            using NavMeshPathfinder finder = Load(NavMeshBaker.Bake(PlateauScene(5f), Live));
            var random = new Random(7);
            for (int i = 0; i < 50; i++)
            {
                Assert.IsTrue(finder.TryFindRandomPointWithin(Top, 15f, random, out Vector3 point));
                Assert.IsTrue(point.Y > 4f, "wander point left the ledge: " + point);
            }
        }

        [TestMethod]
        public void Bake_WithoutLinks_LedgeStaysDisconnected()
        {
            NavMeshBakeResult baked = NavMeshBaker.Bake(PlateauScene(5f), NoLinks);
            Assert.IsNull(baked.DropLinks);
            using NavMeshPathfinder finder = Load(baked);
            Assert.AreEqual(0, finder.DropLinkCount);
            Assert.IsFalse(finder.TryFindPath(Top, Floor, new List<Vector3>()));
            Assert.AreEqual(PathSearchOutcome.Disconnected, finder.LastOutcome);
        }

        [TestMethod]
        public void Bake_RoofOverTheDrop_RejectsTheBlockedEdge()
        {
            NavMeshBakeResult baked = NavMeshBaker.Bake(PlateauScene(5f, roof: true), Live);
            Assert.IsNotNull(baked.DropLinks);
            // The parapet stands on the east edge (x 23): no link may drop east; the other three edges still drop.
            bool anyEast = false;
            bool anyOther = false;
            foreach (NavMeshDropLink link in baked.DropLinks!.Links)
            {
                if (link.End.X > 23f && link.End.X < 27f && link.End.Z > 17f && link.End.Z < 23f)
                    anyEast = true;
                else
                    anyOther = true;
            }

            Assert.IsFalse(anyEast, "a drop through the parapet must be rejected by the fall line");
            Assert.IsTrue(anyOther, "the open edges still drop");
        }

        [TestMethod]
        public void Bake_PlateauAboveMaxDrop_StaysUnlinked()
        {
            var tight = new NavMeshBuildSettings
            {
                CellSize = 0.13f,
                CellHeight = 0.15f,
                AgentRadius = 0.25f,
                AgentHeight = 0.5f,
                AgentMaxClimb = 0.3f,
                AgentMaxSlope = 60f,
                DropLinks = new NavMeshDropLinkSettings { MaxDropMeters = 3f }
            };
            NavMeshBakeResult baked = NavMeshBaker.Bake(PlateauScene(5f), tight);
            Assert.AreEqual(0, baked.DropLinks!.Links.Count);
            Assert.AreEqual(NavMeshStandingKind.UnlinkedIsland, baked.DropLinks.Classify(new DotRecast.Core.Numerics.RcVec3f(20f, 5.2f, 20f)).Kind);
        }

        [TestMethod]
        public void Load_PlateauWithShelf_DescendsAsALadder()
        {
            // Top at 8 m, a shelf at 4 m east of it, floor at 0: the top links to the shelf (shorter), the shelf to the floor.
            using NavMeshPathfinder finder = Load(NavMeshBaker.Bake(PlateauScene(8f, shelf: true), Live));
            var top = new Vector3(20f, 8f, 20f);
            var waypoints = new List<Vector3>();
            Assert.IsTrue(finder.TryFindPath(top, Floor, waypoints), "top -> floor: " + finder.LastOutcome);
            Assert.IsTrue(finder.LastDropHops >= 1, "hops " + finder.LastDropHops);

            ReachMap floorTarget = finder.BuildReachMap(Floor, 60f, 4096);
            Assert.AreEqual(ReachAnswer.Reachable, finder.Reaches(floorTarget, top));
            Assert.AreEqual(ReachAnswer.Reachable, finder.Reaches(floorTarget, new Vector3(24.5f, 4f, 20f)), "shelf walker");
            ReachMap topTarget = finder.BuildReachMap(top, 60f, 4096);
            Assert.AreEqual(ReachAnswer.Unreachable, finder.Reaches(topTarget, Floor));
            Assert.AreEqual(ReachAnswer.Unreachable, finder.Reaches(topTarget, new Vector3(24.5f, 4f, 20f)), "the shelf cannot climb to the top");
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
