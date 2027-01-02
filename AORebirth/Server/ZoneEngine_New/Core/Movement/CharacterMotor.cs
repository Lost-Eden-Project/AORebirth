namespace ZoneEngine_New.Core.Movement
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using AORebirth.World.Pathfinding;

    using N3Lite;
    using N3Lite.Surfaces;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;
    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using CharMovement = N3Lite.AORules.CharMovement;
    using CharMovementRules = N3Lite.AORules.CharMovementRules;
    using MovementStats = N3Lite.AORules.MovementStats;
    using RulesStatus = N3Lite.AORules.CharMovementStatus;

    /// <summary>
    /// Server locomotion: one <see cref="CharMovement"/> (N3Lite.AORules) per character, the game's own movement state
    /// machine, speed curves, jump, flight and turn rates. A player is driven by the wire's movement actions through
    /// <see cref="CharMovement.Act"/>; an NPC takes no Act input, only states and the follow paths it announces to
    /// observers (<see cref="CharMovement.SetFollowPath"/>), so it moves along them the way their clients move it. The
    /// client-position gates, flight authority and navmesh planning stay here.
    /// </summary>
    public sealed partial class CharacterMotor : Net.MovementBody.IWorld
    {
        const MovementFlags TranslationFlags =
            MovementFlags.Forward | MovementFlags.Backward
            | MovementFlags.StrafeLeft | MovementFlags.StrafeRight;

        const MovementFlags TurnFlags = MovementFlags.TurnLeft | MovementFlags.TurnRight;

        readonly Character _character;
        readonly CharMovement _move;
        readonly CharVehicleSim _sim;
        readonly NpcVehicleSim? _npc;
        readonly List<Vector3> _path = new();
        readonly List<Vec3> _followScratch = new();
        readonly List<Vector3> _navigateScratch = new();
        readonly List<System.Numerics.Vector3> _navMeshScratch = new();

        Quaternion? _syncedRotation;
        int _playerPathIndex = -1;
        // The character a player's acknowledged /follow steers at, or null.
        Character? _followTarget;
        // Whether the last step of that /follow moved the body, so its start breaks a cast once (BreakCastOnFollowMove).
        bool _followMoving;
        bool _voidWarned;
        bool _holdingOverVoid;
        bool _hadFlightAuthority;

        public CharacterMotor(Character character)
        {
            _character = character ?? throw new ArgumentNullException(nameof(character));
            _move = new CharMovement(isNpc: !character.IsPlayer, MovementConfig.Mass, MovementConfig.BodyRadius);
            _sim = _move.Core.Vehicle;
            _npc = _move.Core.Npc;
            _move.FlagsSet += flag => SetCharacterFlag(flag, true);
            _move.FlagsCleared += flag => SetCharacterFlag(flag, false);
            _move.Core.JumpStarted += () => Jumped?.Invoke();
            // Deep liquid under the body (the surface's water, as the client's): queued during the step and applied
            // after it, as LostEden.Core's N3CharVehicle raises LiquidChanged at its step's end.
            _move.Core.EnteredLiquid += () => _liquidChanges.Add(true);
            _move.Core.LeftLiquid += () => _liquidChanges.Add(false);
            // Status.LastSpeedMode starts at Walk inside the package; a fresh body is a standing runner.
            _move.ApplyStatus(RulesStatus.Fields.Default, (int)MovementState.Run);
        }

        public MovementFlags MovementFlags => CurrentFlags;

        public MovementState State => (MovementState)_move.State;

        bool IsPlayer => _npc == null;

        bool IsPlayerFlying => IsPlayer && _move.State == (int)MovementState.Fly;

        /// <summary>A /follow or a path steers the body, not the player's heading.</summary>
        bool SteersItself => _followTarget != null || HasPath;

        /// <summary>The input flags, from the movement status (N3Lite's flags share our bit layout).</summary>
        MovementFlags CurrentFlags => (MovementFlags)(int)_move.Core.Flags;

        /// <summary>The body's arrive brake distance at its current top speed.</summary>
        public float SlowingDistance => _sim.SlowingDistance;

        /// <summary>The vehicle itself.</summary>
        public CharVehicleSim Vehicle => _sim;

        bool Jumping => _sim.JumpHeight != 0f;

        public MovementStatusBlock BuildMovementStatus()
            => IsPlayer ? BuildPlayerMovementStatus() : BuildNpcMovementStatus();

        /// <summary>
        /// A player's status is the movement state machine's own fields. A server-driven path shows as forward.
        /// Players carry their world velocity (and speed factor 1.0) the way retail sends them: observers that spawn a
        /// player mid-run move him from this, and a zero velocity left him animating in place, snapping on updates. The
        /// 0x1A float goes out only while a translation is held, since on a standing player it set the client running
        /// at login.
        /// </summary>
        MovementStatusBlock BuildPlayerMovementStatus()
        {
            RulesStatus.Fields f = _move.Status.Current;
            if (HasPath)
            {
                f.FwdState = RulesStatus.Active;
                f.FwdDir = RulesStatus.DirForward;
            }

            bool forward = f.FwdState == RulesStatus.Active && f.FwdDir == RulesStatus.DirForward;
            bool backward = f.FwdState == RulesStatus.Active && f.FwdDir == RulesStatus.DirReverse;
            bool moving = f.FwdState == RulesStatus.Active || f.StrafeState == RulesStatus.Active;
            ComputeSpawnVelocity(forward, backward, out float velocityX, out float velocityY, out float velocityZ);

            return new MovementStatusBlock
            {
                VelocityX = velocityX,
                VelocityY = velocityY,
                VelocityZ = velocityZ,
                PlayerSpeedFactor = moving ? 1f : 0f,
                Header = 0x80,
                ModeId = (byte)f.Mode,
                FwdState = (byte)f.FwdState,
                FwdDir = (byte)f.FwdDir,
                StrafeState = (byte)f.StrafeState,
                StrafeDir = (byte)f.StrafeDir,
                ElevateState = (byte)f.ElevState,
                ElevateDir = (byte)f.ElevDir,
                TurnState = (byte)f.TurnState,
                TurnDir = (byte)f.TurnDir,
                JumpState = (byte)f.JumpState,
                LastSpeedMode = (byte)_move.LastSpeedMode
            };
        }

        /// <summary>An NPC moves only along its follow path, which shows as forward; no velocity block.</summary>
        MovementStatusBlock BuildNpcMovementStatus()
        {
            int mode = _move.State;
            bool forward = HasPath && mode != (int)MovementState.Sit;
            int lastSpeed = mode is (int)MovementState.Walk or (int)MovementState.Run ? mode : _move.LastSpeedMode;
            return new MovementStatusBlock
            {
                Header = 0,
                ModeId = (byte)mode,
                FwdState = (byte)(forward ? RulesStatus.Active : RulesStatus.Idle),
                FwdDir = (byte)(forward ? RulesStatus.DirForward : 0),
                StrafeState = RulesStatus.Idle,
                StrafeDir = 0,
                ElevateState = RulesStatus.Idle,
                ElevateDir = 0,
                TurnState = RulesStatus.Idle,
                TurnDir = 0,
                JumpState = (byte)(Jumping ? RulesStatus.Airborne : RulesStatus.Idle),
                LastSpeedMode = (byte)lastSpeed
            };
        }

        /// <summary>
        /// The body's velocity. Until it has picked up speed, a held forward/back key counts as full speed along the
        /// heading (retail: Aagent's (0.852, 0, -7.13) is his heading's forward axis times his run speed), so a player who
        /// just pressed forward is never sent as standing still.
        /// </summary>
        void ComputeSpawnVelocity(bool forward, bool backward, out float x, out float y, out float z)
        {
            Vec3 velocity = _sim.Velocity;
            x = velocity.X;
            y = velocity.Y;
            z = velocity.Z;
            if ((x * x) + (z * z) >= 0.01f || forward == backward)
                return;

            // Heading forward axis: the unit Z axis rotated by the character's quaternion.
            Quaternion q = _character.Rotation;
            float dirX = 2f * ((q.xf * q.zf) + (q.wf * q.yf));
            float dirZ = 1f - (2f * ((q.xf * q.xf) + (q.yf * q.yf)));
            float speed = _sim.MaxVel * (forward ? 1f : -1f);
            x = dirX * speed;
            y = 0f;
            z = dirZ * speed;
        }

        /// <summary>
        /// Directional CharDCMove packets for a client that just spawned this character.
        /// Posture and speed-mode switches are omitted. Unknown is 0 so the client applies
        /// each move to this identity. Empty when the character is not moving directionally.
        /// </summary>
        public List<CharDCMoveMessage> BuildSpawnMoves()
        {
            var messages = new List<CharDCMoveMessage>(4);
            if (!IsPlayer)
            {
                if (HasPath)
                    messages.Add(CreateMove(MovementAction.ForwardStart));
                return messages;
            }

            RulesStatus.Fields f = _move.Status.Current;
            if (HasPath || (f.FwdState == RulesStatus.Active && f.FwdDir == RulesStatus.DirForward))
                messages.Add(CreateMove(MovementAction.ForwardStart));
            else if (f.FwdState == RulesStatus.Active && f.FwdDir == RulesStatus.DirReverse)
                messages.Add(CreateMove(MovementAction.BackwardStart));
            if (f.StrafeState == RulesStatus.Active && f.StrafeDir == RulesStatus.DirLeft)
                messages.Add(CreateMove(MovementAction.StrafeLeftStart));
            else if (f.StrafeState == RulesStatus.Active && f.StrafeDir == RulesStatus.DirRight)
                messages.Add(CreateMove(MovementAction.StrafeRightStart));
            if (f.TurnState == RulesStatus.Turning && f.TurnDir == RulesStatus.DirLeft)
                messages.Add(CreateMove(MovementAction.TurnLeftStart));
            else if (f.TurnState == RulesStatus.Turning && f.TurnDir == RulesStatus.DirRight)
                messages.Add(CreateMove(MovementAction.TurnRightStart));
            if (f.ElevState == RulesStatus.Active && f.ElevDir == RulesStatus.DirUp)
                messages.Add(CreateMove(MovementAction.ElevateUpStart));
            if (f.JumpState == RulesStatus.Airborne)
                messages.Add(CreateMove(MovementAction.JumpStart));
            return messages;
        }

        internal CharDCMoveMessage CreateMove(MovementAction action)
        {
            Quaternion rotation = _character.Rotation;
            Vector3 position = _character.Position;
            return new CharDCMoveMessage
            {
                Identity = _character.Identity,
                Unknown = 0,
                MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
                Heading = new MsgQuaternion
                {
                    X = rotation.xf,
                    Y = rotation.yf,
                    Z = rotation.zf,
                    W = rotation.wf
                },
                Position = new MsgVector3
                {
                    X = position.xf,
                    Y = position.yf,
                    Z = position.zf
                },
                DeltaTime = 0,
                Unknown2 = 0,
                Unknown3 = 0
            };
        }

        /// <summary>An NPC is following its announced path; a player body is on a server-driven path.</summary>
        public bool HasPath => _npc != null
            ? _npc.HasFollowTarget
            : _playerPathIndex >= 0 && _playerPathIndex < _path.Count;

        /// <summary>
        /// True while translating (keys/path) or still carrying planar speed.
        /// Ranged weapon ticks use this so a held run key and residual slide both pause fire.
        /// </summary>
        public bool IsMoving =>
            (CurrentFlags & TranslationFlags) != 0
            || HasPath
            || _sim.Speed > MovementConfig.SpeedStopEpsilon;

        /// <summary>
        /// Moving, or still working off a move no tick saw (<see cref="NoteUnseenMove"/>): ranged weapons and the specials
        /// that need a standing shooter wait.
        /// </summary>
        public bool HoldsFire => IsMoving || _unseenMoveSeconds > 0.0;

        /// <summary>In the air (falling or jumping) and not flying.</summary>
        public bool IsFalling => _sim.Airborne && _move.State != (int)MovementState.Fly;

        /// <summary>
        /// Where this body stands for anyone chasing it: its feet, or, while a jump or fall carries it off the floor, the
        /// floor straight beneath it, where it comes down. The top of a hop is not a place to walk to: no route ends in the
        /// air, so a pack chasing a player who kept jumping found them unreachable at every hop and stalled together
        /// (Lost Eden 2026-12-02, a train of hecklers). Only a ground mode is lifted off the floor by jumping or falling
        /// alone (sky-walking is refused, <see cref="IsPlausibleClientHeight"/>); a flyer or a swimmer keeps its own height.
        /// A body standing on a ledge or rock top is on that floor and stays there.
        /// </summary>
        public Vector3 ChaseFeet()
        {
            Vector3 feet = _character.Position;
            if (_move.State == (int)MovementState.Fly || _move.State == (int)MovementState.Swim)
                return feet;

            // A pack asks once per NPC per think; one probe per position answers them all.
            if (_chaseFeetFor is Vector3 asked && asked.x == feet.x && asked.y == feet.y && asked.z == feet.z
                && ReferenceEquals(_chaseFeetPlayfield, _character.Playfield))
                return _chaseFeet;

            Vector3 ground = feet;
            Playfield? playfield = _character.Playfield;
            if (playfield != null && !playfield.TrySnapFeetToFloor(feet, out _))
            {
                PlayfieldWorldSimulation? world = playfield.WorldAccess.Instance;
                if (world != null
                    && world.TryRaycastDown(new Vector3(feet.x, feet.y + MovementConfig.GroundProbeLift, feet.z),
                        MovementConfig.VoidProbeDepth, out Vector3 below)
                    && below.y < feet.y)
                    ground = new Vector3(feet.x, below.y, feet.z);
            }

            _chaseFeetFor = new Vector3(feet.x, feet.y, feet.z);
            _chaseFeetPlayfield = playfield;
            _chaseFeet = ground;
            return ground;
        }

        Vector3? _chaseFeetFor;
        Playfield? _chaseFeetPlayfield;
        Vector3 _chaseFeet = new(0, 0, 0);

        public event Action? PathCompleted;

        /// <summary>Raised when a jump actually starts (not a failed sit/unarmed attempt).</summary>
        public event Action? Jumped;

        /// <summary>The movement rules' stats: <see cref="CharMovement.SetStats"/> takes the whole struct each time.</summary>
        public void RefreshFromStats()
        {
            MovementStats stats = BuildMovementStats();
            Vec3 velocity = _sim.Velocity;
            _move.SetStats(stats);
            // New values put a flyer into Fly again, and that takes the climb or dive out of its velocity. Every buff that
            // came or went pulled a climbing player back.
            if (IsPlayerFlying)
                _sim.SetVel(velocity);
            // The rules' Fly curve on the same Run Speed the vehicle gets: what the client's own vehicle flies at.
            _flightTopSpeed = CharMovementRules.MaxSpeed((int)MovementState.Fly, 1, stats.RunSpeed);
        }

        float _flightTopSpeed;

        /// <summary>The full (buffed) values of the stats the movement rules read.</summary>
        MovementStats BuildMovementStats() => new()
        {
            RunSpeed = MovementRunSpeed(),
            Strength = _character.Stats.GetOrZero(CharacterStat.Strength),
            Agility = _character.Stats.GetOrZero(CharacterStat.Agility),
            GmLevel = _character.Stats.GetOrZero(CharacterStat.GmLevel),
            Features = ResolveFeatures(),
            OrientationMode = _character.Stats.GetOrZero(CharacterStat.OrientationMode),
            TurnSpeed = _character.Stats.GetOrZero(CharacterStat.TurnSpeed),
            MechData = _character.Stats.GetOrZero(CharacterStat.MechData),
            Scale = _character.Stats.GetOrZero(CharacterStat.Scale)
        };

        /// <summary>
        /// Run Speed as the movement rules take it: a player's full Run Speed without its ability trickle. With the trickle
        /// in, Delmus (Run Speed 1623, trickle 294) moved at 10.90 against the client's 9.83.
        /// </summary>
        int MovementRunSpeed()
        {
            int runSpeed = _character.Stats.GetOrZero(CharacterStat.RunSpeed);
            if (_character is Player player)
                runSpeed -= player.SkillCatalog.Trickle(_character.Stats, CharacterStat.RunSpeed);
            return Math.Max(0, runSpeed);
        }

        /// <summary>
        /// Features (stat 224) is the body's MonsterData record: an NPC has it copied on at spawn, a player never stores
        /// it. Bit 0x4 (can move) gates sitting and standing in the state machine and an NPC's following at all, so an
        /// unresolved body counts as mobile.
        /// </summary>
        int ResolveFeatures()
        {
            if (_character.Stats.TryGetValue(CharacterStat.Features, out int stored) && !StatCollection.IsUnset(stored))
                return stored;

            int monsterData = _character.Stats.GetOrZero(CharacterStat.MonsterData);
            if (_character.Playfield?.GetService<GameData.IGameData>() is { } gameData
                && gameData.TryGetMonsterFeatures(monsterData, out int features))
                return features;

            return GameData.MonsterBodyFeatures.CanMove;
        }

        public void OnStatChanged(CharacterStat stat, int previous, int next, bool isInitialSet)
        {
            switch (stat)
            {
                case CharacterStat.RunSpeed:
                case CharacterStat.Strength:
                case CharacterStat.Agility:
                case CharacterStat.Stamina:
                case CharacterStat.Sense:
                case CharacterStat.GmLevel:
                case CharacterStat.Features:
                case CharacterStat.MonsterData:
                case CharacterStat.OrientationMode:
                case CharacterStat.TurnSpeed:
                case CharacterStat.MechData:
                case CharacterStat.Scale:
                    RefreshFromStats();
                    break;
            }
        }

        /// <summary>Starts a new path from where the character stands.</summary>
        public void SetPath(IReadOnlyList<Vector3> waypoints)
        {
            ClearPath();
            if (IsPlayer)
            {
                FullStop();
                CopyPlayerWaypoints(waypoints);
            }
            else
                FollowPath(waypoints);
        }

        /// <summary>
        /// Plans a corridor through the playfield navmesh when one is loaded; otherwise a single waypoint.
        /// Replaces an active path without halting residual velocity.
        /// </summary>
        public void NavigateTo(Vector3 destination)
        {
            PlanIntoScratch(destination);
            if (HasPath)
                ReplacePath(_navigateScratch);
            else
                SetPath(_navigateScratch);
        }

        /// <summary>
        /// Remaining path points for SCFU. Empty when idle so HasWaypoints stays clear. For an NPC these are the
        /// follow points it has not yet reached, i.e. what it is still steering along.
        /// </summary>
        public MsgVector3[] CopyRemainingWaypoints()
        {
            if (!HasPath)
                return [];

            if (_npc != null)
            {
                IReadOnlyList<Vec3> queue = _npc.FollowQueue;
                var points = new MsgVector3[queue.Count];
                for (int i = 0; i < queue.Count; i++)
                    points[i] = new MsgVector3 { X = queue[i].X, Y = queue[i].Y, Z = queue[i].Z };
                return points;
            }

            var remaining = new MsgVector3[_path.Count - _playerPathIndex];
            for (int i = _playerPathIndex; i < _path.Count; i++)
                remaining[i - _playerPathIndex] = new MsgVector3 { X = _path[i].xf, Y = _path[i].yf, Z = _path[i].zf };
            return remaining;
        }

        /// <summary>Flat meters of path still ahead of the body. Zero when idle.</summary>
        public float RemainingPathMeters()
        {
            if (!HasPath)
                return 0f;

            if (_npc != null)
            {
                IReadOnlyList<Vec3> queue = _npc.FollowQueue;
                if (queue.Count == 0)
                    return 0f;

                float ahead = FlatDistance(_sim.Position, queue[0]);
                for (int i = 1; i < queue.Count; i++)
                    ahead += FlatDistance(queue[i - 1], queue[i]);
                return ahead;
            }

            float remaining = FlatDistance(_character.Position, _path[_playerPathIndex]);
            for (int i = _playerPathIndex + 1; i < _path.Count; i++)
                remaining += FlatDistance(_path[i - 1], _path[i]);
            return remaining;
        }

        /// <summary>How far behind its target a /follow stops (Gamecode.dll player vehicle forward channel, 10071537).</summary>
        public const float FollowDistanceMeters = CharVehicleSim.FollowStandOff;

        /// <summary>The character this player's /follow steers at, or null.</summary>
        public Character? FollowTarget => _followTarget;

        /// <summary>
        /// Starts the server's copy of a player /follow, as every client that applies the FollowTarget ack runs it: the
        /// sim's own follow channel (<see cref="CharVehicleSim.SetFollowDynel"/>, Gamecode.dll 1007034b) arrives at the
        /// point <see cref="FollowDistanceMeters"/> short of the target, the same steering the clients run, so the body
        /// ends where theirs does. The follower's client sends no movement actions meanwhile, only an Update about every
        /// 5 s. Its next other movement action ends the follow (<see cref="Consume"/>), as it does on the clients.
        /// </summary>
        public void BeginFollow(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (!IsPlayer || ReferenceEquals(target, _character))
                return;

            ClearPath();
            NoteServerStop(_ranSinceReport);
            FullStop();
            _followTarget = target;
            _followMoving = false;
            _sim.FollowCanMove = !_character.IsRooted;
            _sim.SetFollowDynel(ToVec3(target.Position));
        }

        /// <summary>Ends a /follow (1007034b with no target): the status takes the body back, stopped.</summary>
        public void EndFollow()
        {
            if (_followTarget == null)
                return;

            NoteServerStop(_ranSinceReport);
            _followTarget = null;
            _followMoving = false;
            _sim.ClearFollowDynel();
            _sim.SetForwardDrive(0f);
            _sim.Halt();
            _sim.SetDirection(1);
        }

        /// <summary>
        /// Before each step of the follow, as the client's vehicle does (N3CharVehicle.BeginStep, Character.TickFollow):
        /// the followed character's position for the follow channel, and whether the follower may walk (rooted or
        /// stunned: the client's Features lack 0x4, 10070503). Ends when the target is gone, dead or on another
        /// playfield, or the follower died, and when the follower's client no longer shows the target (out of range, or
        /// hidden from it): the server would steer after someone the player cannot see.
        /// </summary>
        void SteerFollow()
        {
            Character target = _followTarget!;
            if (_character.IsDead || target.IsDead || !ReferenceEquals(target.Playfield, _character.Playfield))
            {
                EndFollow();
                return;
            }

            if (_character is Player follower && _character.Playfield?.GetService<PlayfieldLocality>() is { } locality
                && !locality.IsVisibleTo(target, follower))
            {
                Player.StopFollowForEveryone(follower, locality);
                return;
            }

            _sim.FollowCanMove = !_character.IsRooted;
            _sim.FollowDynelPosition = ToVec3(target.Position);
        }

        /// <summary>
        /// A /follow moves the body without any movement action from the follower's client, so the ForwardStart rule in
        /// <see cref="ActPlayer"/> never sees it. When a step of the follow starts the body moving, the same rule applies
        /// here: walking keeps a cast going, any faster mode breaks it. Only the start counts, as with ForwardStart. A cast
        /// cannot begin while the follow is moving (the cast gate refuses a moving caster), so one started while the
        /// follower stood within reach breaks when the target walks off and the follow moves again.
        /// </summary>
        void BreakCastOnFollowMove()
        {
            bool moving = _followTarget != null && _sim.Speed > MovementConfig.SpeedStopEpsilon;
            bool started = moving && !_followMoving;
            _followMoving = moving;
            if (started && State != MovementState.Walk)
                _character.InterruptTimedActions(TimedActionInterrupt.Movement);
        }

        public void ClearPath()
        {
            bool had = HasPath || _path.Count > 0;
            _path.Clear();
            _playerPathIndex = -1;
            if (_npc != null && _npc.HasFollowTarget)
                _move.Core.ClearPath();
            if (!had)
                return;

            if (IsPlayer)
            {
                // The path follower drove the body directly; the status (stopped since SetPath) takes it back.
                _move.OnWaypointPath = false;
                _sim.SetForwardDrive(0f);
                _sim.Halt();
                _sim.SetDirection(1);
            }

            PathCompleted?.Invoke();
        }

        /// <summary>
        /// Swaps the active path without clearing velocity or raising <see cref="PathCompleted"/>: the body keeps its
        /// speed into the new path.
        /// </summary>
        public void ReplacePath(IReadOnlyList<Vector3> waypoints)
        {
            if (!IsPlayer)
            {
                FollowPath(waypoints);
                return;
            }

            _path.Clear();
            _playerPathIndex = -1;
            _move.OnWaypointPath = false;
            CopyPlayerWaypoints(waypoints);
        }

        /// <summary>
        /// An NPC's path is the coordinate list its FollowTarget announces (<see cref="NpcFollowTarget.AnnounceCoordinatePath"/>):
        /// where it stands, then the waypoints. The follower snaps to that start and queues the rest, the way an
        /// observing client does, so both move it alike, up to the same <see cref="CharMovement.FollowPathCapacity"/>.
        /// </summary>
        void FollowPath(IReadOnlyList<Vector3> waypoints)
        {
            if (waypoints == null || waypoints.Count == 0)
                return;

            _followScratch.Clear();
            Vector3 start = _character.Position;
            _followScratch.Add(ToVec3(start));
            for (int i = 0; i < waypoints.Count; i++)
                _followScratch.Add(ToVec3(waypoints[i]));

            _move.SetFollowPath(_followScratch, snapToStart: true);
            _character.Position = ToVector3(_sim.Position);
        }

        /// <summary>A player body's server-driven path: Lost-Eden's point-and-drive follower, with Act locked out.</summary>
        void CopyPlayerWaypoints(IReadOnlyList<Vector3> waypoints)
        {
            if (waypoints == null || waypoints.Count == 0)
                return;

            Vector3 start = _character.Position;
            _path.Add(new Vector3(start.x, start.y, start.z));

            // Copy components: callers often pass live Position references that move every tick.
            for (int i = 0; i < waypoints.Count; i++)
            {
                Vector3 point = waypoints[i];
                if (i == 0
                    && Math.Abs(point.x - start.x) < 1e-4
                    && Math.Abs(point.y - start.y) < 1e-4
                    && Math.Abs(point.z - start.z) < 1e-4)
                    continue;

                _path.Add(new Vector3(point.x, point.y, point.z));
            }

            _playerPathIndex = 1;
            _move.OnWaypointPath = HasPath;
        }

        void PlanIntoScratch(Vector3 destination)
        {
            _navigateScratch.Clear();
            NavMeshPathfinder? finder = _character.Playfield?.Pathfinder;
            if (finder != null)
            {
                _navMeshScratch.Clear();
                Vector3 start = _character.Position;
                Playfield? playfield = _character.Playfield;
                if (playfield != null && playfield.TrySnapFeetToFloor(start, out Vector3 startFloor))
                    start = startFloor;
                if (playfield != null && playfield.TrySnapFeetToFloor(destination, out Vector3 destFloor))
                    destination = destFloor;
                if (PathDiag.TryFindPath(
                    finder,
                    new System.Numerics.Vector3((float)start.x, (float)start.y, (float)start.z),
                    new System.Numerics.Vector3((float)destination.x, (float)destination.y, (float)destination.z),
                    _navMeshScratch,
                    PathDiag.Motor)
                    && _navMeshScratch.Count > 0)
                {
                    for (int i = 0; i < _navMeshScratch.Count; i++)
                    {
                        System.Numerics.Vector3 point = _navMeshScratch[i];
                        _navigateScratch.Add(new Vector3(point.X, point.Y, point.Z));
                    }

                    return;
                }
            }

            _navigateScratch.Add(new Vector3(destination.x, destination.y, destination.z));
        }

        public void Halt() => _sim.Halt();

        /// <summary>
        /// Root landed: drop every movement flag, any path and residual speed. True when the
        /// character was moving, so the caller can tell observers it stopped.
        /// </summary>
        public bool StopForRoot()
        {
            bool moving = HasPath || CurrentFlags != MovementFlags.None || _sim.Speed > MovementConfig.SpeedStopEpsilon;
            NoteServerStop(moving || _heldKeys != MovementFlags.None);
            ClearPath();
            if (IsPlayer)
                FullStop();
            _sim.Halt();
            return moving;
        }

        /// <summary>
        /// Fear or Mind Control ended: the client's next move is measured from where the server's path left the body, never
        /// from where the client last stood before it.
        /// </summary>
        public void ReturnControls()
        {
            ClearPath();
            _catchUpDue = false;
            ResetMoveBudget(_character.Position, DateTime.UtcNow);
        }

        public void ResetForPlayfieldTransfer(Vector3 position)
        {
            // Key releases on the old/loading connection may never reach this motor.
            // The destination must not inherit input, a path or a follow from the previous world.
            ClearPath();
            EndFollow();
            ForgetLiquid();
            _heldKeys = MovementFlags.None;
            _catchUpDue = _ranWhileLoading = _loading = false;
            // A full status, no transition: standing still in the current mode, or a swimmer standing in its walk/run.
            RulesStatus.Fields fields = RulesStatus.Fields.Default;
            fields.Mode = _move.State == (int)MovementState.Swim ? DryMode : _move.State;
            _move.ApplyStatus(fields, _move.LastSpeedMode);
            _commandAxes = default;
            SyncModeStats();
            Warp(position);
        }

        /// <summary>
        /// An NPC placed into another playfield (a pet following its owner) arrives out of the water the same way
        /// <see cref="ResetForPlayfieldTransfer"/> brings a player: its spawn there shows the mode it has now.
        /// </summary>
        public void ResetNpcForPlayfieldTransfer(Vector3 position, Quaternion heading)
        {
            ClearPath();
            ForgetLiquid();
            if (_move.State == (int)MovementState.Swim)
            {
                _move.LeaveState();
                SyncModeStats();
            }

            Warp(position, heading);
        }

        /// <summary>The walk/run a swimmer leaves to (the rules' own LeaveSwim target).</summary>
        int DryMode => _move.LastSpeedMode == (int)MovementState.Walk ? (int)MovementState.Walk : (int)MovementState.Run;

        /// <summary>
        /// A body the client builds anew (a zone change, a respawn it rebuilds, a pet's spawn there) starts out of
        /// liquid, and the client puts it into Swim only on entering water. The server's body kept its InLiquid across
        /// the warp, so a swimmer zoned through water arrived in Swim (the client swam on dry land) and the first tick
        /// left Swim on the server alone; only the next zone's FullCharacter cleared it (bug #584). Both bodies now
        /// start dry, and a landing in water switches both into Swim on its first step.
        /// </summary>
        void ForgetLiquid()
        {
            _sim.InLiquid = false;
            _liquidChanges.Clear();
        }

        /// <summary>
        /// Places the vehicle without steering. A rotation goes through <c>SetRelRot</c>, so a warp
        /// that keeps its velocity carries it into the new facing.
        /// </summary>
        public void Warp(Vector3 position, Quaternion? rotation = null, bool resetVelocity = true)
        {
            _placements++;
            _flight = null;
            NotePlacement(position);
            // Read before the body moves: what the way to here has left of the travel budget.
            double carriedBudget = _placementPending ? SettleMoveBudget(DateTime.UtcNow) : double.PositiveInfinity;
            _character.Position = position;
            _sim.Position = ToVec3(position);
            _holdingOverVoid = false;
            // The server may put the body on another floor (a lift): the floor is read again from where it now stands.
            _floorPlayfield = null;
            _roomPlayfield = null;
            _ranSinceReport = false;
            _movingTickSeconds = 0.0;
            // The server placed the body: the client's next move is measured from here and from now, as if standing here.
            ResetMoveBudget(position, DateTime.UtcNow);
            // EXPLOIT guard: a teleport within the playfield earns no travel. Lifts follow each other without a pause, so
            // a fresh allowance at every landing let a client run each stretch between them far above its speed.
            _moveBudget = Math.Min(_moveBudget, carriedBudget);
            NoteSupport(position.yf);
            if (rotation != null)
            {
                _character.Rotation = rotation;
                ApplyHeadingToSim(rotation);
            }

            if (!resetVelocity)
                return;

            _sim.Halt();
            _sim.LandNow(_sim.Position.Y);
            if (_sim.FallingEnabled)
                _sim.BeginFalling();
        }

        /// <summary>
        /// Applies an inbound move. Returns false when the position is rejected, which changes nothing, or when the
        /// movement rules refuse the action, which keeps the position and heading; either way observers are not told.
        /// </summary>
        public bool Consume(CharDCMoveMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            // EXPLOIT guard: a non-finite coordinate or heading component would poison the position, the travel budget
            // and every range and sight check made from it. Refused outright, position and heading unchanged.
            if (!IsFiniteMove(message))
            {
                if (_character is Player refused)
                    refused.Logger.Warn("Rejected CharDCMove with a non-finite position or heading character="
                        + _character.Identity.Instance.ToString(CultureInfo.InvariantCulture));
                return false;
            }
            // Both corrections are per-move verdicts. A root pull-back raised by the last held move used to stay raised
            // after the root ended, and every free move then snapped the client back to where it already was.
            JumpCorrectionDue = false;
            CorrectionRefusal = ClientMoveRefusal.None;
            RootCorrectionDue = false;
            BoundsRefusalDue = false;
            // Still due when the client never said it was in play and its moves are taken all the same.
            EndLoading(DateTime.UtcNow);
            HoldPlacement(message);
            // Fear, Mind Control and a knockback move the body on the server's path: what the client says about it is neither taken nor passed
            // on. Its first free move afterwards is measured from where the server left it (<see cref="ReturnControls"/>).
            if (_character is Player { IsAiControlled: true } || (IsPlayer && IsKnockedBack))
            {
                NoteHeldKeys((MovementAction)message.MoveType);
                return false;
            }

            if (_character.IsRooted)
                return ConsumeRooted(message);

            var action = (MovementAction)message.MoveType;
            _creditedMove = false;
            HoldIdlePosition(message);
            if (!TryAcceptClientPosition(message))
            {
                // Refused here, but the client's key is still down and it will not say so again.
                NoteHeldKeys(action);
                return false;
            }

            ClearPath();
            // A following client sends only Updates; any other action is the player taking the controls back, which ends
            // the follow on every client.
            if (action != MovementAction.Update)
                EndFollow();
            // EXPLOIT guard: sneak starts only through the StartSneak request, which refuses a fighter and a locked
            // Concealment. The client asks with CharacterAction StartSneak and switches only on StartedSneaking, so a
            // SwitchToSneak move from a character the server has not put in sneak skips both checks.
            if (action == MovementAction.SwitchToSneak && State != MovementState.Sneak)
            {
                LogRefusedAction(action, "sneak starts only through StartSneak");
                ApplyClientHeading(message);
                return false;
            }

            // A position update carries no transition, so it never goes through the state machine.
            bool accepted = action == MovementAction.Update || ApplyClientAction(action);
            NoteHeldKeys(action);
            ApplyClientHeading(message);
            return accepted;
        }

        /// <summary>The translation keys the client has started and not stopped, as it reported them.</summary>
        MovementFlags _heldKeys;

        /// <summary>
        /// The server ended the body's movement by itself (a root, the end of a follow, a reconnect). The client ran on until
        /// it was told and never says where it stopped, so its next message may be that much further on: once.
        /// </summary>
        bool _catchUpDue;

        /// <summary>
        /// The client ran a few steps and stopped before its moves were taken (<see cref="NoteMoveWhileLoading"/>): once, its next
        /// message may be that much further on.
        /// </summary>
        bool _ranWhileLoading;

        /// <summary>The message in hand is that catch-up: the ticks saw the run it finishes.</summary>
        bool _creditedMove;

        /// <summary>A tick saw the body moving since the client's last accepted position, and for how long.</summary>
        bool _ranSinceReport;
        double _movingTickSeconds;

        /// <summary>Time the body still owes for moves no tick saw (<see cref="NoteUnseenMove"/>).</summary>
        double _unseenMoveSeconds;

        /// <summary>Travel the ticks may miss without it counting: the timing of a message against the ticks.</summary>
        const double UnseenMoveSlackSeconds = 0.25;

        /// <summary>How far an idle client's report may be from where it last was: rounding. Real idle clients report 0.</summary>
        const double IdleDriftMeters = 0.5;

        /// <summary>
        /// EXPLOIT guard: a client that is not moving cannot be somewhere else. Only a movement key or a follow moves a
        /// client's body, and it reports the key; a modified one sent bare position updates instead, which walked it along
        /// while everything here saw it standing still, so it could cast and shoot on the move. While nothing moves the
        /// body, the reported XZ is ignored: the message keeps the last accepted spot, and a client that claims to be elsewhere
        /// is put back, height included: the height it reports belongs to that other place. On the spot its height still
        /// counts (a standing jump, a drop), and so do its action and heading.
        /// </summary>
        void HoldIdlePosition(CharDCMoveMessage message)
        {
            if (_character is not Player player || IsMoving || _followTarget != null)
                return;

            double x = _hasMoveBase ? _moveBaseX : _character.Position.x;
            double z = _hasMoveBase ? _moveBaseZ : _character.Position.z;
            double dx = message.Position.X - x;
            double dz = message.Position.Z - z;
            double drift = Math.Sqrt((dx * dx) + (dz * dz));
            if (drift > IdleDriftMeters)
            {
                // Its key is still down and only the server lost it (a stop of the opposite strafe ends both here): the body
                // runs again, with all that running does to a cast.
                if (RestartHeldKeys())
                    return;
                if (_catchUpDue)
                {
                    _catchUpDue = false;
                    _creditedMove = true;
                    return;
                }

                // Judged like any other way it ran: against the time it had, and weapons and casts pay for what no tick saw.
                if (_ranWhileLoading)
                {
                    _ranWhileLoading = false;
                    return;
                }

                DateTime now = DateTime.UtcNow;
                _refusedMoves++;
                if ((now - _lastJumpCorrectionUtc).TotalSeconds >= RootCorrectionSeconds)
                {
                    LastMoveCheck = new ClientMoveCheck((float)drift, (float)IdleDriftMeters, MoveCheckTopSpeed(),
                        _lastAcceptedMoveUtc == default ? 0f : (float)Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds));
                    JumpCorrectionDue = true;
                    CorrectionRefusal = ClientMoveRefusal.Idle;
                    _lastJumpCorrectionUtc = now;
                    player.Logger.Warn(string.Format(CultureInfo.InvariantCulture,
                        "Ignored CharDCMove position while standing character={0} action={1} from=({2:F1},{3:F1}) to=({4:F1},{5:F1}) distance={6:F1}m refused={7}",
                        player.Identity.Instance, (MovementAction)message.MoveType, x, z, message.Position.X, message.Position.Z, drift, _refusedMoves));
                }
            }

            MsgVector3 held = message.Position;
            held.X = (float)x;
            held.Z = (float)z;
            if (drift > IdleDriftMeters)
                held.Y = _character.Position.yf;
            message.Position = held;
        }

        /// <summary>How long after a server placement a message sent before it may still arrive.</summary>
        const double PlacementLagSeconds = 3.0;

        /// <summary>
        /// How long after a placement such a message is simply late: the teleport is still on its way to the client, which
        /// lands by itself. A second teleport would reach it after it ran on and pull it back to the landing.
        /// </summary>
        const double PlacementInFlightSeconds = 1.0;

        /// <summary>A placement that changes height by less than this cannot leave the client under a floor.</summary>
        const float PlacementHeightMeters = 1f;

        // A server placement within the playfield (a teleporter, a lift) the client has not reported from yet: where it
        // took the body from and to, and when.
        bool _placementPending;
        Vector3 _placedFrom = new();
        // Where the latest of several placements took it from; the same as _placedFrom after one.
        Vector3 _placedFromLast = new();
        Vector3 _placedAt = new();
        DateTime _placedUtc;

        /// <summary>The playfield the client's last accepted position was in.</summary>
        Playfield? _reportedPlayfield;

        /// <summary>
        /// The body goes on where it stands in another phase of the playfield: what the client reports from here on is
        /// judged there as it was in <paramref name="from"/>, with the travel budget it has left.
        /// </summary>
        internal void CarryTo(Playfield from, Playfield to)
        {
            if (ReferenceEquals(_reportedPlayfield, from))
                _reportedPlayfield = to;
            if (ReferenceEquals(_floorPlayfield, from))
                _floorPlayfield = to;
            if (ReferenceEquals(_roomPlayfield, from))
                _roomPlayfield = to;
            _chaseFeetPlayfield = null;
            _chaseFeetFor = null;
        }

        /// <summary>Called before the body is put at <paramref name="landing"/>.</summary>
        void NotePlacement(Vector3 landing)
        {
            // Nothing the client sent from another playfield is taken in this one.
            if (!IsPlayer || _character.Playfield is not { } playfield || !ReferenceEquals(playfield, _reportedPlayfield))
            {
                _placementPending = false;
                return;
            }

            DateTime now = DateTime.UtcNow;
            // Placed again before the client reported from the last landing: it may still report from before both.
            if (!_placementPending || (now - _placedUtc).TotalSeconds > PlacementLagSeconds)
                _placedFrom = _character.Position;
            _placedFromLast = _character.Position;
            _placedAt = landing;
            _placedUtc = now;
            _placementPending = true;
        }

        /// <summary>
        /// A message the client sent before it heard of a placement still names the old place. Its position is replaced by
        /// the landing, where the client is about to stand; its action and heading count. Taken at its word, the old height
        /// put the player under the floor of a higher landing. A client still reporting the old place after
        /// <see cref="PlacementInFlightSeconds"/> is put back. The first message from the landing ends the watch, as does
        /// <see cref="PlacementLagSeconds"/>. It only ever refuses a position, never allows one.
        /// </summary>
        void HoldPlacement(CharDCMoveMessage message)
        {
            if (!_placementPending)
                return;

            DateTime now = DateTime.UtcNow;
            var reported = new Vector3(message.Position.X, message.Position.Y, message.Position.Z);
            if ((now - _placedUtc).TotalSeconds > PlacementLagSeconds || !IsFromBeforePlacement(reported))
            {
                _placementPending = false;
                return;
            }

            Vector3 held = _placedAt;
            message.Position = new MsgVector3(held.xf, held.yf, held.zf);
            if ((now - _placedUtc).TotalSeconds <= PlacementInFlightSeconds)
                return;

            _refusedMoves++;
            if ((now - _lastJumpCorrectionUtc).TotalSeconds < RootCorrectionSeconds)
                return;

            LastMoveCheck = new ClientMoveCheck((float)Math.Sqrt(DistanceSquared(reported, held)), 0f, MoveCheckTopSpeed(),
                (float)Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds));
            JumpCorrectionDue = true;
            CorrectionRefusal = ClientMoveRefusal.Idle;
            _lastJumpCorrectionUtc = now;
            if (_character is Player player)
                player.Logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "Held CharDCMove from before a teleport character={0} action={1} at=({2:F1},{3:F1},{4:F1}) reported=({5:F1},{6:F1},{7:F1})",
                    player.Identity.Instance, (MovementAction)message.MoveType, held.x, held.y, held.z,
                    reported.x, reported.y, reported.z));
        }

        /// <summary>
        /// True when a placement at <paramref name="landing"/> is one whose late messages <see cref="HoldPlacement"/> refuses,
        /// so an honest client's cannot put the body back on the pad it came from.
        /// </summary>
        internal bool HoldsLateMovesFor(Vector3 landing)
            => IsPlayer && _character.Playfield is { } playfield && ReferenceEquals(playfield, _reportedPlayfield)
               && ChangesHeight(_character.Position, landing);

        static bool ChangesHeight(Vector3 from, Vector3 to) => Math.Abs(from.y - to.y) > PlacementHeightMeters;

        bool IsFromBeforePlacement(Vector3 reported)
            => IsNearerTo(_placedFrom, reported) || IsNearerTo(_placedFromLast, reported)
               || (IsBeyondReachOfLanding(reported)
                   && Math.Min(DistanceSquared(reported, _placedFrom), DistanceSquared(reported, _placedFromLast))
                       < DistanceSquared(reported, _placedAt));

        /// <summary>
        /// Further from the landing than the body can have run since: where the landing is no higher or lower, that tells a
        /// message from before the placement from one of a player who ran back.
        /// </summary>
        bool IsBeyondReachOfLanding(Vector3 reported)
        {
            double dx = reported.x - _placedAt.x;
            double dz = reported.z - _placedAt.z;
            double reach = (Math.Max(MoveCheckTopSpeed(), _moveBudgetSpeed) * MovementConfig.ClientMoveSpeedTolerance
                * Math.Max(0.0, (DateTime.UtcNow - _placedUtc).TotalSeconds)) + MovementConfig.ClientMoveJitterMeters;
            return (dx * dx) + (dz * dz) > reach * reach;
        }

        /// <summary>Nearer to where a placement took the body from than to where it put it, in height as well.</summary>
        bool IsNearerTo(Vector3 from, Vector3 reported)
            => ChangesHeight(from, _placedAt)
               && Math.Abs(reported.y - from.y) < Math.Abs(reported.y - _placedAt.y)
               && DistanceSquared(reported, from) < DistanceSquared(reported, _placedAt);

        static double DistanceSquared(Vector3 a, Vector3 b)
        {
            double dx = a.x - b.x;
            double dy = a.y - b.y;
            double dz = a.z - b.z;
            return (dx * dx) + (dy * dy) + (dz * dz);
        }

        bool RestartHeldKeys()
        {
            if ((_heldKeys & MovementFlags.Forward) != 0)
                ApplyAction(MovementAction.ForwardStart);
            if ((_heldKeys & MovementFlags.Backward) != 0)
                ApplyAction(MovementAction.BackwardStart);
            if ((_heldKeys & MovementFlags.StrafeLeft) != 0)
                ApplyAction(MovementAction.StrafeLeftStart);
            if ((_heldKeys & MovementFlags.StrafeRight) != 0)
                ApplyAction(MovementAction.StrafeRightStart);
            return IsMoving;
        }

        /// <summary>
        /// A move of a client that has not said yet that it is in play. Where it says it is counts for nothing, but a key it
        /// presses now stays down, and it will not say so again: dropped without a word, that key made the player a standing
        /// one here, which was pulled back to its landing as soon as it reported from further on.
        /// </summary>
        internal void NoteMoveWhileLoading(MovementAction action)
        {
            _loading = true;
            MovementFlags before = _heldKeys;
            NoteHeldKeys(action);
            _ranWhileLoading |= before != MovementFlags.None && _heldKeys == MovementFlags.None;
            // Once a load: a modified client could press and let go of a key all the while.
            if (!_loggedLoadingKey && _heldKeys != MovementFlags.None && _character is Player player)
            {
                _loggedLoadingKey = true;
                player.Logger.Info("Movement key held while loading character="
                    + _character.Identity.Instance.ToString(CultureInfo.InvariantCulture) + " action=" + action);
            }
        }

        /// <summary>Moves were noted while the client loaded, and the time it loaded is not settled yet.</summary>
        bool _loading;

        bool _loggedLoadingKey;

        /// <summary>
        /// The client is in play and its moves are taken from here on. EXPLOIT guard: the time it loaded is worth what
        /// standing is, not time to run.
        /// </summary>
        internal void EndLoading(DateTime now)
        {
            if (!_loading)
                return;
            _loading = false;
            _loggedLoadingKey = false;
            float rate = AccrueMoveBudget(now);
            _moveBudget = Math.Min(_moveBudget, rate * MovementConfig.ClientMoveIdleSeconds);
        }

        void NoteHeldKeys(MovementAction action)
        {
            _heldKeys = action switch
            {
                MovementAction.ForwardStart => (_heldKeys | MovementFlags.Forward) & ~MovementFlags.Backward,
                MovementAction.BackwardStart => (_heldKeys | MovementFlags.Backward) & ~MovementFlags.Forward,
                MovementAction.StrafeLeftStart => (_heldKeys | MovementFlags.StrafeLeft) & ~MovementFlags.StrafeRight,
                MovementAction.StrafeRightStart => (_heldKeys | MovementFlags.StrafeRight) & ~MovementFlags.StrafeLeft,
                MovementAction.ForwardStop => _heldKeys & ~MovementFlags.Forward,
                MovementAction.BackwardStop => _heldKeys & ~MovementFlags.Backward,
                MovementAction.StrafeLeftStop => _heldKeys & ~MovementFlags.StrafeLeft,
                MovementAction.StrafeRightStop => _heldKeys & ~MovementFlags.StrafeRight,
                MovementAction.FullStop => MovementFlags.None,
                _ => _heldKeys
            };
        }

        /// <summary>
        /// The server stopped the body: see <see cref="_catchUpDue"/>. <paramref name="ran"/>: it really was running; a body
        /// that was not has nothing to catch up. The last report may be 5 s old, so the client's next one is measured from
        /// where the body stopped.
        /// </summary>
        void NoteServerStop(bool ran)
        {
            _heldKeys = MovementFlags.None;
            _ranWhileLoading = false;
            if (!ran || !IsPlayer)
                return;
            AccrueMoveBudget(DateTime.UtcNow);
            RebaseMove(_character.Position, charge: true);
            _ranSinceReport = false;
            _movingTickSeconds = 0.0;
            _catchUpDue = true;
        }

        /// <summary>
        /// EXPLOIT guard: a start and a stop sent together (or a follow begun and ended) move the body between two ticks, so
        /// no tick saw it move and it cast and shot all the way. The travel the ticks did not see is made up here: it breaks
        /// a cast as running does, and weapons wait as long as the way would have taken. An honest runner's ticks saw the run.
        /// </summary>
        void NoteUnseenMove(double distance, double fastest, double elapsed)
        {
            double seen = _movingTickSeconds;
            _movingTickSeconds = 0.0;
            _ranSinceReport = false;
            if (_creditedMove || distance <= IdleDriftMeters || fastest <= 0.0)
                return;
            double unseen = (distance / fastest) - seen;
            if (unseen <= UnseenMoveSlackSeconds)
                return;

            _unseenMoveSeconds = Math.Min(MovementConfig.ClientMoveBurstSeconds, _unseenMoveSeconds + unseen);
            bool walked = State == MovementState.Walk
                && distance <= (MoveCheckTopSpeed() * elapsed) + MovementConfig.ClientMoveJitterMeters;
            if (!walked)
                _character.InterruptTimedActions(TimedActionInterrupt.Movement);
        }

        /// <summary>
        /// True only while the client's own move is going through <see cref="ActPlayer"/>, which takes it at once, so a
        /// LeaveSneak a client move triggers on the server (BreakSneak) does not count as the client's own switch.
        /// </summary>
        bool _clientSwitching;

        bool ApplyClientAction(MovementAction action)
        {
            _clientSwitching = true;
            try
            {
                return ApplyAction(action);
            }
            finally
            {
                _clientSwitching = false;
            }
        }

        /// <summary>A rooted client that reported a position this far off gets pulled back.</summary>
        const float RootDriftMeters = 0.25f;

        /// <summary>Seconds between pull-backs, so a client pressing forward is not flooded.</summary>
        const double RootCorrectionSeconds = 0.5;

        DateTime _lastRootCorrectionUtc;

        /// <summary>True when the last rooted move drifted and the client needs the server position again.</summary>
        public bool RootCorrectionDue { get; private set; }

        /// <summary>
        /// True when the last move was refused as farther than the character could have travelled
        /// (<see cref="IsPlausibleClientMove"/>) and the client is due a pull-back.
        /// </summary>
        public bool JumpCorrectionDue { get; private set; }

        /// <summary>With <see cref="JumpCorrectionDue"/>: why the move was refused.</summary>
        public ClientMoveRefusal CorrectionRefusal { get; private set; }

        // Client height check (IsPlausibleClientHeight): the floor height the character last stood at, and when its
        // current airtime was first reported (default while standing).
        bool _hasSupport;
        float _supportY;
        DateTime _airborneSinceUtc;

        /// <summary>
        /// True when the last move was refused as outside the playfield. That client is not pulled back, but the refusal is
        /// reported to modules, at most once per <see cref="RootCorrectionSeconds"/>.
        /// </summary>
        public bool BoundsRefusalDue { get; private set; }

        /// <summary>The last client move judged: what the correction event reports.</summary>
        public ClientMoveCheck LastMoveCheck { get; private set; }

        DateTime _lastAcceptedMoveUtc;
        DateTime _lastJumpCorrectionUtc;
        DateTime _lastBoundsRefusalUtc;

        // Client move budget (IsPlausibleClientMove): metres of travel earned and not yet spent, measured from the last
        // accepted client position, not from the server's dead-reckoned one.
        bool _hasMoveBase;
        double _moveBaseX;
        double _moveBaseZ;
        double _moveBudget;
        DateTime _moveBudgetUtc;
        float _moveBudgetSpeed;
        int _refusedMoves;

        /// <summary>Moves refused since this was last taken, then zero. A correction event reports it.</summary>
        public int TakeRefusedMoves()
        {
            int refused = _refusedMoves;
            _refusedMoves = 0;
            return refused;
        }

        /// <summary>
        /// EXPLOIT guard against speed hacks and hops. Travel is a budget: it is earned at the vehicle's top speed (times
        /// <see cref="MovementConfig.ClientMoveSpeedTolerance"/>) for the real time that passes, banked up to
        /// <see cref="MovementConfig.ClientMoveBurstSeconds"/> while the body moves and
        /// <see cref="MovementConfig.ClientMoveIdleSeconds"/> while it stands, and every accepted move spends its XZ
        /// distance from the last accepted client position. A move the budget cannot pay for is refused and the client
        /// pulled back (<see cref="JumpCorrectionDue"/>). Packet rate earns nothing, so a client with a sped-up clock
        /// cannot outrun its top speed for more than one banked stretch. A server placement (<see cref="Warp"/>) restarts
        /// the measure. A GM is judged like anyone.
        /// </summary>
        bool IsPlausibleClientMove(Player player, float x, float z, DateTime now)
        {
            float rate = AccrueMoveBudget(now);
            if (!_hasMoveBase)
            {
                _hasMoveBase = true;
                _moveBaseX = _character.Position.x;
                _moveBaseZ = _character.Position.z;
            }

            double dx = x - _moveBaseX;
            double dz = z - _moveBaseZ;
            double distance = Math.Sqrt((dx * dx) + (dz * dz));
            double allowed = Math.Max(0.0, _moveBudget + MovementConfig.ClientMoveJitterMeters);
            double sinceAccepted = _lastAcceptedMoveUtc == default ? 0.0 : Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds);
            LastMoveCheck = new ClientMoveCheck((float)distance, (float)allowed, MoveCheckTopSpeed(), (float)sinceAccepted);

            if (distance <= allowed)
            {
                SpendMoveBudget(distance);
                return true;
            }

            _refusedMoves++;
            if ((now - _lastJumpCorrectionUtc).TotalSeconds >= RootCorrectionSeconds)
            {
                JumpCorrectionDue = true;
                CorrectionRefusal = distance > (rate * MovementConfig.ClientMoveBurstSeconds) + MovementConfig.ClientMoveJitterMeters
                    ? ClientMoveRefusal.Hop
                    : ClientMoveRefusal.Speed;
                _lastJumpCorrectionUtc = now;
                player.Logger.Warn(string.Format(
                    CultureInfo.InvariantCulture,
                    "Rejected CharDCMove {0} character={1} from=({2:F1},{3:F1}) to=({4:F1},{5:F1}) distance={6:F1}m allowed={7:F1}m maxVel={8:F2} since={9:F2}s refused={10}",
                    CorrectionRefusal == ClientMoveRefusal.Hop ? "hop" : "speed", player.Identity.Instance, _moveBaseX, _moveBaseZ,
                    x, z, distance, allowed, MoveCheckTopSpeed(), sinceAccepted, _refusedMoves));
                // The pull-back puts the client where the server holds the body: measure from there, charging the way
                // there, so a dead-reckoned lead is not earned twice and an unannounced server placement cannot wedge it.
                RebaseMove(_character.Position, charge: true);
            }

            return false;
        }

        /// <summary>
        /// The top speed client moves are judged against: the vehicle's, or while the server holds flight authority the
        /// rules' Fly speed if that is faster. The client enters Fly by itself whenever a CanFly spell runs (a recast, a
        /// second flight item, arriving where flying is allowed) and tells the server nothing, while the server switches
        /// only on gaining authority; a flyer the server holds landed would otherwise be judged 2 m/s slow and pulled
        /// back. It grants nothing a flyer could not do by flying.
        /// </summary>
        float MoveCheckTopSpeed()
        {
            float speed = Math.Max(0f, _sim.MaxVel);
            if (IsPlayer && _flightTopSpeed > speed && _move.State != (int)MovementState.Fly && HasFlightAuthority())
                speed = _flightTopSpeed;
            return speed;
        }

        /// <summary>Credits the time since the last check; returns the earning rate (m/s) used.</summary>
        float AccrueMoveBudget(DateTime now)
        {
            float speed = MoveCheckTopSpeed();
            if (_moveBudgetUtc == default)
            {
                ResetMoveBudget(_character.Position, now);
                return speed * MovementConfig.ClientMoveSpeedTolerance;
            }

            double elapsed = Math.Clamp((now - _moveBudgetUtc).TotalSeconds, 0.0, MovementConfig.ClientMoveBurstSeconds);
            // A speed drop since the last check (a run buff ending, walking) credits the stretch at the faster of the two.
            float rate = Math.Max(speed, _moveBudgetSpeed) * MovementConfig.ClientMoveSpeedTolerance;
            _moveBudgetUtc = now;
            _moveBudgetSpeed = speed;

            // The state left by the last move is the state of the whole stretch since it.
            bool moving = (CurrentFlags & TranslationFlags) != 0
                || HasPath
                || _followTarget != null
                || _sim.Airborne
                || _sim.Speed > MovementConfig.SpeedStopEpsilon;
            double ceiling = rate * (moving ? MovementConfig.ClientMoveBurstSeconds : MovementConfig.ClientMoveIdleSeconds);
            if (_moveBudget < ceiling)
                _moveBudget = Math.Min(ceiling, _moveBudget + (rate * elapsed));
            return rate;
        }

        /// <summary>
        /// EXPLOIT guard against sky-walking and air-walking. A reported position on a floor the server knows (within the
        /// floor snap) is always fine and is where the next airtime starts. Off the floor it may be no higher than the jump
        /// height plus <see cref="MovementConfig.ClientHeightBufferMeters"/> above the floor under it, or above where the
        /// character last stood; after <see cref="MovementConfig.ClientAirborneGraceSeconds"/> of airtime that second
        /// allowance shrinks at <see cref="MovementConfig.ClientAirborneCeilingDecay"/>. Not judged: a flyer or a
        /// character that may fly (flight authority), a swimmer (the server's body enters Swim from the playfield's water
        /// as the client's does, <see cref="ApplyLiquidChanges"/>), and a position with no collision under it at all (missing geometry, as
        /// <see cref="HoldOverVoid"/>). A refused move is pulled back like a speed refusal.
        /// </summary>
        bool IsPlausibleClientHeight(Player player, Playfield? playfield, float x, float y, float z, DateTime now)
        {
            if (playfield == null)
                return true;

            var feet = new Vector3(x, y, z);
            if (playfield.TrySnapFeetToFloor(feet, out Vector3 floor))
            {
                NoteSupport(Math.Max(y, (float)floor.y));
                return true;
            }

            if (_move.State == (int)MovementState.Fly
                || _move.State == (int)MovementState.Swim
                || HasFlightAuthority())
            {
                NoteSupport(y);
                return true;
            }

            PlayfieldWorldSimulation? world = playfield.WorldAccess.Instance;
            if (world == null
                || !world.TryRaycastDown(new Vector3(x, y + MovementConfig.GroundProbeLift, z), MovementConfig.VoidProbeDepth,
                    out Vector3 below))
                return true;

            float jump = CharMovementRules.JumpHeight(
                _character.Stats.GetOrZero(CharacterStat.Strength),
                _character.Stats.GetOrZero(CharacterStat.Agility),
                _character.Stats.GetOrZero(CharacterStat.GmLevel));
            double reach = jump + MovementConfig.ClientHeightBufferMeters;
            double ceiling = below.y + reach;
            if (_hasSupport)
            {
                if (_airborneSinceUtc == default)
                    _airborneSinceUtc = now;
                double airtime = Math.Max(0.0, (now - _airborneSinceUtc).TotalSeconds);
                double fromTakeoff = _supportY + reach
                    - (MovementConfig.ClientAirborneCeilingDecay * Math.Max(0.0, airtime - MovementConfig.ClientAirborneGraceSeconds));
                ceiling = Math.Max(ceiling, fromTakeoff);
            }

            if (y <= ceiling)
                return true;

            _refusedMoves++;
            if ((now - _lastJumpCorrectionUtc).TotalSeconds >= RootCorrectionSeconds)
            {
                double sinceAccepted = _lastAcceptedMoveUtc == default ? 0.0 : Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds);
                LastMoveCheck = new ClientMoveCheck((float)(y - below.y), (float)(ceiling - below.y), MoveCheckTopSpeed(),
                    (float)sinceAccepted);
                JumpCorrectionDue = true;
                CorrectionRefusal = ClientMoveRefusal.Height;
                _lastJumpCorrectionUtc = now;
                player.Logger.Warn(string.Format(
                    CultureInfo.InvariantCulture,
                    "Rejected CharDCMove height character={0} pos=({1:F1},{2:F1},{3:F1}) floorBelow={4:F1} ceiling={5:F1} takeoff={6} airtime={7:F2}s jump={8:F2}m refused={9}",
                    player.Identity.Instance, x, y, z, below.y, ceiling,
                    _hasSupport ? _supportY.ToString("F1", CultureInfo.InvariantCulture) : "none",
                    _airborneSinceUtc == default ? 0.0 : (now - _airborneSinceUtc).TotalSeconds, jump, _refusedMoves));
                RebaseMove(_character.Position, charge: true);
            }

            return false;
        }

        // The floor of a stacked dungeon (AcgDungeonPlayfield.FloorBands) the server last held this character on, and the
        // playfield it holds for; null playfield: none known. A server placement (Warp) forgets it.
        Playfield? _floorPlayfield;
        int _floor;

        /// <summary>
        /// The floor the server has this character on in <paramref name="playfield"/>'s stacked floors: the storey its
        /// position's height lies in, or, should it stand outside every storey, the last one it stood in there.
        /// </summary>
        bool TryGetServerFloor(Playfield playfield, DungeonFloorBands bands, out int floor)
        {
            if (bands.TryGetFloor(_character.Position.yf, out floor))
            {
                _floorPlayfield = playfield;
                _floor = floor;
                return true;
            }

            floor = _floor;
            return ReferenceEquals(_floorPlayfield, playfield);
        }

        /// <summary>
        /// The floor a reported height <paramref name="y"/> would put this character on is the one the server has it on,
        /// or nothing is known to say otherwise (no stacked floors, no floor known yet).
        /// </summary>
        bool StaysOnServerFloor(Playfield? playfield, float y)
        {
            if (playfield is not AcgDungeonPlayfield { FloorBands: { } bands })
                return true;

            return !TryGetServerFloor(playfield, bands, out int floor) || bands.Holds(floor, y);
        }

        /// <summary>
        /// EXPLOIT guard against crossing floors (bug #865). A stacked dungeon's floors are joined only by lifts, which move
        /// their rider on the server (<see cref="Warp"/>); no move the client makes takes it to another floor. A reported
        /// position on another floor, or between floors, is refused and the client pulled back, whatever the travel budget
        /// and the floor under it would allow: those measure only the horizontal distance and the floor at the new height,
        /// and the floors of a lift stand straight above each other. A position from before a ride, arriving after the
        /// server moved the rider, is refused the same way.
        /// </summary>
        bool IsOnServerFloor(Player player, Playfield? playfield, float x, float y, float z, DateTime now)
        {
            if (StaysOnServerFloor(playfield, y))
                return true;

            _refusedMoves++;
            if ((now - _lastJumpCorrectionUtc).TotalSeconds >= RootCorrectionSeconds)
            {
                double sinceAccepted = _lastAcceptedMoveUtc == default ? 0.0 : Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds);
                LastMoveCheck = new ClientMoveCheck(MathF.Abs(y - _character.Position.yf), 0f, MoveCheckTopSpeed(), (float)sinceAccepted);
                JumpCorrectionDue = true;
                CorrectionRefusal = ClientMoveRefusal.Floor;
                _lastJumpCorrectionUtc = now;
                player.Logger.Warn(string.Format(
                    CultureInfo.InvariantCulture,
                    "Rejected CharDCMove floor character={0} pos=({1:F1},{2:F1},{3:F1}) server=({4:F1},{5:F1},{6:F1}) refused={7}",
                    player.Identity.Instance, x, y, z, _character.Position.x, _character.Position.y, _character.Position.z,
                    _refusedMoves));
                RebaseMove(_character.Position, charge: true);
            }

            return false;
        }

        // The dungeon room the server last held this character in (each it may be in, where rooms overlap and it is not
        // known which), and the playfield it holds for; null playfield: none known. A server placement (Warp) forgets it.
        Playfield? _roomPlayfield;
        readonly List<int> _rooms = new(4);
        readonly List<int> _roomsAt = new(4);

        /// <summary>
        /// How <paramref name="position"/> is joined to the room the server last had this character in. Where two rooms' boxes
        /// overlap (a doorway, a shared wall) either one will do. <paramref name="note"/>: the character stands there, so the
        /// room it could have walked to becomes the known one. Open outside generated dungeons.
        /// </summary>
        DoorOcclusion.RoomPassage JudgeRoom(Playfield? playfield, Vector3 position, bool note)
        {
            if (playfield == null || !IsPlayer
                || playfield.WorldAccess.Instance?.Doors is not { HasRoomDoors: true } doors
                || playfield.GetService<PlayfieldLocality>() is not { } locality)
                return DoorOcclusion.RoomPassage.Open;

            locality.CollectRoomsAt(position, _roomsAt);
            if (_roomsAt.Count == 0)
                return DoorOcclusion.RoomPassage.Open;

            if (!ReferenceEquals(_roomPlayfield, playfield))
            {
                if (note)
                {
                    _roomPlayfield = playfield;
                    _rooms.Clear();
                    _rooms.AddRange(_roomsAt);
                }

                return DoorOcclusion.RoomPassage.Open;
            }

            if (_rooms.Exists(_roomsAt.Contains))
            {
                if (note)
                    _rooms.RemoveAll(room => !_roomsAt.Contains(room));
                return DoorOcclusion.RoomPassage.Open;
            }

            var worst = DoorOcclusion.RoomPassage.None;
            foreach (int from in _rooms)
            foreach (int room in _roomsAt)
            {
                DoorOcclusion.RoomPassage passage = doors.PassageBetween(from, room, locality.DungeonRoomLinks);
                // Rooms no doorway joins are only known to be apart when they are on different floors.
                if (passage == DoorOcclusion.RoomPassage.Open
                    || (passage == DoorOcclusion.RoomPassage.None && !OnDifferentFloors(playfield, from, room)))
                {
                    if (note)
                    {
                        _rooms.Clear();
                        _rooms.Add(room);
                    }

                    return DoorOcclusion.RoomPassage.Open;
                }

                if (passage == DoorOcclusion.RoomPassage.Locked)
                    worst = passage;
            }

            return worst;
        }

        static bool OnDifferentFloors(Playfield playfield, int roomA, int roomB)
            => playfield is AcgDungeonPlayfield { Layout.Generator.Rooms: { } rooms }
               && roomA >= 0 && roomB >= 0 && roomA < rooms.Count && roomB < rooms.Count
               && rooms[roomA].Floor != rooms[roomB].Floor;

        /// <summary>
        /// EXPLOIT guard against stepping into a locked room, or onto another floor of a dungeon whose floors lie side by
        /// side. The travel budget only measures distance, so a modified client could report itself past a locked door, or
        /// through the wall beside it, and loot the room. In a generated dungeon the rooms decide, not the straight line
        /// from the last report: a client reports only about every 5 s, and an honest one may have walked around. Elsewhere
        /// a line through a locked door is refused only when the navmesh has no way around it either.
        /// </summary>
        bool IsInOpenRoom(Player player, Playfield? playfield, float x, float y, float z, DateTime now)
        {
            if (playfield == null
                || playfield.WorldAccess.Instance?.Doors is not { Count: > 0 } doors)
                return true;

            var target = new Vector3(x, y, z);
            JudgeRoom(playfield, _character.Position, note: true);
            DoorOcclusion.RoomPassage passage = JudgeRoom(playfield, target, note: false);
            bool canCorrect = (now - _lastJumpCorrectionUtc).TotalSeconds >= RootCorrectionSeconds;
            if (passage == DoorOcclusion.RoomPassage.Open)
            {
                var from = new System.Numerics.Vector3(_character.Position.xf, _character.Position.yf, _character.Position.zf);
                var to = new System.Numerics.Vector3(x, y, z);
                if (!doors.BlocksStep(from, to, forgiveJustLocked: true))
                    return true;
                // One route query per pull-back interval, so a client cannot buy path searches with refused moves.
                if (canCorrect && !IsWayBlocked(playfield, doors, from, to))
                    return true;
            }

            _refusedMoves++;
            if (canCorrect)
            {
                double dx = x - _character.Position.x;
                double dz = z - _character.Position.z;
                double sinceAccepted = _lastAcceptedMoveUtc == default ? 0.0 : Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds);
                LastMoveCheck = new ClientMoveCheck((float)Math.Sqrt((dx * dx) + (dz * dz)), 0f, MoveCheckTopSpeed(), (float)sinceAccepted);
                JumpCorrectionDue = true;
                CorrectionRefusal = passage == DoorOcclusion.RoomPassage.None ? ClientMoveRefusal.Floor : ClientMoveRefusal.LockedDoor;
                _lastJumpCorrectionUtc = now;
                player.Logger.Warn(string.Format(
                    CultureInfo.InvariantCulture,
                    "Rejected CharDCMove {0} character={1} pos=({2:F1},{3:F1},{4:F1}) server=({5:F1},{6:F1},{7:F1}) refused={8}",
                    passage == DoorOcclusion.RoomPassage.None ? "floor" : "locked door", player.Identity.Instance, x, y, z,
                    _character.Position.x, _character.Position.y, _character.Position.z, _refusedMoves));
                RebaseMove(_character.Position, charge: true);
            }

            return false;
        }

        /// <summary>
        /// The playfield's navmesh, which no locked door lets through, has no complete way there: a way that ends just in front
        /// of the door is none. Not blocked when the playfield has no navmesh to ask.
        /// </summary>
        static bool IsWayBlocked(Playfield playfield, DoorOcclusion doors, System.Numerics.Vector3 from, System.Numerics.Vector3 to)
        {
            if (playfield.Pathfinder is not { } finder)
                return false;
            var route = new List<System.Numerics.Vector3>(32);
            return !finder.TryFindPath(from, to, route) || route.Count == 0
                || System.Numerics.Vector3.DistanceSquared(route[^1], to) > WayAroundEndMeters * WayAroundEndMeters
                || doors.BlocksStep(route[^1], to, forgiveJustLocked: true);
        }

        /// <summary>A way around that ends this near the reported position reaches it (its height is the navmesh's).</summary>
        const float WayAroundEndMeters = 2f;

        void NoteSupport(float y)
        {
            _hasSupport = true;
            _supportY = y;
            _airborneSinceUtc = default;
        }

        void SpendMoveBudget(double distance) =>
            _moveBudget = Math.Max(-MovementConfig.ClientMoveJitterMeters, _moveBudget - distance);

        void RebaseMove(Vector3 position, bool charge)
        {
            if (charge && _hasMoveBase)
            {
                double dx = position.x - _moveBaseX;
                double dz = position.z - _moveBaseZ;
                SpendMoveBudget(Math.Sqrt((dx * dx) + (dz * dz)));
            }

            _hasMoveBase = true;
            _moveBaseX = position.x;
            _moveBaseZ = position.z;
        }

        /// <summary>The travel budget left where the body now stands, the way there from the last report paid.</summary>
        double SettleMoveBudget(DateTime now)
        {
            AccrueMoveBudget(now);
            RebaseMove(_character.Position, charge: true);
            return _moveBudget;
        }

        /// <summary>A server placement: measured from here and now, with a standing body's budget.</summary>
        void ResetMoveBudget(Vector3 position, DateTime now)
        {
            _lastAcceptedMoveUtc = now;
            _moveBudgetUtc = now;
            _moveBudgetSpeed = MoveCheckTopSpeed();
            _moveBudget = _moveBudgetSpeed * MovementConfig.ClientMoveSpeedTolerance * MovementConfig.ClientMoveIdleSeconds;
            RebaseMove(position, charge: false);
        }

        /// <summary>
        /// Rooted: heading and turns still apply, but the position stays the server's and every
        /// translation start becomes its stop. The rewritten message is what observers see.
        /// </summary>
        bool ConsumeRooted(CharDCMoveMessage message)
        {
            RootCorrectionDue = false;
            Vector3 held = _character.Position;
            {
                // A root or stun holds the body where it stands, not where it hangs: one landing mid-jump or mid-fall
                // leaves the held point in the air while the client keeps falling. Judging that drop as drift pulled the
                // client back up every pull-back interval for the whole stun. So drift is horizontal only, and the held
                // body comes down with the client (never up), no lower than the floor.
                double dx = message.Position.X - held.x;
                double dz = message.Position.Z - held.z;
                DateTime now = DateTime.UtcNow;
                // The client is held where the server holds the body, so its next free move is measured from there.
                AccrueMoveBudget(now);
                RebaseMove(held, charge: true);
                if ((dx * dx) + (dz * dz) > RootDriftMeters * RootDriftMeters
                    && (now - _lastRootCorrectionUtc).TotalSeconds >= RootCorrectionSeconds)
                {
                    RootCorrectionDue = true;
                    _lastRootCorrectionUtc = now;
                    LastMoveCheck = new ClientMoveCheck((float)Math.Sqrt((dx * dx) + (dz * dz)), RootDriftMeters,
                        Math.Max(0f, _sim.MaxVel),
                        _lastAcceptedMoveUtc == default ? 0f : (float)Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds));
                }

                float reportedY = message.Position.Y;
                if (reportedY < held.yf)
                {
                    Playfield? playfield = _character.Playfield;
                    float y = reportedY;
                    if (playfield != null
                        && playfield.TrySnapFeetToFloor(new Vector3(held.x, reportedY, held.z), out Vector3 floor)
                        && y < (float)floor.y)
                        y = (float)floor.y;
                    // Coming down never takes a held body through a floor of a stacked dungeon onto the one below.
                    if (y < held.yf && StaysOnServerFloor(playfield, y))
                    {
                        held = new Vector3(held.x, y, held.z);
                        _character.Position = held;
                        _sim.Position = new Vec3(held.xf, y, held.zf);
                    }
                }

                message.Position = new MsgVector3(held.xf, held.yf, held.zf);
            }

            MovementAction action = RootedAction((MovementAction)message.MoveType);
            // The key was pressed before the client heard of the root: it ran on until then.
            if ((byte)action != (byte)message.MoveType)
                _catchUpDue = true;
            message.MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action;

            ClearPath();
            _sim.Halt();
            ApplyAction(action);
            ApplyClientHeading(message);
            return true;
        }

        static MovementAction RootedAction(MovementAction action) => action switch
        {
            MovementAction.ForwardStart => MovementAction.ForwardStop,
            MovementAction.BackwardStart => MovementAction.BackwardStop,
            MovementAction.StrafeRightStart => MovementAction.StrafeRightStop,
            MovementAction.StrafeLeftStart => MovementAction.StrafeLeftStop,
            MovementAction.JumpStart => MovementAction.JumpStop,
            MovementAction.ElevateUpStart => MovementAction.ElevateUpStop,
            MovementAction.ElevateDownStart => MovementAction.ElevateDownStop,
            _ => action
        };

        bool TryAcceptClientPosition(CharDCMoveMessage message)
        {
            double fastest = Math.Max(MoveCheckTopSpeed(), _moveBudgetSpeed);
            // Playfield XZ is gated below; the distance since the last accepted move by IsPlausibleClientMove.
            float x = message.Position.X;
            float y = message.Position.Y;
            float z = message.Position.Z;

            Playfield? playfield = _character.Playfield;
            if (playfield != null)
            {
                PlayfieldLocality locality = playfield.GetRequiredService<PlayfieldLocality>();
                if (!locality.ContainsWorldPosition(x, z))
                {
                    if (_character is Player rejected)
                    {
                        rejected.Logger.Warn(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Rejected CharDCMove outside playfield bounds character={0} pos=({1:F3},{2:F3},{3:F3}) world=({4:F0}x{5:F0})",
                                _character.Identity.Instance,
                                x,
                                y,
                                z,
                                locality.WorldSizeX,
                                locality.WorldSizeZ));
                        DateTime refusedAt = DateTime.UtcNow;
                        if ((refusedAt - _lastBoundsRefusalUtc).TotalSeconds >= RootCorrectionSeconds)
                        {
                            BoundsRefusalDue = true;
                            _lastBoundsRefusalUtc = refusedAt;
                            double bx = x - _character.Position.x;
                            double bz = z - _character.Position.z;
                            LastMoveCheck = new ClientMoveCheck((float)Math.Sqrt((bx * bx) + (bz * bz)), 0f,
                                Math.Max(0f, _sim.MaxVel),
                                _lastAcceptedMoveUtc == default ? 0f : (float)Math.Max(0.0, (refusedAt - _lastAcceptedMoveUtc).TotalSeconds));
                        }
                    }

                    return false;
                }
            }

            DateTime now = DateTime.UtcNow;
            // Floor and height first: a refused one spends no travel.
            if (_character is Player mover
                && (!IsOnServerFloor(mover, playfield, x, y, z, now)
                    || !IsInOpenRoom(mover, playfield, x, y, z, now)
                    || !IsPlausibleClientHeight(mover, playfield, x, y, z, now)
                    || !IsPlausibleClientMove(mover, x, z, now)))
                return false;

            var requested = new Vector3(x, y, z);
            if (playfield != null
                && playfield.TrySnapFeetToFloor(requested, out Vector3 floor)
                && y < (float)floor.y)
            {
                y = (float)floor.y;
                MsgVector3 corrected = message.Position;
                corrected.Y = y;
                message.Position = corrected;
            }

            if (IsPlayer)
            {
                double mx = x - (_hasMoveBase ? _moveBaseX : _character.Position.x);
                double mz = z - (_hasMoveBase ? _moveBaseZ : _character.Position.z);
                NoteUnseenMove(Math.Sqrt((mx * mx) + (mz * mz)), fastest,
                    _lastAcceptedMoveUtc == default ? 0.0 : Math.Max(0.0, (now - _lastAcceptedMoveUtc).TotalSeconds));
            }

            _character.Position = new Vector3(x, y, z);
            _sim.Position = new Vec3(x, y, z);
            _lastAcceptedMoveUtc = now;
            _reportedPlayfield = playfield;
            _hasMoveBase = true;
            _moveBaseX = x;
            _moveBaseZ = z;
            JudgeRoom(playfield, _character.Position, note: true);
            return true;
        }

        /// <summary>
        /// Client heading through <c>SetRelRot</c>, which re-aims residual velocity along it. A heading that is not a
        /// unit rotation (zero, or scaled) is ignored: the forward made from it would scale that velocity.
        /// </summary>
        void ApplyClientHeading(CharDCMoveMessage message)
        {
            if (!IsUnitHeading(message))
                return;
            var heading = new Quaternion(
                message.Heading.X,
                message.Heading.Y,
                message.Heading.Z,
                message.Heading.W);
            _character.Rotation = heading;
            ApplyHeadingToSim(heading);
        }

        static bool IsFiniteMove(CharDCMoveMessage message)
        {
            LostEden.Protocol.GameData.Vector3 position = message.Position;
            LostEden.Protocol.GameData.Quaternion heading = message.Heading;
            return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z)
                && float.IsFinite(heading.X) && float.IsFinite(heading.Y) && float.IsFinite(heading.Z) && float.IsFinite(heading.W);
        }

        static bool IsUnitHeading(CharDCMoveMessage message)
        {
            LostEden.Protocol.GameData.Quaternion heading = message.Heading;
            float norm = (heading.X * heading.X) + (heading.Y * heading.Y) + (heading.Z * heading.Z) + (heading.W * heading.W);
            return float.IsFinite(norm) && norm > 0.81f && norm < 1.21f;
        }

        void ApplyHeadingToSim(Quaternion heading)
        {
            _syncedRotation = heading;
            Vec3 forward = ToQuat(heading) * Vec3.ReferenceForward;
            if (IsPlayerFlying)
            {
                // Flying moves along the pitched heading, as the client does (live: heading forward (0.115, 0.426, 0.897)
                // climbed 19 m in 3 s). LookRotation projects the forward onto the plane normal to its up, so the up
                // given is already perpendicular to the forward; ReferenceUp would flatten the pitch away.
                if (forward.LengthSquared < 1e-8f)
                    return;
                forward /= forward.Length;
                if (Math.Abs(forward.Y) < 0.999f)
                {
                    Vec3 up = Vec3.ReferenceUp - (forward * forward.Y);
                    _sim.SetRelRot(Quat.LookRotation(forward, up / up.Length));
                    return;
                }
            }

            forward.Y = 0f;
            if (forward.LengthSquared < 1e-8f)
                return;

            _sim.SetRelRot(Quat.LookRotation(forward / forward.Length, _sim.SurfaceNormal));
        }

        /// <summary>
        /// One step of the movement rules' body against the playfield surface, from where the character stands. Over a
        /// hole in the playfield's collision the body holds where it is instead of free-falling. With no surface at all
        /// a player holds (its client places it), while an NPC still follows its path at its altitude; gravity itself
        /// stays the rules' own either way.
        /// </summary>
        public void Tick(double deltaTime)
        {
            RefreshFlightAuthority();
            if (IsPlayer)
                RefreshAiControl();
            float dt = (float)deltaTime;
            if (dt <= 0f)
                return;
            if (IsPlayer)
            {
                _unseenMoveSeconds = Math.Max(0.0, _unseenMoveSeconds - dt);
                if (IsMoving)
                {
                    _ranSinceReport = true;
                    _movingTickSeconds += dt;
                }

                // The player's commands step the body, each for its own time; the tick only takes what still waits.
                if (((Player)_character).Movement is { Decides: true } link && !ServerMoves)
                {
                    link.TickBody();
                    return;
                }
            }

            if (IsKnockedBack)
            {
                TickFlight(dt);
                return;
            }

            ISurface? surface = BindSurface();
            _sim.Position = ToVec3(_character.Position);
            // Flying, the body re-pitches itself along its velocity every step; the client's heading steers it, so it
            // goes back on every tick. A /follow or a path steers the body itself: put back then, the heading it began with
            // would be the way it flies.
            if (_character.Rotation != null
                && ((IsPlayerFlying && !SteersItself) || !ReferenceEquals(_character.Rotation, _syncedRotation)))
                ApplyHeadingToSim(_character.Rotation);

            if (_npc != null)
                SettleNpcVehicle();
            else if (surface == null)
            {
                // No collision to fall onto (the playfield has no surface geometry): the body holds its altitude, as
                // HoldOverVoid does over a hole, instead of staying airborne forever and refusing nanos as falling.
                if (_sim.Airborne)
                    _sim.LandNow(_sim.Position.Y);
                return;
            }

            bool idle = !HasPath
                && _followTarget == null
                && (CurrentFlags & (TranslationFlags | TurnFlags)) == 0
                && _move.State != (int)MovementState.Fly
                && !_sim.Airborne
                && _sim.Speed <= VehicleSim.MovingSpeedEpsilon
                && _sim.VerticalVelocity == 0f;
            if (idle)
                return;

            if (surface != null && HoldOverVoid())
                return;

            if (HasPath)
            {
                TickStallWatch.Stage("motor.path", _character.Identity.Instance);
                if (IsPlayer)
                    SteerAlongPlayerPath();
            }
            else if (_followTarget != null)
                SteerFollow();

            Vec3 stepFrom = _sim.Position;
            if (surface != null)
                _move.Tick(dt);
            else
                TickAtAltitude(dt);
            StopAtLockedDoor(stepFrom);

            ApplyLiquidChanges();
            _character.Position = ToVector3(_sim.Position);
            PullHeading();
            BreakCastOnFollowMove();
            NotePlace();
            if (_npc != null)
                RefreshTimedPath();

            if (_npc != null && _npc.HasFollowTarget && _npc.FollowQueue.Count == 0
                && _sim.Speed <= VehicleSim.MovingSpeedEpsilon)
                ClearPath();
        }

        /// <summary>
        /// A locked, closed door is solid to every client: a player holding forward against one stays in front of it.
        /// The step's body only meets the playfield surface, so without this the server ran a held-forward player on
        /// through the door between client updates: mobs in the locked room aggroed on that position, and the pet,
        /// finding no route to it, warped in after its owner. A step that crosses a locked door's panel is undone.
        /// </summary>
        void StopAtLockedDoor(Vec3 from)
        {
            Vec3 to = _sim.Position;
            if ((to.X != from.X || to.Z != from.Z) && CrossesLockedDoor(from, to, note: true))
                _sim.Position = from;
        }

        bool CrossesLockedDoor(Vec3 from, Vec3 to, bool note)
        {
            DoorOcclusion? doors = _character.Playfield?.WorldAccess.Instance?.Doors;
            return doors != null && doors.Count > 0
                && (doors.BlocksStep(new System.Numerics.Vector3(from.X, from.Y, from.Z), new System.Numerics.Vector3(to.X, to.Y, to.Z))
                    || JudgeRoom(_character.Playfield, ToVector3(to), note) != DoorOcclusion.RoomPassage.Open);
        }

        readonly List<bool> _liquidChanges = new();

        /// <summary>
        /// LostEden.Core <c>Character.OnLiquidChanged</c>: into deep liquid a player's MechData (662) is cleared and the
        /// movement status takes SwitchToSwim; out of it LeaveSwim. The client switches itself and sends nothing, so
        /// without this the server held a swimmer in Run: its body sank and its height check pulled the client back.
        /// </summary>
        void ApplyLiquidChanges()
        {
            for (int i = 0; i < _liquidChanges.Count; i++)
            {
                bool entered = _liquidChanges[i];
                if (entered && _character is Player && _character.Stats.GetOrZero(CharacterStat.MechData) != 0)
                    _character.Stats.Set(CharacterStat.MechData, 0, StatDetail.Base, dirty: true);

                MovementAction action = entered ? MovementAction.SwitchToSwim : MovementAction.LeaveSwim;
                if (IsPlayer)
                {
                    // The client's ApplyStatusAction: only what the status accepts, without the controls' gates.
                    if (!Net.MovementBody.TakesLiquidChange(_move, entered))
                        continue;
                    _move.Apply((int)action);
                    SyncModeStats();
                    // A cast cannot start swimming (PlayerCastGate), so entering water ends one in flight, as the
                    // client's own switch into Swim did before the server took the switch over.
                    if (entered)
                        _character.InterruptTimedActions(TimedActionInterrupt.Movement);
                }
                else if (entered || _move.State == (int)MovementState.Swim)
                {
                    ApplyNpcAction(action);
                }
            }

            _liquidChanges.Clear();
        }

        /// <summary>No ground to find: the step's horizontal travel only, the body landed where it was.</summary>
        void TickAtAltitude(float dt)
        {
            float y = _sim.Position.Y;
            _move.Tick(dt);
            Vec3 position = _sim.Position;
            position.Y = y;
            _sim.Position = position;
            _sim.LandNow(y);
        }

        ISurface? BindSurface()
        {
            ISurface? surface = _character.Playfield?.WorldAccess.Instance?.Surface;
            _move.Core.Surface = surface;
            return surface;
        }

        /// <summary>
        /// With no path the NPC vehicle only integrates while airborne (<c>NpcVehicleSim.IsRunEnabled</c>), so leftover
        /// ground speed it can no longer brake off is dropped.
        /// </summary>
        void SettleNpcVehicle()
        {
            if (!HasPath && !_sim.Airborne && _sim.Speed > 0f)
                _sim.Halt();
        }

        /// <summary>
        /// Falling with nothing at all underneath means the playfield is missing collision: the body stays where it
        /// is until there is geometry below it again.
        /// </summary>
        bool HoldOverVoid()
        {
            if (!_holdingOverVoid && !(_sim.Airborne && _sim.FallingEnabled))
                return false;

            if (HasGeometryBelow())
            {
                _holdingOverVoid = false;
                return false;
            }

            _holdingOverVoid = true;
            _sim.LandNow(_sim.Position.Y);
            WarnNoGeometryBelow();
            return true;
        }

        /// <summary>
        /// The character faces where its body faces: keyboard turns, strafing, the client's heading and an NPC's travel
        /// alike. Flying keeps the client's pitched heading, except while a keyboard turn swings the body; one that a /follow
        /// or a path steers shows the body's whole rotation, as the clients draw a flyer.
        /// </summary>
        void PullHeading()
        {
            if (IsPlayerFlying && SteersItself)
            {
                Quat body = _sim.BodyRotation;
                _character.Rotation = new Quaternion(body.X, body.Y, body.Z, body.W);
                _syncedRotation = _character.Rotation;
                return;
            }

            if (IsPlayerFlying && (CurrentFlags & TurnFlags) == 0)
                return;

            SetYawFrom(_sim.BodyRotation * Vec3.ReferenceForward);
        }

        /// <summary>Fear (53121) and Mind Control (53232) take the controls from the player.</summary>
        void RefreshAiControl() => _move.AiControlled = _character.IsAiControlled;

        /// <summary>
        /// Unported Lost-Eden glue (<c>N3CharVehicle.SteerAlongPath</c>): point a player body at the next
        /// waypoint and drive forward.
        /// </summary>
        void SteerAlongPlayerPath()
        {
            while (HasPath)
            {
                Vector3 target = _path[_playerPathIndex];
                float dx = (float)target.x - _sim.Position.X;
                float dz = (float)target.z - _sim.Position.Z;
                float distance = MathF.Sqrt((dx * dx) + (dz * dz));
                if (distance <= MovementConfig.WaypointArrivalRadius)
                {
                    _playerPathIndex++;
                    if (HasPath)
                        continue;

                    _sim.SetForwardDrive(0f);
                    _sim.SetTurnRate(0f);
                    _sim.Halt();
                    ClearPath();
                    return;
                }

                var toward = new Vec3(dx / distance, 0f, dz / distance);
                _sim.SetRelRot(Quat.LookRotation(toward, Vec3.ReferenceUp));
                _sim.SetForwardDrive(1f);
                return;
            }
        }

        void WarnNoGeometryBelow()
        {
            if (_voidWarned || _character is not Player voidPlayer)
                return;

            _voidWarned = true;
            voidPlayer.Logger.Warn(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "No collision geometry below character={0} at ({1:F3},{2:F3},{3:F3}); holding altitude",
                    _character.Identity.Instance,
                    _character.Position.x,
                    _character.Position.y,
                    _character.Position.z));
        }

        // CharFight_t (Gamecode 1007bdd3) +0xc, and CharTurn_t (1007c9b0 / 1007c8af) +0x10 / the yaw sign.
        const float FightFacingCheckSeconds = 0.67f;
        const float FightFacingSlackRadians = 0.26f;
        const float FightTurnRate = 9f * 100f / 125f;
        const float FightTurnDoneRadians = 0.005f;
        float _fightFacingTimer;
        float _fightTurnLeft = -1f;
        float _fightTurnSign;

        /// <summary>
        /// The fight state's facing, as every client runs it for every character it draws, its own player included
        /// (LostEden client <c>Character.UpdateFightFacing</c>): standing in combat with a target, every 0.67 s the
        /// angle between the facing and the flat direction to the target is taken, and over 0.26 rad the body yaws
        /// the short way at 7.2 rad/s until under 0.005 rad remains (the angle is fixed when the turn starts). Moving,
        /// casting or no target restarts the timer; a keyboard turn holds it at 0. Without it a character fighting
        /// someone who walked around it kept its old heading on the server while every client showed it turned, so
        /// Backstab's "behind" was judged against a heading nobody saw. A player's next client heading still wins.
        /// An NPC that keeps its heading (<see cref="Character.KeepsHeading"/>) never turns.
        /// </summary>
        public void TickFightFacing(double deltaTime, Character? target, bool casting)
        {
            // A client that sends commands turns its own fighter and says so in their heading. While the server moves the
            // character (a /follow, mind control) no heading of the client's counts and it is drawn with the server's.
            if (target == null || casting || IsMoving || _character.IsDead || _character.KeepsHeading
                || (_character is Player { Movement.Decides: true } && !ServerMoves))
            {
                _fightFacingTimer = 0f;
                _fightTurnLeft = -1f;
                return;
            }

            float dt = (float)deltaTime;
            if (dt <= 0f)
                return;

            if (_fightTurnLeft >= 0f)
            {
                float step = MathF.Min(FightTurnRate * dt, _fightTurnLeft);
                ApplyYawDelta(_fightTurnSign * step);
                _fightTurnLeft -= step;
                if (_fightTurnLeft < FightTurnDoneRadians)
                {
                    _fightTurnLeft = -1f;
                    _fightFacingTimer = 0f;
                }

                return;
            }

            _fightFacingTimer += dt;
            if ((CurrentFlags & TurnFlags) != 0)
            {
                _fightFacingTimer = 0f;
                return;
            }

            if (_fightFacingTimer <= FightFacingCheckSeconds)
                return;
            _fightFacingTimer = 0f;

            float dx = (float)(target.Position.x - _character.Position.x);
            float dz = (float)(target.Position.z - _character.Position.z);
            if (Math.Abs(dx) < 1e-5f && Math.Abs(dz) < 1e-5f)
                return;

            float angle = NormalizeRadians(MathF.Atan2(dx, dz) - GetYawRadians());
            if (Math.Abs(angle) <= FightFacingSlackRadians)
                return;

            _fightTurnLeft = Math.Abs(angle);
            _fightTurnSign = Math.Sign(angle);
        }

        /// <summary>
        /// The client motor's <c>ApplyYawDelta</c>: the rotation turned about world up, so a flying player's pitch is
        /// kept. Up-yaw (0, sin, 0, cos) times the current rotation.
        /// </summary>
        void ApplyYawDelta(float radians)
        {
            Quaternion q = _character.Rotation ?? new Quaternion(0, 0, 0, 1);
            // A character never given a heading has all zeros, which no turn changes: it faces +Z.
            if (q.xf == 0f && q.yf == 0f && q.zf == 0f && q.wf == 0f)
                q = new Quaternion(0, 0, 0, 1);
            float s = MathF.Sin(radians * 0.5f);
            float c = MathF.Cos(radians * 0.5f);
            _character.Rotation = new Quaternion(
                (c * q.xf) + (s * q.zf),
                (c * q.yf) + (s * q.wf),
                (c * q.zf) - (s * q.xf),
                (c * q.wf) - (s * q.yf));
        }

        void SetYawFrom(Vec3 forward)
        {
            if (Math.Abs(forward.X) < 1e-5f && Math.Abs(forward.Z) < 1e-5f)
                return;

            float yaw = MathF.Atan2(forward.X, forward.Z);
            if (Math.Abs(NormalizeRadians(yaw - GetYawRadians())) < 1e-5f)
                return;

            float half = yaw * 0.5f;
            _character.Rotation = new Quaternion(0, MathF.Sin(half), 0, MathF.Cos(half));
            _syncedRotation = _character.Rotation;
        }

        /// <summary>
        /// Applies a movement action. False when it was refused. A player's go through the movement rules
        /// (<see cref="CharMovement.Act"/>), which refuse what the mode or the controls refuse; an NPC takes no Act
        /// input, only its mode switches.
        /// </summary>
        public bool ApplyAction(MovementAction action)
            => IsPlayer ? ActPlayer(action) : ApplyNpcAction(action);

        bool ActPlayer(MovementAction action)
        {
            bool fromClient = _clientSwitching;
            _clientSwitching = false;
            RefreshFlightAuthority();
            RefreshAiControl();
            switch (action)
            {
                case MovementAction.SwitchToFly when !HasFlightAuthority():
                    _clientMispredicts = true;
                    LogRefusedAction(action, "no flight authority");
                    return false;
                case MovementAction.SwitchToSwim when !_sim.InLiquid:
                    // EXPLOIT guard: swimming skips the height check. The server's own liquid detection puts a body that
                    // enters deep water into Swim (ApplyLiquidChanges); a client declaring it on dry land is refused.
                    _clientMispredicts = true;
                    LogRefusedAction(action, "not in liquid");
                    return false;
                case MovementAction.LeaveSwim or MovementAction.LeaveSneak or MovementAction.LeaveFrozen when _move.State == (int)MovementState.Fly:
                    // EXPLOIT guard: the rules take these in flight and end it without its fall.
                    LogRefusedAction(action, "in flight");
                    return false;
                case MovementAction.SwitchToWalk or MovementAction.SwitchToRun when !HasWalkRunSpecialAction():
                    _clientMispredicts = true;
                    LogRefusedAction(action, "no walk/run special action");
                    return false;
            }

            if (_move.State == (int)MovementState.Crawl && LeavesCrawlByChoice(action))
            {
                _clientMispredicts = true;
                LogRefusedAction(action, "crawling: only LeaveCrawl leaves crawl");
                ResyncClientCrawl();
                return false;
            }

            ISurface? surface = BindSurface();
            bool wasSneaking = _move.State == (int)MovementState.Sneak;
            if (!_move.Act((int)action))
            {
                LogRefusedAction(action, "movement rules");
                return false;
            }


            switch (action)
            {
                case MovementAction.ForwardStart:
                case MovementAction.BackwardStart:
                case MovementAction.StrafeLeftStart:
                case MovementAction.StrafeRightStart:
                case MovementAction.ElevateUpStart:
                    // Walking keeps a cast going; any faster mode breaks it.
                    if (State != MovementState.Walk)
                        _character.InterruptTimedActions(TimedActionInterrupt.Movement);
                    break;
                case MovementAction.SwitchToRun when IsMoving:
                    // Breaking into a run mid-walk breaks the cast the walk kept.
                    _character.InterruptTimedActions(TimedActionInterrupt.Movement);
                    break;
                case MovementAction.SwitchToSit:
                case MovementAction.SwitchToSleep:
                case MovementAction.SwitchToLounge:
                case MovementAction.SwitchToCrawl:
                case MovementAction.SwitchToSwim:
                    // The modes a cast cannot start in (PlayerCastGate) end one already in flight: the client has taken
                    // the posture, so the cast bar ends rather than a nano landing from a sitting or crawling caster.
                    _character.InterruptTimedActions(TimedActionInterrupt.Movement);
                    break;
                case MovementAction.JumpStart when surface == null:
                    // No ground to leave: the jump lands at once, which runs its end in the status.
                    _sim.LandNow(_sim.Position.Y);
                    break;
            }

            SyncModeStats(clientSwitched: fromClient);
            // Only translation and jumping keep a sneaker sneaking (bug #545). A mode switch (walk/run, fly, sit, ...)
            // already left sneak in the rules and SyncModeStats announced it; anything else the rules take in sneak breaks it.
            if (wasSneaking && _move.State == (int)MovementState.Sneak && !KeepsSneak(action))
            {
                _clientMispredicts = true;
                _character.BreakSneak();
            }
            return true;
        }

        /// <summary>The moves a sneaker can make and stay sneaking: walking, backing up, strafing, turning, jumping,
        /// stopping.</summary>
        static bool KeepsSneak(MovementAction action) => action is >= MovementAction.ForwardStart
                and <= MovementAction.JumpStop
            or MovementAction.FullStop
            or MovementAction.SwitchToSneak
            or MovementAction.LeaveSneak;

        /// <summary>An NPC's mode switches into the rules' states; its movement itself is the follow path.</summary>
        bool ApplyNpcAction(MovementAction action)
        {
            switch (action)
            {
                case MovementAction.FullStop:
                    _sim.Halt();
                    return true;
                case MovementAction.SwitchToFrozen:
                    _move.EnterState((int)MovementState.Rooted);
                    break;
                case MovementAction.SwitchToWalk:
                    _move.EnterState((int)MovementState.Walk);
                    break;
                case MovementAction.SwitchToRun:
                    _move.EnterState((int)MovementState.Run);
                    break;
                case MovementAction.SwitchToSwim:
                    _move.EnterState((int)MovementState.Swim);
                    break;
                case MovementAction.SwitchToCrawl:
                    _move.EnterState((int)MovementState.Crawl);
                    break;
                case MovementAction.SwitchToSneak:
                    _move.EnterState((int)MovementState.Sneak);
                    break;
                case MovementAction.SwitchToFly:
                    if (!HasFlightAuthority())
                        return false;
                    _move.EnterState((int)MovementState.Fly);
                    break;
                case MovementAction.SwitchToSit:
                    _move.EnterState((int)MovementState.Sit);
                    break;
                case MovementAction.SwitchToSleep:
                    _move.EnterState((int)MovementState.Sleep);
                    break;
                case MovementAction.SwitchToLounge:
                    _move.EnterState((int)MovementState.Lounge);
                    break;
                case MovementAction.LeaveFly:
                    if (_move.State != (int)MovementState.Fly)
                        return false;
                    _move.LeaveFly();
                    break;
                case MovementAction.LeaveSwim:
                case MovementAction.LeaveSneak:
                case MovementAction.LeaveSit:
                case MovementAction.LeaveFrozen:
                case MovementAction.LeaveCrawl:
                case MovementAction.LeaveSleep:
                case MovementAction.LeaveLounge:
                    _move.LeaveState();
                    break;
                default:
                    return false;
            }

            SyncModeStats();
            return true;
        }

        /// <summary>
        /// Crawl is left only by uncrawling (LeaveCrawl). The client's own rules take a sit, sleep, lounge, sneak,
        /// walk/run toggle or flight straight out of crawl, so the server refuses those. Swimming (water) and being
        /// frozen are not the player's choice and still apply.
        /// </summary>
        static bool LeavesCrawlByChoice(MovementAction action) => action is MovementAction.SwitchToSit
            or MovementAction.SwitchToSleep
            or MovementAction.SwitchToLounge
            or MovementAction.SwitchToSneak
            or MovementAction.SwitchToWalk
            or MovementAction.SwitchToRun
            or MovementAction.SwitchToFly;

        /// <summary>
        /// The client already took the refused switch on its own character: put it back in crawl. Unknown 1 is the
        /// direct-control form, which the receiving client applies to its own character (see CharDCMoveMessageHandler).
        /// </summary>
        void ResyncClientCrawl()
        {
            if (_character is not Player player || player.Session == null || player.Movement is { Decides: true })
                return;

            CharDCMoveMessage move = CreateMove(MovementAction.SwitchToCrawl);
            move.Unknown = 1;
            player.Session.Send(move);
        }

        long _refusedLoggedMs = long.MinValue / 2;
        int _refusedUnlogged;

        /// <summary>At most one line a second for each player: a flood of refused actions is a client's to send, not the log's to hold.</summary>
        void LogRefusedAction(MovementAction action, string reason)
        {
            if (_character is not Player player)
                return;
            long now = Environment.TickCount64;
            if (now - _refusedLoggedMs < 1000)
            {
                _refusedUnlogged++;
                return;
            }

            int unlogged = _refusedUnlogged;
            _refusedUnlogged = 0;
            _refusedLoggedMs = now;

            RulesStatus.Fields f = _move.Status.Current;
            player.Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Refused movement action={0}(0x{1:X2}) reason={2} character={3} mode={4} fwd={5}/{6} jump={7} ai={8} path={9} isVehicle={10} alsoRefused={11}",
                    action,
                    (int)action,
                    reason,
                    _character.Identity.Instance,
                    f.Mode,
                    f.FwdState,
                    f.FwdDir,
                    f.JumpState,
                    _move.AiControlled,
                    _move.OnWaypointPath,
                    _character.Stats.GetOrZero(CharacterStat.IsVehicle),
                    unlogged));
        }

        /// <summary>
        /// The walk and run toggles are special actions (0x11 / 0x12); the client sends SwitchToWalk / SwitchToRun only
        /// while the character has them, which it does not while it is a vehicle.
        /// </summary>
        bool HasWalkRunSpecialAction() => _character.Stats.GetOrZero(CharacterStat.IsVehicle) == 0;

        /// <summary>
        /// CurrentMovementMode and WaitState follow the mode. WaitState as the client keeps it for itself: entering Sit
        /// (mode 8) sets 2 (Gamecode.dll 0x1006d4bc), leaving a mode sets 0 (0x1006e032). Item criteria such as the
        /// Health and Nano Recharger's [WaitState EqualTo 2] ("You must be sitting") read it. The flying flag is the
        /// rules' own; one left over (a stored Flags stat) is cleared outside Fly.
        /// </summary>
        /// <param name="clientSwitched">The client's own move made this change, so its client has already left sneak.</param>
        void SyncModeStats(bool clientSwitched = false)
        {
            int mode = _move.State;
            int previous = _character.Stats.GetOrZero(CharacterStat.CurrentMovementMode);
            if (previous != mode)
            {
                _character.Stats.Set(CharacterStat.CurrentMovementMode, mode, StatDetail.Base, dirty: true);
                _character.Stats.Set(CharacterStat.WaitState, mode == (int)MovementState.Sit ? 2 : 0, StatDetail.Base);
                // Every way out of sneak locks Concealment and tells those near (StopSneaking): a LeaveSneak, a walk/run
                // toggle, a sit, a yalm switching the player into Fly, water into Swim (bug #545). A switch the client
                // made itself is not told back to it (bug #962).
                if (previous == (int)MovementState.Sneak)
                    _character.OnLeftSneak(clientSwitched);
            }

            if (mode != (int)MovementState.Fly)
                SetCharacterFlag(CharMovementRules.FlagFlying, false);
        }

        /// <summary>The rules' <see cref="CharMovement.FlagsSet"/> / <see cref="CharMovement.FlagsCleared"/> into stat 0.</summary>
        void SetCharacterFlag(int flag, bool set)
        {
            int flags = _character.Stats.GetOrZero(CharacterStat.Flags);
            int updated = set ? flags | flag : flags & ~flag;
            if (updated != flags)
                _character.Stats.Set(CharacterStat.Flags, updated, StatDetail.Base, dirty: true);
        }

        // A running CanFly effect (StatModifierSpells: IsVehicle reads 1 while the nano runs or the item is worn) on a
        // playfield that allows flying (the FlyingAllowed criterion: outdoors, not the Shadowlands, metadata no-fly bit
        // clear). A client mode request cannot grant this authority. Checked every tick and on each movement
        // action, not on each transient Bonus clear during equipment/nano rebasing.
        bool HasFlightAuthority() => _character.Stats.GetOrZero(CharacterStat.IsVehicle) == 1
            // A hostile Anti-Aircraft Pulse Turret nearby grounds the player (LandControlService).
            && !(_character is Entities.Player { TowerPulses: var pulses } && (pulses & LandControl.TowerPulse.AntiAircraft) != 0)
            && (_character.Playfield != null
                ? PlayfieldEntryFlags.IsFlyingAllowed(_character.Playfield.MetaData)
                : _character.Stats.GetOrZero(CharacterStat.ExpansionPlayfield) == 0);

        /// <summary>
        /// The server is the flight authority. The client switches itself into Fly when a CanFly effect starts (no
        /// SwitchToFly arrives) and out of it when the effect ends; a player follows the same edges. Only the edges: a
        /// player who lands while the effect still runs stays landed. Any character in Fly without authority lands.
        /// </summary>
        public void RefreshFlightAuthority()
        {
            bool authority = HasFlightAuthority();
            bool gained = authority && !_hadFlightAuthority;
            _hadFlightAuthority = authority;
            bool flying = _move.State == (int)MovementState.Fly;
            if (IsPlayer && gained && !flying)
                ChangeFlight(MovementAction.SwitchToFly);
            else if (!authority && flying)
            {
                if (IsPlayer)
                    ChangeFlight(MovementAction.LeaveFly);
                else
                    _move.LeaveFly();
            }
            else
            {
                // EXPLOIT guard: whichever way a flight ended, it ends in a fall.
                if (IsPlayer && !flying && !_sim.FallingEnabled)
                {
                    _sim.EnableFalling();
                    _sim.SetOrientationMode(_move.Stats.OrientationMode);
                }

                return;
            }

            SyncModeStats();
        }

        /// <summary>
        /// Takes a player off or lands it, lifted only from the ground or the water like by its own change of mode
        /// (<see cref="Net.MovementBody.ChangeMode"/>).
        /// </summary>
        void ChangeFlight(MovementAction action)
        {
            BindSurface();
            Vec3 from = _sim.Position, at = ToVec3(_character.Position);
            Net.MovementBody.ChangeMode(_move, (LostEden.Protocol.GameData.MovementAction)(byte)action, key =>
            {
                _move.Apply((int)key);
                return true;
            });
            // Where the commands move the character it goes along with the lift. Left behind it counted as put somewhere,
            // and its client was thrown back by everything it had run since.
            if (_character is Player { Movement.Decides: true } && at.X == from.X && at.Y == from.Y && at.Z == from.Z)
                _character.Position = ToVector3(_sim.Position);
        }

        /// <summary>
        /// After hydration: a stored seated state stands up. A character that logged out sitting is stored with mode
        /// Sit (WaitState 2), while every body starts as a standing runner and the client builds its login character in
        /// Run as well. Left at Sit, the nano cast rules (which read the stat, not the motor) refuse every cast with
        /// "You must be standing up" until the player sits and stands again (bug #405). A stored Swim (a logout in the
        /// water) leaves too: the body starts dry, and FullCharacter reporting Swim kept the client swimming wherever it
        /// logged in until it next entered and left water (bug #584); in water both switch into Swim on the first step.
        /// Any other stored mode (Fly, Sneak, Walk) is left as stored: FullCharacter reports it as before.
        /// </summary>
        public void SyncModeStatsAfterHydration()
        {
            int stored = _character.Stats.GetOrZero(CharacterStat.CurrentMovementMode);
            if (stored == (int)MovementState.Sit || stored == (int)MovementState.Swim)
                SyncModeStats();
            else if (_character.Stats.GetOrZero(CharacterStat.WaitState) == 2)
                _character.Stats.Set(CharacterStat.WaitState, 0, StatDetail.Base);
        }

        /// <summary>
        /// Leaves Sit for the last walk/run mode. Attacking stands a seated character up on the client without a movement
        /// change, so the attack does it here; otherwise the server would keep the character seated while it fights.
        /// </summary>
        /// <param name="fromAnyPose">Sleeping and lounging end too (fear).</param>
        public void StandUp(bool fromAnyPose = false)
        {
            MovementAction leave;
            switch ((MovementState)_move.State)
            {
                case MovementState.Sit: leave = MovementAction.LeaveSit; break;
                case MovementState.Sleep when fromAnyPose: leave = MovementAction.LeaveSleep; break;
                case MovementState.Lounge when fromAnyPose: leave = MovementAction.LeaveLounge; break;
                default: return;
            }

            if (IsPlayer)
                _move.Apply((int)leave);
            else
                _move.LeaveState();
            SyncModeStats();
        }

        bool HasGeometryBelow() => HasGeometryBelow(_sim.Position);

        bool HasGeometryBelow(Vec3 at) => TryFindGroundBelow(at, out _);

        bool TryFindGroundBelow(Vec3 at, out Vector3 ground)
        {
            Vector3 feet = ToVector3(at);
            ground = feet;
            Playfield? playfield = _character.Playfield;
            if (playfield == null)
                return false;

            if (playfield.TrySnapFeetToFloor(feet, out ground))
                return true;

            PlayfieldWorldSimulation? world = playfield.WorldAccess.Instance;
            if (world == null)
                return false;

            Vector3 from = new(feet.x, feet.y + MovementConfig.VoidProbeLift, feet.z);
            return world.TryRaycastDown(from, MovementConfig.VoidProbeDepth, out ground);
        }

        internal float YawRadians => GetYawRadians();

        float GetYawRadians()
        {
            Quaternion q = _character.Rotation ?? new Quaternion();
            float siny = 2f * ((float)(q.wf * q.yf + q.xf * q.zf));
            float cosy = 1f - (2f * ((float)(q.yf * q.yf + q.zf * q.zf)));
            return MathF.Atan2(siny, cosy);
        }

        internal static float NormalizeRadians(float radians)
        {
            while (radians > MathF.PI)
                radians -= 2f * MathF.PI;
            while (radians < -MathF.PI)
                radians += 2f * MathF.PI;
            return radians;
        }

        static float FlatDistance(Vector3 a, Vector3 b)
        {
            float dx = (float)(b.x - a.x);
            float dz = (float)(b.z - a.z);
            return MathF.Sqrt((dx * dx) + (dz * dz));
        }

        static float FlatDistance(Vec3 a, Vec3 b)
        {
            float dx = b.X - a.X;
            float dz = b.Z - a.Z;
            return MathF.Sqrt((dx * dx) + (dz * dz));
        }

        static Vec3 ToVec3(Vector3 v) => new((float)v.x, (float)v.y, (float)v.z);

        static Vector3 ToVector3(Vec3 v) => new(v.X, v.Y, v.Z);

        static Quat ToQuat(Quaternion? q)
        {
            if (q == null)
                return Quat.Identity;

            var quat = new Quat(q.xf, q.yf, q.zf, q.wf);
            return quat.Length < 1e-6f ? Quat.Identity : quat.Normalized;
        }
    }
}
