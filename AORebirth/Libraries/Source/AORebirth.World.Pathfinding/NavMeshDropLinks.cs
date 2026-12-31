namespace AORebirth.World.Pathfinding
{
    using System;
    using System.Collections.Generic;

    using AORebirth.World.Collision;

    using DotRecast.Core.Numerics;
    using DotRecast.Detour;

    using N3Lite;
    using N3Lite.Surfaces;

    /// <summary>One baked one-way drop: an off-mesh connection from a ledge edge down onto lower ground.</summary>
    public readonly record struct NavMeshDropLink(RcVec3f Start, RcVec3f End, int TileX, int TileZ)
    {
        public float Drop => Start.Y - End.Y;

        public float Length => RcVec3f.Distance(Start, End);
    }

    /// <summary>
    /// Bakes drop links. A navmesh island (a connected component other than the largest, which is the ground) is a
    /// ledge, rock top, roof or tree base whose NPCs could never route down to a player. For every border edge of every
    /// island this pass probes outward and down for the highest surface on another component, checks the fall line
    /// against the collision geometry, and keeps one link per <see cref="NavMeshDropLinkSettings.LinkSpacingMeters"/>
    /// of edge, the lowest drop in each span. The shortest valid drop wins per sample, so a tall cliff meshed as a
    /// chain of shelves is linked shelf by shelf and descended as a ladder. Links are one-way: the ground never
    /// routes up a ledge.
    /// </summary>
    public static class NavMeshDropLinks
    {
        /// <summary>
        /// Polygon flag carried only by drop-link polygons. Route searches include it; reach floods and wander
        /// point picks exclude it, so a flood never runs down a link and a ledge NPC never wanders off its ledge.
        /// </summary>
        public const int PolyFlag = 2;

        /// <summary>How far a sample sits inside its polygon from the border edge, so it is unambiguously on the mesh.</summary>
        const float EdgeInset = 0.1f;

        /// <summary>
        /// Least height above the surface the fall-line rays run at; the agent height when that is more, so a
        /// voxel-rounded lip at the edge does not read as an obstruction.
        /// </summary>
        const float MinRayLift = 0.3f;

        /// <summary>
        /// Height above the real surface the outward leg runs at: a body sliding off an edge clears a knee-high lip
        /// or kerb, so only something taller (a parapet, a wall, a canopy) blocks the drop.
        /// </summary>
        const float OutLegLift = 1f;

        /// <summary>How far above and below a navmesh point the real surface is looked for (detail mesh error is up to 1 m).</summary>
        const float SurfaceProbe = 3f;

        /// <summary>
        /// Polygons this large or larger count as ground in the spawn audit (the runtime reach flood's "too large to
        /// flood" size): the biggest component is often the sea floor, not where players walk.
        /// </summary>
        public const int GroundComponentPolys = 4096;

        /// <summary>Horizontal reaches probed per sample, nearest first; the shortest valid drop wins.</summary>
        static readonly float[] Reaches = { 0.5f, 1f, 1.5f, 2f, 3f, 4f, 5f, 6f };

        const int MaxColumnPolys = 64;

        public static NavMeshDropLinkReport Generate(DtNavMesh mesh, PlayfieldCollisionSet collision, NavMeshBuildSettings settings)
        {
            ArgumentNullException.ThrowIfNull(mesh);
            ArgumentNullException.ThrowIfNull(collision);
            ArgumentNullException.ThrowIfNull(settings);
            NavMeshDropLinkSettings rules = settings.DropLinks;

            var components = NavMeshComponents.Build(mesh);
            var report = new NavMeshDropLinkReport(mesh, components, settings);
            if (components.Count <= 1)
                return report;

            using PlayfieldSurface? built = PlayfieldSurfaceFactory.Build(collision);
            ISurface? surface = built?.Root;
            var query = new DtNavMeshQuery(mesh);
            var filter = new DtQueryDefaultFilter();
            var column = new long[MaxColumnPolys];
            float climb = settings.AgentMaxClimb;
            float radius = MathF.Max(settings.AgentRadius, 0.5f);
            float lift = MathF.Max(MinRayLift, settings.AgentHeight);

            // Candidates per island, selected by spacing once the island's border is fully sampled.
            var perIsland = new List<NavMeshDropLink>();
            var links = new List<NavMeshDropLink>();
            var spacing = new SpacingGrid(rules.LinkSpacingMeters);

            for (int island = 0; island < components.Count; island++)
            {
                if (island == components.Main)
                    continue;

                perIsland.Clear();
                foreach ((int tileIndex, int polyIndex) in components.Polys(island))
                {
                    DtMeshTile tile = mesh.GetTile(tileIndex);
                    DtPoly poly = tile.data.polys[polyIndex];
                    int vc = poly.vertCount;
                    for (int j = 0; j < vc; j++)
                    {
                        if (!IsBorderEdge(tile, poly, j))
                            continue;

                        int ia = poly.verts[j] * 3;
                        int ib = poly.verts[(j + 1) % vc] * 3;
                        float[] v = tile.data.verts;
                        var a = new RcVec3f(v[ia], v[ia + 1], v[ia + 2]);
                        var b = new RcVec3f(v[ib], v[ib + 1], v[ib + 2]);
                        float ex = b.X - a.X;
                        float ez = b.Z - a.Z;
                        float length = MathF.Sqrt((ex * ex) + (ez * ez));
                        if (length < 1e-3f)
                            continue;

                        // Perpendicular to the edge; flipped when it points into the polygon.
                        float nx = ez / length;
                        float nz = -ex / length;
                        float mx = (a.X + b.X) * 0.5f;
                        float mz = (a.Z + b.Z) * 0.5f;
                        if (PointInPoly(tile, poly, mx + (nx * 0.2f), mz + (nz * 0.2f)))
                        {
                            nx = -nx;
                            nz = -nz;
                        }

                        int steps = Math.Max(1, (int)MathF.Floor(length / rules.SampleStepMeters));
                        for (int s = 0; s < steps; s++)
                        {
                            float t = (s + 0.5f) / steps;
                            var sample = new RcVec3f(
                                a.X + (ex * t) - (nx * EdgeInset),
                                a.Y + ((b.Y - a.Y) * t),
                                a.Z + (ez * t) - (nz * EdgeInset));
                            report.Samples++;
                            if (TryProbe(query, filter, column, components, surface, rules, climb, lift, island, sample, nx, nz, report, out RcVec3f landing))
                            {
                                mesh.CalcTileLoc(sample, out int tx, out int tz);
                                perIsland.Add(new NavMeshDropLink(sample, landing, tx, tz));
                            }
                        }
                    }
                }

                if (perIsland.Count == 0)
                    continue;

                // Lowest drops first; a start too close to an accepted one on this island is dropped.
                perIsland.Sort(static (x, y) => x.Drop.CompareTo(y.Drop));
                spacing.Clear();
                int accepted = 0;
                for (int i = 0; i < perIsland.Count; i++)
                {
                    if (!spacing.TryAdd(perIsland[i].Start))
                        continue;
                    links.Add(perIsland[i]);
                    accepted++;
                }

                report.LinksByIsland[island] = accepted;
            }

            report.Finish(links, radius);
            return report;
        }

        /// <summary>
        /// Probes outward from <paramref name="sample"/> along (<paramref name="nx"/>, <paramref name="nz"/>) for the
        /// nearest reach whose highest surface below is on another component and whose fall line is clear.
        /// </summary>
        static bool TryProbe(
            DtNavMeshQuery query,
            DtQueryDefaultFilter filter,
            long[] column,
            NavMeshComponents components,
            ISurface? surface,
            NavMeshDropLinkSettings rules,
            float climb,
            float lift,
            int island,
            RcVec3f sample,
            float nx,
            float nz,
            NavMeshDropLinkReport report,
            out RcVec3f landing)
        {
            landing = default;
            float half = (rules.MaxDropMeters + climb) * 0.5f;
            bool sawSurface = false;
            for (int r = 0; r < Reaches.Length; r++)
            {
                float reach = Reaches[r];
                if (reach > rules.MaxHorizontalMeters)
                    break;

                var q = new RcVec3f(sample.X + (nx * reach), sample.Y, sample.Z + (nz * reach));
                var centre = new RcVec3f(q.X, q.Y + climb - half, q.Z);
                var extents = new RcVec3f(0.05f, half, 0.05f);
                if (query.QueryPolygons(centre, extents, filter, column, out int count, column.Length).Failed())
                    continue;

                long bestRef = 0;
                float best = float.NegativeInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (query.GetPolyHeight(column[i], q, out float height).Failed())
                        continue;
                    if (height > sample.Y - climb || height < sample.Y - rules.MaxDropMeters)
                        continue;
                    if (height > best)
                    {
                        best = height;
                        bestRef = column[i];
                    }
                }

                if (bestRef == 0)
                    continue;

                sawSurface = true;
                // The highest surface at this reach is this island itself (a ramp, or the edge wrapping round): a lower
                // surface under it would be under the island's own floor, so try the next reach instead.
                if (components.Of(bestRef) == island)
                    continue;

                var land = new RcVec3f(q.X, best, q.Z);
                if (surface != null)
                {
                    FallLine verdict = FallLineClear(surface, sample, land, lift, climb, out Vec3 hit);
                    if (verdict != FallLine.Clear)
                    {
                        if (verdict == FallLine.NotLower)
                        {
                            report.RejectedNotLower++;
                            continue;
                        }

                        report.RejectedFallLine++;
                        if (verdict == FallLine.BlockedOut)
                            report.RejectedFallLineOut++;
                        else
                            report.RejectedFallLineDown++;
                        report.NoteRejected(sample, land, verdict == FallLine.BlockedOut, hit);
                        continue;
                    }
                }

                landing = land;
                return true;
            }

            if (!sawSurface)
                report.RejectedNoSurface++;
            return false;
        }

        enum FallLine
        {
            Clear,
            NotLower,
            BlockedOut,
            BlockedDown
        }

        /// <summary>
        /// Out from the edge, then straight down to just above the landing, both legs against the real collision
        /// surface rather than the navmesh (whose detail mesh may sit up to a metre off it). The landing must really
        /// be lower than the edge by the climb height.
        /// </summary>
        static FallLine FallLineClear(ISurface surface, RcVec3f start, RcVec3f landing, float lift, float climb, out Vec3 hit)
        {
            hit = default;
            float startReal = SurfaceY(surface, start.X, start.Y, start.Z);
            float landingReal = SurfaceY(surface, landing.X, landing.Y, landing.Z);
            if (landingReal > startReal - climb)
                return FallLine.NotLower;

            var a = new Vec3(start.X, startReal + OutLegLift, start.Z);
            var b = new Vec3(landing.X, startReal + OutLegLift, landing.Z);
            var c = new Vec3(landing.X, landingReal + lift, landing.Z);
            if (surface.GetLineIntersection(a, b, out hit, out _, false, null!))
                return FallLine.BlockedOut;
            if (c.Y < b.Y && surface.GetLineIntersection(b, c, out hit, out _, false, null!))
                return FallLine.BlockedDown;
            return FallLine.Clear;
        }

        /// <summary>The collision surface height under (<paramref name="x"/>, <paramref name="z"/>) near <paramref name="y"/>; <paramref name="y"/> itself when none is found.</summary>
        static float SurfaceY(ISurface surface, float x, float y, float z)
        {
            var top = new Vec3(x, y + SurfaceProbe, z);
            var bottom = new Vec3(x, y - SurfaceProbe, z);
            return surface.GetLineIntersection(top, bottom, out Vec3 hit, out _, false, null!) ? hit.Y : y;
        }

        /// <summary>
        /// A polygon edge with no neighbour: an interior edge marked unlinked, or a tile-border portal that the live
        /// mesh never linked because the facing tile has no polygon there.
        /// </summary>
        static bool IsBorderEdge(DtMeshTile tile, DtPoly poly, int edge)
        {
            int nei = poly.neis[edge];
            if (nei == 0)
                return true;
            if ((nei & DtDetour.DT_EXT_LINK) == 0)
                return false;

            for (int l = poly.firstLink; l != DtDetour.DT_NULL_LINK; l = tile.links[l].next)
            {
                if (tile.links[l].edge == edge)
                    return false;
            }

            return true;
        }

        static bool PointInPoly(DtMeshTile tile, DtPoly poly, float x, float z)
        {
            float[] v = tile.data.verts;
            bool inside = false;
            int n = poly.vertCount;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                int vi = poly.verts[i] * 3;
                int vj = poly.verts[j] * 3;
                float xi = v[vi], zi = v[vi + 2], xj = v[vj], zj = v[vj + 2];
                if (((zi > z) != (zj > z)) && (x < ((xj - xi) * (z - zi) / (zj - zi)) + xi))
                    inside = !inside;
            }

            return inside;
        }

        /// <summary>Accepted link starts on one island, hashed by spacing cell, so a new start keeps its distance from all of them.</summary>
        sealed class SpacingGrid
        {
            readonly float _spacing;
            readonly Dictionary<(int, int), List<RcVec3f>> _cells = new();

            public SpacingGrid(float spacing) => _spacing = spacing;

            public void Clear() => _cells.Clear();

            public bool TryAdd(RcVec3f p)
            {
                int cx = (int)MathF.Floor(p.X / _spacing);
                int cz = (int)MathF.Floor(p.Z / _spacing);
                float minSq = _spacing * _spacing;
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (!_cells.TryGetValue((cx + dx, cz + dz), out List<RcVec3f>? list))
                            continue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            float ex = list[i].X - p.X;
                            float ez = list[i].Z - p.Z;
                            if ((ex * ex) + (ez * ez) < minSq)
                                return false;
                        }
                    }
                }

                if (!_cells.TryGetValue((cx, cz), out List<RcVec3f>? mine))
                    _cells[(cx, cz)] = mine = new List<RcVec3f>();
                mine.Add(p);
                return true;
            }
        }
    }

    /// <summary>
    /// Connected components of an in-memory Detour mesh, by (tile index, polygon index). Built over the live links,
    /// so it is exactly what a route search can and cannot cross. Bake-time only.
    /// </summary>
    public sealed class NavMeshComponents
    {
        readonly int[][] _component;
        readonly int[] _sizes;
        readonly List<(int Tile, int Poly)>[] _members;

        NavMeshComponents(int[][] component, int[] sizes, List<(int, int)>[] members, int main)
        {
            _component = component;
            _sizes = sizes;
            _members = members;
            Main = main;
        }

        public int Count => _sizes.Length;

        /// <summary>The largest component: the ground.</summary>
        public int Main { get; }

        public int Size(int component) => _sizes[component];

        public IReadOnlyList<(int Tile, int Poly)> Polys(int component) => _members[component];

        /// <summary>Component of a polygon reference; -1 for a reference the mesh does not hold.</summary>
        public int Of(long polyRef)
        {
            int tile = DtDetour.DecodePolyIdTile(polyRef);
            int poly = DtDetour.DecodePolyIdPoly(polyRef);
            int[]? row = tile >= 0 && tile < _component.Length ? _component[tile] : null;
            return row != null && poly >= 0 && poly < row.Length ? row[poly] : -1;
        }

        public static NavMeshComponents Build(DtNavMesh mesh)
        {
            ArgumentNullException.ThrowIfNull(mesh);
            int maxTiles = mesh.GetMaxTiles();
            var component = new int[maxTiles][];
            for (int i = 0; i < maxTiles; i++)
            {
                DtMeshTile tile = mesh.GetTile(i);
                if (tile?.data?.header == null)
                    continue;
                component[i] = new int[tile.data.header.polyCount];
                Array.Fill(component[i], -1);
            }

            var sizes = new List<int>();
            var members = new List<List<(int, int)>>();
            var stack = new Stack<(int Tile, int Poly)>();
            for (int i = 0; i < maxTiles; i++)
            {
                int[]? row = component[i];
                if (row == null)
                    continue;
                DtMeshTile tile = mesh.GetTile(i);
                for (int p = 0; p < row.Length; p++)
                {
                    if (row[p] != -1 || tile.data.polys[p].GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                        continue;

                    int id = sizes.Count;
                    var list = new List<(int, int)>();
                    sizes.Add(0);
                    members.Add(list);
                    row[p] = id;
                    stack.Push((i, p));
                    while (stack.Count > 0)
                    {
                        (int t, int q) = stack.Pop();
                        sizes[id]++;
                        list.Add((t, q));
                        DtMeshTile cur = mesh.GetTile(t);
                        DtPoly poly = cur.data.polys[q];
                        for (int l = poly.firstLink; l != DtDetour.DT_NULL_LINK; l = cur.links[l].next)
                        {
                            long nref = cur.links[l].refs;
                            if (nref == 0)
                                continue;
                            int nt = DtDetour.DecodePolyIdTile(nref);
                            int np = DtDetour.DecodePolyIdPoly(nref);
                            int[]? nrow = nt < component.Length ? component[nt] : null;
                            if (nrow == null || np >= nrow.Length || nrow[np] != -1)
                                continue;
                            if (mesh.GetTile(nt).data.polys[np].GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                                continue;
                            nrow[np] = id;
                            stack.Push((nt, np));
                        }
                    }
                }
            }

            int main = 0;
            for (int c = 1; c < sizes.Count; c++)
            {
                if (sizes[c] > sizes[main])
                    main = c;
            }

            return new NavMeshComponents(component, sizes.ToArray(), members.ToArray(), sizes.Count == 0 ? -1 : main);
        }
    }

    /// <summary>What the drop-link pass found and produced, for the generator's report and spawn audit.</summary>
    public sealed class NavMeshDropLinkReport
    {
        readonly DtNavMesh _mesh;
        readonly NavMeshComponents _components;
        readonly NavMeshBuildSettings _settings;
        readonly DtNavMeshQuery _query;
        readonly long[] _column = new long[64];

        internal NavMeshDropLinkReport(DtNavMesh mesh, NavMeshComponents components, NavMeshBuildSettings settings)
        {
            _mesh = mesh;
            _components = components;
            _settings = settings;
            _query = new DtNavMeshQuery(mesh);
            LinksByIsland = new int[Math.Max(components.Count, 1)];
            Links = Array.Empty<NavMeshDropLink>();
        }

        public IReadOnlyList<NavMeshDropLink> Links { get; private set; }

        /// <summary>Link radius every connection was baked with.</summary>
        public float LinkRadius { get; private set; }

        public int ComponentCount => _components.Count;

        /// <summary>Components other than the ground.</summary>
        public int IslandCount => Math.Max(_components.Count - 1, 0);

        public int[] LinksByIsland { get; }

        public int LinkedIslands { get; private set; }

        public int Samples { get; internal set; }

        public int RejectedFallLine { get; internal set; }

        /// <summary>Fall-line rejections on the outward leg (edge to above the landing) and on the drop leg.</summary>
        public int RejectedFallLineOut { get; internal set; }

        public int RejectedFallLineDown { get; internal set; }

        /// <summary>Landings the navmesh put below the edge but the real surface does not: a mesh artifact, not a ledge.</summary>
        public int RejectedNotLower { get; internal set; }

        /// <summary>The first few rejected fall lines: sample, landing, which leg, where the ray hit. For reading a bake.</summary>
        public List<string> RejectedExamples { get; } = new();

        internal void NoteRejected(RcVec3f sample, RcVec3f landing, bool outLeg, Vec3 hit)
        {
            if (RejectedExamples.Count >= 12)
                return;
            RejectedExamples.Add(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"sample=({sample.X:F1},{sample.Y:F1},{sample.Z:F1}) landing=({landing.X:F1},{landing.Y:F1},{landing.Z:F1}) leg={(outLeg ? "out" : "down")} hit=({hit.X:F1},{hit.Y:F1},{hit.Z:F1})"));
        }

        public int RejectedNoSurface { get; internal set; }

        /// <summary>Links per drop-height band: under 1.5 m, under 3, under 6, under 12, the rest.</summary>
        public int[] DropHistogram { get; } = new int[5];

        internal void Finish(List<NavMeshDropLink> links, float radius)
        {
            Links = links.ToArray();
            LinkRadius = radius;
            int linked = 0;
            for (int i = 0; i < LinksByIsland.Length; i++)
            {
                if (LinksByIsland[i] > 0)
                    linked++;
            }

            LinkedIslands = linked;
            for (int i = 0; i < links.Count; i++)
            {
                float d = links[i].Drop;
                DropHistogram[d < 1.5f ? 0 : d < 3f ? 1 : d < 6f ? 2 : d < 12f ? 3 : 4]++;
            }
        }

        /// <summary>
        /// Where a spawn or district point stands: the highest polygon from 1 m above it to 3 m below. Reports the
        /// component's size and whether it is the ground or an island with or without a link.
        /// </summary>
        public NavMeshPointStanding Classify(RcVec3f point)
        {
            const float Up = 1f;
            const float Down = 3f;
            float half = (Up + Down) * 0.5f;
            var centre = new RcVec3f(point.X, point.Y + Up - half, point.Z);
            var filter = new DtQueryDefaultFilter();
            if (_query.QueryPolygons(centre, new RcVec3f(0.05f, half, 0.05f), filter, _column, out int count, _column.Length).Failed())
                return NavMeshPointStanding.NoPolygon;

            long bestRef = 0;
            float best = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                if (_query.GetPolyHeight(_column[i], point, out float height).Failed())
                    continue;
                if (height > point.Y + Up || height < point.Y - Down || height <= best)
                    continue;
                best = height;
                bestRef = _column[i];
            }

            if (bestRef == 0)
                return NavMeshPointStanding.NoPolygon;

            int component = _components.Of(bestRef);
            if (component < 0)
                return NavMeshPointStanding.NoPolygon;
            if (component == _components.Main || _components.Size(component) >= NavMeshDropLinks.GroundComponentPolys)
                return new NavMeshPointStanding(NavMeshStandingKind.Ground, component, _components.Size(component), LinksByIsland[component]);
            int links = component < LinksByIsland.Length ? LinksByIsland[component] : 0;
            return new NavMeshPointStanding(links > 0 ? NavMeshStandingKind.LinkedIsland : NavMeshStandingKind.UnlinkedIsland, component, _components.Size(component), links);
        }
    }

    public enum NavMeshStandingKind
    {
        NoPolygon,
        Ground,
        LinkedIsland,
        UnlinkedIsland
    }

    public readonly record struct NavMeshPointStanding(NavMeshStandingKind Kind, int Component, int ComponentPolys, int Links)
    {
        public static NavMeshPointStanding NoPolygon => new(NavMeshStandingKind.NoPolygon, -1, 0, 0);
    }
}
