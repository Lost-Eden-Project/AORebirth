namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request 51. Uncle Bazzit's chain runs Quests.json Find Item steps as quest dungeons (IAPM "Access Denied": find
/// the Vanguard Node 19 Access Card, which the next step hands to Deidre Lux). Selecting the card closed the step and
/// left the card in the world, never in the inventory, so the next step could not be done. Live closed these steps on
/// picking the item up, with the item in the inventory. A Quests.json quest's dungeon copy now refuses the select and
/// completes on the pick-up; a terminal-rolled Find Item still completes on the select. A copy's QuestRewards.json
/// items are chain items: they are paid whatever the reward roll (5SLV's Omni-Tek Node Logs, handed in by 4YZ6), while
/// a rolled mission's items stay behind it. Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH) for the dungeon
/// generator; the reward table is written to a GameData override folder.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuestDungeonChainItemTests
{
    const string QuestId = "D90005101";
    const int CharacterId = 5151;
    const int ObjectiveInstance = 90005102;
    const int CardLowId = 248175;
    const int LogsLowId = 248773;
    const string RewardHash = "TR51";
    static readonly Vector3 CardAt = new(150f, 5f, 33f);

    static string? _overrideRoot;
    static string? _previousOverride;

    [ClassInitialize]
    public static void WriteTheRewardTable(TestContext context)
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        _overrideRoot = Path.Combine(Path.GetTempPath(), "aorebirth-chain-items-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_overrideRoot);
        // 5SLV's reward, as a chain item: the Omni-Tek Node Logs the next step hands in.
        File.WriteAllText(Path.Combine(_overrideRoot, QuestRewardTable.FileName),
            "{\"" + RewardHash + "\":{\"Entries\":[{\"Items\":[{\"Id\":" + LogsLowId + ",\"Name\":\"Omni-Tek Node Logs\"}]}]}}");
        // The dev GameData's Missions.json names NPC hashes its NpcTemplates lacks, which keeps the dungeon generator from
        // loading. The missions that name one are left out; none is used here.
        string missions = Path.Combine(root, "Missions", "Missions.json");
        if (File.Exists(missions))
        {
            JsonObject definitions = JsonNode.Parse(File.ReadAllText(missions), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
            })!.AsObject();
            string templates = File.ReadAllText(Path.Combine(root, "NpcTemplates.json"));
            foreach (string name in definitions.Select(pair => pair.Key).ToArray())
            {
                string definition = definitions[name]?.ToJsonString() ?? string.Empty;
                if (System.Text.RegularExpressions.Regex.Matches(definition, "\"([A-Z0-9]{4})\"")
                    .Any(hash => !templates.Contains("\"" + hash.Groups[1].Value + "\"", StringComparison.Ordinal)))
                    definitions.Remove(name);
            }
            Directory.CreateDirectory(Path.Combine(_overrideRoot, "Missions"));
            File.WriteAllText(Path.Combine(_overrideRoot, "Missions", "Missions.json"), definitions.ToJsonString());
        }
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrideRoot);
    }

    [ClassCleanup]
    public static void RemoveTheRewardTable()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        if (_overrideRoot != null && Directory.Exists(_overrideRoot))
            Directory.Delete(_overrideRoot, recursive: true);
    }

    /// <summary>IAPM as testers ran it: select the card, then double-click it.</summary>
    [TestMethod]
    public void AQuestsJsonFindItemStepClosesOnPickingTheItemUpNotOnSelectingIt()
    {
        using var rig = new Rig(questsJsonCopy: true);
        rig.Select();
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(0, rig.Earns, "selecting the card earns nothing");
        Assert.IsTrue(rig.Quest.IsActive && !rig.Quest.IsRewardPending, "the step stays open");
        Assert.IsTrue(rig.IsInWorld, "the card stays in the world to be picked up");
        Assert.IsFalse(rig.HoldsCard, "nothing is given on the select");

        rig.PickUp();
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns, "the pick-up earns the step once");
        Assert.IsTrue(rig.HoldsCard, "the card is in the inventory for the next step to hand in");
        Assert.AreEqual(1, rig.EarnGrants, "the card is stored with the earn");
        Assert.IsFalse(rig.IsInWorld, "the card left the world");
        Assert.IsTrue(rig.Quest.IsRewardPending, "the step is done");

        // A second double-click on the same tick, or after, gives no second card.
        rig.PickUp();
        rig.Settle();
        Assert.AreEqual(1, rig.Earns);
        Assert.AreEqual(1, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == CardLowId));
    }

    /// <summary>
    /// Filling the slot the card was to take, while its pick-up was still being stored, disconnected the player and undid
    /// everything not saved yet: a rollback at will (open a random container, dislike the result, roll it back).
    /// </summary>
    [TestMethod]
    public void FillingTheCardsSlotWhileItIsBeingStoredFailsNothing()
    {
        using var rig = new Rig(questsJsonCopy: true);
        rig.PickUp();
        Item filler = rig.FillFirstFreeSlot();
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.IsTrue(rig.HoldsCard);
        Assert.IsTrue(rig.Player.Inventory.Inventory.Content.Values.Contains(filler));
        Assert.AreEqual(IdentityType.OverflowWindow, (IdentityType)rig.EarnedRow!.ContainerType, "stored where no slot is");
        Assert.IsFalse(rig.IsInWorld);
    }

    /// <summary>Two double-clicks on one tick, before the first pick-up lands: one card, one earn.</summary>
    [TestMethod]
    public void TwoPickUpsOnOneTickGiveOneItem()
    {
        using var rig = new Rig(questsJsonCopy: true);
        rig.OnTick(() =>
        {
            rig.SendPickUp();
            rig.SendPickUp();
        });
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns);
        Assert.AreEqual(1, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == CardLowId));
    }

    /// <summary>
    /// Team request 223: a right click on the card (GenericCmd Use) was refused, and only a double-click took it. It picks
    /// the card up as the pick-up does, once however often it is sent.
    /// </summary>
    [TestMethod]
    public void UsingTheItemPicksItUpOnce()
    {
        using var rig = new Rig(questsJsonCopy: true);
        rig.OnTick(() =>
        {
            rig.SendUse();
            rig.SendUse();
            rig.SendPickUp();
        });
        rig.Settle();
        rig.OnTick(rig.SendUse);
        rig.Settle();

        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns);
        Assert.AreEqual(1, rig.EarnGrants);
        Assert.AreEqual(1, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == CardLowId));
        Assert.IsFalse(rig.IsInWorld);
        Assert.IsTrue(rig.Quest.IsRewardPending, "the step is done");
    }

    /// <summary>A terminal-rolled Find Item is not handed over by a Use: it still completes on the select alone.</summary>
    [TestMethod]
    public void UsingATerminalMissionsItemGivesNothing()
    {
        using var rig = new Rig(questsJsonCopy: false);
        rig.OnTick(rig.SendUse);
        rig.Settle();

        Assert.AreEqual(0, rig.Earns);
        Assert.IsFalse(rig.HoldsCard);
        Assert.IsTrue(rig.IsInWorld);
    }

    /// <summary>A terminal-rolled Find Item mission still completes on selecting its item, nothing picked up.</summary>
    [TestMethod]
    public void ATerminalFindItemMissionStillCompletesOnTheSelect()
    {
        using var rig = new Rig(questsJsonCopy: false);
        rig.Select();
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(1, rig.Earns);
        Assert.IsTrue(rig.Quest.IsRewardPending);
        Assert.IsFalse(rig.IsInWorld);
        Assert.IsFalse(rig.HoldsCard);
    }

    /// <summary>5SLV with nothing killed: the reward roll is lost, the chain item is paid anyway, its XP is not.</summary>
    [TestMethod]
    public void AQuestsJsonCopyPaysItsRewardItemsWhenTheRollIsLost()
    {
        using var rig = new Rig(questsJsonCopy: true);
        rig.PickUp();
        rig.Settle();
        Assert.AreEqual(1, rig.Earns);
        Assert.IsNotNull(rig.Roll, "the copy's XP is behind the roll, so it rolls");
        Assert.AreEqual("0", rig.Roll!.Split(':')[2], "nothing was killed: the roll is lost");

        rig.DeliverReward();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Completions);
        Assert.AreEqual(QuestState.Completed, rig.Quest.State);
        Assert.AreEqual(1, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == LogsLowId),
            "the Omni-Tek Node Logs come whatever the roll");
        Assert.AreEqual(1, rig.CompletionGrants, "the logs are stored with the reward");
        Assert.AreEqual(0L, rig.Player.Stats.GetOrZero(CharacterStat.XP), "the lost roll still takes the XP");

        // The delivery does not repeat.
        rig.DeliverReward();
        Assert.AreEqual(1, rig.Completions);
        Assert.AreEqual(1, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == LogsLowId));
    }

    /// <summary>A terminal-rolled mission's items stay behind its roll.</summary>
    [TestMethod]
    public void ARolledMissionsRewardItemsStayBehindALostRoll()
    {
        using var rig = new Rig(questsJsonCopy: false);
        rig.Select();
        rig.Settle();
        Assert.AreEqual(1, rig.Earns);
        Assert.AreEqual("0", rig.Roll!.Split(':')[2], "nothing was killed: the roll is lost");

        rig.DeliverReward();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(1, rig.Completions);
        Assert.AreEqual(QuestState.Completed, rig.Quest.State);
        Assert.AreEqual(0, rig.Player.Inventory.Inventory.Content.Count(pair => pair.Value.LowId == LogsLowId), "a lost roll pays no loot");
        Assert.AreEqual(0, rig.CompletionGrants);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal PlayerQuest Quest = null!;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        internal int Earns;
        internal int EarnGrants;
        internal int Completions;
        internal int CompletionGrants;
        readonly QuestDungeonPlayfield _world = Blank<QuestDungeonPlayfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Session _session = new();
        readonly MissionObjectiveItem _card;
        readonly Dictionary<string, MissionFlagData> _flags = new(StringComparer.Ordinal);
        readonly string _parametersJson;
        readonly string _definitionJson;
        bool _completed;

        internal Rig(bool questsJsonCopy)
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var layouts = new DungeonLayoutGenerator(data, Log);
            ResolvedDungeon? resolved = layouts.IsAvailable ? layouts.Resolve(null, 168, out _) : null;
            if (resolved == null)
            {
                Assert.Inconclusive("The runtime GameData at " + root + " cannot generate mission dungeons. " + Log.Problems);
                return;
            }

            var parameters = new QuestDungeonParameters
            {
                Seed = 1656684152, Quality = 168, MissionType = 2, EntranceInstance = -1073741024,
                DungeonPlayfield = QuestDungeonIds.FirstPlayfield + 151
            };
            Assert.IsTrue(layouts.ConfigureNewDungeon(parameters, resolved, true, 0, out string? problem), problem);
            Assert.IsNotNull(parameters.TokenReward, "the fixture's dungeon has a reward roll");
            parameters.ObjectiveNpc = null;
            parameters.ObjectiveItem = new MissionItemObjectiveBinding
            {
                QuestId = QuestId, OwnerId = CharacterId, IdentityType = (int)IdentityType.Terminal, Instance = ObjectiveInstance,
                LowId = CardLowId, HighId = CardLowId, Quality = 1, MissionType = 2
            };
            _parametersJson = parameters.ToJson();
            Assert.IsTrue(QuestDungeonParameters.TryParse(_parametersJson, out _), "The fixture's mission parameters must parse.");

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [parameters.DungeonPlayfield] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = parameters.DungeonPlayfield });
            Set(_world, "<QuestId>k__BackingField", QuestId);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(parameters.DungeonPlayfield, null);

            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            var rewards = new QuestRewardTable(data, Blank<HashItemMinter>(), Log);
            Assert.IsTrue(rewards.Has(RewardHash), "the override reward table is loaded");
            Quests = new QuestService(new QuestCatalog(data, Log), new Store(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>((method, _) => method.Name == nameof(ICharacterRepository.SaveOnlineCheckpoint)
                    ? true : throw new AssertFailedException("Unexpected character call " + method.Name)), Fake<IStatRepository>(), Log),
                rewards);
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton(Quests)
                .AddSingleton(new WorldSimulationAccess()).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, _items) { FirstName = "Bazzit" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            Player.Stats.Set(CharacterStat.Level, 168);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.QuestLog = new QuestLog();
            Player.EnterOnline(_session);
            _session.BindPlayer(Player);
            Player.Playfield = _world;
            Player.Position = new Vector3(CardAt.x + 1f, CardAt.y, CardAt.z);
            _registry.Register(Player);
            _players[CharacterId] = Player;

            // The copy as QuestDungeonService makes it: a Quests.json quest's keeps its hash; a rolled mission has none and
            // pays its own stored record.
            var template = new QuestTemplate
            {
                Hash = QuestId, Name = questsJsonCopy ? "Hackers Connection." : "Find an item (QL 168)", Action = QuestTemplate.FindItemAction,
                TemplateHash = questsJsonCopy ? "IAPM" : null,
                Reward = new ZoneEngine_New.Core.Quests.QuestReward
                {
                    Hash = questsJsonCopy ? RewardHash : string.Empty, Xp = 50000,
                    Records = questsJsonCopy ? null : [[new QuestRewardItem { Id = LogsLowId, HighId = LogsLowId, Quality = 1, Name = "Mission loot" }]]
                }
            };
            _definitionJson = JsonSerializer.Serialize(template, QuestTemplate.JsonOptions);
            _card = new MissionObjectiveItem(parameters.ObjectiveItem, _items.CreateTemplate(CardLowId, CardLowId, 1), Quests.TryCollectFindItem)
            {
                Playfield = _world, Position = CardAt
            };
            DateTime now = DateTime.UtcNow;
            OnTick(() =>
            {
                Quest = Quests.AdoptGenerated(Player, QuestId, template, now, now.AddDays(2), _parametersJson);
                Assert.IsTrue(_registry.TryRegister(_card));
                _locality.RegisterDynel(Player);
                _locality.RegisterDynel(_card);
                _locality.ActivatePlayerVisibility(Player);
            });
            Log.Reset();
        }

        internal bool IsInWorld => _registry.TryGet(_card.Identity, out Dynel? registered) && ReferenceEquals(registered, _card);

        internal MissionItemInstanceData? EarnedRow;

        /// <summary>Another item takes the first free slot, as looting it would.</summary>
        internal Item FillFirstFreeSlot()
        {
            Item filler = _items.CreateWithNewInstance(LogsLowId, LogsLowId, 1, ItemSource.Quest);
            OnTick(() =>
            {
                lock (Player.PersistenceGate)
                {
                    Assert.IsTrue(Player.Inventory.TryPlace(filler, out Container page, out int slot));
                    Player.Inventory.MarkDirty(filler, page, slot);
                }
            });
            return filler;
        }

        internal bool HoldsCard => Player.Inventory.Inventory.Content.Any(pair => pair.Value.LowId == CardLowId);

        /// <summary>The stored reward roll, or null when none was drawn.</summary>
        internal string? Roll => _flags.Where(pair => pair.Key.StartsWith("token-reward:", StringComparison.Ordinal)).Select(pair => pair.Value.Value).FirstOrDefault();

        /// <summary>The client's LookAt on the card (a left click), through the real handler.</summary>
        internal void Select()
            => OnTick(() => new LookAtMessageHandler().Handle(new LookAtMessage { Identity = Player.Identity, Target = _card.Identity }, _session));

        /// <summary>The client's pick-up of the card (a double-click), through the real handler.</summary>
        internal void PickUp() => OnTick(SendPickUp);

        internal void SendPickUp()
            => new ClientGetItemMessageHandler(Blank<InventoryActionService>())
                .Handle(new PickUpMessage { Identity = Player.Identity, Target = _card.Identity }, _session);

        /// <summary>The client's Use on the card (a right click), through the real handler.</summary>
        internal void SendUse()
            => new GenericCmdMessageHandler(Fake<IInventoryRepository>(), _items).Handle(new GenericCmdMessage
            {
                Identity = Player.Identity, Action = GenericCmdAction.Use, Count = 1, User = Player.Identity, Target = _card.Identity
            }, _session);

        /// <summary>The player's reward tick once the objective is earned, then the reward's own transaction.</summary>
        internal void DeliverReward()
        {
            OnTick(() => Quests.RetryPendingRewards(Player, force: true));
            Settle();
        }

        /// <summary>Lets every queued mission transaction run, then its result apply on the playfield's tick.</summary>
        internal void Settle()
        {
            for (int pass = 0; pass < 3; pass++)
            {
                _flush.HardFlush(Player);
                OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));
            }
        }

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        /// <summary>
        /// One stored mission row, as the database would hold it: once earned its progress is full and a second earn finds
        /// it already earned; once its reward is applied it is completed. Mission flags are kept, so the roll drawn at the
        /// earn is read at the delivery.
        /// </summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored() => new()
            {
                CharacterId = CharacterId, QuestId = QuestId, Source = (int)QuestSource.Generated,
                OwnerType = (int)QuestOwnerType.Character, OwnerId = CharacterId,
                State = (int)(_completed ? QuestState.Completed : QuestState.Active), Progress = Math.Min(Earns, 1), RequiredCount = 1,
                AssignedAtUtcTicks = Quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = _parametersJson,
                DefinitionJson = _definitionJson
            };

            ICompletionTransaction transaction = Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => CharacterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored(),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => Earn((CharacterQuestEarnRequest)args![0]!),
                nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest) => Complete((CharacterQuestCompletionRequest)args![0]!),
                nameof(IMissionDaoTransaction.GetFlag) => _flags.GetValueOrDefault((string)args![1]!),
                nameof(IMissionDaoTransaction.SaveFlag) => SaveFlag((MissionFlagData)args![1]!),
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            object? SaveFlag(MissionFlagData flag)
            {
                _flags[flag.FlagKey] = flag;
                return null;
            }
            CharacterQuestCompletionResult Earn(CharacterQuestEarnRequest request)
            {
                if (Earns > 0)
                    return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.AlreadyEarned, Quest = Stored() };
                Interlocked.Increment(ref Earns);
                EarnGrants += request.Grants?.Count ?? 0;
                EarnedRow = request.Grants?.FirstOrDefault();
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Earned, Quest = Stored() };
            }
            CharacterQuestCompletionResult Complete(CharacterQuestCompletionRequest request)
            {
                if (_completed)
                    return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.AlreadyApplied, Quest = Stored() };
                Interlocked.Increment(ref Completions);
                CompletionGrants += request.Grants?.Count ?? 0;
                _completed = true;
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Applied, Quest = Stored() };
            }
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

    sealed class Store : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No acceptance here.");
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
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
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
        int _next = 800000;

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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    /// <summary>The transaction the quest completion code casts the mission DAO's transaction to.</summary>
    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
    }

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
