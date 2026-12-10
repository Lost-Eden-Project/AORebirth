namespace AORebirth.Core.GameData
{
    using System;

    /// <summary>
    /// Contract for GameData\Playfields\{id}\LandControlMap.json, written by RDBDataExtractor from the client's
    /// LandControlMap (RDB 1000008): where on the playfield a land control tower may stand. The playfield is cut into
    /// <see cref="TileSize"/> m tiles from (0, 0); <see cref="Bits"/> holds one bit per tile, row-major by z, each row padded
    /// to whole bytes, least significant bit first; 1 is placeable (GameData.dll LandControlMap_t 0x100085ae/0x100085fc).
    /// Schema 2 (the site's playfield editor) adds <see cref="SiteTiles"/>: which tower site each tile belongs to.
    /// </summary>
    public sealed class LandControlMapData
    {
        public const int SupportedSchemaVersion = 1;

        /// <summary>The schema version that carries <see cref="SiteTiles"/>.</summary>
        public const int SiteTilesSchemaVersion = 2;

        /// <summary>The highest site number a tile can name (0 is no site; 255 is not used).</summary>
        public const int MaxTileSite = 254;

        byte[] tileSites;

        /// <summary>The client's tile edge in metres (CanPlaceInTileAt divides the position by 4).</summary>
        public const float TileSizeMetres = 4f;

        public int SchemaVersion { get; set; }

        public int RecordType { get; set; }

        public int RecordId { get; set; }

        public float TileSize { get; set; } = TileSizeMetres;

        public int TilesX { get; set; }

        public int TilesZ { get; set; }

        public byte[] Bits { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Schema 2: gzip of one byte per tile, row-major by z, no row padding (<see cref="TilesX"/> * <see cref="TilesZ"/>
        /// bytes): the number of the tower site the tile belongs to, 0 none. <see cref="Bits"/> is (SiteTiles != 0). Null in
        /// schema 1, where a tower's site is its district's. The loader decodes it and hands the bytes to <see cref="SetTileSites"/>.
        /// </summary>
        public byte[] SiteTiles { get; set; }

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

        /// <summary>
        /// The decoded <see cref="SiteTiles"/>, checked by the loader (one byte per tile); null drops them, so sites come from
        /// districts again.
        /// </summary>
        public void SetTileSites(byte[] sites)
        {
            if (sites != null && (!IsValid || sites.Length != TilesX * TilesZ))
                throw new ArgumentException("Tile sites need one byte per tile of a valid map.", nameof(sites));
            tileSites = sites;
        }

        /// <summary>Whether the map says which site each tile belongs to (<see cref="SetTileSites"/>).</summary>
        public bool HasTileSites() => tileSites != null;

        /// <summary>
        /// The site number of the tile under world (<paramref name="x"/>, <paramref name="z"/>): 0 off the map, on a tile of no
        /// site, or without tile sites.
        /// </summary>
        public int SiteAt(float x, float z)
        {
            if (tileSites == null || !IsValid || x < 0 || z < 0 || x >= TilesX * TileSize || z >= TilesZ * TileSize)
                return 0;
            return tileSites[(int)(z / TileSize) * TilesX + (int)(x / TileSize)];
        }
    }
}
