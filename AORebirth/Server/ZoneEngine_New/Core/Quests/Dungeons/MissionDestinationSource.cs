namespace ZoneEngine_New.Core.Quests.Dungeons
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using Utility.GameData.Missions;

    /// <summary>
    /// Missions/Destinations/MissionEntrancePlacements.json, the mission entrances on Rubi-Ka, read through the GameData
    /// override folder and swapped whole by a reload. A lookup takes <see cref="Current"/> once and sees the old
    /// placements or the new ones. An accepted mission keeps the entrance identity it froze, so after a reload it finds
    /// its entrance only while the new file still lists that identity.
    /// </summary>
    public sealed class MissionDestinationSource
    {
        /// <summary>The name the placements reload under.</summary>
        public const string ReloadName = "MissionDestinations";

        public const string RelativePath = "Missions/Destinations/MissionEntrancePlacements.json";

        readonly string? _root;
        volatile MissionDestinationCatalog _current;

        /// <summary>Loads <paramref name="gameDataRoot"/>'s placements; throws when they do not load (startup).</summary>
        public MissionDestinationSource(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            _root = gameDataRoot;
            _current = Load(gameDataRoot);
        }

        MissionDestinationSource(MissionDestinationCatalog fixedCatalog)
        {
            _current = fixedCatalog ?? throw new ArgumentNullException(nameof(fixedCatalog));
        }

        /// <summary>A source that always serves <paramref name="catalog"/> and does not reload (tests, tools).</summary>
        public static implicit operator MissionDestinationSource(MissionDestinationCatalog catalog) => new(catalog);

        public MissionDestinationCatalog Current => _current;

        /// <summary>Reads the file again and swaps it in; a file that fails to read or validate keeps the current one.</summary>
        public GameDataReloadResult Reload()
        {
            if (_root == null)
                return new GameDataReloadResult(ReloadName, false, _current.Count, ["these mission destinations are fixed"]);

            MissionDestinationCatalog loaded;
            try
            {
                loaded = Load(_root);
            }
            catch (Exception exception)
            {
                // The catalog's own validation throws its own exception types; any failure keeps the current file.
                return new GameDataReloadResult(ReloadName, false, _current.Count, [RelativePath + ": " + exception.Message]);
            }

            _current = loaded;
            return new GameDataReloadResult(ReloadName, true, loaded.Count, []);
        }

        /// <summary>The override folder's copy when it has one, else the shipped file.</summary>
        static MissionDestinationCatalog Load(string root)
        {
            string file = GameDataPaths.ResolveFile(root, RelativePath);
            string? overrideRoot = GameDataPaths.ResolveOverrideRoot();
            bool fromOverride = overrideRoot != null && file.StartsWith(overrideRoot, StringComparison.OrdinalIgnoreCase);
            return MissionDestinationCatalog.Load(fromOverride ? overrideRoot! : root);
        }
    }

    /// <summary>
    /// The mission destinations (<see cref="MissionDestinationSource"/>). Static dungeons resolve their world entrances
    /// against them when they load, so a successful reload reloads StaticDungeons too.
    /// </summary>
    public sealed class MissionDestinationsReload(MissionDestinationSource source, Static.StaticDungeonCatalog staticDungeons)
        : ZoneEngine_New.Core.GameData.IReloadableGameData
    {
        public string Name => MissionDestinationSource.ReloadName;

        public IReadOnlyList<string> Files { get; } = [MissionDestinationSource.RelativePath];

        public GameDataReloadResult Reload()
        {
            GameDataReloadResult loaded = source.Reload();
            if (!loaded.Ok)
                return loaded;

            GameDataReloadResult statics = staticDungeons.Reload();
            if (statics.Problems.Count == 0)
                return loaded;

            var problems = new List<string>(loaded.Problems);
            foreach (string problem in statics.Problems)
                problems.Add("StaticDungeons: " + problem);
            return new GameDataReloadResult(Name, true, loaded.Entries, problems);
        }
    }
}
