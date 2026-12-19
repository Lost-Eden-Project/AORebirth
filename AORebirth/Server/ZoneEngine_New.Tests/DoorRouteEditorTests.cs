namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AODB.Common.RDBObjects;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The door editor (TeleportRoutes.json edited while the zone runs): a door re-routed, sent to coordinates, disabled or
/// cleared changes what the next character walking into it gets, on the running playfield, with no rebuild; somebody
/// already standing in the doorway is not thrown through it by the edit; and the file the editor writes keeps every
/// other route and always loads. Borealis (800) door C0170320 walks into a building (its own destination), and the
/// teleports row the staging DAO had for it sends it to 1186's door C00404A2.
/// </summary>
[TestClass]
public sealed class DoorRouteEditorTests
{
    const int Borealis = 800;
    const uint Door = 0xC0170320u;
    const int RoutedPlayfield = 1186;
    const uint RoutedDoor = 0xC00404A2u;

    [TestMethod]
    public void EveryRouteChangeIsLiveForTheNextCharacterThroughTheDoor()
    {
        using var world = new DoorWorld();
        PortalDestination raw = world.RawPortal();
        int rawTarget = raw.RecordsReturn
            ? ProxyPlayfieldIds.ResolveTarget(world.Data, Borealis, unchecked((int)Door), raw.PlayfieldId)
            : raw.PlayfieldId;

        DoorSession first = world.WalkIn(world.Player(1));
        Assert.AreEqual(1, first.Transfers, "With no route the door takes its own way.");
        Assert.AreEqual(rawTarget, first.Destination!.Identity.Instance);

        world.Edit(Route());
        DoorSession routed = world.WalkIn(world.Player(2));
        Assert.AreEqual(1, routed.Transfers, "The re-route is live without rebuilding the playfield.");
        Assert.AreEqual(ProxyPlayfieldIds.ResolveTarget(world.Data, Borealis, unchecked((int)Door), RoutedPlayfield),
            routed.Destination!.Identity.Instance);
        Assert.IsTrue(PortalDoorLandingResolver.TryResolveDoorLanding(world.Data.GetPlayfieldGeometry(RoutedPlayfield),
            unchecked((int)RoutedDoor), PortalDoorLandingResolver.ExitDoorClearance, out Vector3 inFront, out _));
        Assert.AreEqual(inFront.xf, routed.Landing.xf, 3f, "It lands in front of the routed door.");
        Assert.AreEqual(inFront.zf, routed.Landing.zf, 3f);

        var landing = new Vector3(150, 20, 160);
        world.Edit(new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door,
            DestinationPlayfield = RoutedPlayfield, DestinationX = landing.xf, DestinationY = landing.yf, DestinationZ = landing.zf,
            SetsSavePoint = true
        });
        Player saver = world.Player(3);
        DoorSession landed = world.WalkIn(saver);
        Assert.AreEqual(1, landed.Transfers, "A landing route sends the door's walker to the coordinates.");
        Assert.AreEqual(RoutedPlayfield, landed.Destination!.Identity.Instance, "A landing is one way: no per-door instance.");
        Assert.AreEqual(landing.xf, landed.Landing.xf, 0.01f);
        Assert.AreEqual(landing.zf, landed.Landing.zf, 0.01f);
        Assert.AreEqual(RoutedPlayfield, saver.Stats.GetOrZero(CharacterStat.ResurrectDest), "SetSavePoint saves them at the landing.");

        world.Edit(new TeleportRoute { Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door, Disabled = true });
        DoorSession refused = world.WalkIn(world.Player(4));
        Assert.AreEqual(0, refused.Transfers, "A disabled door takes nobody anywhere.");

