namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A modified client walked by sending bare position updates without ever pressing a key: the server saw it standing
/// still, so it could cast and shoot while moving. Positions are ignored while nothing moves the character. What honest
/// clients do (measured in retail captures: a standing client always reports the spot it stopped at) keeps working.
/// </summary>
[TestClass]
public sealed class IdleMovementTests
{
    static readonly Vector3 Start = new(100, 10, 100);

    [TestMethod]
    [DataRow(MovementAction.Update)]
    [DataRow(MovementAction.ForwardStop)]
    [DataRow(MovementAction.FullStop)]
    [DataRow(MovementAction.TurnLeftStart)]
    [DataRow(MovementAction.ForwardStart)]
    public void AStandingClientCannotMoveByReportingPositions(MovementAction action)
    {
        var rig = new Rig();

        for (int i = 1; i <= 10; i++)
        {
            rig.Send(MovementAction.FullStop, 0);
            rig.Send(action, i);
            Assert.AreEqual(Start.x, rig.Player.Position.x, 0.01, "the reported position is ignored");
        }

        Assert.IsTrue(rig.Session.Teleports.Count > 0, "and the client is put back");
    }

    [TestMethod]
    public void SmallStepsDoNotAddUp()
    {
        var rig = new Rig();
        for (int i = 1; i <= 40; i++)
            rig.Send(MovementAction.Update, i * 0.4);
        Assert.AreEqual(Start.x, rig.Player.Position.x, 0.01);
    }

    [TestMethod]
    public void RunningIsTakenAndItsStopToo()
    {
        var rig = new Rig();

        rig.Send(MovementAction.ForwardStart, 0);
        rig.Run(0.5);
        rig.Send(MovementAction.Update, 2);
        Assert.IsTrue(rig.Player.Motor.IsMoving);
        Assert.AreEqual(102, rig.Player.Position.x, 0.01);
        Assert.IsTrue(rig.Player.Motor.IsMoving);
        rig.Send(MovementAction.ForwardStop, 3);
        Assert.AreEqual(103, rig.Player.Position.x, 0.01);
        rig.Send(MovementAction.Update, 3);

        Assert.AreEqual(103, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count, "nothing is pulled back");
    }

