namespace AORebirth.World.Collision
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    /// <summary>
    /// Tessellates a <see cref="TerrainHeightfield"/> into world-space triangles.
    /// Winding is origin → +z → +x so (+Z)×(+X)=+Y. Matches the vehicle's upward-facing floors.
    /// </summary>
    public static class TerrainHeightfieldMesher
    {
        public static CollisionTriangleMesh? TryBuild(TerrainHeightfield terrain)
        {
            ArgumentNullException.ThrowIfNull(terrain);
            if (terrain.Chunks.Count == 0)
                return null;

            float tileSize = terrain.TileSize > 0 ? terrain.TileSize : 1f;
            float heightScale = terrain.HeightScale > 0 ? terrain.HeightScale : 1f;

            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            for (int i = 0; i < terrain.Chunks.Count; i++)
                AppendChunk(terrain.Chunks[i], tileSize, heightScale, vertices, triangles);

            if (triangles.Count == 0)
                return null;

            return new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "terrain");
        }

        /// <summary>
        /// Only the terrain quads whose XZ footprint touches the box: the same triangles <see cref="TryBuild(TerrainHeightfield)"/>
        /// makes for that region, for a navmesh tile rebuilt at runtime without meshing the whole playfield.
        /// </summary>
        public static CollisionTriangleMesh? TryBuild(TerrainHeightfield terrain, float minX, float minZ, float maxX, float maxZ)
        {
            ArgumentNullException.ThrowIfNull(terrain);
            if (terrain.Chunks.Count == 0 || maxX < minX || maxZ < minZ)
                return null;

            float tileSize = terrain.TileSize > 0 ? terrain.TileSize : 1f;
            float heightScale = terrain.HeightScale > 0 ? terrain.HeightScale : 1f;

            var vertices = new List<Vector3>();
            var triangles = new List<CollisionTriangle>();
            for (int i = 0; i < terrain.Chunks.Count; i++)
            {
                TerrainHeightChunk chunk = terrain.Chunks[i];
                float[,] heights = chunk.Heights;
                int sizeX = heights.GetLength(0);
                int sizeZ = heights.GetLength(1);
                if (sizeX < 2 || sizeZ < 2)
                    continue;
                if (chunk.OriginX > maxX || chunk.OriginZ > maxZ
                    || chunk.OriginX + ((sizeX - 1) * tileSize) < minX
                    || chunk.OriginZ + ((sizeZ - 1) * tileSize) < minZ)
                    continue;

                // The quad columns and rows the box touches, clamped to the chunk.
                int x0 = Math.Clamp((int)MathF.Floor((minX - chunk.OriginX) / tileSize), 0, sizeX - 2);
                int x1 = Math.Clamp((int)MathF.Floor((maxX - chunk.OriginX) / tileSize), 0, sizeX - 2);
                int z0 = Math.Clamp((int)MathF.Floor((minZ - chunk.OriginZ) / tileSize), 0, sizeZ - 2);
                int z1 = Math.Clamp((int)MathF.Floor((maxZ - chunk.OriginZ) / tileSize), 0, sizeZ - 2);

                int vertexBase = vertices.Count;
                int rowLength = x1 - x0 + 2;
                for (int z = z0; z <= z1 + 1; z++)
                {
                    for (int x = x0; x <= x1 + 1; x++)
                    {
                        vertices.Add(new Vector3(
                            chunk.OriginX + (x * tileSize),
                            heights[x, z] * heightScale,
                            chunk.OriginZ + (z * tileSize)));
                    }
                }

                for (int z = z0; z <= z1; z++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        int i00 = vertexBase + ((z - z0) * rowLength) + (x - x0);
                        int i10 = i00 + 1;
                        int i01 = i00 + rowLength;
                        int i11 = i01 + 1;
                        triangles.Add(new CollisionTriangle(i00, i01, i10));
                        triangles.Add(new CollisionTriangle(i10, i01, i11));
                    }
                }
            }

            if (triangles.Count == 0)
                return null;

            return new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "terrain");
        }

        static void AppendChunk(
            TerrainHeightChunk chunk,
            float tileSize,
            float heightScale,
            List<Vector3> vertices,
            List<CollisionTriangle> triangles)
        {
            float[,] heights = chunk.Heights;
            int sizeX = heights.GetLength(0);
            int sizeZ = heights.GetLength(1);
            if (sizeX < 2 || sizeZ < 2)
                return;

            int vertexBase = vertices.Count;
            for (int z = 0; z < sizeZ; z++)
            {
                for (int x = 0; x < sizeX; x++)
                {
                    vertices.Add(new Vector3(
                        chunk.OriginX + (x * tileSize),
                        heights[x, z] * heightScale,
                        chunk.OriginZ + (z * tileSize)));
                }
            }

            for (int z = 0; z < sizeZ - 1; z++)
            {
                for (int x = 0; x < sizeX - 1; x++)
                {
                    int i00 = vertexBase + (z * sizeX) + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + sizeX;
                    int i11 = i01 + 1;
                    triangles.Add(new CollisionTriangle(i00, i01, i10));
                    triangles.Add(new CollisionTriangle(i10, i01, i11));
                }
            }
        }
    }
}
