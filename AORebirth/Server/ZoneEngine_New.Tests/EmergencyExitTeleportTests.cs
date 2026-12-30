namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bugs 1126, 1309 and 1334: the Emergency Exit of the miners areas (6300 to 6306) did nothing. Its teleport names a
/// plain playfield (51100) and a destination line, and only the playfield door type (51102) was read.
/// </summary>
[TestClass]
public sealed class EmergencyExitTeleportTests
{
    const int ExitTemplate = 287656;
    const int MinersArea = 6301;
    const int SignupRoom = 6007;
    const int PlainPlayfield = 51100;

    [TestMethod]
    public void UsingTheEmergencyExitTakesThePlayerToTheSignupRoom()
    {
        var data = new GameDataStore(new StubLogger());
        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        if (!new ItemTemplateCatalog(data, new StubLogger()).TryGet(ExitTemplate, out ItemTemplate exit))
            Assert.Inconclusive("The runtime GameData has no Emergency Exit Teleport Line.");
        ItemSpell teleport = exit.SpellList[EventType.OnUse].Single(spell => spell.Is(FunctionType.TeleportProxy2));

        var loaded = new Dictionary<int, Playfield>();
        var manager = Blank<PlayfieldManager>();
        Set(manager, "_sync", new Lock());
        Set(manager, "_playfields", loaded);
        using ServiceProvider services = new ServiceCollection().AddSingleton(manager).AddSingleton<IGameData>(data)
            .AddSingleton(new DynelRegistry()).BuildServiceProvider();
        Playfield miners = Bare(MinersArea, services);
        Playfield signup = loaded[SignupRoom] = Bare(SignupRoom, services);
        Player player = TestWorld.CreatePlayer(1126);
        var session = new Session();
        session.BindPlayer(player);
        player.Session = session;
        player.Playfield = miners;

        Assert.IsTrue(ItemUseFunctions.TryExecute(ExitTemplate, player, player, teleport,
            new StubInventoryRepository(), new StubItemBuilder()));

        Assert.AreEqual(1, session.Transfers);
        Assert.AreSame(signup, session.Destination);
        // Line 1 runs from 218.7 x 183.8 to 220.3 x 181.8.
        Assert.AreEqual(219.5, session.Landing.x, 3);
        Assert.AreEqual(182.8, session.Landing.z, 3);
        Assert.AreEqual(6.0, session.Landing.y, 1);
    }

    [TestMethod]
    [DataRow(100002, 71543, DisplayName = "another playfield reference")]
    [DataRow((int)IdentityType.Playfield3, 71542, DisplayName = "a line of another playfield")]
    [DataRow((int)IdentityType.Playfield3, 6007, DisplayName = "no line")]
    public void APlainPlayfieldWithoutItsOwnDestinationLineIsStillRefused(int reference, int packed)
        => Assert.IsFalse(PortalDoorLandingResolver.TryParseProxyDestination(
            new List<object> { PlainPlayfield, SignupRoom, 0, 0, reference, packed, 0 },
            PortalDoorLandingResolver.Proxy2EntryDoorClearance, recordsReturn: false, out _));

    /// <summary>The other items written the same way land on their line too: the ICC shuttle and the two garden portals.</summary>
    [TestMethod]
    [DataRow(655, 721551, 11)]
    [DataRow(4692, 70228, 1)]
    [DataRow(4694, 70230, 1)]
    public void TheOtherPlainPlayfieldTeleportsLandOnTheirLine(int playfield, int packed, int line)
    {
        DestinationsCatalog.Instance.ConfigureRoot(new GameDataStore(new StubLogger()).RootPath);
        Assert.IsTrue(PortalDoorLandingResolver.TryParseProxyDestination(
            new List<object> { PlainPlayfield, playfield, 0, 0, (int)IdentityType.Playfield3, packed, 0 },
            PortalDoorLandingResolver.Proxy2EntryDoorClearance, recordsReturn: false, out PortalDestination destination));
        Assert.AreEqual((playfield, line), (destination.PlayfieldId, (int)destination.DestinationIndex));
        Assert.IsTrue(PortalDoorLandingResolver.TryResolveMidpointLanding(
            DestinationsCatalog.Instance, playfield, destination.DestinationIndex, out Vector3 landing, out _));
        Assert.IsTrue(landing.x > 0 && landing.z > 0, landing.ToString());
    }

    static Playfield Bare(int id, IServiceProvider services)
    {
        var playfield = Blank<Playfield>();
        Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
        Set(playfield, "<ResourceId>k__BackingField", id);
        Set(playfield, "_serviceProvider", services);
        Set(playfield, "_lifecycleSync", new Lock());
        return playfield;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    sealed class Session : IZoneSession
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
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, Quaternion heading) => TransferToPlayfield(destination, landing);
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
