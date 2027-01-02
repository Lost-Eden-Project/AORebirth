namespace AORebirth.World.Collision
{
    using System;
    using System.Numerics;

    /// <summary>
    /// One placed room's own floor height anywhere on its tiles: what the client tells stacked rooms apart by
    /// (<c>n3Room_t::IsPosInside</c>, N3 10011664, the lower bound: the floor of the room's own tile under the point, less
    /// 0.5). The heights are those its ground mesh is built on (<see cref="DungeonGroundMesher"/>), placed the same way.
    /// </summary>
    public sealed class DungeonRoomFloor
    {
        /// <summary>A point this far under the floor is still in the room, as the client has it.</summary>
        public const float Reach = 0.5f;

        // The map's own arrays and sizes, not the catalog: that also holds every room's model data.
        readonly byte[] _heights;
        readonly byte[] _tiles;
        readonly int _mapWidth;
        readonly int _mapHeight;
        readonly float _tileSize;
        readonly float _heightScale;
        readonly StyleRoomTemplate _template;
        readonly Vector3 _placed;
        readonly int _unrotate;
        readonly float _lowest;

        internal DungeonRoomFloor(int room, DungeonStyleCatalog catalog, StyleRoomTemplate template, Vector3 placed, int facing, float lowest)
        {
            Room = room;
            ArgumentNullException.ThrowIfNull(catalog);
            _heights = catalog.Gnda;
            _tiles = catalog.Dcga;
            _mapWidth = catalog.MapWidth;
            _mapHeight = catalog.MapHeight;
            _tileSize = catalog.TileSize;
            _heightScale = catalog.HeightScale;
            _template = template ?? throw new ArgumentNullException(nameof(template));
            _placed = placed;
            _unrotate = (4 - (facing & 3)) & 3;
            _lowest = lowest;
        }

        /// <summary>The room's cell index (<see cref="DungeonRoomBounds.Index"/>).</summary>
        public int Room { get; }

        /// <summary>The floor at <paramref name="position"/>'s x and z; false off the room's floor tiles.</summary>
        public bool TryHeightAt(Vector3 position, out float height)
        {
            height = 0f;
            float size = _tileSize;
            Vector3 local = DungeonRoomPlacer.RotateY(position - _placed, _unrotate);
            // The mesher's corner of the template rect is (-LocalOrigin * size - 1) in room space.
            float x = local.X + (_template.LocalOrigin.X * size) + 1f;
            float z = local.Z + (_template.LocalOrigin.Z * size) + 1f;
            int tileX = (int)MathF.Floor(x / size);
            int tileZ = (int)MathF.Floor(z / size);
            if (tileX < 0 || tileX >= _template.NumTilesX || tileZ < 0 || tileZ >= _template.NumTilesZ)
                return false;

            tileX += _template.TileMinX;
            tileZ += _template.TileMinZ;
            if (tileX < 0 || tileX >= _mapWidth || tileZ < 0 || tileZ >= _mapHeight)
                return false;
            int index = (tileZ * _mapWidth) + tileX;
            if (index >= _tiles.Length || (_tiles[index] & 0x7F) == 0)
                return false;

            height = DungeonCollisionBuilder.TileFloor(_heights, _mapWidth, _mapHeight, size, _heightScale,
                (size * _template.TileMinX) + x, (size * _template.TileMinZ) + z) - _lowest + _placed.Y;
            return true;
        }
    }
}
