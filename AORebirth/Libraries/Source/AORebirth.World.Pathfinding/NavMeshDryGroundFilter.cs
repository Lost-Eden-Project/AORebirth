namespace AORebirth.World.Pathfinding
{
    using DotRecast.Core.Numerics;
    using DotRecast.Detour;

    /// <summary>
    /// A Detour query filter that passes what <paramref name="inner"/> passes, except polygons whose area is
    /// <see cref="NavMeshAreas.Water"/>. A search under it (a random point in a circle) neither ends on nor runs across
    /// a lake or river bed. Costs are the inner filter's.
    /// </summary>
    sealed class NavMeshDryGroundFilter(DtQueryDefaultFilter inner) : IDtQueryFilter
    {
        public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
            => poly.GetArea() != NavMeshAreas.Water && inner.PassFilter(refs, tile, poly);

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef,
            DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
            => inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
    }
}
