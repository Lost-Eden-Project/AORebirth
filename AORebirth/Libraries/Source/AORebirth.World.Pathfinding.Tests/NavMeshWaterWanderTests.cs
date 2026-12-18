namespace AORebirth.World.Pathfinding.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    using AORebirth.Core.GameData;
    using AORebirth.World.Collision;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Wandering NPCs stay out of lakes and rivers (team request 149, player bug #627). A stroll point was any navmesh
    /// point within the wander radius, and ground under a Water.dat surface (<see cref="NavMeshAreas.Water"/>) counted as
    /// much as dry ground, so district NPCs whose radius reached a lake kept walking onto its bed. A home on dry ground
    /// now strolls on dry ground only; a home in the water (a water creature) still strolls there. Chases and other
    /// path searches still go through water, priced by its cost.
    /// </summary>
    [TestClass]
    public sealed class NavMeshWaterWanderTests
    {
        const int PlayfieldId = 900149;
        const float LakeEdgeX = 20f;
        const float Radius = 25f;

        static readonly NavMeshBuildSettings Live = new()
        {
            CellSize = 0.13f,
            CellHeight = 0.15f,
            AgentRadius = 0.25f,
            AgentHeight = 0.5f,
            AgentMaxClimb = 0.3f,
            AgentMaxSlope = 60f
        };

        static NavMeshPathfinder? s_finder;

        /// <summary>A 40x40 floor at y 0; the half with x under 20 is a lake bed under a water surface at y 1.</summary>
        static NavMeshPathfinder Lakeside()
        {
            if (s_finder != null)
                return s_finder;

            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            var collision = new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "lakeside") },
                terrain: null);
            var lake = new PlayfieldWaterEntry(-1, 0,
                [0f, 1f, 0f, LakeEdgeX, 1f, 0f, LakeEdgeX, 1f, 40f, 0f, 1f, 40f],
                [0, 1, 2, 0, 2, 3, 0, 2, 1, 0, 3, 2]);
            NavMeshBakeResult baked = NavMeshBaker.Bake(collision, Live, [lake]);
            return s_finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(baked), baked.Settings);
        }

        [TestMethod]
        public void AHomeOnTheShoreNeverStrollsOntoTheLakeBed()
        {
            NavMeshPathfinder finder = Lakeside();
            var random = new Random(149);
            var home = new Vector3(30f, 0f, 20f);

            for (int i = 0; i < 500; i++)
            {
                Assert.IsTrue(finder.TryFindRandomPointWithin(home, Radius, random, out Vector3 point), "the shore has room to stroll");
                Assert.IsTrue(point.X >= LakeEdgeX - 0.5f, "a stroll point on the lake bed: " + point);
                Assert.IsTrue(Vector2.Distance(new(point.X, point.Z), new(home.X, home.Z)) <= Radius + 0.5f);
            }
        }

        [TestMethod]
        public void AWaterCreaturesHomeStillStrollsInTheWater()
        {
            NavMeshPathfinder finder = Lakeside();
            var random = new Random(150);
            var home = new Vector3(8f, 0f, 20f);

            int inWater = 0;
            for (int i = 0; i < 200; i++)
            {
                Assert.IsTrue(finder.TryFindRandomPointWithin(home, Radius, random, out Vector3 point));
                if (point.X < LakeEdgeX - 0.5f)
                    inWater++;
            }

            Assert.IsTrue(inWater > 100, "a home in the lake keeps most of its strolls in the lake: " + inWater);
        }

        [TestMethod]
        public void AChaseStillPathsIntoTheWater()
        {
            NavMeshPathfinder finder = Lakeside();

            Assert.IsTrue(finder.IsDestinationOnMesh(new Vector3(5f, 0f, 20f)), "the lake bed is still on the mesh for a chase");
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
