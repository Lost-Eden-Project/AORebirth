namespace ZoneEngine_New.Core.GameData
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using AORebirth.Modules.Content;

    using ZoneEngine_New.Core.Knubot;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Quests;
    using ZoneEngine_New.Core.Tradeskills;

    using AORebirth.Core.GameData;

    /// <summary>
    /// A GameData catalog that can be read again while the zone runs. A catalog is reloadable only by implementing this
    /// and being registered; nothing becomes reloadable by accident. <see cref="Reload"/> reads its files through the
    /// GameData override folder (<see cref="GameDataPaths.ResolveFile"/>) and swaps an immutable snapshot in whole, so a
    /// lookup sees the old data or the new, never a mix; a file that fails to read or parse keeps the old snapshot.
    /// Called off the playfield tick.
    /// </summary>
    public interface IReloadableGameData
    {
        string Name { get; }

        /// <summary>The GameData-relative files or folders it reads.</summary>
        IReadOnlyList<string> Files { get; }

        GameDataReloadResult Reload();
    }

    /// <summary>
    /// The registered reloadable catalogs, by name, then the modules' own reloadables (module API 1.13,
    /// <c>&lt;module id&gt;/&lt;name&gt;</c>; a module name always holds the separator, so it never shadows a catalog).
    /// One reload runs at a time.
    /// </summary>
    public sealed class GameDataReloadRegistry
    {
        readonly Dictionary<string, IReloadableGameData> _byName = new(StringComparer.OrdinalIgnoreCase);
        readonly string[] _names;
        readonly ZoneEngine_New.Core.Modules.ModuleReloadables? _modules;
        readonly Lock _reloadLock = new();

        /// <param name="catalogs">The registered reloadable catalogs.</param>
        /// <param name="modules">The modules' reloadables.</param>
        /// <param name="fileReloads">The one-call file reloads (<see cref="GameDataFileReload.All"/>), after the catalogs.</param>
        public GameDataReloadRegistry(IEnumerable<IReloadableGameData> catalogs,
            ZoneEngine_New.Core.Modules.ModuleReloadables? modules = null,
            IReadOnlyList<GameDataFileReload>? fileReloads = null)
        {
            ArgumentNullException.ThrowIfNull(catalogs);
            var names = new List<string>();
            foreach (IReloadableGameData catalog in fileReloads == null ? catalogs : [.. catalogs, .. fileReloads])
            {
                if (catalog.Name.Contains(ZoneEngine_New.Core.Modules.ModuleReloadables.Separator))
                    throw new InvalidOperationException("A GameData catalog name cannot hold '"
                        + ZoneEngine_New.Core.Modules.ModuleReloadables.Separator + "': " + catalog.Name + ".");
                if (!_byName.TryAdd(catalog.Name, catalog))
                    throw new InvalidOperationException("Two reloadable GameData catalogs are named " + catalog.Name + ".");
                names.Add(catalog.Name);
            }

            _names = names.ToArray();
            _modules = modules;
        }

        /// <summary>The catalogs, then the module reloadables registered so far.</summary>
        public IReadOnlyList<string> Names
        {
            get
            {
                IReadOnlyList<string> modules = _modules?.Names ?? [];
                return modules.Count == 0 ? _names : [.. _names, .. modules];
            }
        }

        /// <summary>
        /// Reloads <paramref name="name"/>. An unknown name, or a catalog that throws, reports a problem instead of
        /// throwing. Reads files: never call it on a playfield tick.
        /// </summary>
        public GameDataReloadResult Reload(string name)
        {
            IReloadableGameData? catalog = null;
            string trimmed = name?.Trim() ?? string.Empty;
            if (trimmed.Length == 0
                || (!_byName.TryGetValue(trimmed, out catalog) && _modules?.TryGet(trimmed, out catalog) != true)
                || catalog == null)
            {
                return new GameDataReloadResult(name ?? string.Empty, false, 0,
                    ["'" + name + "' is not reloadable; reloadable: " + string.Join(", ", Names)]);
            }

            lock (_reloadLock)
            {
                try
                {
                    return catalog.Reload();
                }
                catch (Exception exception)
                {
                    return new GameDataReloadResult(catalog.Name, false, 0, [exception.GetType().Name + ": " + exception.Message]);
                }
            }
        }

        /// <summary>
        /// The Playfields reload with its report per playfield (module API 1.20), under the same one-at-a-time lock.
        /// Reads files and waits on playfield ticks: never call it on a playfield tick.
        /// </summary>
        public PlayfieldReloadResult ReloadPlayfields(IReadOnlyCollection<int>? playfieldIds)
        {
            if (!_byName.TryGetValue(PlayfieldsReload.ReloadName, out IReloadableGameData? catalog)
                || catalog is not PlayfieldsReload playfields)
                return new PlayfieldReloadResult(false, 0, [], ["this zone does not reload Playfields"]);

            lock (_reloadLock)
            {
                try
                {
                    return playfields.Reload(playfieldIds);
                }
                catch (Exception exception)
                {
                    return new PlayfieldReloadResult(false, 0, [], [exception.GetType().Name + ": " + exception.Message]);
                }
            }
        }
    }

    /// <summary>MonsterCombatRules.json: NPC features (via NpcTemplates' RuleFeatures), hates and pets.</summary>
    public sealed class MonsterCombatRulesReload(IGameData gameData) : IReloadableGameData
    {
        public string Name => MonsterCombatRulesCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [MonsterCombatRulesCatalog.FileName];

        public GameDataReloadResult Reload() => MonsterCombatRulesCatalog.Reload(gameData.RootPath);
    }

    /// <summary>NpcTemplates.json, swapped inside <see cref="GameDataStore"/>.</summary>
    public sealed class NpcTemplatesReload(IGameData gameData) : IReloadableGameData
    {
        public string Name => "NpcTemplates";

        public IReadOnlyList<string> Files { get; } = [GameDataPaths.NpcTemplatesFileName];

        public GameDataReloadResult Reload()
            => gameData is GameDataStore store
                ? store.ReloadNpcTemplates()
                : new GameDataReloadResult(Name, false, 0, ["this zone's GameData does not reload NpcTemplates"]);
    }

    /// <summary>GameData/NpcScripts. Running scripts keep their program until the NPC respawns.</summary>
    public sealed class NpcScriptsReload(NpcScriptCatalog scripts) : IReloadableGameData
    {
        public string Name => NpcScriptCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [NpcScriptCatalog.DirectoryName];

        public GameDataReloadResult Reload() => scripts.Reload();
    }

    /// <summary>
    /// ItemTemplates.json, the hash catalog inside <see cref="GameDataStore"/>. Knubot item conditions resolve hashes
    /// when the scripts load, so a successful reload reloads Knubot too. The minter's per-hash QL caches were built from
    /// the old catalog, so they are dropped as well.
    /// </summary>
    public sealed class ItemTemplatesReload(IGameData gameData, KnubotCatalog knubot,
        ZoneEngine_New.Core.Inventory.HashItemMinter minter)
        : IReloadableGameData
    {
        public string Name => "ItemTemplates";

        public IReadOnlyList<string> Files { get; } = [GameDataPaths.ItemTemplatesFileName];

        public GameDataReloadResult Reload()
        {
            if (gameData is not GameDataStore store)
                return new GameDataReloadResult(Name, false, 0, ["this zone's GameData does not reload ItemTemplates"]);

            GameDataReloadResult items = store.ReloadHashItems();
            if (!items.Ok)
                return items;

            minter.ClearCaches();
            KnubotLoadResult scripts = knubot.Reload();
            if (scripts.Problems.Count == 0)
                return items;

            var problems = new List<string>(items.Problems);
            foreach (string problem in scripts.Problems)
                problems.Add("Knubot: " + problem);
            return new GameDataReloadResult(Name, true, items.Entries, problems);
        }
    }

    /// <summary>
    /// items.dat, swapped inside <see cref="ZoneEngine_New.Core.Inventory.ItemTemplateCatalog"/>. The minter's per-hash QL
    /// spans were read from the old templates and Knubot item conditions resolve AOIDs when the scripts load, so a
    /// successful reload drops the minter caches and reloads Knubot. Items already built, static dynels and playfield
    /// triggers keep the templates they were built from until they are built again.
    /// </summary>
    public sealed class ItemsDatReload(ZoneEngine_New.Core.Inventory.IItemTemplateCatalog catalog, KnubotCatalog knubot,
        ZoneEngine_New.Core.Inventory.HashItemMinter minter)
        : IReloadableGameData
    {
        public string Name => ZoneEngine_New.Core.Inventory.ItemTemplateCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [ZoneEngine_New.Core.Inventory.ItemTemplateCatalog.FileName];

        public GameDataReloadResult Reload()
        {
            if (catalog is not ZoneEngine_New.Core.Inventory.ItemTemplateCatalog items)
                return new GameDataReloadResult(Name, false, 0, ["this zone's item catalog does not reload items.dat"]);

            GameDataReloadResult loaded = items.Reload();
            if (!loaded.Ok)
                return loaded;

            minter.ClearCaches();
            KnubotLoadResult scripts = knubot.Reload();
            if (scripts.Problems.Count == 0)
                return loaded;

            var problems = new List<string>(loaded.Problems);
            foreach (string problem in scripts.Problems)
                problems.Add("Knubot: " + problem);
            return new GameDataReloadResult(Name, true, loaded.Entries, problems);
        }
    }

    /// <summary>Tradeskills.json, swapped inside <see cref="TradeskillService"/>.</summary>
    public sealed class TradeskillsReload(TradeskillService tradeskills) : IReloadableGameData
    {
        public string Name => TradeskillCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [TradeskillCatalog.FileName];

        public GameDataReloadResult Reload() => tradeskills.ReloadCatalog();
    }

    /// <summary>
    /// Quests.json. A quest a player already holds keeps its template until it is accepted again. Knubot quest
    /// conditions and effects resolve quest hashes when the scripts load, so a successful reload reloads Knubot too.
    /// </summary>
    public sealed class QuestsReload(QuestCatalog quests, KnubotCatalog knubot) : IReloadableGameData
    {
        public string Name => QuestCatalog.ReloadName;

        public IReadOnlyList<string> Files { get; } = [QuestCatalog.FileName];

        public GameDataReloadResult Reload()
        {
            GameDataReloadResult loaded = quests.Reload();
            if (!loaded.Ok)
                return loaded;

            KnubotLoadResult scripts = knubot.Reload();
            if (scripts.Problems.Count == 0)
                return loaded;

            var problems = new List<string>(loaded.Problems);
            foreach (string problem in scripts.Problems)
                problems.Add("Knubot: " + problem);
            return new GameDataReloadResult(Name, true, loaded.Entries, problems);
        }
    }

    /// <summary>
    /// Missions/Missions.json, with Dungeons/*.json (the missions are validated against the presets, so both swap
    /// together). An accepted mission keeps what it froze at acceptance; one accepted afterwards, or a terminal offer
    /// accepted afterwards, resolves its mission name against the new definitions.
    /// </summary>
    public sealed class MissionsReload(ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator dungeons) : IReloadableGameData
    {
        public string Name => ZoneEngine_New.Core.Quests.Dungeons.MissionDefinitions.ReloadName;

        public IReadOnlyList<string> Files { get; } = [ZoneEngine_New.Core.Quests.Dungeons.MissionDefinitions.RelativePath];

        public GameDataReloadResult Reload() => dungeons.ReloadMissions();
    }

    /// <summary>
    /// Dungeons/Defaults.json, Layouts.json, Population.json, Chests.json, Objectives.json and Families.json, with
    /// Missions/Missions.json (see <see cref="MissionsReload"/>). Dungeons/Static and Dungeons/Sites are
    /// <see cref="ZoneEngine_New.Core.Quests.Dungeons.Static.StaticDungeonsReload"/>'s.
    /// </summary>
    public sealed class DungeonsReload(ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator dungeons) : IReloadableGameData
    {
        public string Name => ZoneEngine_New.Core.Quests.Dungeons.DungeonPresets.ReloadName;

        public IReadOnlyList<string> Files => ZoneEngine_New.Core.Quests.Dungeons.DungeonPresets.Files;

        public GameDataReloadResult Reload() => dungeons.ReloadDungeons();
    }

    /// <summary>
    /// DungeonEntrances.json: the ACG styles' entrance rooms, exit doors, main halls and floor-transition rooms. The styles
    /// loaded so far are dropped; the next dungeon built of a style reads its rooms and entrances again. A dungeon frozen
    /// before the reload is built from its plan with the new rooms, so adding entrances to a style that had none changes
    /// nothing accepted, while changing a style's existing rows can change its accepted dungeons when they next build.
    /// </summary>
    public sealed class DungeonEntrancesReload(ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator dungeons) : IReloadableGameData
    {
        public string Name => "DungeonEntrances";

        public IReadOnlyList<string> Files { get; } = [AORebirth.DungeonGenerator.DungeonEntranceMap.FileName];

        public GameDataReloadResult Reload() => dungeons.ReloadEntrances();
    }

    /// <summary>
    /// GameData/Playfields: every playfield that is not running reads its files (Spawns.json, Npcs, metadata, Dynels.dat,
    /// ExitProxyDoors.json, ...) from disk again the next time it is built, and the exit-proxy door index is rebuilt.
    /// Every running playfield reads its Spawns.json and Districts.json again and applies them in place
    /// (<see cref="ZoneEngine_New.Core.Playfield.PlayfieldManager.ReloadRunningPlayfieldSpawns"/>); its other files apply
    /// when it unloads, or when <c>.playfield reload</c> rebuilds it.
    /// </summary>
    public sealed class PlayfieldsReload(Lazy<ZoneEngine_New.Core.Playfield.PlayfieldManager> playfields) : IReloadableGameData
    {
        public const string ReloadName = "Playfields";

        public string Name => ReloadName;

        public IReadOnlyList<string> Files { get; } = [GameDataPaths.PlayfieldsFolderName];

        /// <summary>Entries: the idle playfields released. Problems: each playfield's, prefixed with its id.</summary>
        public GameDataReloadResult Reload()
        {
            PlayfieldReloadResult result = Reload(null);
            var problems = new List<string>(result.Problems);
            foreach (PlayfieldSpawnReload playfield in result.Playfields)
            {
                foreach (string problem in playfield.Problems)
                    problems.Add("playfield " + playfield.PlayfieldId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ": " + problem);
            }

            return new GameDataReloadResult(Name, result.Ok, result.Released, problems);
        }

        /// <summary>The same with its report per playfield (module API 1.20), for <paramref name="playfieldIds"/> or all.</summary>
        public PlayfieldReloadResult Reload(IReadOnlyCollection<int>? playfieldIds)
            => playfields.Value.ReloadPlayfields(playfieldIds);
    }

    /// <summary>GameData/Knubot plus its own AO_REBIRTH_KNUBOT_PATH overlay (<see cref="KnubotCatalog.Reload"/>).</summary>
    public sealed class KnubotReload(KnubotCatalog knubot) : IReloadableGameData
    {
        public string Name => "Knubot";

        public IReadOnlyList<string> Files { get; } = ["Knubot"];

        public GameDataReloadResult Reload()
        {
            KnubotLoadResult result = knubot.Reload();
            return new GameDataReloadResult(Name, true, result.Loaded, result.Problems);
        }
    }

    /// <summary>The names the GameDataStore-held files reload under.</summary>
    public static class GameDataStoreReloadNames
    {
        public const string MonsterWeapons = "MonsterWeapons";
        public const string VendingMachines = "VendingMachines";
        public const string MonsterData = "MonsterData";
        public const string Xp = "Xp";
        public const string AlienXp = "AlienXp";
        public const string Respawn = "Respawn";
        public const string ComboNames = "ComboNames";
        public const string Organizations = "Organizations";
        public const string SpawnExclusions = "SpawnExclusions";
    }

    /// <summary>
    /// A reloadable catalog whose reload is one call: the GameDataStore tables, the per-root caches
    /// (<see cref="ReloadableRootCache{T}"/>) and the per-login catalogs (<see cref="ReloadableRuntimeCatalog{T}"/>).
    /// </summary>
    public sealed class GameDataFileReload(string name, IReadOnlyList<string> files, Func<GameDataReloadResult> reload)
        : IReloadableGameData
    {
        public string Name { get; } = name;

        public IReadOnlyList<string> Files { get; } = files;

        public GameDataReloadResult Reload() => reload();

        /// <summary>
        /// Every file-backed catalog that reloads with one call, for <paramref name="gameData"/>. A GameData that is not
        /// a <see cref="GameDataStore"/> (tests) gets only the catalogs that do not live in the store.
        /// </summary>
        public static IReadOnlyList<GameDataFileReload> All(IGameData gameData, NoKillXpFamilyCatalog noKillXp,
            ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator dungeons)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(noKillXp);
            ArgumentNullException.ThrowIfNull(dungeons);
            string root = gameData.RootPath;
            var reloads = new List<GameDataFileReload>
            {
                new(ZoneEngine_New.Core.Pets.PetTypeCatalog.ReloadName, [ZoneEngine_New.Core.Pets.PetTypeCatalog.FileName],
                    () => ZoneEngine_New.Core.Pets.PetTypeCatalog.Reload(root)),
                new(ZoneEngine_New.Core.Pets.PetReplyCatalog.ReloadName, [ZoneEngine_New.Core.Pets.PetReplyCatalog.FileName],
                    () => ZoneEngine_New.Core.Pets.PetReplyCatalog.Reload(root)),
                new(ZoneEngine_New.Core.WorldSimulation.WaterExitCatalog.ReloadName,
                    [ZoneEngine_New.Core.WorldSimulation.WaterExitCatalog.FileName],
                    () => ZoneEngine_New.Core.WorldSimulation.WaterExitCatalog.Reload(root)),
                new(ZoneEngine_New.Core.Helpers.ArMultiplierTable.ReloadName, [ZoneEngine_New.Core.Helpers.ArMultiplierTable.FileName],
                    () => ZoneEngine_New.Core.Helpers.ArMultiplierTable.Reload(root)),
                new(ZoneEngine_New.Core.Helpers.StealthMultiplierTable.ReloadName,
                    [ZoneEngine_New.Core.Helpers.StealthMultiplierTable.FileName],
                    () => ZoneEngine_New.Core.Helpers.StealthMultiplierTable.Reload(root)),
                new(ZoneEngine_New.Core.Inventory.ItemBehaviorContent.ReloadName,
                    [ZoneEngine_New.Core.Inventory.ItemBehaviorContent.FileName],
                    () => ZoneEngine_New.Core.Inventory.ItemBehaviorContent.Reload(root)),
                new(SkillCatalog.ReloadName,
                    [GameDataPaths.SkillTrickleFileName, GameDataPaths.SkillCostsFileName, GameDataPaths.AbilityCostsFileName],
                    () => SkillCatalog.Reload(root)),
                new(PerkCatalog.ReloadName, [GameDataPaths.PerksFileName], () => PerkCatalog.Reload(root)),
                new(PerkActionCatalog.ReloadName, [GameDataPaths.PerkActionsFileName], () => PerkActionCatalog.Reload(root)),
                new(ResearchCatalog.ReloadName, [GameDataPaths.ResearchFileName], () => ResearchCatalog.Reload(root)),
                new(ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator.DoorStylesReloadName,
                    [ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator.DoorStylesFileName], dungeons.ReloadDoorStyles),
                new(ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator.GenerationReloadName,
                    [ZoneEngine_New.Core.Quests.Dungeons.DungeonLayoutGenerator.GenerationFileName], dungeons.ReloadGeneration),
                new(ZoneEngine_New.Core.Teams.TeamLevelEligibility.ReloadName,
                    [ZoneEngine_New.Core.Teams.TeamLevelEligibility.RelativePath],
                    () => ZoneEngine_New.Core.Teams.TeamLevelEligibility.Current.Reload(root)),
            };

            if (gameData is not GameDataStore store)
                return reloads;

            reloads.Add(new(GameDataStoreReloadNames.MonsterWeapons, [GameDataPaths.MonsterWeaponsFileName], store.ReloadMonsterWeapons));
            reloads.Add(new(GameDataStoreReloadNames.VendingMachines, [GameDataPaths.VendingMachinesFileName], store.ReloadVendingMachines));
            reloads.Add(new(GameDataStoreReloadNames.MonsterData, [GameDataPaths.MonsterDataFileName], store.ReloadMonsterData));
            // Xp.json's level rows and its NoKillXpFamilies list are one file: reloading it reloads both.
            reloads.Add(new(GameDataStoreReloadNames.Xp, [GameDataPaths.XpFileName], () => Combine(
                GameDataStoreReloadNames.Xp, store.ReloadXpLevels(), noKillXp.Reload())));
            reloads.Add(new(GameDataStoreReloadNames.AlienXp, [GameDataPaths.AlienXpFileName], () =>
            {
                GameDataReloadResult loaded = store.ReloadAlienXpLevels();
                if (loaded.Ok)
                    AORebirth.Stats.SpecialStats.XPTable.ReloadAlienXp();
                return loaded;
            }));
            reloads.Add(new(GameDataStoreReloadNames.Respawn, [GameDataPaths.RespawnFileName, GameDataPaths.NewCharacterFileName],
                store.ReloadRespawnContent));
            reloads.Add(new(GameDataStoreReloadNames.ComboNames, [GameDataPaths.ComboNamesFileName], store.ReloadComboNames));
            reloads.Add(new(GameDataStoreReloadNames.Organizations,
                [GameDataPaths.OrganizationsFileName, GameDataPaths.GoverningFormsFileName], store.ReloadOrganizations));
            reloads.Add(new(GameDataStoreReloadNames.SpawnExclusions, [GameDataPaths.SpawnExclusionsFileName],
                store.ReloadSpawnExclusions));
            return reloads;
        }

        /// <summary>Two reloads of one file reported as one: ok only when both are; their problems, prefixed.</summary>
        static GameDataReloadResult Combine(string name, GameDataReloadResult first, GameDataReloadResult second)
        {
            if (first.Problems.Count == 0 && second.Problems.Count == 0)
                return new GameDataReloadResult(name, first.Ok && second.Ok, first.Entries, []);

            var problems = new List<string>(first.Problems.Count + second.Problems.Count);
            foreach (string problem in first.Problems)
                problems.Add(first.Name + ": " + problem);
            foreach (string problem in second.Problems)
                problems.Add(second.Name + ": " + problem);
            return new GameDataReloadResult(name, first.Ok && second.Ok, first.Entries, problems);
        }
    }
}
