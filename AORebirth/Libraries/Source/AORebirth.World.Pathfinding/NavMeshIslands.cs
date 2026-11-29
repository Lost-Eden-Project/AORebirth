namespace AORebirth.World.Pathfinding
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;

    using DotRecast.Core.Numerics;
    using DotRecast.Detour;
    using DotRecast.Detour.Io;

    /// <summary>
    /// Connected regions ("islands") of a navmesh, built once at load. Two polygons on different islands have no
    /// route between them in either direction, so a path query between them can fail without searching: an
    /// unreachable target otherwise costs a search that runs to its iteration cap.
    /// Built straight from the tile bytes, one row of tiles at a time and without allocating per tile: polygon
    /// neighbours inside a tile come from the baked neighbour table, and portal edges on facing tile borders
    /// are matched with Detour's slab-overlap rule made slightly more permissive. The pass can therefore only
    /// merge what Detour would link, never split it: "different islands" is always a true "no path".
    /// Polygons are numbered mesh-wide by <see cref="NavMeshTileIndex.PolyBase"/>.
    /// Baked drop links (<see cref="NavMeshDropLinks"/>) are one-way off-mesh connections, so they never merge
    /// islands; they form a directed graph between islands instead, and "disconnected" means no walk and no chain
    /// of drops leads from the start's island to the end's.
    /// </summary>
    internal sealed class NavMeshIslands
    {
        /// <summary>A drop chain is followed at most this many islands deep.</summary>
        const int MaxDropDepth = 64;

        /// <summary>Vertical slack when matching a connection endpoint to the polygon it rests on.</summary>
        const float EndpointVerticalSlack = 0.5f;

        // Detour shrinks portal slabs by 0.01 so touching endpoints do not connect; growing them instead keeps this a superset.
        const float SlabHorizontalSlack = 0.05f;
        const float SlabVerticalSlack = 0.25f;

        // Header offsets (bytes): polyCount int 6, vertCount int 7, walkableClimb float 17.
        const int PolyCountOffset = 6 * 4;
        const int VertCountOffset = 7 * 4;
        const int WalkableClimbOffset = 17 * 4;

        readonly ushort[]? _small;
        readonly int[]? _large;

        // Directed drop edges in CSR form by source island (ids 1..Count): landing polygon and link length.
        readonly int[] _dropStart;
        readonly int[] _dropToIsland;
        readonly int[] _dropLanding;
        readonly float[] _dropLength;
        readonly Dictionary<int, DropReach> _reachMemo = new();

        NavMeshIslands(ushort[]? small, int[]? large, int count, List<RawDrop> drops)
        {
            _small = small;
            _large = large;
            Count = count;

            drops.Sort(static (a, b) => a.FromIsland.CompareTo(b.FromIsland));
            _dropStart = new int[count + 2];
            _dropToIsland = new int[drops.Count];
            _dropLanding = new int[drops.Count];
            _dropLength = new float[drops.Count];
            for (int i = 0; i < drops.Count; i++)
            {
                _dropToIsland[i] = drops[i].ToIsland;
                _dropLanding[i] = drops[i].LandingPoly;
                _dropLength[i] = drops[i].Length;
                _dropStart[drops[i].FromIsland + 1]++;
            }

            for (int i = 1; i < _dropStart.Length; i++)
                _dropStart[i] += _dropStart[i - 1];
        }

        /// <summary>Number of separate islands.</summary>
        public int Count { get; }

        /// <summary>Resolved drop links (an unresolved one, with an endpoint on no polygon, is dropped and counted in <see cref="UnresolvedDropLinks"/>).</summary>
        public int DropLinkCount => _dropLanding.Length;

        public int UnresolvedDropLinks { get; private set; }

        /// <summary>A landing polygon some chain of drops from an island reaches, and the drops' total length.</summary>
        public readonly record struct Landing(int GlobalPoly, float Length);

        /// <summary>
        /// Every landing polygon reachable from <paramref name="island"/> by one or more drops, nearest chain first.
        /// Empty for an island with no drop link (most of them), without allocating.
        /// </summary>
        public ReadOnlySpan<Landing> ReachableLandings(int island) => Reach(island).Landings;

        /// <summary>True when a chain of drops leads from <paramref name="fromIsland"/> to <paramref name="toIsland"/>.</summary>
        public bool CanDropTo(int fromIsland, int toIsland)
            => fromIsland > 0 && toIsland > 0 && Array.BinarySearch(Reach(fromIsland).Islands, toIsland) >= 0;

        DropReach Reach(int island)
        {
            if (island <= 0 || island > Count || _dropStart[island + 1] == _dropStart[island])
                return DropReach.Empty;
            if (_reachMemo.TryGetValue(island, out DropReach? memo))
                return memo;

            var islands = new List<int>();
            var landings = new List<Landing>();
            var seen = new HashSet<int> { island };
            var frontier = new Queue<(int Island, float Length, int Depth)>();
            frontier.Enqueue((island, 0f, 0));
            while (frontier.Count > 0)
            {
                (int at, float length, int depth) = frontier.Dequeue();
                if (depth >= MaxDropDepth)
                    continue;
                for (int e = _dropStart[at]; e < _dropStart[at + 1]; e++)
                {
                    float total = length + _dropLength[e];
                    landings.Add(new Landing(_dropLanding[e], total));
                    int to = _dropToIsland[e];
                    if (seen.Add(to))
                    {
                        islands.Add(to);
                        frontier.Enqueue((to, total, depth + 1));
                    }
                }
            }

            islands.Sort();
            memo = new DropReach(islands.ToArray(), landings.ToArray());
            _reachMemo[island] = memo;
            return memo;
        }

        sealed class DropReach
        {
            public static readonly DropReach Empty = new(Array.Empty<int>(), Array.Empty<Landing>());

            public DropReach(int[] islands, Landing[] landings)
            {
                Islands = islands;
                Landings = landings;
            }

            public int[] Islands { get; }

            public Landing[] Landings { get; }
        }

        readonly record struct RawDrop(int FromIsland, int ToIsland, int LandingPoly, float Length);

        /// <summary>Builds the islands and, from the tiles' off-mesh connections, the directed drop graph between them.</summary>
        public static NavMeshIslands Build(NavMeshTileIndex index, NavMeshTileSource source)
        {
            ArgumentNullException.ThrowIfNull(index);
            ArgumentNullException.ThrowIfNull(source);

            int total = index.TotalPolys;
            var parent = new int[total];
            for (int i = 0; i < total; i++)
                parent[i] = i;

            int nvp = index.MaxVertsPerPoly;
            int polyStride = (4 * nvp) + 4;
            var buffer = new byte[Math.Max(index.LargestTileBytes, 1024)];

            // Portal edges still waiting for their neighbour: the previous row's +Z edges per column, and the
            // previous tile's +X edges in this row. A missing tile clears them so nothing matches across a gap.
            var above = new List<Edge>[index.Width];
            for (int i = 0; i < above.Length; i++)
                above[i] = new List<Edge>();
            var left = new List<Edge>();
            var mineEast = new List<Edge>();
            var mineNorth = new List<Edge>();
            var mineWest = new List<Edge>();
            var mineSouth = new List<Edge>();

            for (int ty = index.MinY; ty < index.MinY + index.Height; ty++)
            {
                left.Clear();
                for (int col = 0; col < index.Width; col++)
                {
                    int entry = index.EntryAt(index.MinX + col, ty);
                    if (entry < 0)
                    {
                        above[col].Clear();
                        left.Clear();
                        continue;
                    }

                    index.ReadTileBytes(source, entry, ref buffer);
                    ReadOnlySpan<byte> tile = buffer;
                    int polyCount = BinaryPrimitives.ReadInt32LittleEndian(tile.Slice(PolyCountOffset));
                    int vertCount = BinaryPrimitives.ReadInt32LittleEndian(tile.Slice(VertCountOffset));
                    float climb = BinaryPrimitives.ReadSingleLittleEndian(tile.Slice(WalkableClimbOffset));
                    if (polyCount != index.PolyCount(entry))
                        throw new InvalidOperationException("Navmesh tile " + entry + " polygon count changed between index and read.");

                    int vertsOffset = NavMeshTileIndex.TileHeaderBytes;
                    int polysOffset = vertsOffset + (vertCount * 12);
                    int polyBase = index.PolyBase(entry);
                    mineEast.Clear();
                    mineNorth.Clear();
                    mineWest.Clear();
                    mineSouth.Clear();

                    for (int p = 0; p < polyCount; p++)
                    {
                        int poly = polysOffset + (p * polyStride);
                        int vc = tile[poly + (4 * nvp) + 2];
                        int global = polyBase + p;
                        for (int j = 0; j < vc; j++)
                        {
                            int nei = BinaryPrimitives.ReadUInt16LittleEndian(tile.Slice(poly + (2 * nvp) + (2 * j)));
                            if (nei == 0)
                                continue;

                            if ((nei & DtDetour.DT_EXT_LINK) == 0)
                            {
                                Union(parent, global, polyBase + nei - 1);
                                continue;
                            }

                            int side = nei & 0xff;
                            List<Edge>? bucket = side switch
                            {
                                0 => mineEast,
                                2 => mineNorth,
                                4 => mineWest,
                                6 => mineSouth,
                                _ => null
                            };
                            if (bucket == null)
                                continue;

                            int va = vertsOffset + (BinaryPrimitives.ReadUInt16LittleEndian(tile.Slice(poly + (2 * j))) * 12);
                            int vb = vertsOffset + (BinaryPrimitives.ReadUInt16LittleEndian(tile.Slice(poly + (2 * ((j + 1) % vc)))) * 12);
                            // Along the border: Z for the X-facing sides, X for the Z-facing sides.
                            int along = side == 0 || side == 4 ? 8 : 0;
                            bucket.Add(new Edge(
                                global,
                                BinaryPrimitives.ReadSingleLittleEndian(tile.Slice(va + along)),
                                BinaryPrimitives.ReadSingleLittleEndian(tile.Slice(va + 4)),
                                BinaryPrimitives.ReadSingleLittleEndian(tile.Slice(vb + along)),
                                BinaryPrimitives.ReadSingleLittleEndian(tile.Slice(vb + 4))));
                        }
                    }

                    MatchBorders(parent, mineWest, left, climb);
                    MatchBorders(parent, mineSouth, above[col], climb);

                    (left, mineEast) = (mineEast, left);
                    (above[col], mineNorth) = (mineNorth, above[col]);
                }
            }

            // Compact roots to small island ids.
            var idByRoot = new int[total];
            int count = 0;
            for (int i = 0; i < total; i++)
            {
                int root = Find(parent, i);
                if (idByRoot[root] == 0)
                    idByRoot[root] = ++count;
            }

            int IslandOfGlobal(int global) => idByRoot[Find(parent, global)];

            var drops = new List<RawDrop>();
            int unresolved = index.HasOffMeshConnections ? ResolveDropLinks(index, source, buffer, IslandOfGlobal, drops) : 0;

            NavMeshIslands islands;
            if (count <= ushort.MaxValue)
            {
                var small = new ushort[total];
                for (int i = 0; i < total; i++)
                    small[i] = (ushort)idByRoot[Find(parent, i)];
                islands = new NavMeshIslands(small, null, count, drops);
            }
            else
            {
                var large = new int[total];
                for (int i = 0; i < total; i++)
                    large[i] = idByRoot[Find(parent, i)];
                islands = new NavMeshIslands(null, large, count, drops);
            }

            islands.UnresolvedDropLinks = unresolved;
            return islands;
        }

        /// <summary>
        /// Reads every tile that stores off-mesh connections and resolves each connection's start and landing to the
        /// ground polygon it rests on: the start in its own tile (where Detour bases it), the landing in whichever
        /// tile holds that position. Returns how many connections had an endpoint on no polygon.
        /// </summary>
        static int ResolveDropLinks(NavMeshTileIndex index, NavMeshTileSource source, byte[] buffer, Func<int, int> islandOf, List<RawDrop> drops)
        {
            var reader = new DtMeshDataReader();
            var tiles = new Dictionary<int, DtMeshData>();
            int unresolved = 0;
            DtMeshData TileData(int entry)
            {
                if (!tiles.TryGetValue(entry, out DtMeshData? data))
                {
                    if (tiles.Count >= 256)
                        tiles.Clear();
                    data = index.ReadTile(source, entry, ref buffer, reader);
                    tiles[entry] = data;
                }

                return data;
            }

            for (int entry = 0; entry < index.Count; entry++)
            {
                if (index.OffMeshConCount(entry) == 0)
                    continue;

                DtMeshData tile = TileData(entry);
                DtOffMeshConnection[] cons = tile.offMeshCons;
                for (int c = 0; c < cons.Length; c++)
                {
                    RcVec3f start = cons[c].pos[0];
                    RcVec3f end = cons[c].pos[1];
                    int startPoly = PolyUnder(tile, start);
                    if (startPoly < 0)
                    {
                        unresolved++;
                        continue;
                    }

                    // The landing's tile by position; a landing on a tile border may belong to the neighbour.
                    index.TileLocation(end.X, end.Z, out int tx, out int ty);
                    int endEntry = -1;
                    int endPoly = -1;
                    for (int dy = 0; dy <= 2 && endPoly < 0; dy++)
                    {
                        for (int dx = 0; dx <= 2 && endPoly < 0; dx++)
                        {
                            // Centre first, then the ring: offsets 0, -1, +1.
                            int ox = dx == 0 ? 0 : dx == 1 ? -1 : 1;
                            int oy = dy == 0 ? 0 : dy == 1 ? -1 : 1;
                            int candidate = index.EntryAt(tx + ox, ty + oy);
                            if (candidate < 0)
                                continue;
                            int poly = PolyUnder(TileData(candidate), end);
                            if (poly >= 0)
                            {
                                endEntry = candidate;
                                endPoly = poly;
                            }
                        }
                    }

                    if (endPoly < 0)
                    {
                        unresolved++;
                        continue;
                    }

                    int from = islandOf(index.PolyBase(entry) + startPoly);
                    int to = islandOf(index.PolyBase(endEntry) + endPoly);
                    if (from == to)
                        continue;
                    drops.Add(new RawDrop(from, to, index.PolyBase(endEntry) + endPoly, RcVec3f.Distance(start, end)));
                }
            }

            return unresolved;
        }

        /// <summary>The ground polygon of <paramref name="tile"/> containing <paramref name="p"/> in XZ, nearest in height; -1 when none.</summary>
        static int PolyUnder(DtMeshData tile, RcVec3f p)
        {
            float climb = tile.header.walkableClimb + EndpointVerticalSlack;
            int best = -1;
            float bestDy = float.MaxValue;
            float[] v = tile.verts;
            for (int i = 0; i < tile.header.polyCount; i++)
            {
                DtPoly poly = tile.polys[i];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND)
                    continue;

                int n = poly.vertCount;
                bool inside = false;
                float minY = float.MaxValue, maxY = float.MinValue;
                for (int a = 0, b = n - 1; a < n; b = a++)
                {
                    int va = poly.verts[a] * 3;
                    int vb = poly.verts[b] * 3;
                    minY = MathF.Min(minY, v[va + 1]);
                    maxY = MathF.Max(maxY, v[va + 1]);
                    if (((v[va + 2] > p.Z) != (v[vb + 2] > p.Z))
                        && (p.X < ((v[vb] - v[va]) * (p.Z - v[va + 2]) / (v[vb + 2] - v[va + 2])) + v[va]))
                        inside = !inside;
                }

                if (!inside || p.Y < minY - climb || p.Y > maxY + climb)
                    continue;

                float dy = MathF.Abs(((minY + maxY) * 0.5f) - p.Y);
                if (dy < bestDy)
                {
                    bestDy = dy;
                    best = i;
                }
            }

            return best;
        }

        /// <summary>The island of a mesh-wide polygon number; 0 when unknown.</summary>
        public int IslandOf(int globalPolyId)
        {
            if (globalPolyId < 0)
                return 0;
            if (_small != null)
                return globalPolyId < _small.Length ? _small[globalPolyId] : 0;
            return globalPolyId < _large!.Length ? _large[globalPolyId] : 0;
        }

        /// <summary>
        /// True only when both polygons are known, on different islands, and no chain of drop links leads from
        /// <paramref name="globalA"/>'s island to <paramref name="globalB"/>'s. Directional: a ledge reaches the
        /// ground below it; the ground does not reach the ledge.
        /// </summary>
        public bool AreDisconnected(int globalA, int globalB)
        {
            int islandA = IslandOf(globalA);
            int islandB = IslandOf(globalB);
            return islandA != 0 && islandB != 0 && islandA != islandB && !CanDropTo(islandA, islandB);
        }

        static void MatchBorders(int[] parent, List<Edge> mine, List<Edge> theirs, float climb)
        {
            if (mine.Count == 0 || theirs.Count == 0)
                return;

            float vertical = climb + SlabVerticalSlack;
            for (int i = 0; i < mine.Count; i++)
            {
                Edge a = mine[i];
                for (int j = 0; j < theirs.Count; j++)
                {
                    Edge b = theirs[j];
                    if (OverlapSlabs(a, b, vertical))
                        Union(parent, a.Poly, b.Poly);
                }
            }
        }

        /// <summary>Detour's dtOverlapSlabs with the slabs grown rather than shrunk and extra vertical tolerance.</summary>
        static bool OverlapSlabs(in Edge a, in Edge b, float py)
        {
            float minx = MathF.Max(a.A0 - SlabHorizontalSlack, b.A0 - SlabHorizontalSlack);
            float maxx = MathF.Min(a.A1 + SlabHorizontalSlack, b.A1 + SlabHorizontalSlack);
            if (minx > maxx)
                return false;

            float ad = (a.Y1 - a.Y0) / MathF.Max(a.A1 - a.A0, 1e-6f);
            float ak = a.Y0 - (ad * a.A0);
            float bd = (b.Y1 - b.Y0) / MathF.Max(b.A1 - b.A0, 1e-6f);
            float bk = b.Y0 - (bd * b.A0);
            float aminy = (ad * minx) + ak;
            float amaxy = (ad * maxx) + ak;
            float bminy = (bd * minx) + bk;
            float bmaxy = (bd * maxx) + bk;
            float dmin = bminy - aminy;
            float dmax = bmaxy - amaxy;
            if (dmin * dmax < 0f)
                return true;

            float thr = (py * 2f) * (py * 2f);
            return dmin * dmin <= thr || dmax * dmax <= thr;
        }

        static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        static void Union(int[] parent, int a, int b)
        {
            int rootA = Find(parent, a);
            int rootB = Find(parent, b);
            if (rootA != rootB)
                parent[rootB] = rootA;
        }

        /// <summary>A portal edge as a slab along a tile border: ordered along-axis coordinates with their heights.</summary>
        readonly struct Edge
        {
            public Edge(int poly, float a0, float y0, float a1, float y1)
            {
                Poly = poly;
                if (a0 <= a1)
                {
                    A0 = a0; Y0 = y0; A1 = a1; Y1 = y1;
                }
                else
                {
                    A0 = a1; Y0 = y1; A1 = a0; Y1 = y0;
                }
            }

            public int Poly { get; }

            public float A0 { get; }

            public float Y0 { get; }

            public float A1 { get; }

            public float Y1 { get; }
        }
    }
}
