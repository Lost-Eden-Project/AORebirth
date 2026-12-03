namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    using AORebirth.Core.GameData;

    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// The client's FightTypeAllowed_e, a district's suppression gas. Gamecode.dll
    /// N3Msg_HasVulnerableFightMode (0x10017052) decides who may be attacked from it.
    /// </summary>
    public enum FightMode
    {
        /// <summary>100% gas: no fighting.</summary>
        NoFight = 0,

        /// <summary>75% gas: players only when PvP-flagged.</summary>
        Normal = 1,

        /// <summary>25% gas: players of another side.</summary>
        Side = 2,

        /// <summary>5% gas: players of another organization.</summary>
        Organization = 3,

        /// <summary>0% gas: every player.</summary>
        All = 4,
    }

    /// <summary>
    /// Each zone's fight mode, from the playfield's Districts.json. A zone is an outdoor 40 m cell or an indoor room,
    /// which is what the client looks up (Gamecode.dll 0x1003e388: GetZoneInstanceID, then GetDistrictData).
    /// A planted tower site changes its district's mode at runtime (LandControlService): that override is consulted
    /// first, and its district never falls back to the uniform mode.
    /// </summary>
    public sealed class DistrictFightModes
    {
        /// <summary>The client's mode when a zone has no district.</summary>
        const FightMode UnknownDistrict = FightMode.Side;

        static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

        /// <summary>PvP grace on entering a land-control district (Gamecode.dll 0x1003ecff).</summary>
        public const int LandControlGraceSeconds = 60;

        /// <summary>PvP grace on entering any other district, or a zone with no district.</summary>
        public const int GraceSeconds = 15;

        readonly byte[]? _zoneToDistrict;
        readonly Dictionary<int, FightMode> _byDistrict;
        readonly HashSet<int> _landControl;
        readonly FightMode? _uniform;
        readonly Dictionary<string, int> _byName;
        readonly ConcurrentDictionary<int, FightMode> _overrides = new();

        /// <summary>No district data: everywhere is <see cref="FightMode.Normal"/>.</summary>
        public static DistrictFightModes None => new(null, new Dictionary<int, FightMode>(), [], FightMode.Normal, new Dictionary<string, int>());

        DistrictFightModes(byte[]? zoneToDistrict, Dictionary<int, FightMode> byDistrict, HashSet<int> landControl,
            FightMode? uniform, Dictionary<string, int> byName)
        {
            _zoneToDistrict = zoneToDistrict;
            _byDistrict = byDistrict;
            _landControl = landControl;
            _uniform = uniform;
            _byName = byName;
        }

        /// <summary>The district index named <paramref name="name"/> (Districts.json), for the tower sites.</summary>
        public bool TryGetDistrict(string name, out int district) => _byName.TryGetValue(name, out district);

        /// <summary>The district <paramref name="zone"/> lies in, or -1.</summary>
        public int DistrictAt(int zone) => _zoneToDistrict == null ? -1 : DistrictOf(zone);

        /// <summary>The district's own mode from the client's data, without a tower site's override.</summary>
        public FightMode BaseModeOf(int district)
            => _byDistrict.TryGetValue(district, out FightMode mode) ? mode : UnknownDistrict;

        /// <summary>
        /// Sets (or with null clears) a district's mode at runtime: a planted tower site's gas. Thread-safe; combat reads
        /// it on the tick.
        /// </summary>
        public void SetOverride(int district, FightMode? mode)
        {
            if (mode is FightMode value)
                _overrides[district] = value;
            else
                _overrides.TryRemove(district, out _);
        }

        /// <summary>The runtime override of a district, if any.</summary>
        public bool TryGetOverride(int district, out FightMode mode) => _overrides.TryGetValue(district, out mode);

        /// <summary>
        /// The mode in <paramref name="zone"/>. A playfield whose districts all share one mode has it everywhere,
        /// so rooms the server does not resolve still get the right one.
        /// </summary>
        public FightMode At(int zone)
        {
            if (!_overrides.IsEmpty && _overrides.TryGetValue(DistrictOf(zone), out FightMode overridden))
                return overridden;

            if (_uniform is FightMode uniform)
                return uniform;

            return _byDistrict.TryGetValue(DistrictOf(zone), out FightMode mode) ? mode : UnknownDistrict;
        }

        /// <summary>
        /// How long the PvP grace lasts on entering <paramref name="zone"/>: <see cref="LandControlGraceSeconds"/> in a
        /// district with a land-control level (DistrictData +0x44 above 0), else <see cref="GraceSeconds"/>.
        /// </summary>
        public int GraceSecondsAt(int zone)
            => _landControl.Contains(DistrictOf(zone)) ? LandControlGraceSeconds : GraceSeconds;

        int DistrictOf(int zone)
            => _zoneToDistrict is { } map ? (zone >= 0 && zone < map.Length ? map[zone] : -1) : zone;

        public static DistrictFightModes Load(string root, int playfieldId, IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            // The same file the district spawns read: the override folder's copy when it has one.
            string path = GameDataPaths.ResolveFile(root, GameDataPaths.PlayfieldDistrictsRelativePath(playfieldId));
            if (!File.Exists(path))
                return None;

            PlayfieldDistrictsData? data;
            try
            {
                data = JsonSerializer.Deserialize<PlayfieldDistrictsData>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Failed to read " + path);
                return None;
            }

            if (data?.Districts == null || data.Districts.Length == 0)
                return None;

            var byDistrict = new Dictionary<int, FightMode>(data.Districts.Length);
            var byName = new Dictionary<string, int>(StringComparer.Ordinal);
            var landControl = new HashSet<int>();
            FightMode? uniform = null;
            bool mixed = false;
            foreach (PlayfieldDistrictEntry district in data.Districts)
            {
                if (district == null)
                    continue;

                // The client clamps the mode into 0..4.
                var mode = (FightMode)Math.Clamp(district.FightMode, (int)FightMode.NoFight, (int)FightMode.All);
                byDistrict[district.DistrictIndex] = mode;
                if (!string.IsNullOrEmpty(district.Name))
                    byName.TryAdd(district.Name, district.DistrictIndex);
                if (district.LandControlMinLevel > 0)
                    landControl.Add(district.DistrictIndex);
                if (uniform == null)
                    uniform = mode;
                else if (uniform != mode)
                    mixed = true;
            }

            return new DistrictFightModes(data.ZoneToDistrictMap, byDistrict, landControl, mixed ? null : uniform, byName);
        }
    }
}
