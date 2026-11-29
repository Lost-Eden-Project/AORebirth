namespace AORebirth.World.Collision.Tests
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Text.Json;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using N3Lite;

    /// <summary>
    /// An org city house's collision: the template blob decoded as the client decodes it, and the meshes put into (and
    /// taken back out of) a playfield's surface while the house stands.
    /// </summary>
    [TestClass]
    public sealed class HouseCollisionTests
    {
        const int HeadquartersTemplate = 6946817;

        [TestMethod]
        public void EveryExportedHouseCollisionDecodesToItsTreeMarker()
        {
            JsonElement[] templates = ExportedTemplates();
            int decoded = 0;
            foreach (JsonElement template in templates)
            {
                if (!template.TryGetProperty("Collision", out JsonElement hex) || string.IsNullOrEmpty(hex.GetString()))
                    continue;
                int id = template.GetProperty("Id").GetInt32();
                Assert.IsTrue(HouseCollisionBlob.TryDecode(Convert.FromHexString(hex.GetString()!), out var meshes, out string? error),
                    "template " + id + ": " + error);
                // A zero mesh count ends the blob (a 1x1 decoration's three bytes); the client stops there too.
                foreach (CollisionTriangleMesh mesh in meshes)
                    foreach (CollisionTriangle triangle in mesh.Triangles)
                        Assert.IsTrue(triangle.A < mesh.Vertices.Length && triangle.B < mesh.Vertices.Length && triangle.C < mesh.Vertices.Length,
                            "template " + id + " has a triangle off its vertices");
                decoded++;
            }

            Assert.IsTrue(decoded > 0, "HouseTemplates.json carries no collision; re-run RDBDataExtractor");
        }

        [TestMethod]
        public void TheHeadquartersCollisionHasAFloorAtItsDoor()
        {
            JsonElement hq = ExportedTemplates().SingleOrDefault(t => t.GetProperty("Id").GetInt32() == HeadquartersTemplate);
            JsonElement hex = default;
            if (hq.ValueKind == JsonValueKind.Undefined || !hq.TryGetProperty("Collision", out hex))
                Assert.Inconclusive("The runtime HouseTemplates.json has no headquarters collision.");
            JsonElement door = hq.GetProperty("Doors")[0];
            float doorX = door.GetProperty("X").GetSingle(), doorY = door.GetProperty("Y").GetSingle(), doorZ = door.GetProperty("Z").GetSingle();

            PlayfieldSurface surface = FlatTerrain(groundY: 0f, sizeMetres: 160f);
            Assert.IsTrue(surface.SetOverlay(1, HouseCollisionBlob.Decode(Convert.FromHexString(hex.GetString()!))));

            // The door's turn is 0: the exit lands 2.5 m along +z, on the stairs at the door's height.
            Assert.IsTrue(surface.Root.GetLineIntersection(new Vec3(doorX, doorY + 0.5f, doorZ + 2.5f), new Vec3(doorX, doorY - 2.5f, doorZ + 2.5f),
                out Vec3 hit, out Vec3 normal, false, null), "no floor in front of the headquarters door");
            Assert.AreEqual(doorY, hit.Y, 0.5f, "the landing in front of the door is level with it");
            Assert.IsTrue(normal.Y > 0.5f, "the floor faces up");
        }

        [TestMethod]
        public void AnOverlayIsAFloorUntilItIsRemovedAndKeepsTheStaticGeometryInItsCells()
        {
            // A static platform at 3 m in the first cell, terrain at 0 m.
            var platform = Quad(0f, 0f, 10f, 3f);
            var heights = new float[11, 11];
            var terrain = new TerrainHeightfield(4f, 1f, 11, 1, new[] { new TerrainHeightChunk(heights, 0f, 0f) });
            PlayfieldSurface surface = PlayfieldSurfaceFactory.Build(new PlayfieldCollisionSet(1, new[] { platform }, terrain))!;

            Assert.AreEqual(0f, DownHit(surface, 25f, 25f, 20f), 0.001f, "nothing there yet: the ray finds the terrain");
            Assert.IsTrue(surface.SetOverlay(42, new[] { Quad(20f, 20f, 15f, 7f) }));
            Assert.AreEqual(7f, DownHit(surface, 25f, 25f, 20f), 0.001f, "the house floor stops the ray");
            Assert.AreEqual(3f, DownHit(surface, 5f, 5f, 20f), 0.001f, "the static platform in a touched cell is still there");

            // Set again under the same key: replaced, not doubled.
            Assert.IsTrue(surface.SetOverlay(42, new[] { Quad(20f, 20f, 15f, 9f) }));
            Assert.AreEqual(9f, DownHit(surface, 25f, 25f, 20f), 0.001f);
            Assert.AreEqual(1, surface.OverlayCount);

            Assert.IsTrue(surface.RemoveOverlay(42));
            Assert.AreEqual(0f, DownHit(surface, 25f, 25f, 20f), 0.001f, "the house gone, the ground is the floor again");
            Assert.AreEqual(3f, DownHit(surface, 5f, 5f, 20f), 0.001f);
            Assert.IsFalse(surface.RemoveOverlay(42));
        }

        [TestMethod]
        public void ATerrainOnlyPlayfieldGetsACellGridForAnOverlay()
        {
            PlayfieldSurface surface = FlatTerrain(groundY: 0f, sizeMetres: 80f);
            Assert.IsNull(surface.Cells);
            Assert.IsTrue(surface.SetOverlay(1, new[] { Quad(10f, 10f, 20f, 5f) }));
            Assert.IsNotNull(surface.Cells);
            Assert.AreEqual(5f, DownHit(surface, 15f, 15f, 20f), 0.001f);
            surface.RemoveOverlay(1);
            Assert.AreEqual(0f, DownHit(surface, 15f, 15f, 20f), 0.001f);
        }

        static float DownHit(PlayfieldSurface surface, float x, float z, float fromY)
        {
            Assert.IsTrue(surface.Root.GetLineIntersection(new Vec3(x, fromY, z), new Vec3(x, -50f, z), out Vec3 hit, out _, false, null),
                "nothing under (" + x + ", " + z + ")");
            return hit.Y;
        }

        /// <summary>An upward-facing square floor.</summary>
        static CollisionTriangleMesh Quad(float x, float z, float size, float y)
            => new(
                new[] { new Vector3(x, y, z), new Vector3(x + size, y, z), new Vector3(x, y, z + size), new Vector3(x + size, y, z + size) },
                new[] { new CollisionTriangle(0, 2, 1), new CollisionTriangle(1, 2, 3) });

        static PlayfieldSurface FlatTerrain(float groundY, float sizeMetres)
        {
            int samples = (int)(sizeMetres / 4f) + 1;
            var heights = new float[samples, samples];
            for (int x = 0; x < samples; x++)
                for (int z = 0; z < samples; z++)
                    heights[x, z] = groundY;
            var terrain = new TerrainHeightfield(4f, 1f, samples, 1, new[] { new TerrainHeightChunk(heights, 0f, 0f) });
            return PlayfieldSurfaceFactory.Build(new PlayfieldCollisionSet(1, Array.Empty<CollisionTriangleMesh>(), terrain))!;
        }

        static JsonElement[] ExportedTemplates()
        {
            string path = System.IO.Path.Combine(GameDataPaths.ResolveRuntimeRoot(), GameDataPaths.HouseTemplatesFileName);
            if (!File.Exists(path))
                Assert.Inconclusive("No HouseTemplates.json in the runtime GameData (" + path + ").");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.GetProperty("Templates").EnumerateArray().Select(t => t.Clone()).ToArray();
        }
    }
}
