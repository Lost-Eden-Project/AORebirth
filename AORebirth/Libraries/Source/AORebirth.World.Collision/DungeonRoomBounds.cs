namespace AORebirth.World.Collision
{
    using System;
    using System.Numerics;

    /// <summary>
    /// World AABB for one placed dungeon room (static Rooms.json or ACG Place), and, when the style's tile map is known,
    /// the room's own floor tiles (its footprint). An L- or U-shaped hall's box takes in whole side rooms; its footprint
    /// does not.
    /// </summary>
    public readonly struct DungeonRoomBounds
    {
        /// <summary>A point this close (units) to one of the room's floor tiles stands on it: doorways and tile edges.</summary>
        public const float FootprintTolerance = 0.25f;

        readonly bool[]? _tiles;
        readonly int _tilesX;
        readonly int _tilesZ;
        readonly Vector3 _placed;
        readonly int _unrotate;
        readonly float _startX;
        readonly float _startZ;
        readonly float _tileSize;

        public DungeonRoomBounds(int index, Vector3 min, Vector3 max)
        {
            if (max.X < min.X || max.Y < min.Y || max.Z < min.Z)
                throw new ArgumentOutOfRangeException(nameof(max), "Room AABB is inverted.");

            Index = index;
            Min = min;
            Max = max;
            Vector3 size = max - min;
            Volume = Math.Max(size.X, 0.001f) * Math.Max(size.Y, 0.001f) * Math.Max(size.Z, 0.001f);
            _tiles = null;
            _tilesX = 0;
            _tilesZ = 0;
            _placed = default;
            _unrotate = 0;
            _startX = 0f;
            _startZ = 0f;
            _tileSize = 0f;
        }

        DungeonRoomBounds(
            int index,
            Vector3 min,
            Vector3 max,
            bool[] tiles,
            int tilesX,
            int tilesZ,
            Vector3 placed,
            int facing,
            float startX,
            float startZ,
            float tileSize)
            : this(index, min, max)
        {
            _tiles = tiles;
            _tilesX = tilesX;
            _tilesZ = tilesZ;
            _placed = placed;
            _unrotate = (4 - (facing & 3)) & 3;
            _startX = startX;
            _startZ = startZ;
            _tileSize = tileSize;
        }

        public int Index { get; }

        public Vector3 Min { get; }

        public Vector3 Max { get; }

        public float Volume { get; }

        /// <summary>The room knows its own floor tiles (built from a style tile map); otherwise only its box.</summary>
        public bool HasFootprint => _tiles != null;

        /// <summary>
        /// <paramref name="position"/> is over one of the room's own floor tiles, or within
        /// <see cref="FootprintTolerance"/> of one, in XZ (height is the box's business). False without a footprint.
        /// </summary>
        public bool OnFootprint(Vector3 position)
        {
            if (_tiles == null)
                return false;

            Vector3 local = DungeonRoomPlacer.RotateY(position - _placed, _unrotate);
            float fx = (local.X - _startX) / _tileSize;
            float fz = (local.Z - _startZ) / _tileSize;
            float margin = FootprintTolerance / _tileSize;
            int x0 = Math.Max(0, (int)MathF.Floor(fx - margin));
            int x1 = Math.Min(_tilesX - 1, (int)MathF.Floor(fx + margin));
            int z0 = Math.Max(0, (int)MathF.Floor(fz - margin));
            int z1 = Math.Min(_tilesZ - 1, (int)MathF.Floor(fz + margin));
            for (int z = z0; z <= z1; z++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (_tiles[(z * _tilesX) + x])
                        return true;
                }
            }

            return false;
        }

        public bool Contains(Vector3 position)
            => position.X >= Min.X
                && position.X <= Max.X
                && position.Y >= Min.Y
                && position.Y <= Max.Y
                && position.Z >= Min.Z
                && position.Z <= Max.Z;

        public float DistanceSquared(Vector3 position)
        {
            float dx = 0f;
            if (position.X < Min.X)
                dx = Min.X - position.X;
            else if (position.X > Max.X)
                dx = position.X - Max.X;

            float dy = 0f;
            if (position.Y < Min.Y)
                dy = Min.Y - position.Y;
            else if (position.Y > Max.Y)
                dy = position.Y - Max.Y;

            float dz = 0f;
            if (position.Z < Min.Z)
                dz = Min.Z - position.Z;
            else if (position.Z > Max.Z)
                dz = position.Z - Max.Z;

            return (dx * dx) + (dy * dy) + (dz * dz);
        }

        public static DungeonRoomBounds FromPlaced(
            int index,
            StyleRoomTemplate template,
            Vector3 placed,
            int facing,
            float tileSize,
            float floorHeight)
            => FromPlaced(index, template, placed, facing, tileSize, floorHeight, dcga: null, mapWidth: 0, mapHeight: 0);

        /// <summary>
        /// The placed room's box and, from the style's DCGA tile map, its footprint: the tiles of its template rect the
        /// ground mesh is built on (<see cref="DungeonGroundMesher"/>: <c>(dcga &amp; 0x7F) != 0</c>), placed the same way.
        /// No footprint without a tile map or when the rect holds no floor tile.
        /// </summary>
        public static DungeonRoomBounds FromPlaced(
            int index,
            StyleRoomTemplate template,
            Vector3 placed,
            int facing,
            float tileSize,
            float floorHeight,
            byte[]? dcga,
            int mapWidth,
            int mapHeight)
        {
            ArgumentNullException.ThrowIfNull(template);
            if (tileSize <= 0f)
                tileSize = 2f;

            float startX = -template.LocalOrigin.X * tileSize - 1f;
            float startZ = -template.LocalOrigin.Z * tileSize - 1f;
            float endX = startX + (template.NumTilesX * tileSize);
            float endZ = startZ + (template.NumTilesZ * tileSize);

            Vector3 c0 = PlaceCorner(startX, startZ, placed, facing);
            Vector3 c1 = PlaceCorner(endX, startZ, placed, facing);
            Vector3 c2 = PlaceCorner(endX, endZ, placed, facing);
            Vector3 c3 = PlaceCorner(startX, endZ, placed, facing);

            float minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
            float maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
            float minZ = MathF.Min(MathF.Min(c0.Z, c1.Z), MathF.Min(c2.Z, c3.Z));
            float maxZ = MathF.Max(MathF.Max(c0.Z, c1.Z), MathF.Max(c2.Z, c3.Z));

            float yExtent = floorHeight > 0f ? floorHeight : Math.Max(16f, tileSize * 8f);
            var min = new Vector3(minX, placed.Y - 1f, minZ);
            var max = new Vector3(maxX, placed.Y + yExtent, maxZ);
            bool[]? tiles = Footprint(template, dcga, mapWidth, mapHeight);
            return tiles == null
                ? new DungeonRoomBounds(index, min, max)
                : new DungeonRoomBounds(index, min, max, tiles, template.NumTilesX, template.NumTilesZ, placed, facing, startX, startZ, tileSize);
        }

        static bool[]? Footprint(StyleRoomTemplate template, byte[]? dcga, int mapWidth, int mapHeight)
        {
            if (dcga == null || dcga.Length == 0 || mapWidth <= 0 || mapHeight <= 0)
                return null;

            var tiles = new bool[template.NumTilesX * template.NumTilesZ];
            bool any = false;
            for (int localZ = 0; localZ < template.NumTilesZ; localZ++)
            {
                int z = template.TileMinZ + localZ;
                if (z < 0 || z >= mapHeight)
                    continue;
                for (int localX = 0; localX < template.NumTilesX; localX++)
                {
                    int x = template.TileMinX + localX;
                    if (x < 0 || x >= mapWidth)
                        continue;
                    int i = (z * mapWidth) + x;
                    if (i < dcga.Length && (dcga[i] & 0x7F) != 0)
                    {
                        tiles[(localZ * template.NumTilesX) + localX] = true;
                        any = true;
                    }
                }
            }

            return any ? tiles : null;
        }

        static Vector3 PlaceCorner(float localX, float localZ, Vector3 placed, int facing)
            => placed + DungeonRoomPlacer.RotateY(new Vector3(localX, 0f, localZ), facing);
    }
}
