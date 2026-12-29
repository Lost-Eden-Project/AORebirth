namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Leaving sneak, however it ends, locks Concealment for <see cref="Character.SneakExitLockSeconds"/>, shows that lock
/// on the client (SpecialUsed) and tells those near (StopSneaking). A mode switch the sneaker's client made itself (a
/// sit, crawl or walk/run toggle) is not told back to it: retail sends it only SpecialUsed (bug #962). StartSneak is
/// refused while the lock runs, as retail does (SpecialUnavailable with the seconds left), and a raw SwitchToSneak move
/// cannot start sneak around those checks.
/// </summary>
[TestClass]
public sealed class SneakExitConcealmentLockTests
{
    const int Concealment = (int)CharacterStat.Concealment;

    [TestMethod]
    public void WalkToggleWhileSneakingShowsTheLockAndLocksConcealment()
    {
        var rig = new Rig();
        rig.StartSneak();
        Assert.AreEqual(MovementState.Sneak, rig.Player.Motor.State, "StartSneak puts the player in sneak");
        rig.Session.Sent.Clear();

        rig.Move(MovementAction.SwitchToWalk);

        Assert.AreEqual(MovementState.Walk, rig.Player.Motor.State, "the walk toggle leaves sneak");
        List<CharacterActionMessage> actions = rig.Session.Sent.OfType<CharacterActionMessage>().ToList();
        Assert.IsFalse(actions.Any(a => a.Action == CharacterActionType.StopSneaking),
            "the client switched itself: retail does not tell it sneak ended");
        CharacterActionMessage? used = actions.FirstOrDefault(a => a.Action == CharacterActionType.SpecialUsed);
        Assert.IsNotNull(used, "the client is shown the Concealment lock");
        Assert.AreEqual(Concealment, used!.Parameter1);
        Assert.AreEqual(Character.SneakExitLockSeconds, used.Parameter2);
        TimeSpan remaining = rig.Player.SkillLocks.Remaining(Concealment, DateTime.UtcNow);
        Assert.IsTrue(remaining > TimeSpan.FromSeconds(8) && remaining <= TimeSpan.FromSeconds(Character.SneakExitLockSeconds),
            "Concealment is locked for the sneak exit cooldown, was " + remaining);
        Assert.IsTrue(rig.Player.SkillLocks.IsDirty, "the lock is persisted, so a relog cannot clear it");
    }

    [TestMethod]
    public void EveryWayOutOfSneakLocksConcealment()
    {
        foreach ((string name, Action<Rig> leave, bool clientSwitched) in new (string, Action<Rig>, bool)[]
                 {
                     ("StopSneaking request", r => r.StopSneakRequest(), false),
                     ("BreakSneak", r => r.Player.BreakSneak(), false),
                     ("SwitchToRun move", r => r.Move(MovementAction.SwitchToRun), true),
                     ("LeaveSneak move", r => r.Move(MovementAction.LeaveSneak), true),
                     ("SwitchToSit move", r => r.Move(MovementAction.SwitchToSit), true),
                     ("SwitchToCrawl move", r => r.Move(MovementAction.SwitchToCrawl), true)
                 })
        {
            var rig = new Rig();
            rig.StartSneak();
            Assert.AreEqual(MovementState.Sneak, rig.Player.Motor.State);
            rig.Session.Sent.Clear();
            rig.ObserverSession.Sent.Clear();

            leave(rig);

            Assert.AreNotEqual(MovementState.Sneak, rig.Player.Motor.State, name);
            Assert.IsTrue(rig.Player.SkillLocks.IsLocked(Concealment, DateTime.UtcNow), name + ": Concealment locks");
            Assert.IsTrue(rig.Session.Sent.OfType<CharacterActionMessage>()
                .Any(a => a.Action == CharacterActionType.SpecialUsed && a.Parameter1 == Concealment), name + ": the lock is shown");
            Assert.AreEqual(!clientSwitched, rig.Session.Sent.OfType<CharacterActionMessage>()
                .Any(a => a.Action == CharacterActionType.StopSneaking),
                name + ": only a sneak the server ended is told back to the sneaker's client");
            Assert.IsTrue(rig.ObserverSession.Sent.OfType<CharacterActionMessage>()
                .Any(a => a.Action == CharacterActionType.StopSneaking && a.Identity == rig.Player.Identity),
                name + ": those near are told sneak ended");
        }
    }

