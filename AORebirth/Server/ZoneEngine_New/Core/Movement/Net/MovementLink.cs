namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using LostEden.Protocol.Messages.N3Messages;
    using LostEden.Protocol.Netcode;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The server's half of one client's movement (docs/architecture/MOVEMENT_NETCODE.md): takes its numbered commands,
    /// gives each its step on the player's motor, and tells the client whenever its own idea of the body is not the
    /// server's. One per connection; everything here runs on the player's playfield thread.
    /// </summary>
    public sealed class MovementLink
    {
        /// <summary>
        /// The time a client may be behind and still have made up: after a gap in its connection its commands of that long
        /// are all stepped, at once. EXPLOIT bound: it is also the longest a modified client can hold its commands back
        /// and then cover the ground in one go; never faster than its speed over any longer time.
        /// </summary>
        internal const double LongestCreditSeconds = 2.0;

        /// <summary>The same while fighting another player, where holding back and jumping ahead would decide the fight.</summary>
        internal const double PvpCreditSeconds = 0.5;

        /// <summary>Commands ahead of real time wait, up to this many; the oldest beyond them get no time.</summary>
        const int MostWaiting = 8;

        /// <summary>A silent client's character in the air falls on by itself after this long.</summary>
        const double QuietMs = 500.0;

        /// <summary>A state the client has not confirmed for this long is taken as lost with whatever carried it.</summary>
        const double StateLostMs = 5000.0;

        /// <summary>How often a state is repeated by UDP until it is confirmed.</summary>
        const double StateRepeatMs = 100.0;

        /// <summary>Packets a second a client may send: it is asked for 16, plus one for every change of keys and every action.</summary>
        readonly Helpers.RateLimit _packets = new(120, 80);

        readonly Player _player;
        readonly PlayfieldMovement _playfield;
        readonly Queue<(uint Number, MoveCommand Command)> _waiting = new();
        // The numbers of the last command taken and of the last one received.
        uint _taken;
        uint _newest;
        double _credit;
        double _creditMs;
        double _heardMs;
        double _unaskedMs;

        byte _placement;
        int _motorPlacements;
        byte _state;
        bool _stateOpen;
        double _stateMs;
        double _stateSentMs;
        MovementStateReason _stateReason;
        MovementBodyState _body;
        MovementValues _values;
        bool _held;
        bool _serverMoves;
        MoveAxes _pressedAxes;

        // The newest packet's claim about where its last command left the client's body.
        bool _hasClaim;
        uint _claimCommand;
        byte _claimState;
        MsgVector3 _claim;

        ServerClock _commandClock = new();
        uint _clientTime;
        double _clientTimeMs;
        uint _viewTime;
        double _viewMs;
        double _roundTripMs = -1.0;
        double _lateLoggedMs = double.NegativeInfinity;
        int _lateSinceLog;
        ShadowBody? _shadow;
        bool _shadowIsNew;
        double _shadowModeMs;
        double _missLoggedMs = double.NegativeInfinity;

        float _announcedYaw;
        double _announcedMs;

        internal MovementLink(Player player, IZoneSession session, PlayfieldMovement playfield, MovementMode mode,
            MovementFeatures features, bool speaks = true)
        {
            _player = player;
            Session = session;
            _playfield = playfield;
            Mode = mode;
            Features = features;
            Speaks = speaks;
            // What the client still has on its way was made for the link before this one.
            _placement = player.LastMovementPlacement;
            Start();
        }

        internal IZoneSession Session { get; }

        /// <summary>The playfield it was made on: a character that has moved on has left its connection behind too.</summary>
        internal PlayfieldMovement Playfield => _playfield;

        public MovementMode Mode { get; private set; }

        /// <summary>What this client is sent (MovementSetupMessage.Features).</summary>
        public MovementFeatures Features { get; }

        /// <summary>The server decides where this player is, from the client's commands.</summary>
        internal bool Decides => Mode == MovementMode.Authoritative;

        /// <summary>The client draws other characters from snapshots: moves about them would only pull at them.</summary>
        internal bool DrawsSnapshots => (Features & MovementFeatures.Snapshots) != 0;

        /// <summary>False for a client of another version of the messages: it stays with stock's.</summary>
        internal bool Speaks { get; }

        internal bool DrawsTimedPaths => (Features & MovementFeatures.TimedPaths) != 0;

        /// <summary>The way packets go beside the TCP connection; null when the server has no UDP port or the client no use for it.</summary>
        internal MovementDatagramPeer? Datagrams { get; set; }

        /// <summary>What the snapshots have told this client of each character.</summary>
        internal SnapshotViewer Viewer { get; } = new();

        /// <summary>Milliseconds there and back, smoothed; negative until measured.</summary>
        public double RoundTripMs => _roundTripMs;

        public long Corrections { get; private set; }

        /// <summary>Commands that got no time.</summary>
        public long Late { get; private set; }

        public int Waiting => _waiting.Count;

        internal byte Placement => _placement;

        internal uint Taken => _taken;

        /// <summary>The number of the newest state sent (<see cref="MovementSnapshotMessage.State"/>).</summary>
        internal byte State => _state;

        /// <summary>The server moves the character: the client draws it from the entry its own snapshots then carry.</summary>
        internal bool ServerMoves => Decides && _serverMoves;

        double Now => _playfield.NowMs;

        /// <summary>The mode changed under the client (a staff command): it starts over from where the character is.</summary>
        internal void SetMode(MovementMode mode)
        {
            if (mode == Mode)
                return;
            End();
            Mode = mode;
            Start();
            Session.Send(_playfield.BuildSetup(this));
            SendFirstState();
        }

        /// <summary>This link decides nothing from here on.</summary>
        internal void End()
        {
            if (Decides)
                _player.Motor.EndCommands();
        }

        void Start()
        {
            _waiting.Clear();
            _hasClaim = false;
            // The client starts its count again with every setup.
            _taken = _newest = 0;
            _commandClock = new ServerClock();
            _creditMs = _heardMs = _unaskedMs = Now;
            _credit = 0.0;
            _shadow = null;
            if (Decides)
                _player.Motor.BeginCommands();
            _player.Motor.SettleBody();
            Remember();
        }

        /// <summary>After the setup: where the client's character is to begin.</summary>
        internal void SendFirstState()
        {
            _placement++;
            Send(MovementStateReason.Placed);
        }

        /// <summary>A packet of commands from the client. Every one it repeats is taken once.</summary>
        internal void Receive(MovementCommandsMessage packet)
        {
            double now = Now;
            if (Mode == MovementMode.Legacy || !_packets.TryTake((long)now))
                return;
            _heardMs = now;
            NoteTimes(packet, now);
            if (_stateOpen && packet.StateApplied == _state)
                _stateOpen = false;
            // Something may have moved the character since the last tick: commands from before it are told by it.
            NoteServerChanges();

            int count = packet.CommandCount;
            if (packet.Placement != _placement)
            {
                // For a place the character has left, or sent before the client heard it was placed.
                _playfield.Metrics.OldPlacement(count);
                return;
            }

            uint number = packet.FirstCommand;
            for (int i = 0; i < packet.Runs.Count; i++)
            {
                MoveRun run = packet.Runs[i];
                for (int n = 0; n < run.Count; n++, number++)
                {
                    if (!MovementNetcode.IsAfter(number, _newest))
                        continue;
                    // Not always the next number: a client gives up its oldest commands when it hears nothing for seconds.
                    _waiting.Enqueue((number, run.Command));
                    _newest = number;
                }
            }

            if (count > 0)
            {
                uint last = unchecked(packet.FirstCommand + (uint)count - 1);
                if (!_hasClaim || MovementNetcode.IsAfter(last, _claimCommand))
                {
                    _hasClaim = true;
                    _claimCommand = last;
                    _claim = packet.Result;
                    _claimState = packet.StateApplied;
                }

                _commandClock.Observe(TimeOf(_newest), now);
            }

            TakeWaiting();
        }

        /// <summary>Each tick, where the motor would otherwise step the body.</summary>
        internal void TickBody()
        {
            double now = Now;
            if (_waiting.Count > 0)
            {
                _unaskedMs = now;
                TakeWaiting();
                return;
            }

            if (now - _heardMs < QuietMs || !_player.Motor.Vehicle.Airborne)
            {
                _unaskedMs = now;
                return;
            }

            // Time spent falling here is not there to be run again when the client's commands come after all.
            Accrue(now);
            bool stepped = false;
            for (; now - _unaskedMs >= MovementNetcode.TickMilliseconds && _player.Motor.Vehicle.Airborne;
                 _unaskedMs += MovementNetcode.TickMilliseconds)
            {
                _credit = Math.Max(0.0, _credit - MovementNetcode.TickSeconds);
                _player.Motor.StepUnasked();
                _playfield.Metrics.UnaskedStep();
                stepped = true;
            }

            if (stepped)
            {
                _player.Motor.NotePlace();
                Remember();
            }
        }

        /// <summary>
        /// Once a tick, after everything on the playfield ran: the client hears of what the server did to its character
        /// (a root, a snare, a teleport) in the same tick.
        /// </summary>
        internal void Tick()
        {
            if (Mode == MovementMode.Legacy)
                return;
            NoteServerChanges();
            if (Decides)
                Announce();
            double now = Now;
            if (_stateOpen && now - _stateMs > StateLostMs)
                Send(_stateReason);
            else if (_stateOpen && now - _stateSentMs >= StateRepeatMs && Datagrams is { } peer && peer.IsAlive(now))
            {
                _stateSentMs = now;
                peer.Send(MovementDatagramKind.State, BuildState().WritePayload);
            }
        }

        void TakeWaiting()
        {
            // Until the client says it is in play the character keeps still, protected as it is (InZoneInGrace).
            if (!_player.AcceptsClientMoves(DateTime.UtcNow))
            {
                while (_waiting.Count > MovementNetcode.MaxCommandsPerPacket)
                    _taken = _waiting.Dequeue().Number;

                return;
            }

            Accrue(Now);
            if (Mode == MovementMode.Shadow)
            {
                TakeBesideTheClient();
                return;
            }

            int took = 0;
            bool mispredicted = false;
            CharacterMotor motor = _player.Motor;
            while (_waiting.Count > 0)
            {
                (uint number, MoveCommand command) = _waiting.Peek();
                if (_serverMoves)
                {
                    TakeWhileServerMoves(command);
                    if (_serverMoves)
                    {
                        _waiting.Dequeue();
                        _taken = number;
                        continue;
                    }

                    if (_waiting.Count == 0)
                        break;
                }

                _pressedAxes = command.Axes;
                if (_held)
                    command = command.WhenHeld();
                bool still = command.Axes.Bits == 0 && !command.IsOnce && motor.IsStill;
                bool step = still || _credit >= MovementNetcode.TickSeconds;
                if (!step && _waiting.Count <= MostWaiting)
                    break;
                _waiting.Dequeue();
                if (step)
                    _credit = Math.Max(0.0, _credit - MovementNetcode.TickSeconds);
                else
                    NoteLate();
                motor.TakeCommand(command, step);
                _taken = number;
                took++;
                if (motor.TakeMisprediction())
                    mispredicted = true;
                // Something on the way put the character elsewhere: what is left was made for the place it has left.
                if (motor.Placements != _motorPlacements)
                    break;
                if (_hasClaim && _taken == _claimCommand && !mispredicted)
                    JudgeClaim(motor);
            }

            if (took == 0)
                return;
            _playfield.Metrics.Commands(took);
            motor.NotePlace(BodyAgeMs(Now));
            if (motor.Placements != _motorPlacements)
            {
                NoteServerChanges();
                return;
            }

            Remember();
            if (mispredicted)
                Send(MovementStateReason.Changed);
        }

        /// <summary>
        /// The server has the character: its commands are only counted. A key pressed anew, a jump or a change of posture
        /// ends a /follow, as stock's next movement action does, and is then taken like any other.
        /// </summary>
        void TakeWhileServerMoves(in MoveCommand command)
        {
            bool pressed = command.IsOnce || Pressed(_pressedAxes.Forward, command.Axes.Forward)
                || Pressed(_pressedAxes.Strafe, command.Axes.Strafe) || Pressed(_pressedAxes.Turn, command.Axes.Turn)
                || Pressed(_pressedAxes.Elevate, command.Axes.Elevate);
            _pressedAxes = command.Axes;
            if (!pressed || _player.Motor.FollowTarget == null)
                return;
            _player.Motor.EndFollow();
            NoteServerChanges();
        }

        static bool Pressed(int before, int now) => now != 0 && now != before;

        /// <summary>Whether the client's body, after the same command, is where the server's is.</summary>
        void JudgeClaim(CharacterMotor motor)
        {
            _hasClaim = false;
            // While a state is on its way the client's body is the one from before it.
            if (_stateOpen || _claimState != _state)
                return;
            _playfield.Metrics.Compared();
            N3Lite.Vec3 at = motor.Vehicle.Position;
            double meters = Distance(_claim, at.X, at.Y, at.Z);
            if (meters <= ToleranceMeters)
                return;
            Corrections++;
            _playfield.Metrics.Missed(motor.State, motor.IsFalling, meters);
            LogMiss("corrected", motor.State, meters, at.X, at.Y, at.Z);
            Remember();
            Send(MovementStateReason.Corrected);
        }

        /// <summary>The claim is rounded to the centimetre on every axis.</summary>
        const double ToleranceMeters = MovementNetcode.CorrectionMeters + 0.01;

        static double Distance(MsgVector3 claim, float x, float y, float z)
        {
            double dx = claim.X - x, dy = claim.Y - y, dz = claim.Z - z;
            return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        }

        /// <summary>
        /// The client decides and reports its position as before; its commands go to a second body, and only how far that
        /// one ends from the client's is noted.
        /// </summary>
        void TakeBesideTheClient()
        {
            CharacterMotor motor = _player.Motor;
            double now = Now;
            // The two hear of a change of posture by different messages: for a moment they may differ.
            if (_shadow == null || (byte)motor.State == _shadow.Mode)
                _shadowModeMs = now;
            if (_shadow == null || now - _shadowModeMs > QuietMs)
                FollowWithShadow();
            ShadowBody shadow = _shadow!;

            int commands = 0;
            while (_waiting.Count > 0)
            {
                (_taken, MoveCommand command) = _waiting.Dequeue();
                commands++;
                if (_serverMoves)
                    continue;
                shadow.Step(_held ? command.WhenHeld() : command, motor);
                if (!_hasClaim || _taken != _claimCommand)
                    continue;
                _hasClaim = false;
                if (_shadowIsNew || _stateOpen || _claimState != _state)
                {
                    _shadowIsNew = false;
                    shadow.MoveTo(_claim);
                    continue;
                }

                _playfield.Metrics.Compared();
                (float x, float y, float z) = shadow.Position;
                double meters = Distance(_claim, x, y, z);
                if (meters <= ToleranceMeters)
                    continue;
                Corrections++;
                _playfield.Metrics.Missed((MovementState)shadow.Mode, shadow.Airborne, meters);
                LogMiss("shadow differs", (MovementState)shadow.Mode, meters, x, y, z);
                shadow.MoveTo(_claim);
            }

            if (commands > 0)
                _playfield.Metrics.Commands(commands);
        }

        /// <summary>From the character as it is; the client's own place, at its next word of it, is where they are compared from.</summary>
        void FollowWithShadow()
        {
            _shadow ??= new ShadowBody();
            _shadow.Follow(_player.Motor);
            _shadowIsNew = true;
            _shadowModeMs = Now;
        }

        /// <summary>The server pulled a client back that still decides its position: the shadow starts again from there.</summary>
        internal void ClientPulledBack()
        {
            _shadow = null;
            _hasClaim = false;
        }

        void LogMiss(string what, MovementState mode, double meters, float x, float y, float z)
        {
            double now = Now;
            if (now - _missLoggedMs < 1000.0)
                return;
            _missLoggedMs = now;
            _player.Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Movement {0} character={1} mode={2} by={3:F2}m server=({4:F2},{5:F2},{6:F2}) client=({7:F2},{8:F2},{9:F2}) rtt={10:F0}ms",
                what, _player.Identity.Instance, mode, meters, x, y, z, _claim.X, _claim.Y, _claim.Z, _roundTripMs));
        }

        void NoteLate()
        {
            Late++;
            _lateSinceLog++;
            _playfield.Metrics.Late();
            double now = Now;
            if (now - _lateLoggedMs < 10_000.0)
                return;
            _lateLoggedMs = now;
            _player.Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Movement commands ahead of real time character={0} withoutTime={1} rtt={2:F0}ms",
                _player.Identity.Instance, _lateSinceLog, _roundTripMs));
            _lateSinceLog = 0;
        }

        /// <summary>Real time that passed is time the client's commands may use.</summary>
        void Accrue(double now)
        {
            double most = _player.IsFightingPlayer(DateTime.UtcNow) ? PvpCreditSeconds : LongestCreditSeconds;
            _credit = Math.Min(most, _credit + (Math.Max(0.0, now - _creditMs) / 1000.0));
            _creditMs = now;
        }

        void NoteTimes(MovementCommandsMessage packet, double now)
        {
            if (_clientTimeMs == 0.0 || MovementNetcode.IsAfter(packet.ClientTime, _clientTime))
            {
                _clientTime = packet.ClientTime;
                _clientTimeMs = now;
                _viewTime = packet.ViewTime;
                _viewMs = now;
            }

            if (packet.SnapshotTime == 0)
                return;
            double trip = MovementNetcode.Difference(_playfield.ServerTime, packet.SnapshotTime) - packet.SnapshotAgeMs;
            if (trip is < 0.0 or > 10_000.0)
                return;
            _roundTripMs = _roundTripMs < 0.0 ? trip : _roundTripMs + ((trip - _roundTripMs) * 0.1);
        }

        /// <summary>The client's clock as its newest packet had it, and how long ago that came: for its round-trip time.</summary>
        internal (uint ClientTime, ushort HeldMs) EchoTime(double nowMs)
            => (_clientTime, (ushort)Math.Clamp(nowMs - _clientTimeMs, 0.0, ushort.MaxValue));

        /// <summary>The server time at which the client is drawing other characters now; false when it draws none from snapshots.</summary>
        internal bool TryGetViewTime(out uint viewTime)
        {
            viewTime = unchecked(_viewTime + (uint)(Now - _viewMs));
            return DrawsSnapshots && _viewTime != 0;
        }

        static uint TimeOf(uint command) => unchecked((uint)(long)(command * MovementNetcode.TickMilliseconds));

        /// <summary>
        /// How long ago the body was where it is: the commands' own count tells it, so moves that arrive unevenly are drawn
        /// evenly.
        /// </summary>
        internal int BodyAgeMs(double nowMs)
            => _commandClock.Known
                ? Math.Clamp(MovementNetcode.Difference(_commandClock.Now(nowMs), TimeOf(_taken)), 0, 1000)
                : 0;

        /// <summary>
        /// Compares the body with the one the last command left. Whatever is different, the server did: the client cannot
        /// foresee it and is told.
        /// </summary>
        void NoteServerChanges()
        {
            CharacterMotor motor = _player.Motor;
            bool moved = motor.SettleBody();
            bool placed = motor.Placements != _motorPlacements || (moved && Decides && !_serverMoves && !motor.ServerMoves);
            bool serverMoves = motor.ServerMoves;
            bool held = _player.IsRooted || _player.IsDead;
            MovementStateReason reason;
            if (placed)
            {
                reason = MovementStateReason.Placed;
                _placement++;
                _waiting.Clear();
                _hasClaim = false;
                _taken = _newest;
            }
            else if (serverMoves != _serverMoves)
                reason = serverMoves ? MovementStateReason.ServerMoves : MovementStateReason.PlayerMoves;
            else if (held != _held || (Decides && !serverMoves && !SameBody(motor.CaptureBody(), _body)))
                reason = MovementStateReason.Changed;
            else if (!motor.CommandValues.Equals(_values))
                reason = MovementStateReason.ValuesChanged;
            else
                return;

            Remember();
            if (_shadow != null)
                FollowWithShadow();
            Send(reason);
        }

        /// <summary>The headings are left out: the player's next command brings its own.</summary>
        static bool SameBody(in MovementBodyState a, in MovementBodyState b)
            => a.Position.X == b.Position.X && a.Position.Y == b.Position.Y && a.Position.Z == b.Position.Z
                && a.Velocity.X == b.Velocity.X && a.Velocity.Y == b.Velocity.Y && a.Velocity.Z == b.Velocity.Z
                && a.VerticalVelocity == b.VerticalVelocity && a.JumpHeight == b.JumpHeight
                && a.Airborne == b.Airborne && a.FallingEnabled == b.FallingEnabled && a.InLiquid == b.InLiquid
                && a.Mode == b.Mode && a.LastSpeedMode == b.LastSpeedMode && a.Axes == b.Axes
                && a.ForwardState == b.ForwardState && a.ForwardDirection == b.ForwardDirection
                && a.StrafeState == b.StrafeState && a.StrafeDirection == b.StrafeDirection
                && a.ElevateState == b.ElevateState && a.ElevateDirection == b.ElevateDirection
                && a.TurnState == b.TurnState && a.TurnDirection == b.TurnDirection && a.JumpState == b.JumpState;

        void Remember()
        {
            CharacterMotor motor = _player.Motor;
            _motorPlacements = motor.Placements;
            _body = motor.CaptureBody();
            _values = motor.CommandValues;
            _held = _player.IsRooted || _player.IsDead;
            _serverMoves = motor.ServerMoves;
        }

        void Send(MovementStateReason reason)
        {
            _player.LastMovementPlacement = _placement;
            _state++;
            _stateOpen = true;
            _stateReason = reason;
            _stateMs = _stateSentMs = Now;
            MovementStateMessage state = BuildState();
            // TCP always, so it arrives; by UDP as well when there is one, where a lost TCP packet does not hold it up.
            Session.Send(state);
            if (Datagrams is { } peer && peer.IsAlive(_stateMs))
                peer.Send(MovementDatagramKind.State, state.WritePayload);
        }

        MovementStateMessage BuildState() => new()
        {
            Identity = _player.Identity,
            Placement = _placement,
            Number = _state,
            Reason = _stateReason,
            ServerMoves = _serverMoves,
            Held = _held,
            Command = _taken,
            ServerTime = _playfield.ServerTime,
            Body = _player.Motor.CaptureBody(),
            Values = _player.Motor.CommandValues
        };

        /// <summary>
        /// Clients without snapshots see the player by the moves stock clients send: every action as it was taken, the
        /// heading while it turns, and the position now and then on a long run.
        /// </summary>
        void Announce()
        {
            CharacterMotor motor = _player.Motor;
            double now = Now;
            foreach (CharDCMoveMessage move in motor.CommandMoves)
                _player.Cell?.Announce(move, _player);
            bool told = motor.CommandMoves.Count > 0;
            motor.CommandMoves.Clear();
            float yaw = motor.YawRadians;
            if (!told && !_serverMoves)
            {
                bool turned = Math.Abs(CharacterMotor.NormalizeRadians(yaw - _announcedYaw)) > 0.03f;
                if (!(turned && now - _announcedMs >= 200.0) && !(motor.IsMoving && now - _announcedMs >= 2000.0))
                    return;
                _player.Cell?.Announce(motor.CreateMove(MovementAction.Update), _player);
            }

            _announcedYaw = yaw;
            _announcedMs = now;
        }
    }
}
