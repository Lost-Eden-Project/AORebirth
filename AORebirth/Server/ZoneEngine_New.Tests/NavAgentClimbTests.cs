namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    using AORebirth.World.Collision;
    using AORebirth.World.Pathfinding;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using NVector3 = System.Numerics.Vector3;

    /// <summary>
    /// The engine's NavAgent.json climb matches the movement body's step (0.8 m): the navmesh joins a ledge the body
    /// walks up and does not join one it cannot.
    /// </summary>
    [TestClass]
    public sealed class NavAgentClimbTests
    {
        const int PlayfieldId = 900079;

        [TestMethod]
        public void TheEnginesAgentClimbsWhatTheBodySteps()
        {
            NavMeshBuildSettings settings = EngineSettings();

            Assert.AreEqual(0.8f, settings.AgentMaxClimb, 0.001f, "agentMaxClimb is the body's 0.8 m step");
            Assert.AreEqual(60f, settings.AgentMaxSlope, 0.001f, "agentMaxSlope is the body's 60 degree slope limit");
        }

        [TestMethod]
        [DataRow(0.3f, true, DisplayName = "0.3 m kerb")]
        [DataRow(0.7f, true, DisplayName = "0.7 m step")]
        [DataRow(1.0f, false, DisplayName = "1.0 m ledge")]
        public void AStepUpIsRoutedOnlyWhenTheBodyClimbsIt(float step, bool joined)
        {
            NavMeshBuildSettings settings = EngineSettings();
            using NavMeshPathfinder finder = NavMeshPathfinder.FromBytes(
                PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(step), settings)), settings);

            var from = new NVector3(5f, 0f, 10f);
            var to = new NVector3(15f, step, 10f);
            Assert.IsTrue(finder.TrySnap(from, out _), "fixture: the floor is on the mesh");
            Assert.IsTrue(finder.TrySnap(to, out _), "fixture: the platform is on the mesh");

            Assert.AreEqual(joined, finder.TryCanReach(from, to), "floor -> platform " + step + " m up");
        }

        /// <summary>What the engine loads: <c>Config/NavAgent.json</c> beside the process.</summary>
        static NavMeshBuildSettings EngineSettings()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Config", NavMeshBuildSettings.ConfigFileName);
            Assert.IsTrue(File.Exists(path), "the build copies AORebirth/Config/NavAgent.json to " + path);
            return NavMeshBuildSettings.Load(path);
        }

        /// <summary>A 20 x 20 m floor; the east half is a platform <paramref name="step"/> up with a vertical face.</summary>
        static PlayfieldCollisionSet Scene(float step)
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(vertices, triangles, new(0, 0, 0), new(10, 0, 0), new(10, 0, 20), new(0, 0, 20));
            Quad(vertices, triangles, new(10, step, 0), new(20, step, 0), new(20, step, 20), new(10, step, 20));
            Quad(vertices, triangles, new(10, 0, 0), new(10, step, 0), new(10, step, 20), new(10, 0, 20));
            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "step") },
                terrain: null);
        }

        static void Quad(List<NVector3> vertices, List<CollisionTriangle> triangles, NVector3 a, NVector3 b, NVector3 c, NVector3 d)
        {
            int start = vertices.Count;
            vertices.Add(a);
            vertices.Add(b);
            vertices.Add(c);
            vertices.Add(d);
            // Both windings, so the bake sees the face from either side.
            triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
            triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
            triangles.Add(new CollisionTriangle(start, start + 3, start + 1));
            triangles.Add(new CollisionTriangle(start + 1, start + 3, start + 2));
        }
    }
}
