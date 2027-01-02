namespace ZoneEngine_New.Core.Movement
{
    using System;

    using N3Lite;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The flight of a character thrown by KnockBack (53230, <see cref="Knockback"/>), as the stock client flies it on the
    /// Impulse message: a parabola under 9.81 m/s² from where it stands to as far as it is thrown, at the same height,
    /// in the time given (a throw of 4 s rises 19.6 m, one of 2 s 4.9 m). Something solid in the way ends it, and
    /// the character falls from there; a second throw replaces the first.
    /// <para>
    /// A client with the movement netcode draws everyone who flies, itself included, from the server's positions. An older
    /// one's own character goes to the end of its flight at once.
    /// </para>
    /// <para>
    /// EXPLOIT guard: thrown over a wall is over it, as in stock, but never through one, nor through a ceiling, a floor or a
    /// locked door, and never to a place with nothing underneath. An NPC also comes down only where it can walk, or it would stand
    /// out of everyone's reach.
    /// </para>
    /// </summary>
    public sealed partial class CharacterMotor
    {
        const float FlightGravity = 9.81f;

        /// <summary>The longest step the flight is checked in.</summary>
        const float FlightStepSeconds = 1f / 16f;

        /// <summary>The body in flight for what it may hit: a sphere this big, this far above the feet.</summary>
        const float FlightBodyRadius = 0.4f;
        const float FlightBodyHeight = 1f;

        /// <summary>Ground rising this far over the flight's own line ends it (stock's client); less, and it slides up along it.</summary>
        const float FlightDeflectionMeters = 0.5f;

        /// <summary>An NPC's landing is good with its navmesh this near.</summary>
        const float FlightWalkableMeters = 1.5f;

        sealed class Flight
        {
            internal required Vec3 From { get; init; }

            internal required float SpeedX { get; init; }

            internal required float SpeedZ { get; init; }

            internal required float Seconds { get; init; }

            internal float Passed { get; set; }

            /// <summary>Where it was last over ground it may land on.</summary>
            internal required Vec3 Safe { get; set; }

            internal Vec3 At(float seconds) => new(
                From.X + (SpeedX * seconds),
                From.Y + (FlightGravity * 0.5f * seconds * (Seconds - seconds)),
                From.Z + (SpeedZ * seconds));
        }

        Flight? _flight;

        /// <summary>Thrown and in the air: the server has the body, its player's keys do nothing and an NPC does not think.</summary>
        public bool IsKnockedBack => _flight != null;

        /// <summary>Throws the character this far along x and z, to come down after <paramref name="seconds"/>.</summary>
        internal bool KnockBack(float offsetX, float offsetZ, float seconds)
        {
            if (!float.IsFinite(offsetX) || !float.IsFinite(offsetZ) || !float.IsFinite(seconds) || seconds <= 0f
                || _character.Playfield is not { } playfield || BindSurface() == null)
                return false;

            Vec3 from = ToVec3(_character.Position);
            if (!IsLandingPlace(from))
                return false;

            (_character as NpcCharacter)?.Brain?.YieldBody();
            if (_followTarget != null && _character is Player follower && playfield.GetService<PlayfieldLocality>() is { } locality)
                Player.StopFollowForEveryone(follower, locality);
            EndFollow();
            StandUp(fromAnyPose: true);
            StopForRoot();
            _sim.Position = from;
            _sim.LandNow(from.Y);
            if (_sim.FallingEnabled)
                _sim.BeginFalling();
            _holdingOverVoid = false;
            _flight = new Flight
            {
                From = from, SpeedX = offsetX / seconds, SpeedZ = offsetZ / seconds, Seconds = seconds, Safe = from
            };

            if (_character is Player { Movement: not { Decides: true } } player)
                FlyAtOnce(player, playfield);
            else
                AnnouncePlace();
            return true;
        }

        /// <summary>
        /// The client moves its own character and knows nothing of the flight: it is put where the flight ends, and is told.
        /// </summary>
        void FlyAtOnce(Player player, Playfield playfield)
        {
            while (_flight is { } flight)
                StepFlight(flight, FlightStepSeconds);

            Vector3 landing = TryFindGroundBelow(_sim.Position, out Vector3 ground) ? ground : ToVector3(_sim.Position);
            playfield.WorldAccess.Instance?.ForgetCharacterTriggers(player.Identity.Instance);
            Warp(landing);
            if (player.Session is { IsTransferring: false } session)
                session.SendIntrazoneTeleport(landing, player.Rotation, playfield.Identity.Instance);
            AnnouncePlace();
        }

        void TickFlight(float dt)
        {
            while (dt > 0f && _flight is { } flight)
            {
                float step = MathF.Min(dt, FlightStepSeconds);
                dt -= step;
                StepFlight(flight, step);
            }

            _character.Position = ToVector3(_sim.Position);
            NotePlace();
            if (_flight == null)
                AnnouncePlace();
        }

        void StepFlight(Flight flight, float dt)
        {
            float passed = MathF.Min(flight.Passed + dt, flight.Seconds);
            Vec3 from = _sim.Position, to = flight.At(passed);
            if (!TryFly(from, ref to))
            {
                EndFlight(flight);
                return;
            }

            flight.Passed = passed;
            _sim.Position = to;
            if (IsLandingPlace(to))
                flight.Safe = to;
            if (passed >= flight.Seconds)
                EndFlight(flight);
        }

        /// <summary>Whether the way there is free. Ground a little above it lifts the feet onto it.</summary>
        bool TryFly(Vec3 from, ref Vec3 to)
        {
            if (_character.Playfield?.WorldAccess.Instance is not { } world || CrossesLockedDoor(from, to, note: false))
                return false;

            Vector3 body = new(from.X, from.Y + FlightBodyHeight, from.Z);
            Vector3 next = new(to.X, to.Y + FlightBodyHeight, to.Z);
            // Surfaces have one side: from behind, a wall or the floor overhead is found only on the way back.
            if (world.TrySphereCast(body, next, FlightBodyRadius, out _, out _) || world.TryLineCast(next, body, out _, out _))
                return false;

            if (!world.TryRaycastDown(next, FlightBodyHeight, out Vector3 ground))
                return true;
            if (ground.y - to.Y >= FlightDeflectionMeters)
                return false;
            to = new Vec3(to.X, ground.yf, to.Z);
            return true;
        }

        /// <summary>The body is the movement rules' again, falling from where the flight ended.</summary>
        void EndFlight(Flight flight)
        {
            _flight = null;
            if (!IsLandingPlace(_sim.Position))
                _sim.Position = flight.Safe;
            _sim.Halt();
            _sim.LandNow(_sim.Position.Y);
            if (_sim.FallingEnabled)
                _sim.BeginFalling();
            Vector3 at = ToVector3(_sim.Position);
            // EXPLOIT guard: the way through the air is no way the client may save up or make up for.
            _catchUpDue = false;
            ResetMoveBudget(at, DateTime.UtcNow);
            NoteSupport(at.yf);
        }

        /// <summary>
        /// Dead in the air: the body lies on the ground below, where its corpse can be reached.
        /// </summary>
        internal void DropFromFlight()
        {
            if (_flight is not { } flight)
                return;
            Vec3 over = IsLandingPlace(_sim.Position) ? _sim.Position : flight.Safe;
            Warp(TryFindGroundBelow(over, out Vector3 ground) ? ground : ToVector3(over));
            AnnouncePlace();
        }

        /// <summary>Whether a character that comes down here has ground to stand on, and an NPC ground it can walk.</summary>
        bool IsLandingPlace(Vec3 at)
        {
            if (!TryFindGroundBelow(at, out Vector3 ground))
                return false;
            return IsPlayer || _character.Playfield?.Pathfinder is not { } finder
                || finder.TrySnap(new System.Numerics.Vector3(ground.xf, ground.yf, ground.zf), FlightWalkableMeters, out _);
        }

        /// <summary>For those who do not draw the character from snapshots: it stands here.</summary>
        void AnnouncePlace()
        {
            if (_character is Player player)
            {
                if (player.Playfield is { } playfield)
                    Inventory.ItemUseFunctions.AnnounceArrival(player, playfield, player.Position);
            }
            else
                NpcFollowTarget.AnnounceStop(_character, _character.Position);
        }
    }
}
