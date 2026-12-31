namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Database.Domain.Quests;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;
using AORebirth.World.Collision;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1351, the Dust Brigade computer terminals (Eastern Foul Plains): a Target step completed only if the server saw a
/// clear line to the terminal at the moment it was selected, and the client reports a selection once. Selected from behind
/// a wall, the terminal did nothing however close the player then came. The step now completes once the still selected
/// terminal comes into sight. Driven through the LookAt handler and the player's own tick against the runtime GameData
/// (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuestTerminalSightTests
{
    const string TerminalStep = "MIYB";
    const string TerminalHash = "OIRX";
    const int CharacterId = 4872101;
    const int PlayfieldId = 620;
    const float Wall = 20f;
    static readonly Vector3 BehindTheWall = new(16, 0, 20);
    static readonly Vector3 InTheOpen = new(26, 0, 20);
    static readonly Vector3 TerminalAt = new(30, 0, 20);

    [TestMethod]
    public void ATerminalSelectedFromBehindAWallCompletesOnceThePlayerWalksUpToIt()
    {
        using var rig = new Rig();
        NpcCharacter terminal = rig.PlaceTerminal();
        rig.Give(rig.Player, TerminalStep);

        rig.Player.Position = BehindTheWall;
        Assert.IsFalse(rig.Player.HasLineOfSightTo(terminal), "fixture: the wall hides it");
        rig.LookAt(rig.Player, terminal);
        rig.Wait(5);
        rig.Settle();
        Assert.IsTrue(rig.Quest(rig.Player, TerminalStep).IsActive, "not through the wall");

        rig.Player.Position = InTheOpen;
        rig.Wait(2);
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, TerminalStep).State);
        rig.Wait(5);
        rig.Settle();
        Assert.AreEqual(1, rig.Completions, "one completion");
    }

    [TestMethod]
    public void ATerminalInSightCompletesAtOnce()
    {
        using var rig = new Rig();
        NpcCharacter terminal = rig.PlaceTerminal();
        rig.Give(rig.Player, TerminalStep);
        rig.Player.Position = InTheOpen;

        rig.LookAt(rig.Player, terminal);
        rig.Settle();

        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, TerminalStep).State);
        rig.Wait(5);
        rig.Settle();
        Assert.AreEqual(1, rig.Completions);
    }

    /// <summary>EXPLOIT guard: only the terminal still selected counts, not one selected some time ago.</summary>
    [TestMethod]
    public void ATerminalNoLongerSelectedCompletesNothing()
    {
        using var rig = new Rig();
        NpcCharacter terminal = rig.PlaceTerminal();
        rig.Give(rig.Player, TerminalStep);
        rig.Player.Position = BehindTheWall;
        rig.LookAt(rig.Player, terminal);

        rig.OnTick(() => rig.Player.SetTarget(Identity.None));
        rig.Player.Position = InTheOpen;
        rig.Wait(5);
        rig.Settle();

        Assert.IsTrue(rig.Quest(rig.Player, TerminalStep).IsActive);
        Assert.AreEqual(0, rig.Completions);
    }

    /// <summary>The terminal goes, or the player zones: the wait is over and nothing completes.</summary>
    [TestMethod]
    [DataRow(true, DisplayName = "the terminal despawns")]
    [DataRow(false, DisplayName = "the client loses sight of it")]
    public void ATerminalThatIsGoneEndsTheWait(bool despawned)
    {
        using var rig = new Rig();
        NpcCharacter terminal = rig.PlaceTerminal();
        rig.Give(rig.Player, TerminalStep);
        rig.Player.Position = BehindTheWall;
        rig.LookAt(rig.Player, terminal);
        Assert.IsNotNull(rig.Player.AwaitedSight);

        rig.Remove(terminal);
        if (despawned)
            terminal.Playfield = null;
        rig.Player.Position = InTheOpen;
        rig.Wait(3);
        rig.Settle();

        Assert.IsNull(rig.Player.AwaitedSight);
        Assert.IsTrue(rig.Quest(rig.Player, TerminalStep).IsActive);
        Assert.AreEqual(0, rig.Completions);
    }

    /// <summary>What it costs: nothing without such a step, and with one a ray a second however often the zone ticks.</summary>
    [TestMethod]
    public void OnlyAPlayerWaitingForATerminalIsCheckedAndOnlyOnceASecond()
    {
        using var rig = new Rig();
        NpcCharacter terminal = rig.PlaceTerminal();
        rig.Player.Position = BehindTheWall;
        rig.LookAt(rig.Player, terminal);
        Assert.IsNull(rig.Player.AwaitedSight, "no step wants this terminal");

        rig.Give(rig.Player, TerminalStep);
        rig.LookAt(rig.Player, terminal);
        Assert.AreSame(terminal, rig.Player.AwaitedSight);

        int checks = 0;
        DateTime due = rig.Player.NextSightCheckUtc;
        for (int tick = 0; tick < 200; tick++)
        {
            rig.Advance(TimeSpan.FromMilliseconds(50));
            if (rig.Player.NextSightCheckUtc != due)
                checks++;
            due = rig.Player.NextSightCheckUtc;
        }

        Assert.IsTrue(checks is >= 9 and <= 10, "200 ticks in 10 s looked " + checks + " times");
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        internal int Completions;
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly LookAtMessageHandler _handler = new();
        DateTime _now = DateTime.UtcNow;
        PlayfieldWorldSimulation _sight = null!;

        internal Rig()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGet(TerminalStep, out QuestTemplate step) || step.Action != QuestTemplate.TargetNpcAction
                || step.Objective.Npc != TerminalHash)
            {
                Assert.Inconclusive("The runtime GameData at " + root + " has no Target step " + TerminalStep + " on " + TerminalHash + ".");
                return;
            }

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, null);

            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            Quests = new QuestService(catalog, new Store(), _items, _flush, Log, () => _now, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>(), Fake<IStatRepository>(), Log));
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton(Quests).AddSingleton(new WorldSimulationAccess
                {
                    Instance = _sight = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = Scene() }, null,
                        DestinationsCatalog.Instance, data, Log)
                }).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            Player = AddPlayer(CharacterId);
            Log.Reset();
        }

        internal Player AddPlayer(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = "Seeker" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 180);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            player.Playfield = _world;
            player.Position = InTheOpen;
            _registry.Register(player);
            _players[id] = player;
            _sessions[player] = session;
            OnTick(() =>
            {
                _locality.RegisterDynel(player);
                _locality.ActivatePlayerVisibility(player);
            });
            return player;
        }

        /// <summary>The Secondary Computer Terminal, shown to every player here.</summary>
        internal NpcCharacter PlaceTerminal()
        {
            var terminal = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 990001 }, _items)
            {
                SpawnHash = TerminalHash, Name = "Secondary Computer Terminal", Playfield = _world, Position = TerminalAt
            };
            terminal.Stats.Set(CharacterStat.MaxHealth, 100);
            terminal.Stats.Set(CharacterStat.Health, 100);
            OnTick(() =>
            {
                _registry.Register(terminal);
                _locality.RegisterDynel(terminal);
                foreach (Player player in _players.Values)
                {
                    _locality.ActivatePlayerVisibility(player);
                    Assert.IsTrue(_locality.IsVisibleTo(terminal, player), "fixture: the client was sent the terminal");
                }
            });
            return terminal;
        }

        internal void Remove(NpcCharacter terminal) => OnTick(() =>
        {
            _locality.UnregisterDynel(terminal);
            _registry.Unregister(terminal.Identity);
        });

        /// <summary>A 40 x 40 floor with a wall across it at x 20.</summary>
        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<System.Numerics.Vector3>();
            var triangles = new List<CollisionTriangle>();
            Quad(new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
            Quad(new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
            Quad(new(Wall, 0, 0), new(Wall, 5, 0), new(Wall, 5, 40), new(Wall, 0, 40));
            return new PlayfieldCollisionSet(PlayfieldId,
                [new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "wall")], terrain: null);

            void Quad(System.Numerics.Vector3 a, System.Numerics.Vector3 b, System.Numerics.Vector3 c, System.Numerics.Vector3 d)
            {
                int start = vertices.Count;
                vertices.AddRange([a, b, c, d]);
                triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
                triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
            }
        }

        /// <summary>The zone goes on for <paramref name="seconds"/>, ten ticks a second.</summary>
        internal void Wait(int seconds)
        {
            for (int tick = 0; tick < seconds * 10; tick++)
                Advance(TimeSpan.FromMilliseconds(100));
        }

        internal void Advance(TimeSpan step)
        {
            _now += step;
            OnTick(() => Player.Tick(step.TotalSeconds));
        }

        internal void Give(Player player, string hash)
            => OnTick(() => Assert.IsTrue(Quests.TryAssignTemplate(player, hash, out string given), given));

        /// <summary>The client's LookAt on <paramref name="npc"/>, on the playfield's tick as the handler runs.</summary>
        internal void LookAt(Player player, NpcCharacter npc) => OnTick(() => Look(player, npc));

        void Look(Player player, NpcCharacter npc)
            => _handler.Handle(new LookAtMessage { Identity = player.Identity, Target = npc.Identity, Unknown1 = 1 }, _sessions[player]);

        internal PlayerQuest Quest(Player player, string hash)
            => Quests.GetLog(player).Quests.Values.Single(quest => quest.QuestId == hash);

        /// <summary>Lets every queued quest transaction run, then its result apply on the playfield's tick.</summary>
        internal void Settle()
        {
            foreach (Player player in _players.Values)
                _flush.HardFlush(player);
            OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));
        }

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        /// <summary>Runs every transaction against a store that holds each player's quests as the tick shows them.</summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored(int characterId, string questId)
            {
                PlayerQuest quest = Quests.GetLog(_players[characterId]).Quests.Values.Single(held => held.QuestId == questId);
                return new CharacterQuestCompletionSnapshotData
                {
                    CharacterId = characterId, QuestId = questId, Source = (int)quest.Source,
                    AssignedAtUtcTicks = quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = quest.AcgBuildingGeneratorJson!
                };
            }

            ICompletionTransaction Transaction(int characterId) => Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => characterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored(characterId, (string)args![0]!),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => new CharacterQuestCompletionResult
                {
                    Status = CharacterQuestCompletionStatus.Earned, Quest = Stored(characterId, ((CharacterQuestEarnRequest)args![0]!).QuestId)
                },
                nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest) => Complete(),
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            CharacterQuestCompletionResult Complete()
            {
                Interlocked.Increment(ref Completions);
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Applied };
            }
            return Fake<IMissionDao>((method, args) =>
            {
                if (method.Name != nameof(IMissionDao.Execute))
                    throw new AssertFailedException("Unexpected mission DAO call " + method.Name);
                try
                {
                    return ((Delegate)args![^1]!).DynamicInvoke(Transaction((int)args[0]!));
                }
                catch (TargetInvocationException failure) when (failure.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
                    throw;
                }
            });
        }

        public void Dispose()
        {
            _flush.Dispose();
            _sight.Dispose();
            _services.Dispose();
        }
    }

    sealed class Store : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No dungeon here.");
        public IList<CharacterQuestRow> Load(int characterId) => [];
        public IList<GeneratedQuestRow> LoadGeneratedFor(int characterId) => [];
        public GeneratedQuestRow? LoadGenerated(string questId) => null;
        public void Save(CharacterQuestRow row) { }
        public void SaveGenerated(GeneratedQuestRow row) { }
        public bool TryAcceptOfferQuest(int ownerId, int offerType, int offerInstance, GeneratedQuestRow quest,
            CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, long nowUtcTicks) => throw new AssertFailedException("No terminal offer here.");
        public string? TryAddDuplicateKey(int sourceKeyInstanceId, QuestDungeonKeyItemRow copy, int maxKeys, long nowUtcTicks) => null;
        public IDictionary<int, string> LoadKeyQuests(IReadOnlyCollection<int> keyInstanceIds) => new Dictionary<int, string>();
        public IList<RetiredDungeonKey> EndQuestKeys(string questId) => [];
        public IList<int> RetireUnlinkedKeys(IReadOnlyCollection<int> keyInstanceIds, int keyLowId) => [];
        public int RetireDeadKeysForCharacter(int characterId, int keyLowId, IReadOnlyCollection<int> ownedContainerTypes, int bagContainerType) => 0;
        public IList<string> LoadExpiredQuestsWithKeys(long nowUtcTicks, int limit) => [];
        public int PurgeEndedGeneratedQuests(long cutoffUtcTicks, int limit) => 0;
        public void CloseCharacterQuests(string questId, int state, long nowUtcTicks) { }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset()
        {
            lock (_sync)
                _problems = string.Empty;
        }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Accepts every write: these tests are about what the tick decides, not what is stored.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
        public void Persist(TradePersistenceBatch batch) { }
    }

    sealed class Items : IItemBuilder
    {
        int _next = 700000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality, Name = "Ancient Control Panel" };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    /// <summary>The transaction the quest completion code casts the mission DAO's transaction to.</summary>
    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>, or fails the test when there is none.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target)!;

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