    [TestMethod]
    public void SittingDownWhileSneakingSitsAndTellsTheSneakerOnlyTheLock()
    {
        // Bug #962: sneak, then sit. Retail (capture 2026-12-09) answers the sit with SpecialUsed (Concealment, 10 s)
        // and no StopSneaking; a StopSneaking after the client sat left the sneak effect on the seated character.
        var rig = new Rig();
        rig.StartSneak();
        rig.Session.Sent.Clear();

        rig.Move(MovementAction.SwitchToSit);

        Assert.AreEqual(MovementState.Sit, rig.Player.Motor.State, "the sneaker sits, as its client did");
        List<CharacterActionMessage> actions = rig.Session.Sent.OfType<CharacterActionMessage>().ToList();
        Assert.IsFalse(actions.Any(a => a.Action == CharacterActionType.StopSneaking), "no StopSneaking after the sit");
        CharacterActionMessage? used = actions.SingleOrDefault(a => a.Action == CharacterActionType.SpecialUsed);
        Assert.IsNotNull(used, "the Concealment lock is shown");
        Assert.AreEqual(Concealment, used!.Parameter1);
        Assert.AreEqual(Character.SneakExitLockSeconds, used.Parameter2);
    }

    [TestMethod]
    public void AServerBreakDuringAClientMoveStillTellsTheSneaker()
    {
        // A client move the rules take in sneak without leaving it (anything but walking, turning, jumping, stopping)
        // breaks sneak on the server: the client did not switch itself, so it is told.
        var rig = new Rig();
        rig.StartSneak();
        rig.Session.Sent.Clear();

        rig.Move(MovementAction.ElevateUpStart);

        Assert.AreNotEqual(MovementState.Sneak, rig.Player.Motor.State, "the server broke sneak");
        Assert.IsTrue(rig.Session.Sent.OfType<CharacterActionMessage>()
            .Any(a => a.Action == CharacterActionType.StopSneaking && a.Identity == rig.Player.Identity),
            "the sneaker's client did not switch itself, so it is told");
    }

    [TestMethod]
    public void StartSneakIsRefusedWhileConcealmentIsLocked()
    {
        var rig = new Rig();
        rig.StartSneak();
        rig.Move(MovementAction.SwitchToWalk);
        rig.Session.Sent.Clear();

        rig.StartSneak();

        Assert.AreEqual(MovementState.Walk, rig.Player.Motor.State, "no new sneak while Concealment is locked");
        List<CharacterActionMessage> actions = rig.Session.Sent.OfType<CharacterActionMessage>().ToList();
        Assert.IsFalse(actions.Any(a => a.Action == CharacterActionType.StartedSneaking),
            "the client is not told it started sneaking");
        // Retail: SpecialUnavailable, Concealment, seconds left rounded up; no chat line.
        CharacterActionMessage? unavailable = actions.SingleOrDefault(a => a.Action == CharacterActionType.SpecialUnavailable);
        Assert.IsNotNull(unavailable, "the refusal is SpecialUnavailable");
        Assert.AreEqual(Concealment, unavailable!.Parameter1);
        Assert.IsTrue(unavailable.Parameter2 is >= 9 and <= Character.SneakExitLockSeconds,
            "seconds left rounded up, was " + unavailable.Parameter2);
        Assert.IsFalse(rig.Session.Sent.OfType<ChatTextMessage>().Any(), "no chat line");
    }

    [TestMethod]
    public void StartSneakWorksAgainOnceTheLockRunsOut()
    {
        var rig = new Rig();
        rig.Player.SkillLocks.Lock(Concealment, Character.SneakExitLockSeconds,
            DateTime.UtcNow.AddSeconds(-(Character.SneakExitLockSeconds + 1)));

        rig.StartSneak();

        Assert.AreEqual(MovementState.Sneak, rig.Player.Motor.State);
        Assert.IsTrue(rig.Session.Sent.OfType<CharacterActionMessage>()
            .Any(a => a.Action == CharacterActionType.StartedSneaking));
    }

    [TestMethod]
    public void RawSwitchToSneakMoveCannotBypassTheLock()
    {
        var rig = new Rig();
        rig.StartSneak();
        rig.Move(MovementAction.SwitchToWalk);
        rig.Session.Sent.Clear();

        rig.Move(MovementAction.SwitchToSneak);

        Assert.AreEqual(MovementState.Walk, rig.Player.Motor.State, "a SwitchToSneak move does not start sneak");
        Assert.IsFalse(rig.Session.Sent.OfType<CharDCMoveMessage>().Any(), "the refused move is not announced");
    }

