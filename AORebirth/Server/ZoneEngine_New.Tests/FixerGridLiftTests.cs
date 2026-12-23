namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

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
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug 1223: each Fixer Grid lift lands 2.3 m from the next one's pad. Pads were ignored for half a second after a lift,
/// so only a walker reached the top; and a move already on its way when the lift took the player drew a second teleport.
/// Runs on the shipped playfield 4107, with time stepped by the test.
/// </summary>
[TestClass]
public sealed class FixerGridLiftTests
{
    const int FixerGrid = 4107;
    const int GroundPad = unchecked((int)0xC00A100B);
    const double Step = 0.05;

    [TestMethod]
    [DataRow(1)]
    [DataRow(1000)]
    [DataRow(3000)]
    public void ARunnerRidesEveryLiftToTheTop(int runSpeed)
    {
        using var rig = Rig.Open(runSpeed);
        int lifts = 0;
        for (double t = 0; t < 30 && rig.Player.Position.y < 100; t += Step)
        {
            Vector3 before = rig.Player.Position;
            rig.Face(rig.NextUpPad());
            rig.Send(lifts == 0 && t == 0 ? MovementAction.ForwardStart : MovementAction.Update, before);
            rig.Tick();
            if (rig.Player.Position.y < before.y + 5)
                continue;

            lifts++;
            Vector3 landing = rig.Player.Position;
            // Sent before the client heard of the lift.
            rig.Send(MovementAction.Update, before);
            Assert.AreEqual(landing.y, rig.Player.Position.y, 0.3, "the late move does not undo the lift");
        }

        Assert.IsTrue(rig.Player.Position.y > 100, "stuck at " + rig.Player.Position + " after " + lifts + " lifts");
        Assert.AreEqual(10, lifts, "straight up, one floor at a time");
        Assert.AreEqual(0, rig.Session.PullBacks, "nothing an honest runner sends is corrected");
    }

    /// <summary>EXPLOIT: the place a lift took the player from, sent again and again, must not ride it again.</summary>
    [TestMethod]
    public void ReportingTheOldPadDoesNotRideTheLiftAgain()
    {
        using var rig = Rig.Open(1000);
        Vector3 pad = rig.RideFirstLift();
        int rides = rig.Session.Lifts;

        for (int i = 0; i < 10; i++)
        {
            rig.Send(MovementAction.Update, pad);
            rig.Tick();
        }

        Assert.AreEqual(rides, rig.Session.Lifts);
        Assert.IsTrue(rig.Player.Position.y > 10);
    }

    /// <summary>EXPLOIT: the landing and the old pad reported in turn must not ride the same lift every tick.</summary>
    [TestMethod]
    public void AlternatingLandingAndPadDoesNotRideTheLiftEveryTick()
    {
        using var rig = Rig.Open(3000);
        Vector3 pad = rig.Pad(GroundPad);
        rig.RideFirstLift();
        int lift = rig.Session.LastLift;
        Vector3 landing = rig.Player.Position;

        // Test time runs ahead of the clock the rest is measured on, so none of these is half a second later.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int again = 0;
        for (int i = 0; i < 40; i++)
        {
            int before = rig.Session.Lifts;
            rig.Send(MovementAction.Update, landing);
            rig.Send(MovementAction.Update, pad);
            rig.Tick();
            // Another lift on the way is an ordinary ride.
            if (rig.Session.Lifts > before && rig.Session.LastLift == lift)
                again++;
        }

        int allowed = (int)(clock.Elapsed.TotalSeconds / 0.5);
        Assert.IsTrue(again <= allowed, "ridden " + again + " more times");
    }

    /// <summary>A pad a lift lands the player in waits until they leave it, as an arrival anywhere does.</summary>
    [TestMethod]
    public void APadThePlayerLandsInWaitsUntilTheyLeaveIt()
    {
        using var rig = Rig.Open(1000);
        Vector3 pad = rig.Pad(GroundPad);
        rig.World.LandCharacter(rig.Player.Identity.Instance, pad);
        rig.Player.Position = pad;

        rig.Triggers();
        rig.Triggers();
        Assert.AreEqual(0, rig.Session.Lifts, "standing where they landed");

        rig.Player.Position = new Vector3(pad.x + 3, pad.y, pad.z);
        rig.Triggers();
        Assert.AreEqual(0, rig.Session.Lifts, "stepping off");

        rig.Player.Position = pad;
        rig.Triggers();
        Assert.AreEqual(1, rig.Session.Lifts, "and back on");
    }

    /// <summary>Late moves of a teleport on one level cannot be told from new ones, so its pads still pause.</summary>
    [TestMethod]
    public void OnlyALiftToAnotherHeightSkipsThePause()
    {
        using var rig = Rig.Open(1000);
        rig.Send(MovementAction.FullStop, rig.Player.Position);
        Vector3 at = rig.Player.Position;

        Assert.IsTrue(rig.Player.Motor.HoldsLateMovesFor(new Vector3(at.x, at.y + 10, at.z)));
        Assert.IsFalse(rig.Player.Motor.HoldsLateMovesFor(new Vector3(at.x + 30, at.y, at.z)));
    }

    sealed class Rig : IDisposable
    {
        static readonly string[] Clocks =
            ["_moveBudgetUtc", "_placedUtc", "_lastAcceptedMoveUtc", "_lastJumpCorrectionUtc", "_airborneSinceUtc"];

        readonly CharDCMoveMessageHandler _moves = new();
        readonly PlayfieldGeometryData _geometry;
        readonly Playfield _playfield;
        readonly ServiceProvider _services;

        internal readonly Session Session = new();
        internal readonly Player Player;
        internal readonly PlayfieldWorldSimulation World;

