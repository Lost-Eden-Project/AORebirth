namespace AORebirth.World.Pathfinding
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Numerics;

    using AORebirth.World.Collision;

    using DotRecast.Core.Numerics;
    using DotRecast.Detour;

    using AORebirth.Core.GameData;

    /// <summary>
    /// Geometry that arrived after the playfield's mesh was baked and that walkers must route around: an org city's
    /// houses, placed and removed while the playfield runs. Each obstacle is keyed as its surface overlay is, and the
    /// tiles under it (border included) are rebuilt from the playfield's own collision plus every obstacle touching
    /// them, then swapped into the streamed mesh as overrides (<see cref="NavMeshTileStreamer.SetOverride"/>); a tile
    /// no obstacle touches any more gets the baked file's tile back.
    /// <para>
    /// <see cref="Set"/>, <see cref="Remove"/> and the swap run on the playfield's tick; the rebuild runs off it
    /// through <c>runOffTick</c>, one job at a time, and tiles dirtied meanwhile go into the next job. The base
    /// collision is read-only after load, so the job reads it without a lock.
    /// </para>
    /// </summary>
    public sealed class NavMeshObstacles : IDisposable
    {
        /// <summary>One obstacle may dirty at most this many tiles on a side; a larger footprint is refused and logged.</summary>
        public const int MaxFootprintTiles = 64;

        readonly NavMeshPathfinder _pathfinder;
        readonly PlayfieldCollisionSet _collision;
        readonly Func<IReadOnlyList<PlayfieldWaterEntry>>? _loadWater;
        readonly Action<Action> _runOffTick;
        readonly Func<Action, bool> _dispatchToTick;
        readonly Action<string>? _log;
        readonly DtNavMeshParams _meshParams;
        readonly float _margin;

        // Tick-thread state.
        readonly Dictionary<long, Obstacle> _obstacles = new();
        readonly HashSet<(int X, int Y)> _dirty = new();
        bool _building;
        bool _disposed;

        // Job-thread state: written only by the one job in flight, so no lock.
        float[]? _meshBounds;
        IReadOnlyList<PlayfieldWaterEntry>? _water;

        /// <param name="pathfinder">The playfield's streamed mesh.</param>
        /// <param name="collision">The collision the mesh was baked from (the playfield's files), read-only from here on.</param>
        /// <param name="loadWater">The playfield's water, as the bake marked it; null when the bake used none.</param>
        /// <param name="runOffTick">Runs a rebuild job away from the tick thread.</param>
        /// <param name="dispatchToTick">Queues the swap onto the playfield's tick; false when the playfield is gone.</param>
        /// <param name="log">Warnings: an unsupported mesh, a refused footprint, a failed rebuild.</param>
        public NavMeshObstacles(
            NavMeshPathfinder pathfinder,
            PlayfieldCollisionSet collision,
            Func<IReadOnlyList<PlayfieldWaterEntry>>? loadWater,
            Action<Action> runOffTick,
            Func<Action, bool> dispatchToTick,
            Action<string>? log)
        {
            ArgumentNullException.ThrowIfNull(pathfinder);
            ArgumentNullException.ThrowIfNull(collision);
            ArgumentNullException.ThrowIfNull(runOffTick);
            ArgumentNullException.ThrowIfNull(dispatchToTick);
            _pathfinder = pathfinder;
            _collision = collision;
            _loadWater = loadWater;
            _runOffTick = runOffTick;
            _dispatchToTick = dispatchToTick;
            _log = log;
            _meshParams = pathfinder.Streamer.Index.Params;
            _margin = NavMeshTileRebake.Margin(pathfinder.Settings);
            if (!collision.HasCollision)
                UnsupportedReason = "the playfield has no collision to rebuild tiles from";
            else if (!NavMeshTileRebake.GridMatches(pathfinder.Settings, _meshParams))
                UnsupportedReason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Navmesh.dat tiles are {0:0.###} m but NavAgent.json describes {1:0.###} m tiles",
                    _meshParams.tileWidth,
                    pathfinder.Settings.TileSizeVoxels * pathfinder.Settings.CellSize);
        }

        /// <summary>False when tiles cannot be rebuilt to fit this mesh; <see cref="UnsupportedReason"/> says why.</summary>
        public bool Supported => UnsupportedReason == null;

        public string? UnsupportedReason { get; }

        public int ObstacleCount => _obstacles.Count;

        /// <summary>Tiles waiting for a rebuild, the job in flight excluded.</summary>
        public int DirtyTiles => _dirty.Count;

        public bool Building => _building;

        /// <summary>Tiles rebuilt so far, over the lifetime of this set.</summary>
        public long RebuiltTiles { get; private set; }

        /// <summary>Wall time of the most recent rebuild job.</summary>
        public double LastJobMilliseconds { get; private set; }

        /// <summary>
        /// Puts <paramref name="meshes"/> (world space) in the way under <paramref name="key"/>, replacing what the
        /// key held. False when the set is unsupported, the meshes are empty, or the footprint is too large. Tick thread.
        /// </summary>
        public bool Set(long key, IReadOnlyList<CollisionTriangleMesh> meshes)
        {
            ArgumentNullException.ThrowIfNull(meshes);
            if (_disposed || !Supported)
                return false;
            if (!TryBounds(meshes, out float minX, out float minZ, out float maxX, out float maxZ))
                return false;

            // Every tile whose border region sees the obstacle: a wall just outside a tile still erodes its edge.
            _pathfinder.Streamer.Index.TileLocation(minX - _margin, minZ - _margin, out int tx0, out int ty0);
            _pathfinder.Streamer.Index.TileLocation(maxX + _margin, maxZ + _margin, out int tx1, out int ty1);
            if (tx1 - tx0 >= MaxFootprintTiles || ty1 - ty0 >= MaxFootprintTiles)
            {
                _log?.Invoke(string.Format(
                    CultureInfo.InvariantCulture,
                    "Navmesh obstacle {0} spans {1}x{2} tiles; refused (limit {3})",
                    key,
                    tx1 - tx0 + 1,
                    ty1 - ty0 + 1,
                    MaxFootprintTiles));
                return false;
            }

            if (_obstacles.TryGetValue(key, out Obstacle? previous))
                MarkDirty(previous);
            var obstacle = new Obstacle(meshes, minX, minZ, maxX, maxZ, tx0, ty0, tx1, ty1);
            _obstacles[key] = obstacle;
            MarkDirty(obstacle);
            Kick();
            return true;
        }

        /// <summary>Takes <paramref name="key"/>'s obstacle out of the way; false when it held none. Tick thread.</summary>
        public bool Remove(long key)
        {
            if (_disposed || !_obstacles.Remove(key, out Obstacle? obstacle))
                return false;
            MarkDirty(obstacle);
            Kick();
            return true;
        }

        public void Dispose()
        {
            _disposed = true;
            _obstacles.Clear();
            _dirty.Clear();
        }

        void MarkDirty(Obstacle obstacle)
        {
            for (int ty = obstacle.TileY0; ty <= obstacle.TileY1; ty++)
                for (int tx = obstacle.TileX0; tx <= obstacle.TileX1; tx++)
                    _dirty.Add((tx, ty));
        }

        /// <summary>Starts a rebuild of the dirty tiles unless one is already in flight; its completion kicks again.</summary>
        void Kick()
        {
            if (_disposed || _building || _dirty.Count == 0)
                return;
            var tiles = new (int X, int Y)[_dirty.Count];
            _dirty.CopyTo(tiles);
            _dirty.Clear();
            var obstacles = new Obstacle[_obstacles.Count];
            _obstacles.Values.CopyTo(obstacles, 0);
            _building = true;
            _runOffTick(() => Job(tiles, obstacles));
        }

        /// <summary>Off the tick: rebuilds every dirty tile from the snapshot, then queues the swap.</summary>
        void Job((int X, int Y)[] tiles, Obstacle[] obstacles)
        {
            long started = Stopwatch.GetTimestamp();
            var results = new List<TileResult>(tiles.Length);
            try
            {
                var overlapping = new List<Obstacle>();
                for (int i = 0; i < tiles.Length; i++)
                {
                    (int tx, int ty) = tiles[i];
                    NavMeshTileRebake.TileBox(_meshParams, _pathfinder.Settings, tx, ty, out float minX, out float minZ, out float maxX, out float maxZ);
                    overlapping.Clear();
                    for (int o = 0; o < obstacles.Length; o++)
                        if (obstacles[o].Overlaps(minX, minZ, maxX, maxZ))
                            overlapping.Add(obstacles[o]);

                    // Nothing in the way any more: the baked tile is exactly right again.
                    if (overlapping.Count == 0)
                    {
                        results.Add(new TileResult(tx, ty, null, Clear: true));
                        continue;
                    }

                    results.Add(new TileResult(tx, ty, Rebuild(tx, ty, minX, minZ, maxX, maxZ, overlapping), Clear: false));
                }
            }
            catch (Exception exception)
            {
                // The tiles keep whatever they had; the next change to an obstacle over them rebuilds them again.
                _log?.Invoke("Navmesh obstacle rebuild failed for playfield " + _pathfinder.PlayfieldId + ": " + exception.Message);
                results.Clear();
            }

            double elapsed = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            _dispatchToTick(() => Apply(results, elapsed));
        }

        /// <summary>Back on the tick: swaps the rebuilt tiles in and starts the next job if tiles dirtied meanwhile.</summary>
        void Apply(List<TileResult> results, double elapsedMs)
        {
            _building = false;
            LastJobMilliseconds = elapsedMs;
            if (_disposed)
                return;
            NavMeshTileStreamer streamer = _pathfinder.Streamer;
            for (int i = 0; i < results.Count; i++)
            {
                TileResult result = results[i];
                if (result.Clear)
                    streamer.ClearOverride(result.X, result.Y);
                else if (streamer.SetOverride(result.X, result.Y, result.Data))
                    RebuiltTiles++;
            }

            Kick();
        }

        DtMeshData? Rebuild(int tx, int ty, float minX, float minZ, float maxX, float maxZ, List<Obstacle> obstacles)
        {
            var vertices = new List<float>();
            var triangles = new List<int>();

            if (_collision.Terrain != null
                && TerrainHeightfieldMesher.TryBuild(_collision.Terrain, minX, minZ, maxX, maxZ) is { } terrain)
                Append(terrain, vertices, triangles);

            IReadOnlyList<CollisionTriangleMesh> meshes = _collision.SurfaceMeshes;
            float[] bounds = _meshBounds ??= MeasureMeshes(meshes);
            for (int i = 0; i < meshes.Count; i++)
            {
                int b = i * 4;
                if (bounds[b] <= maxX && bounds[b + 2] >= minX && bounds[b + 1] <= maxZ && bounds[b + 3] >= minZ)
                    Append(meshes[i], vertices, triangles);
            }

            for (int o = 0; o < obstacles.Count; o++)
                for (int m = 0; m < obstacles[o].Meshes.Count; m++)
                    Append(obstacles[o].Meshes[m], vertices, triangles);

            if (_collision.Water.Count > 0 || _loadWater != null)
                _water ??= _loadWater?.Invoke() ?? _collision.Water;

            // The baked tile's drop links stay, except those that now start or land inside an obstacle.
            List<NavMeshDropLink>? links = null;
            float linkRadius = 0f;
            if (_pathfinder.Streamer.Index.HasOffMeshConnections
                && _pathfinder.Streamer.ReadFileTile(tx, ty) is { offMeshCons: { Length: > 0 } cons })
            {
                links = new List<NavMeshDropLink>(cons.Length);
                for (int i = 0; i < cons.Length; i++)
                {
                    DtOffMeshConnection con = cons[i];
                    RcVec3f start = con.pos[0];
                    RcVec3f end = con.pos[1];
                    if (InsideAny(obstacles, start.X, start.Z) || InsideAny(obstacles, end.X, end.Z))
                        continue;
                    linkRadius = con.rad;
                    links.Add(new NavMeshDropLink(start, end, tx, ty));
                }
                if (links.Count == 0)
                    links = null;
            }

            return NavMeshTileRebake.Build(
                _pathfinder.Settings,
                _meshParams,
                tx,
                ty,
                vertices.ToArray(),
                triangles.ToArray(),
                _water,
                links,
                linkRadius);
        }

        static bool InsideAny(List<Obstacle> obstacles, float x, float z)
        {
            for (int i = 0; i < obstacles.Count; i++)
                if (x >= obstacles[i].MinX && x <= obstacles[i].MaxX && z >= obstacles[i].MinZ && z <= obstacles[i].MaxZ)
                    return true;
            return false;
        }

        /// <summary>XZ bounds of every base mesh (minX, minZ, maxX, maxZ), measured once.</summary>
        static float[] MeasureMeshes(IReadOnlyList<CollisionTriangleMesh> meshes)
        {
            var bounds = new float[meshes.Count * 4];
            for (int i = 0; i < meshes.Count; i++)
            {
                Vector3[] vertices = meshes[i].Vertices;
                float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                for (int v = 0; v < vertices.Length; v++)
                {
                    Vector3 p = vertices[v];
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Z < minZ) minZ = p.Z;
                    if (p.Z > maxZ) maxZ = p.Z;
                }

                int b = i * 4;
                bounds[b] = minX;
                bounds[b + 1] = minZ;
                bounds[b + 2] = maxX;
                bounds[b + 3] = maxZ;
            }

            return bounds;
        }

        static bool TryBounds(IReadOnlyList<CollisionTriangleMesh> meshes, out float minX, out float minZ, out float maxX, out float maxZ)
        {
            minX = minZ = float.MaxValue;
            maxX = maxZ = float.MinValue;
            int triangles = 0;
            for (int m = 0; m < meshes.Count; m++)
            {
                Vector3[] vertices = meshes[m].Vertices;
                triangles += meshes[m].Triangles.Length;
                for (int v = 0; v < vertices.Length; v++)
                {
                    Vector3 p = vertices[v];
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Z < minZ) minZ = p.Z;
                    if (p.Z > maxZ) maxZ = p.Z;
                }
            }

            return triangles > 0 && minX <= maxX && minZ <= maxZ;
        }

        static void Append(CollisionTriangleMesh mesh, List<float> vertices, List<int> triangles)
        {
            Vector3[] source = mesh.Vertices;
            int vertexBase = vertices.Count / 3;
            for (int i = 0; i < source.Length; i++)
            {
                vertices.Add(source[i].X);
                vertices.Add(source[i].Y);
                vertices.Add(source[i].Z);
            }

            CollisionTriangle[] faces = mesh.Triangles;
            for (int i = 0; i < faces.Length; i++)
            {
                if ((uint)faces[i].A >= (uint)source.Length || (uint)faces[i].B >= (uint)source.Length || (uint)faces[i].C >= (uint)source.Length)
                    continue;
                triangles.Add(vertexBase + faces[i].A);
                triangles.Add(vertexBase + faces[i].B);
                triangles.Add(vertexBase + faces[i].C);
            }
        }

        sealed record Obstacle(
            IReadOnlyList<CollisionTriangleMesh> Meshes,
            float MinX,
            float MinZ,
            float MaxX,
            float MaxZ,
            int TileX0,
            int TileY0,
            int TileX1,
            int TileY1)
        {
            public bool Overlaps(float minX, float minZ, float maxX, float maxZ)
                => MinX <= maxX && MaxX >= minX && MinZ <= maxZ && MaxZ >= minZ;
        }

        readonly record struct TileResult(int X, int Y, DtMeshData? Data, bool Clear);
    }
}
