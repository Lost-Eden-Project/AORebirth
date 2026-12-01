namespace AORebirth.World.Pathfinding
{
    using System;
    using System.Collections.Generic;

    using AORebirth.World.Collision;

    using DotRecast.Core;
    using DotRecast.Core.Numerics;
    using DotRecast.Detour;
    using DotRecast.Recast;
    using DotRecast.Recast.Geom;

    using AORebirth.Core.GameData;

    /// <summary>
    /// Rebuilds one tile of a baked playfield mesh from geometry the bake did not have: the playfield's own collision
    /// under the tile plus runtime obstacles such as org city houses. The tile is voxelised exactly as
    /// <see cref="NavMeshBaker"/> voxelised it (same settings, same grid origin, same border), so it fits its baked
    /// neighbours; only the geometry differs.
    /// </summary>
    internal static class NavMeshTileRebake
    {
        /// <summary>
        /// World-space margin around a tile that its rebuild must see: Recast's border voxels plus one cell of slack,
        /// so erosion at the tile edge matches a neighbour that was baked with the whole mesh in view.
        /// </summary>
        public static float Margin(NavMeshBuildSettings settings)
            => (RcConfig.CalcBorder(settings.AgentRadius, settings.CellSize) + 1) * settings.CellSize;

        /// <summary>True when <paramref name="meshParams"/> was baked on the tile grid <paramref name="settings"/> describes.</summary>
        public static bool GridMatches(NavMeshBuildSettings settings, in DtNavMeshParams meshParams)
        {
            float tile = settings.TileSizeVoxels * settings.CellSize;
            return MathF.Abs(tile - meshParams.tileWidth) < 1e-3f && MathF.Abs(tile - meshParams.tileHeight) < 1e-3f;
        }

        /// <summary>
        /// The world box tile (<paramref name="tx"/>, <paramref name="ty"/>) voxelises, border included.
        /// </summary>
        public static void TileBox(in DtNavMeshParams meshParams, NavMeshBuildSettings settings, int tx, int ty,
            out float minX, out float minZ, out float maxX, out float maxZ)
        {
            float margin = Margin(settings);
            minX = meshParams.orig.X + (tx * meshParams.tileWidth) - margin;
            minZ = meshParams.orig.Z + (ty * meshParams.tileHeight) - margin;
            maxX = minX + meshParams.tileWidth + (2f * margin);
            maxZ = minZ + meshParams.tileHeight + (2f * margin);
        }

        /// <summary>
        /// Builds the Detour tile at (<paramref name="tx"/>, <paramref name="ty"/>) from <paramref name="vertices"/> and
        /// <paramref name="triangles"/> (world space, flat xyz and abc index triples; at least everything inside
        /// <see cref="TileBox"/>). Null when nothing walkable is left in the tile. <paramref name="links"/> are the
        /// drop links the tile carries, with their radius.
        /// </summary>
        public static DtMeshData? Build(
            NavMeshBuildSettings settings,
            in DtNavMeshParams meshParams,
            int tx,
            int ty,
            float[] vertices,
            int[] triangles,
            IReadOnlyList<PlayfieldWaterEntry>? water,
            List<NavMeshDropLink>? links,
            float linkRadius)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(vertices);
            ArgumentNullException.ThrowIfNull(triangles);
            if (vertices.Length < 9 || triangles.Length < 3)
                return null;

            vertices = NavMeshBaker.PadVerticalBounds(vertices, settings);
            var geom = new RcSampleInputGeomProvider(vertices, triangles);
            if (water != null && water.Count > 0)
                NavMeshBaker.AddWaterVolumes(geom, water);

            // The tile grid is anchored at the baked mesh's origin, as BuildTiles anchored it; the vertical range is
            // this geometry's own (a tile's bounds are its own in Detour too).
            RcVec3f geomMin = geom.GetMeshBoundsMin();
            RcVec3f geomMax = geom.GetMeshBoundsMax();
            var bmin = new RcVec3f(meshParams.orig.X, MathF.Min(meshParams.orig.Y, geomMin.Y), meshParams.orig.Z);
            var bmax = new RcVec3f(geomMax.X, geomMax.Y, geomMax.Z);

            RcConfig config = NavMeshBaker.CreateConfig(settings);
            RcBuilderResult tile = new RcBuilder().BuildTile(geom, config, bmin, bmax, tx, ty, new RcAtomicInteger(0), 1, false);
            return NavMeshBaker.CreateTile(tile, config, settings, links, linkRadius);
        }
    }
}
