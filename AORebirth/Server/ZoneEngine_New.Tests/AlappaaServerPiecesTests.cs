namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Knubot;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Anticipating Six's Alappaa errand (live capture 2026-11-27, team request #73): one step's completion gives two steps
/// (J8XK gives SRCQ and J7X8), Bane of Ice used on the Pulsating Ice Obelisk reaches the obelisk's script (NpcSay), a
/// Knubot dialog can tell a teamed player from a lone one (InTeam), Penumbra's terminal takes each team into its own copy
/// of Alappaa and nobody alone (PlayfieldRules.json), and an escort's ambush adds go for the escorted NPC
/// (SpawnNpc AttackOwner), and the Old Man attacks her when she reaches him (AttackNpc, team request #84).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AlappaaServerPiecesTests
{
    // ----------------------------------------------------------------------------------------------------------------
    // One completion, several next steps
    // ----------------------------------------------------------------------------------------------------------------

    const string Rogues = "TJ8X";
    const string Frozen = "TSRC";
    const string Glacial = "TJ7X";
    const string FrozenReturn = "T93Q";
    const string GlacialReturn = "T96Q";

    static void AddSpinetoothChain(KnubotDungeonQuestGateTests.Rig rig)
    {
        rig.AddTemplate(new QuestTemplate
        {
            Hash = Rogues, Name = "Kill Three Predator Rogues", Action = QuestTemplate.KillOneAction,
            NextStep = Glacial, NextSteps = [Frozen]
        });
        rig.AddTemplate(new QuestTemplate { Hash = Frozen, Name = "Kill the Frozen Spinetooths", Action = QuestTemplate.KillOneAction, NextStep = FrozenReturn });
        rig.AddTemplate(new QuestTemplate { Hash = Glacial, Name = "Kill the Glacial Spinetooths", Action = QuestTemplate.KillOneAction, NextStep = GlacialReturn });
        rig.AddTemplate(new QuestTemplate { Hash = FrozenReturn, Name = "Return to the old man.", Action = QuestTemplate.KillOneAction });
        rig.AddTemplate(new QuestTemplate { Hash = GlacialReturn, Name = "Return to the old man.", Action = QuestTemplate.KillOneAction });
    }

    static bool Complete(KnubotDungeonQuestGateTests.Rig rig, string hash, out string result)
    {
        bool completed = false;
        string said = string.Empty;
        rig.OnTick(() => completed = rig.Quests.TryComplete(rig.Player, hash, out said));
        rig.Drain();
        result = said;
        return completed;
    }

    static int Held(KnubotDungeonQuestGateTests.Rig rig, string hash, bool activeOnly = true)
        => rig.Quests.GetLog(rig.Player).Quests.Values.Count(quest => quest.Template.Hash == hash && (!activeOnly || quest.IsActive));

    /// <summary>Reward commits for <paramref name="hash"/> once the player's write-behind lane has stored them (up to 5 s).</summary>
    static int Paid(KnubotDungeonQuestGateTests.Rig rig, string hash)
    {
        int Count() => rig.Log.Information.ToArray().Count(line => line.StartsWith("Quest rewards committed", StringComparison.Ordinal)
            && line.Contains("quest=" + hash, StringComparison.Ordinal));
        SpinWait.SpinUntil(() => Count() > 0, TimeSpan.FromSeconds(5));
        return Count();
    }

    /// <summary>
    /// Live: the third Predator Rogue completes J8XK and the player holds SRCQ and J7X8 at once, each closing on its own
    /// with its own return. Ours gave J7X8 only, so SRCQ and its return 93Q4 were never seen.
    /// </summary>
    [TestMethod]
    public void FinishingAStepGivesEveryNextStepAndEachClosesOnItsOwn()
    {
        using var rig = new KnubotDungeonQuestGateTests.Rig(completion: true, dungeons: false);
        AddSpinetoothChain(rig);
        rig.OnTick(() => Assert.IsTrue(rig.Quests.TryAssignTemplate(rig.Player, Rogues, out string given), given));

        Assert.IsTrue(Complete(rig, Rogues, out string result), result);

        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, Paid(rig, Rogues), "The step is paid once.");
        Assert.AreEqual(1, Held(rig, Glacial), "NextStep is given.");
        Assert.AreEqual(1, Held(rig, Frozen), "NextSteps are given with it.");
        Assert.AreEqual(0, Held(rig, Rogues), "The finished step is no longer active.");

        Assert.IsTrue(Complete(rig, Frozen, out result), result);
        Assert.AreEqual(1, Held(rig, FrozenReturn), "The Frozen Spinetooths' own return.");
        Assert.AreEqual(1, Held(rig, Glacial), "The other step stays open.");
        Assert.AreEqual(0, Held(rig, GlacialReturn));

        Assert.IsTrue(Complete(rig, Glacial, out result), result);
        Assert.AreEqual(1, Held(rig, GlacialReturn));
        Assert.AreEqual(1, Held(rig, FrozenReturn));

        // A replayed completion of the first step pays nothing and gives nothing again.
        Assert.IsFalse(Complete(rig, Rogues, out _));
        Assert.AreEqual(1, Paid(rig, Rogues));
        Assert.AreEqual(1, Held(rig, FrozenReturn) + Held(rig, Frozen), "No second Frozen Spinetooths step.");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>Each next step is given under the NextStep rules: one the player already holds active is not given again.</summary>
    [TestMethod]
    public void ANextStepAlreadyHeldIsNotGivenASecondTime()
    {
        using var rig = new KnubotDungeonQuestGateTests.Rig(completion: true, dungeons: false);
        AddSpinetoothChain(rig);
        rig.OnTick(() =>
        {
            Assert.IsTrue(rig.Quests.TryAssignTemplate(rig.Player, Frozen, out string frozen), frozen);
            Assert.IsTrue(rig.Quests.TryAssignTemplate(rig.Player, Rogues, out string rogues), rogues);
        });

        Assert.IsTrue(Complete(rig, Rogues, out string result), result);

        Assert.AreEqual(1, Held(rig, Frozen, activeOnly: false), "The held step keeps one journal entry.");
        Assert.AreEqual(1, Held(rig, Frozen));
        Assert.AreEqual(1, Held(rig, Glacial));
        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void FollowUpStepsAreNextStepThenNextStepsEachOnce()
    {
        Assert.AreEqual(0, new QuestTemplate().FollowUpSteps().Count);
        CollectionAssert.AreEqual(new[] { "J7X8" }, new QuestTemplate { NextStep = "J7X8" }.FollowUpSteps().ToArray());
        CollectionAssert.AreEqual(new[] { "J7X8", "SRCQ" },
            new QuestTemplate { NextStep = "J7X8", NextSteps = ["SRCQ", "J7X8", " ", "SRCQ"] }.FollowUpSteps().ToArray());
        CollectionAssert.AreEqual(new[] { "SRCQ", "J7X8" },
            new QuestTemplate { NextSteps = ["SRCQ", "J7X8"] }.FollowUpSteps().ToArray(), "NextSteps alone, without NextStep.");
    }

    /// <summary>Quests.json carries NextSteps beside NextStep; a file without it loads as before.</summary>
    [TestMethod]
    public void QuestsJsonLoadsNextSteps()
    {
        string root = Path.Combine(Path.GetTempPath(), "AlappaaQuests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, QuestCatalog.FileName), """
                [
                  { "Hash": "J8XK", "Name": "Kill Three Predator Rogues", "Action": "KillMultiple", "NextStep": "J7X8", "NextSteps": [ "SRCQ" ] },
                  { "Hash": "SRCQ", "Name": "Kill the Spinetooths", "Action": "KillMultiple", "NextStep": "93Q4" },
                  { "Hash": "J7X8", "Name": "Kill the Spinetooths", "Action": "KillMultiple", "NextStep": "96QS" },
                  { "Hash": "93Q4", "Name": "Return to the old man.", "Action": "ReturnToQuestGiver" },
                  { "Hash": "96QS", "Name": "Return to the old man.", "Action": "ReturnToQuestGiver" }
                ]
                """);
            var catalog = new QuestCatalog(NpcScriptCompleteQuestTests.RootOnlyGameData.Create(root), new QuietLogger());

            Assert.IsTrue(catalog.TryGet("J8XK", out QuestTemplate rogues));
            CollectionAssert.AreEqual(new[] { "J7X8", "SRCQ" }, rogues.FollowUpSteps().ToArray());
            Assert.IsTrue(catalog.TryGet("SRCQ", out QuestTemplate frozen));
            Assert.IsNull(frozen.NextSteps);
            CollectionAssert.AreEqual(new[] { "93Q4" }, frozen.FollowUpSteps().ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Knubot InTeam
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Anticipating Six answers a lone player "I cannot send you in alone" and a teamed one with the quest. InTeam fails
    /// before the team forms, passes once it has (for the inviter and the invitee alike), and fails again after leaving.
    /// </summary>
    [TestMethod]
    public void InTeamPassesOnlyWhileThePlayerIsInATeam()
    {
        var teams = new TeamService(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        using ServiceProvider services = new ServiceCollection().AddSingleton(teams).BuildServiceProvider();
        Playfield playfield = BarePlayfield(services, 4320);
        Player six = TeamPlayer(teams, playfield, 1);
        Player friend = TeamPlayer(teams, playfield, 2);

        Assert.IsTrue(KnubotCondition.TryParse("InTeam", null!, out KnubotCondition inTeam, out string error), error);
        Assert.IsTrue(KnubotCondition.TryParse("!InTeam", null!, out KnubotCondition alone, out error), error);
        Assert.IsFalse(KnubotCondition.TryParse("InTeam 3", null!, out _, out error), "InTeam takes no arguments.");

        Assert.IsFalse(inTeam.Passes(Context(six)), "Not teamed yet.");
        Assert.IsTrue(alone.Passes(Context(six)));

        Team(teams, six, CharacterActionType.TeamRequestInvite, friend);
        Assert.IsFalse(inTeam.Passes(Context(friend)), "An invitation is not a team.");
        Team(teams, friend, CharacterActionType.TeamRequestReply, six, 1);

        Assert.IsTrue(inTeam.Passes(Context(six)), "The inviter is in the team.");
        Assert.IsTrue(inTeam.Passes(Context(friend)), "The invitee is in the team.");
        Assert.IsFalse(alone.Passes(Context(friend)));

        Team(teams, friend, CharacterActionType.LeaveTeam, friend);
        Assert.IsFalse(inTeam.Passes(Context(friend)), "Left the team.");
    }

    static void Team(TeamService teams, Player player, CharacterActionType action, Player target, int parameter2 = 0)
        => teams.TryHandle(player, new CharacterActionMessage
        {
            Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
        });

    static KnubotContext Context(Player player) => new(player, null!, null!, met: false, null!);

    static Player TeamPlayer(TeamService teams, Playfield playfield, int id)
    {
        Player player = TestWorld.CreatePlayer(id);
        player.Name = "Member" + id;
        player.Stats.Set(CharacterStat.Level, 220);
        player.Stats.Set(CharacterStat.MaxHealth, 450);
        player.Stats.Set(CharacterStat.MaxNanoEnergy, 200);
        var session = new RecordingZoneSession { State = SessionState.InPlay };
        session.BindPlayer(player);
        player.Session = session;
        player.Playfield = playfield;
        teams.AttachPlayer(player);
        return player;
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Alappaa per team: TeleportProxy2 into a PlayfieldRules.json entry
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>Penumbra's terminal 0xC00110E0 into Alappaa, as Dynels.dat has it.</summary>
    static ItemSpell AlappaaTerminal() => new()
    {
        FunctionType = (int)FunctionType.TeleportProxy2,
        Target = 2,
        Arguments = [(int)IdentityType.PlayfieldDoor, Alappaa, 0, unchecked((int)0xC0010FA5), (int)IdentityType.Playfield3, 0x000110F0, 500]
    };

    /// <summary>
    /// Live: the terminal took the character and its two teammates into their own copy of 4336 (Playfield2 2154808), and
    /// every Alappaa NPC carried that copy's id. A team's members reach the same copy; another team gets its own.
    /// </summary>
    [TestMethod]
    public void EachTeamEntersItsOwnCopyOfAlappaaAndItsMembersShareIt()
    {
        using var world = new PenumbraWorld(maxCopies: 32);
        Player six = world.Player(1);
        Player friend = world.Player(2);
        Player other = world.Player(3);
        Player otherFriend = world.Player(4);
        world.Join(six, friend);
        world.Join(other, otherFriend);

        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(six, world.Penumbra, Alappaa, out int ours));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Penumbra, Alappaa, out int friends));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(other, world.Penumbra, Alappaa, out int theirs));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(otherFriend, world.Penumbra, Alappaa, out int theirFriends));

        Assert.AreEqual(ours, friends, "Teammates go to the same copy.");
        Assert.AreEqual(theirs, theirFriends);
        Assert.AreNotEqual(ours, theirs, "Another team gets a copy of its own.");
        foreach (int copy in new[] { ours, theirs })
        {
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _));
            Assert.AreEqual(Alappaa, resource, "A copy is built from Alappaa's own data.");
            Assert.IsFalse(ZoneEngine_New.Core.Quests.Dungeons.QuestDungeonIds.IsDungeonPlayfield(copy), "Not a dungeon id.");
            Assert.IsFalse(ProxyPlayfieldIds.IsProxy(copy) || ZoneEngine_New.Core.Cities.CityInsides.IsCityInside(copy));
        }

        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(six, world.Penumbra, 4320, out int shared));
        Assert.AreEqual(4320, shared, "A playfield not listed is entered as itself.");
    }

    /// <summary>"I cannot send you in alone": the terminal does nothing for a player in no team, and changes nothing on them.</summary>
    [TestMethod]
    public void TheTerminalRefusesAPlayerInNoTeam()
    {
        using var world = new PenumbraWorld(maxCopies: 32);
        Player alone = world.Player(1);
        alone.Stats.Set(CharacterStat.ExternalPlayfieldInstance, 4320);

        Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Penumbra, Alappaa, out _));
        Assert.IsFalse(ItemUseFunctions.TryExecute(0, alone, alone, AlappaaTerminal(), new StubInventoryRepository(), new StubItemBuilder()),
            "The walk-in terminal takes nobody alone.");
        Assert.AreEqual(4320, alone.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance), "A refused teleport changes nothing.");
    }

    /// <summary>
    /// maxCopies caps the copies at once: the next team is refused while they are taken. A copy that has emptied and
    /// unloaded, and was not entered for a while, goes to the next team.
    /// </summary>
    [TestMethod]
    public void CopiesAreCappedAndAnUnloadedOneIsReused()
    {
        TeamPlayfieldCopies.Reset();
        var loaded = new HashSet<int>();
        DateTime now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

        Assert.IsTrue(TeamPlayfieldCopies.TryEnter(101, Alappaa, 2, loaded.Contains, now, out int first));
        Assert.IsTrue(TeamPlayfieldCopies.TryEnter(102, Alappaa, 2, loaded.Contains, now, out int second));
        Assert.AreNotEqual(first, second);
        loaded.Add(first);
        loaded.Add(second);

        Assert.IsFalse(TeamPlayfieldCopies.TryEnter(103, Alappaa, 2, loaded.Contains, now, out _), "Both copies are taken.");
        Assert.IsTrue(TeamPlayfieldCopies.TryEnter(101, Alappaa, 2, loaded.Contains, now, out int again));
        Assert.AreEqual(first, again, "A team keeps its copy while it runs.");

        // The first copy empties and unloads; just after, it still waits for its team (a build in flight looks the same).
        loaded.Remove(first);
        Assert.IsFalse(TeamPlayfieldCopies.TryEnter(103, Alappaa, 2, loaded.Contains, now.AddSeconds(30), out _));

        DateTime later = now + TeamPlayfieldCopies.ReclaimAfter + TimeSpan.FromSeconds(1);
        Assert.IsTrue(TeamPlayfieldCopies.TryEnter(103, Alappaa, 2, loaded.Contains, later, out int reused));
        Assert.AreEqual(first, reused, "The unloaded copy goes to the waiting team.");
        Assert.AreEqual(103, TeamPlayfieldCopies.HolderOf(first));
        Assert.IsFalse(TeamPlayfieldCopies.TryEnter(101, Alappaa, 2, loaded.Contains, later, out _),
            "The first team lost its claim and both copies are taken.");
        TeamPlayfieldCopies.Reset();
    }

    /// <summary>
    /// Leaving the team inside its copy puts the character out at the rule's exit, after the grace a login needs for its
    /// team to arrive. Teammates who stay in the team stay in the copy.
    /// </summary>
    [TestMethod]
    public void LeavingTheTeamInsideItsCopyPutsYouOut()
    {
        using var world = new PenumbraWorld(maxCopies: 32);
        Player six = world.Player(1);
        Player friend = world.Player(2);
        Player third = world.Player(3);
        world.Join(six, friend);
        world.Join(six, third);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(six, world.Penumbra, Alappaa, out int copyId));
        Playfield copy = world.Copy(copyId);
        foreach (Player member in new[] { six, friend, third })
            member.Playfield = copy;
        var ejected = new List<Player>();
        DateTime now = new(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(2), ejected);
        Assert.AreEqual(0, ejected.Count, "The team stays in its copy.");
        now += TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(2);

        Team(world.Teams, friend, CharacterActionType.LeaveTeam, friend);
        world.Guard(copy, now.AddSeconds(2), TeamPlayfieldGuard.Grace - TimeSpan.FromSeconds(2), ejected);
        Assert.AreEqual(0, ejected.Count, "Not before the grace.");
        world.Guard(copy, now.AddSeconds(2) + TeamPlayfieldGuard.Grace - TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), ejected);

        CollectionAssert.AreEqual(new[] { friend }, ejected, "Only the one who left the team is put out.");
    }

    /// <summary>A copy is its team's: a character in another team, or in none, is put out; a GM and the dead are not.</summary>
    [TestMethod]
    public void OnlyTheCopysOwnTeamStays()
    {
        using var world = new PenumbraWorld(maxCopies: 32);
        Player six = world.Player(1);
        Player friend = world.Player(2);
        Player stranger = world.Player(3);
        Player strangerFriend = world.Player(4);
        Player alone = world.Player(5);
        Player gm = world.Player(6);
        Player dead = world.Player(7);
        world.Join(six, friend);
        world.Join(stranger, strangerFriend);
        gm.Stats.Set(CharacterStat.GmLevel, 1);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(six, world.Penumbra, Alappaa, out int copyId));
        Playfield copy = world.Copy(copyId);
        foreach (Player player in new[] { six, friend, stranger, alone, gm, dead })
            player.Playfield = copy;
        typeof(Character).GetField("_deathNotified", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dead, true);
        var ejected = new List<Player>();
        DateTime now = new(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(2), ejected);

        CollectionAssert.AreEquivalent(new[] { stranger, alone }, ejected);
    }

    /// <summary>
    /// After a restart nobody here holds a copy a login builds again: the first teamed character's team takes it (if it
    /// holds no other), so its teammates stay and everyone else is put out. The shared Alappaa itself is emptied.
    /// </summary>
    [TestMethod]
    public void ALoginIntoAnUnheldCopyGivesItToTheTeamAndTheSharedPlayfieldIsEmptied()
    {
        using var world = new PenumbraWorld(maxCopies: 32);
        Player six = world.Player(1);
        Player friend = world.Player(2);
        Player stranger = world.Player(3);
        Player strangerFriend = world.Player(4);
        world.Join(six, friend);
        world.Join(stranger, strangerFriend);
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Alappaa, 9, out int copyId));
        Playfield copy = world.Copy(copyId);
        six.Playfield = copy;
        friend.Playfield = copy;
        stranger.Playfield = copy;
        var ejected = new List<Player>();
        DateTime now = new(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(2), ejected);
        CollectionAssert.AreEqual(new[] { stranger }, ejected, "The first team adopts the copy; the other is put out.");
        Assert.IsTrue(world.Teams.TryGetTeamId(six, out int sixTeam, out _));
        Assert.AreEqual(sixTeam, TeamPlayfieldCopies.HolderOf(copyId));

        Playfield shared = world.Copy(Alappaa);
        strangerFriend.Playfield = shared;
        ejected.Clear();
        world.Guard(shared, now, TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(2), ejected);
        CollectionAssert.AreEqual(new[] { strangerFriend }, ejected, "Alappaa is only entered as a team's copy.");
    }

    [TestMethod]
    public void ATeamCopyIsShownToTheClientAsAlappaa()
    {
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Alappaa, 7, out int copy));
        var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(playfield, new Identity { Type = IdentityType.Playfield2, Instance = copy });
        typeof(Playfield).GetField("<ResourceId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, Alappaa);

        Assert.AreEqual(Alappaa, playfield.ClientPlayfieldId, "The client loads Alappaa; only the server tells the copies apart.");
        Assert.IsFalse(TeamPlayfieldCopies.TryCreate(Alappaa, 0, out _));
        Assert.IsFalse(TeamPlayfieldCopies.TryCreate(0x10000, 1, out _));
        Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out int slot));
        Assert.AreEqual((Alappaa, 7), (resource, slot));
    }

    [TestMethod]
    public void PlayfieldRulesJsonListsAlappaaAndRejectsABadRule()
    {
        string source = Path.Combine(FindRepositoryRoot(), "AORebirth", "GameData", PlayfieldRuleCatalog.FileName);
        var shipped = new PlayfieldRuleCatalog(Path.GetDirectoryName(source)!);
        Assert.AreEqual(0, shipped.LoadProblems.Count, string.Join("; ", shipped.LoadProblems));
        Assert.IsTrue(shipped.TryGet(Alappaa, out PlayfieldRule alappaa) && alappaa.Copies != null, "Alappaa is a team playfield.");
        Assert.AreEqual(PlayfieldCopyHolder.Team, alappaa.Copies!.Per);
        Assert.AreEqual(PlayfieldCopyRule.MaxLimit, alappaa.Copies.Max, "Every slot a copy id has.");
        Assert.AreEqual(4320, alappaa.Copies.Exit.Playfield, "Put out in front of Penumbra's terminal.");

        Assert.ThrowsExactly<InvalidDataException>(() => PlayfieldRuleCatalog.Parse(
            File.ReadAllText(source).Replace("\"Max\": 255", "\"Max\": 0", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A playfield given Copies in PlayfieldRules.json while the zone runs is a team playfield from the next reload on: its
    /// terminal then takes a team to a copy of its own and refuses a player alone, where before it was entered as itself.
    /// A file with a bad rule is refused and the rules in force stay.
    /// </summary>
    [TestMethod]
    public void APlayfieldAddedToPlayfieldRulesJsonIsATeamPlayfieldAfterReload()
    {
        const int Ship = 6055;
        const string AlappaaRule = "\"4336\": { \"Copies\": { \"Per\": \"Team\", \"Max\": 255, \"Exit\": { \"Playfield\": 4320, \"X\": 1191.467, \"Y\": 40.915, \"Z\": 499.728 } } }";
        string root = Path.Combine(Path.GetTempPath(), "PlayfieldRules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, PlayfieldRuleCatalog.FileName);
            File.WriteAllText(file, "{ \"Playfields\": { " + AlappaaRule + " } }");
            var catalog = new PlayfieldRuleCatalog(root);
            Assert.AreEqual(0, catalog.LoadProblems.Count, string.Join("; ", catalog.LoadProblems));
            using var world = new PenumbraWorld(catalog);
            Player alone = world.Player(1);
            Player six = world.Player(2);
            Player friend = world.Player(3);
            world.Join(six, friend);

            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(alone, world.Penumbra, Ship, out int before, out bool isTeamPlayfield));
            Assert.AreEqual((Ship, false), (before, isTeamPlayfield), "Not listed: entered as itself, alone or not.");

            File.WriteAllText(file, "{ \"Playfields\": { " + AlappaaRule
                + """, "6055": { "Note": "added live", "Copies": { "Per": "Team", "Max": 4, "Exit": { "Playfield": 4320, "X": 1, "Y": 2, "Z": 3 } } } } }""");
            var reload = catalog.Reload();
            Assert.IsTrue(reload.Ok, string.Join("; ", reload.Problems));
            Assert.AreEqual(2, reload.Entries);

            Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Penumbra, Ship, out _, out isTeamPlayfield), "Listed now: nobody alone.");
            Assert.IsTrue(isTeamPlayfield);
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(six, world.Penumbra, Ship, out int ours, out _));
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Penumbra, Ship, out int friends, out _));
            Assert.AreEqual(ours, friends, "Teammates share the copy.");
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(ours, out int resource, out _));
            Assert.AreEqual(Ship, resource, "A copy built from the added playfield's own data.");

            Playfield copy = world.Copy(ours);
            Assert.IsTrue(TeamPlayfieldGuard.TryGetRule(copy, out PlayfieldCopyRule rule, out bool isCopy), "The guard knows the copy's rule.");
            Assert.IsTrue(isCopy);
            Assert.AreEqual(4, rule.Max);
            Assert.AreEqual(4320, rule.Exit.Playfield);

            File.WriteAllText(file, """{ "Playfields": { "6055": { "Copies": { "Per": "Team", "Max": 0, "Exit": { "Playfield": 4320, "X": 1, "Y": 2, "Z": 3 } } } } }""");
            reload = catalog.Reload();
            Assert.IsFalse(reload.Ok, "A bad rule is refused.");
            Assert.AreEqual(1, reload.Problems.Count);
            Assert.AreEqual(2, catalog.Count, "The rules in force stay.");
            Assert.IsTrue(catalog.TryGet(Alappaa, out _));
            Assert.IsTrue(catalog.TryGet(Ship, out _));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "Config", "Gameplay.json")))
                return directory.FullName;
        }

        string fixedRoot = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory) ?? "C:\\", "Dev", "AORebirth");
        if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "Config", "Gameplay.json")))
            return fixedRoot;
        Assert.Inconclusive("The repository's AORebirth/Config/Gameplay.json was not found.");
        return string.Empty;
    }

    /// <summary>Penumbra with Alappaa listed as a team playfield, a team service and an empty playfield manager.</summary>
    sealed class PenumbraWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        internal readonly Playfield Penumbra;

        internal PenumbraWorld(int maxCopies)
            : this(new PlayfieldRuleCatalog(new Dictionary<int, PlayfieldRule>
            {
                [Alappaa] = new()
                {
                    Copies = new()
                    {
                        Per = PlayfieldCopyHolder.Team, Max = maxCopies,
                        Exit = new GameplayLocation { Playfield = 4320, X = 1191.467f, Y = 40.915f, Z = 499.728f }
                    }
                }
            }))
        {
        }

        /// <param name="playfieldRules">The PlayfieldRules.json rules in force (a file-backed catalog reloads).</param>
        internal PenumbraWorld(PlayfieldRuleCatalog playfieldRules)
        {
            TeamPlayfieldCopies.Reset();
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, new Lock());
            typeof(PlayfieldManager).GetField("_playfields", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, new Dictionary<int, Playfield>());
            _services = new ServiceCollection().AddSingleton(_teams).AddSingleton(manager).AddSingleton(playfieldRules)
                .AddSingleton(new GameplaySettings()).BuildServiceProvider();
            Penumbra = BarePlayfield(_services, 4320);
            TeamPlayfieldGuard.Reset();
        }

        internal TeamService Teams => _teams;

        internal Player Player(int id) => _players[id] = TeamPlayer(_teams, Penumbra, id);

        /// <summary>A copy (or Alappaa itself) with this world's services.</summary>
        internal Playfield Copy(int id)
        {
            Playfield copy = BarePlayfield(_services, id);
            int resource = TeamPlayfieldCopies.TryDecode(id, out int copied, out _) ? copied : id;
            typeof(Playfield).GetField("<ResourceId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(copy, resource);
            return copy;
        }

        /// <summary>
        /// The copy's tick for <paramref name="duration"/> from <paramref name="from"/> (a tick every 100 ms), with whoever is
        /// put out collected instead of teleported, and off the copy as a teleport leaves it.
        /// </summary>
        internal void Guard(Playfield copy, DateTime from, TimeSpan duration, List<Player> ejected)
        {
            for (DateTime now = from; now <= from + duration; now = now.AddMilliseconds(100))
            {
                var players = new List<Player>();
                foreach (Player player in _players.Values)
                    if (ReferenceEquals(player.Playfield, copy))
                        players.Add(player);
                TeamPlayfieldGuard.Tick(copy, players, now, (player, _) =>
                {
                    ejected.Add(player);
                    player.Playfield = Penumbra;
                });
            }
        }

        readonly Dictionary<int, Player> _players = new();

        internal void Join(Player inviter, Player invitee)
        {
            Team(_teams, inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(_teams, invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(_teams.TryGetTeamId(invitee, out _, out _));
        }

        public void Dispose()
        {
            _services.Dispose();
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
        }
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Bane of Ice: NpcSayRobotSpeech and requirement operator 104
    // ----------------------------------------------------------------------------------------------------------------

    const int BaneOfIce = 269992;
    const int Alappaa = 4336;

    /// <summary>
    /// What the obelisk's script does on the Bane, as live shows: it dies (no damage first). No Event filter: the
    /// current items.dat carries NpcSay's text only (its Value was skipped by the exporter's FunctionSets.cfg until now).
    /// </summary>
    const string ObeliskScript = """
        { "Id": "Test_Obelisk", "Handlers": [ { "On": "NpcSay", "Do": [ { "SetStat": { "Stat": "Health", "Value": 0 } } ] } ] }
        """;

    /// <summary>
    /// Used on the Pulsating Ice Obelisk in Alappaa, Bane of Ice's NpcSayRobotSpeech (Value 1) reaches the obelisk's
    /// script, which kills it; the user sees the hum line. The item's use criteria name the obelisk's hash (operator 104,
    /// 0x50534945 = PSIE), which used to fail closed and refuse the use outright.
    /// </summary>
    [TestMethod]
    public void BaneOfIceOnTheObeliskReachesItsScriptAndTheObeliskDies()
    {
        using var rig = new BaneRig("PSIE");

        Assert.IsTrue(rig.MeetsToUse(), "Bane of Ice may be used on the obelisk in Alappaa.");
        rig.Use();
        Assert.IsFalse(rig.Obelisk.IsDead, "The script runs on the obelisk's own tick.");
        rig.Tick();

        Assert.IsTrue(rig.Obelisk.IsDead, "The obelisk dies of the Bane.");
        Assert.IsTrue(rig.UserSaw("The obelisk begins to hum"), "The user sees the hum line.");
    }

    /// <summary>Another NPC (another hash) is not the obelisk: the use is refused and its script hears nothing.</summary>
    [TestMethod]
    public void BaneOfIceDoesNothingToAnyOtherNpc()
    {
        using var rig = new BaneRig("PSIF");

        Assert.IsFalse(rig.MeetsToUse(), "The use criteria name the obelisk's hash only.");
        rig.Use();
        rig.Tick();

        Assert.IsFalse(rig.Obelisk.IsDead, "The NpcSay function's own criterion keeps it off another NPC.");
    }

    /// <summary>Outside Alappaa the Bane cannot be used, obelisk or not.</summary>
    [TestMethod]
    public void BaneOfIceIsOnlyUsedInAlappaa()
    {
        using var rig = new BaneRig("PSIE", playfieldProxy: 4320);

        Assert.IsFalse(rig.MeetsToUse());
    }

    /// <summary>
    /// A handler with Event N hears only an NpcSayRobotSpeech whose Value is N (items.dat exported with FunctionSets.cfg
    /// 53104=1s,1n carries it after the text); a dead NPC hears nothing.
    /// </summary>
    [TestMethod]
    public void AnNpcSayEventFilterHearsOnlyItsValue()
    {
        using var rig = new BaneRig("PSIE", script: ObeliskScriptOnValueOne);

        Assert.IsTrue(rig.Say(value: 2), "The function reaches the NPC.");
        rig.Tick();
        Assert.IsFalse(rig.Obelisk.IsDead, "Value 2 is not the handler's event.");

        Assert.IsTrue(rig.Say(value: 1));
        rig.Tick();
        Assert.IsTrue(rig.Obelisk.IsDead, "Value 1 is.");

        Assert.IsFalse(rig.Say(value: 1), "A dead NPC hears nothing.");
    }

    const string ObeliskScriptOnValueOne = """
        { "Id": "Test_Obelisk", "Handlers": [ { "On": "NpcSay", "Event": 1, "Do": [ { "SetStat": { "Stat": "Health", "Value": 0 } } ] } ] }
        """;

    [TestMethod]
    public void OperatorOneHundredFourReadsTheNpcsSpawnOrTemplateHash()
    {
        var obelisk = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7100 }, new StubItemBuilder()) { SpawnHash = "PSIE" };
        var requirement = new ItemRequirement { Operator = NpcCharacter.NpcHashOperator, Value = 0x50534945 };

        Assert.AreEqual(true, obelisk.ResolveRequirement(requirement));
        Assert.AreEqual(false, obelisk.ResolveRequirement(new ItemRequirement { Operator = NpcCharacter.NpcHashOperator, Value = 0x50534946 }));
        Assert.AreEqual(false, new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7101 }, new StubItemBuilder())
            .ResolveRequirement(requirement), "No hash, no match.");
        Assert.IsFalse(ItemTemplate.EvaluateLeaf(requirement, _ => 0, TestWorld.CreatePlayer(9).ResolveRequirement),
            "A player is never the obelisk.");
    }

    [TestMethod]
    public void NpcSayCompilesWithAnOptionalPositiveEvent()
    {
        Assert.IsNotNull(CompileScript("""{ "On": "NpcSay", "Event": 1, "Do": [ { "Wait": 100 } ] }""", out List<string> problems),
            string.Join("; ", problems));
        Assert.IsNotNull(CompileScript("""{ "On": "NpcSay", "Do": [ { "Wait": 100 } ] }""", out problems), string.Join("; ", problems));
        Assert.IsNull(CompileScript("""{ "On": "NpcSay", "Event": 0, "Do": [ { "Wait": 100 } ] }""", out problems));
        StringAssert.Contains(problems[0], "NpcSay");
    }

    sealed class BaneRig : IDisposable
    {
        internal readonly NpcCharacter Obelisk;
        readonly Player _user;
        readonly RecordingZoneSession _session = new() { State = SessionState.InPlay };
        readonly ItemTemplate _bane;
        readonly StubItemBuilder _items = new();
        readonly StubInventoryRepository _inventory = new();
        readonly NpcScriptRunner _runner;
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Cell _cell = new CellGrid(null, visibilityNeighborLevel: 0).ResolveCell(default);

        internal BaneRig(string npcHash, int playfieldProxy = Alappaa, string script = ObeliskScript)
        {
            _bane = RealTemplate(BaneOfIce);
            _items.Add(_bane);
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(Alappaa, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IInventoryRepository>(_inventory)
                .AddSingleton(IdleMoves())
                .BuildServiceProvider();
            Playfield playfield = BarePlayfield(_services, Alappaa);

            Obelisk = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7002 }, _items)
            {
                Name = "Pulsating Ice Obelisk", Playfield = playfield, Attackable = true, SpawnHash = npcHash,
                Position = new Vector3(218, 31.1, 264)
            };
            Obelisk.Stats.Set(CharacterStat.Level, 220);
            Obelisk.Stats.Set(CharacterStat.MaxHealth, 50000);
            Obelisk.Stats.Set(CharacterStat.Health, 50000);
            Obelisk.Stats.Set(CharacterStat.NPCFamily, 1);
            _registry.Register(Obelisk);
            Obelisk.Cell = _cell;
            _cell.Add(Obelisk);

            using JsonDocument document = JsonDocument.Parse(script);
            var problems = new List<string>();
            NpcScriptProgram? program = new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(Path.GetTempPath()))
                .CompileProgram("Test_Obelisk.json", document.RootElement, problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, ScriptArgs.Empty, Obelisk);
            Obelisk.AttachScript(_runner);

            _user = TestWorld.CreatePlayer(1);
            _user.Playfield = playfield;
            _user.Position = new Vector3(215, 31.1, 262);
            _user.Stats.Set(CharacterStat.Level, 220);
            _user.Stats.Set(CharacterStat.PlayfieldProxy, playfieldProxy);
            _session.BindPlayer(_user);
            _user.Session = _session;
            _registry.Register(_user);
            _user.Cell = _cell;
            _cell.Add(_user);
        }

        /// <summary>The ToUse check a use starts with (<see cref="Item.CanBeginUse"/>), aimed at the obelisk.</summary>
        internal bool MeetsToUse()
            => _bane.MeetsActionRequirements(stat => _user.Stats.Get(stat), ActionType.ToUse,
                ItemTemplate.WithActionTarget(_user.ResolvePerkRequirement, _user, Obelisk),
                stat => Obelisk.Stats.Get(stat),
                ItemTemplate.WithActionTarget(Obelisk.ResolveRequirement, _user, Obelisk));

        /// <summary>The OnUse functions as <see cref="Item.ExecuteUse"/> runs them on the selected NPC.</summary>
        internal void Use()
            => _bane.ExecuteOnUseSpells(Obelisk, _inventory, _items, source: _user, criteria: new SpellCriteria());

        /// <summary>An NpcSayRobotSpeech aimed at the obelisk, as the item's function lands (Target), with its Value.</summary>
        internal bool Say(int value)
            => ItemUseFunctions.TryExecute(BaneOfIce, Obelisk, _user,
                new ItemSpell { FunctionType = (int)FunctionType.NpcSayRobotSpeech, Target = 3, Arguments = ["{stock_pet_attack_accept}", value] },
                _inventory, _items);

        internal void Tick()
        {
            long now = Environment.TickCount64;
            for (int i = 0; i < 5; i++)
                _runner.Tick(now + (i * 100));
        }

        internal bool UserSaw(string text)
            => _session.Sent.Any(message => JsonSerializer.Serialize(message, message.GetType()).Contains(text, StringComparison.Ordinal));

        public void Dispose() => _services.Dispose();
    }

    // ----------------------------------------------------------------------------------------------------------------
    // SpawnNpc AttackOwner
    // ----------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AttackOwnerCompilesAsAFlagAndDefaultsOff()
    {
        NpcScriptProgram? program = CompileScript(
            """{ "On": "Spawned", "Do": [ { "SpawnNpc": { "Hash": "$Add", "AttackOwner": true } } ] }""", out List<string> problems);
        Assert.IsNotNull(program, string.Join("; ", problems));
        Assert.IsTrue(program.Spawns.Single().AttackOwner);

        program = CompileScript("""{ "On": "Spawned", "Do": [ { "SpawnNpc": { "Hash": "$Add" } } ] }""", out problems);
        Assert.IsNotNull(program, string.Join("; ", problems));
        Assert.IsFalse(program.Spawns.Single().AttackOwner);
        Assert.IsTrue(program.Spawns.Single().JoinFight, "JoinFight keeps its default.");
    }

    /// <summary>
    /// Live: each ambush wave goes straight for Sheila Marlene (her first Attack 0.4 s after the wave spawned) and she
    /// fights back. A SpawnNpc with AttackOwner makes its adds take the spawning NPC as first hate and fight it; without
    /// it the adds leave her alone (they only fight what JoinFight or proximity gives them).
    /// </summary>
    [TestMethod]
    public void AmbushAddsWithAttackOwnerGoForTheEscortAndSheFightsBack()
    {
        using var world = new EscortWorld(attackOwner: true);
        NpcCharacter add = world.Ambush();

        Assert.IsTrue(add.Brain!.Hate.Contains(world.Sheila.Identity), "Sheila is the add's first hate.");
        Assert.AreEqual(world.Sheila.Identity, add.FightingTarget, "The add attacks her at once.");

        world.Hit(world.Sheila, add);
        Assert.IsTrue(world.Sheila.Brain!.Hate.Contains(add.Identity), "She fights the add that attacks her.");
    }

    [TestMethod]
    public void AmbushAddsWithoutAttackOwnerLeaveTheEscortAlone()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter add = world.Ambush();

        Assert.IsFalse(add.Brain!.Hate.Contains(world.Sheila.Identity));
        Assert.AreNotEqual(world.Sheila.Identity, add.FightingTarget);
    }

    /// <summary>An add never goes for a dead escort, and an escort nobody may attack is left alone.</summary>
    [TestMethod]
    public void AttackOwnerSkipsAnEscortTheAddMayNotAttack()
    {
        using var world = new EscortWorld(attackOwner: true);
        world.Sheila.Attackable = false;
        NpcCharacter add = world.Ambush();

        Assert.IsFalse(add.Brain!.Hate.Contains(world.Sheila.Identity));
        Assert.AreNotEqual(world.Sheila.Identity, add.FightingTarget);
    }

    const string EscortRules = """{ "SHML": { "Features": [ "NoPlayerCombat" ] } }""";

    /// <summary>
    /// Bug 1378: the team's own area nanos, taunts and pets hurt Sheila and put them on her hate list, so she turned on
    /// the players she was walking with. With NoPlayerCombat nothing of theirs reaches her.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "a player")]
    [DataRow(true, DisplayName = "a player's pet")]
    public void TheEscortedNpcIsLeftAloneByThePlayersSide(bool pet)
    {
        using var world = new EscortWorld(attackOwner: false, rules: EscortRules);
        Player player = world.Player(70001);
        Character attacker = pet ? world.PetOf(player, 70002) : player;
        NpcCharacter sheila = world.Sheila;
        int health = sheila.Stats.GetOrZero(CharacterStat.Health);

        Assert.IsFalse(CombatRules.CanAttack(attacker, sheila));
        Assert.IsFalse(NanoCastFunctions.IsCaughtByHostileArea(attacker, sheila), "A hostile area passes her by.");
        Assert.IsFalse(sheila.ApplyDamage(attacker, 500, HitType.Normal));
        Assert.AreEqual(health, sheila.Stats.GetOrZero(CharacterStat.Health));

        sheila.Brain!.AddThreatFrom(attacker, 5000, ZoneEngine_New.Core.Configuration.SocialCall.Taunt);
        world.Hit(sheila, attacker);
        sheila.Brain.TryProximityAggro(player);
        Assert.IsTrue(sheila.Brain.Hate.IsEmpty, "Neither the player nor the pet goes on her hate list.");
        Assert.IsFalse(CombatRules.CanAttack(sheila, attacker), "Nor does she fight them.");
    }

    /// <summary>
    /// An add she fights and a player then charms is on the players' side: she lets it go, instead of following a target
    /// she may not hit wherever its owner leads it.
    /// </summary>
    [TestMethod]
    public void TheEscortedNpcLetsGoOfAnAddAPlayerCharms()
    {
        using var world = new EscortWorld(attackOwner: true, rules: EscortRules);
        Player player = world.Player(70001);
        NpcCharacter add = world.Ambush();
        world.Hit(world.Sheila, add);
        Assert.IsTrue(world.Sheila.Brain!.Hate.Contains(add.Identity));

        // Sheila has no heading here, so the wave's offset gave no real position; and with no weapons and no navmesh, say
        // she had the add in reach a moment ago, as in the fight.
        add.Position = new Vector3(220, 31, 276);
        void Reached(string field, object value)
            => typeof(NpcBrain).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(world.Sheila.Brain, value);
        Reached("_lastChanceUtc", DateTime.UtcNow);
        Reached("_lastChanceTarget", add.Identity);
        bool Engageable() => (bool)typeof(NpcBrain).GetMethod("ComputeEngageable", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(world.Sheila.Brain, [add.Identity])!;
        Assert.IsTrue(Engageable(), "She fights it while it is a monster.");
        add.BindPet(new ZoneEngine_New.Core.Pets.PetController(player, ZoneEngine_New.Core.Pets.PetTypes.Attack, "BLSH", 200, expiresUtc: null));
        Assert.IsFalse(Engageable(), "Charmed, it is nobody she fights.");
    }

    /// <summary>Without the feature she is an ordinary monster to the team: the state bug 1378 was reported in.</summary>
    [TestMethod]
    public void WithoutTheFeatureThePlayersSideReachesHer()
    {
        using var world = new EscortWorld(attackOwner: false);
        Player player = world.Player(70001);
        Assert.IsTrue(NanoCastFunctions.IsCaughtByHostileArea(player, world.Sheila));
        world.Hit(world.Sheila, player);
        Assert.IsTrue(world.Sheila.Brain!.Hate.Contains(player.Identity));
    }

    /// <summary>The ambush still goes for her and she fights back, and an NPC without the feature is fought as ever.</summary>
    [TestMethod]
    public void TheEscortedNpcStillFightsItsAmbushers()
    {
        using var world = new EscortWorld(attackOwner: true, rules: EscortRules);
        Player player = world.Player(70001);
        NpcCharacter add = world.Ambush();

        Assert.AreEqual(world.Sheila.Identity, add.FightingTarget, "The ambusher goes for her.");
        int health = world.Sheila.Stats.GetOrZero(CharacterStat.Health);
        world.Sheila.ApplyDamage(add, 500, HitType.Normal);
        Assert.AreEqual(health - 500, world.Sheila.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsTrue(world.Sheila.Brain!.Hate.Contains(add.Identity), "She fights it back.");
        Assert.IsTrue(CombatRules.CanAttack(world.Sheila, add));

        Assert.IsTrue(CombatRules.CanAttack(player, add), "Players fight her ambushers.");
        Assert.IsTrue(NanoCastFunctions.IsCaughtByHostileArea(player, add));
        add.Brain!.AddThreatFrom(player, 100);
        Assert.IsTrue(add.Brain.Hate.Contains(player.Identity));
    }

    // ----------------------------------------------------------------------------------------------------------------
    // AttackNpc
    // ----------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AttackNpcCompilesWithAHashAndARadius()
    {
        using var world = new EscortWorld(attackOwner: false);
        Assert.IsNotNull(world.Compile("""{ "AttackNpc": { "Hash": "SHML", "Radius": 20 } }""", out List<string> problems), string.Join("; ", problems));
        Assert.IsNotNull(world.Compile("""{ "AttackNpc": { "Hash": ["SHML", "BLSH"], "Radius": 100 } }""", out problems), string.Join("; ", problems));

        foreach (string op in new[]
        {
            """{ "AttackNpc": "SHML" }""", """{ "AttackNpc": { "Radius": 20 } }""", """{ "AttackNpc": { "Hash": "SHML" } }""",
            """{ "AttackNpc": { "Hash": "SHML", "Radius": 101 } }""", """{ "AttackNpc": { "Hash": "ZZZZ", "Radius": 20 } }"""
        })
        {
            world.Compile(op, out problems);
            Assert.IsTrue(problems.Any(problem => problem.Contains("AttackNpc", StringComparison.Ordinal)), op);
        }
    }

    /// <summary>
    /// Retail: Sheila reaches the Old Man, he attacks her, she attacks him, and the team then takes him over. His script
    /// runs AttackNpc on her signal.
    /// </summary>
    [TestMethod]
    public void TheOldManAttacksSheilaOnHerSignalAndSheFightsBack()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter oldMan = world.OldMan();
        Assert.AreEqual(Identity.None, oldMan.FightingTarget, "He waits for her signal.");

        world.SignalOldMan(oldMan);
        Assert.AreEqual(world.Sheila.Identity, oldMan.FightingTarget, "He attacks her at once.");

        world.Hit(world.Sheila, oldMan);
        Assert.IsTrue(world.Sheila.Brain!.Hate.Contains(oldMan.Identity), "She fights him back.");

        // Someone he merely notices in the same moment does not take him off her; someone who out-threatens her does.
        NpcCharacter other = world.Spawn("BLSH", 2);
        oldMan.Brain!.AddThreat(other.Identity, NpcAiRules.ProximityHate);
        Assert.IsTrue(oldMan.Brain.Hate.ThreatOf(world.Sheila.Identity) > oldMan.Brain.Hate.ThreatOf(other.Identity));
        world.Hit(oldMan, other);
        Assert.IsTrue(oldMan.Brain.Hate.ThreatOf(other.Identity) > oldMan.Brain.Hate.ThreatOf(world.Sheila.Identity));
    }

    /// <summary>The nearest one he may attack: not a dead one, not a NoCombat one, and nobody past the radius.</summary>
    [TestMethod]
    public void AttackNpcTakesTheNearestTargetItMayAttack()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter nearer = world.Spawn("SHML", 6);
        NpcCharacter noCombat = world.Spawn("SHML", 7);
        noCombat.Attackable = false;
        NpcCharacter oldMan = world.OldMan();
        world.SignalOldMan(oldMan);
        Assert.AreEqual(nearer.Identity, oldMan.FightingTarget);

        using var far = new EscortWorld(attackOwner: false);
        oldMan = far.OldMan(distance: 60);
        far.SignalOldMan(oldMan);
        Assert.AreEqual(Identity.None, oldMan.FightingTarget, "She is 60 m away, past his 20 m.");
        Assert.IsTrue(oldMan.Brain!.Hate.IsEmpty);
    }

    /// <summary>One already fighting turns by threat: the target outranks whoever he was on, at his next aggro decision.</summary>
    [TestMethod]
    public void AttackNpcOutranksTheEnemyItIsAlreadyFighting()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter oldMan = world.OldMan();
        NpcCharacter enemy = world.Spawn("BLSH", 2);
        world.Hit(oldMan, enemy);
        oldMan.StartFighting(enemy.Identity, 0);

        world.SignalOldMan(oldMan);
        Assert.AreEqual(enemy.Identity, oldMan.FightingTarget);
        Assert.IsTrue(oldMan.Brain!.Hate.ThreatOf(world.Sheila.Identity) > oldMan.Brain.Hate.ThreatOf(enemy.Identity));
    }

    /// <summary>
    /// The Old Man's template is blue-named (Flags 8388609): without the Combat feature (MonsterCombatRules.json) he is
    /// NoCombat, has no brain and never fights, whatever his script says.
    /// </summary>
    [TestMethod]
    public void ABlueNamedOldManNeedsTheCombatFeatureToFight()
    {
        using var world = new EscortWorld(attackOwner: false, oldManFlags: 8388609);
        NpcCharacter oldMan = world.OldMan();
        Assert.IsFalse(oldMan.Attackable);
        world.SignalOldMan(oldMan);
        Assert.AreEqual(Identity.None, oldMan.FightingTarget);

        using var fighter = new EscortWorld(attackOwner: false, oldManFlags: 8388609, rules: """{ "THOL": { "Features": ["Combat"] } }""");
        oldMan = fighter.OldMan();
        Assert.IsTrue(oldMan.Attackable);
        fighter.SignalOldMan(oldMan);
        Assert.AreEqual(fighter.Sheila.Identity, oldMan.FightingTarget);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Death item SpawnMonster2
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Retail Sector 7 (capture 2026-12-05): the Kyr'Ozch Technician's Death Item 287997 spawns TCDA when it dies, the
    /// Maid's 287564 LE20, by OnTerminate SpawnMonster2 at a world position (Flags 1). Only cast functions used to run on
    /// an NPC's death, so nothing came. One spawn per death: a second death call spawns nothing more.
    /// </summary>
    [TestMethod]
    public void AnNpcsDeathItemSpawnsItsMonsterAtTheItemsWorldPositionOnce()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter dying = world.Spawn("THOL", 0);
        var deathItem = new Item
        {
            LowId = 287997, HighId = 287997, Quality = 1, StackCount = 1, Source = ItemSource.Command,
            Definition = new ItemTemplate
            {
                Id = 287997,
                Name = "Technician Death Item",
                Quality = 1,
                Stats = new Dictionary<CharacterStat, int>(),
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnTerminate] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.SpawnMonster2,
                            Target = (int)ItemTarget.Wearer,
                            TickCount = 1,
                            Arguments = new List<object> { "BLSH", 200, -1, 1, 230, 31, 290 },
                            Requirements = new List<ItemRequirement>(),
                        },
                    ],
                },
            },
        };
        Assert.IsTrue(dying.Equipment.Add(10, deathItem), "the death item goes on the NPC");
        int before = world.Npcs("BLSH").Count;

        dying.OnDeath();

        List<NpcCharacter> spawned = world.Npcs("BLSH");
        Assert.AreEqual(before + 1, spawned.Count, "its death spawns one");
        NpcCharacter add = spawned.Last();
        Assert.AreEqual(230, add.Position.x, 0.01);
        Assert.AreEqual(290, add.Position.z, 0.01);

        dying.OnDeath();
        Assert.AreEqual(before + 1, world.Npcs("BLSH").Count, "a second death call spawns nothing more");
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Death spawn chains (DelayedSpawnNpc OnTerminate)
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An event's string of bosses: a placed boss whose death brings the next, whose death brings the next. The chain
    /// used to end after 3 (the SpawnNpc cap), so a 26-boss chain stopped at the fourth boss; it now runs 26 deep, every
    /// boss coming where its predecessor fell, one per kill.
    /// </summary>
    [TestMethod]
    public void ADeathSpawnChainOf26BossesRunsToTheEnd()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter boss = world.Spawn("THOL", 0);

        for (int generation = 1; generation <= 26; generation++)
        {
            Assert.IsTrue(boss.Equipment.Add(10, DelayedSpawnItem(EventType.OnTerminate, "BLSH")), "the death item goes on boss " + generation);
            boss.OnDeath();
            world.RunDueItemSpawns();

            List<NpcCharacter> living = world.Npcs("BLSH");
            Assert.AreEqual(1, living.Count, "boss " + generation + "'s death brings exactly one next boss");
            NpcCharacter next = living[0];
            Assert.AreEqual(generation, next.DeathSpawnDepth);
            Assert.AreEqual(0, next.ScriptSpawnDepth, "a death spawn stands in for the boss that died");
            Assert.AreEqual(boss.Position.z, next.Position.z, 0.01, "it comes where its predecessor fell");
            boss = next;
        }
    }

    /// <summary>
    /// A boss whose death spawns itself still ends: the 32nd death generation's death brings nothing, and a second death
    /// call never brings another.
    /// </summary>
    [TestMethod]
    public void ADeathSpawnChainEndsAfter32Generations()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter boss = world.Spawn("BLSH", 0);
        int spawned = 0;

        for (int kill = 0; kill < SpawnService.MaxDeathSpawnDepth + 5; kill++)
        {
            Assert.IsTrue(boss.Equipment.Add(10, DelayedSpawnItem(EventType.OnTerminate, "BLSH")));
            boss.OnDeath();
            boss.OnDeath();
            world.RunDueItemSpawns();
            List<NpcCharacter> living = world.Npcs("BLSH");
            Assert.IsTrue(living.Count <= 1, "one death brings at most one");
            if (living.Count == 0)
                break;

            spawned++;
            boss = living[0];
        }

        Assert.AreEqual(SpawnService.MaxDeathSpawnDepth, spawned);
        Assert.AreEqual(SpawnService.MaxDeathSpawnDepth, boss.DeathSpawnDepth, "the last boss is the 32nd death generation");
    }

    /// <summary>
    /// Spawns on spawn (OnWear: a boss's conduits) keep the SpawnNpc cap, since they need no kill: an NPC 3 generations
    /// deep spawns nothing on spawn. A boss deep in a death chain is not: its conduits still come.
    /// </summary>
    [TestMethod]
    public void OnSpawnSpawnsStopAt3GenerationsButADeathChainBossStillGetsItsOwn()
    {
        using var world = new EscortWorld(attackOwner: false);
        NpcCharacter deep = world.Spawn("THOL", 0);
        deep.ScriptSpawnDepth = NpcScriptRunner.MaxSpawnDepth;
        Assert.IsTrue(deep.Equipment.Add(10, DelayedSpawnItem(EventType.OnWear, "BLSH")));
        world.ScheduleEquipmentSpawns(deep, EventType.OnWear);
        world.RunDueItemSpawns();
        Assert.AreEqual(0, world.Npcs("BLSH").Count, "3 generations deep: nothing on spawn");

        deep.ScriptSpawnDepth = NpcScriptRunner.MaxSpawnDepth - 1;
        world.ScheduleEquipmentSpawns(deep, EventType.OnWear);
        world.RunDueItemSpawns();
        NpcCharacter conduit = world.Npcs("BLSH").Single();
        Assert.AreEqual(NpcScriptRunner.MaxSpawnDepth, conduit.ScriptSpawnDepth);

        NpcCharacter chainBoss = world.Spawn("THOL", 5);
        chainBoss.DeathSpawnDepth = 20;
        Assert.IsTrue(chainBoss.Equipment.Add(10, DelayedSpawnItem(EventType.OnWear, "SHML")));
        world.ScheduleEquipmentSpawns(chainBoss, EventType.OnWear);
        world.RunDueItemSpawns();
        NpcCharacter chainConduit = world.Npcs("SHML").Single(npc => npc.ItemSpawner == chainBoss);
        Assert.AreEqual(1, chainConduit.ScriptSpawnDepth);
        Assert.AreEqual(20, chainConduit.DeathSpawnDepth, "an on-spawn spawn carries its spawner's death generation");
    }

    /// <summary>DelayedSpawnNpc as the stock items write it: [hash, level, x, y, z, ?, delay ms, mode, ?], no delay.</summary>
    static Item DelayedSpawnItem(EventType trigger, string hash)
        => new()
        {
            LowId = 262886, HighId = 262886, Quality = 1, StackCount = 1, Source = ItemSource.Command,
            Definition = new ItemTemplate
            {
                Id = 262886,
                Name = "Test death spawn",
                Quality = 1,
                Stats = new Dictionary<CharacterStat, int>(),
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [trigger] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.DelayedSpawnNpc,
                            Target = (int)ItemTarget.Wearer,
                            TickCount = 1,
                            Arguments = new List<object> { hash, 200, 0, 0, 0, 0, 0, 2, 0 },
                            Requirements = new List<ItemRequirement>(),
                        },
                    ],
                },
            },
        };

    /// <summary>
    /// Sheila (SHML), a Bleeding Shadow (BLSH) and the Old Man (THOL) on a fixture playfield, spawned the engine's way.
    /// </summary>
    sealed class EscortWorld : IDisposable
    {
        const int PlayfieldId = 4336;
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-escort-" + Guid.NewGuid().ToString("N"));
        readonly ServiceProvider _services;
        readonly Playfield _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        readonly DynelRegistry _registry = new();
        readonly NpcScriptRunner _runner;
        internal readonly NpcCharacter Sheila;

        readonly GameDataStore _data;

        internal EscortWorld(bool attackOwner, int oldManFlags = 1, string? rules = null)
        {
            Directory.CreateDirectory(Path.Combine(_root, "Playfields", PlayfieldId.ToString()));
            File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"),
                "{" + Template("SHML", "Sheila Marlene") + "," + Template("BLSH", "Bleeding Shadow") + ","
                + Template("THOL", "Old Man", oldManFlags) + ","
                + "\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(_root, "Playfields", PlayfieldId.ToString(), "Spawns.json"),
                "{\"SchemaVersion\":1,\"PlayfieldId\":" + PlayfieldId + ",\"Spawns\":[]}");
            if (rules != null)
                File.WriteAllText(Path.Combine(_root, "MonsterCombatRules.json"), rules);

            void Field(string name, object value)
                => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);
            Field("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Field("<ResourceId>k__BackingField", PlayfieldId);
            Field("<FightModes>k__BackingField", DistrictFightModes.None);
            Field("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field("_lifecycleSync", new Lock());
            var data = _data = new GameDataStore(new QuietLogger(), null, _root);
            var locality = new PlayfieldLocality(PlayfieldId, data.GetPlayfieldMetaData(PlayfieldId));
            var items = new StubItemBuilder();
            var templates = new NoTemplates();
            var minter = new HashItemMinter(data, templates, items);
            var settings = new ZoneEngine_New.Core.Configuration.GameplaySettings();
            var activation = new ZoneEngine_New.Core.Mobs.NpcContentActivationService(_playfield, _registry, locality, items, templates, data);
            _services = new ServiceCollection()
                .AddSingleton(_registry).AddSingleton(locality).AddSingleton<IGameData>(data)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(items).AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(IdleMoves()).AddSingleton(activation).AddSingleton(settings)
                .AddSingleton(services => new SpawnService(services, _registry, new QuietLogger(), _playfield,
                    (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager)), data, items, minter,
                    (InventoryFlushService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryFlushService)),
                    (ZoneEngine_New.Core.Trade.TradeService)RuntimeHelpers.GetUninitializedObject(typeof(ZoneEngine_New.Core.Trade.TradeService)),
                    (CharacterSnapshotService)RuntimeHelpers.GetUninitializedObject(typeof(CharacterSnapshotService))))
                .BuildServiceProvider();
            Field("_serviceProvider", _services);

            SpawnService spawns = _services.GetRequiredService<SpawnService>();
            Assert.IsTrue(data.TryResolveMobTemplate("SHML", 220, out ZoneEngine_New.Core.Mobs.MobTemplate sheila));
            Sheila = spawns.SpawnMob(sheila, new Vector3(220, 31, 270), level: 220, spawnSource: SpawnSource.Script, spawnHash: "SHML");
            Assert.IsNotNull(Sheila.Brain, "The escort fights: she has a combat brain.");

            string script = """{ "Id": "Test_Escort", "Handlers": [ { "On": "Spawned", "Do": [ { "SpawnNpc": { "Hash": "BLSH", "Offset": [0, 0, 6], "Level": 200, "JoinFight": true"""
                + (attackOwner ? ", \"AttackOwner\": true" : string.Empty) + """, "Tag": "wave1" } }, { "WaitWave": { "Tag": "wave1", "MaxMs": 60000 } } ] } ] }""";
            using JsonDocument document = JsonDocument.Parse(script);
            var problems = new List<string>();
            NpcScriptProgram? program = new NpcScriptCompiler(data).CompileProgram("Test_Escort.json", document.RootElement, problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, ScriptArgs.Empty, Sheila);
            Sheila.AttachScript(_runner);
        }

        static string Template(string hash, string name, int flags = 1)
            => "\"" + hash + "\":{\"Templates\":[{\"Name\":\"" + name + "\",\"Level\":200,\"Stats\":{\"0\":" + flags + ",\"54\":200,\"1\":100000,\"27\":100000}}]}";

        /// <summary>A level 200 player standing by Sheila.</summary>
        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            Place(player);
            return player;
        }

        /// <summary>An attack pet of <paramref name="owner"/>'s standing by Sheila.</summary>
        internal NpcCharacter PetOf(Player owner, int id)
        {
            var pet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder());
            Place(pet);
            pet.BindPet(new ZoneEngine_New.Core.Pets.PetController(owner, ZoneEngine_New.Core.Pets.PetTypes.Attack, "EMEN", 200, expiresUtc: null));
            owner.OwnedPets.Add(pet);
            return pet;
        }

        void Place(Character character)
        {
            character.Stats.Set(CharacterStat.Level, 200, StatDetail.Base);
            character.Stats.Set(CharacterStat.MaxHealth, 10000, StatDetail.Base);
            character.Stats.Set(CharacterStat.Health, 10000, StatDetail.Base);
            character.Playfield = _playfield;
            character.Position = new Vector3(222, 31, 270);
            _registry.Register(character);
        }

        /// <summary>An NPC <paramref name="offset"/> metres from where the Old Man stands by default.</summary>
        internal NpcCharacter Spawn(string hash, double offset)
        {
            Assert.IsTrue(_data.TryResolveMobTemplate(hash, 200, out ZoneEngine_New.Core.Mobs.MobTemplate template));
            return _services.GetRequiredService<SpawnService>().SpawnMob(template, new Vector3(220, 31, 280 + offset), level: 200,
                spawnSource: SpawnSource.Script, spawnHash: hash);
        }

        /// <summary>The Old Man, <paramref name="distance"/> metres from Sheila, with his script's signal handler.</summary>
        internal NpcCharacter OldMan(double distance = 10)
        {
            NpcCharacter oldMan = Spawn("THOL", distance - 10);
            NpcScriptProgram? program = Compile("""{ "AttackNpc": { "Hash": "SHML", "Radius": 20 } }""", out List<string> problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            oldMan.AttachScript(new NpcScriptRunner(program, ScriptArgs.Empty, oldMan));
            return oldMan;
        }

        /// <summary>Sheila's Signal event 2 reaching him, then his script's tick, as on his cell tick.</summary>
        internal void SignalOldMan(NpcCharacter oldMan)
        {
            oldMan.Scripts!.Raise(NpcScriptTrigger.Signal, 2);
            long now = Environment.TickCount64;
            for (int i = 0; i < 3; i++)
                oldMan.Scripts.Tick(now + (i * 100));
        }

        internal NpcScriptProgram? Compile(string op, out List<string> problems)
        {
            using JsonDocument document = JsonDocument.Parse(
                """{ "Id": "Test_OldMan", "Handlers": [ { "On": "Signal", "Event": 2, "Do": [ """ + op + " ] } ] }");
            problems = new List<string>();
            return new NpcScriptCompiler(_data).CompileProgram("Test_OldMan.json", document.RootElement, problems);
        }

        /// <summary>The escort script's wave: SpawnNpc on the runner's tick, as on the NPC's cell tick.</summary>
        internal NpcCharacter Ambush()
        {
            _runner.Raise(NpcScriptTrigger.Spawned);
            long now = Environment.TickCount64;
            for (int i = 0; i < 3; i++)
                _runner.Tick(now + (i * 100));
            return _registry.Dynels().OfType<NpcCharacter>().Single(npc => npc.SpawnHash == "BLSH");
        }

        /// <summary>Queues <paramref name="npc"/>'s equipment spawns for <paramref name="trigger"/>, as its spawn or death does.</summary>
        internal void ScheduleEquipmentSpawns(NpcCharacter npc, EventType trigger)
            => _services.GetRequiredService<SpawnService>().ScheduleEquipmentSpawns(npc, trigger);

        /// <summary>The playfield tick's item spawn pass: every queued spawn that is due comes.</summary>
        internal void RunDueItemSpawns()
            => typeof(SpawnService).GetMethod("SpawnDueItemSpawns", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_services.GetRequiredService<SpawnService>(), null);

        /// <summary>The living NPCs spawned with <paramref name="hash"/>.</summary>
        internal List<NpcCharacter> Npcs(string hash)
            => _registry.Dynels().OfType<NpcCharacter>().Where(npc => npc.SpawnHash == hash && !npc.IsDead).ToList();

        /// <summary>A hit landing on <paramref name="victim"/>, as Character.ApplyDamage reports it.</summary>
        internal void Hit(NpcCharacter victim, Character attacker)
            => typeof(NpcCharacter).GetMethod("OnDamaged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(victim, [attacker, 500, HitType.Normal]);

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    sealed class NoTemplates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
    }

    static NpcScriptProgram? CompileScript(string handler, out List<string> problems)
    {
        using JsonDocument document = JsonDocument.Parse("""{ "Id": "Test_Alappaa", "Params": { "Add": "NpcHash" }, "Handlers": [ """
            + handler + " ] }");
        problems = new List<string>();
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(Path.GetTempPath()))
            .CompileProgram("Test_Alappaa.json", document.RootElement, problems);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Shared
    // ----------------------------------------------------------------------------------------------------------------

    static Playfield BarePlayfield(IServiceProvider services, int id)
    {
        var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
        Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = id });
        Set("_serviceProvider", services);
        Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
        Set("_lifecycleSync", new Lock());
        Set("<FightModes>k__BackingField", DistrictFightModes.None);
        return playfield;
    }

    /// <summary>A death cancels pending equips (Character.InterruptTimedActions); nobody here has one.</summary>
    static InventoryMoveService IdleMoves()
    {
        var moves = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
        void Set(string field, object value)
            => typeof(InventoryMoveService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(moves, value);
        Set("_gate", new object());
        Set("_pending", Activator.CreateInstance(typeof(InventoryMoveService).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType)!);
        return moves;
    }

    /// <summary>One items.dat template; Inconclusive without the private GameData.</summary>
    static ItemTemplate RealTemplate(int id)
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string path = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        if (!File.Exists(path))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat).");

        DatItemTemplate? entry = ItemsDatReader.Read(path).FirstOrDefault(entry => entry.ID == id);
        if (entry == null)
            Assert.Inconclusive("items.dat has no template " + id + ".");
        return DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty);
    }

    sealed class QuietLogger : IZoneLogger
    {
        public void Debug(string message) { }

        public void Info(string message) { }

        public void Warn(string message) { }

        public void Error(string message) { }

        public void Error(Exception exception, string message) { }

        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