        world.Edit();
        DoorSession again = world.WalkIn(world.Player(5));
        Assert.AreEqual(1, again.Transfers, "Clearing the route gives the door back its own way.");
        Assert.AreEqual(rawTarget, again.Destination!.Identity.Instance);
    }

    [TestMethod]
    public void TurningADoorBackOnDoesNotThrowSomeoneStandingInItThrough()
    {
        using var world = new DoorWorld(new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door, Disabled = true
        });
        Player waiting = world.Player(1);
        DoorSession session = world.WalkIn(waiting);
        Assert.AreEqual(0, session.Transfers, "Disabled from the start: walking in does nothing.");

        world.Edit();
        world.Tick();
        world.Tick();
        Assert.AreEqual(0, session.Transfers, "Standing in the doorway when it is turned back on is not walking into it.");

        world.StepOutAndBackIn(waiting);
        Assert.AreEqual(1, session.Transfers, "Stepping out and back in uses it.");
    }

    [TestMethod]
    public void DisablingOneDoorLeavesEveryOtherTriggerOnThePlayfield()
    {
        using var world = new DoorWorld();
        int portals = world.Simulation.PortalTriggerCount;
        int vicinity = world.Simulation.VicinityTriggerCount;

        world.Edit(new TeleportRoute { Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door, Disabled = true });
        Assert.AreEqual(portals - 1, world.Simulation.PortalTriggerCount, "Only the disabled door's walk-in goes.");
        Assert.AreEqual(vicinity, world.Simulation.VicinityTriggerCount);

        world.Edit();
        Assert.AreEqual(portals, world.Simulation.PortalTriggerCount);
        Assert.AreEqual(vicinity, world.Simulation.VicinityTriggerCount);
    }

    [TestMethod]
    public void TheEditorWritesOneRowPerStatelAndKeepsTheRest()
    {
        const string original = """
            {
              "Routes": [
                {"Playfield": 605, "Type": "Door", "Instance": "C001025D", "DestinationPlayfield": 1328, "DestinationType": "Door", "DestinationInstance": "C0000530"},
                {"Playfield": 4833, "Type": "Terminal", "Instance": "C00412E1", "DestinationPlayfield": 800, "X": 692.0, "Y": 72.8, "Z": 476.8, "SetSavePoint": true}
              ]
            }
            """;
        string[] kept =
        [
            "{\"Playfield\": 605, \"Type\": \"Door\", \"Instance\": \"C001025D\", \"DestinationPlayfield\": 1328, \"DestinationType\": \"Door\", \"DestinationInstance\": \"C0000530\"}",
            "{\"Playfield\": 4833, \"Type\": \"Terminal\", \"Instance\": \"C00412E1\", \"DestinationPlayfield\": 800, \"X\": 692.0, \"Y\": 72.8, \"Z\": 476.8, \"SetSavePoint\": true}"
        ];

        string routed = TeleportRoutesFile.Set(original, Route());
        foreach (string row in kept)
            StringAssert.Contains(routed, row, "Other rows are written back as they were.");
        TeleportRoute written = TeleportDestinationCatalog.Parse(routed).Single(r => r.Playfield == Borealis);
        Assert.AreEqual(RoutedDoor, written.DestinationInstance);

        string disabled = TeleportRoutesFile.Set(routed, new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door, Disabled = true
        });
        List<TeleportRoute> rows = TeleportDestinationCatalog.Parse(disabled);
        Assert.AreEqual(3, rows.Count, "Setting a statel replaces its row instead of adding a conflicting one.");
        Assert.IsTrue(rows.Single(r => r.Playfield == Borealis).Disabled);

        string cleared = TeleportRoutesFile.Clear(disabled, Borealis, (int)IdentityType.Door, Door, out bool removed);
        Assert.IsTrue(removed);
        foreach (string row in kept)
            StringAssert.Contains(cleared, row);
        Assert.AreEqual(2, TeleportDestinationCatalog.Parse(cleared).Count);
        TeleportRoutesFile.Clear(cleared, Borealis, (int)IdentityType.Door, Door, out bool again);
        Assert.IsFalse(again);

        string windows = original.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
        string roundTrip = TeleportRoutesFile.Clear(TeleportRoutesFile.Set(windows, Route()), Borealis, (int)IdentityType.Door, Door, out _);
        Assert.AreEqual(windows, roundTrip, "Setting and clearing a route gives the file back byte for byte, line endings included.");

        Assert.ThrowsExactly<FormatException>(() => TeleportRoutesFile.Set(original, new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door,
            DestinationPlayfield = RoutedPlayfield, DestinationType = (int)IdentityType.Door, DestinationInstance = 0xC0000531u
        }), "A door of another playfield than the destination is refused before anything is written.");
        Assert.ThrowsExactly<FormatException>(() => TeleportRoutesFile.Set(original, new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door,
            DestinationPlayfield = Borealis, DestinationX = 1, DestinationY = 2, DestinationZ = 3
        }), "A landing goes to another playfield.");
    }

    [TestMethod]
    public void TheDoorListShowsWhatADoorDoesAndItsRoute()
    {
        var data = new GameDataStore(new StubLogger());
        PlayfieldDynels? unrouted = data.ReadUnroutedPlayfieldDynels(Borealis);
        List<DoorTransfer> doors = DoorTransfers.Describe(Borealis, unrouted, [Route()]);
        DoorTransfer door = doors.Single(d => d.Instance == Door.ToString("X8"));
        Assert.AreEqual("Door", door.Type);
        Assert.IsTrue(door.Mechanics.Any(m => m.Kind == "walk-in" && m.DestinationPlayfield > 0));
        Assert.AreEqual("door", door.Route!.Kind);
        Assert.AreEqual(RoutedPlayfield, door.Route.DestinationPlayfield);
        Assert.AreEqual(RoutedDoor.ToString("X8"), door.Route.DestinationInstance);

        var stale = new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = 0xC0FF0320u, Disabled = true
        };
        DoorTransfers.Orphans(Borealis, unrouted, [Route(), stale], out List<string> missing);
        CollectionAssert.AreEqual(new[] { "Door C0FF0320" }, missing, "A route to a statel the playfield lacks is called out.");
    }

    static TeleportRoute Route() => new()
    {
        Playfield = Borealis, StatelType = (int)IdentityType.Door, StatelInstance = Door,
        DestinationPlayfield = RoutedPlayfield, DestinationType = (int)IdentityType.Door, DestinationInstance = RoutedDoor
    };

    /// <summary>Borealis running with its real geometry and the routes catalog, and every playfield the door can lead to.</summary>
    sealed class DoorWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly TeleportDestinationCatalog _routes;
        internal readonly GameDataStore Data;
        internal readonly PlayfieldWorldSimulation Simulation;
        internal readonly Playfield Source;
        readonly Vector3 _atDoor;

        internal DoorWorld(params TeleportRoute[] routes)
        {
            _routes = new TeleportDestinationCatalog(routes);
            Data = new GameDataStore(new StubLogger(), _routes);
            if (Data.ReadUnroutedPlayfieldDynels(Borealis) == null)
                Assert.Inconclusive("Borealis (800) Dynels.dat is not in this GameData.");
            DestinationsCatalog.Instance.ConfigureRoot(Data.RootPath);
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            var access = new WorldSimulationAccess();
            _services = new ServiceCollection()
                .AddSingleton(manager)
                .AddSingleton<IGameData>(Data)
                .AddSingleton(access)
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            Simulation = PlayfieldWorldSimulation.Create(Borealis, Data.GetPlayfieldGeometry(Borealis),
                Data.GetPlayfieldMetaData(Borealis), DestinationsCatalog.Instance, Data, new StubLogger());
            access.Instance = Simulation;
            Source = Bare(Borealis);

            PortalDestination raw = RawPortal();
            foreach (int target in new[] { raw.PlayfieldId, RoutedPlayfield })
            {
                Load(target);
                Load(ProxyPlayfieldIds.ResolveTarget(Data, Borealis, unchecked((int)Door), target));
            }

            PlayfieldDynel door = Data.GetPlayfieldGeometry(Borealis).Dynels!.Dynels
                .Single(d => d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == Door);
            _atDoor = new Vector3(door.Position.X, door.Position.Y, door.Position.Z);
        }

        internal PortalDestination RawPortal()
        {
            PlayfieldDynel raw = Data.ReadUnroutedPlayfieldDynels(Borealis)!.Dynels
                .Single(d => d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == Door);
            Assert.IsTrue(PortalDoorLandingResolver.TryReadPortal(raw, out PortalDestination portal), "800's door C0170320 is a walk-in portal.");
            return portal;
        }

        /// <summary>The door editor's write: the routes swapped in, then made live as the TeleportRoutes reload does.</summary>
        internal void Edit(params TeleportRoute[] routes)
        {
            _routes.Replace(routes, out IReadOnlyCollection<(int Playfield, int Type, uint Instance)> changed);
            Data.ReapplyTeleportRoutes(changed);
            Simulation.RebakeRoutedStatels(Source,
                changed.Where(key => key.Playfield == Borealis).Select(key => (key.Type, key.Instance)).ToArray());
        }

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Walker" + id;
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            var session = new DoorSession();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Source;
            return player;
        }

        /// <summary>Walks from a dozen metres off straight into the door, a tick at each spot.</summary>
        internal DoorSession WalkIn(Player player)
        {
            player.Position = new Vector3(_atDoor.x + 12, _atDoor.y, _atDoor.z + 12);
            Source.GetRequiredService<DynelRegistry>().Register(player);
            Tick();
            player.Position = _atDoor;
            Tick();
            return (DoorSession)player.Session!;
        }

        internal void StepOutAndBackIn(Player player)
        {
            player.Position = new Vector3(_atDoor.x + 12, _atDoor.y, _atDoor.z + 12);
            Tick();
            player.Position = _atDoor;
            Tick();
        }

        internal void Tick() => Simulation.TickSoftTriggers(Source, 0.1);

        Playfield Bare(int id)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set(playfield, "<ResourceId>k__BackingField", id);
            Set(playfield, "_serviceProvider", _services);
            Set(playfield, "_lifecycleSync", new Lock());
            return playfield;
        }

        void Load(int id) => _loaded.TryAdd(id, Bare(id));

        public void Dispose()
        {
            Simulation.Dispose();
            _services.Dispose();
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
