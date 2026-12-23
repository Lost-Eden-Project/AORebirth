namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility.GameData.Missions;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Quests.Dungeons;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// City raid ships (live, 2026-12-05 captures): when a raid's General dies before a team of four or more, a door
    /// (item 254443) stands where the ship landed, and standing at it or using it takes the team into a generated alien ship (ACG style
    /// 382, Alien ACG (dng)) with a boss floor. The ship is a mission dungeon with no quest behind it: its parameters are
    /// planned once when the door opens (Missions.json names its layout, population and chests), it is built on the first
    /// entry and rebuilt from the same seed if it was released, and only the raid group the door opened for may enter.
    /// The door goes when its lifetime ends, or at once when the ship's boss dies (NPC script CloseRaidShip): the run is
    /// over, so nobody boards any more, while those inside finish and walk out. Ships live in memory: a restart closes
    /// every door, and a login inside a ship that is gone comes out at its door.
    /// </summary>
    public sealed class CityRaidShipService : IDisposable
    {
        /// <summary>The door a ship is entered by (Door, "Try walking through to see where it leads").</summary>
        public const int DoorTemplate = 254443;

        const float EntryHorizontalRange = 10f;
        const float EntryVerticalRange = 14f;

        static readonly TimeSpan RequestCooldown = TimeSpan.FromMilliseconds(750);
        static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The door's model is a 2 cm marker and the captured teams never used it: the server took them in while they
        /// stood at it (8.8 and 17.6 s after it appeared, no message from the client). A member within this many metres
        /// of the door goes in.
        /// </summary>
        const float StepInHorizontalRange = 4f;

        static readonly TimeSpan StepInInterval = TimeSpan.FromSeconds(1);

        /// <summary>One open ship: its door on the city, the dungeon behind it and who may enter.</summary>
        sealed class Ship
        {
            public required string QuestId { get; init; }
            public required QuestDungeonParameters Parameters { get; init; }
            public required MissionEntrancePlacement Entrance { get; init; }
            public required HashSet<int> Roster { get; init; }
            public required int CityPlayfield { get; init; }
            public required Identity Door { get; init; }
            /// <summary>
            /// When the door's lifetime ends. A ship closed before then (<see cref="Closed"/>) is still remembered until
            /// this, so a login inside it still comes out at its landing.
            /// </summary>
            public required long ExpiresAtUtcTicks { get; init; }

            public int DoorRemoved;

            /// <summary>1 once the ship is over before its time (its boss died): nobody boards any more.</summary>
            public int Closed;

            /// <summary>Whether the door still takes the raid group in: not closed and its lifetime not over.</summary>
            public bool IsOpen(long nowUtcTicks) => Volatile.Read(ref Closed) == 0 && ExpiresAtUtcTicks > nowUtcTicks;
        }

        readonly DungeonLayoutGenerator _layouts;
        readonly IItemInstanceIdAllocator _ids;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IZoneLogger _logger;
        readonly ConcurrentDictionary<int, Ship> _byDoor = new();
        readonly ConcurrentDictionary<int, Ship> _byDungeon = new();
        readonly ConcurrentDictionary<int, long> _lastRequest = new();
        readonly ConcurrentDictionary<int, Lazy<Task<bool>>> _pendingBuilds = new();
        readonly Timer _sweep;
        readonly Timer _stepIn;
        /// <summary>
        /// Members seen on the city outside their ship's step-in range since they last went in: only they go in when
        /// they reach the door. The ship's exit door puts a member down inside that range.
        /// </summary>
        readonly ConcurrentDictionary<int, byte> _stepInArmed = new();
        int _timePercent = 100;

        public CityRaidShipService(DungeonLayoutGenerator layouts, QuestDungeonService dungeons, IItemInstanceIdAllocator ids,
            Lazy<PlayfieldManager> playfields, IZoneLogger logger)
        {
            _layouts = layouts ?? throw new ArgumentNullException(nameof(layouts));
            ArgumentNullException.ThrowIfNull(dungeons);
            _ids = ids ?? throw new ArgumentNullException(nameof(ids));
            _playfields = playfields ?? throw new ArgumentNullException(nameof(playfields));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            dungeons.OtherDungeonLogin = ResolveLogin;
            _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
            _stepIn = new Timer(_ => StepIn(), null, StepInInterval, StepInInterval);
        }

        public void Dispose()
        {
            _sweep.Dispose();
            _stepIn.Dispose();
        }

        /// <summary>
        /// Percent of their written length that NPC program delays take in ships (a GM's <c>.raidship speed</c>): ships
        /// opened from now on, and every live one at once. 100 as written.
        /// </summary>
        public int TimePercent
        {
            get => Volatile.Read(ref _timePercent);
            set
            {
                int percent = Math.Clamp(value, 1, 1000);
                Volatile.Write(ref _timePercent, percent);
                foreach (Ship ship in _byDungeon.Values)
                    if (_playfields.Value.TryGetQuestDungeon(ship.Parameters.DungeonPlayfield, out QuestDungeonPlayfield live))
                        live.ScriptTimePercent = percent;
            }
        }

        /// <summary>
        /// Opens a ship on <paramref name="city"/>: plans mission <paramref name="missionName"/>'s dungeon at
        /// <paramref name="level"/> for <paramref name="roster"/> (character ids) and stands its door at <paramref name="at"/>
        /// for <paramref name="doorLifetime"/>. Runs on the city's tick. Null when the door stands; otherwise why not.
        /// </summary>
        public string? Open(PlayfieldInstance city, Vector3 at, IReadOnlyCollection<int> roster, int level, string missionName,
            TimeSpan doorLifetime)
        {
            ArgumentNullException.ThrowIfNull(city);
            ArgumentNullException.ThrowIfNull(roster);
            if (roster.Count == 0)
                return "Nobody to open the ship for.";
            if (!_layouts.IsAvailable)
                return "The dungeon generator is unavailable.";
            if (_layouts.Mission(missionName) is not MissionDefinition mission)
                return "Missions.json has no mission '" + missionName + "'.";
            int quality = Math.Clamp(level, 1, 300);
            if (_layouts.Resolve(mission.Dungeon, quality, out string? problem) is not ResolvedDungeon dungeon)
                return "Mission " + missionName + " does not resolve at level " + quality + ": " + problem;
            if (city.GetService<IItemTemplateCatalog>() is not { } items || !items.TryGet(DoorTemplate, out ItemTemplate? doorTemplate)
                || doorTemplate == null)
                return "The ship door (item " + DoorTemplate + ") is not in items.dat.";
            if (!QuestDungeonIds.TryCreate(_ids.Allocate(), out string questId, out int dungeonPlayfield))
                return "No dungeon id could be allocated.";

            var registry = city.GetRequiredService<DynelRegistry>();
            var doorIdentity = new Identity { Type = IdentityType.Door, Instance = registry.AllocateStaticDynelIdentity().Instance };
            var entrance = MissionEntrancePlacement.FromPlacedDynel(unchecked((uint)doorIdentity.Type), unchecked((uint)doorIdentity.Instance),
                city.Identity.Instance, at.xf, at.yf, at.zf, 0f, 0f, 0f, 1f, "Alien ship");
            var parameters = new QuestDungeonParameters
            {
                Seed = RandomNumberGenerator.GetInt32(int.MaxValue),
                GeneratorVersion = DungeonLayoutGenerator.CurrentVersion,
                Mission = missionName,
                DungeonPlayfield = dungeonPlayfield,
                EntranceType = (int)doorIdentity.Type,
                EntranceInstance = doorIdentity.Instance,
                EntrancePlayfield = city.Identity.Instance,
                EntranceName = entrance.DisplayName,
                EntranceX = at.xf,
                EntranceY = at.yf,
                EntranceZ = at.zf,
                Quality = quality
            };
            if (!_layouts.ConfigureNewDungeon(parameters, dungeon, tokenReward: false, playerSide: 0, out string? layoutProblem))
                return "The ship could not be planned: " + layoutProblem;
            _playfields.Value.DungeonNavMeshes.Prewarm(parameters, _layouts);

            // The captured door stood open (Flags 0x80081401: the template's 0x80081001 and the open bit), unturned.
            int flags = doorTemplate.Stats.TryGetValue(CharacterStat.Flags, out int baseFlags) ? baseFlags : 0;
            StandDoor(city, doorIdentity, (flags & ~Door.LockedFlag) | Door.OpenFlag, at, roster, questId, parameters, entrance, doorLifetime);
            return null;
        }

        /// <summary>
        /// The planned ship's door stands on <paramref name="city"/> at <paramref name="at"/> for
        /// <paramref name="doorLifetime"/>, and <paramref name="roster"/> may enter it. Runs on the city's tick.
        /// </summary>
        internal void StandDoor(PlayfieldInstance city, Identity doorIdentity, int doorFlags, Vector3 at, IReadOnlyCollection<int> roster,
            string questId, QuestDungeonParameters parameters, MissionEntrancePlacement entrance, TimeSpan doorLifetime)
        {
            var door = new Door(doorIdentity, DoorTemplate, doorFlags, roomLink: 0)
            {
                Playfield = city,
                Position = at,
                Rotation = new AORebirth.Core.Vector.Quaternion(0, 0, 0, 1)
            };
            city.GetRequiredService<DynelRegistry>().Register(door);
            city.GetRequiredService<PlayfieldLocality>().RegisterDynel(door);

            int dungeonPlayfield = parameters.DungeonPlayfield;
            var ship = new Ship
            {
                QuestId = questId,
                Parameters = parameters,
                Entrance = entrance,
                Roster = new HashSet<int>(roster),
                CityPlayfield = city.Identity.Instance,
                Door = doorIdentity,
                ExpiresAtUtcTicks = DateTime.UtcNow.Add(doorLifetime).Ticks
            };
            _byDoor[doorIdentity.Instance] = ship;
            _byDungeon[dungeonPlayfield] = ship;
            // The team stands at the landing when the door appears (captures: taken in 8.8 and 17.6 s after it did).
            foreach (int member in ship.Roster)
                _stepInArmed[member] = 0;
            _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "City raid ship opened city={0} door={1} at ({2:0.#}, {3:0.#}, {4:0.#}) dungeon={5} level={6} floors={7} size={8} roster={9} lifetime={10:0}s",
                city.Identity.Instance, doorIdentity.Instance, at.xf, at.yf, at.zf, dungeonPlayfield, parameters.Quality,
                parameters.LayoutPlan?.FloorCount, parameters.LayoutPlan?.FloorSize, string.Join(",", roster), doorLifetime.TotalSeconds));
        }

        /// <summary>
        /// The player used a ship's door: a member of its raid group standing at it goes into the ship (built first when
        /// it is not live). True for every use of a ship's door, so nothing else handles it.
        /// </summary>
        public bool TryEnter(Player player, Identity target)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (target.Type != IdentityType.Door || !_byDoor.TryGetValue(target.Instance, out Ship? ship))
                return false;

            lock (player.PersistenceGate)
            {
                if (player.IsPersistenceQuarantined || player.IsDead || player.Session is not IZoneSession session
                    || player.Playfield is not PlayfieldInstance playfield || playfield is AcgDungeonPlayfield
                    || playfield.Identity.Instance != ship.CityPlayfield || !TryBeginRequest(player))
                    return true;
                float dx = player.Position.xf - ship.Entrance.LocalX, dz = player.Position.zf - ship.Entrance.LocalZ;
                if (dx * dx + dz * dz > EntryHorizontalRange * EntryHorizontalRange
                    || Math.Abs(player.Position.yf - ship.Entrance.LocalY) > EntryVerticalRange)
                    return true;
                if (!ship.IsOpen(DateTime.UtcNow.Ticks))
                {
                    SendText(player, "The alien ship has left.");
                    return true;
                }

                if (!ship.Roster.Contains(player.Identity.Instance))
                {
                    SendText(player, "Only the team that brought the ship down can board it.");
                    return true;
                }

                _stepInArmed.TryRemove(player.Identity.Instance, out _);
                Enter(player, session, playfield, target, ship);
                return true;
            }
        }

        void Enter(Player player, IZoneSession session, PlayfieldInstance playfield, Identity target, Ship ship)
        {
            PlayfieldManager playfields = _playfields.Value;
            int dungeonPlayfield = ship.Parameters.DungeonPlayfield;
            if (playfields.TryReuseQuestDungeon(dungeonPlayfield, ship.QuestId, out QuestDungeonPlayfield live))
            {
                session.TransferToPlayfield(live, live.ArrivalSpawn, live.Layout.SpawnHeading);
                return;
            }

            // World has not said where this ship runs: ask off the tick, then try the door again.
            ZoneEngine_New.Core.World.WorldLink? link = playfields.World;
            if (link != null && !link.HostsPlayfield(dungeonPlayfield))
            {
                _ = link.ResolveAsync(dungeonPlayfield).ContinueWith(resolve =>
                {
                    if (!resolve.IsCompletedSuccessfully || !resolve.Result.Accepted) return;
                    bool local = string.Equals(resolve.Result.Instance, link.Instance.Name, StringComparison.OrdinalIgnoreCase);
                    DungeonLayout? remote = null;
                    if (!local && !_layouts.TryGenerate(ship.Parameters, out remote)) return;
                    playfield.DispatchPlayerProjection(player, () =>
                    {
                        if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null) return;
                        if (local) Reenter(player, target);
                        else playfields.CrossInstance?.Start(player, dungeonPlayfield, remote!.Spawn, remote.SpawnHeading,
                            AORebirth.World.Contracts.V1.ArrivalKind.ArrivalDungeon);
                    });
                }, TaskScheduler.Default);
                return;
            }

            // Building costs several tick budgets: on the thread pool, then the door is tried again once the ship is live.
            Task<bool> build = _pendingBuilds.GetOrAdd(dungeonPlayfield,
                _ => new Lazy<Task<bool>>(() => Task.Run(() => BuildOffTick(ship)))).Value;
            build.ContinueWith(done =>
            {
                if (!done.IsCompletedSuccessfully || !done.Result) return;
                playfield.DispatchPlayerProjection(player, () =>
                {
                    if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null) return;
                    Reenter(player, target);
                });
            }, TaskScheduler.Default);
        }

        bool BuildOffTick(Ship ship)
        {
            int dungeonPlayfield = ship.Parameters.DungeonPlayfield;
            try
            {
                Create(ship, out _);
                return true;
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
            {
                return true;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture, "City raid ship build failed dungeon={0}", dungeonPlayfield));
                return false;
            }
            finally
            {
                _pendingBuilds.TryRemove(dungeonPlayfield, out _);
            }
        }

        /// <summary>The ship's dungeon, built from its frozen parameters when it is not live. Throws when it cannot be.</summary>
        QuestDungeonPlayfield Create(Ship ship, out DungeonLayout layout)
        {
            if (!_layouts.TryGenerate(ship.Parameters, out layout))
                throw new InvalidOperationException("The ship's layout could not be generated.");
            QuestDungeonPlayfield dungeon = _playfields.Value.GetOrCreateQuestDungeon(ship.Parameters.DungeonPlayfield, ship.QuestId, layout, ship.Entrance,
                quality: ship.Parameters.Quality, scriptTimePercent: TimePercent);
            KeepWhileOpen(ship, dungeon);
            return dungeon;
        }

        /// <summary>
        /// A ship is built once: while its door takes the raid group in, an empty ship stays loaded with its dead crew and
        /// opened chests. Released and built again it would have both back, every ten minutes until the door closed.
        /// </summary>
        static void KeepWhileOpen(Ship ship, QuestDungeonPlayfield dungeon)
            => dungeon.StaysLoadedWhileEmpty = () => ship.IsOpen(DateTime.UtcNow.Ticks);

        /// <summary>
        /// Every open ship's raid members on its city who walk within <see cref="StepInHorizontalRange"/> of the door go
        /// in, on the city's tick, as if they had used it: once seen outside that range, then inside it.
        /// </summary>
        void StepIn()
        {
            try
            {
                long now = DateTime.UtcNow.Ticks;
                PlayfieldManager playfields = _playfields.Value;

                foreach (Ship ship in _byDoor.Values)
                {
                    if (!ship.IsOpen(now) || Volatile.Read(ref ship.DoorRemoved) != 0
                        || !playfields.TryGet(ship.CityPlayfield, out PlayfieldInstance? city) || city == null)
                        continue;
                    city.Dispatch(() =>
                    {
                        foreach (int id in ship.Roster)
                        {
                            if (!playfields.FindPlayer(id, out Player player) || !ReferenceEquals(player.Playfield, city))
                                continue;
                            float dx = player.Position.xf - ship.Entrance.LocalX, dz = player.Position.zf - ship.Entrance.LocalZ;
                            if (dx * dx + dz * dz > StepInHorizontalRange * StepInHorizontalRange
                                || Math.Abs(player.Position.yf - ship.Entrance.LocalY) > EntryVerticalRange)
                            {
                                _stepInArmed[id] = 0;
                                continue;
                            }

                            if (!_stepInArmed.TryRemove(id, out _))
                                continue;
                            _lastRequest.TryRemove(id, out _);
                            TryEnter(player, ship.Door);
                        }
                    });
                }
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "City raid ship step-in failed; it runs again next interval");
            }
        }

        void Reenter(Player player, Identity target)
        {
            _lastRequest.TryRemove(player.Identity.Instance, out _);
            TryEnter(player, target);
        }

        /// <summary>
        /// Login inside a ship's dungeon id that is not live here (QuestDungeonService asks): the ship rebuilt from its
        /// seed while its door still stands, else in front of its door. A closed ship is never rebuilt (that would bring
        /// its boss back). Null when the id is not a ship's.
        /// </summary>
        (PlayfieldInstance Playfield, Vector3? Position, PlayfieldAdmission? Admission)? ResolveLogin(int storedPlayfield)
        {
            if (!_byDungeon.TryGetValue(storedPlayfield, out Ship? ship))
                return null;
            PlayfieldManager playfields = _playfields.Value;
            if (ship.IsOpen(DateTime.UtcNow.Ticks))
            {
                try
                {
                    QuestDungeonPlayfield created = Create(ship, out DungeonLayout layout);
                    return (created, created.ArrivalFor(layout.Spawn), null);
                }
                catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "City raid ship rebuild at login failed dungeon=" + storedPlayfield);
                }
            }

            Vector3 landing = AcgDungeonPlayfield.ExitLanding(ship.Entrance, out _);
            try
            {
                PlayfieldAdmission admission = playfields.AcquirePlayfield(ship.CityPlayfield);
                return (admission.Playfield, landing, admission);
            }
            catch (ZoneEngine_New.Core.World.PlayfieldHostedElsewhereException)
            {
                throw new ZoneEngine_New.Core.World.LoginRelocationException(ship.CityPlayfield, landing);
            }
        }

        /// <summary>The open ships, for GM listing: dungeon, city, door position, level, roster size, minutes left and whether it is live.</summary>
        public IReadOnlyList<string> Describe()
        {
            long now = DateTime.UtcNow.Ticks;
            var lines = new List<string>();
            foreach (Ship ship in _byDungeon.Values.OrderBy(s => s.ExpiresAtUtcTicks))
            {
                bool live = _playfields.Value.TryGetQuestDungeon(ship.Parameters.DungeonPlayfield, out _);
                lines.Add(string.Format(CultureInfo.InvariantCulture,
                    "dungeon {0} city {1} door at ({2:0}, {3:0}, {4:0}) level {5} floors {6} team {7} {8} {9}",
                    ship.Parameters.DungeonPlayfield, ship.CityPlayfield, ship.Entrance.LocalX, ship.Entrance.LocalY, ship.Entrance.LocalZ,
                    ship.Parameters.Quality, ship.Parameters.LayoutPlan?.FloorCount, ship.Roster.Count,
                    ship.IsOpen(now) ? ((ship.ExpiresAtUtcTicks - now) / TimeSpan.TicksPerMinute) + " min left"
                        : Volatile.Read(ref ship.Closed) != 0 ? "closed, door gone" : "door gone",
                    live ? "live" : "not built"));
            }
            return lines;
        }

        /// <summary>
        /// The ship whose dungeon is <paramref name="dungeonPlayfield"/> is over before its time (NPC script CloseRaidShip:
        /// its boss died): its door comes off the city at once and nobody boards any more, not even by a login rebuilding
        /// it. Players inside are left where they are and leave by its exits to its landing as before. False when the id
        /// is not an open ship's here.
        /// </summary>
        public bool Close(int dungeonPlayfield, string reason)
        {
            if (!_byDungeon.TryGetValue(dungeonPlayfield, out Ship? ship) || Interlocked.Exchange(ref ship.Closed, 1) != 0)
                return false;
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "City raid ship closed city={0} door={1} dungeon={2}: {3}",
                ship.CityPlayfield, ship.Door.Instance, dungeonPlayfield, reason));
            TakeDownDoor(ship, _playfields.Value);
            return true;
        }

        /// <summary>Takes the ship's door off its city, on the city's tick; once only.</summary>
        static void TakeDownDoor(Ship ship, PlayfieldManager playfields)
        {
            if (Interlocked.Exchange(ref ship.DoorRemoved, 1) == 0
                && playfields.TryGet(ship.CityPlayfield, out PlayfieldInstance? city) && city != null)
                city.Dispatch(() => RemoveDoor(city, ship.Door));
        }

        /// <summary>
        /// Takes down the doors of ships whose time is up, and forgets a ship once its time is up and its dungeon is not
        /// live (an occupied one keeps running until its last player leaves and the empty-dungeon sweep releases it). A
        /// closed ship is remembered until its time is up, so a login inside it still comes out at its landing.
        /// </summary>
        void Sweep()
        {
            try
            {
                long now = DateTime.UtcNow.Ticks;
                long cutoff = now - RequestCooldown.Ticks;
                foreach (KeyValuePair<int, long> request in _lastRequest.ToArray())
                    if (request.Value < cutoff)
                        _lastRequest.TryRemove(request.Key, out _);

                PlayfieldManager playfields = _playfields.Value;
                foreach (Ship ship in _byDungeon.Values.ToArray())
                {
                    if (ship.IsOpen(now))
                        continue;
                    TakeDownDoor(ship, playfields);
                    if (ship.ExpiresAtUtcTicks <= now && !playfields.TryGetQuestDungeon(ship.Parameters.DungeonPlayfield, out _))
                    {
                        _byDungeon.TryRemove(ship.Parameters.DungeonPlayfield, out _);
                        _byDoor.TryRemove(ship.Door.Instance, out _);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "City raid ship sweep failed; it runs again next interval");
            }
        }

        static void RemoveDoor(PlayfieldInstance city, Identity identity)
        {
            var registry = city.GetRequiredService<DynelRegistry>();
            if (!registry.TryGet(identity, out Dynel? door) || door is not Door)
                return;
            city.GetRequiredService<PlayfieldLocality>().UnregisterDynel(door);
            registry.Unregister(identity);
            door.Playfield = null;
        }

        bool TryBeginRequest(Player player)
        {
            long now = DateTime.UtcNow.Ticks;
            int id = player.Identity.Instance;
            if (_lastRequest.TryGetValue(id, out long last) && now - last < RequestCooldown.Ticks)
                return false;
            _lastRequest[id] = now;
            return true;
        }

        static void SendText(Player player, string text)
            => player.Session?.Send(new ChatTextMessage { Identity = player.Identity, Text = text });
    }
}
