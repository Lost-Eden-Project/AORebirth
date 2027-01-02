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
/// Albtraum (4337) as live runs it (team request #109, capture 2026-12-07): the portal beside The One Who Sees Dead People
/// in Inferno (4005), terminal C0010FA5, put a team of two into a Playfield2 copy of its own (2161165, again 2161165 after
/// 45 s out, 2161166 after 2 min 26 s out), and leaving went back to 4005. Ours sent everyone into one shared Albtraum,
/// so the Shadowy Wings and Voracious Horrors the son's unveiling despawns, and the points the kill steps empty, stayed
/// empty 18 h for everybody. Gameplay.json lists 4337 as a team playfield, as Alappaa and the Sector 7 ship are. The portal's
/// own TeleportProxy2 row (Dynels.dat) asks Team &gt; 0, so nobody goes in alone.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AlbtraumTeamCopyTests
{
    const int Albtraum = 4337;
    const int Inferno = 4005;
    static readonly int Portal = unchecked((int)0xC0010FA5);
    static readonly int ExitTerminal = unchecked((int)0xC00010F1);

    /// <summary>The shipped rule: every slot, and anyone put out lands where Albtraum's own exit takes you.</summary>
    [TestMethod]
    public void PlayfieldRulesJsonListsAlbtraumAsATeamPlayfieldThatPutsYouOutWhereItsExitDoes()
    {
        var shipped = new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));
        Assert.IsTrue(shipped.TryGet(Albtraum, out PlayfieldRule listed) && listed.Copies != null, "Albtraum is a team playfield.");
        PlayfieldCopyRule rule = listed.Copies!;
        Assert.AreEqual(PlayfieldCopyHolder.Team, rule.Per);
        Assert.AreEqual(PlayfieldCopyRule.MaxLimit, rule.Max);
        Assert.AreEqual(Inferno, rule.Exit?.Playfield);

        var data = new GameDataStore(new StubLogger());
        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        ItemSpell exit = VicinityRow(data, Albtraum, ExitTerminal, FunctionType.LineTeleport);
        Assert.IsTrue(PortalDoorLandingResolver.TryParseLineDestination(exit.Arguments, out PortalDestination line));
        Assert.AreEqual(Inferno, line.PlayfieldId, "Albtraum's exit goes to Inferno.");
        Assert.IsTrue(PortalDoorLandingResolver.TryResolveLineLanding(DestinationsCatalog.Instance, line.PlayfieldId,
            line.DestinationIndex, out Vector3 landing));
        float off = MathF.Sqrt(MathF.Pow(rule.Exit!.X - landing.xf, 2) + MathF.Pow(rule.Exit.Z - landing.zf, 2));
        Assert.IsTrue(off < 0.5f && MathF.Abs(rule.Exit.Y - landing.yf) < 0.5f,
            $"The rule's exit is where leaving Albtraum lands ({landing.xf:0.000}, {landing.yf:0.000}, {landing.zf:0.000}); off by {off:0.00} m.");

        PlayfieldDynel portal = PortalDynel(data);
        float fromPortal = MathF.Sqrt(MathF.Pow(rule.Exit.X - portal.Position.X, 2) + MathF.Pow(rule.Exit.Z - portal.Position.Z, 2));
        Assert.IsTrue(fromPortal is > TriggerVolumeCatalog.TargetVicinityRadius and < 15f,
            $"Put out beside the portal, outside its reach ({fromPortal:0.0} m).");
    }

    /// <summary>
    /// Walking into the Inferno portal takes each team to its own Albtraum, teammates to the same one, and a later
    /// entry back to the copy the team still holds. A player in no team stays in Inferno: the portal's row asks a team.
    /// </summary>
    [TestMethod]
    public void ThePortalTakesEachTeamToItsOwnAlbtraumAndNobodyAlone()
    {
        using var world = new InfernoWorld();
        using PlayfieldWorldSimulation inferno = world.Simulation(Inferno);
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player other = world.Player(3);
        Player otherFriend = world.Player(4);
        Player alone = world.Player(5);
        world.Join(leader, friend);
        world.Join(other, otherFriend);

        // A copy builds in the background on first entry; the rig loads the copies the teams will be routed to.
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Inferno, Albtraum, out int ours, out bool listed));
        Assert.IsTrue(listed);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(other, world.Inferno, Albtraum, out int theirs, out _));
        Assert.AreNotEqual(ours, theirs, "Another team gets an Albtraum of its own.");
        Playfield ourCopy = world.Load(ours);
        Playfield theirCopy = world.Load(theirs);
        foreach (int copy in new[] { ours, theirs })
        {
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _));
            Assert.AreEqual(Albtraum, resource, "A copy is built from Albtraum's own data: its spawns, overlay and NPC scripts.");
        }

        DoorSession friendSession = WalkIntoThePortal(world, inferno, friend);
        Assert.AreEqual(1, friendSession.Transfers, "The portal takes the teammate in once.");
        Assert.AreSame(ourCopy, friendSession.Destination, "Into the team's Albtraum, not the shared one.");

        DoorSession otherFriendSession = WalkIntoThePortal(world, inferno, otherFriend);
        Assert.AreSame(theirCopy, otherFriendSession.Destination, "The other team's member reaches the other team's copy.");

        DoorSession aloneSession = WalkIntoThePortal(world, inferno, alone);
        Assert.AreEqual(0, aloneSession.Transfers, "The portal asks a team.");
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Albtraum, 3, out int thirdSlot));
        Assert.AreEqual(0, TeamPlayfieldCopies.HolderOf(thirdSlot), "A refused player claims no copy.");
    }

    /// <summary>Albtraum's exit terminal in a team's copy takes the character to Inferno beside the portal.</summary>
    [TestMethod]
    public void LeavingATeamsAlbtraumGoesBackToInfernoBesideThePortal()
    {
        using var world = new InfernoWorld();
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        world.Join(leader, friend);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Inferno, Albtraum, out int ours, out _));
        Playfield copy = world.Load(ours);
        using PlayfieldWorldSimulation albtraum = world.Simulation(Albtraum);
        world.Access.Instance = albtraum;
        friend.Playfield = copy;

        PlayfieldDynel terminal = world.Data.GetPlayfieldGeometry(Albtraum).Dynels!.Dynels
            .Single(d => d.IdentityInstance == ExitTerminal && d.IdentityType == (int)IdentityType.Terminal);
        DoorSession session = WalkInto(copy, albtraum, friend, new Vector3(terminal.Position.X, terminal.Position.Y, terminal.Position.Z));

        Assert.IsTrue(world.PlayfieldRules.TryGet(Albtraum, out PlayfieldRule listed));
        PlayfieldCopyRule rule = listed.Copies!;
        Assert.AreEqual(1, session.Transfers, "The exit terminal takes the character out once.");
        Assert.AreSame(world.Inferno, session.Destination, "Back to Inferno.");
        Assert.AreEqual(rule.Exit!.X, session.Landing.xf, 0.05f);
        Assert.AreEqual(rule.Exit.Z, session.Landing.zf, 0.05f);
    }

    /// <summary>
    /// An Albtraum is its team's: whoever leaves the team inside, or was never in it, is put out in Inferno, and so is
    /// anyone left in the old shared Albtraum (a login there after this change).
    /// </summary>
    [TestMethod]
    public void OnlyTheCopysTeamStaysAndTheSharedAlbtraumIsEmptied()
    {
        using var world = new InfernoWorld();
        Player leader = world.Player(1);
        Player friend = world.Player(2);
        Player third = world.Player(3);
        Player stranger = world.Player(6);
        world.Join(leader, friend);
        world.Join(leader, third);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Inferno, Albtraum, out int copyId, out _));
        Playfield copy = world.Load(copyId);
        leader.Playfield = copy;
        friend.Playfield = copy;
        third.Playfield = copy;
        stranger.Playfield = copy;
        var ejected = new List<(Player Player, int Playfield)>();
        DateTime now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, ejected);
        CollectionAssert.AreEqual(new[] { (stranger, Inferno) }, ejected, "Someone outside the team is put out in Inferno.");

        world.Leave(friend);
        ejected.Clear();
        world.Guard(copy, now.AddMinutes(1), ejected);
        CollectionAssert.AreEqual(new[] { (friend, Inferno) }, ejected, "Leaving the team inside its Albtraum puts you out; the rest stays.");

        Playfield shared = world.Load(Albtraum);
        Player leftover = world.Player(4);
        leftover.Playfield = shared;
        ejected.Clear();
        world.Guard(shared, now.AddMinutes(2), ejected);
        CollectionAssert.AreEqual(new[] { (leftover, Inferno) }, ejected, "Albtraum is only entered as a team's copy.");
    }

    /// <summary>
    /// The doors, terminals and guard read PlayfieldRules.json from the playfield they run on, so the playfield's own
    /// service graph, as the engine builds it, holds the root catalog, the one a GameData reload swaps. Live had none
    /// (request #135): every team playfield was entered as the shared one, and nobody in it was put out.
    /// </summary>
    [TestMethod]
    public void APlayfieldsOwnServicesHoldTheRootPlayfieldRuleCatalog()
    {
        var catalog = new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));
        var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
        SetField(manager, "<Teams>k__BackingField", new TeamService(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action()));
        SetField(manager, "<ItemTemplates>k__BackingField", StandIn(typeof(IItemTemplateCatalog)));
        SetField(manager, "<PlayfieldRules>k__BackingField", catalog);

        var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        SetField(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = Albtraum });
        SetField(playfield, "<ResourceId>k__BackingField", Albtraum);
        SetField(playfield, "<Geometry>k__BackingField", new PlayfieldGeometryData());
        SetField(playfield, "_playfieldManager", manager);
        foreach (string name in new[] { "_logger", "_playerHydrator", "_gameData", "_items", "_hashItems", "_inventoryRepository",
                     "_instanceIds", "_inventoryFlush", "_trades", "_characterSnapshot" })
            SetField(playfield, name, StandIn(typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType));
        var moves = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
        SetField(moves, "_actions", RuntimeHelpers.GetUninitializedObject(typeof(InventoryActionService)));
        SetField(playfield, "_inventoryMoves", moves);

        var services = (IServiceCollection)typeof(Playfield).GetMethod("BuildServices", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(playfield, null)!;
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.AreSame(catalog, provider.GetService<PlayfieldRuleCatalog>(), "The playfield sees the root catalog, not none or a copy.");

        SetField(playfield, "_serviceProvider", provider);
        Assert.IsTrue(TeamPlayfieldGuard.TryGetRule(playfield, out PlayfieldCopyRule rule, out bool isCopy), "The guard finds Albtraum's rule.");
        Assert.IsFalse(isCopy);
        Assert.AreEqual(Inferno, rule.Exit?.Playfield);
    }

    static object StandIn(Type type)
        => type.IsInterface ? DispatchProxy.Create(type, typeof(NullProxy)) : RuntimeHelpers.GetUninitializedObject(type);

    static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>An interface stand-in whose every call returns null; building the service graph calls none.</summary>
    public class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    static ItemSpell VicinityRow(GameDataStore data, int playfield, int terminal, FunctionType function)
    {
        using PlayfieldWorldSimulation simulation = PlayfieldWorldSimulation.Create(playfield, data.GetPlayfieldGeometry(playfield),
            data.GetPlayfieldMetaData(playfield), DestinationsCatalog.Instance, data, new StubLogger(), new ItemTemplateCatalog(data, new StubLogger()));
        object catalog = typeof(PlayfieldWorldSimulation).GetField("_triggers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(simulation)!;
        var volumes = (List<ZoneTriggerVolume>)catalog.GetType().GetField("_all", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(catalog)!;
        ZoneTriggerVolume pad = volumes.Single(v => v.DynelInstance == terminal && v.VicinityEvents != null);
        return pad.VicinityEvents!.SpellList[EventType.OnTargetInVicinity].Single(s => s.FunctionType == (int)function);
    }

    static PlayfieldDynel PortalDynel(GameDataStore data)
        => data.GetPlayfieldGeometry(Inferno).Dynels!.Dynels.Single(d => d.IdentityInstance == Portal && d.IdentityType == (int)IdentityType.Terminal);

    static DoorSession WalkIntoThePortal(InfernoWorld world, PlayfieldWorldSimulation inferno, Player player)
    {
        world.Access.Instance = inferno;
        PlayfieldDynel portal = PortalDynel(world.Data);
        player.Playfield = world.Inferno;
        return WalkInto(world.Inferno, inferno, player, new Vector3(portal.Position.X, portal.Position.Y, portal.Position.Z));
    }

    static DoorSession WalkInto(Playfield playfield, PlayfieldWorldSimulation simulation, Player player, Vector3 at)
    {
        player.Position = new Vector3(at.x + 12, at.y, at.z + 12);
        playfield.GetRequiredService<DynelRegistry>().Register(player);
        simulation.TickSoftTriggers(playfield, 0.1);
        player.Position = at;
        simulation.TickSoftTriggers(playfield, 0.1);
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

    /// <summary>Inferno (4005) with the shipped PlayfieldRules.json rules, a team service and a playfield manager.</summary>
    sealed class InfernoWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly Dictionary<int, Player> _players = new();
        internal readonly Playfield Inferno;
        internal readonly GameDataStore Data = new(new StubLogger());
        internal readonly WorldSimulationAccess Access = new();
        internal readonly GameplaySettings Settings;
        internal readonly PlayfieldRuleCatalog PlayfieldRules = new(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));

        internal InfernoWorld()
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            DestinationsCatalog.Instance.ConfigureRoot(Data.RootPath);
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            Settings = GameplaySettings.Load(Path.Combine(RepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));
            _services = new ServiceCollection()
                .AddSingleton(_teams)
                .AddSingleton(manager)
                .AddSingleton(Settings)
                .AddSingleton(PlayfieldRules)
                .AddSingleton<IGameData>(Data)
                .AddSingleton(Access)
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            Inferno = Load(AlbtraumTeamCopyTests.Inferno, AlbtraumTeamCopyTests.Inferno);
        }

        internal PlayfieldWorldSimulation Simulation(int playfield)
            => PlayfieldWorldSimulation.Create(playfield, Data.GetPlayfieldGeometry(playfield), Data.GetPlayfieldMetaData(playfield),
                DestinationsCatalog.Instance, Data, new StubLogger(), new ItemTemplateCatalog(Data, new StubLogger()));

        /// <summary>A loaded playfield (a team copy of Albtraum, or a listed playfield itself) with this world's services.</summary>
        internal Playfield Load(int id, int resource = Albtraum)
        {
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
            player.Name = "Nightmare" + id;
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 200);
            var session = new DoorSession();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Inferno;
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
                    player.Playfield = Inferno;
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
