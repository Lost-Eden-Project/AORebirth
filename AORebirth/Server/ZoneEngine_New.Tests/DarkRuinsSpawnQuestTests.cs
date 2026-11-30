namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Database.Domain.Quests;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;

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
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Dark Ruins Solo (4335), team request 50. Live (LiveCapture 2026-11-28) gave three of Jobe Investigator George's steps
/// from an item's OnUse SpawnQuest: the Sacrificed Corpses (281455, [622I, 6, 0]) gave JVZU with Gunda's ID Card and
/// Hilda's Diary, the Bookshelf (281456, [GIP5, 6, 0]) gave DRHQ with the Holy Book, and a Use on the Spirit Energy
/// Bottle lying at SREY (281352) put the bottle in the inventory. Our server ran no SpawnQuest and used the bottle in
/// place, so none of it happened. The templates are items.dat's own (AO_REBIRTH_GAMEDATA_PATH); the steps come from a
/// Quests.json override naming each step's SpawnQuest hash, as the content carries it.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class DarkRuinsSpawnQuestTests
{
    const int Corpses = 281455;
    const int Bookshelf = 281456;
    const int SpiritEnergyBottle = 281352;
    const int GundasIdCard = 281349;
    const int HildasDiary = 281358;
    const int HolyBook = 281356;

    static string? _overrideRoot;
    static string? _previousOverride;
    static Dictionary<int, ItemTemplate>? _dat;

    [ClassInitialize]
    public static void WriteTheSteps(TestContext context)
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        string itemsDat = Path.Combine(root, "items.dat");
        if (!File.Exists(itemsDat))
            Assert.Inconclusive("The runtime GameData at " + root + " has no items.dat; set AO_REBIRTH_GAMEDATA_PATH.");

        var wanted = new HashSet<int> { Corpses, Bookshelf, SpiritEnergyBottle, GundasIdCard, HildasDiary, HolyBook };
        _dat = ItemsDatReader.Read(itemsDat).Where(entry => wanted.Contains(entry.ID))
            .ToDictionary(entry => entry.ID, entry => DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty));

        // George's three steps, each named by the SpawnQuest hash that gives it (JVZU as live's QAS gave it; DRHQ and
        // DRSQ as the Dark Ruins quest set adds them).
        _overrideRoot = Path.Combine(Path.GetTempPath(), "aorebirth-dark-ruins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_overrideRoot);
        File.WriteAllText(Path.Combine(_overrideRoot, "Quests.json"), new JsonArray(
            Step("JVZU", "622I", 103761, "Tell Jobe Investigator George about what happened to Hilda and Gunda", "GUID"),
            Step("DRHQ", "GIP5", 600003, "Give the Cult's Holy book to Jobe Investigator George", "ENNT"),
            Step("DRSQ", "KDEK", 600004, "Talk to Hilda's Spirit or Gunda's Spirit", null)).ToJsonString());
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrideRoot);
    }

    [ClassCleanup]
    public static void RemoveTheSteps()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        if (_overrideRoot != null && Directory.Exists(_overrideRoot))
            Directory.Delete(_overrideRoot, recursive: true);
    }

    static JsonObject Step(string hash, string spawnQuest, int qas, string name, string? specItem) => new()
    {
        ["Hash"] = hash, ["SpawnQuest"] = spawnQuest, ["QasInstance"] = qas, ["Name"] = name, ["Scope"] = "Solo",
        ["Action"] = specItem == null ? "TargetNpc" : "FindItem2", ["Summary"] = name, ["Flags"] = "None",
        ["Objective"] = new JsonObject { ["Npc"] = "JOIN", ["SpecItem"] = specItem }
    };

    [TestMethod]
    public void TheSacrificedCorpsesGiveGeorgesStepWithTheCardAndTheDiaryOnce()
    {
        using var rig = new Rig();
        StaticDynel corpses = rig.PlaceStatic(Corpses, 1501874480);

        rig.Use(rig.Player, corpses);
        Assert.IsTrue(rig.Quest(rig.Player, "JVZU").IsActive, "622I gives JVZU");
        Assert.IsTrue(rig.Holds(rig.Player, GundasIdCard) && rig.Holds(rig.Player, HildasDiary), "the card and the diary come with it");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        DateTime assigned = rig.Quest(rig.Player, "JVZU").AssignedAtUtc;

        // The second corpse, or the same one again, gives the step no second time.
        StaticDynel second = rig.PlaceStatic(Corpses, 1501874481);
        rig.Use(rig.Player, second);
        rig.Use(rig.Player, corpses);
        Assert.AreEqual(1, rig.Journal(rig.Player).Count(quest => quest.QuestId == "JVZU"));
        Assert.AreEqual(assigned, rig.Quest(rig.Player, "JVZU").AssignedAtUtc, "the step held is not started over");
        Assert.AreEqual(1, rig.Count(rig.Player, GundasIdCard), "the card is Unique: one only");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void AStepAlreadyHandedInIsNeverGivenAgainSoItsRewardCannotRepeat()
    {
        using var rig = new Rig();
        StaticDynel corpses = rig.PlaceStatic(Corpses, 1501874480);
        rig.Use(rig.Player, corpses);
        PlayerQuest step = rig.Quest(rig.Player, "JVZU");
        rig.OnTick(() => step.State = QuestState.Completed);

        rig.Use(rig.Player, corpses);
        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, "JVZU").State, "a done step stays done");
        Assert.AreEqual(1, rig.Journal(rig.Player).Count(quest => quest.QuestId == "JVZU"));

        // Deleting the step from the journal (Abandoned) lets the corpses give it again, as nothing was paid for it.
        rig.OnTick(() => step.State = QuestState.Abandoned);
        rig.Use(rig.Player, corpses);
        Assert.IsTrue(rig.Quest(rig.Player, "JVZU").IsActive);
    }

    [TestMethod]
    public void TheBookshelfGivesTheHolyBookStepToEachPlayerWhoUsesIt()
    {
        using var rig = new Rig();
        StaticDynel bookshelf = rig.PlaceStatic(Bookshelf, 1501874492);
        Player other = rig.AddPlayer(4650002);

        rig.Use(rig.Player, bookshelf);
        Assert.IsTrue(rig.Quest(rig.Player, "DRHQ").IsActive, "GIP5 gives DRHQ");
        Assert.IsTrue(rig.Holds(rig.Player, HolyBook));
        Assert.IsFalse(rig.Journal(other).Any(), "one player's use gives nothing to another");

        rig.Use(other, bookshelf);
        Assert.IsTrue(rig.Quest(other, "DRHQ").IsActive, "the bookshelf stays for the next player");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    public void UsingTheSpiritEnergyBottleOnTheGroundPutsItInTheInventoryOnce()
    {
        using var rig = new Rig();
        WorldItem bottle = rig.PlaceWorldItem(SpiritEnergyBottle, 1501874501);
        Player other = rig.AddPlayer(4650002);

        // Two Uses on one tick, by two players: one bottle, to the first.
        rig.OnTick(() =>
        {
            rig.Send(rig.Player, bottle);
            rig.Send(other, bottle);
        });
        rig.Settle();

        Assert.AreEqual(1, rig.Count(rig.Player, SpiritEnergyBottle), "the bottle goes to the inventory");
        Assert.AreEqual(0, rig.Count(other, SpiritEnergyBottle), "a bottle is taken once");
        Assert.IsFalse(rig.IsInWorld(bottle), "and leaves the world");
        Assert.IsTrue(rig.Sent(rig.Player).OfType<AddTemplateMessage>().Any(add => add.LowId == SpiritEnergyBottle));
        Assert.IsFalse(rig.Journal(rig.Player).Any(), "its OnUse, for the carried bottle, did not run");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void ASpawnQuestHashTwoStepsClaimGivesTheFirstAndIsReported()
    {
        string root = Path.Combine(Path.GetTempPath(), "aorebirth-spawnquest-dupe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string? previous = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        try
        {
            File.WriteAllText(Path.Combine(root, "Quests.json"), new JsonArray(
                Step("AAAA", "622I", 1, "First", null), Step("BBBB", "622I", 2, "Second", null)).ToJsonString());
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, root);
            var log = new Logger();
            var catalog = new QuestCatalog(new GameDataStore(log, null, GameDataPaths.ResolveRuntimeRoot()), log);

            Assert.IsTrue(catalog.TryGetBySpawnQuest("622I", out QuestTemplate first));
            Assert.AreEqual("AAAA", first.Hash);
            Assert.IsTrue(log.Problems.Contains("Quest BBBB SpawnQuest 622I is already AAAA's", StringComparison.Ordinal), log.Problems);
            Assert.IsFalse(catalog.TryGetBySpawnQuest("KDEK", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, previous);
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- The client's GenericCmd Use on a world object, through the real handler, item functions and quest service.

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly GenericCmdMessageHandler _handler;
        const int PlayfieldId = 4335;
        static readonly Vector3 Here = new(294.1f, 27.0f, 281.0f);

        internal Rig()
        {
            var data = new GameDataStore(Log, null, GameDataPaths.ResolveRuntimeRoot());
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGetBySpawnQuest("622I", out _))
                Assert.Inconclusive("The Quests.json override did not load.");

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, null);

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), persistence, Log);
            Quests = new QuestService(catalog, new QuestStore(), _items, _flush, Log, () => DateTime.UtcNow, Fake<IMissionDao>());

            // Picking a world spawn up despawns it through the spawn services; nothing here came from a spawn point.
            SpawnService spawns = Blank<SpawnService>();
            Set(spawns, "_registry", _registry);
            Set(spawns, "_logger", Log);
            Set(spawns, "_playfield", _world);
            HashSpawnSystem points = Blank<HashSpawnSystem>();
            Set(points, "_pointBySpawned", new Dictionary<Dynel, HashSpawnPoint>());
            var templates = new DatTemplates();
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton(Quests).AddSingleton(new WorldSimulationAccess()).AddSingleton(_flush)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository()).AddSingleton<IItemBuilder>(_items)
                .AddSingleton(new HashItemMinter(data, templates, _items))
                .AddSingleton(new InventoryActionService(persistence, _flush, new Ids(), Log))
                .AddSingleton(spawns).AddSingleton(points).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
            _handler = new GenericCmdMessageHandler(new StubInventoryRepository(), _items);

            Player = AddPlayer(4650001);
            Log.Reset();
        }

        internal Player AddPlayer(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = "Ruins" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 30);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(Here.x + 1f, Here.y, Here.z);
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

        /// <summary>A Dynels.dat static (the corpses, the bookshelf) under its Terminal instance.</summary>
        internal StaticDynel PlaceStatic(int templateId, int instance)
            => Place(new PlayfieldStaticDynel(new Identity { Type = IdentityType.Terminal, Instance = instance }, _dat![templateId])
            {
                Playfield = _world, Position = Here
            });

        /// <summary>A spawn point's world item (the bottle at SREY): ownerless, as the hash spawn places it.</summary>
        internal WorldItem PlaceWorldItem(int templateId, int instance)
            => Place(new WorldItem(new Identity { Type = IdentityType.Terminal, Instance = instance }, _dat![templateId], templateId, templateId, 1)
            {
                Playfield = _world, Position = Here, SpawnSource = SpawnSource.ContentPlacement
            });

        T Place<T>(T dynel) where T : StaticDynel
        {
            OnTick(() =>
            {
                Assert.IsTrue(_registry.TryRegister(dynel));
                _locality.RegisterDynel(dynel);
            });
            return dynel;
        }

        /// <summary>The client's GenericCmd Use on <paramref name="target"/>, on the playfield's tick, then settled.</summary>
        internal void Use(Player player, StaticDynel target)
        {
            OnTick(() => Send(player, target));
            Settle();
        }

        internal void Send(Player player, StaticDynel target)
            => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.Use, Count = 1, User = player.Identity, Target = target.Identity
            }, _sessions[player]);

        internal PlayerQuest Quest(Player player, string hash)
            => Quests.GetLog(player).Quests.Values.Single(quest => quest.QuestId == hash);

        internal IEnumerable<PlayerQuest> Journal(Player player) => Quests.GetLog(player).Quests.Values;

        internal int Count(Player player, int lowId) => player.Inventory.Inventory.Content.Values.Count(item => item.LowId == lowId);

        internal bool Holds(Player player, int lowId) => Count(player, lowId) > 0;

        internal IEnumerable<MessageBody> Sent(Player player) => _sessions[player].Sent;

        internal bool IsInWorld(StaticDynel item) => _registry.TryGet(item.Identity, out Dynel? registered) && ReferenceEquals(registered, item);

        /// <summary>Lets every queued inventory write run, then its result apply on the playfield's tick.</summary>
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

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>items.dat's templates for the items these uses mint.</summary>
    sealed class DatTemplates : IItemTemplateCatalog
    {
        public IReadOnlyCollection<ItemTemplate> Templates => _dat!.Values;
        public bool TryGet(int aoid, out ItemTemplate template) => _dat!.TryGetValue(aoid, out template!);
        public ItemTemplate Require(int aoid) => _dat![aoid];
    }

    sealed class StubInventoryRepository : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => throw new NotSupportedException();
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 600000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    sealed class QuestStore : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No dungeon mission here.");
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
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => false;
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

    /// <summary>Builds items from items.dat's templates, where loaded.</summary>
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
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => _dat != null && _dat.TryGetValue(lowId, out ItemTemplate? template) ? template : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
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
