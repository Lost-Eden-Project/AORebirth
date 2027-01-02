namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Enums;
using AORebirth.Modules.Content;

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
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// PlayfieldRules.json: one file for what the server does differently on a playfield. It carries everything the files it
/// replaced said (TeamPlayfields.json, and Gameplay.json's no-summon, /stuck, entry item and alien XP lists), refuses a bad
/// edit whole, and gives two kinds of copies its predecessor could not: a team or a lone character (team request 240,
/// Area X) and one per raid team (team request 239, the Pyramid of Home and the Foundry of Nightmares).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlayfieldRulesTests
{
    const int AreaX = 6022;
    const int Neretva = 6012;
    const int PyramidOfHome = 8020;
    const int PyramidOutside = 1404;
    const int Foundry = 8050;
    const int FoundryEntrance = 8030;

    static readonly DateTime Start = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    // ---- The file ----

    /// <summary>What the lists in Gameplay.json said before they moved here, value by value.</summary>
    [TestMethod]
    public void TheShippedFileCarriesEveryListThatMovedIntoIt()
    {
        PlayfieldRuleCatalog shipped = Shipped();
        Assert.AreEqual(0, shipped.LoadProblems.Count, string.Join("; ", shipped.LoadProblems));

        foreach (int noSummon in new[]
                 {
                     120, 127, 1404, 1931, 1933, 1941, 1943, 4121, 4365, 4366, 4367, 4370, 4374, 4380, 4381, 4382, 4383, 4384,
                     4385, 4386, 4387, 4388, 4474, 4475, 4582, 4604, 4805, 4833
                 })
            Assert.IsTrue(Rule(shipped, noSummon).NoSummon, $"No summons in {noSummon}.");

        foreach (int tutorial in new[] { 4582, 4833, 6553 })
            Assert.IsTrue(Rule(shipped, tutorial).StuckToRespawn, $"/stuck in {tutorial} goes to the respawn point.");

        foreach ((int playfield, int item) in new[]
                 {
                     (1931, 206667), (4320, 231231), (4321, 231231), (4322, 231231), (4582, 256413), (4873, 239736),
                     (8070, 304352), (8080, 304807)
                 })
        {
            Assert.AreEqual(item, Rule(shipped, playfield).EntryItem, $"{playfield}'s playfield item.");
            Assert.IsTrue(shipped.EntryItems.Contains(item));
        }

        Assert.AreEqual(120, Rule(shipped, 4374).AlienXpPercent, "Sector 10 pays 120%.");
        Assert.AreEqual(100, Rule(shipped, 4366).AlienXpPercent, "A row without it pays 100%.");
    }

    /// <summary>A copy, and a shared instance, of a listed playfield follows its rules; an unlisted playfield has none.</summary>
    [TestMethod]
    public void ACopyFollowsTheRulesOfThePlayfieldItIsACopyOf()
    {
        using var world = new World(Neretva);
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(4374, 3, out int copyId));
        Assert.AreEqual(120, PlayfieldRuleCatalog.Of(world.Load(copyId)).AlienXpPercent);
        Assert.IsTrue(PlayfieldRuleCatalog.Of(world.Load(copyId)).NoSummon);
        Assert.AreSame(PlayfieldRule.None, PlayfieldRuleCatalog.Of(world.Side), "Neretva Canyons is not listed.");
        Assert.AreEqual(100, PlayfieldRule.None.AlienXpPercent);
    }

    /// <summary>A playfield listed for another rule is not entered as a copy and puts nobody out.</summary>
    [TestMethod]
    public void ARowWithoutCopiesLeavesThePlayfieldShared()
    {
        using var world = new World(Neretva);
        Player visitor = world.Player(1);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(visitor, world.Side, 4374, out int destination, out bool listed));
        Assert.IsFalse(listed, "Sector 10 has rules but no copies.");
        Assert.AreEqual(4374, destination, "Everybody goes to the one Sector 10.");

        Playfield sector10 = world.Load(4374, 4374);
        visitor.Playfield = sector10;
        Assert.AreEqual(0, world.Guard(sector10, Start).Count, "The guard leaves a shared playfield alone.");
    }

    [TestMethod]
    [DataRow("""{ "Playfields": { "0": { "NoSummon": true } } }""", "1 to 65535")]
    [DataRow("""{ "Playfields": { "65536": { "NoSummon": true } } }""", "1 to 65535")]
    [DataRow("""{ "Playfields": { "4374": null } }""", "Playfields.4374")]
    [DataRow("""{ "Playfields": { "4374": { "EntryItem": -1 } } }""", "EntryItem")]
    [DataRow("""{ "Playfields": { "4374": { "AlienXpPercent": -20 } } }""", "AlienXpPercent")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Max": 5, "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }""", "Per")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Per": "Team", "Max": 5 } } } }""", "Exit")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Per": "Team", "Max": 0, "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }""", "Max")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Per": "Team", "Max": 256, "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }""", "Max")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Per": "Guild", "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }""", "Per")]
    [DataRow("""{ "Playfields": { "4374": { "Copies": { "Per": 2, "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }""", "Per")]
    public void ABadEditIsRefusedWholeAndTheOldRulesStay(string json, string named)
    {
        using var folder = new TempFolder();
        string path = Path.Combine(folder.Path, PlayfieldRuleCatalog.FileName);
        File.WriteAllText(path, """{ "Playfields": { "4374": { "AlienXpPercent": 150 }, "4370": { "NoSummon": true } } }""");
        var catalog = new PlayfieldRuleCatalog(folder.Path);
        Assert.AreEqual(2, catalog.Count);

        File.WriteAllText(path, json);
        GameDataReloadResult result = catalog.Reload();

        Assert.IsFalse(result.Ok, "The edit is refused.");
        StringAssert.Contains(string.Join("; ", result.Problems), named);
        Assert.AreEqual(150, Rule(catalog, 4374).AlienXpPercent, "The rules from before the edit are in force.");
        Assert.IsTrue(Rule(catalog, 4370).NoSummon);
    }

    /// <summary>A misspelt rule would otherwise just not apply, with nothing said.</summary>
    [TestMethod]
    public void AnUnknownRuleIsNamedAndTheRestIsInForce()
    {
        var problems = new List<string>();
        Dictionary<int, PlayfieldRule> rules = PlayfieldRuleCatalog.Parse("""
            { "$schema": "x", "Playfields": { "4374": { "NoSumon": true, "AlienXpPercent": 120,
              "Copies": { "Per": "Team", "Maximum": 3, "Exit": { "Playfield": 1, "X": 1, "Y": 1, "Z": 1 } } } } }
            """, problems);

        Assert.AreEqual(2, problems.Count, string.Join("; ", problems));
        StringAssert.Contains(problems[0], "NoSumon");
        StringAssert.Contains(problems[1], "Maximum");
        Assert.AreEqual(120, rules[4374].AlienXpPercent);
    }

    /// <summary>
    /// A server started before its GameData has the new file keeps the team copies of the old one, so a team boss is not
    /// suddenly shared by the whole server, and says what is missing.
    /// </summary>
    [TestMethod]
    public void WithoutTheFileTheOldTeamCopiesStandAndTheGapIsReported()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Path, "TeamPlayfields.json"), """
            { "Playfields": {
              "4337": { "MaxCopies": 9, "Exit": { "Playfield": 4005, "X": 1, "Y": 2, "Z": 3 } },
              "8080": { "Solo": true, "Exit": { "Playfield": 791, "X": 1, "Y": 2, "Z": 3 } } } }
            """);
        var catalog = new PlayfieldRuleCatalog(folder.Path);

        StringAssert.Contains(catalog.LoadProblems.Single(), "PlayfieldRules.json is missing");
        Assert.AreEqual(PlayfieldCopyHolder.Team, Rule(catalog, 4337).Copies!.Per);
        Assert.AreEqual(9, Rule(catalog, 4337).Copies!.Max);
        Assert.AreEqual(PlayfieldCopyHolder.Character, Rule(catalog, 8080).Copies!.Per);

        // The file arriving takes over on the next reload, without a restart.
        File.WriteAllText(Path.Combine(folder.Path, PlayfieldRuleCatalog.FileName), """{ "Playfields": { "4374": { "NoSummon": true } } }""");
        GameDataReloadResult result = catalog.Reload();
        Assert.IsTrue(result.Ok);
        Assert.AreEqual(0, result.Problems.Count);
        Assert.IsFalse(catalog.TryGet(4337, out _));
        Assert.IsTrue(Rule(catalog, 4374).NoSummon);
    }

    // ---- Team request 240: Area X and the facilities in Neretva Canyons ----

    [TestMethod]
    public void TheNeretvaDungeonsAreListedWithAWayOutBesideTheirEntrance()
    {
        PlayfieldRuleCatalog shipped = Shipped();
        foreach ((int playfield, PlayfieldCopyHolder per) in new[]
                 {
                     (AreaX, PlayfieldCopyHolder.TeamOrCharacter), (6056, PlayfieldCopyHolder.Team), (6057, PlayfieldCopyHolder.Character)
                 })
        {
            PlayfieldCopyRule copies = Rule(shipped, playfield).Copies!;
            Assert.AreEqual(per, copies.Per, $"{playfield}");
            Assert.AreEqual(Neretva, copies.Exit.Playfield, $"{playfield} puts you out in Neretva Canyons.");
        }
    }

    [TestMethod]
    public void AreaXGivesATeamOneCopyAndEveryLonePlayerTheirOwn()
    {
        using var world = new World(Neretva);
        Player alone = world.Player(1);
        Player other = world.Player(2);
        Player leader = world.Player(3);
        Player friend = world.Player(4);
        world.Join(leader, friend);

        int mine = world.Enter(alone, AreaX);
        int others = world.Enter(other, AreaX);
        int team = world.Enter(leader, AreaX);

        Assert.AreEqual(team, world.Enter(friend, AreaX), "Teammates share the team's copy.");
        Assert.AreEqual(3, new[] { mine, others, team }.Distinct().Count(), "Nobody else shares it.");
        foreach (int copy in new[] { mine, others, team })
            Assert.AreEqual(0, world.Guard(world.Load(copy), Start).Count, "Whoever a copy was made for stays in it.");
    }

    /// <summary>Alone in your own copy, you may join a team and finish it; you enter the team's the next time.</summary>
    [TestMethod]
    public void JoiningATeamInsideYourOwnCopyLeavesYouThere()
    {
        using var world = new World(Neretva);
        Player solo = world.Player(1);
        Player leader = world.Player(2);
        int mine = world.Enter(solo, AreaX);
        int theirs = world.Enter(leader, AreaX);
        world.Join(leader, solo);

        Assert.AreEqual(0, world.Guard(world.Load(mine), Start).Count, "Joining a team does not put you out of your own copy.");
        Assert.AreEqual(0, world.Guard(world.Load(theirs), Start).Count);
    }

    /// <summary>The team's copy is the team's: who leaves the team in it is put out at the entrance after the grace.</summary>
    [TestMethod]
    public void LeavingTheTeamInTheTeamsCopyPutsYouOutAtTheEntrance()
    {
        using var world = new World(Neretva);
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player third = world.Player(3);
        world.Join(leader, friend);
        world.Join(leader, third);
        int team = world.Enter(leader, AreaX);
        world.Enter(friend, AreaX);
        world.Enter(third, AreaX);

        world.Leave(third);

        CollectionAssert.AreEqual(new[] { (third, Neretva) }, world.Guard(world.Load(team), Start));
        Assert.AreNotEqual(team, world.Enter(third, AreaX), "Alone, going in again reaches a copy of their own.");
    }

    /// <summary>
    /// After a restart nobody holds the copies players log back into. A team's first member back takes it for the team at
    /// once; a lone player only once the grace has shown no team is coming, so a slow team arrival cannot split a team off
    /// its own copy.
    /// </summary>
    [TestMethod]
    public void AfterARestartALonePlayerKeepsTheirCopyOnceNoTeamTurnsUp()
    {
        using var world = new World(Neretva);
        Player solo = world.Player(1);
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(AreaX, 7, out int copyId));
        Playfield rebuilt = world.Load(copyId);
        solo.Playfield = rebuilt;

        Assert.AreEqual(0, world.Guard(rebuilt, Start, TeamPlayfieldGuard.Grace - TimeSpan.FromSeconds(3)).Count);
        Assert.AreEqual(0, TeamPlayfieldCopies.HolderOf(copyId), "Within the grace it is nobody's yet.");

        // Their team arrives late: the copy is the team's, and the teammate logging in next is not put out.
        Player friend = world.Player(2);
        world.Join(solo, friend);
        friend.Playfield = rebuilt;
        Assert.AreEqual(0, world.Guard(rebuilt, Start + TeamPlayfieldGuard.Grace).Count);
        Assert.IsTrue(TeamPlayfieldCopies.HolderOf(copyId) > 0, "A team's copy.");

        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(AreaX, 8, out int secondId));
        Playfield second = world.Load(secondId);
        Player alone = world.Player(3);
        alone.Playfield = second;
        Assert.AreEqual(0, world.Guard(second, Start.AddMinutes(5)).Count, "No team came: the copy is theirs.");
        Assert.AreEqual(TeamPlayfieldCopies.SoloHolder(3), TeamPlayfieldCopies.HolderOf(secondId));
    }

    // ---- Team request 239: the Pyramid of Home and the Foundry of Nightmares ----

    [TestMethod]
    public void EachRaidTeamGetsOnePyramidAndOneFoundryOfItsOwn()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 4);
        Assert.IsTrue(world.Teams.MoveRaidMember(raid[0], raid[2].Identity.Instance, 1));
        Assert.IsTrue(world.Teams.MoveRaidMember(raid[0], raid[3].Identity.Instance, 1));

        foreach (int playfield in new[] { PyramidOfHome, Foundry })
        {
            int first = world.Enter(raid[0], playfield);
            int second = world.Enter(raid[2], playfield);
            Assert.AreEqual(first, world.Enter(raid[1], playfield), "The first raid team shares one copy.");
            Assert.AreEqual(second, world.Enter(raid[3], playfield), "The second raid team shares one copy.");
            Assert.AreNotEqual(first, second, "Each raid team has its own.");
            Assert.AreEqual(0, world.Guard(world.Load(first), Start).Count);
            Assert.AreEqual(0, world.Guard(world.Load(second), Start).Count);
        }
    }

    [TestMethod]
    public void AMemberMovedToTheOtherRaidTeamIsPutOutOfTheFirstTeamsPyramid()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 3);
        int first = world.Enter(raid[0], PyramidOfHome);
        world.Enter(raid[1], PyramidOfHome);
        world.Enter(raid[2], PyramidOfHome);

        Assert.IsTrue(world.Teams.MoveRaidMember(raid[0], raid[2].Identity.Instance, 1));

        Playfield copy = world.Load(first);
        Assert.AreEqual(0, world.Guard(copy, Start, TeamPlayfieldGuard.Grace - TimeSpan.FromSeconds(3)).Count, "Not before the grace.");
        CollectionAssert.AreEqual(new[] { (raid[2], PyramidOutside) }, world.Guard(copy, Start + TeamPlayfieldGuard.Grace));
    }

    /// <summary>
    /// Turning the team into a raid while inside must not cost it the copy it is fighting in: the raid's first team holds it.
    /// </summary>
    [TestMethod]
    public void ConvertingToARaidInsideKeepsTheTeamInItsPyramid()
    {
        using var world = new World(PyramidOutside);
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        world.Join(leader, friend);
        int copy = world.Enter(leader, PyramidOfHome);
        world.Enter(friend, PyramidOfHome);

        Assert.IsTrue(world.Teams.ConvertToRaid(leader));

        Assert.AreEqual(0, world.Guard(world.Load(copy), Start).Count);
        Assert.AreEqual(copy, world.Enter(friend, PyramidOfHome));
    }

    [TestMethod]
    public void WithoutATeamThereIsNoPyramidAndALoginInsideGoesOut()
    {
        using var world = new World(PyramidOutside);
        Player alone = world.Player(1);
        Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Side, PyramidOfHome, out _, out bool listed));
        Assert.IsTrue(listed);

        foreach ((int playfield, int outside) in new[] { (PyramidOfHome, PyramidOutside), (Foundry, FoundryEntrance) })
        {
            Assert.IsTrue(TeamPlayfieldCopies.TryCreate(playfield, 5, out int copyId));
            Playfield copy = world.Load(copyId);
            alone.Playfield = copy;
            CollectionAssert.AreEqual(new[] { (alone, outside) }, world.Guard(copy, Start));
        }

        Assert.IsFalse(Shipped().TryGet(FoundryEntrance, out PlayfieldRule entrance) && entrance.Copies != null,
            "The way to the Foundry (8030) stays shared.");
    }

    static PlayfieldRuleCatalog Shipped() => new(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));

    static PlayfieldRule Rule(PlayfieldRuleCatalog catalog, int playfield)
    {
        Assert.IsTrue(catalog.TryGet(playfield, out PlayfieldRule rule), $"{playfield} is listed.");
        return rule;
    }

    static string RepositoryRoot([CallerFilePath] string sourceFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", ".."));

    sealed class TempFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("playfield-rules-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>An entrance's playfield with the shipped rules, a team service and a playfield manager.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly Dictionary<int, Player> _players = new();
        internal readonly TeamService Teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        internal readonly Playfield Side;

        internal World(int side)
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            _services = new ServiceCollection()
                .AddSingleton(Teams)
                .AddSingleton(manager)
                .AddSingleton(Shipped())
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            Side = Load(side, side);
        }

        internal Playfield Load(int id, int resource = 0)
        {
            if (_loaded.TryGetValue(id, out Playfield? loaded))
                return loaded;
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set(playfield, "<ResourceId>k__BackingField", TeamPlayfieldCopies.TryDecode(id, out int copied, out _) ? copied : resource);
            Set(playfield, "_serviceProvider", _services);
            Set(playfield, "_lifecycleSync", new Lock());
            return _loaded[id] = playfield;
        }

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Raider" + id;
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            var session = new QuietSession();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Side;
            Teams.AttachPlayer(player);
            return _players[id] = player;
        }

        /// <summary>Goes through the entrance: into the copy the server picks, which it then stands in.</summary>
        internal int Enter(Player player, int playfield)
        {
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(player, Side, playfield, out int copy, out _), $"{player.Name} is let into {playfield}.");
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _), $"{playfield} is entered as a copy.");
            Assert.AreEqual(playfield, resource);
            player.Playfield = Load(copy);
            return copy;
        }

        internal Player[] Raid(int first, int count)
        {
            Player[] members = Enumerable.Range(first, count).Select(Player).ToArray();
            Join(members[0], members[1]);
            Assert.IsTrue(Teams.ConvertToRaid(members[0]));
            foreach (Player member in members.Skip(2))
                Join(members[0], member);
            return members;
        }

        internal void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(Teams.TryGetTeamId(invitee, out _, out _));
        }

        internal void Leave(Player player) => Team(player, CharacterActionType.LeaveTeam, player);

        void Team(Player player, CharacterActionType action, Player target, int parameter2 = 0)
            => Teams.TryHandle(player, new CharacterActionMessage
            {
                Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
            });

        /// <summary>The playfield's guard ticks for <paramref name="length"/> (past its grace); who was put out, and where to.</summary>
        internal List<(Player Player, int Playfield)> Guard(Playfield playfield, DateTime from, TimeSpan? length = null)
        {
            var ejected = new List<(Player, int)>();
            DateTime until = from + (length ?? TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(3));
            for (DateTime now = from; now <= until; now = now.AddMilliseconds(100))
            {
                List<Player> here = _players.Values.Where(p => ReferenceEquals(p.Playfield, playfield)).ToList();
                TeamPlayfieldGuard.Tick(playfield, here, now, (player, rule) =>
                {
                    ejected.Add((player, rule.Exit.Playfield));
                    player.Playfield = Side;
                });
            }

            return ejected;
        }

        public void Dispose()
        {
            _services.Dispose();
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
        }

        static void Set(object target, string name, object value)
            => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    sealed class QuietSession : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;

        public Player? Player { get; private set; }

        public void BindPlayer(Player player) => Player = player;

        public void UnbindPlayer() => Player = null;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing, Quaternion heading) => true;

        public void SendSamePlayfieldRespawnTeleport(Vector3 landing)
        {
        }

        public void SendIntrazoneTeleport(Vector3 landing, Quaternion heading, int destinationKey)
        {
        }

        public void Send(byte[] packet)
        {
        }

        public void Send(MessageBody body)
        {
        }

        public void Send(MessageBody body, int sender, int receiver)
        {
        }

        public void SendInitiateCompression()
        {
        }

        public void Close() => State = SessionState.Closed;
    }
}
