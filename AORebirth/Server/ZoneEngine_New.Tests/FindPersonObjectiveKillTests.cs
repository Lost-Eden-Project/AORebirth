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

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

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
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Lost Eden: a Find Person ("Locate a person") target is an ordinary attackable NPC. A player who fought and killed it
/// instead of selecting it was left with a mission nothing could complete: the target was dead and only selecting it
/// earned the objective. Killing the bound target now earns it too, through the same single stored earn as selecting it,
/// so the two together never earn twice. Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FindPersonObjectiveKillTests
{
    const string QuestId = "D90000001";
    const int CharacterId = 4343;
    const int TargetInstance = 90000002;

    [TestMethod]
    public void KillingTheFindPersonTargetCompletesTheObjective()
    {
        using var rig = new Rig();
        rig.OnTick(() => rig.Quests.OnNpcKilled(rig.Target, [rig.Player]));
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns, "The kill stores the objective's earn once.");
        Assert.IsTrue(rig.Quest.IsRewardPending, "The mission shows its objective done and its reward due.");
    }

    /// <summary>The holder is link-dead but still in the dungeon when a teammate kills their target: it is earned.</summary>
    [TestMethod]
    public void AKillEarnsTheObjectiveForALinkDeadHolder()
    {
        using var rig = new Rig();
        rig.Player.EnterLinkDead(TimeSpan.FromMinutes(1));
        rig.OnTick(() => rig.Quests.OnNpcKilled(rig.Target, [rig.Player]));
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(1, rig.Earns);
        Assert.IsTrue(rig.Quest.IsRewardPending);
    }

    [TestMethod]
    public void SelectingTheTargetStillCompletesTheObjective()
    {
        using var rig = new Rig();
        rig.OnTick(() => rig.Quests.OnNpcTargeted(rig.Player, rig.Target));
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(1, rig.Earns);
        Assert.IsTrue(rig.Quest.IsRewardPending);
    }

    /// <summary>Selecting and then killing the target on the same tick, before the selection's earn lands: one earn.</summary>
    [TestMethod]
    public void SelectingThenKillingBeforeTheEarnLandsEarnsOnce()
    {
        using var rig = new Rig();
        rig.OnTick(() =>
        {
            rig.Quests.OnNpcTargeted(rig.Player, rig.Target);
            rig.Quests.OnNpcKilled(rig.Target, [rig.Player]);
        });
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns, "The second trigger finds the earn in flight and queues nothing.");
        Assert.IsTrue(rig.Quest.IsRewardPending);
    }

    /// <summary>Selected and earned, then killed (or killed and earned, then selected): nothing more is earned.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TheSecondTriggerAfterTheEarnLandedEarnsNothing(bool selectFirst)
    {
        using var rig = new Rig();
        void Select() => rig.Quests.OnNpcTargeted(rig.Player, rig.Target);
        void Kill() => rig.Quests.OnNpcKilled(rig.Target, [rig.Player]);
        rig.OnTick(selectFirst ? Select : Kill);
        rig.Settle();
        rig.OnTick(selectFirst ? Kill : Select);
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Earns);
    }

    [TestMethod]
    public void KillingAnotherNpcInTheDungeonEarnsNothing()
    {
        using var rig = new Rig();
        NpcCharacter other = rig.AddNpc(TargetInstance + 1);
        rig.OnTick(() => rig.Quests.OnNpcKilled(other, [rig.Player]));
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(0, rig.Earns);
        Assert.IsFalse(rig.Quest.IsRewardPending);
    }

    /// <summary>A player who does not hold the mission kills its target: the mission's owner earns nothing from it.</summary>
    [TestMethod]
    public void AnotherPlayerKillingTheTargetEarnsTheirNothing()
    {
        using var rig = new Rig();
        Player stranger = rig.AddPlayer(CharacterId + 1);
        rig.OnTick(() => rig.Quests.OnNpcKilled(rig.Target, [stranger]));
        rig.Settle();

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(0, rig.Earns);
        Assert.IsFalse(rig.Quest.IsRewardPending);
    }

    /// <summary>
    /// EXPLOIT: a mission boss whose killers all died or left before it fell was not remembered as dead, though its corpse
    /// could be looted, so the rebuilt dungeon brought it back for more. And a kill was stored only when the dungeon
    /// unloaded: a crash before that brought the boss back while its loot was already saved.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void ABossThatDiesWithNobodyPresentStaysDeadAndIsStoredWithinMoments()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        NpcCharacter boss = rig.AddNpc(90000010);
        kills.Bind(boss, DungeonKills.TeamBossSlot);

        rig.KillWithNobodyPresent(boss);

        Assert.IsTrue(kills.IsKilled(DungeonKills.TeamBossSlot), "the ledger has the kill");
        string stored = rig.AwaitStoredKills(kills);
        DungeonKills rebuilt = rig.NewKills(stored);
        Assert.IsTrue(rebuilt.IsKilled(DungeonKills.TeamBossSlot), "a dungeon rebuilt after a crash has no boss");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// EXPLOIT: kill quests advance for teammates anywhere in the dungeon, but one waiting at the entrance does not raise
    /// their own mission reward chance.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void AFarTeammateGetsTheQuestUpdateButNoRewardChance()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        Player near = rig.AddPlayer(CharacterId + 1), far = rig.AddPlayer(CharacterId + 2);
        rig.Team(rig.Player, near, far);
        PlayerQuest[] quests = [.. new[] { rig.Player, near, far }.Select(rig.HoldKillQuest)];
        far.Position = new Vector3(1000f, 5f, 33f);
        NpcCharacter mob = rig.AddNpc(90000011);
        kills.Bind(mob, "a:0");

        rig.OnTick(() =>
        {
            mob.Stats.Set(CharacterStat.Level, 20);
            mob.Stats.Set(CharacterStat.MaxHealth, 100);
            mob.Stats.Set(CharacterStat.Health, 100);
            mob.ApplyDamage(rig.Player, 100, default);
        });

        Assert.IsTrue(mob.IsDead, "fixture: it died");
        CollectionAssert.AreEqual(new[] { 1, 1, 1 }, quests.Select(q => q.Progress).ToArray());
        Assert.AreEqual(1, kills.Chance(CharacterId).Killed);
        Assert.AreEqual(1, kills.Chance(CharacterId + 1).Killed);
        Assert.AreEqual(0, kills.Chance(CharacterId + 2).Killed);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// EXPLOIT: one member's quests cannot be read (database failure). The kill is still recorded, so a rebuilt dungeon does
    /// not bring the NPC and its loot back, and the other member keeps their quest update and reward chance.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void OneMembersQuestFailureStillRecordsTheDungeonKill()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        Player broken = rig.AddPlayer(Store.UnreadableId);
        rig.Team(broken, rig.Player);
        PlayerQuest quest = rig.HoldKillQuest(rig.Player);
        broken.QuestLog = null;
        NpcCharacter mob = rig.AddNpc(90000012);
        kills.Bind(mob, "a:0");

        rig.OnTick(() =>
        {
            mob.Stats.Set(CharacterStat.Level, 20);
            mob.Stats.Set(CharacterStat.MaxHealth, 100);
            mob.Stats.Set(CharacterStat.Health, 100);
            mob.ApplyDamage(broken, 100, default);
        });

        Assert.IsTrue(mob.IsDead, "fixture: it died");
        Assert.IsTrue(kills.IsKilled("a:0"));
        Assert.AreEqual(1, quest.Progress);
        Assert.AreEqual(1, kills.Chance(CharacterId).Killed);
        StringAssert.Contains(rig.Log.Problems, "The database is unavailable.");
    }

    /// <summary>
    /// The mission's own target, dead without the holder's credit: recorded too, so that the one a rebuilt dungeon puts back
    /// (the mission could never be finished without it) knows its loot was already given.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void AnObjectiveThatDiesWithNobodyPresentIsRecorded()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        kills.Bind(rig.Target, DungeonKills.ObjectiveSlot);

        rig.KillWithNobodyPresent(rig.Target);

        Assert.IsTrue(kills.IsKilled(DungeonKills.ObjectiveSlot));
        Assert.IsFalse((bool)Get(rig.Target, "_spoilsForfeited"), "its loot is given this once");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// A guest with a copied key kills the target while the mission's holder is away: nobody earns it, and the mission could
    /// never be finished. The rebuilt dungeon puts the target back for the holder, without its loot.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void ATargetKilledByAGuestStandsAgainWithoutLoot()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        rig.World.BindObjectiveNpc(rig.Target);
        Assert.IsFalse((bool)Get(rig.Target, "_spoilsForfeited"), "the first one has its loot");
        Assert.IsTrue(kills.TryRecordKill(rig.Target, []));

        rig.NeedObjective();
        Assert.IsTrue(rig.World.ObjectiveNpcStands, "the mission can still be finished");
        NpcCharacter again = rig.AddNpc(90000040);
        rig.World.BindObjectiveNpc(again);
        Assert.IsTrue((bool)Get(again, "_spoilsForfeited"), "and its loot is not given twice");
        System.Reflection.PropertyInfo noXp = typeof(Character).GetProperty("HasNoXpFeature",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.IsFalse((bool)noXp.GetValue(rig.Target)!);
        Assert.IsTrue((bool)noXp.GetValue(again)!, "nor its XP and faction");
        Assert.IsTrue(kills.TryRecordKill(again, [CharacterId]), "the holder's own kill counts for them");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// A dungeon handed to another zone server leaves two copies of the ledger for a moment. Whichever writes last, both
    /// copies' kills are stored.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TwoCopiesOfTheLedgerNeverForgetEachOthersKills(bool newestFirst)
    {
        using var rig = Rig.ForKills();
        DungeonKills first = rig.TrackKills(), second = rig.NewKills(null);
        foreach ((DungeonKills kills, string slot, int id) in new[] { (first, DungeonKills.TeamBossSlot, 90000020), (second, "a:0", 90000021) })
        {
            NpcCharacter npc = rig.AddNpc(id);
            kills.Bind(npc, slot);
            Assert.IsTrue(kills.TryRecordKill(npc, [CharacterId]));
        }

        foreach (DungeonKills kills in newestFirst ? new[] { second, first } : [first, second])
            rig.Quests.SaveDungeonKills(kills);

        DungeonKills rebuilt = rig.NewKills(rig.StoredKills(first));
        Assert.IsTrue(rebuilt.IsKilled(DungeonKills.TeamBossSlot));
        Assert.IsTrue(rebuilt.IsKilled("a:0"));
        rebuilt.LoadCredit(CharacterId, rig.StoredCredit(first));
        Assert.AreEqual(2, rebuilt.Chance(CharacterId).Killed, "and the player's credit for both");
    }

    /// <summary>A kill made while an older checkpoint is being written is still unsaved afterwards.</summary>
    [TestMethod]
    public void AKillDuringASaveIsSavedNext()
    {
        using var rig = Rig.ForKills();
        DungeonKills kills = rig.TrackKills();
        NpcCharacter one = rig.AddNpc(90000030), two = rig.AddNpc(90000031);
        kills.Bind(one, DungeonKills.TeamBossSlot);
        kills.Bind(two, "a:0");
        Assert.IsTrue(kills.TryRecordKill(one, []));
        rig.WhileSaving = () => Assert.IsTrue(kills.TryRecordKill(two, []));

        rig.Quests.SaveDungeonKills(kills);

        Assert.IsTrue(kills.Dirty, "the second kill waits for the next save");
        rig.Quests.SaveDungeonKills(kills);
        Assert.IsFalse(kills.Dirty);
        Assert.IsTrue(rig.NewKills(rig.StoredKills(kills)).IsKilled("a:0"));
    }

    sealed class Rig : IDisposable
    {
        internal Action? WhileSaving;
        internal QuestDungeonPlayfield World => _world;

        /// <summary>As a rebuild finds it: the owner's mission is not done.</summary>
        internal void NeedObjective()
        {
            Set(_world, "_objectiveNpc", new MissionNpcObjectiveBinding());
            Set(_world, "_spawnNpcObjective", true);
        }

        readonly Dictionary<(int, string), string> _flags = new();
        ServiceProvider? _killServices;
        const long AssignedTicks = 638000000000000000;

        /// <summary>The dungeon's ledger, as its build registers it: the objective, a team boss and one spawn.</summary>
        internal DungeonKills NewKills(string? checkpoint)
        {
            var kills = new DungeonKills(CharacterId, QuestId, AssignedTicks, null, hasObjective: true, objectiveCounts: false, checkpoint);
            kills.RegisterSlot(DungeonKills.TeamBossSlot);
            kills.RegisterSlot("a:0");
            return kills;
        }

        readonly ZoneEngine_New.Core.Teams.TeamService _teams = new(null, () => DateTime.UtcNow, (_, action) => action());

        internal void Team(Player leader, params Player[] members)
        {
            foreach (Player player in members.Prepend(leader))
            {
                Playfield? here = player.Playfield;
                player.Playfield = null; // the bare playfield has no metadata for the LFT location
                _teams.AttachPlayer(player);
                player.Playfield = here;
            }
            foreach (Player member in members)
            {
                _teams.TryHandle(leader, new LostEden.Protocol.Messages.N3Messages.CharacterActionMessage
                {
                    Identity = leader.Identity, Action = CharacterActionType.TeamRequestInvite, Target = member.Identity
                });
                _teams.TryHandle(member, new LostEden.Protocol.Messages.N3Messages.CharacterActionMessage
                {
                    Identity = member.Identity, Action = CharacterActionType.TeamRequestReply, Target = leader.Identity, Parameter2 = 1
                });
                Assert.IsTrue(_teams.AreTeammates(leader, member), "fixture: the two are a team");
            }
        }

        /// <summary>A five-kill quest on the rig's NPCs, held under the dungeon's mission id.</summary>
        internal PlayerQuest HoldKillQuest(Player player)
        {
            var quest = new PlayerQuest
            {
                QuestId = QuestId, Source = QuestSource.Template, RequiredCount = 5, AssignedAtUtc = DateTime.UtcNow,
                Template = new QuestTemplate
                {
                    Hash = QuestId, Name = "Kill", Action = QuestTemplate.KillMultipleAction,
                    Objective = new QuestObjective { Npc = "BGMG", Count = 5 }
                }
            };
            player.QuestLog!.Quests[QuestId] = quest;
            return quest;
        }

        internal DungeonKills TrackKills()
        {
            DungeonKills kills = NewKills(null);
            Set(_world, "<Kills>k__BackingField", kills);
            _killServices = new ServiceCollection().AddSingleton(_registry).AddSingleton(new WorldSimulationAccess()).AddSingleton(Quests).AddSingleton(_teams)
                .AddSingleton(Fake<IGameData>((method, _) => method.ReturnType.IsValueType && method.ReturnType != typeof(void)
                    ? Activator.CreateInstance(method.ReturnType) : null))
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4582, null))
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton(new InventoryMoveService(Log, _flush, new InventoryActionService(new Persistence(), _flush, new KillIds(), Log)))
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _killServices);
            Set(_world, "_pendingStatRebases", new System.Collections.Concurrent.ConcurrentDictionary<Character, byte>());
            return kills;
        }

        /// <summary>The player hurts it and is gone from the dungeon; what is left of it dies to something else.</summary>
        internal void KillWithNobodyPresent(NpcCharacter npc) => OnTick(() =>
        {
            npc.Stats.Set(CharacterStat.Level, 20);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            npc.ApplyDamage(Player, 100, default);
            _registry.UnregisterExact(Player);
            npc.ApplyDamage(AddNpc(90000099), 5000, default);
            Assert.IsTrue(npc.IsDead, "fixture: it died");
        });

        internal string? StoredKills(DungeonKills kills) => Flag(CharacterId, "KillsFlag", kills);

        internal string? StoredCredit(DungeonKills kills) => Flag(CharacterId, "KillCreditFlag", kills);

        string? Flag(int character, string name, DungeonKills kills)
        {
            string key = (string)typeof(QuestService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!
                .Invoke(null, [kills.AssignedAtTicks])!;
            lock (_flags)
                return _flags.GetValueOrDefault((character, key));
        }

        internal string AwaitStoredKills(DungeonKills kills)
        {
            for (int wait = 0; wait < 100; wait++, Thread.Sleep(50))
                if (StoredKills(kills) is { } stored)
                    return stored;
            throw new AssertFailedException("The kill was never stored while the dungeon stayed loaded.");
        }

        MissionFlagData? ReadFlag(object?[] args)
        {
            var key = (MissionKeyData)args[0]!;
            lock (_flags)
                return _flags.TryGetValue((key.CharacterId, (string)args[1]!), out string? value)
                    ? new MissionFlagData { CharacterId = key.CharacterId, QuestId = key.QuestId, FlagKey = (string)args[1]!, Value = value } : null;
        }

        object? WriteFlag(object?[] args)
        {
            var key = (MissionKeyData)args[0]!;
            var flag = (MissionFlagData)args[1]!;
            lock (_flags)
                _flags[(key.CharacterId, flag.FlagKey)] = flag.Value;
            Action? during = WhileSaving;
            WhileSaving = null;
            during?.Invoke();
            return null;
        }

        sealed class KillIds : IItemInstanceIdAllocator
        {
            int _next = 990000;
            public int Allocate() => Interlocked.Increment(ref _next);
        }

        internal readonly Player Player;
        internal readonly NpcCharacter Target;
        internal PlayerQuest Quest = null!;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        internal int Earns;
        readonly QuestDungeonPlayfield _world = Blank<QuestDungeonPlayfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, Player> _players = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly string _parametersJson;

        /// <summary>A dungeon with its kill ledger and no mission of its own: needs no game data.</summary>
        internal static Rig ForKills() => new(System.IO.Path.GetTempPath());

        Rig(string emptyRoot)
        {
            _parametersJson = string.Empty;
            BuildWorld(QuestDungeonIds.FirstPlayfield + 100);
            Player = AddPlayer(CharacterId);
            Target = AddNpc(TargetInstance);
            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            _services = new ServiceCollection().BuildServiceProvider();
            Quests = new QuestService(new QuestCatalog(Fake<IGameData>((_, _) => emptyRoot), Log), new Store(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>(), Fake<IStatRepository>(), Log));
            Log.Reset();
        }

        void BuildWorld(int playfield)
        {
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [playfield] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = playfield });
            Set(_world, "<QuestId>k__BackingField", QuestId);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.None);
        }

        internal Rig()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var layouts = new DungeonLayoutGenerator(data, Log);
            ResolvedDungeon? resolved = layouts.IsAvailable ? layouts.Resolve(null, 18, out _) : null;
            if (resolved == null)
            {
                Assert.Inconclusive("The runtime GameData at " + root + " cannot generate mission dungeons. " + Log.Problems);
                return;
            }

            var parameters = new QuestDungeonParameters
            {
                Seed = 1656684152, Quality = 18, MissionType = 1, EntranceInstance = -1073741024,
                DungeonPlayfield = QuestDungeonIds.FirstPlayfield + 100
            };
            Assert.IsTrue(layouts.ConfigureNewDungeon(parameters, resolved, false, 0, out string? problem), problem);
            parameters.TokenReward = null;
            parameters.ObjectiveNpc = new MissionNpcObjectiveBinding
            {
                QuestId = QuestId, OwnerId = CharacterId, Instance = TargetInstance, NpcHash = "BGMG", Quality = 22,
                RoomIndex = 12, X = 152.2f, Y = 5f, Z = 33.2f, MissionType = 1
            };
            _parametersJson = parameters.ToJson();
            Assert.IsTrue(QuestDungeonParameters.TryParse(_parametersJson, out _), "The fixture's mission parameters must parse.");

            BuildWorld(parameters.DungeonPlayfield);
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(new WorldSimulationAccess()).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            Player = AddPlayer(CharacterId);
            Target = AddNpc(TargetInstance);

            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            Quests = new QuestService(new QuestCatalog(data, Log), new Store(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>(), Fake<IStatRepository>(), Log));
            var template = new QuestTemplate { Hash = QuestId, Name = "Locate a person (QL 18)", Action = QuestTemplate.TargetNpcAction };
            template.Objective.Npc = "BGMG";
            DateTime now = DateTime.UtcNow;
            OnTick(() => Quest = Quests.AdoptGenerated(Player, QuestId, template, now, now.AddDays(2), _parametersJson));
            Log.Reset();
        }

        internal Player AddPlayer(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = "Seeker" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 23);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            player.Playfield = _world;
            player.Position = new Vector3(150f, 5f, 33f);
            _registry.Register(player);
            _players[id] = player;
            return player;
        }

        internal NpcCharacter AddNpc(int instance)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, _items)
            {
                Name = "Slimefang Banescale", Playfield = _world, Position = new Vector3(152.2f, 5f, 33.2f), SpawnHash = "BGMG"
            };
            _registry.Register(npc);
            return npc;
        }

        /// <summary>Lets every queued mission transaction run, then its result apply on the playfield's tick.</summary>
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

        /// <summary>
        /// One stored mission row, read as the database would hold it: once earned, its progress is full, so a second
        /// earn transaction finds the objective no longer collectible.
        /// </summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored() => new()
            {
                CharacterId = CharacterId, QuestId = QuestId, Source = (int)QuestSource.Generated,
                OwnerType = (int)QuestOwnerType.Character, OwnerId = CharacterId,
                State = (int)QuestState.Active, Progress = Math.Min(Earns, 1), RequiredCount = 1,
                AssignedAtUtcTicks = Quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = _parametersJson,
                DefinitionJson = "{}"
            };

            ICompletionTransaction transaction = Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => CharacterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored(),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => Earn(),
                nameof(IMissionDaoTransaction.GetFlag) => ReadFlag(args!),
                nameof(IMissionDaoTransaction.SaveFlag) => WriteFlag(args!),
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            CharacterQuestCompletionResult Earn()
            {
                Interlocked.Increment(ref Earns);
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Earned, Quest = Stored() };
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
            _killServices?.Dispose();
            _services.Dispose();
        }
    }

    sealed class Store : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No acceptance here.");
        internal const int UnreadableId = CharacterId + 9;
        public IList<CharacterQuestRow> Load(int characterId)
            => characterId == UnreadableId ? throw new InvalidOperationException("The database is unavailable.") : [];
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
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();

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
