namespace ZoneEngine_New.Core.Quests.Dungeons
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    using AORebirth.Modules.Content;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A generated dungeon layout: the generator the client builds the building from and the ACG entrance identity it
    /// is sent under, the generator blob that keys caches, the arrival point, the seed it came from (door states roll
    /// from it), the style's doors (null when the style has none configured) and the mission's resolved population
    /// and objective.
    /// </summary>
    public sealed record DungeonLayout(AcgBuildingGenerator Generator, Identity Entrance, byte[] GeneratorPayload, Vector3 Spawn, int Seed, DungeonDoorStyle? Doors)
    {
        public IReadOnlyList<AORebirth.DungeonGenerator.DungeonFloorTransition> FloorTransitions { get; init; } = [];

        /// <summary>Arrival heading, facing into the entrance room away from the way-in door.</summary>
        public AORebirth.Core.Vector.Quaternion SpawnHeading { get; init; } = YawHeading(0f);

        internal static AORebirth.Core.Vector.Quaternion YawHeading(float yawRadians)
            => new(0, MathF.Sin(yawRadians * 0.5f), 0, MathF.Cos(yawRadians * 0.5f));
        public int? BossRoomIndex { get; init; }

        /// <summary>How many of the rooms farthest from the entrance the objective may stand in; 1: the farthest.</summary>
        public int ObjectiveRoomChoices { get; init; } = 1;

        public DungeonPopulationBlock Population { get; init; } = new();

        /// <summary>The mission's resolved objective block: the objective NPC's extra features.</summary>
        public DungeonObjectiveBlock Objective { get; init; } = new();

        /// <summary>The accepted team mission's boss (<see cref="QuestDungeonParameters.TeamBoss"/>); null: none.</summary>
        public MissionNpcObjectiveBinding? TeamBoss { get; init; }

        /// <summary>Rows every NPC corpse in the dungeon rolls besides its template's own table; empty: none.</summary>
        public IReadOnlyList<Mobs.MobItemTableEntry> MobLoot { get; init; } = [];
    }

    /// <summary>GameData/DungeonDoorStyles.json for one ACG style: door item templates and spawn-state chances.</summary>
    public sealed record DungeonDoorStyle(int DoorTemplate, int ExitTemplate, int OpenChancePercent, int LockedChancePercent);

    /// <summary>
    /// DungeonGeneration.json TokenReward as written: the sided token items by item hash (1 Clan, 2 Omni) and the
    /// reward-chance line. The generator resolves the hashes against ItemTemplates.json into a
    /// <see cref="MissionTokenRewardPolicy"/>.
    /// </summary>
    public sealed class MissionTokenRewardSetting
    {
        public Dictionary<int, string> SidedItems { get; set; } = [];
        public int ItemQuality { get; set; }

        /// <summary>The reward-chance line; {0} is the chance in percent (a composite format string).</summary>
        public string FeedbackText { get; set; } = string.Empty;

        /// <summary>The policy with each side's hash resolved to its single template id; null with the reason when it cannot be.</summary>
        internal MissionTokenRewardPolicy? Resolve(IGameData gameData, out string? problem)
        {
            problem = null;
            var items = new Dictionary<int, int>();
            foreach ((int side, string hash) in SidedItems ?? [])
            {
                HashInstance? family = gameData.ItemFamilies.FirstOrDefault(f => string.Equals(f.Hash, hash, StringComparison.Ordinal));
                if (family == null || family.TemplateIds.Length != 1)
                {
                    problem = "TokenReward.SidedItems[" + side + "] = " + hash + " is not a single-template item hash in ItemTemplates.json";
                    return null;
                }
                items[side] = family.TemplateIds[0];
            }
            var policy = new MissionTokenRewardPolicy
            {
                SidedItems = items, ItemQuality = ItemQuality,
                FeedbackText = FeedbackText
            };
            if (!policy.IsValid || policy.FormatFeedback(0) == null)
            {
                problem = "TokenReward needs one Clan (1) and one Omni (2) hash, a positive ItemQuality and a FeedbackText format with {0}";
                return null;
            }
            return policy;
        }
    }

    /// <summary>
    /// Mission reward-roll content frozen with each newly accepted dungeon: the sided token template ids and the
    /// reward-chance line.
    /// </summary>
    public sealed class MissionTokenRewardPolicy
    {
        public Dictionary<int, int> SidedItems { get; set; } = [];
        public int ItemQuality { get; set; }
        public string? FeedbackText { get; set; }

        /// <summary>Whether a won roll adds the sided token (the mission's AwardsTokens).</summary>
        public bool AwardsTokens { get; set; } = true;

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsValid => SidedItems != null && SidedItems.Count == 2
            && SidedItems.TryGetValue((int)Side.Clan, out int clan) && clan > 0
            && SidedItems.TryGetValue((int)Side.OmniTek, out int omni) && omni > 0 && clan != omni
            && ItemQuality > 0;

        /// <summary>The reward-chance line for <paramref name="percent"/>; null when there is no usable FeedbackText.</summary>
        public string? FormatFeedback(float percent)
        {
            if (string.IsNullOrWhiteSpace(FeedbackText) || !FeedbackText.Contains("{0", StringComparison.Ordinal))
                return null;
            try
            {
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, FeedbackText, percent);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        public MissionTokenRewardPolicy Clone() => new()
        {
            SidedItems = new Dictionary<int, int>(SidedItems), ItemQuality = ItemQuality,
            FeedbackText = FeedbackText, AwardsTokens = AwardsTokens
        };
    }

    /// <summary>
    /// Builds a mission's dungeon from its <see cref="DungeonRequest"/>: at acceptance the request is resolved against
    /// GameData/Dungeons and frozen with the seed and the layout plan; every later build uses only what was frozen, so the
    /// same mission always gets the same dungeon. DungeonGeneration.json holds the mission rules (objective pools, journal
    /// types, token reward, lifetime), not the dungeon's.
    /// </summary>
    public sealed class DungeonLayoutGenerator
    {
        public const string DoorStylesFileName = "DungeonDoorStyles.json";

        /// <summary>
        /// Version stamped on new dungeons: a planned layout built from a frozen plan and a resolved
        /// <see cref="DungeonRequest"/>. Missions stored with an older version are not rebuilt.
        /// </summary>
        public const int CurrentVersion = 5;

        public const string GenerationFileName = "DungeonGeneration.json";

        /// <summary>Layouts tried at acceptance to land inside the request's room range.</summary>
        const int RoomSearchAttempts = 10;

        /// <summary>Building identity type of a quest dungeon (ACG building, as in the captured PlayfieldAnarchyF).</summary>
        public const int BuildingIdentityType = 0xC7A1;

        /// <summary>The names DungeonDoorStyles.json and DungeonGeneration.json reload under.</summary>
        public const string DoorStylesReloadName = "DungeonDoorStyles";

        public const string GenerationReloadName = "DungeonGeneration";

        // DungeonDoorStyles.json and DungeonGeneration.json, each swapped whole by its reload. A dungeon reads the door
        // styles when it builds, so an accepted dungeon gets the new doors when it next builds; a mission freezes its
        // lifetime and token reward at acceptance, so only missions accepted after a policy reload see the new ones.
        volatile Dictionary<int, DungeonDoorStyle> _doorStyles = new();
        volatile PolicySnapshot? _policySnapshot;
        readonly AORebirth.DungeonGenerator.DungeonGenerator? _generator;
        readonly DungeonLayoutPlanPool _plans;
        readonly IZoneLogger _logger;
        readonly IGameData _gameData;

        /// <summary>The policy with its token reward resolved against ItemTemplates; swapped together.</summary>
        sealed record PolicySnapshot(GenerationPolicy Policy, MissionTokenRewardPolicy? TokenReward);

        GenerationPolicy? CurrentPolicy => _policySnapshot?.Policy;

        /// <summary>
        /// Missions/Missions.json and Dungeons/*.json as one immutable snapshot: the missions are validated against the
        /// presets, so they load and swap together (<see cref="ReloadMissions"/>, <see cref="ReloadDungeons"/>). Null when
        /// they failed to load: new mission acceptance is unavailable until a reload succeeds.
        /// </summary>
        sealed record Definitions(DungeonPresets Presets, MissionDefinitions Missions);

        volatile Definitions? _definitions;

        sealed class GenerationPolicy
        {
            /// <summary>How long an accepted dungeon quest lasts when its Quests.json template sets no ExpiresAfterHours.</summary>
            public int AcceptedLifetimeSeconds { get; set; }

            /// <summary>Journal action and icon per objective kind (KillPerson, FindPerson, FindItem, RepairMachine, FindItemReturn).</summary>
            public List<DungeonMissionTypeRow> MissionTypes { get; set; } = [];
            public DungeonFindItemPolicy? FindItem { get; set; }
            public DungeonFindItemPolicy? ReturnItem { get; set; }
            public DungeonRepairMachinePolicy? RepairMachine { get; set; }
            public DungeonNpcObjectivePolicy? NpcObjectives { get; set; }
            public MissionTokenRewardSetting? TokenReward { get; set; }
        }

        internal DungeonFindItemPolicy? FindItemPolicy => CurrentPolicy?.FindItem;
        internal DungeonFindItemPolicy? ReturnItemPolicy => CurrentPolicy?.ReturnItem;
        internal DungeonRepairMachinePolicy? RepairMachinePolicy => CurrentPolicy?.RepairMachine;
        internal DungeonNpcObjectivePolicy? NpcObjectivePolicy => CurrentPolicy?.NpcObjectives;

        sealed class DoorStylesFile
        {
            public int OpenChancePercent { get; set; }

            public int LockedChancePercent { get; set; }

            public List<DoorStyleRow> Styles { get; set; } = [];
        }

        sealed class DoorStyleRow
        {
            public int Style { get; set; }

            public int DoorTemplate { get; set; }

            public int ExitTemplate { get; set; }
        }


        public DungeonLayoutGenerator(IGameData gameData, IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(logger);
            _logger = logger;
            _gameData = gameData;

            try
            {
                _generator = new AORebirth.DungeonGenerator.DungeonGenerator(gameData.RootPath);
            }
            catch (Exception exception)
            {
                _generator = null;
                logger.Error(exception, "Procedural dungeon resources failed to initialize");
            }

            _plans = new DungeonLayoutPlanPool(SearchForPool, logger);

            ReloadDoorStyles();
            try
            {
                _definitions = LoadDefinitions();
            }
            catch (Exception exception)
            {
                _definitions = null;
                logger.Error(exception, "Failed to load GameData/" + DungeonPresets.Folder + " or " + MissionDefinitions.RelativePath
                    + "; new mission acceptance is unavailable");
            }

            GameDataReloadResult policy = ReloadGeneration();
            if (!policy.Ok)
                logger.Error("Failed to load " + GenerationFileName + "; new mission acceptance is unavailable: "
                    + string.Join("; ", policy.Problems));
        }

        /// <summary>
        /// Reads DungeonGeneration.json (the override folder's copy first) and swaps the policy, its resolved token reward
        /// and the journal mission types in together. A file that is missing, fails to parse or fails validation keeps the
        /// current policy. Missions already accepted keep the lifetime and token reward they froze. Never on a tick.
        /// </summary>
        public GameDataReloadResult ReloadGeneration()
        {
            const string name = GenerationReloadName;
            int kept = _policySnapshot == null ? 0 : 1;
            try
            {
                string path = AORebirth.Core.GameData.GameDataPaths.ResolveFile(_gameData.RootPath, GenerationFileName);
                GenerationPolicy? policy = JsonSerializer.Deserialize<GenerationPolicy>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (policy == null || policy.AcceptedLifetimeSeconds <= 0 || policy.MissionTypes == null)
                    throw new InvalidDataException("Invalid mission policy.");
                MissionTokenRewardPolicy? tokenReward = null;
                if (policy.TokenReward != null)
                {
                    tokenReward = policy.TokenReward.Resolve(_gameData, out string? tokenProblem);
                    if (tokenReward == null)
                        throw new InvalidDataException("Invalid mission policy: " + tokenProblem);
                }

                Dictionary<MissionRollType, DungeonMissionTypeRow> missionTypes = DungeonMissionTypes.Parse(policy.MissionTypes);
                if (!DungeonMissionTypes.IsComplete(missionTypes))
                    throw new InvalidDataException(GenerationFileName + " MissionTypes must name all five objective kinds.");

                DungeonMissionTypes.Configure(missionTypes);
                _policySnapshot = new PolicySnapshot(policy, tokenReward);
                return new GameDataReloadResult(name, true, missionTypes.Count, []);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException)
            {
                return new GameDataReloadResult(name, false, kept, [GenerationFileName + ": " + exception.Message]);
            }
        }

        /// <summary>
        /// Reads DungeonDoorStyles.json (the override folder's copy first) and swaps it in; a missing or broken file keeps
        /// the current styles. A dungeon picks its doors when it builds. Never on a tick.
        /// </summary>
        public GameDataReloadResult ReloadDoorStyles()
        {
            const string name = DoorStylesReloadName;
            string path = AORebirth.Core.GameData.GameDataPaths.ResolveFile(_gameData.RootPath, DoorStylesFileName);
            if (!File.Exists(path))
            {
                _logger.Warn(DoorStylesFileName + " not found at " + path + "; quest dungeon doors unchanged");
                return new GameDataReloadResult(name, false, _doorStyles.Count, [DoorStylesFileName + " not found at " + path]);
            }

            try
            {
                DoorStylesFile? file = JsonSerializer.Deserialize<DoorStylesFile>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                int open = Math.Clamp(file?.OpenChancePercent ?? 0, 0, 100);
                int locked = Math.Clamp(file?.LockedChancePercent ?? 0, 0, 100);
                var styles = new Dictionary<int, DungeonDoorStyle>();
                foreach (DoorStyleRow row in file?.Styles ?? [])
                {
                    if (row != null && row.Style > 0 && row.DoorTemplate > 0 && row.ExitTemplate > 0)
                        styles[row.Style] = new DungeonDoorStyle(row.DoorTemplate, row.ExitTemplate, open, locked);
                }

                _doorStyles = styles;
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "GameData dungeon door styles={0} from {1}", styles.Count, path));
                return new GameDataReloadResult(name, true, styles.Count, []);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or NotSupportedException)
            {
                _logger.Error(exception, "Failed to load " + path + "; quest dungeon doors unchanged");
                return new GameDataReloadResult(name, false, _doorStyles.Count, [DoorStylesFileName + ": " + exception.Message]);
            }
        }

        /// <summary>Reads the presets, then the missions against them; throws naming what is wrong.</summary>
        Definitions LoadDefinitions()
        {
            DungeonPresets presets = DungeonPresets.Load(_gameData, _logger);
            return new Definitions(presets, MissionDefinitions.Load(_gameData.RootPath, presets, _logger));
        }

        /// <summary>
        /// Reads Missions/Missions.json and Dungeons/*.json again (the GameData override folder's copies first) and swaps
        /// both in whole; a file that fails to read or validate keeps the current snapshot and reports why. A mission
        /// already accepted keeps what it froze at acceptance (its resolved dungeon, seed and plan; the token and reward
        /// rules it was given); a mission accepted after the reload resolves its name against the new definitions.
        /// Reads files: never call it on a playfield tick.
        /// </summary>
        public GameDataReloadResult ReloadMissions() => ReloadDefinitions(MissionDefinitions.ReloadName, d => d.Missions.Count);

        /// <summary>The same reload, counted in presets: the missions are validated against them, so both swap together.</summary>
        public GameDataReloadResult ReloadDungeons() => ReloadDefinitions(DungeonPresets.ReloadName, d => d.Presets.Count);

        GameDataReloadResult ReloadDefinitions(string name, Func<Definitions, int> entries)
        {
            Definitions? current = _definitions;
            try
            {
                Definitions loaded = LoadDefinitions();
                _definitions = loaded;
                _plans.Clear();
                return new GameDataReloadResult(name, true, entries(loaded), []);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Reload of " + name + " failed; " + (current == null
                    ? "mission acceptance stays unavailable" : "the loaded missions and dungeon presets are unchanged"));
                return new GameDataReloadResult(name, false, current == null ? 0 : entries(current), [exception.Message]);
            }
        }

        /// <summary>
        /// Reads DungeonEntrances.json again (the override folder's copy first): the file must parse, then every ACG style
        /// loaded so far is dropped so the next dungeon built reads its rooms and entrances from disk. Entries: the styles
        /// the file lists. See <see cref="AORebirth.DungeonGenerator.DungeonGenerator.ForgetStyles"/> for what an
        /// accepted dungeon of a changed style sees.
        /// </summary>
        public GameDataReloadResult ReloadEntrances()
        {
            const string name = "DungeonEntrances";
            if (_generator == null)
                return new GameDataReloadResult(name, false, 0, ["the dungeon generator is unavailable"]);
            try
            {
                int styles = AORebirth.DungeonGenerator.DungeonEntranceMap.ListStyles(_gameData.RootPath).Count;
                _generator.ForgetStyles();
                _plans.Clear();
                return new GameDataReloadResult(name, true, styles, []);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Reload of " + name + " failed; the loaded styles are unchanged");
                return new GameDataReloadResult(name, false, 0, [exception.Message]);
            }
        }

        /// <summary>True when new dungeons can be generated.</summary>
        public bool IsAvailable => _generator != null && CurrentPolicy != null && _definitions != null;

        /// <summary>The DungeonDoorStyles.json row for an ACG <paramref name="style"/>; false when the style has no doors configured.</summary>
        public bool TryGetDoorStyle(int style, out DungeonDoorStyle doors)
            => _doorStyles.TryGetValue(style, out doors!);

        /// <summary>The named mission definition (GameData/Missions/Missions.json), or null.</summary>
        public MissionDefinition? Mission(string? name) => _definitions?.Missions.Get(name);

        /// <summary>The policy's accepted-quest lifetime; 0 when no policy loaded.</summary>
        public int AcceptedLifetimeSeconds => CurrentPolicy?.AcceptedLifetimeSeconds ?? 0;

        /// <summary>The journal icon for an objective kind, from the policy's MissionTypes.</summary>
        internal int Icon(MissionRollType type) => DungeonMissionTypes.Icon(type);

        /// <summary>The loaded GameData/Dungeons presets; null while they failed to load.</summary>
        public DungeonPresets? Presets => _definitions?.Presets;

        /// <summary>The request resolved against GameData/Dungeons for a mission of <paramref name="quality"/>; null with the reason.</summary>
        public ResolvedDungeon? Resolve(DungeonRequest? request, int quality, out string? problem)
        {
            if (_definitions is not { Presets: DungeonPresets presets })
            {
                problem = "dungeon presets are unavailable";
                return null;
            }
            return presets.Resolve(request, quality, out problem);
        }

        /// <summary>
        /// Freezes a new mission's dungeon before acceptance commits: <paramref name="dungeon"/> (the request resolved by
        /// <see cref="Resolve"/>), its style picked by the seed, and a layout plan. With a room range the generator is asked
        /// for sizes, and the seed moves on, until a layout's rooms per floor land in the range; the seed and size that did
        /// are frozen. <paramref name="tokenReward"/>: whether a won reward roll adds the sided token.
        /// </summary>
        public bool ConfigureNewDungeon(QuestDungeonParameters parameters, ResolvedDungeon dungeon, bool tokenReward, int playerSide,
            out string? problem)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            ArgumentNullException.ThrowIfNull(dungeon);
            problem = null;
            // One policy snapshot for the whole acceptance, so a reload in between cannot mix two policies.
            if (_generator == null || _policySnapshot is not PolicySnapshot policy
                || _definitions is not { Presets: DungeonPresets presets })
            {
                problem = "the generator is unavailable";
                return false;
            }

            try
            {
                DungeonLayoutBlock layout = dungeon.Layout;
                // A plan prepared off the tick (the same search, from a seed drawn the same way) spares this tick the
                // layouts the search generates. The seed it froze becomes the mission's seed before anything draws from it.
                LayoutPlanSearch? ready = null;
                if (layout.Rooms is [int poolLowest, int poolHighest]
                    && _plans.TryTake(PlanKey(layout, poolLowest, poolHighest), out LayoutPlanSearch pooled))
                {
                    ready = pooled;
                    parameters.Seed = pooled.Seed;
                }

                // A population that picks its NPCs from the family buckets is frozen to the families it drew.
                if (dungeon.Population.Mix != null)
                {
                    DungeonPopulationBlock? picked = presets.Pick(dungeon.Population, parameters.Quality, playerSide,
                        new Random(unchecked(parameters.Seed * 92821 + 17)), out string? pickProblem);
                    if (picked == null)
                    {
                        problem = pickProblem;
                        return false;
                    }
                    dungeon.Population = picked;
                }

                int style = ready?.StyleId ?? layout.Styles![new Random(parameters.Seed).Next(layout.Styles.Length)];
                DungeonLayoutPlan plan = NewPlan(style, layout.Floors!.Value, layout.FloorHeight!.Value, layout.LockedDoorChancePercent!.Value);
                plan.FloorSize = ready?.FloorSize ?? layout.Size ?? 12;
                bool team = plan.BossFloor;

                if (layout.Rooms is [int lowest, int highest])
                {
                    LayoutPlanSearch found = ready ?? SearchFloorSize(plan, lowest, highest, parameters.Seed, parameters.EntranceInstance);
                    parameters.Seed = found.Seed;
                    plan.FloorSize = found.FloorSize;
                    if (found.Miss > 0)
                        _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                            "Dungeon rooms {0}-{1} not reached for style {2} in {3} layouts; closest is {4} off at size {5}",
                            lowest, highest, style, RoomSearchAttempts, found.Miss, found.FloorSize));
                }

                parameters.GeneratorVersion = CurrentVersion;
                parameters.IsTeam = team;
                parameters.LayoutPlan = plan;
                parameters.Dungeon = dungeon;
                // Every dungeon carries the reward roll; a mission that declines tokens only adds none to a won roll.
                parameters.TokenReward = policy.TokenReward?.Clone();
                if (parameters.TokenReward != null)
                    parameters.TokenReward.AwardsTokens = tokenReward;
                if (!plan.IsValid)
                    problem = "the layout plan is invalid";
                return plan.IsValid;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Dungeon layout could not be planned");
                problem = "the layout could not be planned";
                return false;
            }
        }

        /// <summary>A plan for <paramref name="style"/> with the layout block's fixed fields; more than one floor ends in a boss floor.</summary>
        DungeonLayoutPlan NewPlan(int style, int floors, int floorHeight, int lockedDoorChancePercent)
        {
            var styleRooms = _generator!.LoadStyle(style);
            return new DungeonLayoutPlan
            {
                StyleId = style, FloorCount = floors, FloorSize = 12,
                FloorHeight = floorHeight, BossFloor = floors > 1,
                DescendingFloors = styleRooms.Transitions?.DescendingFloors ?? false,
                LockedDoorChancePercent = lockedDoorChancePercent
            };
        }

        /// <summary>The pool request for a layout block with a room range: every field a planned layout's room count depends on.</summary>
        static DungeonLayoutPlanPool.Key PlanKey(DungeonLayoutBlock layout, int lowest, int highest)
            => new(DungeonLayoutPlanPool.Key.StylesText(layout.Styles!), layout.Floors!.Value, lowest, highest,
                layout.FloorHeight!.Value, layout.LockedDoorChancePercent!.Value);

        /// <summary>
        /// The pool's search, off the tick: the style <paramref name="seed"/> picks and the floor-size search from it, as
        /// <see cref="ConfigureNewDungeon"/> runs it. Null when the generator is unavailable. The entrance is not part of a
        /// plan: it only numbers the built dungeon's identities.
        /// </summary>
        LayoutPlanSearch? SearchForPool(DungeonLayoutPlanPool.Key key, int seed)
        {
            if (_generator == null)
                return null;
            int[] styles = key.StyleIds();
            int style = styles[new Random(seed).Next(styles.Length)];
            DungeonLayoutPlan plan = NewPlan(style, key.Floors, key.FloorHeight, key.LockedDoorChancePercent);
            return SearchFloorSize(plan, key.Lowest, key.Highest, seed, 0);
        }

        /// <summary>
        /// Asks the generator for sizes, moving the seed on, until a layout's rooms per floor land in
        /// <paramref name="lowest"/>-<paramref name="highest"/>; the seed and size that did (or came closest in
        /// <see cref="RoomSearchAttempts"/> layouts) are the result. <paramref name="plan"/>'s FloorSize is scratch space.
        /// </summary>
        LayoutPlanSearch SearchFloorSize(DungeonLayoutPlan plan, int lowest, int highest, int seed, int building)
        {
            int floors = plan.FloorCount;
            // Planned floors run about two rooms per size step; start there and walk toward the range. Rooms are
            // counted over the floors that get rooms: a team dungeon's last floor is the boss room alone, and
            // averaged in it would hold the count under the range however big the other floors were.
            int size = Math.Clamp((lowest + highest) / 4, AORebirth.DungeonGenerator.DungeonGenerator.MinFloorSize,
                AORebirth.DungeonGenerator.DungeonGenerator.MaxFloorSize);
            (int Seed, int Size, int Miss)? best = null;
            for (int attempt = 0; attempt < RoomSearchAttempts; attempt++)
            {
                plan.FloorSize = size;
                AORebirth.DungeonGenerator.DungeonGenerationResult generated = Generate(plan, seed, building);
                int roomFloors = generated.BossRoomIndex == null ? floors : Math.Max(1, floors - 1);
                int perFloor = generated.Rooms.Count / roomFloors;
                int miss = perFloor < lowest ? lowest - perFloor : perFloor > highest ? perFloor - highest : 0;
                if (best == null || miss < best.Value.Miss)
                    best = (seed, size, miss);
                if (miss == 0)
                    break;
                // Jump by the ratio of rooms wanted to rooms got, at least one size and at most eight (so an odd
                // layout cannot fling the size). One size at a time is not enough: a style with big rooms keeps
                // the same room count across many sizes (386 gives 6-8 a floor from size 5 to 12) and would spend
                // every attempt on that plateau. At the smallest or largest size with the count still outside the
                // range on that side, no further size can help.
                int direction = perFloor < lowest ? 1 : -1;
                if (size == (direction > 0 ? AORebirth.DungeonGenerator.DungeonGenerator.MaxFloorSize
                        : AORebirth.DungeonGenerator.DungeonGenerator.MinFloorSize))
                    break;
                int next = perFloor > 0
                    ? (int)Math.Round(size * ((lowest + highest) / 2.0) / perFloor, MidpointRounding.AwayFromZero)
                    : size + direction;
                next = direction > 0 ? Math.Clamp(next, size + 1, size + 8) : Math.Clamp(next, size - 8, size - 1);
                size = Math.Clamp(next, AORebirth.DungeonGenerator.DungeonGenerator.MinFloorSize,
                    AORebirth.DungeonGenerator.DungeonGenerator.MaxFloorSize);
                seed = unchecked(seed * 31 + 0x2545F491) & int.MaxValue;
            }

            return new LayoutPlanSearch(best!.Value.Seed, plan.StyleId, best.Value.Size, best.Value.Miss);
        }

        /// <summary>Ready off-tick plans for the layout block's room range (tests).</summary>
        internal int ReadyPlans(DungeonLayoutBlock layout)
            => layout.Rooms is [int lowest, int highest] ? _plans.ReadyCount(PlanKey(layout, lowest, highest)) : 0;

        AORebirth.DungeonGenerator.DungeonGenerationResult Generate(DungeonLayoutPlan plan, int seed, int building)
            => _generator!.Generate(new AORebirth.DungeonGenerator.DungeonGenerationRequest
            {
                StyleId = plan.StyleId, Seed = seed, FloorCount = plan.FloorCount,
                FloorSize = plan.FloorSize, FloorHeight = plan.FloorHeight, BossFloor = plan.BossFloor,
                DescendingFloors = plan.DescendingFloors, UseFloorTransitions = true,
                LockedDoorChancePercent = plan.LockedDoorChancePercent, BuildingInstance = building,
                Layout = AORebirth.DungeonGenerator.DungeonLayoutKind.Planned
            });

        public bool TryGenerate(QuestDungeonParameters parameters, out DungeonLayout layout)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            layout = null!;
            DungeonLayoutPlan? plan = parameters.LayoutPlan;
            ResolvedDungeon? dungeon = parameters.Dungeon;
            if (parameters.GeneratorVersion != CurrentVersion || _generator == null || plan?.IsValid != true || dungeon == null
                || parameters.IsTeam != plan.BossFloor)
                return false;
            try
            {
                var result = Generate(plan, parameters.Seed, parameters.EntranceInstance);
                DungeonDoorStyle? doors = _doorStyles.TryGetValue(plan.StyleId, out var style)
                    ? style with { LockedChancePercent = plan.LockedDoorChancePercent } : null;
                layout = new DungeonLayout(result.Generator, result.Identity, result.GeneratorBlob(),
                    new Vector3(result.Spawn.X, result.Spawn.Y, result.Spawn.Z), parameters.Seed, doors)
                {
                    FloorTransitions = result.Transitions, BossRoomIndex = result.BossRoomIndex,
                    ObjectiveRoomChoices = dungeon.Objective.RoomChoices ?? 1,
                    SpawnHeading = DungeonLayout.YawHeading(result.SpawnYaw),
                    Population = dungeon.Population,
                    Objective = dungeon.Objective,
                    TeamBoss = parameters.TeamBoss,
                    MobLoot = dungeon.Population.Loot?.Where(Mobs.MobItemTableEntry.IsWellFormed).ToArray() ?? []
                };
                return true;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Procedural dungeon generation failed for seed " + parameters.Seed.ToString(CultureInfo.InvariantCulture));
                return false;
            }
        }
    }
}
