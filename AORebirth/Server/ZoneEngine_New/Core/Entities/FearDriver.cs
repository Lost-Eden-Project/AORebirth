namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Generic;

    using AORebirth.World.Pathfinding;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Movement;

    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// What a character does while Fear (53121: Terrified 280868, the Alien Mine's Fear 287854) runs on it. As retail
    /// (capture 2026-12-11, Vortexx): StopMovingCmd, then FollowTarget paths, a new one every second or two, 3 to 23 m long
    /// and in any direction, until the nano ends. Players and monsters alike; it neither attacks, casts nor uses items.
    /// <para>
    /// EXPLOIT guard: every leg is a navmesh route from where the character stands, so fear never carries it through a wall
    /// or a locked door, nor down a ledge. Without a route it stands still.
    /// </para>
    /// </summary>
    public sealed class FearDriver
    {
        public const float LegRadius = 15f;
        public const float MinLegMeters = 3f;

        /// <summary>A leg around walls is cut here; a new one replaces it long before its end.</summary>
        public const float MaxLegMeters = 25f;

        const double MinLegSeconds = 1.0;
        const double MaxLegSeconds = 2.0;
        const int PickAttempts = 6;

        /// <summary>What retail's server sends for a player, and what a client stops the character for (n3Command_t).</summary>
        const int PlayerVerification = 2;

        readonly Character _character;
        readonly List<NVector3> _route = new();
        readonly List<Vector3> _leg = new();

        DateTime _nextLegUtc;
        bool _announced;

        internal FearDriver(Character character) => _character = character;

        /// <summary>From the first tick under fear to the first one after it.</summary>
        public bool Running { get; private set; }

        internal void Tick(DateTime nowUtc)
        {
            if (!_character.IsFeared || _character.IsDead)
            {
                if (Running)
                    End();
                return;
            }

            if (!Running)
                Begin(nowUtc);

            if (!CanRun())
            {
                StopRunning();
                return;
            }

            if (nowUtc < _nextLegUtc)
                return;
            _nextLegUtc = nowUtc.AddSeconds(MinLegSeconds + (Random.Shared.NextDouble() * (MaxLegSeconds - MinLegSeconds)));
            RunLeg();
        }

        void Begin(DateTime nowUtc)
        {
            Running = true;
            _nextLegUtc = nowUtc;
            (_character as NpcCharacter)?.Brain?.YieldBody();
            _character.Motor.EndFollow();
            _character.Motor.StandUp(fromAnyPose: true);
            _character.Motor.StopForRoot();
            _character.Cell?.Announce(new StopMovingCmdMessage
            {
                Identity = _character.Identity,
                Unknown = 0,
                Verification = _character.IsPlayer ? PlayerVerification : StopMovingCmdMessage.Verified
            });
            // Observers may still show the run it was on until the first leg comes.
            NpcFollowTarget.AnnounceStop(_character, _character.Position);
        }

        /// <summary>A root or stun holds it in place, a flyer has no ground to run on, and a knockback carries it.</summary>
        bool CanRun()
            => !_character.IsRooted && _character is not NpcCharacter { IsImmobile: true }
                && _character.Motor.State != MovementState.Fly && !_character.Motor.IsKnockedBack;

        void RunLeg()
        {
            if (!TryPickLeg())
                return;

            if (_character.Motor.HasPath)
                _character.Motor.ReplacePath(_leg);
            else
                _character.Motor.SetPath(_leg);
            _announced = true;
            NpcFollowTarget.AnnounceCoordinatePath(_character, _character.Position, _leg);
        }

        bool TryPickLeg()
        {
            if (_character.Playfield is not { Pathfinder: { } finder } playfield)
                return false;

            Vector3 at = _character.Position;
            if (playfield.TrySnapFeetToFloor(at, out Vector3 floor))
                at = floor;
            var from = new NVector3((float)at.x, (float)at.y, (float)at.z);
            for (int i = 0; i < PickAttempts; i++)
            {
                if (!finder.TryFindRandomPointWithin(from, LegRadius, Random.Shared, out NVector3 to))
                    return false;
                if (Flat(from, to) < MinLegMeters
                    || !PathDiag.TryFindPath(finder, from, to, _route, PathDiag.Motor) || finder.LastDropHops > 0)
                    continue;
                CutRoute(from);
                return true;
            }

            return false;
        }

        /// <summary>The route's first <see cref="MaxLegMeters"/>, in no more points than a client reads after the start.</summary>
        void CutRoute(NVector3 from)
        {
            _leg.Clear();
            float left = MaxLegMeters;
            for (int i = 0; i < _route.Count && _leg.Count < FollowTargetMessage.MaxWaypoints - 1; i++)
            {
                NVector3 to = _route[i];
                float length = Flat(from, to);
                if (length >= left)
                {
                    NVector3 cut = NVector3.Lerp(from, to, left / length);
                    _leg.Add(new Vector3(cut.X, cut.Y, cut.Z));
                    return;
                }

                left -= length;
                _leg.Add(new Vector3(to.X, to.Y, to.Z));
                from = to;
            }
        }

        void StopRunning()
        {
            if (!_announced)
                return;
            _announced = false;
            _character.Motor.ClearPath();
            NpcFollowTarget.AnnounceStop(_character, _character.Position);
        }

        void End()
        {
            Running = false;
            if (_character.IsDead)
            {
                _announced = false;
                _character.Motor.ClearPath();
                return;
            }

            StopRunning();
            if (_character is Player { IsMindControlled: false } player)
                player.Motor.ReturnControls();
        }

        static float Flat(NVector3 from, NVector3 to)
        {
            float dx = from.X - to.X;
            float dz = from.Z - to.Z;
            return MathF.Sqrt((dx * dx) + (dz * dz));
        }
    }
}
