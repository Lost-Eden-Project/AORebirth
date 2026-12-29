namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Modules;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// Lost Eden 2026-12-05 (team request #92, Muddy Dryad): the players who dealt 20% of the damage died or reclaimed
/// before the kill, and the living player who finished it got no XP and no kill-quest credit, because the kill credit was
/// chosen first among all damagers and only then thinned to the players still there. It is now chosen among the players
/// alive and on the playfield at the kill. The credited list checked here is the list kill quests advance for
/// (<c>AdvanceKillQuests</c>) and the one the NpcKilled module event carries. Runs the real path: hash spawn, each
/// player's hits, the qualifier's death by the NPC's hit, the NPC's death.
/// </summary>
[TestClass]
public sealed class KillCreditDeadQualifierTests
{
    const string MobHash = "DRYX";
    const int MobLevel = 10;
    /// <summary>The fixture kill's worth: its level's KillAward (200) and its XP stat (500).</summary>
    const int KillPool = 700;
    const int Qualifier = 1;
    const int Finisher = 2;
    const int Bystander = 3;

    [TestMethod]
    public void AQualifierWhoDiedBeforeTheKillLeavesTheCreditToTheLivingFighter()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90), "The qualifier's hits leave the NPC alive.");
        Assert.IsTrue(qualifier.ApplyDamage(mob, qualifier.Stats.GetOrZero(CharacterStat.Health), HitType.Normal),
            "The NPC kills the qualifier.");
        Assert.IsTrue(qualifier.IsDead);

        int before = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10), "The finisher's 10% kills the NPC.");

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob), "The living fighter gets the kill credit.");
        Assert.IsTrue(Xp(finisher) > before, "The living fighter gets the kill XP.");
    }

    [TestMethod]
    public void AQualifierWhoLeftThePlayfieldBeforeTheKillLeavesTheCreditToTheLivingFighter()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        // Reclaimed to another playfield: no longer in this one's registry.
        world.Registry.Unregister(qualifier.Identity);

        int before = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10));

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob));
        Assert.IsTrue(Xp(finisher) > before);
    }

    /// <summary>A living qualifier keeps the credit to themselves: a player under the bar earns nothing extra.</summary>
    [TestMethod]
    public void ALivingQualifierStillHoldsTheCreditAlone()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        int qualifierBefore = Xp(qualifier);
        int finisherBefore = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10));

        CollectionAssert.AreEqual(new[] { Qualifier }, world.Credited(mob));
        Assert.IsTrue(Xp(qualifier) > qualifierBefore);
        Assert.AreEqual(finisherBefore, Xp(finisher), "Under the bar with the qualifier still there: no XP.");
    }

    /// <summary>
    /// With the qualifier gone and two living players under the bar, the credit goes to the one who did more, as when
    /// nobody reached the bar: the absent qualifier's damage is never handed to everyone present.
    /// </summary>
    [TestMethod]
    public void WithTheQualifierDeadOnlyThePresentPlayerWithTheMostDamageGetsTheCredit()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);
        Player bystander = world.Player(Bystander);

        Assert.IsFalse(world.Hit(qualifier, mob, 80));
        Assert.IsFalse(world.Hit(bystander, mob, 5));
        Assert.IsTrue(qualifier.ApplyDamage(mob, qualifier.Stats.GetOrZero(CharacterStat.Health), HitType.Normal));

        int bystanderBefore = Xp(bystander);
        Assert.IsTrue(world.Hit(finisher, mob, 15));

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob));
        Assert.AreEqual(bystanderBefore, Xp(bystander), "The smaller damager gets nothing.");
    }

    /// <summary>
    /// EXPLOIT: a strong helper outside the team did most of the damage and stepped away before the kill, and the one they
    /// helped was paid the whole kill. It pays what it would have with the helper there.
    /// </summary>
    [TestMethod]
    [DataRow(60, 40)]
    [DataRow(90, 10)]
    public void AHelperWhoStepsAwayTakesTheirShareOfTheKillXpWithThem(int helped, int own)
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player finisher = world.Player(Finisher);
        int start = Xp(finisher);
        NpcCharacter mob = world.Spawn(MobHash);
        Player helper = world.Player(Qualifier);
        Assert.IsFalse(world.Hit(helper, mob, helped));
        world.Registry.Unregister(helper.Identity);
        Assert.IsTrue(world.Hit(finisher, mob, own));

        Assert.AreEqual(KillPool * own / 100, Xp(finisher) - start);
    }

    /// <summary>A helper under the 20% bar never had a share, there or not.</summary>
    [TestMethod]
    public void ASmallHelperWhoStepsAwayCostsNothing()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player finisher = world.Player(Finisher);
        int start = Xp(finisher);
        NpcCharacter mob = world.Spawn(MobHash);
        Player helper = world.Player(Qualifier);
        Assert.IsFalse(world.Hit(helper, mob, 15));
        world.Registry.Unregister(helper.Identity);
        Assert.IsTrue(world.Hit(finisher, mob, 85));

        Assert.AreEqual(KillPool, Xp(finisher) - start);
    }

    /// <summary>
    /// A teammate's damage stays with the team when they leave: dead, on another playfield, or logged out (which takes them
    /// out of the team). EXPLOIT: one too high to share XP with the member they helped is not worked around by stepping away.
    /// </summary>
    [TestMethod]
    [DataRow("dead", MobLevel, KillPool)]
    [DataRow("zoned", MobLevel, KillPool)]
    [DataRow("logged out", MobLevel, KillPool)]
    [DataRow("dead", 60, 0)]
    [DataRow("zoned", 60, 0)]
    [DataRow("logged out", 60, 0)]
    public void ATeammateWhoIsGoneAtTheKillCountsAsIfThere(string how, int level, int expected)
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player finisher = world.Player(Finisher);
        Player mate = world.Player(Qualifier);
        world.Team(finisher, mate);
        mate.Stats.Set(CharacterStat.Level, level, StatDetail.Base);
        NpcCharacter mob = world.Spawn(MobHash);
        int start = Xp(finisher);

        Assert.IsFalse(world.Hit(mate, mob, 90));
        if (how == "dead")
            Assert.IsTrue(mate.ApplyDamage(mob, mate.Stats.GetOrZero(CharacterStat.Health), HitType.Normal));
        else
            world.Registry.Unregister(mate.Identity);
        if (how == "logged out")
            world.Teams.DetachPlayer(mate);
        Assert.IsTrue(world.Hit(finisher, mob, 10));

        Assert.AreEqual(expected, Xp(finisher) - start);
    }

    /// <summary>Helpers who each stay under the 20% bar are judged by what they did together.</summary>
    [TestMethod]
    public void SeveralSmallHelpersTooHighToShareCountTogether()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player finisher = world.Player(Finisher);
        Player[] helpers = [world.Player(Qualifier), world.Player(Bystander), world.Player(4), world.Player(5)];
        world.Team(finisher, helpers);
        NpcCharacter mob = world.Spawn(MobHash);
        int start = Xp(finisher);
        foreach (Player helper in helpers)
        {
            helper.Stats.Set(CharacterStat.Level, 60, StatDetail.Base);
            Assert.IsFalse(world.Hit(helper, mob, 19));
            world.Registry.Unregister(helper.Identity);
        }
        Assert.IsTrue(world.Hit(finisher, mob, 24));

        Assert.AreEqual(0, Xp(finisher) - start);
    }

    /// <summary>A gone teammate's damage stays with their team when another member has since joined a rival one.</summary>
    [TestMethod]
    public void AGoneTeammatesDamageDoesNotFollowAMemberToAnotherTeam()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player gone = world.Player(Qualifier), leaver = world.Player(Finisher), loyal = world.Player(Bystander), rival = world.Player(4);
        world.Team(loyal, gone, leaver);
        NpcCharacter mob = world.Spawn(MobHash);
        int start = Xp(loyal), rivalStart = Xp(rival) + Xp(leaver);
        Assert.IsFalse(world.Hit(leaver, mob, 1));
        Assert.IsFalse(world.Hit(gone, mob, 70));
        world.Registry.Unregister(gone.Identity);
        world.Teams.DetachPlayer(leaver);
        world.Team(rival, leaver);
        Assert.IsFalse(world.Hit(rival, mob, 10));
        Assert.IsTrue(world.Hit(loyal, mob, 19));

        Assert.AreEqual(KillPool, Xp(loyal) - start);
        Assert.AreEqual(rivalStart, Xp(rival) + Xp(leaver));
    }

    /// <summary>Every damager dead or gone at the kill: nobody is credited, and nothing throws.</summary>
    [TestMethod]
    public void NobodyPresentAtTheKillCreditsNobody()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        world.Registry.Unregister(qualifier.Identity);
        Assert.IsTrue(mob.ApplyDamage(mob, mob.Stats.GetOrZero(CharacterStat.Health), HitType.Normal), "The NPC dies to its own effect.");

        Assert.AreEqual(0, world.Credited(mob).Length);
    }

    /// <summary>
    /// A kill quest advances once, and is stored, for every living teammate on the playfield however far from the kill they
    /// stand; the kill XP keeps its range. Both teammates hit the mob here, so the far one is reached twice.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void AKillAdvancesTheQuestOfATeammateAcrossThePlayfieldOnce()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), far = world.Player(Qualifier);
        world.Team(killer, far);
        PlayerQuest own = world.GiveKillQuest(killer), shared = world.GiveKillQuest(far);
        NpcCharacter mob = world.Spawn(MobHash);
        Assert.IsFalse(world.Hit(far, mob, 40));
        far.Position = new(3000, 5, 3000);
        Assert.IsTrue(world.Hit(killer, mob, 60));

        Assert.AreEqual(1, own.Progress);
        Assert.AreEqual(1, shared.Progress);
        CollectionAssert.AreEquivalent(new[] { (Finisher, 1), (Qualifier, 1) }, world.AwaitSavedProgress(2));
    }

    /// <summary>A far teammate who did nothing gets the quest update but no kill XP.</summary>
    [TestMethod]
    public void AFarIdleTeammateGetsTheQuestUpdateButNoXp()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), far = world.Player(Qualifier);
        world.Team(killer, far);
        world.GiveKillQuest(killer);
        PlayerQuest shared = world.GiveKillQuest(far);
        far.Position = new(3000, 5, 3000);
        int before = Xp(far);
        Assert.IsTrue(world.Hit(killer, world.Spawn(MobHash), 100));

        Assert.AreEqual(1, shared.Progress);
        Assert.AreEqual(before, Xp(far));
    }

    /// <summary>Strangers, dead teammates and teammates on another playfield get nothing from the kill.</summary>
    [TestMethod]
    [DataRow("stranger")]
    [DataRow("dead")]
    [DataRow("zoned")]
    public void OnlyLivingTeammatesOnThePlayfieldGetTheQuestUpdate(string how)
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), other = world.Player(Qualifier);
        if (how != "stranger")
            world.Team(killer, other);
        PlayerQuest own = world.GiveKillQuest(killer), theirs = world.GiveKillQuest(other);
        NpcCharacter mob = world.Spawn(MobHash);
        if (how == "dead")
            Assert.IsTrue(other.ApplyDamage(mob, other.Stats.GetOrZero(CharacterStat.Health), HitType.Normal));
        else if (how == "zoned")
            world.Registry.Unregister(other.Identity);
        Assert.IsTrue(world.Hit(killer, mob, 100));

        Assert.AreEqual(1, own.Progress);
        Assert.AreEqual(0, theirs.Progress);
    }

    /// <summary>The last kill, made far away, pays a teammate their reward exactly once.</summary>
    [TestMethod]
    [Timeout(30000)]
    public void AFarTeammatesLastKillPaysOnce()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), far = world.Player(Qualifier);
        world.Team(killer, far);
        PlayerQuest quest = world.GiveKillQuest(far, progress: 4);
        far.Position = new(3000, 5, 3000);
        Assert.IsTrue(world.Hit(killer, world.Spawn(MobHash), 100));
        world.Quests.RetryPendingRewards(far, force: true);
        world.Flush.HardFlush(far);

        Assert.AreEqual(QuestState.Completed, quest.State);
        Assert.AreEqual(World.RewardCredits, Cash(far));
        Assert.AreEqual((1, 1), (world.Earns, world.Payments));
        Assert.IsFalse(far.IsPersistenceQuarantined);
    }

    /// <summary>
    /// A link-dead teammate whose character is still in the world finishes the quest: it is stored as earned at once and
    /// pays exactly once, whether they reconnect to that character or time out and log in again.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    [DataRow(true)]
    [DataRow(false)]
    public void ALinkDeadTeammatesLastKillIsStoredAndPaysOnceWhenTheyReturn(bool reconnects)
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), dropped = world.Player(Qualifier);
        world.Team(killer, dropped);
        PlayerQuest quest = world.GiveKillQuest(dropped, progress: 4);
        dropped.EnterLinkDead(TimeSpan.FromMinutes(1));
        Assert.IsTrue(world.Hit(killer, world.Spawn(MobHash), 100));
        world.Flush.HardFlush(dropped);

        Assert.AreEqual(5, world.StoredProgress, "The finished quest is stored while they are still link-dead.");
        Assert.AreEqual((1, 0), (world.Earns, world.Payments), "Nothing is paid without a client.");
        Assert.AreEqual(0, Cash(dropped));

        Player back = dropped;
        if (!reconnects)
        {
            world.Registry.Unregister(dropped.Identity);
            back = world.Player(Qualifier);
            quest = world.GiveKillQuest(back, progress: world.StoredProgress, assigned: quest.AssignedAtUtc);
        }
        back.EnterOnline(new Session());
        world.Quests.RetryPendingRewards(back, force: true);
        world.Quests.RetryPendingRewards(back, force: true);
        world.Flush.HardFlush(back);

        Assert.AreEqual(QuestState.Completed, quest.State);
        Assert.AreEqual(World.RewardCredits, Cash(back));
        Assert.AreEqual((1, 1), (world.Earns, world.Payments));
        Assert.IsFalse(back.IsPersistenceQuarantined);
    }

    /// <summary>
    /// The killer's quests cannot be read (database failure): their teammate still gets the kill, once, and the NPC's
    /// death still runs to its end.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public void OnePlayersQuestFailureCostsNobodyElseTheKill()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), mate = world.Player(Qualifier);
        world.Team(killer, mate);
        PlayerQuest quest = world.GiveKillQuest(mate);
        killer.QuestLog = null;
        NpcCharacter mob = world.Spawn(MobHash);
        Assert.IsTrue(world.Hit(killer, mob, 100));

        Assert.IsNull(killer.QuestLog, "fixture: the killer's quests failed to load");
        Assert.AreEqual(1, quest.Progress);
        CollectionAssert.AreEqual(new[] { (Qualifier, 1) }, world.AwaitSavedProgress(1));
        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob));
    }

    /// <summary>A link-dead teammate whose character has left the world gets nothing from a later kill.</summary>
    [TestMethod]
    public void ALinkDeadTeammateWhoDespawnedGetsNothing()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        Player killer = world.Player(Finisher), dropped = world.Player(Qualifier);
        world.Team(killer, dropped);
        world.GiveKillQuest(dropped, progress: 4);
        dropped.EnterLinkDead(TimeSpan.Zero);
        world.Registry.Unregister(dropped.Identity);
        Assert.IsTrue(world.Hit(killer, world.Spawn(MobHash), 100));
        world.Flush.HardFlush(dropped);

        Assert.AreEqual((4, 0, 0), (world.StoredProgress, world.Earns, world.Payments));
    }

    static int Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash);

    static int Xp(Player player) => player.Stats.GetOrZero(CharacterStat.XP);

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    sealed class Content : IDisposable
    {
        internal const int PlayfieldId = 668;
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-kill-credit-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            string spawns = Path.Combine(Root, "Playfields", PlayfieldId.ToString(), "Spawns.json");
            Directory.CreateDirectory(Path.GetDirectoryName(spawns)!);
            // A level 10 Clan mob with 100 health, so each hit's damage is its share in percent.
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"" + MobHash + "\":{\"Templates\":[{\"Name\":\"Dryad fixture\",\"Level\":" + MobLevel + ",\"Stats\":{\"54\":"
                + MobLevel + ",\"33\":1,\"455\":1,\"52\":500,\"1\":100,\"27\":100}}]},"
                + "\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(Root, MonsterCombatRulesCatalog.FileName), "{}");
            File.WriteAllText(Path.Combine(Root, GameDataPaths.XpFileName), XpRows());
            File.WriteAllText(spawns, JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1,
                PlayfieldId = PlayfieldId,
                Spawns =
                [
                    new PlayfieldSpawnEntry
                    {
                        HashText = MobHash, Position = [5, 5, 6], Radius = 0, MinLevel = MobLevel, MaxLevel = MobLevel,
                        RespawnChance = 100, RespawnTime = 600
                    }
                ]
            }));
        }

        static string XpRows()
        {
            var json = new StringBuilder("{ \"NoKillXpFamilies\": [ { \"Family\": 0 } ]");
            for (int level = 1; level <= 40; level++)
                json.Append(", \"").Append(level).Append("\": { \"KillAward\": ").Append(100 + level * 10)
                    .Append(", \"NextLevelXp\": 1000000, \"XPKillRange\": 5 }");
            return json.Append(" }").ToString();
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>A playfield with only what hash spawning and a kill need, as <c>GuardNoKillXpTests</c> builds one.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Dictionary<int, int[]> _credited = new();

        readonly Dictionary<int, Player> _players = new();
        readonly RecordingStore _store = (RecordingStore)DispatchProxy.Create<ICharacterQuestStore, RecordingStore>();

        internal const int RewardCredits = 500;
        internal InventoryFlushService Flush { get; }
        internal QuestService Quests { get; }
        internal int Earns, Payments, StoredProgress;
        PlayerQuest _given = null!;
        QuestState _storedState = QuestState.Active;

        /// <summary>The stored row of the last quest given, earned and paid as the database does it.</summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored(int character) => new()
            {
                CharacterId = character, QuestId = _given.QuestId, Source = (int)_given.Source, State = (int)_storedState,
                Progress = StoredProgress, RequiredCount = _given.RequiredCount, AssignedAtUtcTicks = _given.AssignedAtUtc.Ticks
            };
            return HandlerProxy.Create<IMissionDao>((method, args) =>
            {
                int character = (int)args[0]!;
                var transaction = HandlerProxy.Create<ICompletionTransaction>((call, _) =>
                {
                    CharacterQuestCompletionStatus status;
                    switch (call.Name)
                    {
                        case nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest):
                            return Stored(character);
                        case nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest):
                            bool held = StoredProgress >= _given.RequiredCount;
                            status = held ? CharacterQuestCompletionStatus.AlreadyEarned : CharacterQuestCompletionStatus.Earned;
                            if (!held)
                                Earns++;
                            StoredProgress = _given.RequiredCount;
                            break;
                        case nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest):
                            status = _storedState == QuestState.Active
                                ? CharacterQuestCompletionStatus.Applied : CharacterQuestCompletionStatus.AlreadyApplied;
                            if (_storedState == QuestState.Active)
                                Payments++;
                            _storedState = QuestState.Completed;
                            break;
                        default:
                            throw new AssertFailedException("Unexpected mission transaction call " + call.Name);
                    }
                    return new CharacterQuestCompletionResult { Status = status, Quest = Stored(character) };
                });
                return ((Delegate)args[^1]!).DynamicInvoke(transaction);
            });
        }

        internal PlayerQuest GiveKillQuest(Player player, int progress = 0, DateTime? assigned = null)
        {
            var quest = new PlayerQuest
            {
                QuestId = "KILQ", Source = QuestSource.Template, RequiredCount = 5, Progress = progress,
                AssignedAtUtc = assigned ?? DateTime.UtcNow,
                Template = new QuestTemplate
                {
                    Hash = "KILQ", Name = "Kill dryads", Action = QuestTemplate.KillMultipleAction,
                    Objective = new QuestObjective { Npc = MobHash, Count = 5 }, Reward = new ZoneEngine_New.Core.Quests.QuestReward { Credits = RewardCredits }
                }
            };
            player.QuestLog!.Quests[quest.QuestId] = quest;
            _given = quest;
            StoredProgress = progress;
            return quest;
        }

        /// <summary>Each stored (character, progress), once the write-behind lanes wrote <paramref name="count"/> of them.</summary>
        internal (int, int)[] AwaitSavedProgress(int count)
        {
            SpinWait.SpinUntil(() => _store.Saved.Count >= count, 10000);
            return _store.Saved.ToArray();
        }

        internal World(string root)
        {
            const int id = Content.PlayfieldId;
            var settings = new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = id });
            Field(Playfield, "<ResourceId>k__BackingField", id);
            Field(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Data = new GameDataStore(new Logger(), null, root);
            Locality = new PlayfieldLocality(id, Data.GetPlayfieldMetaData(id));
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, _items);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, _items, catalog, Data);
            var events = new ZoneModuleEvents(new Logger());
            events.NpcKilled.Add("kill-credit-test", killed => _credited[killed.NpcInstance] = killed.CreditedPlayers.ToArray());
            Flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(),
                NullProxy<ICharacterCoalesceCommit>.Create(), new Logger());
            Quests = new QuestService(new QuestCatalog(Data, new Logger()), (ICharacterQuestStore)(object)_store, _items, Flush, new Logger(),
                MissionDao(), new CharacterSnapshotService(HandlerProxy.Create<ICharacterRepository>((_, _) => true),
                    NullProxy<IStatRepository>.Create(), new Logger()));
            _services = new ServiceCollection().AddSingleton(Quests)
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(catalog).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings).AddSingleton(events)
                .AddSingleton(new NoKillXpFamilyCatalog(root, [0])).AddSingleton(Teams)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            var spawns = new SpawnService(_services, Registry, new Logger(), Playfield, Blank<PlayfieldManager>(),
                Data, _items, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal TeamService Teams { get; } = new(null, () => DateTime.UtcNow, (_, action) => action());

        internal void Team(Player leader, params Player[] members)
        {
            foreach (Player player in members.Prepend(leader))
            {
                Playfield? here = player.Playfield;
                player.Playfield = null; // the bare playfield has no metadata for the LFT location
                player.EnterOnline(new Session());
                Teams.AttachPlayer(player);
                player.Playfield = here;
            }
            foreach (Player member in members)
            {
                Teams.TryHandle(leader, new CharacterActionMessage
                {
                    Identity = leader.Identity, Action = CharacterActionType.TeamRequestInvite, Target = member.Identity
                });
                Teams.TryHandle(member, new CharacterActionMessage
                {
                    Identity = member.Identity, Action = CharacterActionType.TeamRequestReply, Target = leader.Identity, Parameter2 = 1
                });
                Assert.IsTrue(Teams.AreTeammates(leader, member), "the two are a team");
            }
        }
        internal PlayfieldLocality Locality { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }

        /// <summary>Wakes the hash's spawn point the way a player nearing it does and returns the NPC it spawned.</summary>
        internal NpcCharacter Spawn(string hash)
        {
            var points = (List<HashSpawnPoint>)typeof(HashSpawnSystem)
                .GetField("_allPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(System)!;
            HashSpawnPoint point = points.Single(p => p.HashText == hash);
            for (int i = 0; i < 4 && point.MemberCount == 0; i++)
                typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(System, [point.CellId]);
            return point.MembersSnapshot().OfType<NpcCharacter>().Single();
        }

        /// <summary>A Neutral level 10 player on this playfield, next to the spawn.</summary>
        internal Player Player(int instance)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new Logger(), _items)
            {
                FirstName = "Fighter" + instance, Playfield = Playfield, Position = new(4, 5, 7)
            };
            player.Stats.Set(CharacterStat.Side, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, MobLevel, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
            player.Inventory.Apply(new CharacterHydrationResult(), instance, _items);
            player.QuestLog = new QuestLog();
            Registry.Register(player);
            _players[instance] = player;
            return player;
        }

        /// <summary>The player's hit for <paramref name="damage"/>: true when it killed the NPC.</summary>
        internal bool Hit(Player player, NpcCharacter npc, int damage) => npc.ApplyDamage(player, damage, HitType.Normal);

        /// <summary>The players the NPC's death credited, in the NpcKilled event (empty when it raised none).</summary>
        internal int[] Credited(NpcCharacter npc) => _credited.GetValueOrDefault(npc.Identity.Instance) ?? [];

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
    }

    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
    }

    public class HandlerProxy : DispatchProxy
    {
        Func<MethodInfo, object?[], object?> _handler = null!;

        internal static T Create<T>(Func<MethodInfo, object?[], object?> handler) where T : class
        {
            T proxy = DispatchProxy.Create<T, HandlerProxy>();
            ((HandlerProxy)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!, args ?? []);
    }

    class RecordingStore : DispatchProxy
    {
        internal ConcurrentQueue<(int, int)> Saved { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ICharacterQuestStore.Load))
                throw new InvalidOperationException("The database is unavailable.");
            if (targetMethod?.Name != nameof(ICharacterQuestStore.Save))
                throw new AssertFailedException("Unexpected quest store call " + targetMethod?.Name);
            var row = (CharacterQuestRow)args![0]!;
            Saved.Enqueue((row.CharacterId, row.Progress));
            return null;
        }
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but these NPCs never use.</summary>
    class NullProxy<T> : DispatchProxy where T : class
    {
        internal static T Create() => DispatchProxy.Create<T, NullProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? returnType = targetMethod?.ReturnType;
            return returnType == null || returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
        }
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, AORebirth.Core.Vector.Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Catalog : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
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
}
