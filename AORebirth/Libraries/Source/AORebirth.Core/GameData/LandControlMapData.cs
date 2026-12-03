namespace AORebirth.Core.GameData
{
    using System;

    /// <summary>
    /// Contract for GameData\Playfields\{id}\LandControlMap.json, written by RDBDataExtractor from the client's
    /// LandControlMap (RDB 1000008): where on the playfield a land control tower may stand. The playfield is cut into
    /// <see cref="TileSize"/> m tiles from (0, 0); <see cref="Bits"/> holds one bit per tile, row-major by z, each row padded
    /// to whole bytes, least significant bit first; 1 is placeable (GameData.dll LandControlMap_t 0x100085ae/0x100085fc).
    /// </summary>
    public sealed class LandControlMapData
    {
        public const int SupportedSchemaVersion = 1;

        /// <summary>The client's tile edge in metres (CanPlaceInTileAt divides the position by 4).</summary>
        public const float TileSizeMetres = 4f;

        public int SchemaVersion { get; set; }

        public int RecordType { get; set; }

        public int RecordId { get; set; }

        public float TileSize { get; set; } = TileSizeMetres;

        public int TilesX { get; set; }

        public int TilesZ { get; set; }

        public byte[] Bits { get; set; } = Array.Empty<byte>();

        public int RowBytes => (TilesX + 7) >> 3;

        public bool IsValid => TilesX > 0 && TilesZ > 0 && TileSize > 0 && Bits != null && Bits.Length == RowBytes * TilesZ;

        /// <summary>Whether tile (<paramref name="tileX"/>, <paramref name="tileZ"/>) is placeable; false off the map.</summary>
        public bool IsTilePlaceable(int tileX, int tileZ)
            => IsValid && tileX >= 0 && tileZ >= 0 && tileX < TilesX && tileZ < TilesZ
                && (Bits[tileZ * RowBytes + (tileX >> 3)] & (1 << (tileX & 7))) != 0;

        /// <summary>
        /// Whether a tower may stand at world (<paramref name="x"/>, <paramref name="z"/>): the tile under it is placeable
        /// (CanPlaceInTileAt: off the map is not; the position is truncated to its tile).
        /// </summary>
        public bool CanPlaceAt(float x, float z)
        {
            if (!IsValid || x < 0 || z < 0 || x >= TilesX * TileSize || z >= TilesZ * TileSize)
                return false;
            return IsTilePlaceable((int)(x / TileSize), (int)(z / TileSize));
        }
    }
}
