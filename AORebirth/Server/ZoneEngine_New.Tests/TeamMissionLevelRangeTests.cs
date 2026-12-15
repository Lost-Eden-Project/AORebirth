namespace ZoneEngine_New.Tests;

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
/// A team mission's quality is its roller's level. Live (Lost Eden 2026-12-15) level 1 alts took the Unicorn Recruiter's
/// Alien Mothership mission (QL2) in a team with level 121-220 characters, who joined it and farmed its flat token and
/// level-free cocoon loot from level 2 monsters. A teammate above the roller's team XP range (LevelEligibility) is now
/// refused the mission, as one below it already was; one inside it still joins. Driven through the Knubot give
/// (QuestService.TryAssignTemplate) on the playfield tick, with the team formed by the real team service. Runs against
/// the runtime GameData (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TeamMissionLevelRangeTests
{
    const string QuestHash = "829N";
    const int RollerId = 4342;
    const int TeammateId = 4343;
    const string TooHigh = "You are too high level to receive this quest.";

    [TestMethod]
    public void ALevelOneRollerDoesNotGiveTheMothershipMissionToALevel200Teammate()
    {
        using var rig = new Rig(rollerLevel: 1, teammateLevel: 200);

        string questId = rig.Roll(quality: 2);

        Assert.AreEqual(2, rig.Parameters(questId).Quality, "the mission is rolled at the low roller's quality");
        Assert.IsTrue(rig.Parameters(questId).TeamRoster?.Contains(TeammateId) == true, "the teammate is on the frozen roster");
        Assert.IsTrue(rig.Holds(rig.Roller, questId), "the roller holds the mission");
        rig.AssertNotGiven(rig.Teammate, questId);
        CollectionAssert.Contains(rig.Texts(rig.Teammate), TooHigh, "the teammate is told why");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void UpdateTeamMembersDoesNotGiveItToTheTooHighTeammateEither()
    {
        using var rig = new Rig(rollerLevel: 1, teammateLevel: 200);
        string questId = rig.Roll(quality: 2);

        rig.UpdateTeamMembers(questId);

        rig.AssertNotGiven(rig.Teammate, questId);
        Assert.AreEqual(2, rig.Texts(rig.Teammate).Count(text => text == TooHigh), "refused again on the update");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void ATeammateInsideTheRollersRangeStillJoins()
    {
        using var rig = new Rig(rollerLevel: 60, teammateLevel: 62);

        string questId = rig.Roll(quality: 60);

        Assert.IsTrue(rig.Holds(rig.Teammate, questId), "the teammate joins the team mission");
        Assert.IsTrue(rig.Store.Joined.Contains(TeammateId), "the join is committed with the teammate's row and key");
        CollectionAssert.DoesNotContain(rig.Texts(rig.Teammate), TooHigh);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Roller;
        internal readonly Player Teammate;
        internal readonly Store Store = new();
        internal readonly Logger Log = new();
        readonly Dictionary<Player, Session> _sessions = [];
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly TeamService _teams = new(dispatchOnOwner: (_, action) => action());
        readonly InventoryFlushService _flush;
        readonly QuestService _quests;
        readonly QuestDungeonService _dungeons;
        readonly ServiceProvider _services;
        readonly string _cacheRoot = Path.Combine(Path.GetTempPath(), "aorebirth-team-range-" + Guid.NewGuid().ToString("N"));

        internal Rig(int rollerLevel, int teammateLevel)
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var items = new Items();
            var templates = new Templates();
            var ids = new Ids();
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGet(QuestHash, out QuestTemplate template) || !template.IsTeamScope
                || template.Dungeon is not { Playfield: > 0, Entrance: uint entrance })
            {
                Assert.Inconclusive("The runtime GameData at " + root + " has no team dungeon quest " + QuestHash + " with a fixed entrance.");
                throw new InvalidOperationException();
            }

            MissionDestinationCatalog destinations = MissionDestinationCatalog.Load(root);
            if (!destinations.TryGetByIdentity((uint)IdentityType.ACGEntrance, entrance, out MissionEntrancePlacement? door))
            {
                Assert.Inconclusive("The runtime GameData at " + root + " has no entrance " + entrance + ".");
                throw new InvalidOperationException();
            }

            Roller = CreatePlayer(RollerId, rollerLevel);
            Teammate = CreatePlayer(TeammateId, teammateLevel);

            var registry = new DynelRegistry();
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player> { [RollerId] = Roller, [TeammateId] = Teammate });
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [door.PlayfieldId] = _world });
            Set(_manager, "_dungeonEmptySince", new Dictionary<int, long>());
            Directory.CreateDirectory(_cacheRoot);
            Set(_manager, "<DungeonNavMeshes>k__BackingField", new DungeonNavMeshCache(_cacheRoot, Log));
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = door.PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(door.PlayfieldId, null);
            var activation = new ZoneEngine_New.Core.Mobs.NpcContentActivationService(_world, registry, locality, items, templates);
            _services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality).AddSingleton(activation)
                .AddSingleton(_teams).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            // Both stand at the Unicorn Recruiter, on the same playfield.
            foreach (Player player in new[] { Roller, Teammate })
            {
                player.Playfield = _world;
                player.Position = new Vector3(151.7f, 100.9f, 164.4f);
                registry.Register(player);
                _teams.AttachPlayer(player);
            }

            // The roller invites the teammate, confirming past the level warning when they are out of range, as the client does.
            _teams.TryHandle(Roller, new CharacterActionMessage { Identity = Roller.Identity,
                Action = CharacterActionType.TeamRequestInvite, Target = Teammate.Identity, Parameter2 = 1 });
            _teams.TryHandle(Teammate, new CharacterActionMessage { Identity = Teammate.Identity,
                Action = CharacterActionType.TeamRequestReply, Target = Roller.Identity, Parameter2 = 1 });
            Assert.IsTrue(_teams.AreTeammates(Roller, Teammate), "the team formed");

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => id == RollerId ? Roller : id == TeammateId ? Teammate : null,
                () => [Roller, Teammate], persistence, Log);
            var actions = new InventoryActionService(persistence, _flush, ids, Log);
            _quests = new QuestService(catalog, Store, items, _flush, Log);
            var layouts = new DungeonLayoutGenerator(data, Log);
            if (!layouts.IsAvailable)
                Assert.Inconclusive("The runtime GameData at " + root + " cannot generate mission dungeons: " + Log.Problems);
            _dungeons = new QuestDungeonService(Store, _quests, destinations, layouts, items, ids, _flush, actions,
                new Lazy<PlayfieldManager>(() => _manager), data, Log, new HashItemMinter(data, templates, items));
            foreach (Session session in _sessions.Values)
                session.Texts.Clear();
            Log.Reset();
        }

        /// <summary>
        /// The roller takes the mission from the Unicorn Recruiter: the Knubot givequest at <paramref name="quality"/>, on
        /// the tick. Returns the quest id.
        /// </summary>
        internal string Roll(int quality)
        {
            bool given = false;
            string result = string.Empty;
            OnTick(() => given = _quests.TryAssignTemplate(Roller, QuestHash, out result, quality));
            Assert.IsTrue(given, result + " " + Log.Problems);
            return Store.Generated.Keys.Single();
        }

        /// <summary>The roller presses "Update team members" on the mission in their journal, on the tick.</summary>
        internal void UpdateTeamMembers(string questId)
        {
            // The request spacing would refuse a press this soon after the roll.
            ((IDictionary)Get(_dungeons, "_lastRequest")).Clear();
            OnTick(() => _dungeons.UpdateTeamMembers(Roller, QuestJournal.JournalInstance(questId)));
        }

        internal QuestDungeonParameters Parameters(string questId)
        {
            Assert.IsTrue(QuestDungeonParameters.TryParse(Store.Generated[questId].AcgBuildingGeneratorJson, out QuestDungeonParameters parameters));
            return parameters;
        }

        internal bool Holds(Player player, string questId)
            => player.QuestLog!.Quests.TryGetValue(questId, out PlayerQuest? quest) && quest.IsActive;

        internal List<string> Texts(Player player) => _sessions[player].Texts;

        /// <summary>No copy, no row and no key reached <paramref name="player"/>.</summary>
        internal void AssertNotGiven(Player player, string questId)
        {
            Assert.IsFalse(Holds(player, questId), player.Name + " has no copy of the mission");
            Assert.IsFalse(Store.Joined.Contains(player.Identity.Instance), player.Name + " has no committed join");
            Assert.IsFalse(Store.Characters.Any(row => row.CharacterId == player.Identity.Instance), player.Name + " has no quest row");
            Assert.IsFalse(player.Inventory.Inventory.Content.Values.Any(item => item.LowId == QuestDungeonService.KeyLowId),
                player.Name + " carries no mission key");
        }

        void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        Player CreatePlayer(int id, int level)
        {
            var items = new Items();
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items)
            {
                FirstName = "Range" + id, Name = "Range" + id
            };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Stats.Set(CharacterStat.Level, level);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            session.BindPlayer(player);
            _sessions[player] = session;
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
        internal readonly List<int> Joined = [];

        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem)
        {
            Generated.Add(quest.QuestId, quest);
            Characters.Add(characterRow);
            Links.Add(key.InstanceId, quest.QuestId);
            return true;
        }

        public bool TryJoinTeamDungeonQuest(CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, int maxKeys, long nowUtcTicks)
        {
            Characters.Add(characterRow);
            Links.Add(key.InstanceId, characterRow.QuestId);
            Joined.Add(characterRow.CharacterId);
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
        internal readonly List<string> Texts = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => true;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body)
        {
            if (body is ChatTextMessage text)
                Texts.Add(text.Text);
        }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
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
        int _next = 710000;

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
        int _next = 810000;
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
