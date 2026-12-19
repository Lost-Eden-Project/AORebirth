namespace ZoneEngine_New.Core.Quests.Dungeons.Static
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;

    using AORebirth.Database.Domain.Dungeons;

    using LostEden.Protocol.GameData;

    using Utility.GameData.Missions;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Walk-in dungeons behind world doors (<see cref="StaticDungeonCatalog"/>). Using or walking into an ACG entrance
    /// (or, in zones that build their dungeons behind doors, the door) the catalog knows, with no mission key for a quest dungeon behind it, puts the player in that dungeon's one
    /// shared instance: every player at an entrance, teamed or not, meets in the same live instance. It is built off the
    /// tick on first entry and released by the same empty-dungeon sweep as quest dungeons. Each dungeon's instance id is
    /// recorded once in <c>staticdungeoninstances</c> and kept across releases, so every zone instance shares it and a
    /// login inside it, after a release or a restart, is built back into the same dungeon.
    /// </summary>
    public sealed class StaticDungeonService : IDisposable
    {
        /// <summary>The owner every instance row is recorded under: one instance per entrance, shared by everyone.</summary>
        const int OwnerShared = 2;
        const int SharedOwnerId = 0;

        /// <summary>Minimum time between one player's entrance requests: they can cost a database read.</summary>
        static readonly TimeSpan RequestCooldown = TimeSpan.FromMilliseconds(750);

        static readonly TimeSpan PurgeInterval = TimeSpan.FromMinutes(10);

        /// <summary>A live or building instance: the dungeon recorded under <see cref="StaticDungeonBlueprint.Key"/>.</summary>
        sealed record Instance(int PlayfieldId, MissionPlacementIdentity Key);

        readonly StaticDungeonCatalog _catalog;
        readonly IStaticDungeonInstanceStore _store;
        readonly IItemInstanceIdAllocator _ids;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IGameData _gameData;
        readonly IZoneLogger _logger;
        readonly ConcurrentDictionary<MissionPlacementIdentity, int> _byKey = new();
        readonly ConcurrentDictionary<int, Instance> _byPlayfield = new();
        readonly ConcurrentDictionary<int, long> _lastRequest = new();
        /// <summary>Instance builds in flight, by dungeon playfield: every entrant waits on the one build.</summary>
        readonly ConcurrentDictionary<int, Lazy<Task<bool>>> _pendingBuilds = new();
        readonly Timer _purge;
        int _purging;

        public StaticDungeonService(StaticDungeonCatalog catalog, MissionDestinationSource entrances, IStaticDungeonInstanceStore store,
            IItemInstanceIdAllocator ids, Lazy<PlayfieldManager> playfields, IGameData gameData, IZoneLogger logger,
            ZoneEngine_New.Core.World.WorldLink? world = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            // Entrances resolve through the catalog (a door's placement is not in the entrance catalog); the parameter
            // stays so the service is built as before.
            ArgumentNullException.ThrowIfNull(entrances);
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _ids = ids ?? throw new ArgumentNullException(nameof(ids));
            _playfields = playfields ?? throw new ArgumentNullException(nameof(playfields));
            _gameData = gameData ?? throw new ArgumentNullException(nameof(gameData));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            // World only chose which zone purged stale rows; rows are no longer purged. The parameter stays so the service
            // is built as before.
            _ = world;
            _purge = new Timer(_ => PurgeStaleRows(), null, PurgeInterval, PurgeInterval);
        }

        public void Dispose() => _purge.Dispose();

        public StaticDungeonCatalog Catalog => _catalog;

        /// <summary>
        /// The player used or walked into a MissionEntrance that no carried mission key opened. When the catalog has a
        /// dungeon behind it, they are sent into its shared instance (built if needed): the quest dungeon of a step they
        /// hold, else the entrance's own. False when no dungeon there takes them, so other entrance handling can take the use.
        /// </summary>
        public bool TryEnter(Player player, Identity target)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (target.Type is not (IdentityType.ACGEntrance or IdentityType.Door) || !_catalog.HasEntrance(target))
                return false;

            lock (player.PersistenceGate)
            {
                if (player.IsPersistenceQuarantined || player.IsDead || player.Session is not IZoneSession session
                    || player.Playfield is not Playfield playfield || playfield is AcgDungeonPlayfield
                    || !_catalog.TrySelect(target, step => HoldsStep(player, playfield, step), out StaticDungeonBlueprint blueprint)
                    || playfield.Identity.Instance != blueprint.Entrance.PlayfieldId
                    || !QuestDungeonService.WithinEntrance(player, blueprint.Entrance) || !TryBeginRequest(player))
                    return false;

                return Enter(player, session, playfield, target, blueprint);
            }
        }

        /// <summary>True when the player holds the Quests.json step <paramref name="step"/> active.</summary>
        static bool HoldsStep(Player player, Playfield playfield, string step)
        {
            if (playfield.GetService<QuestService>() is not QuestService quests)
                return false;
            foreach (PlayerQuest quest in quests.GetLog(player).Quests.Values)
                if (quest.IsActive && string.Equals(quest.Template.Hash, step, StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>
        /// A GM enters the dungeon behind <paramref name="entranceInstance"/> from anywhere, into its shared instance (no
        /// range check; the use cooldown still applies): the ACG entrance with that instance, else the door, else the quest
        /// dungeon whose Generator it is. False when the catalog has no such dungeon or the GM cannot be moved now.
        /// </summary>
        public bool TryEnterAsGm(Player player, uint entranceInstance)
        {
            ArgumentNullException.ThrowIfNull(player);
            int instance = unchecked((int)entranceInstance);
            var target = new Identity { Type = IdentityType.ACGEntrance, Instance = instance };
            if (!_catalog.TryGet(target, out _))
                target = new Identity { Type = IdentityType.Door, Instance = instance };
            if (!_catalog.TryGet(target, out _))
                target = new Identity { Type = (IdentityType)DungeonLayoutGenerator.BuildingIdentityType, Instance = instance };
            return TryEnterAsGm(player, target);
        }

        /// <summary>An entrance's own dungeon, or (a building identity) the dungeon recorded under it.</summary>
        bool TryResolveGm(Identity target, out StaticDungeonBlueprint blueprint)
            => _catalog.TryGet(target, out blueprint)
                || _catalog.TryGetByKey(new MissionPlacementIdentity(unchecked((uint)target.Type), unchecked((uint)target.Instance)), out blueprint);

        bool TryEnterAsGm(Player player, Identity target)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!TryResolveGm(target, out StaticDungeonBlueprint blueprint))
                return false;
            lock (player.PersistenceGate)
            {
                if (player.IsPersistenceQuarantined || player.IsDead || player.Session is not IZoneSession session
                    || player.Playfield is not Playfield playfield || !TryBeginRequest(player))
                    return false;
                return Enter(player, session, playfield, target, blueprint, gm: true);
            }
        }

        bool Enter(Player player, IZoneSession session, Playfield playfield, Identity target, StaticDungeonBlueprint blueprint,
            bool gm = false)
        {
            PlayfieldManager playfields = _playfields.Value;
            // The dungeon's navmesh bakes while the player waits; the same mesh serves every instance of this entrance.
            _ = playfields.DungeonNavMeshes.GetOrStart(blueprint.Layout);

            if (!TryGetOrCreateInstance(blueprint, out Instance instance))
            {
                _logger.Warn("Static dungeon " + blueprint.Name + ": no instance id could be allocated; the entrance did nothing");
                return true;
            }

            int dungeonPlayfield = instance.PlayfieldId;
            // Already live here: the tick only hands the player over, facing into the entrance room.
            if (playfields.TryReuseStaticDungeon(dungeonPlayfield, out StaticDungeonPlayfield live))
                return session.TransferToPlayfield(live, live.Layout.Spawn, live.Layout.SpawnHeading);

            // World has not said where this instance runs: ask off the tick, then try the entrance again.
            ZoneEngine_New.Core.World.WorldLink? link = playfields.World;
            if (link != null && !link.HostsPlayfield(dungeonPlayfield))
            {
                _ = link.ResolveAsync(dungeonPlayfield).ContinueWith(resolve =>
                {
                    if (!resolve.IsCompletedSuccessfully || !resolve.Result.Accepted) return;
                    bool local = string.Equals(resolve.Result.Instance, link.Instance.Name, StringComparison.OrdinalIgnoreCase);
                    playfield.DispatchPlayerProjection(player, () =>
                    {
                        if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null) return;
                        if (local) Reenter(player, target, gm);
                        else playfields.CrossInstance?.Start(player, dungeonPlayfield, blueprint.Layout.Spawn, blueprint.Layout.SpawnHeading,
                            AORebirth.World.Contracts.V1.ArrivalKind.ArrivalDungeon);
                    });
                }, TaskScheduler.Default);
                return true;
            }

            // Building costs several tick budgets (geometry, collision, navmesh wait, spawns, chests): on the thread pool,
            // then the entrance is tried again once the instance is live. Everyone who enters meanwhile waits on it.
            Task<bool> build = _pendingBuilds.GetOrAdd(dungeonPlayfield,
                _ => new Lazy<Task<bool>>(() => Task.Run(() => BuildOffTick(dungeonPlayfield, blueprint)))).Value;
            build.ContinueWith(done =>
            {
                if (!done.IsCompletedSuccessfully || !done.Result) return;
                playfield.DispatchPlayerProjection(player, () =>
                {
                    if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null) return;
                    Reenter(player, target, gm);
                });
            }, TaskScheduler.Default);
            return true;
        }

        /// <summary>
        /// The entrance's one instance: the one in memory, else the one the shared table holds (another zone instance may
        /// have made it), else a new one from the durable allocator, recorded in both. A raced insert (two zones, one
        /// door) re-reads the row and takes the winner's.
        /// </summary>
        internal bool TryGetOrCreateInstance(StaticDungeonBlueprint blueprint, out int playfieldId)
        {
            bool found = TryGetOrCreateInstance(blueprint, out Instance instance);
            playfieldId = found ? instance.PlayfieldId : 0;
            return found;
        }

        bool TryGetOrCreateInstance(StaticDungeonBlueprint blueprint, out Instance instance)
        {
            // The row's entrance columns hold the dungeon's key: the entrance itself, or a quest dungeon's building.
            MissionPlacementIdentity key = blueprint.Key;
            if (_byKey.TryGetValue(key, out int known) && _byPlayfield.TryGetValue(known, out instance!))
                return true;

            StaticDungeonInstanceRow? row = _store.Find(key.IdentityType, key.IdentityInstance, OwnerShared, SharedOwnerId);
            if (row == null)
            {
                if (!StaticDungeonIds.TryCreate(_ids.Allocate(), out int playfieldId))
                {
                    instance = null!;
                    return false;
                }
                row = new StaticDungeonInstanceRow
                {
                    PlayfieldId = playfieldId, EntranceType = key.IdentityType, EntranceInstance = key.IdentityInstance,
                    OwnerKind = OwnerShared, OwnerId = SharedOwnerId, CreatedAtUtcTicks = DateTime.UtcNow.Ticks
                };
                if (!_store.TryInsert(row))
                    row = _store.Find(key.IdentityType, key.IdentityInstance, OwnerShared, SharedOwnerId) ?? row;
            }

            instance = new Instance(row.PlayfieldId, key);
            _byPlayfield[instance.PlayfieldId] = instance;
            _byKey[key] = instance.PlayfieldId;
            return true;
        }

        bool BuildOffTick(int dungeonPlayfield, StaticDungeonBlueprint blueprint)
        {
            try
            {
                StaticDungeonPlayfield world = _playfields.Value.GetOrCreateStaticDungeon(dungeonPlayfield, blueprint,
                    RandomNumberGenerator.GetInt32(int.MaxValue), OnReleased);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Static dungeon instance live playfield={0} entrance={1} ({2}) placed npcs={3} chests={4} turrets={5}",
                    dungeonPlayfield, blueprint.Entrance.IdentityInstance, blueprint.Name, world.Placed.Npcs, world.Placed.Chests, world.Placed.Turrets));
                return true;
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
            {
                return true;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture, "Static dungeon build failed playfield={0} entrance={1}",
                    dungeonPlayfield, blueprint.Entrance.IdentityInstance));
                return false;
            }
            finally
            {
                _pendingBuilds.TryRemove(dungeonPlayfield, out _);
            }
        }

        /// <summary>Tries the entrance again after off-tick work finished for it, without the use cooldown in the way.</summary>
        void Reenter(Player player, Identity target, bool gm)
        {
            _lastRequest.TryRemove(player.Identity.Instance, out _);
            if (gm)
                TryEnterAsGm(player, target);
            else
                TryEnter(player, target);
        }

        /// <summary>
        /// The instance was disposed (released): only this zone's memory of it goes. Its row stays, so the dungeon keeps
        /// its instance id: the next entry builds a fresh instance under it, and a character who logged off inside comes
        /// back into that fresh instance (team request 181).
        /// </summary>
        internal void OnReleased(StaticDungeonPlayfield dungeon)
        {
            int playfieldId = dungeon.Identity.Instance;
            if (_byPlayfield.TryRemove(playfieldId, out Instance? instance))
                _byKey.TryRemove(new KeyValuePair<MissionPlacementIdentity, int>(instance.Key, playfieldId));
        }

        /// <summary>
        /// Login inside a static instance: the live instance when it still runs here (the stored position stands);
        /// otherwise (released while the character was away, or after a restart) the dungeon's instance built again,
        /// where the stored position stands too, since a static dungeon's rooms never change; when that build fails, in
        /// front of its entrance, where the exit door puts people down; otherwise (the entrance has no dungeon any more,
        /// or the row is gone) the respawn point.
        /// </summary>
        internal (Playfield Playfield, Vector3? Position, PlayfieldAdmission? Admission) ResolveLogin(int storedPlayfield)
        {
            if (!StaticDungeonIds.IsStaticDungeonPlayfield(storedPlayfield))
                throw new ArgumentOutOfRangeException(nameof(storedPlayfield));
            PlayfieldManager playfields = _playfields.Value;
            if (playfields.TryGetStaticDungeon(storedPlayfield, out StaticDungeonPlayfield live))
                return (live, null, null);

            // The entrance as the catalog resolved it: a door's placement is not in the entrance catalog.
            StaticDungeonBlueprint? behind = null;
            if (_byPlayfield.TryGetValue(storedPlayfield, out Instance? instance))
                _catalog.TryGetByKey(instance.Key, out behind!);
            else if (_store.Load(storedPlayfield) is { } row)
                _catalog.TryGetByKey(new MissionPlacementIdentity(row.EntranceType, row.EntranceInstance), out behind!);
            if (behind != null)
            {
                if (TryRebuildForLogin(playfields, behind, storedPlayfield, out (Playfield, Vector3?, PlayfieldAdmission?) back))
                    return back;

                Vector3 landing = AcgDungeonPlayfield.ExitLanding(behind.Entrance, out _);
                PlayfieldAdmission admission = AcquireForLogin(playfields, behind.Entrance.PlayfieldId, landing);
                return (admission.Playfield, landing, admission);
            }

            RespawnContentCatalog respawn = _gameData.RespawnContent;
            if (respawn.PlayfieldId <= 0 || respawn.Position is not { Length: 3 })
                throw new InvalidOperationException("No respawn destination is configured for a login in a released static dungeon.");
            var respawnAt = new Vector3(respawn.Position[0], respawn.Position[1], respawn.Position[2]);
            PlayfieldAdmission respawnAdmission = AcquireForLogin(playfields, respawn.PlayfieldId, respawnAt);
            return (respawnAdmission.Playfield, respawnAt, respawnAdmission);
        }

        /// <summary>
        /// Builds the dungeon's instance for a login, as an entrance would (a quest dungeon is rebuilt at login the same
        /// way). Under the stored id the stored position stands; under another id (the entrance's row was lost and it took
        /// a new one) the character arrives at the dungeon's arrival point. Another zone instance running it moves the
        /// login there. False, logged, when the build fails: the caller puts the character in front of the entrance.
        /// </summary>
        bool TryRebuildForLogin(PlayfieldManager playfields, StaticDungeonBlueprint blueprint, int storedPlayfield,
            out (Playfield Playfield, Vector3? Position, PlayfieldAdmission? Admission) login)
        {
            login = default;
            if (!TryGetOrCreateInstance(blueprint, out Instance instance))
                return false;

            int playfieldId = instance.PlayfieldId;
            try
            {
                StaticDungeonPlayfield dungeon = playfields.GetOrCreateStaticDungeon(playfieldId, blueprint,
                    RandomNumberGenerator.GetInt32(int.MaxValue), OnReleased);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Static dungeon instance rebuilt for a login playfield={0} entrance={1} ({2})",
                    playfieldId, blueprint.Entrance.IdentityInstance, blueprint.Name));
                login = (dungeon, playfieldId == storedPlayfield ? null : dungeon.ArrivalFor(blueprint.Layout.Spawn), null);
                return true;
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException) when (playfieldId == storedPlayfield)
            {
                // The login handler logs in again on the instance that runs it, at the stored position.
                throw;
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
            {
                throw new ZoneEngine_New.Core.World.LoginRelocationException(playfieldId, blueprint.Layout.Spawn);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Static dungeon rebuild for a login failed playfield={0} entrance={1}; landing in front of the entrance",
                    playfieldId, blueprint.Entrance.IdentityInstance));
                return false;
            }
        }

        static PlayfieldAdmission AcquireForLogin(PlayfieldManager playfields, int playfieldId, Vector3 position)
        {
            try
            {
                return playfields.AcquirePlayfield(playfieldId);
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
            {
                throw new ZoneEngine_New.Core.World.LoginRelocationException(playfieldId, position);
            }
        }

        /// <summary>Releases an instance now if nobody is in it. False while occupied or when it is not live here.</summary>
        public bool TryReset(int playfieldId) => _playfields.Value.TryReleaseStaticDungeon(playfieldId);

        /// <summary>The live instances this zone instance runs, for GM listing: playfield, entrance, owner, players, NPCs left.</summary>
        public IReadOnlyList<(int PlayfieldId, StaticDungeonBlueprint Blueprint, string Owner, int Players, int NpcsLeft)> LiveInstances()
        {
            var rows = new List<(int, StaticDungeonBlueprint, string, int, int)>();
            foreach (StaticDungeonPlayfield dungeon in _playfields.Value.SnapshotStaticDungeons())
            {
                string owner = _byPlayfield.ContainsKey(dungeon.Identity.Instance) ? "shared" : "unknown";
                int players = 0;
                int npcs = 0;
                foreach (Dynel dynel in dungeon.GetRequiredService<DynelRegistry>().Dynels())
                {
                    if (dynel is Player) players++;
                    else if (dynel is NpcCharacter { IsDead: false }) npcs++;
                }
                rows.Add((dungeon.Identity.Instance, dungeon.Blueprint, owner, players, npcs));
            }
            return rows;
        }

        /// <summary>The owner every instance row is recorded under.</summary>
        internal static (int Kind, int Id) SharedOwner => (OwnerShared, SharedOwnerId);

        /// <summary>Tests: the instance id recorded for a dungeon key (an entrance's own dungeon: the entrance), or 0.</summary>
        internal int InstanceOf(MissionPlacementIdentity key)
            => _byKey.TryGetValue(key, out int playfieldId) ? playfieldId : 0;

        /// <summary>Tests: whether a build for <paramref name="playfieldId"/> is still running; waits for it when it is.</summary>
        internal bool WaitForBuild(int playfieldId, TimeSpan timeout)
            => !_pendingBuilds.TryGetValue(playfieldId, out Lazy<Task<bool>>? build) || build.Value.Wait(timeout);

        bool TryBeginRequest(Player player)
        {
            long now = DateTime.UtcNow.Ticks;
            int id = player.Identity.Instance;
            if (_lastRequest.TryGetValue(id, out long last) && now - last < RequestCooldown.Ticks)
                return false;
            _lastRequest[id] = now;
            return true;
        }

        /// <summary>
        /// Forgets entrance requests past their cooldown. Instance rows are never purged: each is its dungeon's lasting
        /// instance id, which a character who logged off inside needs to come back in however long they were away.
        /// </summary>
        void PurgeStaleRows()
        {
            if (Interlocked.Exchange(ref _purging, 1) == 1)
                return;
            try
            {
                long cutoff = DateTime.UtcNow.Ticks - RequestCooldown.Ticks;
                foreach (KeyValuePair<int, long> request in _lastRequest.ToArray())
                    if (request.Value < cutoff)
                        _lastRequest.TryRemove(request.Key, out _);
            }
            finally
            {
                Volatile.Write(ref _purging, 0);
            }
        }
    }
}
