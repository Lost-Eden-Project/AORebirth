namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

using AORebirth.Core.GameData;
using AORebirth.Enums;
using AORebirth.World.Collision;

using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Identity = LostEden.Protocol.GameData.Identity;
using IdentityType = LostEden.Protocol.GameData.IdentityType;
using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A GM's client moves are judged like any player's, so what a GM feels while testing is what players feel. The locked door
/// and dungeon floor checks have their GM cases in <see cref="LockedDoorPassageTests"/> and <see cref="DungeonFloorCrossingTests"/>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class GmMovementTests
{
    const int PlayfieldId = 0x0FF0C0E0;

    [TestMethod]
    public void TheShippedModeIsTheServersOwnMovement()
        => Assert.AreEqual(GameplayMovementMode.Authoritative, new GameplayMovement().Mode);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void AHopIsPulledBack(int gmLevel)
    {
        using var rig = new Rig(gmLevel);
        rig.Move(MovementAction.ForwardStart, 50, 0);
        rig.Run(0.2);
        double before = rig.Player.Position.x;
        rig.Move(MovementAction.Update, 95, 0);
        Assert.AreEqual(before, rig.Player.Position.x, 5.0);
        Assert.IsTrue(rig.Session.Teleports.Count > 0, "and the client is put back");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void AHeightNoJumpReachesIsPulledBack(int gmLevel)
    {
        using var rig = new Rig(gmLevel);
        rig.Move(MovementAction.Update, 50, 40);
        Assert.AreEqual(0.0, rig.Player.Position.y, 0.1);
        Assert.IsTrue(rig.Session.Teleports.Count > 0, "and the client is put back");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void AStandingClientDoesNotWalkByReports(int gmLevel)
    {
        using var rig = new Rig(gmLevel);
        for (int i = 1; i <= 10; i++)
            rig.Move(MovementAction.Update, 50 + (i * 0.6f), 0);
        Assert.AreEqual(50.0, rig.Player.Position.x, 0.01);
        Assert.IsTrue(rig.Session.Teleports.Count > 0, "and the client is put back");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void AStartAndStopInOneBurstHoldsFire(int gmLevel)
    {
        using var rig = new Rig(gmLevel);
        rig.Move(MovementAction.ForwardStart, 50, 0);
        rig.Move(MovementAction.ForwardStop, 53, 0);
        Assert.AreEqual(53.0, rig.Player.Position.x, 0.01);
        Assert.IsTrue(rig.Player.Motor.HoldsFire, "guns wait as long as the way takes");
    }

    /// <summary>.tp on the GM's own playfield, on the ground, high above it and with the height left to the ground.</summary>
    [TestMethod]
    [DataRow("90 0 50", 0f)]
    [DataRow("90 30 50", 30f)]
    [DataRow("90 50", 0f)]
    public void TheTeleportCommandIsNotPulledBack(string where, float height)
    {
        using var rig = new Rig(1);
        rig.Move(MovementAction.ForwardStart, 50, 0);
        rig.Command(where);
        Assert.AreEqual(90.0, rig.Player.Position.x, 0.01);
        Assert.AreEqual(height, rig.Player.Position.yf, 0.1f);

        // Sent before the client heard of the teleport.
        rig.Move(MovementAction.ForwardStop, 51, 0);
        Assert.AreEqual(90.0, rig.Player.Position.x, 0.01, "a report from before the teleport does not undo it");
        for (int i = 0; i < 120; i++)
        {
            rig.Run(1.0 / 32.0);
            if (i % 8 == 0)
                rig.Move(MovementAction.Update, 90, rig.Player.Position.yf);
        }

        Assert.AreEqual(0.0, rig.Player.Position.y, 0.05, "it came down");
        rig.Move(MovementAction.ForwardStart, 90, 0);
        rig.Run(0.25);
        rig.Move(MovementAction.ForwardStop, 91, 0);
        Assert.AreEqual(91.0, rig.Player.Position.x, 0.01, "and walks on from there");
        Assert.AreEqual(1, rig.Session.Teleports.Count, "the teleport itself, and no pull-back");
    }

    sealed class Rig : IDisposable
    {
        readonly ServiceProvider _services;
        readonly PlayfieldWorldSimulation _world;
        readonly GameDataStore _data;

        internal Rig(int gmLevel)
        {
            var data = _data = new GameDataStore(new StubLogger());
            DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
            var corners = new[] { new NVector3(0, 0, 0), new NVector3(100, 0, 0), new NVector3(100, 0, 100), new NVector3(0, 0, 100) };
            var floor = new List<CollisionTriangle> { new(0, 1, 3), new(1, 2, 3), new(3, 1, 0), new(3, 2, 1) };
            _world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData
            {
                Collision = new PlayfieldCollisionSet(PlayfieldId,
                    [new CollisionTriangleMesh(corners, floor.ToArray(), cellId: null, source: "floor")], terrain: null)
            }, null, DestinationsCatalog.Instance, data, new StubLogger());
            var locality = new PlayfieldLocality(PlayfieldId, null);
            var registry = new DynelRegistry();
            _services = new ServiceCollection().AddSingleton(locality).AddSingleton(registry)
                .AddSingleton(new WorldSimulationAccess { Instance = _world }).BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(PlayfieldId, _services);
            typeof(Playfield).GetField("<MetaData>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(playfield, new PlayfieldMetaData { PlayfieldId = PlayfieldId });
            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 4401 }, new StubLogger(), items) { FirstName = "Judged" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 4401, items);
            Player.Playfield = playfield;
            Player.Position = new Vector3(50, 0, 50);
            Player.Stats.Set(CharacterStat.CurrentMovementMode, (int)MovementState.Run, StatDetail.Base);
            Player.Stats.Set(CharacterStat.GmLevel, gmLevel, StatDetail.Base);
            Player.EnterOnline(Session);
            Session.BindPlayer(Player);
            Player.MarkClientInPlay(DateTime.UtcNow);
            registry.Register(Player);
            locality.RegisterDynel(Player);
            Player.Motor.Warp(new Vector3(50, 0, 50));
            Run(0.2);
        }

        internal Session Session { get; } = new();

        internal Player Player { get; }

        internal void Run(double seconds)
        {
            for (double at = 0; at < seconds; at += 1.0 / 32.0)
                Player.Motor.Tick(1.0 / 32.0);
        }

        /// <summary>The GM types .tp with these coordinates and this playfield.</summary>
        internal void Command(string where) => new TeleportCommand(
                new Lazy<PlayfieldManager>(() => throw new InvalidOperationException("the playfield is this one")), _data)
            .Execute(new GmCommandContext(Session, Player, [.. where.Split(' '), PlayfieldId.ToString(CultureInfo.InvariantCulture)]));

        internal void Move(MovementAction action, float x, float y) => new CharDCMoveMessageHandler().Handle(new CharDCMoveMessage
        {
            Identity = Player.Identity, MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
            Position = new LostEden.Protocol.GameData.Vector3(x, y, 50), Heading = new LostEden.Protocol.GameData.Quaternion(0, 0, 0, 1)
        }, Session);

        public void Dispose()
        {
            _services.Dispose();
            _world.Dispose();
        }
    }

    sealed class Session : ZoneEngine_New.Core.Network.IZoneSession
    {
        internal readonly List<Vector3> Teleports = new();
        public ZoneEngine_New.Core.Network.SessionState State { get; set; } = ZoneEngine_New.Core.Network.SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) => Teleports.Add(landing);
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = ZoneEngine_New.Core.Network.SessionState.Closed;
    }
}
