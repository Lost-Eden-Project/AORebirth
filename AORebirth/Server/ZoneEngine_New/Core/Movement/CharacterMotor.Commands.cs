namespace ZoneEngine_New.Core.Movement
{
    using System;
    using System.Collections.Generic;

    using LostEden.Protocol.Messages.N3Messages;
    using LostEden.Protocol.Netcode;

    using N3Lite;
    using N3Lite.Surfaces;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Movement.Net;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The motor of a player whose client sends its keys (docs/architecture/MOVEMENT_NETCODE.md): one numbered command is
    /// one step of the body, taken in the same order on both sides. The body goes only where these steps take it, so there
    /// is no position to check: walls, floors, doors and speed are what the step itself runs into.
    /// </summary>
    public sealed partial class CharacterMotor
    {
        /// <summary>The axes of the last command the body took, or, after the server stopped it, the ones it still moves by.</summary>
        MoveAxes _commandAxes;

        /// <summary>
        /// The server did something with a command that the client, which steps the same command by the shared rules alone,
        /// cannot know: refused a change of mode, or broke a sneak.
        /// </summary>
        bool _clientMispredicts;

        internal bool TakeMisprediction()
        {
            bool mispredicts = _clientMispredicts;
            _clientMispredicts = false;
            return mispredicts;
        }

        /// <summary>Counts the times something put the character elsewhere (<see cref="Warp"/>).</summary>
        int _placements;

        readonly List<CharDCMoveMessage> _commandMoves = new();

        /// <summary>Kept, for it is needed 32 times a second.</summary>
        Func<LostEden.Protocol.GameData.MovementAction, bool>? _takeKey;

        internal int Placements => _placements;

        /// <summary>The server steers this player's body: a fear's or mind control's path, a /follow, a knockback.</summary>
        internal bool ServerMoves => HasPath || _followTarget != null || _character.IsAiControlled || IsKnockedBack;

        /// <summary>Nothing moves the body: a command without keys needs no time.</summary>
        internal bool IsStill => MovementBody.IsAtRest(_move);

        internal MovementValues CommandValues => MovementBody.ToValues(_move.Stats);

        internal MovementBodyState CaptureBody() => MovementBody.Capture(_move, _commandAxes);

        /// <summary>
        /// The moves observers without snapshots are told since this was last cleared: each action the rules took, from
        /// where it was taken.
        /// </summary>
        internal List<CharDCMoveMessage> CommandMoves => _commandMoves;

        void FullStop()
        {
            _move.Apply((int)MovementAction.FullStop);
            _commandAxes = MovementBody.AxesOf(_move.Status.Current);
        }

        /// <summary>The client's commands take the body over as it is.</summary>
        internal void BeginCommands()
        {
            _heldKeys = MovementFlags.None;
            _catchUpDue = false;
            _placementPending = false;
            _clientMispredicts = false;
            _commandMoves.Clear();
            _commandAxes = MovementBody.AxesOf(_move.Status.Current);
            // The place the client last reported may be off the floor: from there the body falls.
            if (_sim.FallingEnabled && !StandsOnFloor())
                _sim.BeginFalling();
        }

        /// <summary>A client's height and the server's floor differ by a little even where it stands.</summary>
        const double StandingMeters = 0.2;

        bool StandsOnFloor()
            => _character.Playfield is { } playfield && playfield.TrySnapFeetToFloor(_character.Position, out Vector3 floor)
                && Math.Abs(_character.Position.y - floor.y) <= StandingMeters;

        /// <summary>Positions from the client count again: its first is measured from where the commands left the body.</summary>
        /// <remarks>
        /// EXPLOIT guard: with nothing saved up, or going back and forth between the two would be worth some speed; and with
        /// the height it has now, not the one it had before the commands. In the air no higher than where it last stood.
        /// </remarks>
        internal void EndCommands()
        {
            ResetMoveBudget(_character.Position, DateTime.UtcNow);
            _moveBudget = 0.0;
            _catchUpDue = false;
            float y = _character.Position.yf;
            NoteSupport(IsFalling && _hasSupport ? Math.Min(_supportY, y) : y);
        }

        /// <summary>
        /// Before a run of commands: what the server decides by itself is settled, so that a change of it is told apart
        /// from what the commands do. True when something set the character's position without a <see cref="Warp"/>.
        /// </summary>
        internal bool SettleBody()
        {
            RefreshFlightAuthority();
            RefreshAiControl();
            BindSurface();
            Vec3 at = ToVec3(_character.Position);
            if (at.X == _sim.Position.X && at.Y == _sim.Position.Y && at.Z == _sim.Position.Z)
                return false;
            _sim.Position = at;
            return true;
        }

        /// <summary>Takes one command and steps the body by it.</summary>
        internal void TakeCommand(in MoveCommand command)
        {
            Vec3 from = _sim.Position;
            _takeKey ??= key => TakeCommandAction((MovementAction)key);
            MovementBody.Face(_move, command);
            if (command.Action != 0)
            {
                // EXPLOIT guard: a command's action is a change of mode and nothing else, and sneak starts only through
                // the StartSneak request, which refuses a fighter and a locked Concealment.
                var action = (LostEden.Protocol.GameData.MovementAction)command.Action;
                if (MovementBody.TakesAction(_move, action))
                    MovementBody.ChangeMode(_move, action, _takeKey);
                else
                    LogRefusedAction((MovementAction)command.Action, "not a command's action");
            }

            MovementBody.ApplyAxes(_commandAxes, command.Axes, _takeKey);
            _commandAxes = command.Axes;
            if (command.Jump)
                TakeCommandAction(MovementAction.JumpStart);
            StepCommand(MovementNetcode.TickSeconds, from);

            if (IsPlayerFlying)
            {
                // The body pitches itself along its velocity; the character shows the player's heading.
                if (MovementBody.TryFlightHeading(command, out Quat heading))
                    _character.Rotation = new Quaternion(heading.X, heading.Y, heading.Z, heading.W);
            }
            else
                SetYawFrom(_sim.BodyRotation * Vec3.ReferenceForward);
            _syncedRotation = _character.Rotation;
        }

        /// <summary>
        /// A client that sends no commands for the time that passes leaves its character in the air: it falls on as it was,
        /// so neither a cut connection nor a modified client can hang a player out of reach.
        /// </summary>
        internal void StepUnasked() => StepCommand(MovementNetcode.TickSeconds, _sim.Position);

        bool TakeCommandAction(MovementAction action)
        {
            CharDCMoveMessage move = CreateMove(action);
            if (!ApplyClientAction(action))
                return false;
            // EXPLOIT guard: of each key only the last word is told, or a flood of presses would go out to everyone near.
            int group = GroupOf(action);
            _commandMoves.RemoveAll(told => GroupOf((MovementAction)(byte)told.MoveType) == group);
            _commandMoves.Add(move);
            return true;
        }

        /// <summary>What an action is about: one key's axis, jumping, or the mode.</summary>
        static int GroupOf(MovementAction action) => action switch
        {
            >= MovementAction.ForwardStart and <= MovementAction.BackwardStop => 1,
            >= MovementAction.StrafeRightStart and <= MovementAction.StrafeLeftStop => 2,
            >= MovementAction.TurnRightStart and <= MovementAction.TurnLeftStop => 3,
            MovementAction.JumpStart or MovementAction.JumpStop => 4,
            >= MovementAction.ElevateUpStart and <= MovementAction.ElevateDownStop => 5,
            _ => 0
        };

        /// <param name="from">Where the body was before the command: a take-off lifts it before the step, and that counts too.</param>
        void StepCommand(float dt, Vec3 from)
        {
            bool overVoid = _holdingOverVoid;
            MovementBody.Advance(_move, this, ref _holdingOverVoid);
            if (_holdingOverVoid && !overVoid)
                WarnNoGeometryBelow();
            ApplyLiquidChanges();
            Vec3 at = _sim.Position;
            if (at.X != from.X || at.Y != from.Y || at.Z != from.Z)
                _character.Position = ToVector3(at);
            if (!IsFalling)
                NoteSupport(_sim.Position.Y);
            NoteCommandTime(dt);
        }

        bool MovementBody.IWorld.StopsStep(Vec3 from, Vec3 to)
            => CrossesLockedDoor(from, to, note: _character is Player { Movement.Decides: true })
                || (_character.Playfield?.GetService<PlayfieldLocality>() is { } locality && !locality.ContainsWorldPosition(to.X, to.Z));

        bool MovementBody.IWorld.HasGroundBelow(Vec3 feet) => HasGeometryBelow(feet);

        /// <summary>
        /// EXPLOIT guard: a run sent all at once is over before a tick sees it, and weapons would have fired all the way.
        /// They wait as long as the body moved without a tick seeing it move.
        /// </summary>
        void NoteCommandTime(float dt)
        {
            if (!IsMoving)
                _movingTickSeconds = 0.0;
            else if (_movingTickSeconds >= dt)
                _movingTickSeconds = Math.Min(_movingTickSeconds, MovementLink.LongestCreditSeconds) - dt;
            else
                _unseenMoveSeconds = Math.Min(MovementLink.LongestCreditSeconds, _unseenMoveSeconds + dt);
        }

        /// <summary>
        /// Moving, or still working off a run that was over before a tick saw it (<see cref="NoteCommandTime"/>): a nano
        /// waits. A stock client's cast was broken by its report itself (<see cref="NoteUnseenMove"/>).
        /// </summary>
        public bool HoldsCast => IsMoving
            || (_unseenMoveSeconds > UnseenMoveSlackSeconds && _character is Player { Movement.Decides: true });

        // What this character looks like to snapshot viewers, once per tick whoever asks.
        SnapshotEntry _snapshotEntry;
        long _snapshotEntryTick = -1;

        /// <summary>This character as a snapshot sends it, worked out once per <paramref name="tick"/>.</summary>
        internal SnapshotEntry BuildSnapshotEntry(long tick, double nowMs)
        {
            if (_snapshotEntryTick == tick)
                return _snapshotEntry;
            _snapshotEntryTick = tick;

            Vector3 at = _character.Position;
            Vec3 forward = ToQuat(_character.Rotation) * Vec3.ReferenceForward;
            bool flying = _move.State == (int)MovementState.Fly;
            MovementAngles.TryPack(forward.X, flying ? forward.Y : 0f, forward.Z, out ushort yaw, out short pitch);
            bool walksPath = HasPath;
            _snapshotEntry = new SnapshotEntry
            {
                Character = _character.Identity.Instance,
                Airborne = IsFalling,
                OnPath = walksPath && !IsPlayer,
                Placement = (byte)(_placements & 0xF),
                AgeMs = _character is Player { Movement: { Decides: true } link } && !ServerMoves ? link.BodyAgeMs(nowMs) : 0,
                Mode = (byte)_move.State,
                Axes = walksPath || (_followTarget != null && _sim.Speed > MovementConfig.SpeedStopEpsilon)
                    ? new MoveAxes(1)
                    : IsPlayer ? MovementBody.AxesOf(_move.Status.Current) : default,
                X = MovementPositions.ToCentimeters(at.xf),
                Y = MovementPositions.ToCentimeters(at.yf),
                Z = MovementPositions.ToCentimeters(at.zf),
                Yaw = yaw,
                Pitch = pitch
            };
            return _snapshotEntry;
        }

        /// <summary>Where the character was in the last second (<see cref="LagCompensation"/>); null until it is watched and moves.</summary>
        internal PositionHistory? History { get; private set; }

        /// <summary>After every step: the place goes into the history, at the time it was the character's.</summary>
        internal void NotePlace(int ageMs = 0)
        {
            if (_character.Playfield?.Movement is not { HasViewers: true } movement)
                return;
            History ??= new PositionHistory();
            Vec3 at = _sim.Position;
            History.Note(unchecked(movement.ServerTime - (uint)ageMs), at.X, at.Y, at.Z);
        }

        // The timed path observers were last sent (NpcPathMessage): its number and the top speed it was worked out with.
        byte _pathNumber;
        float _pathTopSpeed = -1f;

        /// <summary>
        /// The path the NPC walks from here and now, with the speed it has: what a client needs to walk it alike. A
        /// standing NPC's is the one point it stands on.
        /// </summary>
        internal NpcPathMessage BuildTimedPath(uint serverTime)
        {
            _pathTopSpeed = _sim.MaxVel;
            var message = new NpcPathMessage
            {
                Identity = _character.Identity,
                PathNumber = ++_pathNumber,
                Mode = (byte)_move.State,
                StartTime = serverTime,
                TopSpeed = _sim.MaxVel,
                StartSpeed = _sim.Speed
            };
            Vector3 at = _character.Position;
            message.Points.Add(new LostEden.Protocol.GameData.Vector3(at.xf, at.yf, at.zf));
            if (_npc != null && HasPath)
            {
                IReadOnlyList<Vec3> queue = _npc.FollowQueue;
                for (int i = 0; i < queue.Count && message.Points.Count < NpcPathMessage.MaxPoints; i++)
                    message.Points.Add(new LostEden.Protocol.GameData.Vector3(queue[i].X, queue[i].Y, queue[i].Z));
            }

            return message;
        }

        /// <summary>A snare, a run buff or a change of mode on the way: the path goes out again with the new speed.</summary>
        void RefreshTimedPath()
        {
            if (!HasPath || _pathTopSpeed < 0f || _pathTopSpeed == _sim.MaxVel
                || _character.Playfield?.Movement is not { HasViewers: true } movement)
                return;
            _pathTopSpeed = _sim.MaxVel;
            movement.AnnounceTimedPath(_character);
        }
    }
}
