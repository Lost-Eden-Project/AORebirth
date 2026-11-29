namespace AORebirth.World.Pathfinding
{
    using System;
    using System.IO;
    using System.Text.Json;

    /// <summary>Recast bake parameters in world units unless noted as voxels.</summary>
    public sealed class NavMeshBuildSettings
    {
        public const int CurrentVersion = 1;

        public const string ConfigFileName = "NavAgent.json";

        static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public int SchemaVersion { get; init; } = CurrentVersion;

        public float CellSize { get; init; } = 0.3f;

        public float CellHeight { get; init; } = 0.2f;

        public float AgentRadius { get; init; } = 0.5f;

        public float AgentHeight { get; init; } = 1.8f;

        public float AgentMaxClimb { get; init; } = 1.5f;

        public float AgentMaxSlope { get; init; } = 45f;

        public int TileSizeVoxels { get; init; } = 48;

        public int RegionMinSize { get; init; } = 8;

        public int RegionMergeSize { get; init; } = 20;

        public float EdgeMaxLen { get; init; } = 12f;

        public float EdgeMaxError { get; init; } = 1.3f;

        public int VertsPerPoly { get; init; } = 6;

        public float DetailSampleDist { get; init; } = 6f;

        public float DetailSampleMaxError { get; init; } = 1f;

        /// <summary>
        /// Path cost per metre through water (<see cref="NavMeshAreas.Water"/>) relative to dry ground. A query-time
        /// value: NPCs still path through water, but take a dry way round when it is at most this many times longer.
        /// </summary>
        public float WaterAreaCost { get; init; } = 3f;

        /// <summary>
        /// One-way drop links baked from every navmesh island down onto lower ground (<see cref="NavMeshDropLinks"/>),
        /// so an NPC spawned on a ledge, rock top or tree base can come down to a player it could not otherwise reach.
        /// </summary>
        public NavMeshDropLinkSettings DropLinks { get; init; } = new();

        public static NavMeshBuildSettings CreateDefault() => new();

        public static string DefaultPathBesideGameData(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            string? parent = Directory.GetParent(Path.GetFullPath(gameDataRoot))?.FullName;
            if (string.IsNullOrEmpty(parent))
                throw new InvalidDataException("Could not resolve Config next to GameData: " + gameDataRoot);

            return Path.Combine(parent, "Config", ConfigFileName);
        }

        /// <summary>
        /// Config beside <paramref name="gameDataRoot"/>, else beside the process. An overridden GameData
        /// tree (for example a scripts checkout) usually has no Config folder of its own.
        /// </summary>
        public static string ResolvePath(string gameDataRoot)
        {
            string besideGameData = DefaultPathBesideGameData(gameDataRoot);
            if (File.Exists(besideGameData))
                return besideGameData;

            string besideProcess = Path.Combine(AppContext.BaseDirectory, "Config", ConfigFileName);
            return File.Exists(besideProcess) ? besideProcess : besideGameData;
        }

        public static NavMeshBuildSettings Load(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!File.Exists(path))
                throw new FileNotFoundException("NavMesh agent config was not found.", path);

            NavMeshBuildSettings? settings;
            try
            {
                settings = JsonSerializer.Deserialize<NavMeshBuildSettings>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException("NavMesh agent config is invalid: " + path, exception);
            }

            if (settings == null)
                throw new InvalidDataException("NavMesh agent config is empty: " + path);

            settings.Validate();
            return settings;
        }

        public void Validate()
        {
            if (SchemaVersion != CurrentVersion)
            {
                throw new InvalidDataException(
                    "NavMesh agent config schemaVersion must be "
                    + CurrentVersion
                    + " but was "
                    + SchemaVersion
                    + ".");
            }

            if (CellSize <= 0f)
                throw new ArgumentOutOfRangeException(nameof(CellSize));
            if (CellHeight <= 0f)
                throw new ArgumentOutOfRangeException(nameof(CellHeight));
            if (AgentRadius <= 0f)
                throw new ArgumentOutOfRangeException(nameof(AgentRadius));
            if (AgentHeight <= 0f)
                throw new ArgumentOutOfRangeException(nameof(AgentHeight));
            if (AgentMaxClimb < 0f)
                throw new ArgumentOutOfRangeException(nameof(AgentMaxClimb));
            if (TileSizeVoxels < 8)
                throw new ArgumentOutOfRangeException(nameof(TileSizeVoxels));
            if (VertsPerPoly < 3)
                throw new ArgumentOutOfRangeException(nameof(VertsPerPoly));
            // Below 1 the A* distance heuristic overestimates and searches stop finding the cheapest route.
            if (!(WaterAreaCost >= 1f))
                throw new ArgumentOutOfRangeException(nameof(WaterAreaCost));
            (DropLinks ?? throw new InvalidDataException("NavMesh agent config dropLinks is null.")).Validate(TileSizeVoxels * CellSize);
        }
    }

    /// <summary>Bake parameters of the drop-link pass, in metres. All optional in <c>NavAgent.json</c>.</summary>
    public sealed class NavMeshDropLinkSettings
    {
        public bool Enabled { get; init; } = true;

        /// <summary>Tallest single drop. A ledge taller than this with nothing meshed between top and bottom stays an island.</summary>
        public float MaxDropMeters { get; init; } = 20f;

        /// <summary>
        /// Farthest a landing may lie out from the ledge edge. Must stay under the tile width so Detour can link the
        /// landing's tile (the same tile or one of its eight neighbours).
        /// </summary>
        public float MaxHorizontalMeters { get; init; } = 5f;

        /// <summary>Distance between probe samples along a border edge.</summary>
        public float SampleStepMeters { get; init; } = 1f;

        /// <summary>Minimum distance between two link starts on one island; the lowest drop in each span wins.</summary>
        public float LinkSpacingMeters { get; init; } = 1f;

        public void Validate(float tileWidth)
        {
            if (!Enabled)
                return;
            if (!(MaxDropMeters > 0f))
                throw new ArgumentOutOfRangeException(nameof(MaxDropMeters));
            if (!(MaxHorizontalMeters > 0f) || MaxHorizontalMeters >= tileWidth)
                throw new ArgumentOutOfRangeException(nameof(MaxHorizontalMeters), "dropLinks.maxHorizontalMeters must be positive and under the tile width " + tileWidth + ".");
            if (!(SampleStepMeters > 0.05f))
                throw new ArgumentOutOfRangeException(nameof(SampleStepMeters));
            if (!(LinkSpacingMeters > 0.05f))
                throw new ArgumentOutOfRangeException(nameof(LinkSpacingMeters));
        }
    }
}