    [TestMethod]
    public void RawSwitchToSneakMoveCannotBypassTheFightCheck()
    {
        var rig = new Rig();

        rig.Move(MovementAction.SwitchToSneak);

        Assert.AreEqual(MovementState.Run, rig.Player.Motor.State, "sneak starts only through StartSneak");
    }

    [TestMethod]
    public void SwitchToSneakEchoWhileAlreadySneakingIsAccepted()
    {
        var rig = new Rig();
        rig.StartSneak();

        rig.Move(MovementAction.SwitchToSneak);

        Assert.AreEqual(MovementState.Sneak, rig.Player.Motor.State, "the client's own switch after StartedSneaking stays");
        Assert.IsFalse(rig.Player.SkillLocks.IsLocked(Concealment, DateTime.UtcNow), "staying in sneak locks nothing");
    }

    [TestMethod]
    public void StartSneakIsRefusedWhileAttackingATargetThatDoesNotFightBack()
    {
        var rig = new Rig();
        typeof(Character).GetProperty(nameof(Character.FightingTarget))!.SetValue(rig.Player, rig.Observer.Identity);
        Assert.IsFalse(rig.Player.IsBeingFought, "nobody attacks the player");

        rig.StartSneak();

        Assert.AreEqual(MovementState.Run, rig.Player.Motor.State, "no hiding between two swings");
        Assert.IsFalse(rig.Session.Sent.OfType<CharacterActionMessage>()
            .Any(a => a.Action == CharacterActionType.StartedSneaking));
    }

    sealed class Rig
    {
        internal readonly Session Session = new();
        internal readonly Session ObserverSession = new();
        internal readonly Player Player;
        internal readonly Player Observer;
        readonly CharacterActionMessageHandler _actions;
        readonly CharDCMoveMessageHandler _moves = new();

        internal Rig()
        {
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 4100 }, new Logger(), new Items())
            {
                FirstName = "Sneaker"
            };
            Player.Inventory.Apply(new CharacterHydrationResult(), 4100, new Items());
            Player.Stats.Set(CharacterStat.Level, 60);
            Player.Stats.Set(CharacterStat.Concealment, 300);
            // Hydration gives the rules their stats; without it the body cannot move, and so cannot sit.
            Player.Motor.RefreshFromStats();
            Player.EnterOnline(Session);
            Player.MarkClientInPlay(DateTime.UtcNow);
            Observer = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 4101 }, new Logger(), new Items())
            {
                FirstName = "Onlooker"
            };
            Observer.Inventory.Apply(new CharacterHydrationResult(), 4101, new Items());
            Observer.Stats.Set(CharacterStat.Level, 60);
            Observer.EnterOnline(ObserverSession);
            Observer.MarkClientInPlay(DateTime.UtcNow);
            var locality = new PlayfieldLocality(0x160001, null);
            locality.RegisterDynel(Player);
            locality.RegisterDynel(Observer);
            Assert.IsNotNull(Player.Cell, "the player stands in a cell, so announcements reach its client");

            _actions = new CharacterActionMessageHandler(
                (InventoryActionService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryActionService)),
                new TeamService(null, () => DateTime.UtcNow, (_, action) => action()));
        }

        internal void StartSneak() => Action(CharacterActionType.StartSneak);

        internal void StopSneakRequest() => Action(CharacterActionType.StopSneaking);

        void Action(CharacterActionType action) => _actions.Handle(
            new CharacterActionMessage { Identity = Player.Identity, Action = action, Target = Identity.None }, Session);

        internal void Move(MovementAction action) => _moves.Handle(
            new CharDCMoveMessage
            {
                Identity = Player.Identity,
                MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
                Position = new LostEden.Protocol.GameData.Vector3
                {
                    X = (float)Player.Position.x, Y = (float)Player.Position.y, Z = (float)Player.Position.z
                },
                Heading = new LostEden.Protocol.GameData.Quaternion { X = 0, Y = 0, Z = 0, W = 1 }
            },
            Session);
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly ConcurrentQueue<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Enqueue(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Enqueue(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 51400000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(Core.Data.ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
