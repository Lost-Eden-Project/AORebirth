namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    using AORebirth.Enums;
    using AORebirth.World.Contracts.V1;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using MySqlConnector;

    using ZoneEngine_New.Core.Chat;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Organizations;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Trade;
    using ZoneEngine_New.Core.World;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    /// <summary>
    /// Notum Wars land control: tower sites organizations hold by planting a control tower, the towers on them, the
    /// suppression gas cycle each planted site runs, sieges and the bonuses towers give.
    /// <para>
    /// The database (<see cref="ILandControlStore"/>) is the only authority. The tick checks a request against this
    /// instance's cache of the sites and answers what it can; what changes a site runs off the tick, in that site's own
    /// queue, as one transaction that checks everything again under the site's row lock (and the organization's, for a
    /// plant). Each committed change is read back and published to the cache by version; every instance also reloads
    /// sites whose version moved (another instance's change), spawns and removes the site's tower NPCs on its playfield,
    /// tells the clients there what changed and sets the district's gas.
    /// </para>
    /// <para>
    /// A tower item moves so that a crash can lose it, never copy it: the tower's place is reserved (pending) first, then
    /// the item is retired in the planter's lane, then the tower is confirmed behind that retire. A pending tower nobody
    /// confirms (a crash between) is given up by the sweep, never confirmed.
    /// </para>
    /// </summary>
    public sealed partial class LandControlService : IDisposable
    {
        const int MaxRequestsInFlight = 4;
        static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(10);
        static readonly TimeSpan GasInterval = TimeSpan.FromSeconds(5);
        static readonly TimeSpan TowerTickInterval = TimeSpan.FromSeconds(1);
        static readonly TimeSpan StalePendingAge = TimeSpan.FromMinutes(30);

        /// <summary>How long a step that must run on the player's tick (taking a tower item) may wait before it is given up.</summary>
        static readonly TimeSpan TickStepTimeout = TimeSpan.FromMinutes(2);

        /// <summary>How long a new tower plays its build effect for clients that first see it.</summary>
        static readonly TimeSpan BuildEffectWindow = TimeSpan.FromSeconds(10);

        /// <summary>A playfield's tower gas entries are sent in groups this big (the client's reader limits a list to 8).</summary>
        const int FightModeBatch = 8;

        /// <summary>
        /// FightModeChange_t flags (read at Gamecode.dll 0x1011f8cd): bit0 the value is absolute, bit2 the change removes the
        /// entry with its id (0x1011fc3d, "unable to remove fight mode change with id"); clear adds it to its district
        /// (0x1011fcaa). Adds with one id stack and a remove takes only the first, so every add is sent behind a remove.
        /// </summary>
        const byte FightModeAbsoluteAdd = 0x01, FightModeRemove = 0x04;

        readonly ILandControlStore _store;
        readonly LandControlCatalog _catalog;
        readonly IGameData _gameData;
        readonly IItemBuilder _items;
        readonly IItemTemplateCatalog _templates;
        readonly InventoryActionService _inventory;
        readonly InventoryFlushService _flush;
        readonly TradeService _trades;
        readonly OrganizationService _organizations;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IChatEngineLink? _chat;
        readonly WorldLink? _world;
        readonly WorldCommands? _commands;
        readonly IZoneLogger _logger;

        readonly ConcurrentDictionary<(int, int), LandControlSiteState> _sites = new();
        readonly Dictionary<(int, int), Task> _queues = new();
        readonly object _queueLock = new();
        readonly object _publishLock = new();
        readonly ConditionalWeakTable<Player, StrongBox<int>> _inFlight = new();
        readonly ConcurrentDictionary<TickStep, byte> _tickSteps = new();
        readonly ConditionalWeakTable<PlayfieldInstance, PlayfieldTowers> _fixtures = new();

        Timer? _syncTimer;
        Timer? _gasTimer;
        Timer? _towerTimer;
        int _syncing;
        int _gassing;
        int _started;
        volatile bool _disposed;

        public LandControlService(ILandControlStore store, LandControlCatalog catalog, IGameData gameData, IItemBuilder items,
            IItemTemplateCatalog templates, InventoryActionService inventory, InventoryFlushService flush, TradeService trades,
            OrganizationService organizations, Lazy<PlayfieldManager> playfields, IZoneLogger logger, IChatEngineLink? chat = null,
            WorldLink? world = null, WorldCommands? commands = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _gameData = gameData ?? throw new ArgumentNullException(nameof(gameData));
            _items = items ?? throw new ArgumentNullException(nameof(items));
            _templates = templates ?? throw new ArgumentNullException(nameof(templates));
            _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            _flush = flush ?? throw new ArgumentNullException(nameof(flush));
            _trades = trades ?? throw new ArgumentNullException(nameof(trades));
            _organizations = organizations ?? throw new ArgumentNullException(nameof(organizations));
            _playfields = playfields ?? throw new ArgumentNullException(nameof(playfields));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _chat = chat;
            _world = world;
            _commands = commands;
        }

        public LandControlCatalog Catalog => _catalog;

        /// <summary>Whether standing towers are spawned as NPCs on this instance's playfields (tests without a spawn service turn it off).</summary>
        internal bool SpawnsTowers { get; set; } = true;

        LandControlRules Rules => _catalog.Rules;

        public bool Enabled => _catalog.Enabled && Volatile.Read(ref _started) != 0;

        /// <summary>The towers one playfield instance has spawned, by tower id. Touched only on that playfield's tick.</summary>
        sealed class PlayfieldTowers
        {
            public readonly Dictionary<long, TowerNpc> Towers = new();

            /// <summary>The gas each site's district was last set to here (and told to the clients).</summary>
            public readonly Dictionary<int, FightMode> Gas = new();
        }

        // ------------------------------------------------------------------------------------------------ lifecycle

        /// <summary>Loads every site and starts the timers. Call once, before any client connects.</summary>
        public void Start() => Start(timers: true);

        /// <summary><see cref="Start()"/>; tests leave the timers off and run <see cref="SyncNow"/> and <see cref="GasNow"/> themselves.</summary>
        internal void Start(bool timers)
        {
            if (!_catalog.Enabled || Volatile.Read(ref _started) != 0)
                return;
            IReadOnlyList<LandControlSiteState> stored;
            try
            {
                stored = _store.LoadAll();
            }
            catch (MySqlException exception)
            {
                // Land control stays off; the rest of the zone runs. The usual cause is the migration not applied yet.
                _logger.Error(exception, "Land control disabled: the land control tables could not be read (is migration 20261202_land_control.sql applied?)");
                return;
            }

            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;
            foreach (LandControlSiteState state in stored)
                _sites[state.Key] = state;
            RecountSideBonus();
            PrimeSiteGas();
            try
            {
                ReloadContracts();
            }
            catch (MySqlException exception)
            {
                _logger.Error(exception, "Land control contracts could not be read");
            }

            _organizations.MembershipReconciled += OnMembershipReconciled;
            _organizations.ControlledAreas = ControlledAreas;
            _commands?.Register(AnnounceCommand, OnAnnounceElsewhere);
            if (timers)
            {
                _syncTimer = new Timer(_ => Sync(), null, SyncInterval, SyncInterval);
                _gasTimer = new Timer(_ => GasTick(), null, GasInterval, GasInterval);
                _towerTimer = new Timer(_ => TowerTick(), null, TowerTickInterval, TowerTickInterval);
            }

            _logger.Info("Land control started sites=" + _sites.Count(s => s.Value.IsOwned) + " held of " + _catalog.Sites.Count());
        }

        public void Dispose()
        {
            _disposed = true;
            _syncTimer?.Dispose();
            _gasTimer?.Dispose();
            _towerTimer?.Dispose();
            if (_started != 0)
            {
                _organizations.MembershipReconciled -= OnMembershipReconciled;
                _organizations.ControlledAreas = null;
            }
        }

        // ------------------------------------------------------------------------------------------------ lookups

        LandControlSiteState SiteState(int playfieldId, int site)
            => _sites.TryGetValue((playfieldId, site), out LandControlSiteState? state) ? state : new LandControlSiteState(playfieldId, site);

        /// <summary>This instance's cached site, for tests, diagnostics and the GM command.</summary>
        internal LandControlSiteState CachedSite(int playfieldId, int site) => SiteState(playfieldId, site);

        /// <summary>Every site an organization holds, by this instance's cache.</summary>
        internal IReadOnlyList<LandControlSiteState> SitesOf(int organizationId)
            => organizationId <= 0 ? [] : _sites.Values.Where(s => s.OrganizationId == organizationId).ToArray();

        /// <summary>Every tower a character owns, by this instance's cache.</summary>
        internal IReadOnlyList<LandControlTower> TowersOf(int characterId)
            => _sites.Values.SelectMany(s => s.Towers).Where(t => t.PlantedBy == characterId).ToArray();

        /// <summary>
        /// The tower site <paramref name="dynel"/> stands in, if any: the site whose painted tiles cover it (LandControlMap.json
        /// siteTiles), else its district's site. A tile of no site still finds the district's site, so a plant there is
        /// refused for its position and the site's other actions (terminate, the shield, GM commands) work across the district.
        /// </summary>
        internal bool TrySiteAt(PlayfieldInstance playfield, Dynel dynel, out LandControlSite site)
        {
            site = null!;
            if (!Enabled || playfield.IsProxyInstance)
                return false;
            if (_catalog.TryGetSiteAt(playfield.ResourceId, (float)dynel.Position.x, (float)dynel.Position.z, out site))
                return true;
            int district = playfield.FightModes.DistrictAt(playfield.ZoneOf(dynel));
            if (district < 0)
                return false;
            foreach (LandControlSite candidate in _catalog.SitesOn(playfield.ResourceId))
                if (playfield.FightModes.TryGetDistrict(candidate.District, out int index) && index == district)
                {
                    site = candidate;
                    return true;
                }

            return false;
        }

        /// <summary>The family a tower item belongs to (its name): a character owns one tower of each.</summary>
        string FamilyOf(int itemLowId) => _templates.TryGet(itemLowId, out ItemTemplate template) ? template.Name ?? string.Empty : itemLowId.ToString(CultureInfo.InvariantCulture);

        static string SideName(int side) => side switch { 1 => "Clan", 2 => "Omni", _ => "Neutral" };

        /// <summary>A playfield's name for the announcements: the name its sites' data gives it, else its id.</summary>
        string PlayfieldName(int playfieldId)
            => _catalog.PlayfieldName(playfieldId) ?? playfieldId.ToString(CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------------------------------------ work queues

        /// <summary>Every site's queued work so far, for tests.</summary>
        internal Task WhenIdle()
        {
            lock (_queueLock)
                return Task.WhenAll(_queues.Values.ToArray());
        }

        internal void SyncNow() => Sync();

        internal void GasNow() => GasTick();

        /// <summary>Runs <paramref name="work"/> after every earlier piece of work of the same site, off the tick.</summary>
        Task Queue((int, int) key, Action work)
        {
            lock (_queueLock)
            {
                Task previous = _queues.TryGetValue(key, out Task? tail) ? tail : Task.CompletedTask;
                Task next = previous.ContinueWith(_ =>
                {
                    try
                    {
                        work();
                    }
                    catch (Exception exception)
                    {
                        _logger.Error(exception, "Land control work failed site=" + key.Item1 + "/" + key.Item2);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                _queues[key] = next;
                next.ContinueWith(done =>
                {
                    lock (_queueLock)
                        if (_queues.TryGetValue(key, out Task? last) && ReferenceEquals(last, done))
                            _queues.Remove(key);
                }, TaskScheduler.Default);
                return next;
            }
        }

        bool BeginWork(Player player)
        {
            StrongBox<int> count = _inFlight.GetValue(player, _ => new StrongBox<int>());
            while (true)
            {
                int current = Volatile.Read(ref count.Value);
                if (current >= MaxRequestsInFlight)
                    return false;
                if (Interlocked.CompareExchange(ref count.Value, current + 1, current) == current)
                    return true;
            }
        }

        void EndWork(Player player)
        {
            if (!_inFlight.TryGetValue(player, out StrongBox<int>? count))
                return;
            while (true)
            {
                int current = Volatile.Read(ref count.Value);
                if (current <= 0 || Interlocked.CompareExchange(ref count.Value, current - 1, current) == current)
                    return;
            }
        }

        /// <summary>The player's requests this instance is still working on, for tests.</summary>
        internal int RequestsInFlight(Player player)
            => _inFlight.TryGetValue(player, out StrongBox<int>? count) ? Volatile.Read(ref count.Value) : 0;

        /// <summary>Runs <paramref name="action"/> on the player's tick while it is still this instance's player in play.</summary>
        bool Dispatch(Player player, Action action, Action? skipped = null)
        {
            if (player.Playfield is not PlayfieldInstance playfield || playfield.IsDisposed)
                return false;
            playfield.DispatchPlayerProjection(player, () =>
            {
                if (!IsInPlay(player))
                {
                    skipped?.Invoke();
                    return;
                }

                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Land control update failed character=" + player.Identity.Instance);
                }
            });
            return true;
        }

        bool IsInPlay(Player player)
            => player.Session != null && player.Playfield is PlayfieldInstance playfield && !playfield.IsDisposed
                && _playfields.Value.FindPlayer(player.Identity.Instance, out Player current) && ReferenceEquals(current, player);

        /// <summary>
        /// A step of a request that must run on the player's tick, and what undoes the request if it never does. Exactly one
        /// of the two runs.
        /// </summary>
        sealed class TickStep(Player player, Action orElse, DateTime? deadlineUtc)
        {
            int _claimed;
            public Player Player { get; } = player;
            public Action OrElse { get; } = orElse;
            public DateTime? DeadlineUtc { get; } = deadlineUtc;
            public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;
        }

        void DispatchOrElse(Player player, Action step, Action orElse, TimeSpan? timeout)
        {
            var pending = new TickStep(player, orElse, timeout is { } t ? DateTime.UtcNow + t : null);
            _tickSteps[pending] = 0;
            if (!Dispatch(player, () =>
                {
                    if (!pending.TryClaim())
                        return;
                    _tickSteps.TryRemove(pending, out _);
                    step();
                }, skipped: () => GiveUp(pending)))
                GiveUp(pending);
        }

        void GiveUp(TickStep pending)
        {
            if (!pending.TryClaim())
                return;
            _tickSteps.TryRemove(pending, out _);
            try
            {
                pending.OrElse();
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Land control request could not be given up character=" + pending.Player.Identity.Instance);
            }
        }

        void SweepTickSteps()
        {
            DateTime now = DateTime.UtcNow;
            foreach (TickStep pending in _tickSteps.Keys)
                if (!IsInPlay(pending.Player) || pending.DeadlineUtc is { } deadline && deadline <= now)
                    GiveUp(pending);
        }

        /// <summary>The tick steps still waiting, for tests.</summary>
        internal int TickStepsWaiting => _tickSteps.Count;

        // ------------------------------------------------------------------------------------------------ publishing

        /// <summary>Reads a site back after a change and publishes it. Off the tick.</summary>
        void Refresh(int playfieldId, int site)
        {
            try
            {
                Publish(_store.Load(playfieldId, site));
            }
            catch (Exception exception) when (exception is MySqlException or InvalidOperationException or TimeoutException)
            {
                _logger.Error(exception, "Land control site reload failed " + playfieldId + "/" + site);
            }
        }

        /// <summary>
        /// Keeps the newer version of a site, applies it to its playfield here (towers, gas, clients), and refreshes the
        /// bonuses of the organizations and planters it concerns.
        /// </summary>
        void Publish(LandControlSiteState next)
        {
            ArgumentNullException.ThrowIfNull(next);
            lock (_publishLock)
            {
                LandControlSiteState? previous = _sites.TryGetValue(next.Key, out LandControlSiteState? cached) ? cached : null;
                if (previous != null && previous.Version >= next.Version)
                    return;
                _sites[next.Key] = next;
                if (_playfields.Value.TryGet(next.PlayfieldId, out PlayfieldInstance? playfield) && playfield != null)
                    playfield.Dispatch(() => ApplyToPlayfield(playfield));
                RefreshBonuses(previous, next);
                // Behind the playfield's own update, so a viewer there is told the controller's SimpleChar once it stands.
                BroadcastSite(next);
            }
        }

        /// <summary>
        /// On the playfield's tick: every site of the playfield as cached. Spawns the towers that stand and are not here,
        /// removes the ones that are gone, tells the clients, and sets each district's gas.
        /// </summary>
        void ApplyToPlayfield(PlayfieldInstance playfield)
        {
            if (playfield.IsDisposed || playfield.IsProxyInstance)
                return;
            PlayfieldTowers fixtures = _fixtures.GetValue(playfield, _ => new PlayfieldTowers());
            var planted = new List<TowerNpc>();
            var removed = new List<TowerNpc>();
            var standing = new HashSet<long>();
            foreach (LandControlSite site in _catalog.SitesOn(playfield.ResourceId))
            {
                LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
                foreach (LandControlTower tower in state.StandingTowers)
                {
                    standing.Add(tower.TowerId);
                    if (!SpawnsTowers
                        || (fixtures.Towers.TryGetValue(tower.TowerId, out TowerNpc? existing) && !existing.IsDead && existing.Playfield != null))
                        continue;
                    if (SpawnTower(playfield, site, state, tower) is { } npc)
                    {
                        fixtures.Towers[tower.TowerId] = npc;
                        planted.Add(npc);
                    }
                }
            }

            foreach ((long towerId, TowerNpc npc) in fixtures.Towers.ToArray())
            {
                if (standing.Contains(towerId) && !npc.IsDead && SpawnsTowers)
                    continue;
                fixtures.Towers.Remove(towerId);
                removed.Add(npc);
                if (!npc.IsDead && npc.Playfield != null)
                {
                    npc.Retired = true;
                    playfield.GetRequiredService<SpawnService>().DespawnNpc(npc);
                }
            }

            var players = new List<Player>();
            playfield.GetRequiredService<DynelRegistry>().CopyPlayers(players);
            if (planted.Count + removed.Count > 0)
            {
                Identity playfieldIdentity = PlayfieldIdentity(playfield);
                foreach (Player player in players)
                {
                    if (player.Session is not { } session)
                        continue;
                    foreach (TowerNpc npc in removed)
                        session.Send(new PlayfieldTowerUpdateClientMessage
                        {
                            Identity = playfieldIdentity, TowerId = ProxyIdentity(npc.TowerId), UpdateType = PlayfieldUpdateClientType.Destroyed
                        });
                    foreach (TowerNpc npc in planted)
                        session.Send(new PlayfieldTowerUpdateClientMessage
                        {
                            Identity = playfieldIdentity, TowerId = ProxyIdentity(npc.TowerId), UpdateType = PlayfieldUpdateClientType.Planted,
                            Tower = TowerInfoOf(npc)
                        });
                }
            }

            ApplyGas(playfield, fixtures, players, DateTime.UtcNow);
        }

        /// <summary>Sets each site's district gas on the playfield and tells the clients the ones that changed.</summary>
        void ApplyGas(PlayfieldInstance playfield, PlayfieldTowers fixtures, List<Player> players, DateTime nowUtc)
        {
            var changes = new List<FightModeName>();
            foreach (LandControlSite site in _catalog.SitesOn(playfield.ResourceId))
            {
                if (!playfield.FightModes.TryGetDistrict(site.District, out int district))
                    continue;
                LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
                FightMode? wanted = state.IsPlanted ? state.GasAt(nowUtc, site.Timing, Rules) : null;
                bool had = fixtures.Gas.TryGetValue(district, out FightMode current);
                if (wanted == null && !had)
                    continue;
                if (wanted is FightMode mode && had && mode == current)
                    continue;
                playfield.FightModes.SetOverride(district, wanted);
                if (wanted is FightMode set)
                    fixtures.Gas[district] = set;
                else
                    fixtures.Gas.Remove(district);
                AddGasEntries(changes, site, wanted);
            }

            if (changes.Count == 0)
                return;
            foreach (Player player in players)
                if (player.Session is { } session)
                    foreach (FightModeUpdate message in GasMessages(playfield, changes))
                        session.Send(message);
        }

        /// <summary>
        /// A site's FightModeChange_t entries: the remove of its id, then (unless <paramref name="mode"/> is null) the add of
        /// its absolute value 0..4. The client keeps one entry per site that way: a remove of an id it does not hold only
        /// prints an error, and an add alone would stack on an earlier one.
        /// </summary>
        internal static void AddGasEntries(List<FightModeName> entries, LandControlSite site, FightMode? mode)
        {
            entries.Add(GasEntry(site, null));
            if (mode != null)
                entries.Add(GasEntry(site, mode));
        }

        /// <summary>
        /// A FightModeChange_t for a site: keyed by a non-zero id per site, by the district's name (the client applies it
        /// only to a district of that name in the playfield), an absolute value 0..4, or removed.
        /// </summary>
        internal static FightModeName GasEntry(LandControlSite site, FightMode? mode) => new()
        {
            Unknown1 = site.PlayfieldId * 1000 + site.Site,
            Text = site.District,
            Unknown2 = mode == null ? FightModeRemove : FightModeAbsoluteAdd,
            Unknown3 = (byte)(mode is FightMode value ? (int)value : 0),
        };

        static IEnumerable<FightModeUpdate> GasMessages(PlayfieldInstance playfield, List<FightModeName> entries)
        {
            for (int i = 0; i < entries.Count; i += FightModeBatch)
                yield return new FightModeUpdate
                {
                    Identity = PlayfieldIdentity(playfield),
                    ResourceIdentity = PlayfieldIdentity(playfield),
                    Name = entries.Skip(i).Take(FightModeBatch).ToArray(),
                };
        }

        static Identity PlayfieldIdentity(PlayfieldInstance playfield) => new(IdentityType.Playfield2, playfield.ClientPlayfieldId);

        /// <summary>The identity type of a tower list entry's placeholder, as retail sends it (capture 2026-12-06).</summary>
        internal const IdentityType TowerProxyType = (IdentityType)0xC354;

        /// <summary>
        /// The tower list key the client matches updates and removals on (TowerProxyBase Identity A, compared whole):
        /// type 0xC354 with the tower's own instance, as retail sends it. It never names a dynel.
        /// </summary>
        internal static Identity ProxyIdentity(long towerId) => new(TowerProxyType, unchecked((int)towerId));

        /// <summary>
        /// A tower's entry in PlayfieldAllTowers and PlayfieldTowerUpdateClient. The stock client draws the entry as a dummy
        /// tower (its mesh, side beam and scale) every frame that no SimpleChar named by TowerCharId is in its dynel table,
        /// and hides the dummy while that real tower NPC is in view or the player is within 35 m of it (Gamecode.dll
        /// 0x10129b45). So TowerCharId must be the standing tower NPC's own identity: the dummy stands in for it far
        /// away, and the NPC's SimpleCharFullUpdate in range swaps it out.
        /// </summary>
        internal TowerInfo TowerInfoOf(TowerNpc npc)
        {
            int scale = npc.Stats.GetOrZero(CharacterStat.Scale);
            return new TowerInfo
            {
                PlaceholderId = ProxyIdentity(npc.TowerId),
                TowerCharId = npc.Identity,
                Position = new LostEden.Protocol.GameData.Vector3((float)npc.Position.x, (float)npc.Position.y, (float)npc.Position.z),
                // The tower template's Mesh (RDB 1010027 tower mesh) and MonsterData (its body).
                MeshId = npc.Stats.GetOrZero(CharacterStat.Mesh),
                Side = (Side)npc.Stats.GetOrZero(CharacterStat.Side),
                DestroyedMeshId = npc.Stats.GetOrZero(CharacterStat.MonsterData),
                Scale = scale > 0 ? scale / 100f : 1f,
                Class = (TowerClass)npc.TowerType,
            };
        }

        /// <summary>
        /// The NPC hash a tower item builds (its Tower_NPCHash, else its NpcHash) and that hash's authored NpcTemplates.json
        /// template at <paramref name="quality"/>. False when the item names no hash or the hash has no template (the
        /// placeholder fallback never stands in for a tower).
        /// </summary>
        internal bool TryTowerTemplate(int itemLowId, int quality, out MobTemplate template, out int npcHash, out string? itemName)
        {
            template = null!;
            ItemTemplate? item = _templates.TryGet(itemLowId, out ItemTemplate found) ? found : null;
            itemName = item?.Name;
            npcHash = item != null && item.Stats.TryGetValue(CharacterStat.Tower_NPCHash, out int hashValue) && hashValue != 0 ? hashValue
                : item != null && item.Stats.TryGetValue(CharacterStat.NpcHash, out int npcHashValue) ? npcHashValue : 0;
            string? hash = CityHashText(npcHash);
            return hash != null && _gameData.HasMobTemplate(hash) && _gameData.TryResolveMobTemplate(hash, quality, out template)
                && !template.UnresolvedPlaceholder;
        }

        /// <summary>
        /// Spawns one standing tower as an NPC: the NPC template of its item's NPC hash at the tower's QL (body, health,
        /// armour, guns, regeneration), named as the item, with the owner's side and organization. On the playfield's tick.
        /// </summary>
        TowerNpc? SpawnTower(PlayfieldInstance playfield, LandControlSite site, LandControlSiteState state, LandControlTower tower)
        {
            if (!TryTowerTemplate(tower.ItemLowId, tower.Quality, out MobTemplate template, out int npcHash, out string? itemName))
            {
                _logger.Warn("Land control tower has no NPC template item=" + tower.ItemLowId + " hash=" + (CityHashText(npcHash) ?? "none")
                    + " tower=" + tower.TowerId);
                return null;
            }

            string hash = template.Hash;
            if (!string.IsNullOrEmpty(itemName))
                template.Name = itemName;
            template.Features.Add(NpcFeature.NoRotate);
            // Who owns it and which tower it is are the site's, not the template's.
            template.Stats[(int)CharacterStat.Side] = state.Side;
            template.Stats[(int)CharacterStat.Clan] = state.OrganizationId ?? 0;
            template.Stats[(int)CharacterStat.TowerType] = tower.TowerType;
            template.Stats[(int)CharacterStat.Tower_NPCHash] = npcHash;
            template.Stats[(int)CharacterStat.TowerInstance] = (int)Math.Min(tower.TowerId, int.MaxValue);
            try
            {
                var at = new AORebirth.Core.Vector.Vector3(tower.X, tower.Y, tower.Z);
                NpcCharacter spawned = playfield.GetRequiredService<SpawnService>().SpawnMob(template, at, level: tower.Quality,
                    spawnSource: SpawnSource.ItemSpawn, spawnHash: hash, attachDefaultBrain: false,
                    create: (identity, builder) => new TowerNpc(identity, builder)
                    {
                        Service = this,
                        PlayfieldId = site.PlayfieldId,
                        Site = site.Site,
                        TowerId = tower.TowerId,
                        TowerType = tower.TowerType,
                        Quality = tower.Quality,
                        ItemLowId = tower.ItemLowId,
                        ItemHighId = tower.ItemHighId,
                        PlantedBy = tower.PlantedBy,
                        BuildEffectUntilUtc = tower.CreatedAtUtc + BuildEffectWindow,
                    });
                if (spawned is TowerNpc standing)
                    standing.TemplateMaxHealth = standing.Stats.GetOrZero(CharacterStat.MaxHealth);
                return spawned as TowerNpc;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Land control tower spawn failed tower=" + tower.TowerId + " site=" + site);
                return null;
            }
        }

        static string? CityHashText(int value) => value == 0 ? null : Cities.CityService.HashText(value);

        /// <summary>Every standing tower of the playfield, for PlayfieldAllTowers on zone-in. On the tick.</summary>
        public List<TowerInfo> TowersFor(PlayfieldInstance playfield)
        {
            var towers = new List<TowerInfo>();
            if (!Enabled || playfield.IsProxyInstance || _catalog.SitesOn(playfield.ResourceId).Count == 0)
                return towers;
            ApplyToPlayfield(playfield);
            if (!_fixtures.TryGetValue(playfield, out PlayfieldTowers? fixtures))
                return towers;
            foreach (TowerNpc npc in fixtures.Towers.Values)
                if (!npc.IsDead && npc.Playfield != null)
                    towers.Add(TowerInfoOf(npc));
            return towers;
        }

        /// <summary>
        /// The playfield's planted sites' gas for a client entering it (FightModeUpdate): the client starts every playfield
        /// with its districts' own modes. On the tick.
        /// </summary>
        public IEnumerable<MessageBody> GasFor(PlayfieldInstance playfield)
        {
            if (!Enabled || playfield.IsProxyInstance || !_fixtures.TryGetValue(playfield, out PlayfieldTowers? fixtures) || fixtures.Gas.Count == 0)
                return [];
            var entries = new List<FightModeName>();
            foreach (LandControlSite site in _catalog.SitesOn(playfield.ResourceId))
                if (playfield.FightModes.TryGetDistrict(site.District, out int district) && fixtures.Gas.TryGetValue(district, out FightMode mode))
                    AddGasEntries(entries, site, mode);
            return GasMessages(playfield, entries).ToArray();
        }

        // ------------------------------------------------------------------------------------------------ timers

        /// <summary>Reloads every site whose version moved; gives up stale pending towers and lost tick steps.</summary>
        void Sync()
        {
            if (_disposed || Interlocked.Exchange(ref _syncing, 1) != 0)
                return;
            try
            {
                SweepTickSteps();
                foreach (((int playfieldId, int site), long version) in _store.Versions())
                {
                    if (_sites.TryGetValue((playfieldId, site), out LandControlSiteState? cached) && cached.Version >= version)
                        continue;
                    if (_catalog.TryGetSite(playfieldId, site, out _))
                        Publish(_store.Load(playfieldId, site));
                }

                if (_world == null || _world.IsDutyHolder)
                {
                    foreach ((int playfieldId, int site, long towerId) in _store.StalePending(StalePendingAge))
                        Queue((playfieldId, site), () => Publish(_store.AbandonTower(playfieldId, site, towerId)));
                    _store.AbandonStaleContracts(StalePendingAge);
                    RemoveOrphaned();
                }

                ReloadContracts();
                RefreshContractEligibility();
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Land control sync failed");
            }
            finally
            {
                Volatile.Write(ref _syncing, 0);
            }
        }

        /// <summary>
        /// EXPLOIT guard: a planter kicked, or an organization disbanded, while the planter was offline: no login brings the
        /// towers down, and they kept their bonuses and the site. Its failure leaves the rest of the sync alone.
        /// </summary>
        void RemoveOrphaned()
        {
            try
            {
                foreach (LandControlSiteState state in _store.RemoveOrphaned())
                    Publish(state);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Towers without a planter or organization could not be removed");
            }
        }

        /// <summary>
        /// The gas cycle: each playfield here re-applies its sites' gas (only changes are sent), then every site of every
        /// playfield whose gas changed goes to the planet-wide viewers (<see cref="SiteGasTick"/>).
        /// </summary>
        void GasTick()
        {
            if (_disposed || !Enabled || Interlocked.Exchange(ref _gassing, 1) != 0)
                return;
            try
            {
                var playfieldIds = new HashSet<int>(_catalog.Sites.Select(s => s.PlayfieldId));
                foreach (int playfieldId in playfieldIds)
                {
                    if (!_playfields.Value.TryGet(playfieldId, out PlayfieldInstance? playfield) || playfield == null || playfield.IsDisposed)
                        continue;
                    playfield.Dispatch(() =>
                    {
                        PlayfieldTowers fixtures = _fixtures.GetValue(playfield, _ => new PlayfieldTowers());
                        var players = new List<Player>();
                        playfield.GetRequiredService<DynelRegistry>().CopyPlayers(players);
                        ApplyGas(playfield, fixtures, players, DateTime.UtcNow);
                    });
                }

                SiteGasTick(DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Land control gas tick failed");
            }
            finally
            {
                Volatile.Write(ref _gassing, 0);
            }
        }

        // ------------------------------------------------------------------------------------------------ messages

        static MessageBody Text(Player player, string text)
            => new FormatFeedbackMessage
            {
                Identity = player.Identity, Unknown = 1, Unknown1 = 0, Unknown2 = 0,
                Message = ClientFeedback.FormatText(ClientFeedback.PlainText, text)
            };

        static void SendText(Player player, string text) => player.Session?.Send(Text(player, text));

        IEnumerable<Player> OnlineMembers(int organizationId)
            => _playfields.Value.SnapshotPlayers().Where(p => p.Organization?.Id == organizationId && p.Session != null);

        /// <summary>A line to an organization's channel (retail: tower reports went to the org channel).</summary>
        void TellOrganization(int organizationId, string text)
        {
            if (organizationId <= 0)
                return;
            if (_chat?.SendOrganizationMessage(organizationId, text) == true)
                return;
            foreach (Player member in OnlineMembers(organizationId))
                Dispatch(member, () => SendText(member, text));
        }

        /// <summary>World command that carries an "All Towers" announcement to the other zone instances.</summary>
        const string AnnounceCommand = "lc.announce";

        /// <summary>The chat channels' wire identity (retail 42949672960 and 42949672962): type Towers (10), ids 0 and 2 (ChatChannels.json).</summary>
        const int TowersChannelType = 10;
        const uint AllTowersChannelId = 0, BattleOutcomeChannelId = 2;

        /// <summary>An "All Towers" announcement (an attack): the chat channel, or every player online when chat can not be reached.</summary>
        void AnnounceToAll(string text) => Announce(AllTowersChannelId, "All Towers", text);

        /// <summary>A "Tower Battle Outcome" announcement (a base lost, a victory).</summary>
        void AnnounceOutcome(string text) => Announce(BattleOutcomeChannelId, "Tower Battle Outcome", text);

        void Announce(uint channelId, string channelName, string text)
        {
            if (_chat?.SendChannelMessage(TowersChannelType, channelId, channelName, text) == true)
                return;
            AnnounceHere(text);
            _commands?.BroadcastAsync(AnnounceCommand, text);
        }

        void OnAnnounceElsewhere(InstanceCommand command)
        {
            if (command.Arguments.Count > 0)
                AnnounceHere(command.Arguments[0]);
        }

        void AnnounceHere(string text)
        {
            foreach (Player player in _playfields.Value.SnapshotPlayers())
                if (player.Session != null)
                    Dispatch(player, () => SendText(player, text));
        }
    }
}
