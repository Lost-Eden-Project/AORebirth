namespace ZoneEngine_New.Core.Quests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Text.Json;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// GameData/Quests.json templates keyed by hash. Start items may be named by ItemTemplates.json hash and are resolved
    /// to template ids here; one that does not resolve is recorded on the quest (<see cref="QuestTemplate.LoadProblem"/>),
    /// which still loads. Reward items come from QuestRewards.json. Loaded whole and swapped on reload; a file that fails
    /// to load keeps the old templates. A quest a player already holds keeps the template it was accepted with.
    /// </summary>
    public sealed class QuestCatalog
    {
        public const string FileName = "Quests.json";
        public const string ReloadName = "Quests";

        volatile IReadOnlyDictionary<string, QuestTemplate> _templates = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);

        /// <summary>Quests by their <see cref="QuestTemplate.SpawnQuest"/> hash; swapped with <see cref="_templates"/>.</summary>
        volatile IReadOnlyDictionary<string, QuestTemplate> _bySpawnQuest = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);

        readonly IGameData _gameData;
        readonly IZoneLogger _logger;
        readonly HashItemMinter? _minter;

        public QuestCatalog(IGameData gameData, IZoneLogger logger, HashItemMinter? minter = null)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(logger);

            _gameData = gameData;
            _logger = logger;
            _minter = minter;
            Reload();
        }

        public int Count => _templates.Count;

        public bool TryGet(string hash, out QuestTemplate template)
            => _templates.TryGetValue(hash ?? string.Empty, out template!);

        /// <summary>The quest an item's OnUse SpawnQuest <paramref name="spawnQuestHash"/> gives (its <see cref="QuestTemplate.SpawnQuest"/>).</summary>
        public bool TryGetBySpawnQuest(string spawnQuestHash, out QuestTemplate template)
            => _bySpawnQuest.TryGetValue(spawnQuestHash ?? string.Empty, out template!);

        /// <summary>Every loaded template (read-only after load).</summary>
        public IEnumerable<QuestTemplate> Templates => _templates.Values;

        /// <summary>Reads the file (through the GameData override folder) and swaps it in; on any error the old templates stay.</summary>
        public GameDataReloadResult Reload()
        {
            string path = GameDataPaths.ResolveFile(_gameData.RootPath, FileName);
            if (!File.Exists(path))
            {
                _templates = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);
                _bySpawnQuest = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);
                _logger.Warn(string.Format(CultureInfo.InvariantCulture, "{0} not found at {1}; no quest templates", FileName, path));
                return new GameDataReloadResult(ReloadName, true, 0, []);
            }

            try
            {
                Dictionary<string, QuestTemplate> templates = LoadTemplates(path, out List<string> warnings);
                Dictionary<string, QuestTemplate> bySpawnQuest = IndexSpawnQuests(templates.Values, warnings);
                _templates = templates;
                _bySpawnQuest = bySpawnQuest;
                return new GameDataReloadResult(ReloadName, true, templates.Count, warnings);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Failed to load {0} from {1}; templates unchanged", FileName, path));
                return new GameDataReloadResult(ReloadName, false, _templates.Count, [exception.Message]);
            }
        }

        Dictionary<string, QuestTemplate> LoadTemplates(string path, out List<string> warnings)
        {
            var templates = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);
            warnings = new List<string>();
            IZoneLogger logger = _logger;
            List<QuestTemplate>? loaded = JsonSerializer.Deserialize<List<QuestTemplate>>(
                File.ReadAllText(path), QuestTemplate.JsonOptions);
            int skipped = 0;
            var recordsIgnored = new List<string>();
            foreach (QuestTemplate template in loaded ?? [])
            {
                if (string.IsNullOrEmpty(template.Hash) || !templates.TryAdd(template.Hash, template))
                {
                    skipped++;
                    continue;
                }

                if (template.MissionBit is int bit && !MissionBits.IsValid(bit))
                {
                    logger.Warn(string.Format(CultureInfo.InvariantCulture, "Quest {0} MissionBit {1} is outside 0-{2}; ignored",
                        template.Hash, bit, MissionBits.Count - 1));
                    template.MissionBit = null;
                }

                if (template.ExpiresAfterHours is int hours and < 0)
                {
                    string warning = string.Format(CultureInfo.InvariantCulture, "Quest {0} ExpiresAfterHours {1} is negative; ignored",
                        template.Hash, hours);
                    warnings.Add(warning);
                    logger.Warn(warning);
                    template.ExpiresAfterHours = null;
                }

                if (template.ExpiresAfterMinutes is int minutes and < 0)
                {
                    string warning = string.Format(CultureInfo.InvariantCulture, "Quest {0} ExpiresAfterMinutes {1} is negative; ignored",
                        template.Hash, minutes);
                    warnings.Add(warning);
                    logger.Warn(warning);
                    template.ExpiresAfterMinutes = null;
                }

                // Live's dumped compass point stands in for a waypoint nobody wrote by hand.
                if (template.Waypoint == null && template.Waypoints is { Count: > 0 } && template.Waypoints[0] is { Playfield: > 0 } dumped)
                    template.Waypoint = new QuestWaypoint { Playfield = dumped.Playfield, Position = [dumped.X, dumped.Y, dumped.Z] };

                // Items come only from QuestRewards.json, by Reward.Hash; a record left in Quests.json is dropped so it cannot pay.
                if (template.Reward?.Records is { Count: > 0 })
                {
                    recordsIgnored.Add(template.Hash);
                    template.Reward.Records = null;
                }

                // A dungeon quest with bad inputs still loads; giving it is refused with this reason.
                if (template.Dungeon?.Problem(template.Action) is string dungeonProblem)
                {
                    template.LoadProblem = dungeonProblem;
                    warnings.Add("Quest " + template.Hash + ": " + dungeonProblem);
                    logger.Warn(string.Format(CultureInfo.InvariantCulture, "Quest {0}: {1}", template.Hash, dungeonProblem));
                }

                // A hash that does not resolve keeps the quest (its chain still runs); the item is left out when it
                // would be given, and the problem shows in the log and in .quests info.
                if (UnresolvedItem(template) is string unresolved)
                {
                    template.LoadProblem = "item hash " + unresolved + " does not resolve to one item";
                    warnings.Add("Quest " + template.Hash + ": " + template.LoadProblem);
                    logger.Warn(string.Format(CultureInfo.InvariantCulture, "Quest {0}: {1}", template.Hash, template.LoadProblem));
                }
            }

            if (recordsIgnored.Count > 0)
                logger.Warn(string.Format(CultureInfo.InvariantCulture,
                    "{0} quests carry Reward.Records, which are not read; move them to QuestRewards.json: {1}{2}",
                    recordsIgnored.Count, string.Join(", ", recordsIgnored.GetRange(0, Math.Min(8, recordsIgnored.Count))),
                    recordsIgnored.Count > 8 ? ", ..." : string.Empty));
            logger.Info(string.Format(CultureInfo.InvariantCulture, "GameData quests={0} skipped={1} from {2}", templates.Count, skipped, path));

            return templates;
        }

        /// <summary>
        /// Quests by <see cref="QuestTemplate.SpawnQuest"/>. A hash two quests claim gives the first (file order) and is
        /// warned about, so one item use never hands out two steps.
        /// </summary>
        Dictionary<string, QuestTemplate> IndexSpawnQuests(IEnumerable<QuestTemplate> templates, List<string> warnings)
        {
            var bySpawnQuest = new Dictionary<string, QuestTemplate>(StringComparer.Ordinal);
            foreach (QuestTemplate template in templates)
            {
                if (string.IsNullOrWhiteSpace(template.SpawnQuest))
                    continue;

                if (bySpawnQuest.TryAdd(template.SpawnQuest, template))
                    continue;

                string warning = string.Format(CultureInfo.InvariantCulture, "Quest {0} SpawnQuest {1} is already {2}'s; ignored",
                    template.Hash, template.SpawnQuest, bySpawnQuest[template.SpawnQuest].Hash);
                warnings.Add(warning);
                _logger.Warn(warning);
            }

            return bySpawnQuest;
        }

        /// <summary>
        /// Resolves every hash-named start item of <paramref name="template"/> to its template ids for the item's quality.
        /// Returns the first hash that does not resolve, or null. A hash must name one item family (an ItemTemplates.json
        /// leaf) so the quest always hands over the same item.
        /// </summary>
        string? UnresolvedItem(QuestTemplate template)
        {
            var items = new List<QuestRewardItem>(template.StartItems ?? []);

            var leaves = new List<HashInstance>();
            foreach (QuestRewardItem item in items)
            {
                if (string.IsNullOrEmpty(item.Hash))
                    continue;

                leaves.Clear();
                _gameData.CollectHashLeafInstances(item.Hash, leaves);
                // Only the ids come from the hash: the item keeps the quest's Quality, as it did when quests named ids.
                if (leaves.Count != 1 || _minter == null
                    || !_minter.TryRollIds(item.Hash, item.Quality, out int lowId, out int highId, out _))
                {
                    // Left at 0, so the grant leaves it out instead of handing over a wrong item.
                    item.Id = 0;
                    item.HighId = null;
                    return item.Hash;
                }

                item.Id = lowId;
                item.HighId = highId;
            }

            if ((template.Action is QuestTemplate.AssembleAction or QuestTemplate.EquipAction)
                && (template.Objective.SpecItem is not { Length: > 0 } specItem || !_gameData.CanResolveItemHash(specItem)))
                return template.Objective.SpecItem ?? "(no SpecItem)";

            return null;
        }
    }
}
