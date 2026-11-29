namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Database.Domain.Quests;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Utility.GameData.Missions;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Teams;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Two missions behind one entrance. Live (Lost Eden 2026-11-29) a team leader still held a solo mission at the door their
/// new team mission was rolled to: every use of the door took them into the solo mission's dungeon while the teammate
/// went into the team's, and neither saw the other. The door now takes a player into the team mission a current
/// teammate shares, else the newest. Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MissionEntranceChoiceTests
{
    const string QuestHash = "829N";
    const int PlayfieldId = 4364;
    const int LeaderId = 4242;
    const int TeammateId = 4243;

    [TestMethod]
    public void LeaderHoldingAnOlderSoloMissionAtTheDoorEntersTheTeamMission()
    {
        using var rig = new Rig();
        rig.JoinTeam();
        string solo = rig.Roll("Solo");
        string team = rig.Roll("Team");
        rig.Age(solo, TimeSpan.FromHours(1));
        Assert.IsTrue(rig.Parameters(team).TeamRoster?.Contains(TeammateId) == true, "the team mission is rolled with the teammate on it");

        Assert.AreSame(rig.LiveDungeon(team), rig.Enter(), "the leader goes where the teammate goes");
    }

    [TestMethod]
    public void TeamMissionWinsOverANewerSoloMissionAtTheSameDoor()
    {
        using var rig = new Rig();
        rig.JoinTeam();
        string team = rig.Roll("Team");
        string solo = rig.Roll("Solo");
        rig.Age(team, TimeSpan.FromHours(1));

        Assert.AreSame(rig.LiveDungeon(team), rig.Enter(), "a mission shared with a current teammate beats a newer solo one");
    }

    [TestMethod]
    public void WithoutATeamTheNewestMissionAtTheDoorIsEntered()
    {
        using var rig = new Rig();
        string older = rig.Roll("Solo");
        string newer = rig.Roll("Solo");
        rig.Age(older, TimeSpan.FromHours(1));

        Assert.AreSame(rig.LiveDungeon(newer), rig.Enter());
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Leader;
        internal readonly Player Teammate;
        internal readonly Session Session = new();
        internal readonly Store Store = new();
        internal readonly Logger Log = new();
        readonly QuestTemplate _template;
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly Dictionary<int, Playfield> _playfields = [];
        readonly TeamService _teams = new(dispatchOnOwner: (_, action) => action());
        readonly InventoryFlushService _flush;
        readonly QuestDungeonService _dungeons;
        readonly ServiceProvider _services;
        readonly string _cacheRoot = Path.Combine(Path.GetTempPath(), "aorebirth-entrance-choice-" + Guid.NewGuid().ToString("N"));
        readonly MissionEntrancePlacement _entrance;

        internal Rig()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var items = new Items();
            var templates = new Templates();
            var ids = new Ids();
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGet(QuestHash, out QuestTemplate template) || template.Dungeon is not { Playfield: > 0, Entrance: uint entrance })
            {
                Assert.Inconclusive("The runtime GameData at " + root + " has no dungeon quest " + QuestHash + " with a fixed entrance.");
                throw new InvalidOperationException();
            }

            _template = template;
            MissionDestinationCatalog destinations = MissionDestinationCatalog.Load(root);
            if (!destinations.TryGetByIdentity((uint)IdentityType.ACGEntrance, entrance, out _entrance!))
                Assert.Inconclusive("The runtime GameData at " + root + " has no entrance " + entrance + ".");

            Leader = CreatePlayer(LeaderId, Session);
            Teammate = CreatePlayer(TeammateId, new Session());

            var registry = new DynelRegistry();
            Set(_manager, "_sync", new Lock());
            // The teammate is not on this instance: the roll gives the team mission to nobody else here.
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player> { [LeaderId] = Leader });
            _playfields[PlayfieldId] = _world;
            Set(_manager, "_playfields", _playfields);
            Set(_manager, "_dungeonEmptySince", new Dictionary<int, long>());
            Directory.CreateDirectory(_cacheRoot);
            Set(_manager, "<DungeonNavMeshes>k__BackingField", new DungeonNavMeshCache(_cacheRoot, Log));
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = _entrance.PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(_entrance.PlayfieldId, null);
            var activation = new ZoneEngine_New.Core.Mobs.NpcContentActivationService(_world, registry, locality, items, templates);
            _services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality).AddSingleton(activation)
                .AddSingleton(_teams).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            foreach (Player player in new[] { Leader, Teammate })
            {
                player.Playfield = _world;
                player.Position = new Vector3(_entrance.LocalX, _entrance.LocalY, _entrance.LocalZ);
                registry.Register(player);
                _teams.AttachPlayer(player);
            }

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => id == LeaderId ? Leader : null, () => [Leader], persistence, Log);
            var actions = new InventoryActionService(persistence, _flush, ids, Log);
            var quests = new QuestService(catalog, Store, items, _flush, Log);
            var layouts = new DungeonLayoutGenerator(data, Log);
            if (!layouts.IsAvailable)
                Assert.Inconclusive("The runtime GameData at " + root + " cannot generate mission dungeons: " + Log.Problems);
            _dungeons = new QuestDungeonService(Store, quests, destinations, layouts, items, ids, _flush, actions,
                new Lazy<PlayfieldManager>(() => _manager), data, Log, new HashItemMinter(data, templates, items));
            Log.Reset();
        }

        /// <summary>The leader invites the teammate, who accepts, as the clients send it.</summary>
        internal void JoinTeam()
        {
            _teams.TryHandle(Leader, new CharacterActionMessage { Identity = Leader.Identity,
                Action = CharacterActionType.TeamRequestInvite, Target = Teammate.Identity });
            _teams.TryHandle(Teammate, new CharacterActionMessage { Identity = Teammate.Identity,
                Action = CharacterActionType.TeamRequestReply, Target = Leader.Identity, Parameter2 = 1 });
            Assert.IsTrue(_teams.AreTeammates(Leader, Teammate), "the team formed");
        }

        /// <summary>
        /// The leader accepts a terminal-rolled copy of the quest at its fixed entrance, as <paramref name="scope"/>; returns
        /// the quest id. Its dungeon is made live, so the door hands the player straight over.
        /// </summary>
        internal string Roll(string scope)
        {
            QuestTemplate mission = JsonSerializer.Deserialize<QuestTemplate>(
                JsonSerializer.Serialize(_template, QuestTemplate.JsonOptions), QuestTemplate.JsonOptions)!;
            mission.Scope = scope;
            mission.Hash = string.Empty;
            int before = Store.Generated.Count;
            string? refused = null;
            OnTick(() => refused = _dungeons.AssignRolledMission(Leader, mission));
            Assert.IsNull(refused, refused + " " + Log.Problems);
            Assert.AreEqual(before + 1, Store.Generated.Count);
            string questId = Store.Generated.Keys.Last();
            Assert.AreEqual(_entrance.IdentityInstance, unchecked((uint)Parameters(questId).EntranceInstance), "both missions use one door");

            QuestDungeonPlayfield live = Blank<QuestDungeonPlayfield>();
            Set(live, "<QuestId>k__BackingField", questId);
            Set(live, "<Layout>k__BackingField", new DungeonLayout(null!, Identity.None, [], new Vector3(Store.Generated.Count, 0, 0), 1, null));
            _playfields[Parameters(questId).DungeonPlayfield] = live;
            return questId;
        }

        /// <summary>Moves the leader's acceptance of <paramref name="questId"/> back in time.</summary>
        internal void Age(string questId, TimeSpan by)
        {
            CharacterQuestRow row = Store.Characters.Single(owned => owned.QuestId == questId);
            row.AssignedAtUtcTicks -= by.Ticks;
        }

        internal QuestDungeonParameters Parameters(string questId)
        {
            Assert.IsTrue(QuestDungeonParameters.TryParse(Store.Generated[questId].AcgBuildingGeneratorJson, out QuestDungeonParameters parameters));
            return parameters;
        }

        internal QuestDungeonPlayfield LiveDungeon(string questId) => (QuestDungeonPlayfield)_playfields[Parameters(questId).DungeonPlayfield];

        /// <summary>The leader uses the entrance; returns the playfield they were sent into.</summary>
        internal Playfield Enter()
        {
            Assert.AreEqual(Store.Generated.Count, Store.Links.Count, "the leader carries one key per mission");
            bool entered = false;
            OnTick(() => entered = _dungeons.TryEnter(Leader, new Identity { Type = IdentityType.ACGEntrance, Instance = unchecked((int)_entrance.IdentityInstance) }));
            Assert.IsTrue(entered, Log.Problems);
            return Session.Transfers.Single();
        }

        void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        static Player CreatePlayer(int id, Session session)
        {
            var items = new Items();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Door" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            return player;
        }

        public void Dispose()
        {
            _dungeons.Dispose();
            _flush.Dispose();
            _services.Dispose();
            _teams.Shutdown();
            try
            {
                Directory.Delete(_cacheRoot, true);
            }
            catch (IOException)
            {
                // A navmesh prewarm may still hold a file; the temp folder is left behind.
            }
        }
    }

    sealed class Store : ICharacterQuestStore
    {
        internal readonly Dictionary<string, GeneratedQuestRow> Generated = [];
        internal readonly List<CharacterQuestRow> Characters = [];
        internal readonly Dictionary<int, string> Links = [];

        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem)
        {
            Generated.Add(quest.QuestId, quest);
            Characters.Add(characterRow);
            Links.Add(key.InstanceId, quest.QuestId);
            return true;
        }

        public IList<CharacterQuestRow> Load(int characterId) => Characters.Where(row => row.CharacterId == characterId).ToList();
        public IList<GeneratedQuestRow> LoadGeneratedFor(int characterId) => Generated.Values.Where(row => row.OwnerId == characterId).ToList();
        public GeneratedQuestRow? LoadGenerated(string questId) => Generated.GetValueOrDefault(questId);
        public IDictionary<int, string> LoadKeyQuests(IReadOnlyCollection<int> keyInstanceIds)
            => Links.Where(pair => keyInstanceIds.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        public void Save(CharacterQuestRow row) { }
        public void SaveGenerated(GeneratedQuestRow row) { }
        public bool TryAcceptOfferQuest(int ownerId, int offerType, int offerInstance, GeneratedQuestRow quest,
            CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, long nowUtcTicks) => throw new AssertFailedException("No terminal offer here.");
        public string? TryAddDuplicateKey(int sourceKeyInstanceId, QuestDungeonKeyItemRow copy, int maxKeys, long nowUtcTicks) => null;
        public IList<RetiredDungeonKey> EndQuestKeys(string questId) => [];
        public IList<int> RetireUnlinkedKeys(IReadOnlyCollection<int> keyInstanceIds, int keyLowId)
            => keyInstanceIds.Where(id => !Links.ContainsKey(id)).ToList();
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

        internal void Reset() { lock (_sync) _problems = string.Empty; }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<Playfield> Transfers = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) { Transfers.Add(destination); return true; }
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading)
        {
            Transfers.Add(destination);
            return true;
        }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target)!;

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new AssertFailedException("No field " + name + " on " + type.Name);
    }
}
