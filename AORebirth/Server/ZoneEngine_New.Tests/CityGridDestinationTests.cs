namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol;
using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The Grid's Exit to Controller on the player's path: stepping into it in the Grid (pf 152 from the runtime GameData,
/// through the engine's own trigger pass) opens the window of the organization's Grid destinations, and the client's
/// answer takes the character out in front of its city's Grid House. Retail capture 20261130-015420Z. Fails if the
/// window can be answered by anyone but its owner, more than once, with a row it did not offer, from somewhere else, or
/// after the district, the organization or the Grid House stopped being there.
/// </summary>
public sealed partial class CityPlotTests
{
    const int GridPlayfield = 152;
    const int ExitToController = unchecked((int)0xC0480098);
    static readonly Vector3 AtExitToController = new(211.9, 3.8, 186.5);
    static readonly Vector3 BesideExitToController = new(205.9, 3.8, 186.5);

    /// <summary>The Grid House's Grid Door, house-local (10, 0, 2) facing along +z, so built at tile (30, 0) it stands at (130, 0, 2).</summary>
    static HouseTemplateDefinition GridWithDoor()
        => new(GridTemplate, HouseType.Grid, 1_000_000, HouseFootprint.Solid(5, 5)) { Doors = [new HouseDoorDefinition(297174, 10f, 0f, 2f, 0)] };

    static readonly Vector3 InFrontOfGridDoor = PortalDoorLandingResolver.LandingInFront(new Vector3(130, 0, 2), new Quaternion(0, 0, 0, 1),
        PortalDoorLandingResolver.ExitDoorClearance);

    // ------------------------------------------------------------------------------------------------ the wire

    [TestMethod]
    public void TheGridMessagesReadAndWriteAsRetailSendsThem()
    {
        var codec = new ZoneMessageCodec();
        byte[] retailWindow = Convert.FromHexString(
            "0061000A000100AC00000DBD170BCBD60639474D0000C350170BCBD60100000FC4000002350000C354004BB866001345617374206F66204D6565746D6564"
            + "657265200000002300000002000002530000C354004BB852001B546865206861756E74656420666F72657374206F7574736B697274000000AF0000000400"
            + "00138A0000C4190000C0000012436974792047726964207465726D696E616C000000000000000061000000048494FD4F");
        var character = new Identity(IdentityType.SimpleChar, 0x170BCBD6);
        var window = new GridDestinationSelectMessage
        {
            Identity = character,
            Destinations =
            [
                new GridDestination { Unknown1 = 0x235, Identity = new Identity((IdentityType)0xC354, 0x004BB866), Name = "East of Meetmedere ", Unknown2 = 0x23, Unknown3 = 2 },
                new GridDestination { Unknown1 = 0x253, Identity = new Identity((IdentityType)0xC354, 0x004BB852), Name = "The haunted forest outskirt", Unknown2 = 0xAF, Unknown3 = 4 },
                new GridDestination { Unknown1 = 0x138A, Identity = new Identity((IdentityType)CityService.CityIdentityType, 0xC000), Name = CityService.CityGridTerminalName }
            ],
            Token = new Identity((IdentityType)4, unchecked((int)0x8494FD4F))
        };
        byte[] written = codec.Serialize(window, 0xDBD, 0x170BCBD6);
        CollectionAssert.AreEqual(retailWindow[2..], written[2..], "the window is retail's bytes after the packet id");

        var read = (GridDestinationSelectMessage)codec.Deserialize(written).Body!;
        Assert.AreEqual(3, read.Destinations.Count);
        Assert.AreEqual(CityService.CityGridTerminalName, read.Destinations[2].Name);
        Assert.AreEqual(window.Token, read.Token);

        GridSelectedMessage choice = ReadAnswer("0161000000048494FD4F000000020000138A0000C4190000C000");
        Assert.AreEqual((byte)0x61, choice.TokenType);
        Assert.AreEqual(window.Token, choice.Token);
        Assert.AreEqual(2, choice.Index);
        Assert.AreEqual(0x138A, choice.Playfield);
        Assert.AreEqual(new Identity((IdentityType)CityService.CityIdentityType, 0xC000), choice.Destination);
        Assert.AreEqual(character, choice.Identity);

        GridSelectedMessage closed = ReadAnswer("0161000000048494FD4FFFFFFFFF000000000000000000000000");
        Assert.AreEqual(CityService.GridClosedIndex, closed.Index);

        static GridSelectedMessage ReadAnswer(string body)
        {
            byte[] tail = Convert.FromHexString("3A322A4A0000C350170BCBD6" + body);
            byte[] packet = new byte[16 + tail.Length];
            Convert.FromHexString("DFDF000A00010000170BCBD600000002").CopyTo(packet, 0);
            packet[6] = (byte)(packet.Length >> 8);
            packet[7] = (byte)packet.Length;
            tail.CopyTo(packet, 16);
            DecodedMessage decoded = new ZoneMessageCodec().Deserialize(packet);
            Assert.IsFalse(decoded.ReadFailed, "the client's answer reads");
            return (GridSelectedMessage)decoded.Body!;
        }
    }

    // ------------------------------------------------------------------------------------------------ the player's path

    [TestMethod]
    public void TheExitToControllerOffersTheCityAndTakesTheMemberOutInFrontOfItsGridHouseOnce()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);
        rig.Member.Stats.Set(CharacterStat.ExternalPlayfieldInstance, Playfield, StatDetail.Base);
        rig.Member.Stats.Set(CharacterStat.ExternalDoorInstance, 12345, StatDetail.Base);

        GridDestinationSelectMessage window = scene.StepIn();
        GridDestination city = window.Destinations.Single();
        Assert.AreEqual(Playfield, city.Unknown1, "the row names the city's playfield");
        Assert.AreEqual(new Identity((IdentityType)CityService.CityIdentityType, 0xC000), city.Identity, "and its controller as the client names it");
        Assert.AreEqual(CityService.CityGridTerminalName, city.Name);
        Assert.AreEqual(rig.Member.Identity, window.Identity);
        Assert.AreEqual((IdentityType)4, window.Token.Type);

        // Standing in the beam does not open it again.
        scene.Step(AtExitToController);
        Assert.AreEqual(1, scene.Windows.Count);

        scene.Answer(Choice(window, 0));
        // Retail's client closes the window right after its choice; then a replay of the same choice.
        scene.Answer(Closed(window));
        scene.Answer(Choice(window, 0));

        var move = scene.Transfers.Single();
        Assert.AreSame(rig.Field, move.World, "the member goes to the city playfield");
        Assert.AreEqual(InFrontOfGridDoor.x, move.Landing.x, 0.001);
        Assert.AreEqual(InFrontOfGridDoor.y, move.Landing.y, 0.001);
        Assert.AreEqual(InFrontOfGridDoor.z, move.Landing.z, 0.001);
        Assert.AreEqual(0, rig.Member.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance), "no door back into the Grid is kept");
        Assert.AreEqual(0, rig.Member.Stats.GetOrZero(CharacterStat.ExternalDoorInstance));
    }

    /// <summary>
    /// Nobody has entered the city's playfield yet, so its terrain is not in memory. Reading it took 58 ms of the Grid's
    /// tick for everybody in it; now it is read on another thread and the member goes when it is there, once.
    /// </summary>
    [TestMethod]
    [Timeout(20000)]
    public void AGridChoiceToAPlayfieldNotInMemoryReadsItOffTheTickAndThenTakesTheMemberOnce()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);
        GridDestinationSelectMessage window = scene.StepIn();
        rig.GeometryLoaded = false;

        scene.Answer(Choice(window, 0));
        scene.Answer(Choice(window, 0));
        Assert.AreEqual(0, scene.Transfers.Count, "nothing moves until the terrain is read");
        scene.DrainWhenQueued();

        Assert.AreEqual(1, scene.Transfers.Count, "one choice, one move. " + rig.Log.Problems);
        Assert.AreEqual(InFrontOfGridDoor.x, scene.Transfers[0].Landing.x, 0.001);
        Assert.AreEqual(1, rig.GeometryReads.Count);
        Assert.AreNotEqual(Environment.CurrentManagedThreadId, rig.GeometryReads.Single(), "the tick does not read files");
    }

    /// <summary>What may have changed while the terrain was read is checked again: the place, the organization, a move.</summary>
    [TestMethod]
    [Timeout(20000)]
    [DataRow("walked off")]
    [DataRow("left the organization")]
    [DataRow("is moving")]
    [DataRow("left the Grid")]
    public void AGridChoiceIsCheckedAgainOnceItsPlayfieldIsRead(string change)
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);
        GridDestinationSelectMessage window = scene.StepIn();
        rig.GeometryLoaded = false;
        scene.Answer(Choice(window, 0));

        switch (change)
        {
            case "walked off":
                rig.Member.Position = new Vector3(AtExitToController.x - CityService.GridSelectRange - 1, AtExitToController.y, AtExitToController.z);
                break;
            case "left the organization":
                rig.RemoveFromOrganization(rig.Member);
                rig.Member.Organization = null;
                break;
            case "is moving":
                ((Session)rig.Member.Session!).State = SessionState.Connected;
                break;
            case "left the Grid":
                rig.Member.Playfield = rig.Field;
                break;
        }

        scene.DrainWhenQueued();
        rig.Member.Playfield = scene.Grid;
        Assert.AreEqual(0, scene.Transfers.Count, "a member who " + change + " is not taken anywhere");
    }

    [TestMethod]
    public void AnAnswerThatIsNotTheWindowAsOfferedMovesNoOne()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);

        var forged = new List<Func<GridDestinationSelectMessage, GridSelectedMessage>>
        {
            w => Edit(Choice(w, 0), m => m.Token = new Identity((IdentityType)4, w.Token.Instance + 1)),
            w => Edit(Choice(w, 0), m => m.Token = new Identity(IdentityType.SimpleChar, w.Token.Instance)),
            w => Choice(w, 1),
            w => Edit(Choice(w, 0), m => m.Playfield = Playfield + 1),
            w => Edit(Choice(w, 0), m => m.Destination = new Identity((IdentityType)CityService.CityIdentityType, 0xC001)),
        };
        foreach (Func<GridDestinationSelectMessage, GridSelectedMessage> forge in forged)
        {
            GridDestinationSelectMessage window = scene.StepIn();
            scene.Answer(forge(window));
            // A refused answer uses the window up: the honest choice after it moves no one either.
            scene.Answer(Choice(window, 0));
            scene.Step(BesideExitToController);
        }

        Assert.AreEqual(0, scene.Transfers.Count, "no forged row, window or index moves the member");
    }

    [TestMethod]
    public void OnlyTheWindowsOwnCharacterCanAnswerIt()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);
        GridDestinationSelectMessage window = scene.StepIn();

        // The member's choice under another character's identity, and the buyer (who opened no window) sending it as its own.
        scene.Answer(Edit(Choice(window, 0), m => m.Identity = rig.Buyer.Identity));
        new GridSelectedMessageHandler(rig.Cities).Handle(Edit(Choice(window, 0), m => m.Identity = rig.Buyer.Identity), rig.Buyer.Session!);
        Assert.AreEqual(0, scene.Transfers.Count);
        Assert.AreEqual(0, ((Session)rig.Buyer.Session!).Transfers.Count);

        scene.Answer(Choice(window, 0));
        Assert.AreEqual(1, scene.Transfers.Count, "the owner's own answer still stands");
    }

    [TestMethod]
    public void AnOpenWindowIsNoWayOutOfAnywhereElse()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);

        // Walked off from the Exit to Controller with the window still open.
        GridDestinationSelectMessage window = scene.StepIn();
        rig.Member.Position = new Vector3(AtExitToController.x - CityService.GridSelectRange - 1, AtExitToController.y, AtExitToController.z);
        scene.Answer(Choice(window, 0));

        // Left the Grid (here: back onto the city playfield) with the window still open.
        rig.Member.Position = BesideExitToController;
        scene.Step(BesideExitToController);
        window = scene.StepIn();
        rig.Member.Playfield = rig.Field;
        scene.Answer(Choice(window, 0));
        rig.Member.Playfield = scene.Grid;

        // A move already under way.
        scene.Step(BesideExitToController);
        window = scene.StepIn();
        ((Session)rig.Member.Session!).State = SessionState.Connected;
        scene.Answer(Choice(window, 0));

        Assert.AreEqual(0, scene.Transfers.Count);
    }

    [TestMethod]
    public void TheDistrictOrganizationAndGridHouseAreCheckedWhenTheAnswerComes()
    {
        using var rig = new Rig(grid: GridWithDoor());
        BuildGridHouse(rig);
        using var scene = new GridScene(rig, rig.Member);

        // The member leaves the organization while its window is open.
        GridDestinationSelectMessage window = scene.StepIn();
        rig.RemoveFromOrganization(rig.Member);
        rig.Member.Organization = null;
        int texts = scene.Texts;
        scene.Answer(Choice(window, 0));
        Assert.AreEqual(0, scene.Transfers.Count, "an ex-member is not taken to the city");
        Assert.AreEqual(texts + 1, scene.Texts, "and is told the destination is gone");

        // The buyer's window is open when the district goes to someone else.
        using var buyer = new GridScene(rig, rig.Buyer);
        window = buyer.StepIn();
        rig.UnloadCity();
        rig.Store.SellToSomeoneElse(Playfield, 0, OrganizationId + 1);
        rig.Cities.SyncNow();
        rig.LoadCity();
        buyer.Answer(Choice(window, 0));
        Assert.AreEqual(0, buyer.Transfers.Count, "a district the organization lost takes no one there");
    }

    [TestMethod]
    public void WithoutAGridHouseTheExitToControllerOnlySaysSo()
    {
        using var rig = new Rig(grid: GridWithDoor());
        rig.GiveDistrict();
        using var scene = new GridScene(rig, rig.Member);
        int texts = scene.Texts;
        scene.Step(AtExitToController);
        Assert.AreEqual(0, scene.Windows.Count, "no window without a Grid House");
        Assert.AreEqual(texts + 1, scene.Texts, "the member is told why");

        // An answer to a window never opened.
        scene.Answer(new GridSelectedMessage
        {
            Identity = rig.Member.Identity, Token = new Identity((IdentityType)4, 1), Index = 0, Playfield = Playfield,
            Destination = new Identity((IdentityType)CityService.CityIdentityType, 0xC000)
        });
        Assert.AreEqual(0, scene.Transfers.Count);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    /// <summary>The district bought and a headquarters and Grid House built on it, through the city terminal as players do.</summary>
    static void BuildGridHouse(Rig rig)
    {
        // The rig's city playfield has no spawner for a house's doors; it is not loaded here while the houses go up.
        rig.UnloadCity();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item grid = rig.GiveItem(rig.Buyer, GridItem, GridTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(grid, GridTemplate, 30, 0)));
        rig.Settle();
        Assert.AreEqual(2, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "the headquarters and the Grid House stand");
        rig.LoadCity();
    }

    static GridSelectedMessage Choice(GridDestinationSelectMessage window, int index) => new()
    {
        Identity = window.Identity,
        Token = window.Token,
        Index = index,
        Playfield = window.Destinations[0].Unknown1,
        Destination = window.Destinations[0].Identity
    };

    static GridSelectedMessage Edit(GridSelectedMessage message, Action<GridSelectedMessage> change)
    {
        change(message);
        return message;
    }

    static GridSelectedMessage Closed(GridDestinationSelectMessage window) => new()
    {
        Identity = window.Identity, Token = window.Token, Index = CityService.GridClosedIndex
    };

    /// <summary>A walk-in beam that opens the Grid window: where it is, a spot in it and a spot beside it.</summary>
    sealed record GridBeam(int PlayfieldId, int Instance, Vector3 At, Vector3 Beside)
    {
        /// <summary>The Grid's Exit to Controller (pf 152, OnEnter OrganizationGrid).</summary>
        internal static readonly GridBeam ExitToController = new(GridPlayfield, CityPlotTests.ExitToController, AtExitToController, BesideExitToController);
    }

    /// <summary>One character beside a Grid beam (the Grid's Exit to Controller unless told), its playfield's walk-in pads as the engine bakes them.</summary>
    sealed class GridScene : IDisposable
    {
        readonly Rig _rig;
        readonly Player _player;
        readonly PlayfieldWorldSimulation _world;
        readonly ServiceProvider _services;
        readonly ZoneEngine_New.Core.Playfield.Playfield? _left;

        /// <param name="landControl">The engine's land control service, as every playfield's services carry it; none when null.</param>
        /// <param name="beam">The beam stepped into, from the runtime GameData's Dynels.dat; the Grid's Exit to Controller when null.</param>
        internal GridScene(Rig rig, Player player, ZoneEngine_New.Core.LandControl.LandControlService? landControl = null, GridBeam? beam = null)
        {
            _rig = rig;
            _player = player;
            Beam = beam ?? GridBeam.ExitToController;
            int playfieldId = Beam.PlayfieldId;
            var data = new GameDataStore(rig.Log);
            PlayfieldGeometryData geometry = data.GetPlayfieldGeometry(playfieldId);
            if (geometry.Dynels?.Dynels.Any(d => d.IdentityInstance == Beam.Instance) != true)
                Assert.Inconclusive("The runtime GameData at " + data.RootPath + " has no Grid beam " + Beam.Instance.ToString("X8") + " on " + playfieldId);

            DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
            _world = PlayfieldWorldSimulation.Create(playfieldId, geometry, data.GetPlayfieldMetaData(playfieldId), DestinationsCatalog.Instance,
                data, rig.Log, new ItemTemplateCatalog(data, rig.Log));

            Grid = Blank<ZoneEngine_New.Core.Playfield.Playfield>();
            var registry = new DynelRegistry();
            Set(Grid, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = playfieldId });
            Set(Grid, "<ResourceId>k__BackingField", playfieldId);
            Set(Grid, "_tickSync", new Lock());
            Set(Grid, "_lifecycleSync", new Lock());
            Set(Grid, "_inbound", new PlayfieldInboundQueue());
            Set(Grid, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(Grid, "_dynelRegistry", registry);
            Set(Grid, "_logger", rig.Log);
            Set(Grid, "<Geometry>k__BackingField", geometry);
            IServiceCollection services = new ServiceCollection().AddSingleton(registry).AddSingleton(rig.Cities).AddSingleton<IGameData>(data)
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(playfieldId, null))
                .AddSingleton(new WorldSimulationAccess { Instance = _world })
                .AddSingleton(Fake<IInventoryRepository>()).AddSingleton<IItemBuilder>(new Items());
            if (landControl != null)
                services.AddSingleton(landControl);
            _services = services.BuildServiceProvider();
            Set(Grid, "_serviceProvider", _services);

            _left = player.Playfield;
            _left?.GetRequiredService<DynelRegistry>().UnregisterExact(player);
            player.Playfield = Grid;
            player.Position = Beam.Beside;
            registry.Register(player);
            Step(Beam.Beside);
            rig.Log.Reset();
        }

        internal ZoneEngine_New.Core.Playfield.Playfield Grid { get; }

        internal GridBeam Beam { get; }

        Session Session => (Session)_player.Session!;

        internal List<GridDestinationSelectMessage> Windows { get { lock (Session.Sent) return Session.Sent.OfType<GridDestinationSelectMessage>().ToList(); } }

        internal int Texts { get { lock (Session.Sent) return Session.Sent.OfType<FormatFeedbackMessage>().Count(); } }

        internal List<(ZoneEngine_New.Core.Playfield.Playfield World, Vector3 Landing, Quaternion Heading)> Transfers
        {
            get { lock (Session.Transfers) return Session.Transfers.ToList(); }
        }

        /// <summary>One trigger pass with the character at <paramref name="at"/>.</summary>
        internal void Step(Vector3 at)
        {
            _player.Position = at;
            _world.TickSoftTriggers(Grid, 0.1);
        }

        /// <summary>Steps into the beam and returns the one window it opened.</summary>
        internal GridDestinationSelectMessage StepIn()
        {
            int before = Windows.Count;
            Step(Beam.At);
            List<GridDestinationSelectMessage> windows = Windows;
            Assert.AreEqual(before + 1, windows.Count, "stepping into the Grid beam opens one window. " + _rig.Log.Problems);
            return windows[^1];
        }

        /// <summary>The Grid's next tick, once something from another thread is queued for it.</summary>
        internal void DrainWhenQueued()
        {
            var queue = (PlayfieldInboundQueue)typeof(ZoneEngine_New.Core.Playfield.Playfield)
                .GetField("_inbound", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Grid)!;
            var sync = (Lock)typeof(ZoneEngine_New.Core.Playfield.Playfield)
                .GetField("_tickSync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Grid)!;
            Assert.IsTrue(SpinWait.SpinUntil(() => queue.HasPendingItems, TimeSpan.FromSeconds(10)), "the answer comes back to the tick. " + _rig.Log.Problems);
            lock (sync)
                queue.Drain(null!, null!, Grid);
        }

        /// <summary>The client's answer, through the engine's handler for it.</summary>
        internal void Answer(GridSelectedMessage message) => new GridSelectedMessageHandler(_rig.Cities).Handle(message, _player.Session!);

        public void Dispose()
        {
            Grid.GetRequiredService<DynelRegistry>().UnregisterExact(_player);
            if (_left != null)
            {
                _player.Playfield = _left;
                _left.GetRequiredService<DynelRegistry>().Register(_player);
            }

            _world.Dispose();
            _services.Dispose();
        }
    }

    sealed partial class Rig
    {
        /// <summary>The city playfield is no longer loaded on this instance: published district changes are not applied to it.</summary>
        internal void UnloadCity()
        {
            lock ((Lock)Get(_manager, "_sync"))
                ((Dictionary<int, ZoneEngine_New.Core.Playfield.Playfield>)Get(_manager, "_playfields")).Remove(Playfield);
        }

        internal void LoadCity()
        {
            lock ((Lock)Get(_manager, "_sync"))
                ((Dictionary<int, ZoneEngine_New.Core.Playfield.Playfield>)Get(_manager, "_playfields"))[Playfield] = _world;
        }
    }
}
