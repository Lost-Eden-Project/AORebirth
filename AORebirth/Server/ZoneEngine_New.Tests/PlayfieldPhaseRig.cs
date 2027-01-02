namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Playfield.Phases;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Phases of a real playfield (1833: 200 m square, outdoors, monsters in its north half, Commander Jocasta with five hours
/// of respawn time among them), built by the real <see cref="PlayfieldManager"/> and running on their own heartbeats. Only
/// the network and persistence are doubles.
/// </summary>
internal sealed class PlayfieldPhaseRig : IDisposable
{
    internal const int Place = 1833;
    internal const string Boss = "THVI";

    /// <summary>Another playfield that may split, with wildlife scattered over its districts.</summary>
    internal const int Elsewhere = 950;

    /// <summary>Nothing spawns within sight of here.</summary>
    internal static readonly Vector3 Quiet = new(100, 20, 40);
    internal static readonly Vector3 NearBoss = new(101, 6, 197);

    readonly Dictionary<Player, PhaseSession> _sessions = new();
    readonly ItemBuilder _items;
    readonly List<Exception> _errors = new();

    internal PlayfieldManager Manager { get; }
    internal PhaseService Phases => Manager.Phases!;
    internal RecordingCharacters Saved { get; }
    internal ItemBuilder Items => _items;
    internal List<string> Log { get; } = new();

    /// <param name="spawns">Changes the playfield's spawn points before it is built.</param>
    internal PlayfieldPhaseRig(PlayfieldSplitRule? rule, Action<PlayfieldSpawnsData>? spawns = null)
        : this(spawns, new PlayfieldRuleCatalog(rule == null
            ? new Dictionary<int, PlayfieldRule>()
            : new Dictionary<int, PlayfieldRule> { [Place] = new() { Split = rule }, [Elsewhere] = new() { Split = rule } }))
    {
    }

    /// <summary>With the rules the server runs with (PlayfieldRules.json), on a playfield they split.</summary>
    internal static PlayfieldPhaseRig Listed(int place) => new(null, new PlayfieldRuleCatalog(GameDataPaths.ResolveRuntimeRoot()), place);

    /// <summary>The level of whoever enters.</summary>
    internal int Level { get; set; } = 220;

    /// <summary>Where one comes in to <paramref name="place"/> from the next playfield.</summary>
    internal static Vector3 Entrance(int place)
    {
        var ways = ZoneEngine_New.Core.WorldSimulation.DestinationsCatalog.Instance;
        ways.ConfigureRoot(GameDataPaths.ResolveRuntimeRoot());
        for (int line = 0; line < 256; line++)
            if (ways.TryGetDestination(place, (byte)line, out ZoneEngine_New.Core.WorldSimulation.PlayfieldDestination? way) && way != null)
                return new Vector3((way.StartX + way.EndX) / 2, Math.Max(way.StartY, way.EndY) + 1, (way.StartZ + way.EndZ) / 2);
        throw new AssertFailedException("no way in to " + place);
    }

    /// <summary>The playfield <see cref="Phase"/>, <see cref="Arrive"/> and <see cref="Loaded"/> are about.</summary>
    readonly int _place;

    PlayfieldPhaseRig(Action<PlayfieldSpawnsData>? spawns, PlayfieldRuleCatalog rules, int place = Place)
    {
        _place = place;
        var logger = new Logger(this);
        var data = new GameDataStore(logger);
        if (!File.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRelativeDirectory(place), "Navmesh.dat")))
            Assert.Inconclusive("The runtime GameData at " + data.RootPath + " lacks playfield " + place + ".");
        // The store keeps what it has read, so this is what every phase is built from.
        spawns?.Invoke(data.GetPlayfieldSpawns(place));
        var templates = new ItemTemplateCatalog(data, logger);
        var ids = new InstanceIds();
        _items = new ItemBuilder(templates, ids, logger);
        PlayfieldManager? manager = null;
        var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
        var persistence = new Persistence();
        var flush = new InventoryFlushService(lazy, persistence, logger);
        var actions = new InventoryActionService(persistence, flush, ids, logger);
        var minter = new HashItemMinter(data, templates, _items);
        var teams = new TeamService(dispatchOnOwner: (player, action) => player.Playfield?.DispatchPlayerProjection(player, action));
        Saved = new RecordingCharacters();
        manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(_items, data), data, _items, minter,
            new EmptyInventory(), ids, new InventoryMoveService(logger, flush, actions), flush,
            new TradeService(logger, data, templates, minter, ids, flush, persistence),
            new CharacterSnapshotService(Recorder.Create<ICharacterRepository>(Saved), Recorder.Create<IStatRepository>(null), logger),
            new PlayfieldMetricsRegistry(), teams, templates, gameplay: new GameplaySettings(), playfieldRules: rules);
        Manager = manager;
        // The tests say when a second has passed.
        Phases.Dispose();
    }

    /// <summary>The playfield itself (1) or a further phase, loaded.</summary>
    internal Playfield Phase(int number)
    {
        Assert.IsTrue(PhaseIds.TryCreate(_place, number, out int id));
        return Manager.GetOrCreate(id);
    }

    /// <summary>Unloads <paramref name="playfield"/> as the sweep of empty playfields does, so its id can be built again.</summary>
    internal void Unload(Playfield playfield)
    {
        playfield.Dispose();
        var loaded = (System.Collections.IDictionary)typeof(PlayfieldManager)
            .GetField("_playfields", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Manager)!;
        object sync = typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Manager)!;
        lock (sync)
            loaded.Remove(playfield.Identity.Instance);
        playfield.CompleteIdleRetirement();
    }

    /// <summary>A player in play on <paramref name="playfield"/>, free to be moved.</summary>
    internal Player Enter(int id, Playfield playfield, Vector3? at = null)
    {
        var session = new PhaseSession();
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(this), _items)
        {
            FirstName = "Phase" + id,
            Name = "Phase" + id
        };
        player.LastName = "Tester";
        player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
        foreach (CharacterStat stat in CharacterHydrationValidator.RequiredSpawnStats)
            player.Stats.Set(stat, 100, StatDetail.Base);
        player.Stats.Set(CharacterStat.Flags, 0, StatDetail.Base);
        player.Stats.Set(CharacterStat.VisualFlags, 0, StatDetail.Base);
        player.Stats.Set(CharacterStat.Expansion, 0, StatDetail.Base);
        player.Stats.Set(CharacterStat.Breed, 1, StatDetail.Base);
        player.Stats.Set(CharacterStat.Sex, 1, StatDetail.Base);
        player.Stats.Set(CharacterStat.Race, 1, StatDetail.Base);
        player.Stats.Set(CharacterStat.Profession, 1, StatDetail.Base);
        player.Stats.Set(CharacterStat.Side, 1, StatDetail.Base);
        player.Stats.Set(CharacterStat.TitleLevel, 7, StatDetail.Base);
        player.Stats.Set(CharacterStat.HeadMesh, 40683, StatDetail.Base);
        player.Stats.Set(CharacterStat.Level, Level, StatDetail.Base);
        player.Stats.Set(CharacterStat.BodyDevelopment, 3000, StatDetail.Base);
        player.Rebase();
        player.Stats.Set(CharacterStat.MaxHealth, 1_000_000);
        player.Stats.Set(CharacterStat.Health, 1_000_000);
        player.Session = session;
        session.BindPlayer(player);
        session.State = SessionState.Loading;
        Manager.RegisterPlayer(player);
        _sessions[player] = session;
        OnTick(playfield, () =>
        {
            SpawnService spawn = playfield.GetRequiredService<SpawnService>();
            spawn.ArriveFromTransfer(player, playfield.SnapFeetToFloor(at ?? Quiet));
            spawn.CompletePendingReconnect(session, new PendingReconnectInboundItem { Session = session, CharacterId = id });
            session.State = SessionState.InPlay;
            player.MarkClientInPlay(DateTime.UtcNow);
            for (int i = 0; i < 60 && player.Motor.IsFalling; i++)
                player.Motor.Tick(0.05);
        });
        LongFree(player);
        return player;
    }

    /// <summary>A player who comes to the playfield from outside, to whichever phase the server picks.</summary>
    internal Player Arrive(int id, Vector3? at = null)
    {
        using PlayfieldAdmission admission = Manager.AcquirePlayfield(_place, id);
        return Enter(id, admission.Playfield, at);
    }

    internal void Leave(Player player)
    {
        Playfield playfield = player.Playfield!;
        OnTick(playfield, () => playfield.GetRequiredService<SpawnService>().LogoutPlayer(player));
    }

    /// <summary>How many of the phase's players the server counts there.</summary>
    internal int In(Playfield playfield) => Manager.SnapshotPlayers().Count(player => ReferenceEquals(player.Playfield, playfield));

    internal Playfield? Loaded(int number)
        => PhaseIds.TryCreate(_place, number, out int id) && Manager.TryGet(id, out Playfield? playfield) ? playfield : null;

    /// <summary>Cells nobody is near go to sleep after this long there, instead of three minutes.</summary>
    internal static void SleepAfter(Playfield playfield, int seconds)
    {
        static object Get(object of, string field) => of.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(of)!;
        object policy = Get(Get(playfield.GetRequiredService<PlayfieldLocality>(), "_heatScheduler"), "_policy");
        policy.GetType().GetField("<CellSleepTimeSeconds>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(policy, seconds);
    }

    /// <summary>As if nothing had kept the player busy for a while.</summary>
    internal static void LongFree(params Player[] players)
    {
        foreach (Player player in players)
            player.Phase.FreeSinceUtc = DateTime.UtcNow.AddMinutes(-1);
    }

    internal PhaseSession SessionOf(Player player) => _sessions[player];

    internal void Team(Player leader, params Player[] members)
    {
        foreach (Player member in members)
        {
            Manager.Teams.TryHandle(leader, new CharacterActionMessage
            {
                Identity = leader.Identity, Action = CharacterActionType.TeamRequestInvite, Target = member.Identity
            });
            Manager.Teams.TryHandle(member, new CharacterActionMessage
            {
                Identity = member.Identity, Action = CharacterActionType.TeamRequestReply, Target = leader.Identity, Parameter2 = 1
            });
            Assert.IsTrue(Manager.Teams.AreTeammates(leader, member), member.Name + " joined the team");
        }
    }

    /// <summary>What keeps the players in their phase, or null once the move has begun.</summary>
    internal string? Begin(Playfield to, params Player[] players)
    {
        Playfield from = players[0].Playfield!;
        string? why = null;
        OnTick(from, () => why = PhaseMove.TryBegin(from, to, players, DateTime.UtcNow, new Logger(this)));
        return why;
    }

    /// <summary>Moves the players, and returns once they have arrived.</summary>
    internal void Move(Playfield to, params Player[] players)
    {
        LongFree(players);
        Assert.IsNull(Begin(to, players), "the move begins");
        Until(() => players.All(player => IsIn(player, to)), "everyone arrived in " + to.Identity.Instance);
    }

    internal bool IsIn(Player player, Playfield playfield)
    {
        bool registered = false;
        OnTick(playfield, () => registered = !player.IsPhasing && ReferenceEquals(player.Playfield, playfield)
            && playfield.GetRequiredService<DynelRegistry>().TryGet(player.Identity, out Dynel? dynel) && ReferenceEquals(dynel, player));
        return registered;
    }

    internal static void OnTick(Playfield playfield, Action work)
    {
        lock ((Lock)typeof(Playfield).GetField("_tickSync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(playfield)!)
            work();
    }

    internal static T OnTick<T>(Playfield playfield, Func<T> work)
    {
        T result = default!;
        OnTick(playfield, () => { result = work(); });
        return result;
    }

    internal void Until(Func<bool> done, string what, double seconds = 15)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            NoErrors();
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Not within " + seconds + " s: " + what + "\n" + string.Join("\n", Log.ToArray().TakeLast(12)));
            Thread.Sleep(15);
        }
        NoErrors();
    }

    /// <summary>Lets real seconds pass, with the service looking after everyone once a second.</summary>
    internal void Seconds(int seconds, Func<bool>? until = null)
    {
        for (int i = 0; i < seconds * 4 && until?.Invoke() != true; i++)
        {
            if (i % 4 == 0)
                Phases.Tick(DateTime.UtcNow);
            Thread.Sleep(250);
        }
        NoErrors();
    }

    internal void NoErrors()
    {
        lock (_errors)
            if (_errors.Count > 0)
                throw new AssertFailedException(_errors[0].Message, _errors[0]);
    }

    public void Dispose()
    {
        Manager.Dispose();
        NoErrors();
    }

    internal sealed class PhaseSession : IZoneSession
    {
        readonly List<MessageBody> _sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        /// <summary>Takes a move to another playfield that the test expects. Without it a loading screen is a failure.</summary>
        internal Action<Playfield, Vector3>? Moved { get; set; }
        public bool TransferToPlayfield(Playfield destination, Vector3 landing)
        {
            if (Moved == null)
                throw new AssertFailedException("a loading screen");
            Moved(destination, landing);
            return true;
        }
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading)
            => TransferToPlayfield(destination, landing);
        public void Send(byte[] packet) { }
        public void Send(MessageBody body)
        {
            lock (_sent)
                _sent.Add(body);
        }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;

        internal List<MessageBody> Sent
        {
            get
            {
                lock (_sent)
                    return [.. _sent];
            }
        }

        internal void Clear()
        {
            lock (_sent)
                _sent.Clear();
        }

        /// <summary>The client was told that this is gone, and not that it came back since.</summary>
        internal bool LostSightOf(Dynel dynel) => LastOf(dynel) is DespawnMessage;

        /// <summary>The client was shown this, and not that it went since.</summary>
        internal bool WasShown(Dynel dynel) => LastOf(dynel) is not null and not DespawnMessage;

        internal bool HeardOf(Dynel dynel) => LastOf(dynel) != null;

        MessageBody? LastOf(Dynel dynel)
            => Sent.FindLast(body => body is N3Message message && message.Identity == dynel.Identity
                && body is DespawnMessage or SimpleCharFullUpdateMessage or CorpseFullUpdateMessage);
    }

    /// <summary>Where characters were stored, in order.</summary>
    internal sealed class RecordingCharacters
    {
        internal List<CharacterRecord> Locations { get; } = new();

        internal CharacterRecord? LastOf(int characterId)
        {
            lock (Locations)
                return Locations.FindLast(row => row.Id == characterId);
        }
    }

    /// <summary>A repository that holds nothing and remembers the locations it is given.</summary>
    public class Recorder : DispatchProxy
    {
        RecordingCharacters? _characters;

        internal static T Create<T>(RecordingCharacters? characters) where T : class
        {
            T proxy = Create<T, Recorder>();
            ((Recorder)(object)proxy)._characters = characters;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (_characters != null)
                foreach (object? arg in args ?? [])
                    if (arg is CharacterRecord record)
                        lock (_characters.Locations)
                            _characters.Locations.Add(record);
            Type type = method!.ReturnType;
            if (type == typeof(void))
                return null;
            if (type.IsGenericType && type.GetGenericArguments() is [Type item] && type.IsAssignableFrom(typeof(List<>).MakeGenericType(item)))
                return Activator.CreateInstance(typeof(List<>).MakeGenericType(item));
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    sealed class Logger(PlayfieldPhaseRig rig) : IZoneLogger
    {
        void Write(string message)
        {
            lock (rig.Log)
                rig.Log.Add(message);
        }

        public void Debug(string message) { }
        public void Info(string message) => Write(message);
        public void Warn(string message) => Write(message);
        public void Error(string message) => Error(new InvalidOperationException(message), message);
        public void Error(Exception exception, string message)
        {
            lock (rig._errors)
                rig._errors.Add(new InvalidOperationException(message + " " + exception, exception));
        }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
        public void Persist(TradePersistenceBatch batch) { }
    }

    sealed class EmptyInventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) { }
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 700000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
