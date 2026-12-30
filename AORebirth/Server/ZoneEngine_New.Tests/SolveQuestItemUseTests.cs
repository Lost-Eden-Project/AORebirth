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
using ZoneEngine_New.Core.Configuration;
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
/// Dark Ruins Solo (4335), team request 225. The Energy Extraction Syringe (281350) and the Jamming Device (281354) end a
/// quest step through their OnUse SolveQuest rows; the server ran none, so the use the item describes credited nothing,
/// and dragging the item onto the NPC credited the step past every check the item makes. The items are items.dat's own
/// (AO_REBIRTH_GAMEDATA_PATH) and are used through the client's GenericCmd; the quests are a Quests.json override shaped
/// as the content is, each naming the SolveQuest hash that completes it.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SolveQuestItemUseTests
{
    const int Syringe = 281350;
    const int JammingDevice = 281354;
    const int DisableTurretsNano = 281542;
    const int WeakeningNano = 281466;
    static readonly string[] Steps = ["09OI", "N0ET", "UL5U", "8PB2", "1IQ8", "UTU0"];

    static string? _overrideRoot;
    static string? _previousOverride;
    static Dictionary<int, ItemTemplate>? _dat;

    [ClassInitialize]
    public static void WriteTheQuests(TestContext context)
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        string itemsDat = Path.Combine(root, "items.dat");
        if (!File.Exists(itemsDat))
            Assert.Inconclusive("The runtime GameData at " + root + " has no items.dat; set AO_REBIRTH_GAMEDATA_PATH.");
        _dat = ItemsDatReader.Read(itemsDat).Where(entry => entry.ID is Syringe or JammingDevice or DisableTurretsNano)
            .ToDictionary(entry => entry.ID, entry => DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty));

        _overrideRoot = Path.Combine(Path.GetTempPath(), "aorebirth-solve-quest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_overrideRoot);
        File.WriteAllText(Path.Combine(_overrideRoot, "Quests.json"), new JsonArray(
            Quest("09OI", null, 103744, "NMSR", "ENEX", next: "N0ET"),
            Quest("N0ET", "QAB6", 103767, "NMSR", "ENEX", next: "UL5U"),
            Quest("UL5U", "0VIS", 103768, "NMSR", "ENEX", next: "8PB2"),
            Quest("8PB2", "9Z7L", 103769, "NMSR", "ENEX", next: "1IQ8"),
            Quest("1IQ8", "CUAZ", 103770, "NMSR", "ENEX", next: "UTU0"),
            Quest("UTU0", null, 103745, "TANJ", null, action: "TargetNpc"),
            Quest("BXWW", null, 103755, "DADF", "JADE", bit: 396),
            Quest("IVMU", null, 103764, "DRDE", "JADE", bit: 397),
            Quest("AMBL", "IVMU", 103764, "DRDE", "JADE", bit: 397),
            Quest("Q2VY", null, 103765, "DRDF", "JADE", bit: 398),
            Quest("BEIF", "Q2VY", 103765, "DRDF", "JADE", bit: 398),
            Quest("0WYS", null, 103766, "DRDN", "JADE", bit: 399)).ToJsonString());
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrideRoot);
    }

    [ClassCleanup]
    public static void RemoveTheQuests()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        if (_overrideRoot != null && Directory.Exists(_overrideRoot))
            Directory.Delete(_overrideRoot, recursive: true);
    }

    static JsonObject Quest(string hash, string? solveQuest, int qas, string npc, string? specItem, string? next = null, int? bit = null,
        string action = "UseItemOnCharacter") => new()
    {
        ["Hash"] = hash, ["SolveQuest"] = solveQuest, ["QasInstance"] = qas, ["Name"] = hash, ["Scope"] = "Solo", ["Action"] = action,
        ["Summary"] = hash, ["Flags"] = "NoXp, NoCash", ["NextStep"] = next, ["MissionBit"] = bit,
        ["Objective"] = new JsonObject { ["Npc"] = npc, ["SpecItem"] = specItem }
    };

    [TestMethod]
    public void FiveWeakenedRaftersTakeTheHarvestFromFiveLeftToTanjaOneStepAUse()
    {
        using var rig = new Rig();
        rig.Hold("09OI");
        Identity syringe = rig.Give(Syringe);

        for (int step = 0; step < 5; step++)
        {
            NpcCharacter rafter = rig.Npc("NMSR", healthPercent: 40, weakened: true);
            Assert.IsTrue(rig.Use(syringe, rafter), "rafter " + step + ": " + rig.Log.Problems);

            Assert.IsTrue(rafter.IsDead, "the syringe drains the rafter");
            Assert.AreEqual(Steps[step + 1], rig.ActiveQuests(), "one use moves one step");
        }

        // A sixth rafter: the harvest is over, the use still works and moves nothing.
        Assert.IsTrue(rig.Use(syringe, rig.Npc("NMSR", healthPercent: 40, weakened: true)));
        Assert.AreEqual("UTU0", rig.ActiveQuests());
        CollectionAssert.AreEqual(Steps[..5], rig.Completed, "each step is stored as done once");
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    [DataRow("NMSR", 80, true, DisplayName = "a rafter above half health")]
    [DataRow("NMSR", 40, false, DisplayName = "a rafter without the nano on it")]
    [DataRow("DADF", 40, true, DisplayName = "another NPC")]
    public void AnNpcThatFailsTheSyringesChecksGivesNoStep(string hash, int healthPercent, bool weakened)
    {
        using var rig = new Rig();
        rig.Hold("09OI");
        NpcCharacter npc = rig.Npc(hash, healthPercent, weakened);

        Assert.IsFalse(rig.Use(rig.Give(Syringe), npc), "the use is refused");

        Assert.AreEqual("09OI", rig.ActiveQuests());
        Assert.IsFalse(npc.IsDead);
    }

    [TestMethod]
    [DataRow("DADF", "BXWW", 396)]
    [DataRow("DRDE", "AMBL", 397)]
    [DataRow("DRDF", "BEIF", 398)]
    [DataRow("DRDN", "0WYS", 399)]
    public void TheJammingDeviceCompletesTheHeldQuestOfTheTurretItIsUsedOnOnly(string turret, string quest, int bit)
    {
        using var rig = new Rig();
        foreach (string held in new[] { "BXWW", "AMBL", "BEIF", "0WYS" })
            rig.Hold(held);
        Identity device = rig.Give(JammingDevice);

        bool used = rig.Use(device, rig.Npc(turret, healthPercent: 100, weakened: false));

        Assert.AreEqual(quest, string.Join(",", rig.Completed), "used=" + used + " " + rig.Log.Problems);
        Assert.AreEqual(3, rig.Quests.GetLog(rig.Player).Quests.Values.Count(held => held.IsActive), "the other turrets' quests stay");
        (CharacterStat stat, int mask) = MissionBits.Locate(bit);
        Assert.AreEqual(mask, rig.Player.Stats.GetOrZero(stat) & mask, "its mission bit is set, as its objective sets it");

        // Again on the same turret: done once, paid once.
        rig.Use(device, rig.Npc(turret, healthPercent: 100, weakened: false));
        Assert.AreEqual(1, rig.Completed.Length);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);
    }

    /// <summary>
    /// The device's only use check is IsNpc on its target. It was read on the user, so every use was refused, turret or
    /// not; a player still may not be jammed.
    /// </summary>
    [TestMethod]
    public void TheJammingDeviceIsRefusedWithoutAnNpcSelected()
    {
        using var rig = new Rig();
        rig.Hold("BXWW");

        Assert.IsFalse(rig.Use(rig.Give(JammingDevice), null));

        Assert.AreEqual("BXWW", rig.ActiveQuests());
        Assert.AreEqual(0, rig.Completed.Length);
    }

    [TestMethod]
    public void WithoutTheQuestTheUseStillWorksAndGivesNone()
    {
        using var rig = new Rig();
        NpcCharacter rafter = rig.Npc("NMSR", healthPercent: 40, weakened: true);

        Assert.IsTrue(rig.Use(rig.Give(Syringe), rafter), rig.Log.Problems);

        Assert.IsTrue(rafter.IsDead);
        Assert.AreEqual(0, rig.Quests.GetLog(rig.Player).Quests.Count);
    }

    [TestMethod]
    public void DraggingTheSyringeOntoARafterNoLongerSkipsItsChecks()
    {
        using var rig = new Rig();
        rig.Hold("1IQ8");
        NpcCharacter rafter = rig.Npc("NMSR", healthPercent: 100, weakened: false);

        rig.Drag(rig.Give(Syringe), rafter);

        Assert.AreEqual("1IQ8", rig.ActiveQuests());
        Assert.AreEqual(0, rig.Completed.Length);
    }

    /// <summary>
    /// Bug 1266: the device credited the quest and marked the turret disabled, but it kept its target and went for the
    /// player again. The unjammed turret is the control.
    /// </summary>
    [TestMethod]
    [DataRow("DADF", true)]
    [DataRow("DRDE", true)]
    [DataRow("DRDF", true)]
    [DataRow("DRDN", true)]
    [DataRow("DADF", false)]
    public void AJammedTurretDropsItsFightAndStartsNoOther(string hash, bool jam)
    {
        using var rig = new Rig();
        ZoneEngine_New.Core.Ai.NpcBrain turret = FightingTurret(rig, hash);

        if (jam)
            Assert.IsTrue(rig.Use(rig.Give(JammingDevice), turret.Npc), rig.Log.Problems);
        for (int i = 0; i < 6; i++)
            turret.Tick(1);
        Assert.AreEqual(!jam, turret.Hate.Contains(rig.Player.Identity), "the fight it was in");
        Assert.AreEqual(!jam, turret.Npc.FightingTarget.Instance == rig.Player.Identity.Instance, "its target");

        turret.ClearHate();
        turret.TryProximityAggro(rig.Player);
        Assert.AreEqual(!jam, turret.Hate.Contains(rig.Player.Identity), "a player who stands near it");

        turret.ClearHate();
        turret.AddThreatFrom(rig.Player, 50f, fromDamage: true);
        Assert.AreEqual(!jam, turret.Hate.Contains(rig.Player.Identity), "a hit that lands late");
    }

    /// <summary>The disabled mark alone decides: a body nobody may attack (Alien Napalm) still fights.</summary>
    [TestMethod]
    [DataRow(0x20000000, true, DisplayName = "an effect body nobody may attack")]
    [DataRow(0x20008005, true, DisplayName = "made unattackable by another nano")]
    [DataRow(541097989, false, DisplayName = "a spirit given Freedom")]
    public void OnlyTheDisabledMarkEndsAFight(int features, bool fights)
    {
        using var rig = new Rig();
        ZoneEngine_New.Core.Ai.NpcBrain npc = FightingTurret(rig, "DADF");
        npc.Npc.Stats.Set(CharacterStat.Features, features);

        for (int i = 0; i < 6; i++)
            npc.Tick(1);

        Assert.AreEqual(fights, npc.Hate.Contains(rig.Player.Identity));
    }

    static ZoneEngine_New.Core.Ai.NpcBrain FightingTurret(Rig rig, string hash)
    {
        NpcCharacter turret = rig.Npc(hash, 100, false);
        turret.Attackable = true;
        turret.MobTemplate = new ZoneEngine_New.Core.Mobs.MobTemplate { Hash = hash };
        turret.Stats.Set(CharacterStat.Side, 3);
        turret.Stats.Set(CharacterStat.BreedHostility, 100);
        turret.Stats.Set(CharacterStat.Level, 300);
        ZoneEngine_New.Core.Ai.NpcBrain brain = ZoneEngine_New.Core.Ai.NpcBrain.Create(turret, turret.Position);
        brain.AddThreatFrom(rig.Player, 50f, fromDamage: true);
        Assert.IsTrue(brain.Hate.Contains(rig.Player.Identity));
        return brain;
    }

    sealed class Rig : IDisposable
    {
        const int PlayfieldId = 4335;
        const int CharacterId = 4652251;
        static readonly Vector3 Here = new(294.1f, 27.0f, 281.0f);
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        readonly List<string> _completed = [];
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly InventoryFlushService _flush;
        readonly ItemUseService _uses;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Session _session = new();
        readonly GenericCmdMessageHandler _handler;
        int _nextNpc = 9300;
        int _nextSlot = 64;

        internal Rig()
        {
            var data = new GameDataStore(Log, null, GameDataPaths.ResolveRuntimeRoot());
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGet("AMBL", out QuestTemplate turret) || turret.SolveQuest != "IVMU")
                Assert.Inconclusive("The Quests.json override did not load.");

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "<ResourceId>k__BackingField", PlayfieldId);
            Set(_world, "_pendingStatRebases", new System.Collections.Concurrent.ConcurrentDictionary<Character, byte>());
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, null);

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), persistence, Log);
            Quests = new QuestService(catalog, new QuestStore(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>((method, _) => method.Name == nameof(ICharacterRepository.SaveOnlineCheckpoint)
                    ? true : throw new AssertFailedException("Unexpected character call " + method.Name)), Fake<IStatRepository>(), Log));
            var actions = new InventoryActionService(persistence, _flush, new Ids(), Log);
            var moves = new InventoryMoveService(Log, _flush, actions);
            _uses = new ItemUseService(_world, Log, moves, new StubInventoryRepository(), _items);
            var templates = new DatTemplates();
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton(Quests).AddSingleton(new WorldSimulationAccess()).AddSingleton(_flush).AddSingleton(new GameplaySettings())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository()).AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new HashItemMinter(data, templates, _items))
                .AddSingleton(actions).AddSingleton(moves).AddSingleton(_uses).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
            _handler = new GenericCmdMessageHandler(new StubInventoryRepository(), _items);

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, _items) { FirstName = "Faffy" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            Player.Stats.Set(CharacterStat.Level, 200);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.QuestLog = new QuestLog();
            Player.EnterOnline(_session);
            _session.BindPlayer(Player);
            Player.Playfield = _world;
            Player.Position = Here;
            _registry.Register(Player);
            _players[CharacterId] = Player;
            OnTick(() =>
            {
                _locality.RegisterDynel(Player);
                _locality.ActivatePlayerVisibility(Player);
            });
            Log.Reset();
        }

        /// <summary>The quests stored as completed, in order.</summary>
        internal string[] Completed => _completed.ToArray();

        internal string ActiveQuests()
            => string.Join(",", Quests.GetLog(Player).Quests.Values.Where(quest => quest.IsActive).Select(quest => quest.QuestId));

        internal void Hold(string hash)
        {
            OnTick(() => Assert.IsTrue(Quests.TryAssignTemplate(Player, hash, out string result), result));
            Settle();
        }

        internal Identity Give(int lowId)
        {
            Item item = _items.CreateWithNewInstance(lowId, lowId, 1, ItemSource.Quest);
            int slot = _nextSlot++;
            OnTick(() => Assert.IsTrue(Player.Inventory.Inventory.Add(slot, item)));
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        internal NpcCharacter Npc(string hash, int healthPercent, bool weakened)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = _nextNpc++ }, _items)
            {
                Playfield = _world, Position = new Vector3(Here.x + 1f, Here.y, Here.z), Name = hash, SpawnHash = hash
            };
            npc.Stats.Set(CharacterStat.Level, 30);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, healthPercent * 10);
            npc.Stats.Set(CharacterStat.NPCFamily, 5);
            OnTick(() =>
            {
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                if (weakened)
                    Assert.IsNotNull(npc.TryRestoreBuff(TestNanos.Create(WeakeningNano, durationCentiseconds: 60000), Player.Identity, 1,
                        DateTime.UtcNow.AddMinutes(10)));
            });
            return npc;
        }

        /// <summary>The client's right click on the item with <paramref name="target"/> selected, its use time run out. True when it was not refused.</summary>
        internal bool Use(Identity slot, NpcCharacter? target)
        {
            _session.Sent.Clear();
            OnTick(() =>
            {
                Player.SetTarget(target?.Identity ?? Player.Identity);
                _handler.Handle(new GenericCmdMessage
                {
                    Identity = Player.Identity, Action = GenericCmdAction.Use, Count = 1, User = Player.Identity, Target = slot
                }, _session);
            });
            bool queued = _uses.HasPending(CharacterId);
            for (int second = 0; second < 5; second++)
                OnTick(() => _uses.Tick(1));
            Settle();
            return queued || _session.Sent.OfType<GenericCmdMessage>().Any(reply => reply.Temp1 == 1);
        }

        /// <summary>The client's drag of the item onto <paramref name="target"/> (GenericCmd UseItemOnCharacter).</summary>
        internal void Drag(Identity slot, NpcCharacter target)
        {
            OnTick(() => _handler.Handle(new GenericCmdMessage
            {
                Identity = Player.Identity, Action = GenericCmdAction.UseItemOnCharacter, Count = 1, User = Player.Identity,
                Source = slot, Target = target.Identity
            }, _session));
            Settle();
        }

        void Settle()
        {
            for (int pass = 0; pass < 2; pass++)
            {
                _flush.HardFlush(Player);
                OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));
            }
        }

        void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        /// <summary>Stores what the lane writes; a quest completed twice fails the test.</summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored(string questId)
            {
                PlayerQuest quest = Quests.GetLog(Player).Quests.Values.Single(held => held.QuestId == questId);
                return new CharacterQuestCompletionSnapshotData
                {
                    CharacterId = CharacterId, QuestId = questId, Source = (int)quest.Source,
                    AssignedAtUtcTicks = quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = quest.AcgBuildingGeneratorJson!
                };
            }
            CharacterQuestCompletionResult Complete(string questId)
            {
                Assert.IsFalse(_completed.Contains(questId), questId + " was completed twice");
                _completed.Add(questId);
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Applied };
            }
            ICompletionTransaction transaction = Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => CharacterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored((string)args![0]!),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => new CharacterQuestCompletionResult
                {
                    Status = CharacterQuestCompletionStatus.Earned, Quest = Stored(((CharacterQuestEarnRequest)args![0]!).QuestId)
                },
                nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest)
                    => Complete(((CharacterQuestCompletionRequest)args![0]!).QuestId),
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            return Fake<IMissionDao>((method, args) =>
            {
                if (method.Name != nameof(IMissionDao.Execute))
                    throw new AssertFailedException("Unexpected mission DAO call " + method.Name);
                try
                {
                    return ((Delegate)args![^1]!).DynamicInvoke(transaction);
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
            _services.Dispose();
        }
    }

    /// <summary>The transaction the quest completion code casts the mission DAO's transaction to.</summary>
    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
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
