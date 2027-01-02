namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AODB.Common.RDBObjects;

using AORebirth.Enums;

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
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The crashed alien ship in Sector 7 (6123) as live runs it (team request #101, capture 2026-12-05): walking through its
/// door in the Unicorn camp (4468) put a team of two into a Playfield2 copy of its own, a different copy each run, and
/// leaving went back to 4468. Ours sent everyone through that door into one shared instance, so with the ship's 65535 s
/// respawns the first clear would have left it empty for everybody. Gameplay.json lists 6123 as a team playfield, as
/// Alappaa is: a team shares its copy and a copy is fresh each time it is built. The door itself (Dynels.dat) only takes
/// levels 151 to 200 in a team: "You need to be in a team to enter this ship".
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class Sector7ShipTeamCopyTests
{
    const int Ship = 6123;
    const int Camp = 4468;
    static readonly int ShipDoor = unchecked((int)0xC0001174);

    /// <summary>The shipped rule: every slot, and anyone put out lands where leaving by the door does.</summary>
    [TestMethod]
    public void PlayfieldRulesJsonListsTheShipAsATeamPlayfieldThatPutsYouOutAtItsDoor()
    {
        var shipped = new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));
        Assert.IsTrue(shipped.TryGet(Ship, out PlayfieldRule listed) && listed.Copies != null, "The ship is a team playfield.");
        PlayfieldCopyRule ship = listed.Copies!;
        Assert.AreEqual(PlayfieldCopyHolder.Team, ship.Per);
        Assert.AreEqual(PlayfieldCopyRule.MaxLimit, ship.Max);
        Assert.AreEqual(Camp, ship.Exit?.Playfield);

        PlayfieldDynel door = ShipDoorDynel(new GameDataStore(new StubLogger()));
        Vector3 outside = PortalDoorLandingResolver.LandingInFront(
            new Vector3(door.Position.X, door.Position.Y, door.Position.Z),
            new Quaternion(door.Heading.X, door.Heading.Y, door.Heading.Z, door.Heading.W),
            PortalDoorLandingResolver.ExitDoorClearance);
        float off = MathF.Sqrt(MathF.Pow(ship.Exit!.X - outside.xf, 2) + MathF.Pow(ship.Exit.Z - outside.zf, 2));
        Assert.IsTrue(off < 0.5f && MathF.Abs(ship.Exit.Y - outside.yf) < 0.5f,
            $"The exit is where leaving by the door lands ({outside.xf:0.000}, {outside.yf:0.000}, {outside.zf:0.000}); off by {off:0.00} m.");
    }

    /// <summary>Two teams get two ships, teammates share one, and a player in no team gets none.</summary>
    [TestMethod]
    public void EachTeamGetsItsOwnShipAndNobodyGoesInAlone()
    {
        using var world = new CampWorld();
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player other = world.Player(3);
        Player otherFriend = world.Player(4);
        Player alone = world.Player(5);
        world.Join(leader, friend);
        world.Join(other, otherFriend);

        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Camp, Ship, out int ours, out bool listed));
        Assert.IsTrue(listed);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Camp, Ship, out int friends, out _));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(other, world.Camp, Ship, out int theirs, out _));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Camp, Ship, out int oursAgain, out _));

        Assert.AreEqual(ours, friends, "Teammates share one ship.");
        Assert.AreNotEqual(ours, theirs, "Another team gets a ship of its own.");
        Assert.AreEqual(ours, oursAgain, "Going back in reaches the same running copy.");
        foreach (int copy in new[] { ours, theirs })
        {
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _));
            Assert.AreEqual(Ship, resource, "A copy is built from the ship's own data.");
            Assert.IsFalse(ProxyPlayfieldIds.IsProxy(copy), "Not the door's shared instance.");
        }

        Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Camp, Ship, out _, out _), "Nobody goes in alone.");
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(alone, world.Camp, Camp + 1, out int unlisted, out bool isListed));
        Assert.AreEqual((Camp + 1, false), (unlisted, isListed), "A playfield not listed is entered as itself.");
    }

    /// <summary>
    /// Walking through the camp's ship door with the team's ship up (the leader went first) lands in that copy, not the
    /// door's shared instance, and records the door as the way back, so leaving puts the character in front of it. A
    /// player in no team walking into the door stays in the camp and claims no ship.
    /// </summary>
    [TestMethod]
    public void WalkingThroughTheShipDoorLandsInTheTeamsShipWithTheDoorAsTheWayBack()
    {
        using var world = new CampWorld();
        GameDataStore data = world.Data;
        PlayfieldGeometryData geometry = data.GetPlayfieldGeometry(Camp);
        var atDoor = new Vector3(ShipDoorDynel(data).Position.X, ShipDoorDynel(data).Position.Y, ShipDoorDynel(data).Position.Z);
        using PlayfieldWorldSimulation camp = PlayfieldWorldSimulation.Create(Camp, geometry, data.GetPlayfieldMetaData(Camp),
            DestinationsCatalog.Instance, data, new StubLogger(), new ItemTemplateCatalog(data, new StubLogger()));
        world.Access.Instance = camp;

        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player alone = world.Player(3);
        world.Join(leader, friend);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Camp, Ship, out int teamCopy, out _));
        Playfield teamShip = world.Load(teamCopy);

        DoorSession friendSession = WalkIntoTheDoor(world, camp, friend, atDoor);
        Assert.AreEqual(1, friendSession.Transfers, "Walking into the door takes the teammate in once.");
        Assert.AreSame(teamShip, friendSession.Destination, "Into the team's ship, not the door's shared one.");
        Assert.AreEqual(Camp, friend.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance), "Leaving goes back to the camp...");
        Assert.AreEqual(ShipDoor, friend.Stats.GetOrZero(CharacterStat.ExternalDoorInstance), "...at the ship's door.");

        DoorSession aloneSession = WalkIntoTheDoor(world, camp, alone, atDoor);
        Assert.AreEqual(0, aloneSession.Transfers, "You need to be in a team to enter this ship.");
        Assert.AreEqual(0, alone.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance));
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Ship, 2, out int secondSlot));
        Assert.AreEqual(0, TeamPlayfieldCopies.HolderOf(secondSlot), "A refused player claims no ship.");
    }

    /// <summary>
    /// A ship is its team's: whoever leaves the team, or was never in it, is put out in front of the camp's door, and so
    /// is anyone left in the door's old shared instance of the ship.
    /// </summary>
    [TestMethod]
    public void OnlyTheShipsTeamStaysAndTheSharedShipIsEmptied()
    {
        using var world = new CampWorld();
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player third = world.Player(3);
        Player stranger = world.Player(6);
        world.Join(leader, friend);
        world.Join(leader, third);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Camp, Ship, out int copyId, out _));
        Playfield copy = world.Load(copyId);
        leader.Playfield = copy;
        friend.Playfield = copy;
        third.Playfield = copy;
        stranger.Playfield = copy;
        var ejected = new List<(Player Player, int Playfield)>();
        DateTime now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, ejected);
        CollectionAssert.AreEqual(new[] { (stranger, Camp) }, ejected, "Someone outside the team is put out at the camp.");

        world.Leave(friend);
        ejected.Clear();
        world.Guard(copy, now.AddMinutes(1), ejected);
        CollectionAssert.AreEqual(new[] { (friend, Camp) }, ejected, "Leaving the team inside its ship puts you out; the rest of the team stays.");

        Assert.IsTrue(ProxyPlayfieldIds.TryCreate(Camp, ShipDoor, out int sharedId));
        Playfield shared = world.Load(sharedId, resource: Ship);
        Player leftover = world.Player(4);
        Player leftoverFriend = world.Player(5);
        world.Join(leftover, leftoverFriend);
        leftover.Playfield = shared;
        ejected.Clear();
        world.Guard(shared, now.AddMinutes(2), ejected);
        CollectionAssert.AreEqual(new[] { (leftover, Camp) }, ejected, "The ship is only entered as a team's copy.");
    }

    static PlayfieldDynel ShipDoorDynel(GameDataStore data)
        => data.GetPlayfieldGeometry(Camp).Dynels!.Dynels.Single(d => d.IdentityInstance == ShipDoor && d.IdentityType == (int)IdentityType.Door);

    static DoorSession WalkIntoTheDoor(CampWorld world, PlayfieldWorldSimulation camp, Player player, Vector3 atDoor)
    {
        player.Position = new Vector3(atDoor.x + 12, atDoor.y, atDoor.z + 12);
        world.Camp.GetRequiredService<DynelRegistry>().Register(player);
        camp.TickSoftTriggers(world.Camp, 0.1);
        player.Position = atDoor;
        camp.TickSoftTriggers(world.Camp, 0.1);
        return (DoorSession)player.Session!;
    }

    static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "Config", "Gameplay.json")))
                return directory.FullName;
        const string fixedRoot = @"C:\Dev\AORebirth";
        if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "Config", "Gameplay.json")))
            return fixedRoot;
        Assert.Inconclusive("The repository's AORebirth/Config/Gameplay.json was not found.");
        return string.Empty;
    }

    /// <summary>The camp (4468) with the shipped PlayfieldRules.json rules, a team service and a playfield manager.</summary>
    sealed class CampWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly Dictionary<int, Player> _players = new();
        internal readonly Playfield Camp;
        internal readonly GameDataStore Data = new(new StubLogger());
        internal readonly WorldSimulationAccess Access = new();

        internal CampWorld()
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            GameplaySettings settings = GameplaySettings.Load(Path.Combine(RepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));
            _services = new ServiceCollection()
                .AddSingleton(_teams)
                .AddSingleton(manager)
                .AddSingleton(settings)
                .AddSingleton(new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData")))
                .AddSingleton<IGameData>(Data)
                .AddSingleton(Access)
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            Camp = Bare(Sector7ShipTeamCopyTests.Camp, Sector7ShipTeamCopyTests.Camp);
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

        /// <summary>A loaded copy (or instance) of the ship with this world's services.</summary>
        internal Playfield Load(int id, int resource = Ship)
            => _loaded[id] = Bare(id, TeamPlayfieldCopies.TryDecode(id, out int copied, out _) ? copied : resource);

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Runner" + id;
            player.Stats.Set(CharacterStat.Level, 180); // the ship's door takes levels 151 to 200
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 200);
            var session = new DoorSession();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Camp;
            _teams.AttachPlayer(player);
            return _players[id] = player;
        }

        internal void Leave(Player player) => Team(player, CharacterActionType.LeaveTeam, player);

        internal void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(_teams.TryGetTeamId(invitee, out _, out _));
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
                    player.Playfield = Camp;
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

    sealed class DoorSession : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;

        public Player? Player { get; private set; }

        public Playfield? Destination { get; private set; }

        public Vector3 Landing { get; private set; }

        public int Transfers { get; private set; }

        public void BindPlayer(Player player) => Player = player;

        public void UnbindPlayer() => Player = null;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing)
        {
            Transfers++;
            Destination = destination;
            Landing = landing;
            return true;
        }

        public bool TransferToPlayfield(Playfield destination, Vector3 landing, Quaternion heading)
            => TransferToPlayfield(destination, landing);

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
