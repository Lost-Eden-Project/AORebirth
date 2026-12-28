namespace ZoneEngine_New.Core.GameData
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;

    using AODB.Common.RDBObjects;

    using AORebirth.Core.GameData;
    using AORebirth.World.Collision;

    using Utility;

    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// Loads and caches the GameData tree from the runtime GameData root.
    /// <see cref="GameDataPaths.EnvironmentVariableName"/> overrides the directory beside the process.
    /// There is no path search. Missing root files log and degrade gracefully.
    /// </summary>
    public sealed class GameDataStore : IGameData
    {
        private static readonly JsonSerializerOptions CatalogJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions MetaDataJsonOptions = new()
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions SpawnsJsonOptions = new()
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly Lock _playfieldSync = new();
        private readonly IZoneLogger _logger;
        // NpcTemplates.json and ItemTemplates.json are swapped whole by a reload (ReloadNpcTemplates /
        // ReloadHashItems); every lookup reads the field once.
        private volatile NpcTemplateCatalog _npcTemplates = new(
            new Dictionary<string, string[]>(StringComparer.Ordinal),
            new Dictionary<string, NpcLeaf>(StringComparer.Ordinal));
        // MonsterWeapons, VendingMachines, MonsterData, Xp and AlienXp are swapped whole as well: a reload builds new
        // tables and assigns the field, so a reader on a tick sees the old tables or the new, never a half-filled one.
        private volatile Dictionary<string, int[]> _monsterWeapons =
            new(StringComparer.Ordinal);
        private volatile HashItemCatalog _hashItems = new(
            new Dictionary<string, string[]>(StringComparer.Ordinal),
            new Dictionary<string, HashInstance>(StringComparer.Ordinal));
        private volatile Dictionary<int, VendingMachineDefinition> _vendingMachines = new();
        private volatile MonsterDataTables _monsterData = MonsterDataTables.Empty;
        private volatile Dictionary<int, XpLevelEntry> _xpLevels = new();
        private volatile Dictionary<int, AlienXpLevelEntry> _alienXpLevels = new();
        private volatile RespawnContentCatalog _respawnContent = RespawnContentCatalog.Empty;
        private volatile ComboNameCatalog _comboNames = ComboNameCatalog.Empty;
        private volatile ZoneEngine_New.Core.Organizations.OrganizationRules _organizations =
            ZoneEngine_New.Core.Organizations.OrganizationRules.Disabled("Not loaded yet.");
        private volatile SpawnExclusionCatalog _spawnExclusions = SpawnExclusionCatalog.Empty;
        private readonly Dictionary<int, PlayfieldMetaData?> _playfieldMetaData = new();
        private readonly Dictionary<int, PlayfieldSpawnsData> _playfieldSpawns = new();
        private readonly Dictionary<int, PlayfieldNpcContentCatalog> _playfieldNpcs = new();
        private readonly Dictionary<int, Lazy<PlayfieldGeometryData>> _playfieldGeometry = new();
        // One geometry read at a time. Never taken under _playfieldSync, which every tick asking for cached files takes.
        private readonly object _geometryReadSync = new();
        private readonly Dictionary<int, uint?> _playfieldCharacterAppearanceOverrides = new();
        private readonly Dictionary<int, int[]?> _exitProxyDoorAllowLists = new();
        private readonly Dictionary<int, int[]?> _dungeonExitDoors = new();
        private readonly Lock _exitProxySync = new();
        private volatile Dictionary<int, int[]>? _exitProxyDoorsByPlayfield;
        private readonly TeleportDestinationCatalog? _teleportDestinations;

        public GameDataStore(IZoneLogger logger, TeleportDestinationCatalog? teleportDestinations = null)
            : this(logger, teleportDestinations, GameDataPaths.ResolveRuntimeRoot())
        {
        }

        internal GameDataStore(IZoneLogger logger, TeleportDestinationCatalog? teleportDestinations, string gameDataRoot)
        {
            ArgumentNullException.ThrowIfNull(logger);
            _logger = logger;
            _teleportDestinations = teleportDestinations;

            RootPath = Path.GetFullPath(gameDataRoot);
            PlayfieldsPath = Path.Combine(RootPath, GameDataPaths.PlayfieldsFolderName);

            EnsureRootExists();
            _respawnContent = RespawnContentCatalog.Load(RootPath);
            // Startup is the one place a broken start location may stop the engine: never on a tick. A reload with one
            // keeps the old catalog (ReloadRespawnContent).
            if (_respawnContent.StartLocationError is string startLocationError)
                throw new InvalidDataException("Invalid NewCharacter.json: " + startLocationError);
            ReloadNpcTemplates();
            ReloadMonsterWeapons();
            _comboNames = ComboNameCatalog.Load(RootPath, _logger);
            _organizations = ZoneEngine_New.Core.Organizations.OrganizationRules.Load(RootPath, _logger);
            _spawnExclusions = SpawnExclusionCatalog.Load(RootPath, _logger);
            ReloadHashItems();
            ReloadVendingMachines();
            ReloadMonsterData();
            ReloadXpLevels();
            ReloadAlienXpLevels();
        }

        public string RootPath { get; }

        public RespawnContentCatalog RespawnContent => _respawnContent;

        public ComboNameCatalog ComboNames => _comboNames;

        public ZoneEngine_New.Core.Organizations.OrganizationRules Organizations => _organizations;

        public SpawnExclusionCatalog SpawnExclusions => _spawnExclusions;

        public string PlayfieldsPath { get; }

        public int MobTemplateCount => _npcTemplates.LeafCount;

        public int HashTemplateCount => _hashItems.CategoryCount;

        public int HashInstanceCount => _hashItems.InstanceCount;

        public int VendingMachineCount => _vendingMachines.Count;

        public int MonsterDataCount => _monsterData.CatMeshByMonsterData.Count;

        public int XpLevelCount => _xpLevels.Count;

        public bool TryGetXpLevel(int level, out XpLevelEntry entry)
        {
            if (level <= 0)
            {
                entry = null!;
                return false;
            }

            return _xpLevels.TryGetValue(level, out entry!);
        }

        public int AlienXpLevelCount => _alienXpLevels.Count;

        public bool TryGetAlienXpLevel(int level, out AlienXpLevelEntry entry)
        {
            if (level <= 0)
            {
                entry = null!;
                return false;
            }

            return _alienXpLevels.TryGetValue(level, out entry!);
        }

        public bool CanResolveMobHash(string hash)
            => _npcTemplates.CanResolve(hash);

        public bool HasMobTemplate(string hash)
            => _npcTemplates.HasTemplate(hash);

        public bool TryGetMobTemplate(string hash, out MobTemplate template)
        {
            template = null!;
            NpcTemplateCatalog templates = _npcTemplates;
            if (string.IsNullOrEmpty(hash) || !templates.TryGetLeaf(hash, out NpcLeaf leaf))
                return false;

            template = NpcTemplateCatalog.Materialize(leaf, leaf.MinLevel, templates.RuleFeatures?.Invoke(leaf.Hash));
            return true;
        }

        public bool TryResolveMobTemplate(string hash, int? level, out MobTemplate template)
        {
            NpcTemplateCatalog templates = _npcTemplates;
            if (templates.CanResolve(hash))
                return templates.TryResolve(hash, level, out template);

            template = null!;
            return false;
        }

        public Dictionary<int, int> ComposeNpcStats(MobTemplate template, int? level)
        {
            ArgumentNullException.ThrowIfNull(template);
            return new Dictionary<int, int>(template.Stats);
        }

        public MobTemplate RequireMobTemplate(string hash)
        {
            if (TryResolveMobTemplate(hash, null, out MobTemplate template))
                return template;

            throw new KeyNotFoundException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Mob template hash '{0}' not found",
                    hash));
        }

        public bool TryGetMonsterWeapon(string hash, out int[] ids)
        {
            if (string.IsNullOrEmpty(hash) || !_monsterWeapons.TryGetValue(hash, out int[]? found))
            {
                ids = [];
                return false;
            }

            ids = found;
            return ids.Length > 0;
        }

        public bool TryGetHashTemplate(string hash, out IReadOnlyList<string> childHashes)
            => _hashItems.TryGetCategory(hash, out childHashes);

        public bool TryGetHashInstance(string hash, out HashInstance instance)
            => _hashItems.TryGetInstance(hash, out instance);

        public IReadOnlyCollection<HashInstance> ItemFamilies => _hashItems.Instances;

        public bool TryGetAssignedItemHash(int lowId, int highId, out string hash)
            => _hashItems.TryGetAssignedHash(lowId, highId, out hash);

        public bool TryResolveHashInstance(string hash, out HashInstance instance)
            => _hashItems.TryResolveInstance(hash, out instance);

        public bool CanResolveItemHash(string hash)
            => _hashItems.CanResolveItem(hash);

        public void CollectHashSpawns(string hash, List<HashInstance> into)
            => _hashItems.CollectSpawns(hash, into);

        public void CollectHashSpawns(string hash, List<HashInstance> into, Func<string, string, bool> canPick)
            => _hashItems.CollectSpawns(hash, into, canPick);

        public bool IsSpawnAllItemHash(string hash)
            => _hashItems.IsSpawnAll(hash);

        public void CollectMobSpawns(string hash, int? level, List<MobTemplate> into)
            => _npcTemplates.CollectSpawns(hash, level, into);

        public bool MobSpawnsWithin(string hash, int level, int low, int high)
            => _npcTemplates.SpawnsWithin(hash, level, low, high);

        public void CollectHashLeafInstances(string hash, List<HashInstance> into)
            => _hashItems.CollectLeafInstances(hash, into);

        public bool TryGetVendingMachine(int templateId, out VendingMachineDefinition definition)
        {
            if (templateId <= 0)
            {
                definition = null!;
                return false;
            }

            return _vendingMachines.TryGetValue(templateId, out definition!);
        }

        public bool TryGetCatMesh(int monsterData, out int catMesh)
        {
            if (monsterData <= 0)
            {
                catMesh = 0;
                return false;
            }

            return _monsterData.CatMeshByMonsterData.TryGetValue(monsterData, out catMesh);
        }

        public bool TryGetCatMeshCharRadius(int catMesh, out int charRadius)
        {
            charRadius = 0;
            return catMesh > 0 && _monsterData.CharRadiusByCatMesh.TryGetValue(catMesh, out charRadius) && charRadius > 0;
        }

        public bool TryGetMonsterBodyStats(int monsterData, out int? mass, out int? charRadius)
        {
            mass = null;
            charRadius = null;
            if (monsterData <= 0
                || !_monsterData.BodyStatsByMonsterData.TryGetValue(monsterData, out (int? Mass, int? CharRadius) body))
                return false;

            mass = body.Mass;
            charRadius = body.CharRadius;
            return true;
        }

        public bool TryGetMonsterFeatures(int monsterData, out int features)
        {
            features = 0;
            return monsterData > 0 && _monsterData.FeaturesByMonsterData.TryGetValue(monsterData, out features);
        }

        public bool TryGetPlayfieldCharacterAppearanceOverride(int playfieldId, out uint monsterData)
        {
            monsterData = 0;
            if (playfieldId <= 0)
                return false;

            lock (_playfieldSync)
            {
                if (!_playfieldCharacterAppearanceOverrides.TryGetValue(playfieldId, out uint? cached))
                {
                    cached = ReadPlayfieldCharacterAppearanceOverride(playfieldId);
                    _playfieldCharacterAppearanceOverrides[playfieldId] = cached;
                }

                if (!cached.HasValue)
                    return false;

                monsterData = cached.Value;
                return true;
            }
        }

        public PlayfieldMetaData? GetPlayfieldMetaData(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);

            lock (_playfieldSync)
            {
                if (_playfieldMetaData.TryGetValue(playfieldId, out PlayfieldMetaData? cached))
                    return cached;

                PlayfieldMetaData? loaded = ReadPlayfieldMetaData(playfieldId);
                _playfieldMetaData[playfieldId] = loaded;
                return loaded;
            }
        }

        public PlayfieldSpawnsData GetPlayfieldSpawns(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);

            lock (_playfieldSync)
            {
                if (_playfieldSpawns.TryGetValue(playfieldId, out PlayfieldSpawnsData? cached))
                    return cached;

                PlayfieldSpawnsData loaded = ReadPlayfieldSpawns(playfieldId);
                _playfieldSpawns[playfieldId] = loaded;
                return loaded;
            }
        }

        /// <summary>
        /// Reads <paramref name="playfieldId"/>'s Spawns.json from disk again and caches it in place of what the playfield
        /// was built from (the running-playfield spawn reload). A file that fails to read or validate throws
        /// <see cref="InvalidDataException"/> and leaves the cache as it was. Reads a file: never call it on a tick.
        /// </summary>
        internal PlayfieldSpawnsData ReloadPlayfieldSpawns(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);
            PlayfieldSpawnsData loaded = ReadPlayfieldSpawns(playfieldId);
            lock (_playfieldSync)
                _playfieldSpawns[playfieldId] = loaded;
            return loaded;
        }


        public PlayfieldNpcContentCatalog GetPlayfieldNpcs(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);

            lock (_playfieldSync)
            {
                if (_playfieldNpcs.TryGetValue(playfieldId, out PlayfieldNpcContentCatalog? cached))
                    return cached;

                PlayfieldNpcContentCatalog loaded = PlayfieldNpcContentCatalog.Load(RootPath, playfieldId);
                _playfieldNpcs[playfieldId] = loaded;
                return loaded;
            }
        }

        public PlayfieldGeometryData GetPlayfieldGeometry(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);

            Lazy<PlayfieldGeometryData>? geometry;
            lock (_playfieldSync)
            {
                if (!_playfieldGeometry.TryGetValue(playfieldId, out geometry))
                    _playfieldGeometry[playfieldId] = geometry = new Lazy<PlayfieldGeometryData>(() =>
                    {
                        lock (_geometryReadSync)
                            return ReadPlayfieldGeometry(playfieldId);
                    });
            }

            // Read outside the lock: it takes tens of milliseconds, and every tick that asks for any playfield's cached
            // files takes that lock. Callers of the same playfield wait for the one read.
            try
            {
                return geometry.Value;
            }
            catch
            {
                // A failed read is tried again by the next caller.
                lock (_playfieldSync)
                {
                    if (_playfieldGeometry.TryGetValue(playfieldId, out Lazy<PlayfieldGeometryData>? failed) && ReferenceEquals(failed, geometry))
                        _playfieldGeometry.Remove(playfieldId);
                }

                throw;
            }
        }

        public bool IsPlayfieldGeometryLoaded(int playfieldId)
        {
            lock (_playfieldSync)
                return LoadedGeometry(playfieldId) != null;
        }

        /// <summary>The playfield's geometry when it has been read, without waiting for a read under way. Under the lock.</summary>
        PlayfieldGeometryData? LoadedGeometry(int playfieldId)
            => _playfieldGeometry.TryGetValue(playfieldId, out Lazy<PlayfieldGeometryData>? geometry) && geometry.IsValueCreated
                ? geometry.Value
                : null;

        /// <summary>From the cached geometry when the playfield has been built, else from Dynels.dat alone (not cached).</summary>
        public PlayfieldDynel? FindPlacedDynel(int playfieldId, int identityType, int identityInstance)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);
            PlayfieldDynels? dynels;
            lock (_playfieldSync)
                dynels = LoadedGeometry(playfieldId)?.Dynels;
            dynels ??= ReadPlayfieldDynels(playfieldId);
            foreach (PlayfieldDynel dynel in dynels?.Dynels ?? [])
                if (dynel.IdentityType == identityType && dynel.IdentityInstance == identityInstance)
                    return dynel;
            return null;
        }

        /// <summary>Drops reloadable data for a fully retired ordinary world, preserving global catalogs.</summary>
        internal void ReleasePlayfieldCache(int playfieldId)
        {
            lock (_playfieldSync)
            {
                _playfieldMetaData.Remove(playfieldId);
                _playfieldSpawns.Remove(playfieldId);
                _playfieldNpcs.Remove(playfieldId);
                _playfieldGeometry.Remove(playfieldId);
                _playfieldCharacterAppearanceOverrides.Remove(playfieldId);
                _exitProxyDoorAllowLists.Remove(playfieldId);
                _dungeonExitDoors.Remove(playfieldId);
            }
        }

        /// <summary>
        /// The playfield GameData reload: drops the cached playfield files of every playfield <paramref name="keep"/> does
        /// not hold, so the next build of one reads them again from disk, then rebuilds the exit-proxy door index from
        /// disk. A running playfield keeps what it was built from until it unloads or is reloaded. Reads every playfield's
        /// Dynels.dat: never call it on a playfield tick.
        /// </summary>
        internal int ReleaseIdlePlayfieldCaches(IReadOnlySet<int> keep)
        {
            ArgumentNullException.ThrowIfNull(keep);
            var cached = new HashSet<int>();
            lock (_playfieldSync)
            {
                cached.UnionWith(_playfieldMetaData.Keys);
                cached.UnionWith(_playfieldSpawns.Keys);
                cached.UnionWith(_playfieldNpcs.Keys);
                cached.UnionWith(_playfieldGeometry.Keys);
                cached.UnionWith(_playfieldCharacterAppearanceOverrides.Keys);
                cached.UnionWith(_exitProxyDoorAllowLists.Keys);
                cached.UnionWith(_dungeonExitDoors.Keys);
                cached.ExceptWith(keep);
            }

            foreach (int playfieldId in cached)
                ReleasePlayfieldCache(playfieldId);
            // Destinations.dat is cached apart from the store (DestinationsCatalog): a playfield that came in through the
            // override folder after its id was first looked up must not keep the empty read.
            ZoneEngine_New.Core.WorldSimulation.DestinationsCatalog.Instance.ForgetAllExcept(keep);
            // The player market is chosen by which routed playfield has booths: read again from the files as they are now.
            ZoneEngine_New.Core.PlayerShops.PlayerMarkets.ForgetPlayfieldReads();

            // Built aside and swapped in whole: playfields being built meanwhile keep reading the current index.
            Dictionary<int, int[]> index = BuildExitProxyIndex();
            lock (_exitProxySync)
                _exitProxyDoorsByPlayfield = index;
            return cached.Count;
        }

        public IReadOnlyList<int> GetExitProxyDoorInstances(int playfieldId)
        {
            if (playfieldId <= 0)
                return [];

            EnsureExitProxyIndex();
            return _exitProxyDoorsByPlayfield!.TryGetValue(playfieldId, out int[]? doors)
                ? doors
                : [];
        }

        private void EnsureExitProxyIndex()
        {
            lock (_exitProxySync)
            {
                _exitProxyDoorsByPlayfield ??= BuildExitProxyIndex();
            }
        }

        public bool TryGetTeleportLanding(
            int playfield,
            int statelType,
            uint statelInstance,
            out int destinationPlayfield,
            out AORebirth.Core.Vector.Vector3 landing,
            out bool setsSavePoint)
        {
            if (_teleportDestinations != null
                && _teleportDestinations.TryGetLanding(playfield, statelType, statelInstance, out destinationPlayfield, out landing, out setsSavePoint))
                return true;

            destinationPlayfield = 0;
            landing = default!;
            setsSavePoint = false;
            return false;
        }

        public IReadOnlyList<TeleportRoute> GetTeleportRoutes()
            => _teleportDestinations?.DoorRoutes ?? (IReadOnlyList<TeleportRoute>)Array.Empty<TeleportRoute>();

        public bool IsTeleportRouteDisabled(int playfield, int statelType, uint statelInstance)
            => _teleportDestinations?.IsDisabled(playfield, statelType, statelInstance) == true;

        /// <summary>
        /// A playfield's Dynels.dat as shipped (through the override folder), with no teleport route applied: what each
        /// door does on its own. Not cached. The door editor's view of a door before its route.
        /// </summary>
        public PlayfieldDynels? ReadUnroutedPlayfieldDynels(int playfieldId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(playfieldId);
            return TryDeserializeRdbObject<PlayfieldDynels>(
                GameDataPaths.ResolveFile(RootPath, GameDataPaths.PlayfieldDynelsRelativePath(playfieldId)));
        }

        /// <summary>
        /// After a TeleportRoutes reload: every cached playfield with a <paramref name="changed"/> statel has that statel's
        /// placed events read again from Dynels.dat and the current routes applied, in place on the cached dynel (the same
        /// object every running copy of the playfield, its statics and the exit index read), and the exit-proxy door index
        /// is rebuilt. Returns the playfields whose cached dynels changed. Off every tick: the running playfields rebuild
        /// the statels' triggers on their own ticks afterwards
        /// (<see cref="ZoneEngine_New.Core.WorldSimulation.PlayfieldWorldSimulation.RebakeRoutedStatels"/>).
        /// </summary>
        internal IReadOnlyCollection<int> ReapplyTeleportRoutes(IReadOnlyCollection<(int Playfield, int Type, uint Instance)> changed)
        {
            ArgumentNullException.ThrowIfNull(changed);
            var touched = new HashSet<int>();
            if (changed.Count == 0)
                return touched;

            foreach (IGrouping<int, (int Playfield, int Type, uint Instance)> playfield in changed.GroupBy(key => key.Playfield))
            {
                Lazy<PlayfieldGeometryData>? geometry;
                lock (_playfieldSync)
                    _playfieldGeometry.TryGetValue(playfield.Key, out geometry);
                PlayfieldDynels? cached;
                try
                {
                    // A read under way may have applied the routes from before the reload: it is waited for, then redone.
                    cached = geometry?.Value.Dynels;
                }
                catch (Exception)
                {
                    continue; // Whoever asked for it reports the failed read; the next one applies the current routes.
                }
                if (cached?.Dynels == null)
                    continue;

                PlayfieldDynels? fresh = ReadUnroutedPlayfieldDynels(playfield.Key);
                if (fresh?.Dynels == null)
                    continue;
                _teleportDestinations?.Apply(playfield.Key, fresh);

                var statels = new HashSet<(int Type, int Instance)>(
                    playfield.Select(key => (key.Type, unchecked((int)key.Instance))));
                var freshByStatel = new Dictionary<(int Type, int Instance), PlayfieldDynel>();
                foreach (PlayfieldDynel dynel in fresh.Dynels)
                {
                    if (statels.Contains((dynel.IdentityType, dynel.IdentityInstance)))
                        freshByStatel.TryAdd((dynel.IdentityType, dynel.IdentityInstance), dynel);
                }

                foreach (PlayfieldDynel dynel in cached.Dynels)
                {
                    if (!freshByStatel.TryGetValue((dynel.IdentityType, dynel.IdentityInstance), out PlayfieldDynel? replacement))
                        continue;
                    // One reference swap: a reader on another tick sees the old events or the new, never a mix.
                    dynel.Modifiers = replacement.Modifiers;
                    touched.Add(playfield.Key);
                }
            }

            Dictionary<int, int[]> index = BuildExitProxyIndex();
            lock (_exitProxySync)
                _exitProxyDoorsByPlayfield = index;
            return touched;
        }

        public bool TryGetTeleportRoute(
            int playfield,
            int statelType,
            uint statelInstance,
            out int destinationPlayfield,
            out int destinationType,
            out uint destinationInstance)
        {
            if (_teleportDestinations != null
                && _teleportDestinations.TryGet(
                    playfield,
                    statelType,
                    statelInstance,
                    out destinationPlayfield,
                    out destinationType,
                    out destinationInstance))
                return true;

            destinationPlayfield = 0;
            destinationType = 0;
            destinationInstance = 0;
            return false;
        }

        public IReadOnlyCollection<int>? GetConfiguredExitProxyDoorInstances(int playfieldId)
        {
            if (playfieldId <= 0)
                return null;

            lock (_playfieldSync)
            {
                if (_exitProxyDoorAllowLists.TryGetValue(playfieldId, out int[]? cached))
                    return cached;

                int[]? loaded = ReadPlayfieldExitProxyDoorInstances(playfieldId);
                _exitProxyDoorAllowLists[playfieldId] = loaded;
                return loaded;
            }
        }

        private Dictionary<int, int[]> BuildExitProxyIndex()
        {
            Dictionary<int, HashSet<int>> collected = new();
            // The shipped playfields and those only in the override folder (a new playfield pulled in) alike.
            foreach (int sourcePlayfieldId in GameDataPaths.EnumeratePlayfieldIds(RootPath))
            {
                PlayfieldDynels? dynels = ReadPlayfieldDynels(sourcePlayfieldId);
                ExitProxyDoorCatalog.CollectFromDynels(dynels, collected, GetConfiguredExitProxyDoorInstances);
            }

            Dictionary<int, int[]> index = new(collected.Count);
            int doorTotal = 0;
            foreach (KeyValuePair<int, HashSet<int>> pair in collected)
            {
                int[] doors = new int[pair.Value.Count];
                pair.Value.CopyTo(doors);
                Array.Sort(doors);
                index[pair.Key] = doors;
                doorTotal += doors.Length;
            }

            _logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "GameData exit-proxy destinations playfields={0} doors={1}",
                    index.Count,
                    doorTotal));
            return index;
        }

        private void EnsureRootExists()
        {
            if (Directory.Exists(RootPath) && Directory.Exists(PlayfieldsPath))
                return;

            string message =
                "GameData playfield metadata is unavailable; locality will use the safe indoor fallback. Root="
                + RootPath;
            _logger.Warn(message);
            LogUtil.Debug(DebugInfoDetail.Engine, message);
        }

        #region Catalog loads

        /// <summary>
        /// Reads NpcTemplates.json (through the GameData override folder) and swaps it in. On a missing file or a parse
        /// failure the current templates stay. Startup and module reloads; never on a playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadNpcTemplates()
        {
            const string name = "NpcTemplates";
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.NpcTemplatesFileName);
            if (!File.Exists(path))
            {
                _logger.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "NpcTemplates.json not found at {0}; catalog unchanged",
                        path));
                return new(name, false, _npcTemplates.LeafCount, ["NpcTemplates.json not found at " + path]);
            }

            try
            {
                NpcTemplateCatalog loaded = NpcTemplateCatalog.Parse(File.ReadAllText(path));
                // Behaviour switches (NoCombat, Guard, ...) live in MonsterCombatRules.json; read at materialize time,
                // so a rules reload reaches the next spawn.
                string rulesRoot = RootPath;
                loaded.RuleFeatures = hash =>
                    Mobs.MonsterCombatRulesCatalog.For(rulesRoot).TryGet(hash, out Mobs.MonsterCombatRules rules) ? rules.Features : null;
                _npcTemplates = loaded;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData npc templates leaves={0} families={1} from {2}",
                        loaded.LeafCount,
                        loaded.FamilyCount,
                        path));
                return new(name, true, loaded.LeafCount, []);
            }
            catch (Exception exception)
            {
                _logger.Error(
                    exception,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Failed to load NpcTemplates.json from {0}; catalog unchanged",
                        path));
                return new(name, false, _npcTemplates.LeafCount, ["NpcTemplates.json: " + exception.Message]);
            }
        }

        /// <summary>
        /// Reads MonsterWeapons.json (through the override folder) and swaps it in. A missing, empty or broken file keeps
        /// the current table. NPCs already built keep their weapons. Never on a playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadMonsterWeapons()
        {
            const string name = GameDataStoreReloadNames.MonsterWeapons;
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.MonsterWeaponsFileName);
            if (!File.Exists(path))
                return KeepOnMissing(name, path, _monsterWeapons.Count);

            try
            {
                Dictionary<string, int[]> loaded =
                    JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(path), CatalogJsonOptions)
                    ?? throw new InvalidDataException("the file is empty.");

                var weapons = new Dictionary<string, int[]>(loaded.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, int[]> pair in loaded)
                {
                    if (string.IsNullOrEmpty(pair.Key) || pair.Value == null || pair.Value.Length == 0)
                        continue;
                    weapons[pair.Key] = pair.Value;
                }

                _monsterWeapons = weapons;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData monster weapons={0} from {1}",
                        weapons.Count,
                        path));
                return new(name, true, weapons.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.MonsterWeaponsFileName, path, exception, _monsterWeapons.Count);
            }
        }

        private AORebirth.Modules.Content.GameDataReloadResult KeepOnMissing(string name, string path, int kept)
        {
            _logger.Warn(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} file not found at {1}; catalog unchanged",
                    name,
                    path));
            return new(name, false, kept, [Path.GetFileName(path) + " not found at " + path]);
        }

        private AORebirth.Modules.Content.GameDataReloadResult KeepOnFailure(
            string name, string fileName, string path, Exception exception, int kept)
        {
            _logger.Error(
                exception,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Failed to load {0} from {1}; catalog unchanged",
                    fileName,
                    path));
            return new(name, false, kept, [fileName + ": " + exception.Message]);
        }

        /// <summary>
        /// Reads ItemTemplates.json (through the GameData override folder) and swaps the hash catalog in. On a missing
        /// file or a parse failure the current catalog stays. Items already minted or spawned keep their template.
        /// Startup and module reloads; never on a playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadHashItems()
        {
            const string name = "ItemTemplates";
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.ItemTemplatesFileName);
            if (!File.Exists(path))
            {
                _logger.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "ItemTemplates.json not found at {0}; hash catalog unchanged",
                        path));
                return new(name, false, _hashItems.InstanceCount, ["ItemTemplates.json not found at " + path]);
            }

            try
            {
                HashItemCatalog loaded = HashItemCatalog.Parse(File.ReadAllText(path));
                _hashItems = loaded;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData hash templates={0} hash instances={1} from {2}",
                        loaded.CategoryCount,
                        loaded.InstanceCount,
                        path));
                return new(name, true, loaded.InstanceCount, []);
            }
            catch (Exception exception)
            {
                _logger.Error(
                    exception,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Failed to load ItemTemplates.json from {0}; hash catalog unchanged",
                        path));
                return new(name, false, _hashItems.InstanceCount, ["ItemTemplates.json: " + exception.Message]);
            }
        }

        /// <summary>
        /// Reads VendingMachines.json (through the override folder) and swaps it in. A missing, empty or broken file keeps
        /// the current machines. A machine's stock already on the shelf turns over when it next regenerates. Never on a
        /// playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadVendingMachines()
        {
            const string name = GameDataStoreReloadNames.VendingMachines;
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.VendingMachinesFileName);
            if (!File.Exists(path))
                return KeepOnMissing(name, path, _vendingMachines.Count);

            try
            {
                Dictionary<string, VendingMachineDefinition> loaded =
                    JsonSerializer.Deserialize<Dictionary<string, VendingMachineDefinition>>(
                        File.ReadAllText(path),
                        CatalogJsonOptions)
                    ?? throw new InvalidDataException("the file is empty.");

                var machines = new Dictionary<int, VendingMachineDefinition>(loaded.Count);
                int skipped = 0;
                foreach (KeyValuePair<string, VendingMachineDefinition> pair in loaded)
                {
                    if (!int.TryParse(
                            pair.Key,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out int templateId)
                        || templateId <= 0
                        || pair.Value == null)
                    {
                        skipped++;
                        continue;
                    }

                    if (!machines.TryAdd(templateId, pair.Value))
                        skipped++;
                }

                _vendingMachines = machines;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData vending machines={0} skipped={1}",
                        machines.Count,
                        skipped));
                return new(name, true, machines.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.VendingMachinesFileName, path, exception, _vendingMachines.Count);
            }
        }

        /// <summary>
        /// Reads MonsterData.json (through the override folder) and swaps its four tables in together. A missing, empty or
        /// broken file keeps the current tables. NPCs already spawned keep the body stats they were given. Never on a
        /// playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadMonsterData()
        {
            const string name = GameDataStoreReloadNames.MonsterData;
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.MonsterDataFileName);
            if (!File.Exists(path))
                return KeepOnMissing(name, path, _monsterData.CatMeshByMonsterData.Count);

            try
            {
                List<MonsterDataCatMeshPairing> loaded =
                    JsonSerializer.Deserialize<List<MonsterDataCatMeshPairing>>(
                        File.ReadAllText(path),
                        CatalogJsonOptions)
                    ?? throw new InvalidDataException("the file is empty.");

                var catMeshByMonsterData = new Dictionary<int, int>();
                var bodyStatsByMonsterData = new Dictionary<int, (int? Mass, int? CharRadius)>();
                var featuresByMonsterData = new Dictionary<int, int>();
                var charRadiusByCatMesh = new Dictionary<int, int>();
                int skipped = 0;
                foreach (MonsterDataCatMeshPairing pairing in loaded)
                {
                    if (pairing == null)
                    {
                        skipped++;
                        continue;
                    }

                    if (pairing.MonsterData > 0 && (pairing.Mass != null || pairing.CharRadius != null))
                        bodyStatsByMonsterData.TryAdd(pairing.MonsterData, (pairing.Mass, pairing.CharRadius));
                    if (pairing.MonsterData > 0 && pairing.Features is int features)
                        featuresByMonsterData.TryAdd(pairing.MonsterData, features);
                    if (pairing.MonsterData > 0 && pairing.CatMesh > 0 && pairing.CharRadius is int radius && radius > 0
                        && !charRadiusByCatMesh.TryAdd(pairing.CatMesh, radius) && charRadiusByCatMesh[pairing.CatMesh] != radius)
                        charRadiusByCatMesh[pairing.CatMesh] = 0;

                    // A record without a mesh has body stats only.
                    if (pairing.MonsterData > 0 && pairing.CatMesh <= 0)
                        continue;

                    if (pairing.MonsterData <= 0)
                    {
                        skipped++;
                        continue;
                    }

                    if (!catMeshByMonsterData.TryAdd(pairing.MonsterData, pairing.CatMesh))
                    {
                        _logger.Warn(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Duplicate MonsterData {0} skipped",
                                pairing.MonsterData));
                        skipped++;
                    }
                }

                _monsterData = new MonsterDataTables(
                    catMeshByMonsterData, bodyStatsByMonsterData, featuresByMonsterData, charRadiusByCatMesh);
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData MonsterData pairings={0} from {1}",
                        catMeshByMonsterData.Count,
                        path));

                if (skipped > 0)
                {
                    _logger.Warn(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "GameData skipped {0} MonsterData entries (invalid or duplicate)",
                            skipped));
                }

                return new(name, true, catMeshByMonsterData.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.MonsterDataFileName, path, exception,
                    _monsterData.CatMeshByMonsterData.Count);
            }
        }

        /// <summary>
        /// Reads Xp.json's level rows (through the override folder) and swaps them in. A missing, empty or broken file
        /// keeps the current rows. The NoKillXpFamilies key is <see cref="NoKillXpFamilyCatalog"/>'s. Never on a
        /// playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadXpLevels()
        {
            const string name = GameDataStoreReloadNames.Xp;
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.XpFileName);
            if (!File.Exists(path))
                return KeepOnMissing(name, path, _xpLevels.Count);

            try
            {
                // Level rows are keyed by level; other keys (NoKillXpFamilies) belong to other readers.
                Dictionary<string, JsonElement>? file =
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        File.ReadAllText(path),
                        CatalogJsonOptions);
                Dictionary<string, XpLevelRow?>? loaded = null;
                if (file != null)
                {
                    loaded = new Dictionary<string, XpLevelRow?>(file.Count);
                    foreach (KeyValuePair<string, JsonElement> pair in file)
                    {
                        if (string.Equals(pair.Key, NoKillXpFamilyCatalog.PropertyName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        loaded[pair.Key] = pair.Value.ValueKind == JsonValueKind.Object
                            ? pair.Value.Deserialize<XpLevelRow>(CatalogJsonOptions)
                            : null;
                    }
                }
                if (loaded == null)
                    throw new InvalidDataException("the file is empty.");

                var parsed = new List<(int Level, XpLevelRow Row)>();
                int skipped = 0;
                foreach (KeyValuePair<string, XpLevelRow?> pair in loaded)
                {
                    if (!int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)
                        || level <= 0
                        || pair.Value is not XpLevelRow row)
                    {
                        skipped++;
                        continue;
                    }

                    parsed.Add((level, row));
                }

                parsed.Sort((left, right) => left.Level.CompareTo(right.Level));
                var levels = new Dictionary<int, XpLevelEntry>(parsed.Count);
                int floorXp = 0;
                foreach ((int level, XpLevelRow row) in parsed)
                {
                    if (!levels.TryAdd(
                            level,
                            new XpLevelEntry
                            {
                                Level = level,
                                KillAward = row.KillAward,
                                NextLevelXp = row.NextLevelXp,
                                XpKillRange = row.XPKillRange,
                                FloorXp = floorXp
                            }))
                    {
                        skipped++;
                        continue;
                    }

                    // The floor stops at int.MaxValue: the rows past 220 (monster kill awards up to 400) carry level bars
                    // whose sum passes it from 222 on, and a wrapped, negative floor must never reach a reader.
                    if (row.NextLevelXp > 0)
                        floorXp = (int)Math.Min(int.MaxValue, (long)floorXp + row.NextLevelXp);
                }

                _xpLevels = levels;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData xp levels={0} from {1}",
                        levels.Count,
                        path));

                if (skipped > 0)
                {
                    _logger.Warn(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "GameData skipped {0} xp level rows (invalid or duplicate)",
                            skipped));
                }

                return new(name, true, levels.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.XpFileName, path, exception, _xpLevels.Count);
            }
        }

        /// <summary>
        /// Reads AlienXp.json (through the override folder) and swaps it in. A missing, empty or broken file keeps the
        /// current rows. Never on a playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadAlienXpLevels()
        {
            const string name = GameDataStoreReloadNames.AlienXp;
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.AlienXpFileName);
            if (!File.Exists(path))
                return KeepOnMissing(name, path, _alienXpLevels.Count);

            try
            {
                Dictionary<string, AlienXpLevelRow> loaded =
                    JsonSerializer.Deserialize<Dictionary<string, AlienXpLevelRow>>(
                        File.ReadAllText(path),
                        CatalogJsonOptions)
                    ?? throw new InvalidDataException("the file is empty.");

                var parsed = new List<(int Level, AlienXpLevelRow Row)>();
                int skipped = 0;
                foreach (KeyValuePair<string, AlienXpLevelRow> pair in loaded)
                {
                    if (!int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)
                        || level <= 0
                        || pair.Value == null)
                    {
                        skipped++;
                        continue;
                    }

                    parsed.Add((level, pair.Value));
                }

                parsed.Sort((left, right) => left.Level.CompareTo(right.Level));
                var levels = new Dictionary<int, AlienXpLevelEntry>(parsed.Count);
                int floorXp = 0;
                foreach ((int level, AlienXpLevelRow row) in parsed)
                {
                    if (!levels.TryAdd(
                            level,
                            new AlienXpLevelEntry
                            {
                                Level = level,
                                NextLevelXp = row.NextLevelXp,
                                FloorXp = floorXp,
                                MinLevel = row.MinLevel
                            }))
                    {
                        skipped++;
                        continue;
                    }

                    if (row.NextLevelXp > 0)
                        floorXp += row.NextLevelXp;
                }

                _alienXpLevels = levels;
                _logger.Info(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData alien xp levels={0} from {1}",
                        levels.Count,
                        path));

                if (skipped > 0)
                {
                    _logger.Warn(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "GameData skipped {0} alien xp level rows (invalid or duplicate)",
                            skipped));
                }

                return new(name, true, levels.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.AlienXpFileName, path, exception, _alienXpLevels.Count);
            }
        }

        /// <summary>
        /// Reads Respawn.json and NewCharacter.json's StartLocation again and swaps them in. A file that fails to parse,
        /// or a StartLocation that is not usable, keeps the current catalog. Never on a playfield tick.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadRespawnContent()
        {
            const string name = GameDataStoreReloadNames.Respawn;
            RespawnContentCatalog loaded;
            try
            {
                loaded = RespawnContentCatalog.Load(RootPath);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.RespawnFileName, RootPath, exception, 1);
            }

            if (loaded.StartLocationError is string startLocationError)
                return new(name, false, 1, ["NewCharacter.json: " + startLocationError]);

            _respawnContent = loaded;
            return new(name, true, 1, []);
        }

        /// <summary>Reads ComboNames.json again and swaps it in; a missing or broken file keeps the current names.</summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadComboNames()
        {
            const string name = GameDataStoreReloadNames.ComboNames;
            try
            {
                ComboNameCatalog? loaded = ComboNameCatalog.Read(RootPath);
                if (loaded == null)
                    return KeepOnMissing(name, GameDataPaths.ResolveFile(RootPath, GameDataPaths.ComboNamesFileName),
                        _comboNames.Clans.Count);
                _comboNames = loaded;
                return new(name, true, loaded.Clans.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.ComboNamesFileName, RootPath, exception, _comboNames.Clans.Count);
            }
        }

        /// <summary>
        /// Reads Organizations.json and GoverningForms.json again and swaps them in. Files that are missing, fail to parse
        /// or fail validation keep the current rules: a reload never turns organizations off. Ranks and forms a player
        /// was shown keep their names until the organization next changes or the player logs in again.
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadOrganizations()
        {
            const string name = GameDataStoreReloadNames.Organizations;
            ZoneEngine_New.Core.Organizations.OrganizationRules loaded;
            try
            {
                loaded = ZoneEngine_New.Core.Organizations.OrganizationRules.Read(RootPath);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.OrganizationsFileName, RootPath, exception, _organizations.Forms.Count);
            }

            if (!loaded.Enabled)
                return new(name, false, _organizations.Forms.Count, [loaded.DisabledReason ?? "the rules did not load."]);

            _organizations = loaded;
            return new(name, true, loaded.Forms.Count, []);
        }

        /// <summary>
        /// Reads SpawnExclusions.json again and swaps it in; a broken file keeps the current list, a missing one clears
        /// it. Running playfields apply it when their spawn points are rebuilt (the Playfields reload).
        /// </summary>
        internal AORebirth.Modules.Content.GameDataReloadResult ReloadSpawnExclusions()
        {
            const string name = GameDataStoreReloadNames.SpawnExclusions;
            try
            {
                SpawnExclusionCatalog loaded = SpawnExclusionCatalog.Read(RootPath);
                _spawnExclusions = loaded;
                return new(name, true, loaded.Count, []);
            }
            catch (Exception exception)
            {
                return KeepOnFailure(name, GameDataPaths.SpawnExclusionsFileName, RootPath, exception, _spawnExclusions.Count);
            }
        }

        /// <summary>MonsterData.json's tables, swapped together.</summary>
        private sealed record MonsterDataTables(
            Dictionary<int, int> CatMeshByMonsterData,
            Dictionary<int, (int? Mass, int? CharRadius)> BodyStatsByMonsterData,
            Dictionary<int, int> FeaturesByMonsterData,
            // CATMesh -> the CharRadius every MonsterData record with that mesh gives it; 0 when the records disagree.
            Dictionary<int, int> CharRadiusByCatMesh)
        {
            public static MonsterDataTables Empty { get; } = new(new(), new(), new(), new());
        }

        #endregion

        #region Playfield loads

        /// <summary>The override folder's Spawns.json when it has one (staff spawn edits), else the shipped file.</summary>
        private PlayfieldSpawnsData ReadPlayfieldSpawns(int playfieldId)
        {
            string spawnsPath = GameDataPaths.ResolveFile(
                RootPath,
                GameDataPaths.PlayfieldSpawnsRelativePath(playfieldId));

            if (!File.Exists(spawnsPath))
            {
                return new PlayfieldSpawnsData
                {
                    SchemaVersion = PlayfieldSpawnsData.SupportedSchemaVersion,
                    PlayfieldId = playfieldId,
                    Spawns = []
                };
            }

            PlayfieldSpawnsData? data;
            try
            {
                data = JsonSerializer.Deserialize<PlayfieldSpawnsData>(
                    File.ReadAllText(spawnsPath),
                    SpawnsJsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    "Playfield spawns could not be read: "
                    + spawnsPath
                    + " ("
                    + exception.GetType().Name
                    + ": "
                    + exception.Message
                    + ")",
                    exception);
            }

            if (data == null)
                throw new InvalidDataException("Playfield spawns was empty: " + spawnsPath);

            if (data.SchemaVersion != PlayfieldSpawnsData.SupportedSchemaVersion
                || (data.PlayfieldId != 0 && data.PlayfieldId != playfieldId))
                throw new InvalidDataException("Playfield spawn schema or playfield identity is invalid: " + spawnsPath);

            data.Spawns ??= [];
            if (data.PlayfieldId == 0)
                data.PlayfieldId = playfieldId;

            return data;
        }



        private uint? ReadPlayfieldCharacterAppearanceOverride(int playfieldId)
        {
            string path = GameDataPaths.ResolveFile(
                RootPath,
                GameDataPaths.PlayfieldCharacterAppearanceRelativePath(playfieldId));

            if (!File.Exists(path))
                return null;

            PlayfieldCharacterAppearanceData? data;
            try
            {
                data = JsonSerializer.Deserialize<PlayfieldCharacterAppearanceData>(
                    File.ReadAllText(path),
                    CatalogJsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    "Playfield character appearance could not be read: "
                    + path
                    + " ("
                    + exception.GetType().Name
                    + ": "
                    + exception.Message
                    + ")",
                    exception);
            }

            if (data == null
                || data.SchemaVersion != PlayfieldCharacterAppearanceData.SupportedSchemaVersion
                || data.PlayfieldId != playfieldId
                || data.MonsterData == 0)
            {
                throw new InvalidDataException("Invalid playfield character appearance: " + path);
            }

            return data.MonsterData;
        }

        private int[]? ReadPlayfieldExitProxyDoorInstances(int playfieldId)
        {
            string path = GameDataPaths.ResolveFile(
                RootPath,
                GameDataPaths.PlayfieldExitProxyDoorsRelativePath(playfieldId));

            if (!File.Exists(path))
                return (int[]?)GetDungeonExitDoors(playfieldId);

            PlayfieldExitProxyDoorsData? data;
            try
            {
                data = JsonSerializer.Deserialize<PlayfieldExitProxyDoorsData>(
                    File.ReadAllText(path),
                    CatalogJsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    "Playfield exit-proxy doors could not be read: "
                    + path
                    + " ("
                    + exception.GetType().Name
                    + ": "
                    + exception.Message
                    + ")",
                    exception);
            }

            if (data == null
                || data.SchemaVersion != PlayfieldExitProxyDoorsData.SupportedSchemaVersion
                || data.PlayfieldId != playfieldId
                || data.DoorInstances == null)
            {
                throw new InvalidDataException("Invalid playfield exit-proxy doors: " + path);
            }

            int[] doors = new int[data.DoorInstances.Length];
            Array.Copy(data.DoorInstances, doors, data.DoorInstances.Length);
            Array.Sort(doors);
            return doors;
        }

        readonly object _dynelCollisionSync = new();
        DynelCollisionData? _dynelCollision;
        bool _dynelCollisionLoaded;

        public bool TryGetDynelCollisionSphere(int templateId, out float radius, out float centerY)
        {
            radius = 0f;
            centerY = 0f;
            DynelCollisionData? data = LoadDynelCollision();
            if (data?.Templates == null
                || !data.Templates.TryGetValue(templateId.ToString(CultureInfo.InvariantCulture), out CollisionSphereData? sphere)
                || sphere == null || sphere.Radius <= 0f)
                return false;

            radius = sphere.Radius;
            centerY = sphere.CenterY;
            return true;
        }

        public bool TryGetDynelCollisionSphere(int templateId, int placedMesh, int placedScale, out float radius, out float centerY)
        {
            radius = 0f;
            centerY = 0f;
            DynelCollisionData? data = LoadDynelCollision();
            if (data == null)
                return false;

            CollisionSphereData? template = null;
            data.Templates?.TryGetValue(templateId.ToString(CultureInfo.InvariantCulture), out template);
            int templateScale = template?.Scale is int s && s > 0 ? s : 100;
            int scale = placedScale > 0 ? placedScale : templateScale;

            // The client builds the sphere from the dynel's own mesh, which its placement can override.
            if (placedMesh > 0
                && data.Meshes != null
                && data.Meshes.TryGetValue(placedMesh.ToString(CultureInfo.InvariantCulture), out CollisionSphereData? mesh)
                && mesh != null && mesh.Radius > 0f)
            {
                radius = mesh.Radius * scale / 100f;
                centerY = mesh.CenterY * scale / 100f;
                return true;
            }

            if (template == null || template.Radius <= 0f)
                return false;

            float rescale = scale / (float)templateScale;
            radius = template.Radius * rescale;
            centerY = template.CenterY * rescale;
            return true;
        }

        public CollisionSphereData? PlayerCollisionSphere => LoadDynelCollision()?.PlayerSphere;

        DynelCollisionData? LoadDynelCollision()
        {
            lock (_dynelCollisionSync)
            {
                if (_dynelCollisionLoaded)
                    return _dynelCollision;

                _dynelCollisionLoaded = true;
                string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.DynelCollisionFileName);
                if (!File.Exists(path))
                {
                    _logger.Warn("DynelCollision.json not found at " + path + "; doors keep the default trigger cylinder");
                    return null;
                }

                try
                {
                    DynelCollisionData? data = JsonSerializer.Deserialize<DynelCollisionData>(File.ReadAllText(path), CatalogJsonOptions);
                    if (data == null || data.SchemaVersion != DynelCollisionData.SupportedSchemaVersion)
                    {
                        _logger.Warn("DynelCollision.json has an unsupported schema: " + path);
                        return null;
                    }

                    _dynelCollision = data;
                    _logger.Info(
                        "GameData dynel collision templates=" + (data.Templates?.Count ?? 0).ToString(CultureInfo.InvariantCulture)
                        + " player=" + (data.PlayerSphere != null ? "yes" : "no"));
                    return data;
                }
                catch (Exception exception)
                {
                    _logger.Warn("DynelCollision.json could not be read: " + path + " (" + exception.Message + ")");
                    return null;
                }
            }
        }

        public IReadOnlyList<int>? GetDungeonExitDoors(int playfieldId)
        {
            if (playfieldId <= 0)
                return null;

            lock (_playfieldSync)
            {
                if (!_dungeonExitDoors.TryGetValue(playfieldId, out int[]? exits))
                {
                    exits = ReadDungeonExitDoors(playfieldId);
                    _dungeonExitDoors[playfieldId] = exits;
                }

                return exits;
            }
        }

        /// <summary>
        /// A dungeon's exits are its doors that open onto no room, as the client registers them
        /// (<see cref="DungeonExitDoors"/>); without an ExitProxyDoors.json they are its exit allow-list. Null outside
        /// dungeons or when the rooms name none, which keeps every return-recording landing door as an exit.
        /// </summary>
        private int[]? ReadDungeonExitDoors(int playfieldId)
        {
            string path = GameDataPaths.ResolveFile(RootPath, GameDataPaths.PlayfieldRoomsRelativePath(playfieldId));
            if (!File.Exists(path))
                return null;

            PlayfieldRoomsData? rooms;
            try
            {
                rooms = JsonSerializer.Deserialize<PlayfieldRoomsData>(File.ReadAllText(path), CatalogJsonOptions);
            }
            catch (Exception exception)
            {
                _logger.Warn("Playfield rooms could not be read for exits: " + path + " (" + exception.Message + ")");
                return null;
            }

            float tileSize = GetPlayfieldMetaData(playfieldId)?.TileSize ?? 0f;
            int[]? exits = DungeonExitDoors.Find(rooms, ReadPlayfieldDynels(playfieldId), tileSize);
            if (exits != null)
            {
                _logger.Info(
                    "Dungeon exit doors playfield=" + playfieldId.ToString(CultureInfo.InvariantCulture) + " doors="
                    + string.Join(",", Array.ConvertAll(exits, door => door.ToString("X8", CultureInfo.InvariantCulture))));
            }

            return exits;
        }

        private PlayfieldMetaData? ReadPlayfieldMetaData(int playfieldId)
        {
            string metadataPath = GameDataPaths.ResolveFile(
                RootPath,
                GameDataPaths.PlayfieldMetadataRelativePath(playfieldId));

            if (!File.Exists(metadataPath))
                return null;

            PlayfieldMetaData? metaData;
            try
            {
                metaData = JsonSerializer.Deserialize<PlayfieldMetaData>(
                    File.ReadAllText(metadataPath),
                    MetaDataJsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    "Playfield metadata could not be read: "
                    + metadataPath
                    + " ("
                    + exception.GetType().Name
                    + ": "
                    + exception.Message
                    + ")",
                    exception);
            }

            if (metaData == null)
                throw new InvalidDataException("Playfield metadata was empty: " + metadataPath);

            if (!metaData.IsValid(out string error))
            {
                throw new InvalidDataException(
                    "Playfield metadata is invalid: " + metadataPath + " (" + error + ")");
            }

            if (metaData.TilemapResource != playfieldId)
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "GameData tilemapResource {0} does not match playfield {1} path={2}",
                        metaData.TilemapResource,
                        playfieldId,
                        metadataPath));
            }

            return metaData;
        }

        private PlayfieldGeometryData ReadPlayfieldGeometry(int playfieldId)
        {
            PlayfieldWalls? walls = TryDeserializeRdbObject<PlayfieldWalls>(
                GameDataPaths.ResolveFile(RootPath, GameDataPaths.PlayfieldWallsRelativePath(playfieldId)));
            PlayfieldDynels? dynels = ReadPlayfieldDynels(playfieldId);
            PlayfieldDoors? doors = TryDeserializeRdbObject<PlayfieldDoors>(
                GameDataPaths.ResolveFile(RootPath, GameDataPaths.PlayfieldDoorsRelativePath(playfieldId)));

            PlayfieldCollisionSet collision = PlayfieldCollisionLoader.Load(RootPath, playfieldId);

            return new PlayfieldGeometryData
            {
                Walls = walls,
                Dynels = dynels,
                Doors = doors,
                Collision = collision.HasCollision ? collision : null,
                DoorLandings = DoorLandingCatalog.Load(RootPath, playfieldId)
            };
        }

        /// <summary>
        /// A playfield's Dynels.dat: the GameData override folder's copy when it has one (a static placed on a live
        /// server, such as a Market Terminal), else the shipped file.
        /// </summary>
        private PlayfieldDynels? ReadPlayfieldDynels(int playfieldId)
        {
            PlayfieldDynels? dynels = TryDeserializeRdbObject<PlayfieldDynels>(
                GameDataPaths.ResolveFile(RootPath, GameDataPaths.PlayfieldDynelsRelativePath(playfieldId)));
            _teleportDestinations?.Apply(playfieldId, dynels);
            return dynels;
        }

        private static T? TryDeserializeRdbObject<T>(string path)
            where T : RDBObject, new()
        {
            if (!File.Exists(path))
                return null;

            byte[] payload;
            try
            {
                payload = File.ReadAllBytes(path);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    "Playfield geometry could not be read: "
                    + path
                    + " ("
                    + exception.GetType().Name
                    + ": "
                    + exception.Message
                    + ")",
                    exception);
            }

            if (payload.Length == 0)
                return null;

            try
            {
                return DeserializeRdbObject<T>(payload, path);
            }
            catch (Exception exception)
            {
                // Optional geometry: prefer null over aborting playfield load.
                // Callers that need hard failure use DeserializeRdbObject directly (Collision.dat).
                System.Diagnostics.Debug.WriteLine(
                    "GameData skipped unreadable geometry file "
                    + path
                    + ": "
                    + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// RDBDataExtractor writes GetRaw payloads that begin with type+id+version (12 bytes).
        /// Prefer a parse that consumes the stream; partial "success" at wrong offsets is common.
        /// </summary>
        private static T DeserializeRdbObject<T>(byte[] payload, string sourcePath)
            where T : RDBObject, new()
        {
            Exception? lastFailure = null;
            T? best = null;
            long bestRemaining = long.MaxValue;
            int[] offsets = ResolveDeserializeOffsets(payload);
            for (int i = 0; i < offsets.Length; i++)
            {
                int offset = offsets[i];
                if (offset < 0 || offset >= payload.Length)
                    continue;

                try
                {
                    T record = new();
                    // Surfaces.dat / Collision.dat strip the RDB type+id+version header.
                    // AODB SurfaceResource.Deserialize requires RecordVersion 5 on the instance.
                    if (record is SurfaceResource surface)
                        surface.RecordVersion = 5;

                    using MemoryStream stream = new(payload, offset, payload.Length - offset, writable: false);
                    using BinaryReader reader = new(stream);
                    record.Deserialize(reader);
                    long remaining = stream.Length - stream.Position;
                    if (remaining < bestRemaining)
                    {
                        best = record;
                        bestRemaining = remaining;
                        if (remaining == 0)
                            return record;
                    }
                }
                catch (Exception exception)
                {
                    lastFailure = exception;
                }
            }

            if (best != null)
                return best;

            throw new InvalidDataException(
                "Playfield geometry could not be deserialized: "
                + sourcePath
                + " ("
                + (lastFailure?.GetType().Name ?? "Error")
                + ": "
                + (lastFailure?.Message ?? "no viable offset")
                + ")",
                lastFailure);
        }

        private static int[] ResolveDeserializeOffsets(byte[] payload)
        {
            if (payload.Length < 8)
                return new[] { 0 };

            uint typeId = unchecked((uint)BitConverter.ToInt32(payload, 0));
            // AODB ResourceTypeId values used for playfield geometry (e.g. PlayfieldWall = 0xF4255).
            bool looksLikeRdbHeader =
                typeId is >= 0x000F4200 and <= 0x000F42FF
                or >= 0x000F6900 and <= 0x000F69FF
                or 0x000FDE97;

            if (!looksLikeRdbHeader)
                return new[] { 0 };

            // type(4)+id(4)+version(4) is the common GetRaw prefix for these records.
            return new[] { 12, 8, 0 };
        }

        #endregion

        private sealed class MonsterDataCatMeshPairing
        {
            public int MonsterData { get; set; }

            public int CatMesh { get; set; }

            /// <summary>MonsterData stat 2.</summary>
            public int? Mass { get; set; }

            /// <summary>MonsterData stat 421.</summary>
            public int? CharRadius { get; set; }

            /// <summary>MonsterData stat 224 (Features).</summary>
            public int? Features { get; set; }
        }

        private sealed class XpLevelRow
        {
            public int KillAward { get; set; }

            public int NextLevelXp { get; set; }

            public int XPKillRange { get; set; }
        }

        private sealed class AlienXpLevelRow
        {
            public int NextLevelXp { get; set; }

            public int MinLevel { get; set; }
        }
    }
}

