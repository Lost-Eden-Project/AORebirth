namespace AORebirth.Tools.RDBDataExtractor
{
    using System;
    using System.IO;
    using System.Text.Json;
    using AODB;
    using AODB.Common.RDBObjects;
    using AORebirth.Core.GameData;

    /// <summary>
    /// Writes Playfields\{id}\LandControlMap.json from the client's LandControlMap (RDB 1000008): the 4 m tiles of the
    /// playfield where a land control tower may stand, one bit per tile (GameData.dll LandControlMap_t::IsTilePlaceAble
    /// 0x100085ae: row-major by z, rows padded to whole bytes, least significant bit first, 1 placeable).
    /// </summary>
    internal sealed class LandControlMapExporter
    {
        private const int RecordType = 1000008;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // The client's map has no siteTiles (schema 2, the site's playfield editor): leave the field out.
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly RdbController controller;
        private readonly string outputDirectory;

        internal LandControlMapExporter(RdbController controller, string outputDirectory)
        {
            this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
            this.outputDirectory = outputDirectory;
        }

        internal bool TryHasRecord(int playfieldId)
            => this.controller.RecordTypeToId.TryGetValue(RecordType, out var records) && records.ContainsKey(playfieldId);

        /// <summary>Writes the playfield's map; an existing file is skipped unless <paramref name="overwrite"/>.</summary>
        internal ExportFileCounts Export(int playfieldId, bool overwrite)
        {
            string folder = Path.Combine(this.outputDirectory, playfieldId.ToString());
            string path = Path.Combine(folder, GameDataPaths.LandControlMapFileName);
            if (!overwrite && File.Exists(path))
            {
                return new ExportFileCounts(0, 1);
            }

            LandControlMap map = this.controller.Get<LandControlMap>((ResourceTypeId)RecordType, playfieldId);
            if (map == null || !map.IsValid)
            {
                throw new InvalidOperationException("LandControlMap record " + playfieldId + " is missing or invalid.");
            }

            Directory.CreateDirectory(folder);
            var data = new LandControlMapData
            {
                SchemaVersion = LandControlMapData.SupportedSchemaVersion,
                RecordType = RecordType,
                RecordId = playfieldId,
                TileSize = LandControlMapData.TileSizeMetres,
                TilesX = map.TilesX,
                TilesZ = map.TilesZ,
                Bits = map.Bits,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOptions));
            return new ExportFileCounts(1, 0);
        }
    }
}
