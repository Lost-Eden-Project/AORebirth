namespace AORebirth.World.Pathfinding
{
    using System;
    using System.Collections.Generic;

    using DotRecast.Core.Numerics;
    using DotRecast.Detour;

    /// <summary>
    /// The Detour query with a reach flood that is affordable on the tick. DotRecast's own
    /// <c>FindPolysAroundCircle</c> gives the same polygons and costs, but its open list is a plain list sorted again for
    /// every polygon taken off it: about 8 ms for the 2200 polygons around a target on open ground, and an NPC with
    /// several enemies asks for several floods in one think. This one keeps the open list in a heap. Tick-thread state.
    /// </summary>
    internal sealed class NavMeshFloodQuery(DtNavMesh mesh) : DtNavMeshQuery(mesh)
    {
        readonly DtNavMesh _mesh = mesh;
        readonly Dictionary<long, int> _nodeOf = new();
        // An entry whose node was reached more cheaply since is left in the heap and skipped once that node is closed.
        readonly PriorityQueue<int, long> _open = new();
        Node[] _nodes = new Node[1024];
        int _nodeCount;

        struct Node
        {
            public long Ref;
            public int Parent;
            public RcVec3f Pos;
            public float Total;
            public bool Closed;
        }

        /// <summary>
        /// Every polygon reached from <paramref name="startRef"/> through edges within <paramref name="radius"/> (flat) of
        /// <paramref name="centre"/>, with its walking cost. Null once more than <paramref name="maxPolys"/> are reached:
        /// the flood stops there. <paramref name="count"/> is how many it visited.
        /// </summary>
        public Dictionary<long, float>? Flood(long startRef, RcVec3f centre, float radius, IDtQueryFilter filter, int maxPolys, out int count)
        {
            _nodeOf.Clear();
            _open.Clear();
            _nodeCount = 0;
            count = 0;
            float radiusSq = radius * radius;
            _open.Enqueue(AddNode(startRef, centre), 0L);

            while (_open.TryDequeue(out int current, out _))
            {
                if (_nodes[current].Closed)
                    continue;
                _nodes[current].Closed = true;
                if (++count > maxPolys)
                    return null;

                Node from = _nodes[current];
                _mesh.GetTileAndPolyByRefUnsafe(from.Ref, out DtMeshTile tile, out DtPoly poly);
                long parentRef = 0;
                DtMeshTile? parentTile = null;
                DtPoly? parentPoly = null;
                if (from.Parent >= 0)
                {
                    parentRef = _nodes[from.Parent].Ref;
                    _mesh.GetTileAndPolyByRefUnsafe(parentRef, out parentTile, out parentPoly);
                }

                for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                {
                    long nextRef = tile.links[link].refs;
                    if (nextRef == 0 || nextRef == parentRef)
                        continue;
                    bool seen = _nodeOf.TryGetValue(nextRef, out int next);
                    if (seen && _nodes[next].Closed)
                        continue;

                    _mesh.GetTileAndPolyByRefUnsafe(nextRef, out DtMeshTile nextTile, out DtPoly nextPoly);
                    if (!filter.PassFilter(nextRef, nextTile, nextPoly)
                        || GetPortalPoints(from.Ref, poly, tile, nextRef, nextPoly, nextTile, out RcVec3f left, out RcVec3f right).Failed()
                        || DtUtils.DistancePtSegSqr2D(centre, left, right, out _) > radiusSq)
                        continue;

                    RcVec3f at = seen ? _nodes[next].Pos : RcVec3f.Lerp(left, right, 0.5f);
                    float total = from.Total + filter.GetCost(from.Pos, at, parentRef, parentTile, parentPoly,
                        from.Ref, tile, poly, nextRef, nextTile, nextPoly);
                    if (!seen)
                        next = AddNode(nextRef, at);
                    else if (total >= _nodes[next].Total)
                        continue;

                    _nodes[next].Total = total;
                    _nodes[next].Parent = current;
                    _open.Enqueue(next, Order(total, next));
                }
            }

            var polys = new Dictionary<long, float>(_nodeCount);
            for (int i = 0; i < _nodeCount; i++)
                polys.Add(_nodes[i].Ref, _nodes[i].Total);
            return polys;
        }

        /// <summary>
        /// Cheapest first, and of equal costs the polygon seen first, which is Detour's order. Equal costs are common (two
        /// polygons share an edge's midpoint), and which goes first decides where the walk enters the polygons past them.
        /// A cost is never negative, so its bits sort as it does.
        /// </summary>
        static long Order(float total, int node) => ((long)BitConverter.SingleToInt32Bits(total) << 32) | (uint)node;

        int AddNode(long polyRef, RcVec3f at)
        {
            if (_nodeCount == _nodes.Length)
                Array.Resize(ref _nodes, _nodes.Length * 2);
            _nodes[_nodeCount] = new Node { Ref = polyRef, Parent = -1, Pos = at };
            _nodeOf.Add(polyRef, _nodeCount);
            return _nodeCount++;
        }
    }
}
