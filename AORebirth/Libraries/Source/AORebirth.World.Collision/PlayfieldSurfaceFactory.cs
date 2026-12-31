namespace AORebirth.World.Collision
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    using AORebirth.Core.GameData;

    using N3Lite;
    using N3Lite.Liquids;
    using N3Lite.Surfaces;

    /// <summary>
    /// A playfield's client-style collision world: the terrain as an <c>n3TilemapSurface_t</c> with a
    /// <c>CellSurface_t</c> of static meshes hung off it, or the cell surface alone when there is no
    /// terrain (dungeons, indoor playfields).
    ///
    /// <para>
    /// The meshes and the grid over them hold native memory that belongs to this object: <see cref="Dispose"/> gives
    /// it back when the playfield goes. A query still running on another thread finishes on it first, and a later one
    /// finds no static geometry.
    /// </para>
    /// </summary>
    public sealed class PlayfieldSurface : IDisposable
    {
        /// <summary>Keeps a dispose from another thread out of an overlay change on the playfield's tick.</summary>
        readonly object _changeSync = new();
        bool _disposed;
        readonly float _cellSize;
        readonly float _extentX;
        readonly float _extentZ;
        Vec3[]?[]? _staticCells;
        ISurface?[]? _cellSurfaces;
        readonly Dictionary<long, Dictionary<int, Vec3[]>> _overlays = new();

        internal PlayfieldSurface(
            ISurface root,
            TilemapSurface? terrain,
            CellSurface? cells,
            int triangles,
            int populatedCells,
            int outsideTriangles,
            float cellSize = 0f,
            float extentX = 0f,
            float extentZ = 0f,
            Vec3[]?[]? staticCells = null,
            ISurface?[]? cellSurfaces = null)
        {
            Root = root;
            Terrain = terrain;
            Cells = cells;
            TriangleCount = triangles;
            PopulatedCellCount = populatedCells;
            OutsideTriangleCount = outsideTriangles;
            _cellSize = cellSize;
            _extentX = extentX;
            _extentZ = extentZ;
            _staticCells = staticCells;
            _cellSurfaces = cellSurfaces;
        }

        /// <summary>The surface every vehicle collides against.</summary>
        public ISurface Root { get; }

        public TilemapSurface? Terrain { get; }

        public CellSurface? Cells { get; private set; }

        /// <summary>Overlays in place (<see cref="SetOverlay"/>).</summary>
        public int OverlayCount => _overlays.Count;

        /// <summary>
        /// Puts world-space meshes into the collision under <paramref name="key"/>, replacing what that key held: geometry
        /// the playfield's files do not have, such as an org city house. Each cell the meshes touch is rebuilt as one
        /// surface of its static triangles and every overlay's, because a cell's closest-point query asks only its first
        /// surface. A playfield with terrain and no static meshes gets its cell grid here. False when nothing could be
        /// placed (no grid to place into, or every triangle outside it). Not thread-safe: call it where the surface is
        /// read, on the playfield's tick.
        /// </summary>
        public bool SetOverlay(long key, IReadOnlyList<CollisionTriangleMesh> meshes)
        {
            ArgumentNullException.ThrowIfNull(meshes);
            lock (_changeSync)
                return !_disposed && PlaceOverlay(key, meshes);
        }

        bool PlaceOverlay(long key, IReadOnlyList<CollisionTriangleMesh> meshes)
        {
            if (!EnsureCells())
                return false;

            CellSurface cells = Cells!;
            var perCell = new Dictionary<int, List<Vec3>>();
            float worldX = cells.CellsX * _cellSize;
            float worldZ = cells.CellsZ * _cellSize;
            for (int m = 0; m < meshes.Count; m++)
            {
                Vector3[] vertices = meshes[m].Vertices;
                CollisionTriangle[] triangles = meshes[m].Triangles;
                for (int t = 0; t < triangles.Length; t++)
                {
                    CollisionTriangle tri = triangles[t];
                    if (!PlayfieldSurfaceFactory.TryCellRange(cells, vertices, tri, _cellSize, worldX, worldZ,
                            out int x0, out int x1, out int z0, out int z1, out _))
                        continue;

                    Vector3 a = vertices[tri.A], b = vertices[tri.B], c = vertices[tri.C];
                    for (int cz = z0; cz <= z1; cz++)
                    {
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            int cell = (cz * cells.CellsX) + cx;
                            if (!perCell.TryGetValue(cell, out List<Vec3>? list))
                                perCell[cell] = list = new List<Vec3>();
                            list.Add(new Vec3(a.X, a.Y, a.Z));
                            list.Add(new Vec3(b.X, b.Y, b.Z));
                            list.Add(new Vec3(c.X, c.Y, c.Z));
                        }
                    }
                }
            }

            var touched = new HashSet<int>(perCell.Keys);
            if (_overlays.Remove(key, out Dictionary<int, Vec3[]>? previous))
                touched.UnionWith(previous.Keys);
            if (perCell.Count > 0)
            {
                var placed = new Dictionary<int, Vec3[]>(perCell.Count);
                foreach (KeyValuePair<int, List<Vec3>> pair in perCell)
                    placed[pair.Key] = pair.Value.ToArray();
                _overlays[key] = placed;
            }

            foreach (int cell in touched)
                RebuildCell(cell);
            return perCell.Count > 0;
        }

        /// <summary>Takes <paramref name="key"/>'s meshes back out of the collision; false when it held none.</summary>
        public bool RemoveOverlay(long key)
        {
            lock (_changeSync)
            {
                if (_disposed || !_overlays.Remove(key, out Dictionary<int, Vec3[]>? previous))
                    return false;
                foreach (int cell in previous.Keys)
                    RebuildCell(cell);
                return true;
            }
        }

        /// <summary>Releases the collision's native memory; see the class. Safe to call twice.</summary>
        public void Dispose()
        {
            lock (_changeSync)
            {
                if (_disposed)
                    return;
                _disposed = true;

                // The grid first: its table holds every mesh until the queries walking it are done.
                Cells?.Dispose();
                PlayfieldSurfaceFactory.DisposeAll(_cellSurfaces);
                _cellSurfaces = null;
                _staticCells = null;
                _overlays.Clear();
            }
        }

        bool EnsureCells()
        {
            if (Cells != null)
            {
                _cellSurfaces ??= new ISurface?[Cells.CellCount];
                _staticCells ??= new Vec3[]?[Cells.CellCount];
                return true;
            }

            // Only a terrain without static meshes or water has no grid; a playfield with neither has no surface at all.
            if (Terrain == null || _cellSize <= 0f || _extentX <= 0f || _extentZ <= 0f)
                return false;
            int cellsX = Math.Max(1, (int)MathF.Ceiling(_extentX / _cellSize));
            int cellsZ = Math.Max(1, (int)MathF.Ceiling(_extentZ / _cellSize));
            var cells = new CellSurface(cellsX, cellsZ, cellsX * _cellSize, cellsZ * _cellSize);
            Cells = cells;
            Terrain.Child = cells;
            _cellSurfaces = new ISurface?[cells.CellCount];
            _staticCells = new Vec3[]?[cells.CellCount];
            return true;
        }

        void RebuildCell(int cell)
        {
            CellSurface cells = Cells!;
            Vec3[]? fixedPart = _staticCells![cell];
            int count = fixedPart?.Length ?? 0;
            foreach (Dictionary<int, Vec3[]> overlay in _overlays.Values)
                if (overlay.TryGetValue(cell, out Vec3[]? part))
                    count += part.Length;

            ISurface? next = null;
            if (count > 0)
            {
                var vertices = new Vec3[count];
                int at = 0;
                if (fixedPart != null)
                {
                    Array.Copy(fixedPart, vertices, fixedPart.Length);
                    at = fixedPart.Length;
                }

                foreach (Dictionary<int, Vec3[]> overlay in _overlays.Values)
                {
                    if (!overlay.TryGetValue(cell, out Vec3[]? part))
                        continue;
                    Array.Copy(part, 0, vertices, at, part.Length);
                    at += part.Length;
                }

                var indices = new int[count];
                for (int i = 0; i < indices.Length; i++)
                    indices[i] = i;
                next = new TriangleMeshSurface(vertices, indices);
            }

            ISurface? current = _cellSurfaces![cell];
            if (current != null)
                cells.RemoveSurfaceForCell(cell, current);
            if (next != null)
                cells.SetSurfaceForCell(cell, next);
            _cellSurfaces[cell] = next;
            (current as IDisposable)?.Dispose();
        }

        /// <summary>Static triangles placed into cells, counting a triangle once per cell it touches.</summary>
        public int TriangleCount { get; }

        public int PopulatedCellCount { get; }

        /// <summary>Triangles lying wholly outside the cell grid, which no query can reach.</summary>
        public int OutsideTriangleCount { get; }
    }

    /// <summary>Builds a <see cref="PlayfieldSurface"/> from engine-agnostic collision data.</summary>
    public static class PlayfieldSurfaceFactory
    {
        /// <summary>
        /// Builds the surface for <paramref name="collision"/>, or null when it has no geometry at all.
        /// This stands in for Lost-Eden's Unity-bound <c>PlayfieldTileSurface</c>: the terrain comes from
        /// <see cref="TerrainHeightfield"/> and every cell is filled up front, because the server does
        /// not stream cells by locality.
        /// </summary>
        public static PlayfieldSurface? Build(PlayfieldCollisionSet? collision)
        {
            if (collision == null || !collision.HasCollision)
                return null;

            TilemapSurface? terrain = null;
            TerrainTileHeightSource? terrainTiles = null;
            float cellSize = DefaultCellSize;
            float extentX = 0f;
            float extentZ = 0f;
            if (collision.Terrain != null && TerrainTileHeightSource.TryCreate(collision.Terrain, out TerrainTileHeightSource? tiles))
            {
                terrain = new TilemapSurface(tiles!);
                terrainTiles = tiles;
                cellSize = CellSurface.TilesPerCell * tiles!.TileSize;
                extentX = tiles.Width * tiles.TileSize;
                extentZ = tiles.Height * tiles.TileSize;
            }

            IReadOnlyList<CollisionTriangleMesh> meshes = collision.SurfaceMeshes;
            for (int m = 0; m < meshes.Count; m++)
            {
                foreach (Vector3 v in meshes[m].Vertices)
                {
                    extentX = MathF.Max(extentX, v.X);
                    extentZ = MathF.Max(extentZ, v.Z);
                }
            }

            CellSurface? cells = null;
            int triangles = 0;
            int populated = 0;
            int outside = 0;
            Vec3[]?[]? staticCells = null;
            ISurface?[]? cellSurfaces = null;
            if (meshes.Count > 0 && extentX > 0f && extentZ > 0f)
            {
                // Square cells: GridSpace walks both axes with one cell size.
                int cellsX = Math.Max(1, (int)MathF.Ceiling(extentX / cellSize));
                int cellsZ = Math.Max(1, (int)MathF.Ceiling(extentZ / cellSize));
                cells = new CellSurface(cellsX, cellsZ, cellsX * cellSize, cellsZ * cellSize);
                FillCells(cells, meshes, cellSize, out triangles, out populated, out outside, out staticCells, out cellSurfaces);
            }

            try
            {
                return Assemble(collision, terrain, terrainTiles, cells, cellSize, extentX, extentZ,
                    triangles, populated, outside, staticCells, cellSurfaces);
            }
            catch
            {
                cells?.Dispose();
                DisposeAll(cellSurfaces);
                throw;
            }
        }

        static PlayfieldSurface? Assemble(
            PlayfieldCollisionSet collision,
            TilemapSurface? terrain,
            TerrainTileHeightSource? terrainTiles,
            CellSurface? cells,
            float cellSize,
            float extentX,
            float extentZ,
            int triangles,
            int populated,
            int outside,
            Vec3[]?[]? staticCells,
            ISurface?[]? cellSurfaces)
        {
            if (terrain != null)
            {
                // The liquid query files water by the tilemap's cells (TilemapSurface.ApplyLiquid), so a playfield with
                // water but no static geometry still gets an (empty) cell grid over its terrain.
                if (cells == null && collision.Water.Count > 0 && extentX > 0f && extentZ > 0f)
                {
                    int cellsX = Math.Max(1, (int)MathF.Ceiling(extentX / cellSize));
                    int cellsZ = Math.Max(1, (int)MathF.Ceiling(extentZ / cellSize));
                    cells = new CellSurface(cellsX, cellsZ, cellsX * cellSize, cellsZ * cellSize);
                }

                terrain.Child = cells;
                terrain.Liquid = BuildLiquid(collision.Water, terrain, cells, terrainTiles!);
                return new PlayfieldSurface(terrain, terrain, cells, triangles, populated, outside,
                    cellSize, extentX, extentZ, staticCells, cellSurfaces);
            }

            if (cells == null)
                return null;

            // Indoors each room carries its own water (the client's DungeonRoomSurface asks the point's room).
            ISurface root = collision.RoomWater != null
                ? new DungeonRoomLiquidSurface(cells, collision.RoomWater)
                : cells;
            return new PlayfieldSurface(root, null, cells, triangles, populated, outside,
                cellSize, extentX, extentZ, staticCells, cellSurfaces);
        }

        internal static void DisposeAll(ISurface?[]? surfaces)
        {
            if (surfaces == null)
                return;
            foreach (ISurface? surface in surfaces)
                (surface as IDisposable)?.Dispose();
        }

        /// <summary>
        /// The playfield's liquid, built as the client builds it (LostEden.Core <c>PlayfieldLiquid.Build</c>, Gamecode
        /// 100b84b9): the global water meshes read into triangles, each cut into collision triangles, every one filed
        /// with the zones a one-zone sweep over it touches, then the playfield's height worked out. The zones are the
        /// tilemap's cells, the same ids <see cref="TilemapSurface"/> asks by. Null without water or cells.
        /// </summary>
        static LiquidZones? BuildLiquid(
            IReadOnlyList<PlayfieldWaterEntry> water,
            TilemapSurface terrain,
            CellSurface? cells,
            TerrainTileHeightSource tiles)
        {
            if (water.Count == 0 || cells == null)
                return null;

            var meshes = new List<LiquidBuilder.Mesh>(water.Count);
            for (int i = 0; i < water.Count; i++)
            {
                PlayfieldWaterEntry entry = water[i];
                float[] floats = entry.Vertices ?? Array.Empty<float>();
                var vertices = new List<Vec3>(floats.Length / 3);
                for (int v = 0; v + 2 < floats.Length; v += 3)
                    vertices.Add(new Vec3(floats[v], floats[v + 1], floats[v + 2]));

                short[] triangles = entry.Triangles ?? Array.Empty<short>();
                var indices = new List<int>(triangles.Length);
                for (int t = 0; t < triangles.Length; t++)
                    indices.Add((ushort)triangles[t]);

                meshes.Add(new LiquidBuilder.Mesh(entry.Flags, vertices, indices));
            }

            var liquidTriangles = new List<LiquidTriangle>();
            foreach (LiquidBuilder.MeshTriangle triangle in LiquidBuilder.ReadMeshes(meshes))
                LiquidBuilder.Create(triangle, liquidTriangles);

            var liquid = new LiquidZones(p => cells.GetCellIdFromPos(p), terrain);
            liquid.AddWater(liquidTriangles, tiles.TileSize, tiles.Width, tiles.Height, CellSurface.TilesPerCell);
            liquid.CalculateWaterHeightMax();
            return liquid;
        }

        /// <summary>Cell size for playfields without a tilemap: stock's 10 tiles at the common scale 4.</summary>
        public const float DefaultCellSize = 40f;

        /// <summary>
        /// Duplicates each triangle into every cell its XZ bounds touch, as stock records are, and
        /// builds one <see cref="TriangleMeshSurface"/> per populated cell. One surface per cell matters:
        /// <see cref="CellSurface.CalculateClosestPoint"/> only asks the first surface in a cell.
        /// </summary>
        static void FillCells(
            CellSurface cells,
            IReadOnlyList<CollisionTriangleMesh> meshes,
            float cellSize,
            out int triangles,
            out int populated,
            out int outside,
            out Vec3[]?[] perCell,
            out ISurface?[] surfaces)
        {
            triangles = 0;
            populated = 0;
            outside = 0;
            float worldX = cells.CellsX * cellSize;
            float worldZ = cells.CellsZ * cellSize;

            // Two passes: count each cell's triangles, then fill exact-size vertex arrays. Growing a list per cell
            // and copying it out allocated several times the final data on every playfield build, and those bursts
            // (hundreds of MB) were what stalled the tick threads with GC pauses.
            var counts = new int[cells.CellCount];
            for (int m = 0; m < meshes.Count; m++)
            {
                Vector3[] vertices = meshes[m].Vertices;
                CollisionTriangle[] tris = meshes[m].Triangles;
                for (int t = 0; t < tris.Length; t++)
                {
                    if (!TryCellRange(cells, vertices, tris[t], cellSize, worldX, worldZ, out int x0, out int x1, out int z0, out int z1, out bool isOutside))
                    {
                        if (isOutside)
                            outside++;
                        continue;
                    }

                    for (int cz = z0; cz <= z1; cz++)
                        for (int cx = x0; cx <= x1; cx++)
                            counts[(cz * cells.CellsX) + cx]++;
                }
            }

            perCell = new Vec3[]?[cells.CellCount];
            surfaces = new ISurface?[cells.CellCount];
            var cursor = new int[cells.CellCount];
            for (int cell = 0; cell < counts.Length; cell++)
            {
                if (counts[cell] > 0)
                    perCell[cell] = new Vec3[counts[cell] * 3];
            }

            for (int m = 0; m < meshes.Count; m++)
            {
                Vector3[] vertices = meshes[m].Vertices;
                CollisionTriangle[] tris = meshes[m].Triangles;
                for (int t = 0; t < tris.Length; t++)
                {
                    CollisionTriangle tri = tris[t];
                    if (!TryCellRange(cells, vertices, tri, cellSize, worldX, worldZ, out int x0, out int x1, out int z0, out int z1, out _))
                        continue;

                    Vector3 a = vertices[tri.A];
                    Vector3 b = vertices[tri.B];
                    Vector3 c = vertices[tri.C];
                    for (int cz = z0; cz <= z1; cz++)
                    {
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            int cell = (cz * cells.CellsX) + cx;
                            Vec3[] verts = perCell[cell]!;
                            int at = cursor[cell];
                            verts[at] = new Vec3(a.X, a.Y, a.Z);
                            verts[at + 1] = new Vec3(b.X, b.Y, b.Z);
                            verts[at + 2] = new Vec3(c.X, c.Y, c.Z);
                            cursor[cell] = at + 3;
                            triangles++;
                        }
                    }
                }
            }

            try
            {
                for (int cell = 0; cell < perCell.Length; cell++)
                {
                    Vec3[]? verts = perCell[cell];
                    if (verts == null)
                        continue;

                    var indices = new int[verts.Length];
                    for (int i = 0; i < indices.Length; i++)
                        indices[i] = i;

                    var surface = new TriangleMeshSurface(verts, indices);
                    surfaces[cell] = surface;
                    cells.SetSurfaceForCell(cell, surface);
                    populated++;
                }
            }
            catch
            {
                DisposeAll(surfaces);
                throw;
            }
        }

        /// <summary>
        /// The cell range a triangle's XZ bounds touch. False for a triangle with an index outside its mesh (ignored)
        /// or one entirely outside the grid (<paramref name="isOutside"/>).
        /// </summary>
        internal static bool TryCellRange(
            CellSurface cells,
            Vector3[] vertices,
            CollisionTriangle tri,
            float cellSize,
            float worldX,
            float worldZ,
            out int x0,
            out int x1,
            out int z0,
            out int z1,
            out bool isOutside)
        {
            x0 = x1 = z0 = z1 = 0;
            isOutside = false;
            if ((uint)tri.A >= (uint)vertices.Length
                || (uint)tri.B >= (uint)vertices.Length
                || (uint)tri.C >= (uint)vertices.Length)
                return false;

            Vector3 a = vertices[tri.A];
            Vector3 b = vertices[tri.B];
            Vector3 c = vertices[tri.C];
            float minX = MathF.Min(a.X, MathF.Min(b.X, c.X));
            float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
            float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
            float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
            if (maxX < 0f || maxZ < 0f || minX > worldX || minZ > worldZ)
            {
                isOutside = true;
                return false;
            }

            x0 = Math.Clamp((int)MathF.Floor(minX / cellSize), 0, cells.CellsX - 1);
            x1 = Math.Clamp((int)MathF.Floor(maxX / cellSize), 0, cells.CellsX - 1);
            z0 = Math.Clamp((int)MathF.Floor(minZ / cellSize), 0, cells.CellsZ - 1);
            z1 = Math.Clamp((int)MathF.Floor(maxZ / cellSize), 0, cells.CellsZ - 1);
            return true;
        }
    }

    /// <summary>
    /// <see cref="ITileHeightSource"/> over a normalized <see cref="TerrainHeightfield"/>. Chunks
    /// share their edge samples, so global sample <c>x</c> lives in chunk <c>x / step</c> at
    /// <c>x % step</c>, with the far edge read from the last chunk's final sample.
    /// </summary>
    public sealed class TerrainTileHeightSource : ITileHeightSource
    {
        readonly float[,]?[,] _chunks;
        readonly int _stepX;
        readonly int _stepZ;
        readonly int _gridX;
        readonly int _gridZ;
        readonly float _heightScale;

        TerrainTileHeightSource(float[,]?[,] chunks, int stepX, int stepZ, float tileSize, float heightScale)
        {
            _chunks = chunks;
            _stepX = stepX;
            _stepZ = stepZ;
            _gridX = chunks.GetLength(0);
            _gridZ = chunks.GetLength(1);
            _heightScale = heightScale;
            TileSize = tileSize;
            Width = _gridX * stepX;
            Height = _gridZ * stepZ;
        }

        public int Width { get; }

        public int Height { get; }

        public float TileSize { get; }

        public static bool TryCreate(TerrainHeightfield terrain, out TerrainTileHeightSource? source)
        {
            ArgumentNullException.ThrowIfNull(terrain);
            source = null;
            if (terrain.Chunks.Count == 0)
                return false;

            float tileSize = terrain.TileSize > 0f ? terrain.TileSize : 1f;
            float heightScale = terrain.HeightScale > 0f ? terrain.HeightScale : 1f;
            float[,] first = terrain.Chunks[0].Heights;
            int stepX = first.GetLength(0) - 1;
            int stepZ = first.GetLength(1) - 1;
            if (stepX < 1 || stepZ < 1)
                return false;

            int gridX = 0;
            int gridZ = 0;
            var placed = new List<(int X, int Z, float[,] Heights)>(terrain.Chunks.Count);
            foreach (TerrainHeightChunk chunk in terrain.Chunks)
            {
                int gx = (int)MathF.Round(chunk.OriginX / (stepX * tileSize));
                int gz = (int)MathF.Round(chunk.OriginZ / (stepZ * tileSize));
                if (gx < 0 || gz < 0)
                    continue;

                placed.Add((gx, gz, chunk.Heights));
                gridX = Math.Max(gridX, gx + 1);
                gridZ = Math.Max(gridZ, gz + 1);
            }

            if (placed.Count == 0)
                return false;

            var chunks = new float[,]?[gridX, gridZ];
            foreach ((int x, int z, float[,] heights) in placed)
                chunks[x, z] = heights;

            source = new TerrainTileHeightSource(chunks, stepX, stepZ, tileSize, heightScale);
            return true;
        }

        public float SampleHeight(int x, int z)
        {
            if (x < 0 || z < 0)
                return 0f;

            int cx = Math.Min(x / _stepX, _gridX - 1);
            int cz = Math.Min(z / _stepZ, _gridZ - 1);
            int lx = x - (cx * _stepX);
            int lz = z - (cz * _stepZ);
            float[,]? heights = _chunks[cx, cz];
            if (heights == null || lx >= heights.GetLength(0) || lz >= heights.GetLength(1))
                return 0f;

            return heights[lx, lz] * _heightScale;
        }
    }
}
