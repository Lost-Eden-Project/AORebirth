namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Reflection;

using AORebirth.Core.GameData;
using AORebirth.Enums;
using AORebirth.World.Collision;

using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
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

/// <summary>Whatever a client sends in flight or takes off from, the end of the flight brings its character down.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FlightEndFallTests
{
    const int PlayfieldId = 0x0FF0C0DF;

    [TestMethod]
    [DataRow(MovementAction.Update)]
    [DataRow(MovementAction.LeaveSwim)]
    [DataRow(MovementAction.LeaveSneak)]
    [DataRow(MovementAction.LeaveFrozen)]
    public void TheEndOfAFlightIsAFall(MovementAction sent)
    {
        using var rig = new Rig();
        rig.Fly(true);
        rig.Player.Position = new Vector3(50, 12, 50);
        rig.Move(MovementAction.Update, 12);
        rig.Move(sent, 12);
        rig.Run(0.5);
        Assert.AreEqual(12.0, rig.Player.Position.y, 1.0, "in flight");
        rig.Fly(false);
        rig.Run(6);
        Assert.AreEqual(0.0, rig.Player.Position.y, 0.05);
    }

    [TestMethod]
    public void ATakeOffFromTheWaterIsAFlight()
    {
        using var rig = new Rig();
        rig.Player.Motor.Vehicle.InLiquid = true;
        rig.Player.Motor.ApplyAction(MovementAction.SwitchToSwim);
        Assert.AreEqual(MovementState.Swim, rig.Player.Motor.State);
        rig.Fly(true);
        rig.Run(0.5);
        Assert.AreEqual(MovementState.Fly, rig.Player.Motor.State);
        rig.Player.Position = new Vector3(50, 12, 50);
        rig.Move(MovementAction.Update, 12);
        rig.Fly(false);
        rig.Run(6);
        Assert.AreEqual(0.0, rig.Player.Position.y, 0.05);
    }

    sealed class Rig : IDisposable
    {
        readonly Session _session = new();
        readonly ServiceProvider _services;
        readonly PlayfieldWorldSimulation _world;

        internal Rig()
        {
            var data = new GameDataStore(new StubLogger());
            DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
            var corners = new[] { new NVector3(0, 0, 0), new NVector3(100, 0, 0), new NVector3(100, 0, 100), new NVector3(0, 0, 100) };
            var floor = new List<CollisionTriangle> { new(0, 1, 3), new(1, 2, 3), new(3, 1, 0), new(3, 2, 1) };
            _world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData
            {
                Collision = new PlayfieldCollisionSet(PlayfieldId,
                    [new CollisionTriangleMesh(corners, floor.ToArray(), cellId: null, source: "floor")], terrain: null)
            }, null, DestinationsCatalog.Instance, data, new StubLogger());
            var locality = new PlayfieldLocality(PlayfieldId, null);
            _services = new ServiceCollection().AddSingleton(locality).AddSingleton(new DynelRegistry())
                .AddSingleton(new WorldSimulationAccess { Instance = _world }).BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(PlayfieldId, _services);
            typeof(Playfield).GetField("<MetaData>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(playfield, new PlayfieldMetaData { PlayfieldId = PlayfieldId });
            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 4400 }, new StubLogger(), items) { FirstName = "Flyer" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 4400, items);
            Player.Playfield = playfield;
            Player.Position = new Vector3(50, 0, 50);
            Player.Stats.Set(CharacterStat.CurrentMovementMode, (int)MovementState.Run, StatDetail.Base);
            Player.Stats.Set(CharacterStat.RunSpeed, 500, StatDetail.Base);
            Player.EnterOnline(_session);
            _session.BindPlayer(Player);
            Player.MarkClientInPlay(DateTime.UtcNow);
            locality.RegisterDynel(Player);
            Run(0.2);
        }

        internal Player Player { get; }

        internal void Fly(bool may)
        {
            Player.Stats.Set(CharacterStat.IsVehicle, may ? 1 : 0, StatDetail.Base);
            Run(0.1);
        }

        internal void Run(double seconds)
        {
            for (double at = 0; at < seconds; at += 1.0 / 32.0)
                Player.Motor.Tick(1.0 / 32.0);
        }

        internal void Move(MovementAction action, float y) => new CharDCMoveMessageHandler().Handle(new CharDCMoveMessage
        {
            Identity = Player.Identity, MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
            Position = new LostEden.Protocol.GameData.Vector3(50, y, 50), Heading = new LostEden.Protocol.GameData.Quaternion(0, 0, 0, 1)
        }, _session);

        public void Dispose()
        {
            _services.Dispose();
            _world.Dispose();
        }
    }

    sealed class Session : ZoneEngine_New.Core.Network.IZoneSession
    {
        public ZoneEngine_New.Core.Network.SessionState State { get; set; } = ZoneEngine_New.Core.Network.SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = ZoneEngine_New.Core.Network.SessionState.Closed;
    }
}
