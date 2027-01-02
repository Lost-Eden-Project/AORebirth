namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// PlayfieldRules.json: playfield id to what the server does differently there (<see cref="PlayfieldRule"/>): private
    /// copies, no summons, /stuck to the respawn point, the entry item, alien XP. A playfield is listed once with every rule
    /// it has; an unlisted one has the defaults (<see cref="PlayfieldRule.None"/>). A new rule is a property of
    /// <see cref="PlayfieldRule"/>, its check in <see cref="Parse"/>, and <see cref="Of"/> where it applies.
    /// <para>
    /// Read through the GameData override folder and swapped whole on reload (<see cref="ReloadName"/>), so the next use
    /// sees the new rules; a copy already entered keeps its holder until it frees up. A file that fails to read, parse or
    /// validate keeps the old rules and reports why. Without the file, the team copies of the TeamPlayfields.json it
    /// replaced are in force and nothing else, with a warning.
    /// </para>
    /// </summary>
    public sealed class PlayfieldRuleCatalog
    {
        public const string FileName = GameDataPaths.PlayfieldRulesFileName;

        /// <summary>The name the catalog reloads under.</summary>
        public const string ReloadName = "PlayfieldRules";

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
        };

        /// <summary>The rules of one load, replaced as one.</summary>
        sealed record Snapshot(IReadOnlyDictionary<int, PlayfieldRule> Rules, IReadOnlyCollection<int> EntryItems);

        readonly string? _root;
        volatile Snapshot _current = new(new Dictionary<int, PlayfieldRule>(), []);

        public PlayfieldRuleCatalog(IGameData gameData, IZoneLogger logger)
            : this((gameData ?? throw new ArgumentNullException(nameof(gameData))).RootPath)
        {
            ArgumentNullException.ThrowIfNull(logger);
            foreach (string problem in LoadProblems)
                logger.Warn(ReloadName + ": " + problem);
            logger.Info(ReloadName + " playfields=" + Count);
        }

        /// <param name="gameDataRoot">The GameData root.</param>
        public PlayfieldRuleCatalog(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            _root = gameDataRoot;
            LoadProblems = Reload().Problems;
        }

        /// <summary>Tests: fixed rules, no file; a reload reports that it has none.</summary>
        internal PlayfieldRuleCatalog(IReadOnlyDictionary<int, PlayfieldRule> rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            Swap(rules);
            LoadProblems = [];
        }

        /// <summary>What the first load reported; empty when it was clean.</summary>
        public IReadOnlyList<string> LoadProblems { get; }

        /// <summary>How many playfields have a rule.</summary>
        public int Count => _current.Rules.Count;

        /// <summary>
        /// Every item a playfield has had as its <see cref="PlayfieldRule.EntryItem"/> since the server started: an item
        /// taken off the list by a reload still has its effect ended on the players who carry it out.
        /// </summary>
        public IReadOnlyCollection<int> EntryItems => _current.EntryItems;

        /// <summary>The rule listed for exactly this id. One dictionary lookup; no allocation.</summary>
        public bool TryGet(int playfield, out PlayfieldRule rule) => _current.Rules.TryGetValue(playfield, out rule!);

        /// <summary>
        /// The rule in force on <paramref name="playfield"/>: its own id's, else that of the playfield it is a copy or
        /// instance of, else <see cref="PlayfieldRule.None"/>. No allocation.
        /// </summary>
        public static PlayfieldRule Of(Playfield playfield)
        {
            ArgumentNullException.ThrowIfNull(playfield);
            if (playfield.GetService<PlayfieldRuleCatalog>() is not { } catalog)
                return PlayfieldRule.None;
            IReadOnlyDictionary<int, PlayfieldRule> rules = catalog._current.Rules;
            return rules.TryGetValue(playfield.Identity.Instance, out PlayfieldRule? rule)
                || rules.TryGetValue(playfield.ResourceId, out rule)
                    ? rule
                    : PlayfieldRule.None;
        }

        /// <summary>Reads PlayfieldRules.json again and swaps it in whole. Off the playfield tick: it reads the file.</summary>
        public GameDataReloadResult Reload()
        {
            if (_root == null)
                return new GameDataReloadResult(ReloadName, false, Count, ["the catalog has no GameData root to read."]);

            string file = FileName;
            try
            {
                var problems = new List<string>();
                string path = GameDataPaths.ResolveFile(_root, FileName);
                Dictionary<int, PlayfieldRule> rules;
                if (File.Exists(path))
                    rules = Parse(File.ReadAllText(path), problems);
                else
                {
                    file = GameDataPaths.TeamPlayfieldsFileName;
                    path = GameDataPaths.ResolveFile(_root, file);
                    rules = File.Exists(path) ? ParseTeamPlayfields(File.ReadAllText(path)) : new();
                    problems.Add(FileName + " is missing: " + rules.Count + " team copies from " + file
                        + " are in force, and no summon, /stuck, entry item or alien XP rule.");
                }

                Swap(rules);
                return new GameDataReloadResult(ReloadName, true, rules.Count, problems);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException)
            {
                return new GameDataReloadResult(ReloadName, false, Count, [file + ": " + exception.Message]);
            }
        }

        void Swap(IReadOnlyDictionary<int, PlayfieldRule> rules)
        {
            var items = new HashSet<int>(_current.EntryItems);
            foreach (PlayfieldRule rule in rules.Values)
            {
                if (rule.EntryItem != 0)
                    items.Add(rule.EntryItem);
            }

            _current = new Snapshot(rules, items);
        }

        /// <summary>
        /// The file's rules, validated; throws <see cref="InvalidDataException"/> on a bad one. A property this server does
        /// not know (misspelt, or for a newer server) is ignored and named in <paramref name="problems"/>.
        /// </summary>
        internal static Dictionary<int, PlayfieldRule> Parse(string json, List<string>? problems = null)
        {
            PlayfieldRulesFile file = JsonSerializer.Deserialize<PlayfieldRulesFile>(json, JsonOptions)
                ?? throw new InvalidDataException("the file is empty.");
            var rules = new Dictionary<int, PlayfieldRule>();
            foreach ((int playfield, PlayfieldRule? rule) in file.Playfields ?? new())
            {
                string at = "Playfields." + playfield;
                if (playfield is <= 0 or > 0xFFFF)
                    throw new InvalidDataException("Playfields keys are playfield ids 1 to 65535, not " + playfield + ".");
                if (rule == null)
                    throw new InvalidDataException(at + " needs an object of rules.");
                if (rule.Copies is { IsValid: false })
                    throw new InvalidDataException(at + ".Copies needs Max from 1 to " + PlayfieldCopyRule.MaxLimit
                        + " and an Exit with a positive Playfield and finite X, Y, Z.");
                if (rule.EntryItem < 0)
                    throw new InvalidDataException(at + ".EntryItem is an item id, not " + rule.EntryItem + ".");
                if (!double.IsFinite(rule.AlienXpPercent) || rule.AlienXpPercent < 0)
                    throw new InvalidDataException(at + ".AlienXpPercent must be a finite percent, 0 or more.");
                foreach (string unknown in rule.Unknown?.Keys ?? (IEnumerable<string>)[])
                    problems?.Add(at + "." + unknown + " is not a rule this server knows; ignored.");
                foreach (string unknown in rule.Copies?.Unknown?.Keys ?? (IEnumerable<string>)[])
                    problems?.Add(at + ".Copies." + unknown + " is not a setting this server knows; ignored.");
                rules.Add(playfield, rule);
            }

            return rules;
        }

        /// <summary>The team copies of TeamPlayfields.json, which PlayfieldRules.json replaced.</summary>
        static Dictionary<int, PlayfieldRule> ParseTeamPlayfields(string json)
        {
            TeamPlayfieldsFile file = JsonSerializer.Deserialize<TeamPlayfieldsFile>(json, JsonOptions)
                ?? throw new InvalidDataException("the file is empty.");
            var rules = new Dictionary<int, PlayfieldRule>();
            foreach ((int playfield, TeamPlayfield? row) in file.Playfields ?? new())
            {
                if (playfield is <= 0 or > 0xFFFF)
                    throw new InvalidDataException("Playfields keys are playfield ids 1 to 65535, not " + playfield + ".");
                var copies = new PlayfieldCopyRule
                {
                    Per = row?.Solo == true ? PlayfieldCopyHolder.Character : PlayfieldCopyHolder.Team,
                    Max = row?.MaxCopies ?? 0,
                    Exit = row?.Exit!
                };
                if (!copies.IsValid)
                    throw new InvalidDataException("Playfields." + playfield + " needs MaxCopies from 1 to " + PlayfieldCopyRule.MaxLimit
                        + " and an Exit with a positive Playfield and finite X, Y, Z.");
                rules.Add(playfield, new PlayfieldRule { Note = row!.Note, Copies = copies });
            }

            return rules;
        }

        /// <summary>The shape of PlayfieldRules.json.</summary>
        public sealed class PlayfieldRulesFile
        {
            /// <summary>Playfield id to its rules.</summary>
            public Dictionary<int, PlayfieldRule>? Playfields { get; init; }
        }

        /// <summary>The shape of TeamPlayfields.json, read only while there is no PlayfieldRules.json.</summary>
        public sealed class TeamPlayfieldsFile
        {
            public Dictionary<int, TeamPlayfield>? Playfields { get; init; }
        }

        /// <summary>One TeamPlayfields.json row: a copy per team, or with <see cref="Solo"/> per character.</summary>
        public sealed class TeamPlayfield
        {
            public string? Note { get; init; }

            public int MaxCopies { get; init; } = PlayfieldCopyRule.MaxLimit;

            public GameplayLocation? Exit { get; init; }

            public bool Solo { get; init; }
        }
    }

    /// <summary>One PlayfieldRules.json row. Every rule is optional; what is left out keeps its default.</summary>
    public sealed class PlayfieldRule
    {
        /// <summary>An unlisted playfield's: every rule at its default.</summary>
        public static readonly PlayfieldRule None = new();

        /// <summary>For the reader: which playfield this is.</summary>
        public string? Note { get; init; }

        /// <summary>Who shares a copy of the playfield; left out, everybody shares the one playfield.</summary>
        public PlayfieldCopyRule? Copies { get; init; }

        /// <summary>
        /// No one may be summoned to or from here (Summon Player, Summon Team Members). The Shadowlands refuse summons both
        /// ways without it.
        /// </summary>
        public bool NoSummon { get; init; }

        /// <summary>
        /// /stuck sends the player to their respawn point (save point, else the new-character start) instead of
        /// Gameplay.json stuckLocation: tutorial-island style zones.
        /// </summary>
        public bool StuckToRespawn { get; init; }

        /// <summary>
        /// The playfield's "Playfield Item", 0 for none: an item whose OnUse runs on every player entering, by login, zone
        /// change or transfer (239736 Adonis Abyss casts its environmental protection, 256413 ICC Shuttleport ejects
        /// characters above level 19). The item's own criteria decide who it acts on.
        /// </summary>
        public int EntryItem { get; init; }

        /// <summary>
        /// The percent of the solo alien XP an alien killed here is worth (team request #141: Sector 10, 4374, pays 120). It
        /// scales the solo formula before the damage share and the team split; Gameplay.json xp.alienMinimumXp, the XP
        /// modifier and the per-grant cap apply after it, as everywhere.
        /// </summary>
        public double AlienXpPercent { get; init; } = 100;

        /// <summary>Properties this server does not know.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }
    }

    /// <summary>
    /// Private copies of a playfield (<see cref="TeamPlayfieldCopies"/>): a one-way terminal (TeleportProxy2) or a door
    /// (TeleportProxy, used or walked into) into it takes the player to the copy of whoever <see cref="Per"/> names, and
    /// <see cref="TeamPlayfieldGuard"/> puts out anyone else found there. Live: Penumbra's terminal into Alappaa (4336), "The
    /// portal will open for you as soon as you find yourself in a team with your friends"; the crashed alien ship (6123)
    /// through its door in Sector 7's Unicorn camp (4468), "You need to be in a team to enter this ship".
    /// </summary>
    public sealed class PlayfieldCopyRule
    {
        public const int MaxLimit = TeamPlayfieldCopies.MaxSlot;

        /// <summary>Who has a copy of their own.</summary>
        public required PlayfieldCopyHolder Per { get; init; }

        /// <summary>How many copies may exist at once; the next one to need one is refused until one frees up.</summary>
        public int Max { get; init; } = MaxLimit;

        /// <summary>
        /// Where a character is put who is in a copy that is not theirs (left or was removed from the team, the team broke
        /// up, a login without it), or in the shared playfield itself: Alappaa's is in front of Penumbra's terminal.
        /// </summary>
        public required GameplayLocation Exit { get; init; }

        /// <summary>Properties this server does not know.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }

        [JsonIgnore]
        public bool IsValid => Max is >= 1 and <= MaxLimit && Exit is { IsValid: true };
    }

    /// <summary>Who has a copy of a playfield to themselves (<see cref="PlayfieldCopyRule.Per"/>).</summary>
    public enum PlayfieldCopyHolder
    {
        /// <summary>A team, a whole raid included. A player in no team is refused.</summary>
        Team,

        /// <summary>Each of a raid's teams of six; an ordinary team as <see cref="Team"/>. A player in no team is refused.</summary>
        RaidTeam,

        /// <summary>Each character, in a team or not.</summary>
        Character,

        /// <summary>A team, and a player in no team as <see cref="Character"/>.</summary>
        TeamOrCharacter
    }

    /// <summary>PlayfieldRules.json (<see cref="PlayfieldRuleCatalog"/>).</summary>
    public sealed class PlayfieldRulesReload(PlayfieldRuleCatalog catalog) : IReloadableGameData
    {
        public string Name => PlayfieldRuleCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [PlayfieldRuleCatalog.FileName];

        public GameDataReloadResult Reload() => catalog.Reload();
    }
}
