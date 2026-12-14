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
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Teams;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #136: a team mission deleted by the player who rolled it, or by the current leader of the team it
/// belongs to, ends for the whole team: every member's row closes as abandoned, the entry leaves their journal, they are
/// told, and the dungeon ends with everyone inside put out. Any other member deletes only their own part, as before. A
/// member whose reward is pending keeps it. The delete is driven as the client's journal delete reaches the quest
/// service, on the playfield tick, with the team held by the real team service. Runs against the runtime GameData
/// (AO_REBIRTH_GAMEDATA_PATH) like the other dungeon tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TeamMissionDeleteTests
{
    const string QuestId = "TEAM-DELETE-FIXTURE";
    const int PlayfieldId = 4364;
    const int OwnerId = 5101;
    const int LeaderId = 5102;
    const int MemberId = 5103;

    [TestMethod]
    public void TheRollerDeletingTheMissionEndsItForTheWholeTeam()
    {
        using var rig = new Rig();

        rig.Delete(rig.Owner);

        rig.AssertEndedForTeam(rig.Owner, rig.Leader, rig.Member);
    }

    [TestMethod]
    public void TheLeaderWhoDidNotRollItDeletingTheMissionEndsItForTheWholeTeam()
    {
        using var rig = new Rig();

        rig.Delete(rig.Leader);

        rig.AssertEndedForTeam(rig.Leader, rig.Owner, rig.Member);
    }

    [TestMethod]
    public void AMemberWhoNeitherRolledNorLeadsDeletesOnlyTheirOwnPart()
    {
        using var rig = new Rig();

        rig.Delete(rig.Member);

        Assert.AreEqual((int)QuestState.Abandoned, rig.Store.Rows[MemberId].State, "the deleter's own row closes");
        Assert.AreEqual(QuestState.Abandoned, rig.Quest(rig.Member).State);
        Assert.IsTrue(rig.JournalDeleted(rig.Member));
        foreach (Player other in new[] { rig.Owner, rig.Leader })
        {
            Assert.AreEqual(1, rig.Store.Rows[other.Identity.Instance].State, other.Name + "'s row stays active");
            Assert.IsTrue(rig.Quest(other).IsActive, other.Name + " keeps the mission");
            Assert.IsFalse(rig.JournalDeleted(other), other.Name + "'s journal entry stays");
            Assert.IsFalse(rig.Told(other), other.Name + " is told nothing");
        }

        Assert.AreEqual(0, rig.Store.Closed.Count, "no other row is closed");
        Assert.AreEqual(0, rig.Store.Ended.Count, "the dungeon stays open for the others");
        Assert.IsTrue(rig.Log.Information.Any(line => line.StartsWith("Team mission part ended", StringComparison.Ordinal)));
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void AMemberWhoseRewardIsPendingKeepsItWhenTheLeaderDeletes()
    {
        using var rig = new Rig();
        rig.Earn(rig.Member);

        rig.Delete(rig.Leader);

        Assert.AreEqual(1, rig.Store.Rows[MemberId].State, "an earned row is never closed by the delete");
        Assert.IsTrue(rig.Quest(rig.Member).IsRewardPending, "the member keeps the mission with its reward pending");
        Assert.IsFalse(rig.JournalDeleted(rig.Member), "the member's journal entry stays");
        Assert.IsFalse(rig.Told(rig.Member));
        CollectionAssert.AreEquivalent(new[] { OwnerId }, rig.Store.Closed, "only the unearned copy is closed");
        Assert.AreEqual((int)QuestState.Abandoned, rig.Store.Rows[OwnerId].State);
        Assert.AreEqual((int)QuestState.Abandoned, rig.Store.Rows[LeaderId].State);
        Assert.IsTrue(rig.JournalDeleted(rig.Owner));
        Assert.IsTrue(rig.Told(rig.Owner, rig.Leader));
        CollectionAssert.AreEqual(new[] { QuestId }, rig.Store.Ended, "the dungeon ends once");
        Assert.IsTrue(rig.Log.Information.Any(line => line == "Dungeon quest ended quest=" + QuestId + " keys=0 evicted=True"));
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Store Store = new();
        internal readonly Logger Log = new();
        internal readonly TeamService Teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        internal readonly QuestService Quests;
        internal readonly QuestDungeonService Service;
        internal readonly Player Owner;
        internal readonly Player Leader;
        internal readonly Player Member;
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly QuestTemplate _template = new() { Hash = "TMDL", Name = "Team delete fixture", Scope = "Team" };
        readonly string _parametersJson;

        internal Rig()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var ids = new Ids();
            var layouts = new DungeonLayoutGenerator(data, Log);

            // A rolled mission's stored parameters as a team roll freezes them: a frozen dungeon and layout plan (the
            // smallest ones the parser accepts, built here so no generator is needed), the roller and the roster.
            var parameters = new QuestDungeonParameters
            {
                Seed = 1656684152, Quality = 168, MissionType = 2, EntranceInstance = -1073741024,
                DungeonPlayfield = QuestDungeonIds.FirstPlayfield + 151, GeneratorVersion = DungeonLayoutGenerator.CurrentVersion,
                Dungeon = new ResolvedDungeon
                {
                    Layout = new DungeonLayoutBlock { Styles = [386], Size = 12, Floors = 1, FloorHeight = 10, LockedDoorChancePercent = 0 },
                    Population = new DungeonPopulationBlock
                    {
                        Npcs = ["TMDL"], SpawnChancePercent = 100, LevelSpreadPercent = 0, MaxGroup = 1, GroupRadius = 0f,
                        AggroRangePercent = 100, HelpRangePercent = 100, Aggressiveness = 0, Clan = 0, AssistanceRadius = 0
                    },
                    Chests = new DungeonChestBlock { Enabled = false, LockedChancePercent = 0, RoomDensity = 0, CountVariation = 0, ExcludedRooms = [] },
                    Objective = new DungeonObjectiveBlock { RoomChoices = 1, LevelPercent = 0 }
                },
                LayoutPlan = new DungeonLayoutPlan { StyleId = 386, FloorCount = 1, FloorSize = 12, FloorHeight = 10, LockedDoorChancePercent = 0 },
                TeamOwnerId = OwnerId,
                TeamRoster = [OwnerId, LeaderId, MemberId]
            };
            _parametersJson = parameters.ToJson();
            Assert.IsTrue(QuestDungeonParameters.TryParse(_parametersJson, out _), "The fixture's mission parameters must parse.");

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_manager, "_dungeonEmptySince", new Dictionary<int, long>());
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            var locality = new PlayfieldLocality(PlayfieldId, null);
            // The team service reaches the dungeon service the way it does in the engine: as a playfield service.
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(locality).AddSingleton(Teams).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            var manager = new Lazy<PlayfieldManager>(() => _manager);
            var persistence = new Persistence();
            _flush = new InventoryFlushService(manager, persistence, Log);
            var actions = new InventoryActionService(persistence, _flush, ids, Log);
            Quests = new QuestService(new QuestCatalog(data, Log), Store, _items, _flush, Log);
            Service = new QuestDungeonService(Store, Quests, MissionDestinationCatalog.Load(root), layouts, _items, ids,
                _flush, actions, manager, data, Log);

            Owner = AddPlayer(OwnerId, "Roller");
            Leader = AddPlayer(LeaderId, "Leader");
            Member = AddPlayer(MemberId, "Member");
            Join(Leader, Owner);
            Join(Leader, Member);
            Assert.IsTrue(Teams.TryGetTeamId(Leader, out _, out bool leads) && leads, "the inviter leads the team");
            Assert.IsTrue(Teams.TryGetTeamId(Owner, out _, out bool ownerLeads) && !ownerLeads, "the roller is a member, not the leader");
            foreach (Player player in new[] { Owner, Leader, Member })
                Hold(player);
            foreach (Session session in _sessions.Values)
                session.Sent.Clear();
            Log.Reset();
        }

        internal PlayerQuest Quest(Player player) => player.QuestLog!.Quests[QuestId];

        /// <summary>The player's client was sent the journal delete for the mission.</summary>
        internal bool JournalDeleted(Player player)
            => _sessions[player].Sent.OfType<QuestMessage>().Any(message => message.Quest.Instance == QuestJournal.JournalInstance(QuestId));

        /// <summary>The player's client was told <paramref name="deleter"/> deleted the team mission (any text when null).</summary>
        internal bool Told(Player player, Player? deleter = null)
        {
            IEnumerable<FormatFeedbackMessage> lines = _sessions[player].Sent.OfType<FormatFeedbackMessage>();
            return deleter == null
                ? lines.Any()
                : lines.Any(line => line.Message == ClientFeedback.FormatText(ClientFeedback.PlainText, deleter.Name + " deleted the team mission."));
        }

        /// <summary>The member earned the objective: their row and copy are earned with the reward pending delivery.</summary>
        internal void Earn(Player player)
        {
            Quest(player).Progress = 1;
            Store.Rows[player.Identity.Instance].Progress = 1;
        }

        /// <summary>The player deletes the mission from their journal, as the client's request is handled on the tick.</summary>
        internal void Delete(Player player)
        {
            bool handled = false;
            OnTick(() => handled = Quests.TryAbandon(player, QuestJournal.JournalInstance(QuestId)));
            Assert.IsTrue(handled, "the delete names the player's active mission");
        }

        internal void AssertEndedForTeam(Player deleter, params Player[] others)
        {
            foreach (Player player in others.Prepend(deleter))
            {
                Assert.AreEqual((int)QuestState.Abandoned, Store.Rows[player.Identity.Instance].State, player.Name + "'s row is abandoned");
                Assert.AreEqual(QuestState.Abandoned, Quest(player).State, player.Name + "'s copy is abandoned");
                Assert.IsTrue(JournalDeleted(player), player.Name + "'s journal entry is removed");
            }

            foreach (Player other in others)
                Assert.IsTrue(Told(other, deleter), other.Name + " is told who deleted the mission");
            Assert.IsFalse(Told(deleter), "the deleter is not told about their own delete");
            CollectionAssert.AreEquivalent(others.Select(other => other.Identity.Instance).ToArray(), Store.Closed,
                "every other member's row is closed through the store");
            CollectionAssert.AreEqual(new[] { QuestId }, Store.Ended, "the dungeon's keys and links end once");
            Assert.IsTrue(Log.Information.Any(line => line == "Dungeon quest ended quest=" + QuestId + " keys=0 evicted=True"),
                "the dungeon ends with eviction");
            Assert.IsTrue(Log.Information.Any(line => line.StartsWith("Team mission deleted for the team char="
                + deleter.Identity.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)));
            Assert.AreEqual(string.Empty, Log.Problems);
        }

        Player AddPlayer(int id, string name)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = name, Name = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(151.7f, 100.9f, 164.4f);
            _registry.Register(player);
            _players[id] = player;
            _sessions[player] = session;
            Teams.AttachPlayer(player);
            return player;
        }

        void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(Teams.TryGetTeamId(invitee, out _, out _), invitee.Name + " joined the team");
        }

        void Team(Player player, CharacterActionType action, Player target, int parameter2 = 0)
            => Assert.IsTrue(Teams.TryHandle(player, new CharacterActionMessage
            {
                Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
            }));

        /// <summary>The player holds the team mission, active and unearned, in memory and in the store.</summary>
        void Hold(Player player)
        {
            DateTime now = DateTime.UtcNow;
            player.QuestLog!.Quests[QuestId] = new PlayerQuest
            {
                QuestId = QuestId, Source = QuestSource.Generated, Template = _template, RequiredCount = 1,
                AssignedAtUtc = now, ExpiresAtUtc = now.AddHours(1), AcgBuildingGeneratorJson = _parametersJson
            };
            Store.Rows[player.Identity.Instance] = new CharacterQuestRow
            {
                CharacterId = player.Identity.Instance, QuestId = QuestId, Source = (int)QuestSource.Generated, State = (int)QuestState.Active,
                Progress = 0, RequiredCount = 1, AssignedAtUtcTicks = now.Ticks, UpdatedAtUtcTicks = now.Ticks
            };
        }

        void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        public void Dispose()
        {
            Service?.Dispose();
            _flush?.Dispose();
            _services?.Dispose();
        }
    }

    /// <summary>The characterquests rows of the one mission, closed as the database closes them: active and unearned only.</summary>
    sealed class Store : ICharacterQuestStore
    {
        internal readonly Dictionary<int, CharacterQuestRow> Rows = new();
        internal readonly List<int> Closed = [];
        internal readonly List<string> Ended = [];

        public IList<CharacterQuestRow> Load(int characterId) => [];
        public IList<GeneratedQuestRow> LoadGeneratedFor(int characterId) => [];
        public GeneratedQuestRow? LoadGenerated(string questId) => null;
        public void Save(CharacterQuestRow row)
        {
            Assert.AreEqual(QuestId, row.QuestId);
            Rows[row.CharacterId] = row;
        }
        public void SaveGenerated(GeneratedQuestRow row) { }
        public IList<int> LoadActiveQuestHolders(string questId)
            => Rows.Values.Where(row => row.QuestId == questId && row.State == (int)QuestState.Active).Select(row => row.CharacterId).ToList();
        public IList<int> LoadUnearnedQuestHolders(string questId)
            => Rows.Values.Where(row => row.QuestId == questId && row.State == (int)QuestState.Active && row.Progress < row.RequiredCount)
                .Select(row => row.CharacterId).ToList();
        public bool CloseCharacterQuest(int characterId, string questId, int state, long nowUtcTicks)
        {
            if (!Rows.TryGetValue(characterId, out CharacterQuestRow? row) || row.QuestId != questId
                || row.State != (int)QuestState.Active || (row.RequiredCount > 0 && row.Progress >= row.RequiredCount))
                return false;
            row.State = state;
            row.UpdatedAtUtcTicks = nowUtcTicks;
            Closed.Add(characterId);
            return true;
        }
        public void CloseCharacterQuests(string questId, int state, long nowUtcTicks)
        {
            foreach (int characterId in Rows.Keys.ToArray())
                CloseCharacterQuest(characterId, questId, state, nowUtcTicks);
        }
        public IList<RetiredDungeonKey> EndQuestKeys(string questId)
        {
            Ended.Add(questId);
            return [];
        }

        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No roll here.");
        public bool TryAcceptOfferQuest(int ownerId, int offerType, int offerInstance, GeneratedQuestRow quest,
            CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, long nowUtcTicks) => throw new AssertFailedException("No terminal offer here.");
        public string? TryAddDuplicateKey(int sourceKeyInstanceId, QuestDungeonKeyItemRow copy, int maxKeys, long nowUtcTicks) => null;
        public IDictionary<int, string> LoadKeyQuests(IReadOnlyCollection<int> keyInstanceIds) => new Dictionary<int, string>();
        public IList<int> RetireUnlinkedKeys(IReadOnlyCollection<int> keyInstanceIds, int keyLowId) => [];
        public int RetireDeadKeysForCharacter(int characterId, int keyLowId, IReadOnlyCollection<int> ownedContainerTypes, int bagContainerType) => 0;
        public IList<string> LoadExpiredQuestsWithKeys(long nowUtcTicks, int limit) => [];
        public int PurgeEndedGeneratedQuests(long cutoffUtcTicks, int limit) => 0;
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        internal readonly List<string> Information = [];
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset()
        {
            lock (_sync)
            {
                Information.Clear();
                _problems = string.Empty;
            }
        }

        public void Debug(string message) { }
        public void Info(string message) { lock (_sync) Information.Add(message); }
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

    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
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
        throw new MissingFieldException(type.Name, name);
    }
}