        internal static Rig Open(int runSpeed)
        {
            var data = new GameDataStore(new StubLogger());
            if (!File.Exists(Path.Combine(data.RootPath, "Playfields", FixerGrid.ToString(), "Surfaces.dat")))
                Assert.Inconclusive("The runtime GameData has no Fixer Grid.");
            return new Rig(data, runSpeed);
        }

        Rig(GameDataStore data, int runSpeed)
        {
            DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
            _geometry = data.GetPlayfieldGeometry(FixerGrid);
            // Its floors are room meshes, put together as the engine does for an interior.
            var locality = new PlayfieldLocality(FixerGrid, null);
            var rooms = DungeonPlayfieldBinder.TryBuild(data.RootPath, FixerGrid, generator: null, new StubLogger());
            if (rooms != null)
                locality.ApplyDungeonRooms(rooms);
            World = PlayfieldWorldSimulation.Create(FixerGrid,
                DungeonPlayfieldBinder.WithDungeonCollision(FixerGrid, _geometry, rooms), data.GetPlayfieldMetaData(FixerGrid),
                DestinationsCatalog.Instance, data, new StubLogger());
            var registry = new DynelRegistry();
            _services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess { Instance = World })
                .AddSingleton<IGameData>(data)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = FixerGrid });
            Set("<ResourceId>k__BackingField", FixerGrid);
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());

            Player = TestWorld.CreatePlayer(1223);
            Player.Playfield = _playfield;
            Player.EnterOnline(Session);
            Player.MarkClientInPlay(DateTime.UtcNow);
            Player.Stats.Set(CharacterStat.RunSpeed, runSpeed);
            Player.Motor.RefreshFromStats();
            registry.Register(Player);
            Vector3 pad = Pad(GroundPad);
            Player.Motor.Warp(new Vector3(pad.x, pad.y, pad.z - 6));
            locality.RegisterDynel(Player);
            for (int i = 0; i < 20; i++)
                Tick();
        }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        internal Vector3 Pad(int instance)
        {
            var pad = _geometry.Dynels!.Dynels.Single(d => d.IdentityInstance == instance).Position;
            return new Vector3(pad.X, pad.Y, pad.Z);
        }

        /// <summary>The pad on the player's floor whose line lands on a higher one.</summary>
        internal Vector3 NextUpPad()
        {
            foreach (var dynel in _geometry.Dynels!.Dynels)
            {
                if (Math.Abs(dynel.Position.Y - Player.Position.y) > 3)
                    continue;
                ItemTemplate events = DynelEventSpells.WithOnUseFromDynel(new ItemTemplate { Id = dynel.TemplateId }, dynel);
                foreach (ItemSpell row in events.SpellList[EventType.OnTargetInVicinity])
                {
                    if (row.Is(FunctionType.LineTeleport)
                        && PortalDoorLandingResolver.TryParseLineDestination(row.Arguments, out PortalDestination line)
                        && PortalDoorLandingResolver.TryResolveLineLanding(DestinationsCatalog.Instance, FixerGrid,
                            line.DestinationIndex, out Vector3 landing)
                        && landing.y > dynel.Position.Y)
                        return new Vector3(dynel.Position.X, dynel.Position.Y, dynel.Position.Z);
                }
            }

            throw new AssertFailedException("No way up from " + Player.Position);
        }

        internal void Face(Vector3 target)
        {
            double yaw = Math.Atan2(target.x - Player.Position.x, target.z - Player.Position.z) / 2;
            Player.Rotation = new Quaternion(0, Math.Sin(yaw), 0, Math.Cos(yaw));
        }

        /// <summary>Returns the last place the client stood before the first lift.</summary>
        internal Vector3 RideFirstLift()
        {
            Face(Pad(GroundPad));
            Send(MovementAction.ForwardStart, Player.Position);
            for (int i = 0; i < 200; i++)
            {
                Vector3 before = Player.Position;
                Tick();
                if (Session.Lifts > 0)
                    return before;
                Send(MovementAction.Update, Player.Position);
            }

            throw new AssertFailedException("The first lift never took the player.");
        }

        internal void Tick()
        {
            foreach (string clock in Clocks)
            {
                FieldInfo at = typeof(CharacterMotor).GetField(clock, BindingFlags.Instance | BindingFlags.NonPublic)!;
                var value = (DateTime)at.GetValue(Player.Motor)!;
                if (value != default)
                    at.SetValue(Player.Motor, value.AddSeconds(-Step));
            }

            Player.Motor.Tick(Step);
            Triggers();
        }

        internal void Triggers() => World.TickSoftTriggers(_playfield, Step);

        internal void Send(MovementAction action, Vector3 at) => _moves.Handle(new CharDCMoveMessage
        {
            Identity = Player.Identity,
            MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
            Position = new LostEden.Protocol.GameData.Vector3 { X = at.xf, Y = at.yf, Z = at.zf },
            Heading = new LostEden.Protocol.GameData.Quaternion { Y = Player.Rotation.yf, W = Player.Rotation.wf }
        }, Session);

        public void Dispose()
        {
            World.Dispose();
            _services.Dispose();
        }
    }

    sealed class Session : IZoneSession
    {
        internal int Lifts { get; private set; }

        /// <summary>The destination line of the latest lift, which tells the lifts apart.</summary>
        internal int LastLift { get; private set; }

        internal int PullBacks { get; private set; }

        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;

        /// <summary>A lift names its destination line; a correction only the playfield.</summary>
        public void SendIntrazoneTeleport(Vector3 landing, Quaternion heading, int destinationKey)
        {
            if (destinationKey == FixerGrid)
                PullBacks++;
            else
            {
                Lifts++;
                LastLift = destinationKey;
            }
        }

        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
