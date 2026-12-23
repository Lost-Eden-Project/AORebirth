namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// When a site's daily suppression gas cycle starts (patch 18.8.15): the hour is fixed per group and the minute and
    /// second come from the controller's plant time; a Dynamic ("legacy") site starts at its exact plant time of day.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SiteTiming
    {
        Dynamic = 0,
        StaticUS = 1,
        StaticEurope = 2,
    }

    /// <summary>
    /// The item stat TowerType (388) of a tower item and its dynel: 1 the control tower, 2 a turret, 4 a guardian conductor,
    /// 5 the Anti-Aircraft Pulse Turret; 3 the DNA-Stunning Pulse Turret and 6 the Uncloak Pulse Turret (SimpleCharFullUpdate
    /// groups them with 5). A tower's body and stats are the NPC template of its item's NPC hash (NpcTemplates.json).
    /// </summary>
    public static class TowerTypes
    {
        public const int Controller = 1;
        public const int Turret = 2;
        public const int Conductor = 4;
        public const int PulseTurret = 5;
    }

    /// <summary>One tower site: a land-control district of a Rubi-Ka playfield (the client's PlayfieldDistrictInfo).</summary>
    public sealed class LandControlSite
    {
        public int PlayfieldId { get; init; }

        /// <summary>The site number players and bots know it by, 1..N per playfield.</summary>
        public int Site { get; init; }

        public string Name { get; init; } = string.Empty;

        /// <summary>The district's name in the playfield's Districts.json (the client's district, so the gas can be sent by name).</summary>
        public string District { get; init; } = string.Empty;

        /// <summary>The district's land-control level range (DistrictData +0x44/+0x48): every tower's QL must lie inside it.</summary>
        public int MinLevel { get; init; }

        public int MaxLevel { get; init; }

        public float CentreX { get; init; }

        public float CentreZ { get; init; }

        public SiteTiming Timing { get; init; }

        public bool Enabled { get; init; } = true;

        [JsonIgnore]
        public (int PlayfieldId, int Site) Key => (PlayfieldId, Site);

        public override string ToString() => PlayfieldId.ToString(CultureInfo.InvariantCulture) + "/" + Site.ToString(CultureInfo.InvariantCulture) + " " + Name;
    }

    /// <summary>A level band's personal tower limit: from <see cref="MinLevel"/> a character may own <see cref="Towers"/>.</summary>
    public sealed class PersonalTowerLimit
    {
        public int MinLevel { get; init; }

        public int Towers { get; init; }
    }

    /// <summary>
    /// The server's side of land control: everything the client does not decide. Times are whole units so a GameData
    /// author reads them at a glance. The gas cycle and penalty follow retail (patch 18.8.15, the tower bots' measured
    /// timings); the limits marked as such were Delmus's rulings where retail data does not exist.
    /// </summary>
    public sealed class LandControlRules
    {
        public static LandControlRules Disabled(string reason) => new() { DisabledReason = reason };

        [JsonIgnore]
        public string? DisabledReason { get; private init; }

        [JsonIgnore]
        public bool Enabled => DisabledReason == null;

        /// <summary>Hours of 75% gas from the cycle's start.</summary>
        public int GasClosedHours { get; init; } = 18;

        /// <summary>Hours of 25% gas (other sides may attack) after the 75%.</summary>
        public int GasSideHours { get; init; } = 5;

        /// <summary>Hours of 5% gas (everyone outside the owning organization may attack) to end the 24 hours.</summary>
        public int GasOrganizationHours { get; init; } = 1;

        /// <summary>UTC hour a StaticEurope site's 75% starts (its minute and second come from the plant time).</summary>
        public int StaticEuropeHourUtc { get; init; } = 20;

        /// <summary>UTC hour a StaticUS site's 75% starts.</summary>
        public int StaticUSHourUtc { get; init; } = 4;

        /// <summary>
        /// The attacking organization's own sites go to 25% (or stay lower) for at least this many hours after its last
        /// attack, ending on the next hour mark of each site's plant minute and second (so 1 to 2 hours).
        /// </summary>
        public int AttackPenaltyHours { get; init; } = 1;

        /// <summary>Hours a newly planted site is at 25% from its plant time, whatever its gas cycle says.</summary>
        public int PlantSideHours { get; init; } = 1;

        /// <summary>Minutes after a site is lost or abandoned before anyone may plant a controller there.</summary>
        public int ReplantDelayMinutes { get; init; } = 20;

        /// <summary>Minutes the organization that lost (or abandoned) a site waits before planting there again.</summary>
        public int LoserReplantDelayMinutes { get; init; } = 60;

        /// <summary>
        /// Hours, from the end of a site's 5% gas, during which its owners may terminate their own controller (retail:
        /// "only during the first hour after a 5% suppression gas period has ended").
        /// </summary>
        public int TerminateWindowHours { get; init; } = 1;

        /// <summary>Minutes the organization that terminated its controller may not plant one there again (retail: 2 hours).</summary>
        public int TerminatorReplantDelayMinutes { get; init; } = 120;

        /// <summary>Minutes no organization of the terminating organization's side may plant there (retail: 1 hour).</summary>
        public int TerminatorSideReplantDelayMinutes { get; init; } = 60;

        /// <summary>Most sites one organization holds at once.</summary>
        public int MaxSitesPerOrganization { get; init; } = 5;

        /// <summary>A controller is planted only by the organization's top this-many ranks (Delmus: top 3).</summary>
        public int ControllerTopRanks { get; init; } = 3;

        /// <summary>
        /// The first controller QL of each field type, I to VII (retail: 1-33, 34-81, 82-128, 129-176, 177-200, 201-225,
        /// 226+). An organization holds at most one field of each type.
        /// </summary>
        public IReadOnlyList<int> FieldTypeStartQualities { get; init; } = [1, 34, 82, 129, 177, 201, 226];

        /// <summary>Most towers (controller excluded) one site holds.</summary>
        public int MaxTowersPerSite { get; init; } = 60;

        /// <summary>Closest two towers may stand, centre to centre (Build2Close).</summary>
        public float MinTowerDistance { get; init; } = 15f;

        /// <summary>Radius of a tower's vicinity effect (the client's nearest-tower query uses 40 m).</summary>
        public float VicinityRadius { get; init; } = 40f;

        /// <summary>Most towers of one type (all conductors together) whose vicinity may overlap a new one's (retail text: "overlaps with 3 other effects").</summary>
        public int MaxOverlappingEffects { get; init; } = 3;

        /// <summary>How far from the site's controller a tower may be built.</summary>
        public float MaxDistanceFromController { get; init; } = 150f;

        /// <summary>Towers a character may own by level (character level, retail bands).</summary>
        public IReadOnlyList<PersonalTowerLimit> PersonalTowerLimits { get; init; } =
        [
            new() { MinLevel = 15, Towers = 1 },
            new() { MinLevel = 75, Towers = 2 },
            new() { MinLevel = 150, Towers = 3 },
            new() { MinLevel = 200, Towers = 4 },
        ];

        /// <summary>Tower health percents announced to the owners (retail: first attack, 75, 50, 25 and destroyed).</summary>
        public IReadOnlyList<int> HealthAnnouncePercents { get; init; } = [75, 50, 25];

        /// <summary>Minutes an attacker must go without attacking a site before its next attack is announced again.</summary>
        public int AttackAnnounceQuietMinutes { get; init; } = 60;

        /// <summary>Side XP bonus percent per controller the side owns (Delmus: 0.07).</summary>
        public double SideXpBonusPerController { get; init; } = 0.07;

        /// <summary>
        /// Extra percent of its maximum health a control tower regains per minute for every other tower standing on its site
        /// (retail: the controller heals faster with more towers; the number is the server's own). A tower's own
        /// regeneration is its NPC template's (HealDelta).
        /// </summary>
        public double ControllerRegenPercentPerStandingTower { get; init; } = 0.05;

        /// <summary>
        /// Percent a control tower's maximum health rises for every other tower standing on its site (retail capture
        /// 2026-12-03: controllers at 1.03, 1.12 and 1.21 times their lone health with 1, 4 and 7 towers).
        /// </summary>
        public int ControllerHealthPercentPerStandingTower { get; init; } = 3;

        /// <summary>Highest side XP bonus percent land control gives (retail: 10%).</summary>
        public double SideXpBonusMaxPercent { get; init; } = 10;

        /// <summary>Contracts (universal advantages) each controller allows.</summary>
        public int ContractsPerController { get; init; } = 3;

        /// <summary>The total QL of active contracts is at most this times the summed QL of the organization's controllers.</summary>
        public int ContractQualityPerControllerQuality { get; init; } = 2;

        /// <summary>Minutes before an installed contract (or a new member's contracts) takes effect (Delmus: 2 hours).</summary>
        public int ContractActivationMinutes { get; init; } = 120;

        [JsonIgnore]
        public TimeSpan ReplantDelay => TimeSpan.FromMinutes(ReplantDelayMinutes);
        [JsonIgnore]
        public TimeSpan LoserReplantDelay => TimeSpan.FromMinutes(LoserReplantDelayMinutes);
        [JsonIgnore]
        public TimeSpan TerminatorReplantDelay => TimeSpan.FromMinutes(TerminatorReplantDelayMinutes);
        [JsonIgnore]
        public TimeSpan TerminatorSideReplantDelay => TimeSpan.FromMinutes(TerminatorSideReplantDelayMinutes);
        [JsonIgnore]
        public TimeSpan ContractActivation => TimeSpan.FromMinutes(ContractActivationMinutes);
        [JsonIgnore]
        public TimeSpan AttackAnnounceQuiet => TimeSpan.FromMinutes(AttackAnnounceQuietMinutes);

        /// <summary>Towers a character of <paramref name="level"/> may own.</summary>
        public int PersonalTowerLimitFor(int level)
        {
            int towers = 0;
            foreach (PersonalTowerLimit band in PersonalTowerLimits)
                if (level >= band.MinLevel && band.Towers > towers)
                    towers = band.Towers;
            return towers;
        }

        /// <summary>The field type, 1 (I) and up, of a controller of <paramref name="quality"/>.</summary>
        public int FieldTypeOf(int quality)
        {
            int type = 1;
            for (int i = 1; i < FieldTypeStartQualities.Count; i++)
                if (quality >= FieldTypeStartQualities[i])
                    type = i + 1;
            return type;
        }

        /// <summary>Whether a member of stored rank <paramref name="rank"/> (0 the top) may plant a controller.</summary>
        public bool CanPlantController(Organizations.GoverningForm form, int rank, bool isLeader)
            => isLeader || form.SingleRank || rank < ControllerTopRanks;

        internal IReadOnlyList<string> Validate()
        {
            var problems = new List<string>();
            if (GasClosedHours < 0 || GasSideHours < 0 || GasOrganizationHours < 0 || GasClosedHours + GasSideHours + GasOrganizationHours != 24)
                problems.Add("GasClosedHours + GasSideHours + GasOrganizationHours must be 24, none negative.");
            if (StaticEuropeHourUtc is < 0 or > 23 || StaticUSHourUtc is < 0 or > 23) problems.Add("Static*HourUtc must be from 0 to 23.");
            if (AttackPenaltyHours < 0) problems.Add("AttackPenaltyHours must be 0 or more.");
            if (PlantSideHours is < 0 or > 24) problems.Add("PlantSideHours must be from 0 to 24.");
            if (ReplantDelayMinutes < 0 || LoserReplantDelayMinutes < 0 || TerminatorReplantDelayMinutes < 0 || TerminatorSideReplantDelayMinutes < 0)
                problems.Add("Replant delays must be 0 or more.");
            if (TerminateWindowHours < 0 || TerminateWindowHours > GasClosedHours) problems.Add("TerminateWindowHours must be from 0 to GasClosedHours.");
            if (MaxSitesPerOrganization < 1) problems.Add("MaxSitesPerOrganization must be 1 or more.");
            if (FieldTypeStartQualities.Count == 0 || FieldTypeStartQualities.Zip(FieldTypeStartQualities.Skip(1)).Any(p => p.Second <= p.First))
                problems.Add("FieldTypeStartQualities must be a rising list.");
            if (ControllerTopRanks < 1) problems.Add("ControllerTopRanks must be 1 or more.");
            if (MaxTowersPerSite is < 0 or > LandControlLimits.MaxTowersPerSiteCap) problems.Add("MaxTowersPerSite must be from 0 to " + LandControlLimits.MaxTowersPerSiteCap + ".");
            if (MinTowerDistance < 0f || VicinityRadius < 0f || MaxDistanceFromController <= 0f) problems.Add("Distances must not be negative.");
            if (MaxOverlappingEffects < 0) problems.Add("MaxOverlappingEffects must be 0 or more.");
            if (PersonalTowerLimits.Any(b => b.MinLevel < 1 || b.Towers < 0)) problems.Add("PersonalTowerLimits need MinLevel 1+ and Towers 0+.");
            if (HealthAnnouncePercents.Any(p => p is < 1 or > 99)) problems.Add("HealthAnnouncePercents must be from 1 to 99.");
            if (SideXpBonusPerController < 0 || SideXpBonusMaxPercent < 0) problems.Add("Side XP bonus values must be 0 or more.");
            if (ControllerRegenPercentPerStandingTower < 0) problems.Add("ControllerRegenPercentPerStandingTower must be 0 or more.");
            if (ControllerHealthPercentPerStandingTower is < 0 or > 100) problems.Add("ControllerHealthPercentPerStandingTower must be from 0 to 100.");
            if (ContractsPerController < 0 || ContractQualityPerControllerQuality < 0 || ContractActivationMinutes < 0)
                problems.Add("Contract values must be 0 or more.");
            return problems;
        }
    }

    /// <summary>Wire limits the data must respect.</summary>
    public static class LandControlLimits
    {
        /// <summary>A per-site cap no data may raise above (PlayfieldAllTowers carries every tower of a playfield).</summary>
        public const int MaxTowersPerSiteCap = 100;

        /// <summary>The organization contract container's slots (the client's NewInventory_t of 0x1E, Gamecode.dll 0x1002b03c).</summary>
        public const int ContractSlots = 30;
    }

    /// <summary>
    /// LandControl.json: the rules and the tower sites (the land-control districts of Rubi-Ka, with
    /// the site numbers and gas timing groups of retail). Swapped whole on reload; a file that fails keeps the old data
    /// and reports why. Without the file, land control is off.
    /// </summary>
    public sealed class LandControlCatalog
    {
        public const string ReloadName = "LandControl";

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        readonly string _root;
        volatile Snapshot _data = Snapshot.Empty(LandControlRules.Disabled("not loaded"));

        public LandControlCatalog(IGameData gameData, IZoneLogger logger)
            : this((gameData ?? throw new ArgumentNullException(nameof(gameData))).RootPath)
        {
            ArgumentNullException.ThrowIfNull(logger);
            foreach (string problem in LoadProblems)
                logger.Warn("Land control: " + problem);
            logger.Info(Rules.Enabled
                ? "Land control sites=" + _data.Sites.Count + " playfields=" + _data.ByPlayfield.Count
                : "Land control disabled: " + Rules.DisabledReason);
        }

        public LandControlCatalog(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            _root = gameDataRoot;
            LoadProblems = Reload().Problems;
        }

        /// <summary>Data for tests: no file.</summary>
        internal LandControlCatalog(LandControlRules rules, IEnumerable<LandControlSite> sites,
            IReadOnlyDictionary<int, LandControlMapData>? maps = null)
        {
            _root = string.Empty;
            _data = Snapshot.Create(rules, sites) with { Maps = maps ?? new Dictionary<int, LandControlMapData>() };
            LoadProblems = [];
        }

        public IReadOnlyList<string> LoadProblems { get; }

        public LandControlRules Rules => _data.Rules;

        public bool Enabled => _data.Rules.Enabled;

        public IEnumerable<LandControlSite> Sites => _data.Sites.Values;

        public bool TryGetSite(int playfieldId, int site, out LandControlSite definition)
            => _data.Sites.TryGetValue((playfieldId, site), out definition!);

        /// <summary>The sites of one playfield, by site number.</summary>
        public IReadOnlyList<LandControlSite> SitesOn(int playfieldId)
            => _data.ByPlayfield.TryGetValue(playfieldId, out IReadOnlyList<LandControlSite>? sites) ? sites : [];

        /// <summary>The site whose district is <paramref name="district"/> (the district's name) on the playfield.</summary>
        public bool TryGetSiteByDistrict(int playfieldId, string district, out LandControlSite site)
        {
            site = null!;
            foreach (LandControlSite candidate in SitesOn(playfieldId))
                if (string.Equals(candidate.District, district, StringComparison.Ordinal))
                {
                    site = candidate;
                    return true;
                }

            return false;
        }

        /// <summary>A playfield's name as LandControl.json gives it, for announcements; null when it gives none.</summary>
        public string? PlayfieldName(int playfieldId)
            => _data.PlayfieldNames.TryGetValue(playfieldId, out string? name) && !string.IsNullOrEmpty(name) ? name : null;

        public event Action? Reloaded;

        /// <summary>Reads the file again. Off the playfield tick.</summary>
        public GameDataReloadResult Reload()
        {
            var problems = new List<string>();
            try
            {
                Snapshot loaded = Load(_root, problems);
                _data = loaded;
                Reloaded?.Invoke();
                return new GameDataReloadResult(ReloadName, true, loaded.Sites.Count, problems);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException or ArgumentException)
            {
                problems.Add(exception.Message);
                return new GameDataReloadResult(ReloadName, false, _data.Sites.Count, problems);
            }
        }

        static Snapshot Load(string root, List<string> problems)
        {
            string path = GameDataPaths.ResolveFile(root, GameDataPaths.LandControlFileName);
            if (!File.Exists(path))
                return Snapshot.Empty(LandControlRules.Disabled(GameDataPaths.LandControlFileName + " is missing."));
            LandControlFile file = JsonSerializer.Deserialize<LandControlFile>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException(GameDataPaths.LandControlFileName + " is empty.");
            LandControlRules rules = file.Rules ?? new LandControlRules();
            IReadOnlyList<string> ruleProblems = rules.Validate();
            if (ruleProblems.Count > 0)
                throw new InvalidDataException(GameDataPaths.LandControlFileName + ": " + string.Join(" ", ruleProblems));
            if (!file.Enabled)
                return Snapshot.Empty(LandControlRules.Disabled(GameDataPaths.LandControlFileName + " has Enabled false."));

            var sites = new List<LandControlSite>();
            var seen = new HashSet<(int, int)>();
            foreach (LandControlSite site in file.Sites ?? [])
            {
                string where = GameDataPaths.LandControlFileName + " site " + site;
                if (site.PlayfieldId <= 0 || site.Site <= 0 || string.IsNullOrWhiteSpace(site.District))
                {
                    problems.Add(where + ": needs PlayfieldId, Site and District.");
                    continue;
                }

                if (site.MinLevel < 1 || site.MaxLevel < site.MinLevel)
                {
                    problems.Add(where + ": needs 1 <= MinLevel <= MaxLevel.");
                    continue;
                }

                if (!seen.Add(site.Key))
                {
                    problems.Add(where + ": duplicate site.");
                    continue;
                }

                sites.Add(site);
            }

            return Snapshot.Create(rules, sites, file.PlayfieldNames) with { Maps = LoadMaps(root, sites, problems) };
        }

        /// <summary>
        /// Each site playfield's LandControlMap.json (RDBDataExtractor, RDB 1000008, or the site's playfield editor), where
        /// one exists. A playfield without one places towers anywhere in its sites' districts; one with siteTiles (schema 2)
        /// says which site each tile belongs to.
        /// </summary>
        static Dictionary<int, LandControlMapData> LoadMaps(string root, IEnumerable<LandControlSite> sites, List<string> problems)
        {
            var maps = new Dictionary<int, LandControlMapData>();
            foreach (int playfieldId in sites.Select(s => s.PlayfieldId).Distinct())
            {
                string path = GameDataPaths.ResolveFile(root, GameDataPaths.PlayfieldLandControlMapRelativePath(playfieldId));
                if (!File.Exists(path))
                    continue;
                LandControlMapData? map = JsonSerializer.Deserialize<LandControlMapData>(File.ReadAllText(path), JsonOptions);
                if (map == null || !map.IsValid)
                {
                    problems.Add(path + ": not a valid land control map; towers there are placed by district only.");
                    continue;
                }

                if (map.SiteTiles != null)
                    ApplyTileSites(path, map, sites.Where(s => s.PlayfieldId == playfieldId).Select(s => s.Site).ToHashSet(), problems);
                maps[playfieldId] = map;
            }

            return maps;
        }

        /// <summary>
        /// Schema 2's siteTiles: decoded (never more than one byte per tile), checked against Bits, and handed to the map. A
        /// tile naming a site the playfield has no row for is made unplaceable. A layer that fails a check is dropped, so the
        /// map places as schema 1 (sites by district).
        /// </summary>
        static void ApplyTileSites(string path, LandControlMapData map, IReadOnlySet<int> siteNumbers, List<string> problems)
        {
            int expected = map.TilesX * map.TilesZ;
            var tiles = new byte[expected + 1];
            int read = 0;
            try
            {
                using var gzip = new GZipStream(new MemoryStream(map.SiteTiles!), CompressionMode.Decompress);
                for (int n; read < tiles.Length && (n = gzip.Read(tiles, read, tiles.Length - read)) > 0;)
                    read += n;
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                problems.Add(path + ": siteTiles is not gzip (" + exception.Message + "); towers there are placed by district.");
                return;
            }

            if (read != expected)
            {
                problems.Add(path + ": siteTiles holds " + (read > expected ? "more than " + expected : read.ToString(CultureInfo.InvariantCulture))
                    + " bytes, not tilesX * tilesZ = " + expected + "; towers there are placed by district.");
                return;
            }

            Array.Resize(ref tiles, expected);
            int rowBytes = map.RowBytes;
            for (int z = 0, i = 0; z < map.TilesZ; z++)
                for (int x = 0; x < map.TilesX; x++, i++)
                    if ((tiles[i] != 0) != ((map.Bits[z * rowBytes + (x >> 3)] & (1 << (x & 7))) != 0))
                    {
                        problems.Add(path + ": siteTiles and bits disagree at tile (" + x + ", " + z + "); towers there are placed by district.");
                        return;
                    }

            var unknown = new SortedDictionary<int, int>();
            for (int z = 0, i = 0; z < map.TilesZ; z++)
                for (int x = 0; x < map.TilesX; x++, i++)
                    if (tiles[i] != 0 && !siteNumbers.Contains(tiles[i]))
                    {
                        unknown[tiles[i]] = unknown.GetValueOrDefault(tiles[i]) + 1;
                        tiles[i] = 0;
                        map.Bits[z * rowBytes + (x >> 3)] &= (byte)~(1 << (x & 7));
                    }

            foreach ((int site, int count) in unknown)
                problems.Add(path + ": " + count + " tiles name site " + site + ", which has no Sites row for playfield "
                    + map.RecordId + "; no tower may stand on them.");
            map.SetTileSites(tiles);
        }

        /// <summary>
        /// Whether a tower may stand at (<paramref name="x"/>, <paramref name="z"/>) on the playfield: on a placeable tile of
        /// the client's land control map. True where the playfield has no map.
        /// </summary>
        public bool CanPlaceTowerAt(int playfieldId, float x, float z)
            => !_data.Maps.TryGetValue(playfieldId, out LandControlMapData? map) || map.CanPlaceAt(x, z);

        /// <summary>
        /// The site whose painted tiles (LandControlMap.json siteTiles) cover (<paramref name="x"/>, <paramref name="z"/>);
        /// false where the playfield's map has no tile sites or the tile belongs to no site.
        /// </summary>
        public bool TryGetSiteAt(int playfieldId, float x, float z, out LandControlSite site)
        {
            site = null!;
            Snapshot data = _data;
            return data.Maps.TryGetValue(playfieldId, out LandControlMapData? map) && map.SiteAt(x, z) is int number and > 0
                && data.Sites.TryGetValue((playfieldId, number), out site!);
        }

        sealed record Snapshot(
            LandControlRules Rules,
            IReadOnlyDictionary<(int, int), LandControlSite> Sites,
            IReadOnlyDictionary<int, IReadOnlyList<LandControlSite>> ByPlayfield,
            IReadOnlyDictionary<int, string> PlayfieldNames)
        {
            /// <summary>The client's land control maps by playfield.</summary>
            public IReadOnlyDictionary<int, LandControlMapData> Maps { get; init; } = new Dictionary<int, LandControlMapData>();

            public static Snapshot Empty(LandControlRules rules)
                => new(rules, new Dictionary<(int, int), LandControlSite>(), new Dictionary<int, IReadOnlyList<LandControlSite>>(),
                    new Dictionary<int, string>());

            public static Snapshot Create(LandControlRules rules, IEnumerable<LandControlSite> sites,
                IReadOnlyDictionary<int, string>? playfieldNames = null)
            {
                Dictionary<(int, int), LandControlSite> byKey = sites.ToDictionary(s => s.Key);
                Dictionary<int, IReadOnlyList<LandControlSite>> byPlayfield = byKey.Values.GroupBy(s => s.PlayfieldId)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<LandControlSite>)g.OrderBy(s => s.Site).ToArray());
                return new Snapshot(rules, byKey, byPlayfield, playfieldNames ?? new Dictionary<int, string>());
            }
        }

        public sealed class LandControlFile
        {
            public bool Enabled { get; set; } = true;

            public LandControlRules? Rules { get; set; }

            public List<LandControlSite>? Sites { get; set; }

            /// <summary>Playfield names for announcements ("Avalon"), by playfield id.</summary>
            public Dictionary<int, string>? PlayfieldNames { get; set; }
        }
    }

    public sealed class LandControlReload(LandControlCatalog catalog) : IReloadableGameData
    {
        public string Name => LandControlCatalog.ReloadName;

        public IReadOnlyList<string> Files => [GameDataPaths.LandControlFileName];

        public GameDataReloadResult Reload() => catalog.Reload();
    }
}