    [TestMethod]
    public void AStandingJumpChangesOnlyHeight()
    {
        var rig = new Rig();
        rig.Send(MovementAction.Update, 0, y: 11.1);
        Assert.AreEqual(11.1, rig.Player.Position.y, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>Retail sends StrafeLeftStop while the right strafe key stays down, and goes on strafing with Updates only.</summary>
    [TestMethod]
    public void StoppingOneStrafeKeepsTheOther()
    {
        var rig = new Rig();
        rig.Send(MovementAction.StrafeLeftStart, 0);
        rig.Send(MovementAction.StrafeRightStart, 0);
        rig.Send(MovementAction.StrafeLeftStop, 0);

        rig.Send(MovementAction.Update, 0.7);
        rig.Send(MovementAction.Update, 1.4);

        Assert.AreEqual(101.4, rig.Player.Position.x, 0.01);
        Assert.IsTrue(rig.Player.Motor.IsMoving, "the server knows it is moving, so it cannot shoot on the run");
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>The client runs on until the root reaches it and never reports where it stopped: its next message does.</summary>
    [TestMethod]
    public void TheFirstReportAfterTheServerStoppedARunnerIsTakenOnce()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.StopInPlace();

        rig.Send(MovementAction.Update, 1.5);
        Assert.AreEqual(101.5, rig.Player.Position.x, 0.01, "where the client really stopped");
        Assert.AreEqual(0, rig.Session.Teleports.Count);

        rig.Send(MovementAction.Update, 3);
        Assert.AreEqual(101.5, rig.Player.Position.x, 0.01, "once");
    }

    /// <summary>
    /// A player holds forward while the zone still loads. The client says so once, before CharInPlay; its next message, a
    /// few metres on, used to be taken for a standing client's and pulled it back to where it landed.
    /// </summary>
    [TestMethod]
    [DataRow(MovementAction.Update)]
    [DataRow(MovementAction.TurnRightMouse)]
    [DataRow(MovementAction.ForwardStop)]
    public void AKeyPressedWhileTheZoneLoadsRunsOn(MovementAction next)
    {
        var rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.ForwardStart, 0);
        Assert.IsFalse(rig.Player.Motor.IsMoving, "nothing moves before the client is in play");
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        rig.Elapse(1);

        rig.Send(next, 3);

        Assert.AreEqual(0, rig.Session.Teleports.Count, "not pulled back");
        Assert.AreEqual(103, rig.Player.Position.x, 0.01);
        Assert.AreEqual(next != MovementAction.ForwardStop, rig.Player.Motor.IsMoving);
    }

    [TestMethod]
    public void AFewStepsMadeWhileTheZoneLoadsAreTakenOnce()
    {
        var rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Send(MovementAction.ForwardStop, 2);
        Assert.AreEqual(100, rig.Player.Position.x, 0.01, "a loading client's place is not taken");
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        rig.Elapse(1);

        rig.Send(MovementAction.Update, 2);
        Assert.AreEqual(102, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
        Assert.IsTrue(rig.Player.Motor.HoldsFire, "steps nobody saw are made up before it shoots");

        rig.Send(MovementAction.Update, 4);
        Assert.AreEqual(102, rig.Player.Position.x, 0.01, "once");
        Assert.AreEqual(1, rig.Session.Teleports.Count);
    }

    /// <summary>EXPLOIT guard: a key held while loading is worth the way it can have run, no more, and without one there is nothing.</summary>
    [TestMethod]
    public void LoadingIsNoLicenceToBeElsewhere()
    {
        var rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        rig.Elapse(1);
        rig.Send(MovementAction.Update, 60);
        Assert.AreEqual(1, rig.Session.Teleports.Count);
        Assert.IsTrue(rig.Player.Position.x < 101, "x " + rig.Player.Position.x);

        rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.Update, 3);
        rig.Send(MovementAction.ForwardStop, 3);
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        rig.Elapse(1);
        rig.Send(MovementAction.Update, 3);
        Assert.AreEqual(1, rig.Session.Teleports.Count);
        Assert.AreEqual(100, rig.Player.Position.x, 0.01);
    }

    /// <summary>
    /// EXPLOIT guard: a key held while the zone loads runs from the moment the client is in play. The time it took to load
    /// was worth six seconds of running at once, straight out of the protection a player lands with.
    /// </summary>
    [TestMethod]
    public void ALongLoadIsNotTimeToRun()
    {
        var rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Elapse(10);
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        double speed = rig.Player.Motor.Vehicle.MaxVel;
        rig.Send(MovementAction.Update, speed * 3);
        Assert.AreEqual(1, rig.Session.Teleports.Count);
        Assert.IsTrue(rig.Player.Position.x < 101, "x " + rig.Player.Position.x);

        // Held on for real: the client says nothing more for five seconds.
        rig = new Rig();
        rig.Load();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Elapse(10);
        rig.Player.MarkClientInPlay(DateTime.UtcNow);
        rig.Elapse(5);
        rig.Send(MovementAction.Update, speed * 5);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
        Assert.AreEqual(100 + (speed * 5), rig.Player.Position.x, 0.01);
    }

    [TestMethod]
    public void AFollowersReportsAreTaken()
    {
        var rig = new Rig();
        var leader = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 9401 }, new StubLogger(), new StubItemBuilder())
            { Playfield = rig.Player.Playfield, Position = new Vector3(130, 10, 100) };
        rig.Player.Motor.BeginFollow(leader);
        rig.Send(MovementAction.Update, 2);
        Assert.AreEqual(102, rig.Player.Position.x, 0.01);
        rig.Player.Motor.EndFollow();
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>The last report before a root can be 5 s old: the next run starts from where the body stopped, not from there.</summary>
    [TestMethod]
    public void ARunnerRootedLongAfterItsLastReportRunsOnAfterwards()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Run(5);
        rig.Player.Position = new Vector3(Start.x + 25, 10, Start.z); // the ticks ran the body on
        rig.Elapse(5);
        rig.Player.StopInPlace();

        rig.Send(MovementAction.ForwardStart, 25.8);
        Assert.IsTrue(rig.Player.Motor.IsMoving, "the first key press after the root is taken");
        rig.Run(0.2);
        rig.Send(MovementAction.Update, 26.5);

