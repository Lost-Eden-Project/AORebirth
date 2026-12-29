namespace ZoneEngine_New.Core.Movement.Net
{
    using System;

    using LostEden.Protocol.Netcode;

    using N3Lite;

    using CharMovement = N3Lite.AORules.CharMovement;
    using CharMovementRules = N3Lite.AORules.CharMovementRules;
    using MovementAction = LostEden.Protocol.GameData.MovementAction;
    using MovementStats = N3Lite.AORules.MovementStats;
    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using RulesStatus = N3Lite.AORules.CharMovementStatus;

    /// <summary>
    /// What client and server must do alike to an N3Lite body for a movement command: read its whole state, put it into a
    /// state, turn it, and turn held keys into the movement rules' actions. Nothing here knows the server, so the client
    /// uses this file as it is (docs/architecture/MOVEMENT_NETCODE.md): any difference between the two copies shows as a
    /// correction.
    /// </summary>
    public static class MovementBody
    {
        /// <summary>
        /// The world around the body, beyond the surface the body itself collides with. Each side answers from its own
        /// data; where the answers differ the server's stands and the client is corrected.
        /// </summary>
        public interface IWorld
        {
            /// <summary>
            /// Whether a step from one place to another is undone whole: it goes through a locked, closed door or leaves the
            /// playfield.
            /// </summary>
            bool StopsStep(Vec3 from, Vec3 to);

            /// <summary>
            /// Whether there is anything to land on below these feet, however far down. Over a hole in the playfield's
            /// collision the body keeps its height.
            /// </summary>
            bool HasGroundBelow(Vec3 feet);
        }

        /// <summary>The body after its last step. <paramref name="axes"/>: the axes of the last command it took.</summary>
        public static MovementBodyState Capture(CharMovement move, MoveAxes axes)
        {
            CharVehicleSim sim = move.Core.Vehicle;
            RulesStatus.Fields f = move.Status.Current;
            return new MovementBodyState
            {
                Position = ToMessage(sim.Position),
                Velocity = ToMessage(sim.Velocity),
                VerticalVelocity = sim.VerticalVelocity,
                Rotation = ToMessage(sim.BodyRotation),
                SavedRotation = ToMessage(sim.SavedRotation),
                SmoothedSurfaceNormal = ToMessage(sim.SmoothedSurfaceNormal),
                SurfaceNormal = ToMessage(sim.SurfaceNormal),
                OrientationUp = ToMessage(sim.OrientationUp),
                OrientationMode = sim.OrientationMode,
                JumpHeight = sim.JumpHeight,
                LiquidDepth = sim.LiquidDepth,
                Airborne = sim.Airborne,
                FallingEnabled = sim.FallingEnabled,
                SurfaceHug = sim.SurfaceHug,
                InLiquid = sim.InLiquid,
                Reversed = sim.Direction < 0,
                ForwardDrive = sim.ForwardDrive,
                Strafe = sim.Strafe,
                TurnRate = sim.TurnRate,
                Vertical = sim.Vertical,
                Mode = (byte)f.Mode,
                ForwardState = (byte)f.FwdState,
                ForwardDirection = (byte)f.FwdDir,
                StrafeState = (byte)f.StrafeState,
                StrafeDirection = (byte)f.StrafeDir,
                ElevateState = (byte)f.ElevState,
                ElevateDirection = (byte)f.ElevDir,
                TurnState = (byte)f.TurnState,
                TurnDirection = (byte)f.TurnDir,
                JumpState = (byte)f.JumpState,
                LastSpeedMode = (byte)move.LastSpeedMode,
                Axes = axes
            };
        }

        /// <summary>
        /// Puts the body into <paramref name="state"/> with <paramref name="values"/>. The rules are set through their own
        /// methods, which move and land the body as they go, so the vehicle's own state is written last. Events the body
        /// raises meanwhile (a landing, flying on or off) are of no meaning: the caller must not act on them.
        /// </summary>
        public static void Restore(CharMovement move, in MovementBodyState state, in MovementValues values)
        {
            CharVehicleSim sim = move.Core.Vehicle;
            var fields = new RulesStatus.Fields
            {
                Mode = state.Mode,
                FwdState = state.ForwardState,
                FwdDir = state.ForwardDirection,
                StrafeState = state.StrafeState,
                StrafeDir = state.StrafeDirection,
                ElevState = state.ElevateState,
                ElevDir = state.ElevateDirection,
                TurnState = state.TurnState,
                TurnDir = state.TurnDirection,
                JumpState = state.JumpState
            };
            move.ApplyStatus(fields, state.LastSpeedMode);
            move.SetStats(ToStats(values));

            // The height of the jump the body is in can only be set by jumping. Without a surface nothing cuts it short.
            if (sim.JumpHeight != state.JumpHeight)
            {
                N3Lite.Surfaces.ISurface surface = sim.Surface;
                sim.Surface = null;
                sim.FallingEnabled = true;
                sim.LandNow(sim.Position.Y);
                if (state.JumpHeight > 0f)
                    sim.Jump(state.JumpHeight);
                sim.Surface = surface;
            }

            move.Status.Current = fields;
            move.Status.LastSpeedMode = state.LastSpeedMode;
            move.LastSpeedMode = state.LastSpeedMode;
            sim.SetDirection(state.Reversed ? -1 : 1);
            sim.Position = ToVec3(state.Position);
            sim.SetVel(ToVec3(state.Velocity));
            sim.SteerForce = Vec3.Zero;
            sim.VerticalVelocity = state.VerticalVelocity;
            sim.BodyRotation = ToQuat(state.Rotation);
            sim.SavedRotation = ToQuat(state.SavedRotation);
            sim.SmoothedSurfaceNormal = ToVec3(state.SmoothedSurfaceNormal);
            sim.SurfaceNormal = ToVec3(state.SurfaceNormal);
            sim.OrientationUp = ToVec3(state.OrientationUp);
            sim.OrientationMode = state.OrientationMode;
            sim.LiquidDepth = state.LiquidDepth;
            sim.Airborne = state.Airborne;
            sim.FallingEnabled = state.FallingEnabled;
            sim.SurfaceHug = state.SurfaceHug;
            sim.InLiquid = state.InLiquid;
            sim.ForwardDrive = state.ForwardDrive;
            sim.Strafe = state.Strafe;
            sim.TurnRate = state.TurnRate;
            sim.Vertical = state.Vertical;
        }

        /// <summary>
        /// Turns the body to a command's heading, at the start of every command whether or not it changed. On the ground
        /// only the yaw counts; a flyer moves along the pitch too.
        /// </summary>
        public static void Face(CharMovement move, in MoveCommand command)
        {
            CharVehicleSim sim = move.Core.Vehicle;
            if (move.State != CharMovementRules.StateFly)
            {
                MovementAngles.Forward(command.Yaw, 0, out float x, out float y, out float z);
                sim.SetRelRot(Quat.LookRotation(new Vec3(x, y, z), sim.SurfaceNormal));
            }
            else if (TryFlightHeading(command, out Quat heading))
                sim.SetRelRot(heading);
        }

        /// <summary>A flyer's heading; false straight up or down, where a heading has no yaw and the body keeps its own.</summary>
        public static bool TryFlightHeading(in MoveCommand command, out Quat heading)
        {
            MovementAngles.Forward(command.Yaw, command.Pitch, out float x, out float y, out float z);
            heading = Quat.Identity;
            if (Math.Abs(y) >= 0.999f)
                return false;
            // The up is made perpendicular to the forward: with the world's up the pitch would be flattened away.
            var forward = new Vec3(x, y, z);
            Vec3 up = Vec3.ReferenceUp - (forward * y);
            heading = Quat.LookRotation(forward, up / up.Length);
            return true;
        }

        /// <summary>
        /// The movement actions (stock's numbers) that take the keys from one command's to the next's. A key that goes over
        /// to the opposite direction is that direction's start alone, as the client's keys send it.
        /// </summary>
        public static void ApplyAxes(MoveAxes from, MoveAxes to, Func<MovementAction, bool> apply)
        {
            if (from == to)
                return;
            Axis(from.Forward, to.Forward, MovementAction.ForwardStart, MovementAction.ForwardStop,
                MovementAction.BackwardStart, MovementAction.BackwardStop, apply);
            Axis(from.Strafe, to.Strafe, MovementAction.StrafeRightStart, MovementAction.StrafeRightStop,
                MovementAction.StrafeLeftStart, MovementAction.StrafeLeftStop, apply);
            Axis(from.Turn, to.Turn, MovementAction.TurnRightStart, MovementAction.TurnRightStop,
                MovementAction.TurnLeftStart, MovementAction.TurnLeftStop, apply);
            Axis(from.Elevate, to.Elevate, MovementAction.ElevateUpStart, MovementAction.ElevateUpStop,
                MovementAction.ElevateDownStart, MovementAction.ElevateDownStop, apply);
        }

        static void Axis(int from, int to, MovementAction start, MovementAction stop, MovementAction otherStart,
            MovementAction otherStop, Func<MovementAction, bool> apply)
        {
            if (from == to)
                return;
            apply(to > 0 ? start : to < 0 ? otherStart : from > 0 ? stop : otherStop);
        }

        /// <summary>
        /// The actions a command may carry: changes of mode. Keys go as axes and a jump as its own bit, so that a command
        /// cannot start a movement its axes do not show.
        /// </summary>
        public static bool IsModeAction(MovementAction action)
            => action is >= MovementAction.SwitchToWalk and <= MovementAction.SwitchToSit
                or >= MovementAction.SwitchToSleep and <= MovementAction.LeaveLounge and not MovementAction.LeaveFrozen;

        /// <summary>
        /// Whether the body takes a command's change of mode. Not to sneak: that has its own request to the server. A mode is
        /// left only by a body that is in it, and flight begun only by one that is not.
        /// </summary>
        public static bool TakesAction(CharMovement move, MovementAction action) => IsModeAction(action) && action switch
        {
            MovementAction.SwitchToSneak => false,
            MovementAction.SwitchToFly => move.State != RulesStatus.ModeFly,
            MovementAction.LeaveFly => move.State == RulesStatus.ModeFly,
            MovementAction.LeaveSwim => move.State == RulesStatus.ModeSwim && !move.Core.Vehicle.InLiquid,
            MovementAction.LeaveSneak => move.State == RulesStatus.ModeSneak,
            MovementAction.LeaveSit => move.State == RulesStatus.ModeSit,
            MovementAction.LeaveCrawl => move.State == RulesStatus.ModeCrawl,
            MovementAction.LeaveSleep => move.State == RulesStatus.ModeSleep,
            MovementAction.LeaveLounge => move.State == RulesStatus.ModeLounge,
            _ => true
        };

        /// <summary>
        /// Makes a command's change of mode (<see cref="TakesAction"/>) through <paramref name="act"/>. The rules lift the body
        /// as it takes off and as it lands. That is to clear the ground: only a body that stands on it, or swims, is lifted.
        /// One in the air keeps its height, or taking off and landing in turn would be a ladder.
        /// </summary>
        public static bool ChangeMode(CharMovement move, MovementAction action, Func<MovementAction, bool> act)
        {
            CharVehicleSim sim = move.Core.Vehicle;
            float height = sim.Position.Y;
            bool lifts = move.State == RulesStatus.ModeSwim
                || (!sim.Airborne && move.State != RulesStatus.ModeFly && HasFloor(sim));
            if (!act(action))
                return false;
            if (!lifts && sim.Position.Y > height)
                sim.Position = new Vec3(sim.Position.X, height, sim.Position.Z);
            return true;
        }

        /// <summary>
        /// Whether the change of mode that comes with going into deep water or out of it is made. A take-off from the water
        /// leaves it too, and stays a flight.
        /// </summary>
        public static bool TakesLiquidChange(CharMovement move, bool entered)
            => (entered || move.State == RulesStatus.ModeSwim)
                && move.Status.Accepts((int)(entered ? MovementAction.SwitchToSwim : MovementAction.LeaveSwim));

        /// <summary>
        /// Nothing about the body moves, so its step is left out: no key it moves or turns by, on the ground, at rest. A
        /// flyer always steps.
        /// </summary>
        public static bool IsAtRest(CharMovement move)
        {
            const int keys = (int)(MovementFlags.Forward | MovementFlags.Backward | MovementFlags.StrafeLeft
                | MovementFlags.StrafeRight | MovementFlags.TurnLeft | MovementFlags.TurnRight);
            CharVehicleSim sim = move.Core.Vehicle;
            return ((int)move.Core.Flags & keys) == 0
                && move.State != CharMovementRules.StateFly
                && !sim.Airborne
                && sim.Speed <= VehicleSim.MovingSpeedEpsilon
                && sim.VerticalVelocity == 0f;
        }

        /// <summary>The keys a movement status is moving by.</summary>
        public static MoveAxes AxesOf(in RulesStatus.Fields f)
        {
            static int Of(int state, int active, int direction, int first) => state != active ? 0 : direction == first ? 1 : -1;
            return new MoveAxes(
                Of(f.FwdState, RulesStatus.Active, f.FwdDir, RulesStatus.DirForward),
                Of(f.StrafeState, RulesStatus.Active, f.StrafeDir, RulesStatus.DirRight),
                Of(f.TurnState, RulesStatus.Turning, f.TurnDir, RulesStatus.DirRight),
                Of(f.ElevState, RulesStatus.Active, f.ElevDir, RulesStatus.DirUp));
        }

        /// <summary>
        /// One command on a body with nothing but the movement rules around it: what the client's own body does, and the
        /// shadow the server steps beside a client that still decides its own position. The server's authoritative step
        /// (CharacterMotor.Commands.cs) is the same in the same order, with the server's own refusals.
        /// </summary>
        /// <param name="applied">The axes of the last command the body took.</param>
        /// <param name="overVoid">Kept between steps (<see cref="Advance"/>); false after a <see cref="Restore"/>.</param>
        public static void Step(CharMovement move, IWorld world, ref MoveAxes applied, ref bool overVoid, in MoveCommand command)
        {
            bool wet = move.Core.Vehicle.InLiquid;
            Face(move, command);
            Func<MovementAction, bool> act = action => move.Act((int)action);
            if (command.Action != 0 && TakesAction(move, (MovementAction)command.Action))
                ChangeMode(move, (MovementAction)command.Action, act);
            ApplyAxes(applied, command.Axes, act);
            applied = command.Axes;
            if (command.Jump)
                move.Act((int)MovementAction.JumpStart);
            Advance(move, world, ref overVoid);

            // Into deep water and out of it the mode changes by itself, at the end of the step. A change of mode can change
            // whether the body counts as in the water, once.
            CharVehicleSim sim = move.Core.Vehicle;
            for (int i = 0; i < 4 && sim.InLiquid != wet; i++)
            {
                wet = sim.InLiquid;
                if (TakesLiquidChange(move, wet))
                    move.Apply((int)(wet ? MovementAction.SwitchToSwim : MovementAction.LeaveSwim));
            }
        }

        /// <summary>
        /// The body's step of <see cref="MovementNetcode.TickSeconds"/> in its world; nothing when it is at rest. True when
        /// it moved the body.
        /// </summary>
        /// <param name="overVoid">The body hangs over a hole in the collision, by its last step.</param>
        public static bool Advance(CharMovement move, IWorld world, ref bool overVoid)
        {
            if (IsAtRest(move))
                return false;
            CharVehicleSim sim = move.Core.Vehicle;
            Vec3 from = sim.Position;
            bool airborne = sim.Airborne && sim.FallingEnabled;
            bool falls = overVoid || airborne;
            overVoid = falls && !world.HasGroundBelow(from);
            move.Tick(MovementNetcode.TickSeconds);
            if (overVoid)
            {
                Vec3 level = sim.Position;
                level.Y = from.Y;
                sim.Position = level;
                sim.LandNow(from.Y);
            }

            Vec3 to = sim.Position;
            if ((to.X != from.X || to.Z != from.Z) && world.StopsStep(from, to))
            {
                // A body in the air goes on rising or falling: a key held against a door is nothing to hang on.
                to = new Vec3(from.X, airborne ? to.Y : from.Y, from.Z);
                sim.Position = to;
                // It may have landed on what is beyond.
                if (airborne && !sim.Airborne && !HasFloor(sim))
                    sim.BeginFalling();
            }

            return to.X != from.X || to.Y != from.Y || to.Z != from.Z;
        }

        /// <summary>Ground right under the feet, as little off as a body that stands on it can be.</summary>
        static bool HasFloor(CharVehicleSim sim)
        {
            Vec3 at = sim.Position;
            return sim.Surface != null && sim.Surface.GetLineIntersection(new Vec3(at.X, at.Y + 0.5f, at.Z), new Vec3(at.X, at.Y - 0.1f, at.Z),
                out _, out _, false, null);
        }

        public static MovementStats ToStats(in MovementValues v) => new()
        {
            RunSpeed = v.RunSpeed, Strength = v.Strength, Agility = v.Agility, GmLevel = v.GmLevel, Features = v.Features,
            OrientationMode = v.OrientationMode, TurnSpeed = v.TurnSpeed, MechData = v.MechData, Scale = v.Scale
        };

        public static MovementValues ToValues(in MovementStats s) => new()
        {
            RunSpeed = s.RunSpeed, Strength = s.Strength, Agility = s.Agility, GmLevel = s.GmLevel, Features = s.Features,
            OrientationMode = s.OrientationMode, TurnSpeed = s.TurnSpeed, MechData = s.MechData, Scale = s.Scale
        };

        static MsgVector3 ToMessage(Vec3 v) => new(v.X, v.Y, v.Z);

        static MsgQuaternion ToMessage(Quat q) => new(q.X, q.Y, q.Z, q.W);

        static Vec3 ToVec3(MsgVector3 v) => new(v.X, v.Y, v.Z);

        static Quat ToQuat(MsgQuaternion q) => new(q.X, q.Y, q.Z, q.W);
    }
}
