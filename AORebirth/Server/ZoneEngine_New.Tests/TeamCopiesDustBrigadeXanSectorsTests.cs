namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;

/// <summary>
/// Dust Brigade 1-3, the Xan 12-man, Mitaar, Ground Chief Vortexx and Sectors 13/28/35 as live runs them (team request
/// #153, captures 2026-12-06 to 2026-12-11): every entry through the door lands a team in a Playfield2 copy of its own,
/// and leaving goes back in front of that door. Ours had one shared instance of each, so every team met the others'
/// fight and a cleared boss stayed dead for everybody. PlayfieldRules.json lists all nine as Alappaa is, and the Gauntlet, whose
/// first boss stays dead for 18 hours in a shared instance.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TeamCopiesDustBrigadeXanSectorsTests
{
    /// <summary>Its entrance is a portal a script places for some minutes, so no door of Dynels.dat stands at its exit.</summary>
    const int Gauntlet = 4900;

    /// <summary>Playfield, the playfield its door stands in, and the spot in front of that door (live's Destination).</summary>
    static readonly (int Playfield, int Exit, float X, float Y, float Z)[] Listed =
    [
        (6003, 570, 2122.492f, 0.426f, 2768.502f),   // Dust Brigade 1, The Dig Site
        (6055, 570, 2122.492f, 0.426f, 2768.502f),   // Dust Brigade 2, Inside The Machine
        (4021, 570, 2122.492f, 0.426f, 2768.502f),   // Dust Brigade 3, Research Facility
        (6015, 6013, 418.3f, 311.9f, 323.5f),        // Xan 12-man, The Elder Hall
        (6017, 6013, 348.0f, 310.9f, 408.1f),        // Mitaar, Teachers' Chamber
        (6061, 6013, 523.961f, 310.912f, 306.964f),  // Ground Chief Vortexx, Engineers' Dugout
        (4365, 4368, 146.2f, 0.5f, 208.7f),          // Sector 13
        (4366, 4368, 230.4f, 0.4f, 238.8f),          // Sector 28
        (4367, 4368, 231.0f, 0.7f, 172.1f),          // Sector 35
        (Gauntlet, 4328, 298.4f, 33.4f, 30.0f),      // The Gauntlet, through the portal Vizaresh leaves (team request #230)
    ];

    /// <summary>The shipped rules: every slot, and anyone put out lands in front of the door they came through.</summary>
    [TestMethod]
    public void PlayfieldRulesJsonListsThemAllWithTheirDoorsAsTheExit()
    {
        var shipped = new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));
        foreach (var (playfield, exit, x, y, z) in Listed)
        {
            Assert.IsTrue(shipped.TryGet(playfield, out PlayfieldRule listed) && listed.Copies != null, $"{playfield} is a team playfield.");
            PlayfieldCopyRule rule = listed.Copies!;
            Assert.AreEqual(PlayfieldCopyHolder.Team, rule.Per);
            Assert.AreEqual(PlayfieldCopyRule.MaxLimit, rule.Max, $"{playfield} may have every copy.");
            Assert.IsNotNull(rule.Exit, $"{playfield} puts people out somewhere.");
            Assert.AreEqual(exit, rule.Exit!.Playfield, $"{playfield} puts people out where its door stands.");
            Assert.AreEqual((x, y, z), (rule.Exit.X, rule.Exit.Y, rule.Exit.Z), $"{playfield}'s exit is in front of its door.");
        }
    }

    /// <summary>
    /// The exit is in front of a door of the playfield it names (Dynels.dat carries these entrances as terminals), not a
    /// mistyped spot in the open.
    /// </summary>
    [TestMethod]
    public void EveryExitIsInFrontOfADoor()
    {
        var data = new GameDataStore(new StubLogger());
        foreach (var (playfield, exit, x, y, z) in Listed.Where(entry => entry.Playfield != Gauntlet))
        {
            PlayfieldGeometryData geometry = data.GetPlayfieldGeometry(exit);
            if (geometry?.Dynels?.Dynels is not { Count: > 0 } dynels)
            {
                Assert.Inconclusive($"No dynels for playfield {exit} in this GameData.");
                return;
            }

            float nearest = dynels.Where(d => d.IdentityType is (int)IdentityType.Door or (int)IdentityType.Terminal)
                .Select(d => MathF.Sqrt(MathF.Pow(d.Position.X - x, 2) + MathF.Pow(d.Position.Z - z, 2)))
                .DefaultIfEmpty(float.MaxValue).Min();
            Assert.IsTrue(nearest < 3f, $"{playfield}'s exit in {exit} is {nearest:0.0} m from the nearest door.");
        }
    }

    /// <summary>
    /// Through any of the entrances two teams get two copies, teammates share theirs, nobody goes in alone, and inside a
    /// copy whoever is not in its team is put out at the door's playfield.
    /// </summary>
    [TestMethod]
    public void EachTeamGetsItsOwnCopyOfEveryListedPlayfield()
    {
        foreach (var (playfield, exit, _, _, _) in Listed)
        {
            using var world = new DoorWorld(exit);
            Player leader = world.Player(1);
            Player friend = world.Player(2);
            Player other = world.Player(3);
            Player otherFriend = world.Player(4);
            Player alone = world.Player(5);
            world.Join(leader, friend);
            world.Join(other, otherFriend);

            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Outside, playfield, out int ours, out bool listed), $"The leader enters {playfield}.");
            Assert.IsTrue(listed, $"{playfield} is entered as a team copy.");
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Outside, playfield, out int friends, out _), $"The friend enters {playfield}.");
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(other, world.Outside, playfield, out int theirs, out _), $"The other team enters {playfield}.");
            Assert.AreEqual(ours, friends, $"Teammates share one {playfield}.");
            Assert.AreNotEqual(ours, theirs, $"Another team gets a {playfield} of its own.");
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(ours, out int resource, out _));
            Assert.AreEqual(playfield, resource, "A copy is built from the playfield's own data.");
            Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Outside, playfield, out _, out _),
                $"Nobody goes into {playfield} alone.");

            Playfield copy = world.Load(ours);
            leader.Playfield = copy;
            friend.Playfield = copy;
            other.Playfield = copy;
            var ejected = new List<(Player Player, int Playfield)>();
            world.Guard(copy, new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc), ejected);
            CollectionAssert.AreEqual(new[] { (other, exit) }, ejected,
                $"Someone outside the team is put out of {playfield} in front of its door in {exit}.");
        }
    }

    static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "GameData", PlayfieldRuleCatalog.FileName)))
                return directory.FullName;
        const string fixedRoot = @"C:\Dev\AORebirth";
        if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "GameData", PlayfieldRuleCatalog.FileName)))
            return fixedRoot;
        Assert.Inconclusive("The repository's AORebirth/GameData/PlayfieldRules.json was not found.");
        return string.Empty;
    }

    /// <summary>A door's playfield with the shipped PlayfieldRules.json rules, a team service and a playfield manager.</summary>
    sealed class DoorWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly Dictionary<int, Player> _players = new();
        internal readonly Playfield Outside;

        internal DoorWorld(int outside)
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            _services = new ServiceCollection()
                .AddSingleton(_teams)
                .AddSingleton(manager)
                .AddSingleton(new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData")))
                .BuildServiceProvider();
            Outside = Bare(outside, outside);
        }

        Playfield Bare(int id, int resource)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set(playfield, "<ResourceId>k__BackingField", resource);
            Set(playfield, "_serviceProvider", _services);
            Set(playfield, "_lifecycleSync", new Lock());
            return playfield;
        }

        internal Playfield Load(int copy)
        {
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _));
            return _loaded[copy] = Bare(copy, resource);
        }

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Runner" + id;
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 200);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Outside;
            _teams.AttachPlayer(player);
            return _players[id] = player;
        }

        internal void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(_teams.TryGetTeamId(invitee, out _, out _), $"{invitee.Name} joined {inviter.Name}'s team.");
        }

        void Team(Player player, CharacterActionType action, Player target, int parameter2 = 0)
            => _teams.TryHandle(player, new CharacterActionMessage
            {
                Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
            });

        /// <summary>The playfield's guard ticks for past its grace; whoever is put out is collected with the exit's playfield.</summary>
        internal void Guard(Playfield playfield, DateTime from, List<(Player Player, int Playfield)> ejected)
        {
            DateTime until = from + TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(3);
            for (DateTime now = from; now <= until; now = now.AddMilliseconds(100))
            {
                List<Player> here = _players.Values.Where(p => ReferenceEquals(p.Playfield, playfield)).ToList();
                TeamPlayfieldGuard.Tick(playfield, here, now, (player, rule) =>
                {
                    ejected.Add((player, rule.Exit!.Playfield));
                    player.Playfield = Outside;
                });
            }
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
}