        Assert.AreEqual(126.5, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count, "nothing is pulled back");
    }

    /// <summary>A start whose position was refused still means the key is down: the client only sends Updates after it.</summary>
    [TestMethod]
    public void AKeyPressRefusedForItsPositionStillCounts()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0, y: 200);
        rig.Session.Teleports.Clear();
        rig.Send(MovementAction.Update, 1);

        Assert.IsTrue(rig.Player.Motor.IsMoving);
        Assert.AreEqual(101, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>A start and a far stop in one burst moved the body between two ticks: it cast and shot all the way.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AStartAndStopInOneBurstCountsAsMoving(bool walk)
    {
        var rig = new Rig();
        rig.BeginCast();
        if (walk)
            rig.Player.Motor.ApplyAction(MovementAction.SwitchToWalk);
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Send(MovementAction.ForwardStop, 3);

        Assert.IsFalse(rig.Player.IsCastingNano, "the cast breaks");
        Assert.IsFalse(rig.Player.Motor.IsMoving);
        Assert.IsTrue(rig.Player.Motor.HoldsFire, "and guns wait as long as the way takes");
        rig.Run(6);
        Assert.IsFalse(rig.Player.Motor.HoldsFire);
    }

    [TestMethod]
    public void AFollowBegunAndEndedInOneBurstMovesNobodyForFree()
    {
        var rig = new Rig();
        var leader = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 9401 }, new StubLogger(), new StubItemBuilder())
            { Playfield = rig.Player.Playfield, Position = new Vector3(130, 10, 100) };
        rig.Player.Motor.BeginFollow(leader);
        rig.Player.Motor.EndFollow();
        rig.Send(MovementAction.Update, 3);
        Assert.AreEqual(Start.x, rig.Player.Position.x, 0.01, "a body that never ran has nothing to catch up");

        rig.BeginCast();
        rig.Player.Motor.BeginFollow(leader);
        rig.Send(MovementAction.Update, 3);
        rig.Player.Motor.EndFollow();
        Assert.IsFalse(rig.Player.IsCastingNano, "a move during the follow breaks the cast");
        Assert.IsTrue(rig.Player.Motor.HoldsFire);
    }

    /// <summary>Run, stop, shoot or cast at once: the ticks saw the run, so nothing waits after it.</summary>
    [TestMethod]
    public void AnHonestRunnerFiresAndCastsAsSoonAsItStops()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Run(1);
        rig.Send(MovementAction.ForwardStop, 5);

        Assert.AreEqual(105, rig.Player.Position.x, 0.01);
        Assert.IsFalse(rig.Player.Motor.HoldsFire);
        rig.BeginCast();
        rig.Send(MovementAction.Update, 5);
        rig.Send(MovementAction.TurnLeftStart, 5);
        Assert.IsTrue(rig.Player.IsCastingNano, "turning on the spot keeps the cast");
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>An in-zone teleport leaves the client running with its key down, and it sends only Updates from then on.</summary>
    [TestMethod]
    public void HoldingForwardThroughALiftKeepsRunning()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.TeleportWithinPlayfield(new Vector3(200, 10, 100));
        rig.Session.Teleports.Clear();

        rig.Send(MovementAction.Update, 101.5);

        Assert.AreEqual(201.5, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    static readonly Vector3 Upstairs = new(173, 25, 100);

    /// <summary>Request 210: the turn's stop was on its way when the teleporter moved the player to a higher floor.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ATurnStopFromBeforeATeleportKeepsTheLandingHeight(bool straightUp)
    {
        var rig = new Rig();
        Vector3 landing = straightUp ? new Vector3(Start.x, Upstairs.y, Start.z) : Upstairs;
        rig.Send(MovementAction.TurnRightStart, 0);
        rig.Player.TeleportWithinPlayfield(landing);
        rig.Session.Teleports.Clear();

        rig.Send(MovementAction.TurnRightStop, 0);

        // The client is still waiting for the teleport it was sent: another one would pull it back when it has run on.
        AssertAt(landing, rig.Player.Position);
        Assert.AreEqual(0, rig.Session.Teleports.Count);

        rig.Send(MovementAction.TurnLeftStart, 0);
        AssertAt(landing, rig.Player.Position);

        // Reporting from the landing, it jumps and drops there as ever.
        double x = landing.x - Start.x;
        rig.Send(MovementAction.TurnLeftStop, x, y: landing.y);
        rig.Send(MovementAction.Update, x, y: landing.y + 1.1);
        Assert.AreEqual(landing.y + 1.1, rig.Player.Position.y, 0.01);
        rig.Send(MovementAction.Update, x, y: landing.y - 3);
        Assert.AreEqual(landing.y - 3, rig.Player.Position.y, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>EXPLOIT: a client that ignores a lift is refused all along, and put back once its message cannot just be late.</summary>
    [TestMethod]
    public void AClientThatIgnoresALiftIsPutBack()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.TeleportWithinPlayfield(Upstairs);
        rig.Session.Teleports.Clear();

        rig.Send(MovementAction.Update, 1);
        AssertAt(Upstairs, rig.Player.Position);
        Assert.AreEqual(0, rig.Session.Teleports.Count);

        rig.ElapsePlacement(1.5);
        rig.Send(MovementAction.Update, 2);
        AssertAt(Upstairs, rig.Player.Position);
        Assert.AreEqual(1, rig.Session.Teleports.Count);
        AssertAt(Upstairs, rig.Session.Teleports[0]);
    }

    static readonly Vector3 Across = new(140, 10, 100);

    /// <summary>The same height at the landing (/stuck, a summon, .tp): what was on its way is as late, and no pull-back.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AMessageFromBeforeALevelTeleportIsJustLate(bool running)
    {
        var rig = new Rig();
        rig.Send(running ? MovementAction.ForwardStart : MovementAction.TurnRightStart, 0);
        rig.Player.TeleportWithinPlayfield(Across);
        rig.Session.Teleports.Clear();

        rig.Send(running ? MovementAction.Update : MovementAction.TurnRightStop, running ? 1 : 0);
        rig.Send(MovementAction.FullStop, running ? 2 : 0);

        AssertAt(Across, rig.Player.Position);
        Assert.IsFalse(rig.Player.Motor.IsMoving, "its keys count");
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>EXPLOIT: ignoring a level teleport wins nothing either.</summary>
    [TestMethod]
    public void AClientThatIgnoresALevelTeleportIsPutBack()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.TeleportWithinPlayfield(Across);
        rig.Session.Teleports.Clear();
        rig.ElapsePlacement(1.5);

        rig.Send(MovementAction.Update, 2);

        AssertAt(Across, rig.Player.Position);
        Assert.AreEqual(1, rig.Session.Teleports.Count);
        AssertAt(Across, rig.Session.Teleports[0]);
    }

    /// <summary>An honest player may run straight back where it came from: a way it had the time for is no late message.</summary>
    [TestMethod]
    public void RunningBackAfterAShortLevelTeleportIsTaken()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        double speed = rig.Player.Motor.Vehicle.MaxVel;
        double away = speed * 2;
        rig.Player.TeleportWithinPlayfield(new Vector3(Start.x + away, Start.y, Start.z));
        rig.Session.Teleports.Clear();
        rig.Run(1.8);
        rig.ElapsePlacement(1.8);
        rig.Elapse(1.8);

        double back = away - (speed * 1.75);
        rig.Send(MovementAction.Update, back);

        Assert.AreEqual(Start.x + back, rig.Player.Position.x, 0.01);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>Two lifts before the client reports again: a message from between them undoes neither.</summary>
    [TestMethod]
    [DataRow(10.0, 0.0)]
    [DataRow(25.0, 73.0)]
    public void AMessageFromBeforeTwoLiftsUndoesNeither(double y, double x)
    {
        var rig = new Rig();
        var top = new Vector3(180, 40, 100);
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.TeleportWithinPlayfield(Upstairs);
        rig.Player.TeleportWithinPlayfield(top);
        rig.Session.Teleports.Clear();

        rig.Send(MovementAction.Update, x, y);

        AssertAt(top, rig.Player.Position);
        Assert.AreEqual(0, rig.Session.Teleports.Count);
    }

    /// <summary>
    /// EXPLOIT: every teleport used to hand out a fresh second of travel, so lifts in quick succession let a client run the
    /// stretch between them in no time.
    /// </summary>
    [TestMethod]
    public void RepeatedLiftsEarnNoTravel()
    {
        var rig = new Rig();
        rig.Send(MovementAction.ForwardStart, 0);
        double travelled = 0;
        for (int i = 1; i <= 40; i++)
        {
            double y = 10 + (i * 15);
            rig.Player.TeleportWithinPlayfield(new Vector3(Start.x, y, Start.z));
            rig.Send(MovementAction.Update, 2, y);
            travelled += rig.Player.Position.x - Start.x;
        }

        Assert.IsTrue(travelled > 0, "an ordinary step after a lift is taken");
        Assert.IsTrue(travelled < 20, "no time passed, yet the client ran " + travelled + " m");
    }

    /// <summary>A runner's stop from before the lift ends the run but not at the old height, near as the landing is.</summary>
    [TestMethod]
    public void ARunnersStopFromBeforeALiftStopsItAtTheLanding()
    {
        var rig = new Rig();
        var landing = new Vector3(Start.x + 1, 14, Start.z);
        rig.Send(MovementAction.ForwardStart, 0);
        rig.Player.TeleportWithinPlayfield(landing);

        rig.Send(MovementAction.ForwardStop, 0.3);

        AssertAt(landing, rig.Player.Position);
        Assert.IsFalse(rig.Player.Motor.IsMoving);
    }

    /// <summary>A false position from a standing client brings no height with it, long after any teleport.</summary>
    [TestMethod]
    public void AStandingClientThatClaimsToBeElsewhereKeepsItsHeight()
    {
        var rig = new Rig();
        rig.Send(MovementAction.FullStop, 0);

        rig.Send(MovementAction.Update, 20, y: 3);

        AssertAt(Start, rig.Player.Position);
        AssertAt(Start, rig.Session.Teleports[^1]);
    }

    static void AssertAt(Vector3 expected, Vector3 actual)
    {
        Assert.AreEqual(expected.x, actual.x, 0.01);
        Assert.AreEqual(expected.y, actual.y, 0.01);
        Assert.AreEqual(expected.z, actual.z, 0.01);
    }

    sealed class Rig
    {
        internal readonly Session Session = new();
        internal readonly Player Player;
        readonly CharDCMoveMessageHandler _moves = new();

        internal Rig()
        {
            const int id = 0x0FF00866;
            var registry = new DynelRegistry();
            var locality = new PlayfieldLocality(id, null);
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set("_serviceProvider", new ServiceCollection().AddSingleton(registry).AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess()).BuildServiceProvider());
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());

            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 9400 }, new StubLogger(), items) { FirstName = "Runner" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 9400, items);
            Player.Stats.Set(CharacterStat.Level, 60);
            Player.Playfield = playfield;
            Player.EnterOnline(Session);
            Player.MarkClientInPlay(DateTime.UtcNow);
            registry.Register(Player);
            locality.RegisterDynel(Player);
            Player.Motor.Warp(Start);
        }

        /// <summary>The player arrives in a zone its client has yet to load.</summary>
        internal void Load()
        {
            Player.Motor.ResetForPlayfieldTransfer(Start);
            Player.MarkServerInPlay(DateTime.UtcNow);
        }

        /// <summary>Playfield ticks go by.</summary>
        internal void Run(double seconds)
        {
            for (double t = 0; t < seconds - 1e-9; t += 0.05)
                Player.Motor.Tick(0.05);
        }

        /// <summary>The travel budget runs on the wall clock: puts its last check that long ago.</summary>
        internal void Elapse(double seconds)
        {
            FieldInfo at = typeof(CharacterMotor).GetField("_moveBudgetUtc", BindingFlags.Instance | BindingFlags.NonPublic)!;
            at.SetValue(Player.Motor, ((DateTime)at.GetValue(Player.Motor)!).AddSeconds(-seconds));
        }

        /// <summary>The last teleport was that long ago.</summary>
        internal void ElapsePlacement(double seconds)
        {
            FieldInfo at = typeof(CharacterMotor).GetField("_placedUtc", BindingFlags.Instance | BindingFlags.NonPublic)!;
            at.SetValue(Player.Motor, ((DateTime)at.GetValue(Player.Motor)!).AddSeconds(-seconds));
        }

        internal void BeginCast()
        {
            NanoSpell spell = NanoSpell.From(new ItemTemplate
            {
                Id = 7778, Name = "Nano 7778", Quality = 1,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 6000, [CharacterStat.Level] = 10, [CharacterStat.AttackDelay] = 400,
                    [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnFriendly)
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>(), CanCancel = true
            });
            Player.BeginNanoCast(new PendingNanoCast(spell, Player.Identity, 50, 400, DateTime.UtcNow));
            Assert.IsTrue(Player.IsCastingNano);
        }

        internal void Send(MovementAction action, double x, double y = 10) => _moves.Handle(new CharDCMoveMessage
        {
            Identity = Player.Identity,
            MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
            Position = new LostEden.Protocol.GameData.Vector3 { X = (float)(Start.x + x), Y = (float)y, Z = (float)Start.z },
            Heading = new LostEden.Protocol.GameData.Quaternion { W = 1 }
        }, Session);
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<Vector3> Teleports = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) => Teleports.Add(landing);
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
