namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// TeamPlayfields.json: playfield id to its team copy rule. A one-way terminal (TeleportProxy2) or a door
    /// (TeleportProxy, used or walked into) into a listed playfield takes each team to a copy of its own
    /// (<see cref="TeamPlayfieldCopies"/>) and refuses a player in no team. Live: Penumbra's terminal into Alappaa (4336),
    /// "The portal will open for you as soon as you find yourself in a team with your friends"; the crashed alien ship
    /// (6123) through its door in Sector 7's Unicorn camp (4468), "You need to be in a team to enter this ship".
    /// <para>
    /// Read through the GameData override folder and swapped whole on reload (<see cref="ReloadName"/>), so the next door
    /// or terminal use sees the new rules; a copy already entered keeps its team until it frees up. A file that fails to
    /// read, parse or validate keeps the old rules and reports why; no file means no team playfields.
    /// </para>
    /// </summary>
    public sealed class TeamPlayfieldCatalog
    {
        public const string FileName = GameDataPaths.TeamPlayfieldsFileName;

        /// <summary>The name the catalog reloads under.</summary>
        public const string ReloadName = "TeamPlayfields";

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        readonly string? _root;
        volatile Dictionary<int, TeamPlayfieldRule> _rules;

        public TeamPlayfieldCatalog(IGameData gameData, IZoneLogger logger)
            : this((gameData ?? throw new ArgumentNullException(nameof(gameData))).RootPath)
        {
            ArgumentNullException.ThrowIfNull(logger);
            foreach (string problem in LoadProblems)
                logger.Warn(ReloadName + ": " + problem);
            logger.Info(ReloadName + " playfields=" + _rules.Count + " from " + FileName);
        }

        /// <param name="gameDataRoot">The GameData root.</param>
        public TeamPlayfieldCatalog(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            _root = gameDataRoot;
            _rules = new Dictionary<int, TeamPlayfieldRule>();
            LoadProblems = Reload().Problems;
        }

        /// <summary>Tests: fixed rules, no file; a reload reports that it has none.</summary>
        internal TeamPlayfieldCatalog(IReadOnlyDictionary<int, TeamPlayfieldRule> rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            _rules = new Dictionary<int, TeamPlayfieldRule>(rules);
            LoadProblems = [];
        }

        /// <summary>What the first load reported; empty when it was clean.</summary>
        public IReadOnlyList<string> LoadProblems { get; }

        /// <summary>How many playfields are team playfields.</summary>
        public int Count => _rules.Count;

        /// <summary>One dictionary lookup; no allocation.</summary>
        public bool TryGet(int playfield, out TeamPlayfieldRule rule) => _rules.TryGetValue(playfield, out rule!);

        /// <summary>Reads TeamPlayfields.json again and swaps it in whole. Off the playfield tick: it reads the file.</summary>
        public GameDataReloadResult Reload()
        {
            if (_root == null)
                return new GameDataReloadResult(ReloadName, false, _rules.Count, ["the catalog has no GameData root to read."]);

            try
            {
                string path = GameDataPaths.ResolveFile(_root, FileName);
                Dictionary<int, TeamPlayfieldRule> loaded = File.Exists(path) ? Parse(File.ReadAllText(path)) : new();
                _rules = loaded;
                return new GameDataReloadResult(ReloadName, true, loaded.Count, []);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException)
            {
                return new GameDataReloadResult(ReloadName, false, _rules.Count, [FileName + ": " + exception.Message]);
            }
        }

        /// <summary>The file's rules, validated; throws <see cref="InvalidDataException"/> on a bad one.</summary>
        internal static Dictionary<int, TeamPlayfieldRule> Parse(string json)
        {
            TeamPlayfieldsFile file = JsonSerializer.Deserialize<TeamPlayfieldsFile>(json, JsonOptions)
                ?? throw new InvalidDataException("the file is empty.");
            var rules = new Dictionary<int, TeamPlayfieldRule>();
            foreach ((int playfield, TeamPlayfieldRule? rule) in file.Playfields ?? new())
            {
                if (playfield is <= 0 or > 0xFFFF)
                    throw new InvalidDataException("Playfields keys are playfield ids 1 to 65535, not " + playfield + ".");
                if (rule == null || !rule.IsValid)
                    throw new InvalidDataException("Playfields." + playfield + " needs MaxCopies from 1 to " + TeamPlayfieldRule.MaxCopiesLimit
                        + " and an Exit with a positive Playfield and finite X, Y, Z.");
                rules.Add(playfield, rule);
            }

            return rules;
        }

        /// <summary>The shape of TeamPlayfields.json.</summary>
        public sealed class TeamPlayfieldsFile
        {
            /// <summary>Playfield id to its rule.</summary>
            public Dictionary<int, TeamPlayfieldRule>? Playfields { get; init; }
        }
    }

    /// <summary>One TeamPlayfields.json rule.</summary>
    public sealed class TeamPlayfieldRule
    {
        public const int MaxCopiesLimit = TeamPlayfieldCopies.MaxSlot;

        /// <summary>For the reader: which playfield this is.</summary>
        public string? Note { get; init; }

        /// <summary>How many team copies of the playfield may exist at once; the next team is refused until one frees up.</summary>
        public int MaxCopies { get; init; } = MaxCopiesLimit;

        /// <summary>
        /// Where a character is put who is in a copy without being in its team (left or was removed from the team, the team
        /// broke up, a login without it), or in the shared playfield itself: Alappaa's is in front of Penumbra's terminal.
        /// </summary>
        public GameplayLocation? Exit { get; init; }

        /// <summary>
        /// True: each character enters a copy of their own, in a team or not, and nobody else stays in it (the Crashed
        /// Destroyer 8080 and the Excavated Tunnel 8070). False: one copy per team, and nobody alone.
        /// </summary>
        public bool Solo { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsValid => MaxCopies is >= 1 and <= MaxCopiesLimit && Exit is { IsValid: true };
    }

    /// <summary>TeamPlayfields.json (<see cref="TeamPlayfieldCatalog"/>).</summary>
    public sealed class TeamPlayfieldsReload(TeamPlayfieldCatalog catalog) : IReloadableGameData
    {
        public string Name => TeamPlayfieldCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [TeamPlayfieldCatalog.FileName];

        public GameDataReloadResult Reload() => catalog.Reload();
    }
}
