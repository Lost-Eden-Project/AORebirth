namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.GameData;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// CityRaidLandings.json: where an alien raid lands, per city controller, as a world position. A controller not listed
    /// keeps the landing of its raid director's NPC script. The file is its own reload, so a module sets a landing by
    /// writing it to the GameData override folder and reloading <see cref="ReloadName"/>; a running raid keeps the landing
    /// it started with. A file that fails keeps the old landings; no file means none.
    /// </summary>
    public sealed class CityRaidLandings
    {
        public const string ReloadName = "CityRaidLandings";
        public const string FileName = "CityRaidLandings.json";

        /// <summary>The raid director script's Vector3 parameter a landing replaces: an offset from the controller.</summary>
        public const string ScriptParameter = "Landing";

        readonly string _root;
        readonly CityCatalog _cities;
        volatile Dictionary<(int PlayfieldId, int Index), Vector3> _landings = new();

        internal CityRaidLandings(string gameDataRoot, CityCatalog cities)
        {
            _root = gameDataRoot;
            _cities = cities;
        }

        public bool TryGet(int playfieldId, int controllerIndex, out Vector3 landing)
            => _landings.TryGetValue((playfieldId, controllerIndex), out landing!);

        /// <summary>Reads the file again and swaps it in whole. Off the playfield tick.</summary>
        public GameDataReloadResult Reload()
        {
            var problems = new List<string>();
            try
            {
                string path = GameDataPaths.ResolveFile(_root, FileName);
                Dictionary<(int, int), Vector3> loaded = File.Exists(path) ? Parse(File.ReadAllText(path), problems) : new();
                _landings = loaded;
                return new GameDataReloadResult(ReloadName, true, loaded.Count, problems);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException)
            {
                problems.Add(FileName + ": " + exception.Message);
                return new GameDataReloadResult(ReloadName, false, _landings.Count, problems);
            }
        }

        Dictionary<(int, int), Vector3> Parse(string json, List<string> problems)
        {
            LandingsFile file = JsonSerializer.Deserialize<LandingsFile>(json, CityCatalog.JsonOptions)
                ?? throw new InvalidDataException("the file is empty.");
            var landings = new Dictionary<(int, int), Vector3>();
            foreach (LandingRow? row in file.Landings ?? [])
            {
                if (row == null)
                    throw new InvalidDataException("a landing is null.");
                string where = "playfield " + row.PlayfieldId + " controller " + row.Index;
                if (!float.IsFinite(row.X) || !float.IsFinite(row.Y) || !float.IsFinite(row.Z))
                    throw new InvalidDataException(where + ": the position must be finite.");
                if (!landings.TryAdd((row.PlayfieldId, row.Index), new Vector3(row.X, row.Y, row.Z)))
                    throw new InvalidDataException(where + " is listed twice.");
                if (_cities.Enabled && !_cities.TryGetController(row.PlayfieldId, row.Index, out _))
                    problems.Add(FileName + ": " + where + " is not a city controller for sale; its landing is unused.");
            }

            return landings;
        }

        /// <summary>CityRaidLandings.json.</summary>
        public sealed class LandingsFile
        {
            public List<LandingRow>? Landings { get; set; }
        }

        /// <summary>One controller's landing: its playfield and index as in CityControllers.json, and a world position.</summary>
        public sealed class LandingRow
        {
            public required int PlayfieldId { get; set; }
            public required int Index { get; set; }
            public required float X { get; set; }
            public required float Y { get; set; }
            public required float Z { get; set; }
        }
    }

    /// <summary>The CityRaidLandings reload: CityRaidLandings.json.</summary>
    public sealed class CityRaidLandingsReload(CityCatalog catalog) : IReloadableGameData
    {
        public string Name => CityRaidLandings.ReloadName;

        public IReadOnlyList<string> Files { get; } = [CityRaidLandings.FileName];

        public GameDataReloadResult Reload() => catalog.RaidLandings.Reload();
    }
}
