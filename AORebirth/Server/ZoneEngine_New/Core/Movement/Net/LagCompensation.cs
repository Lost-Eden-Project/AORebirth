namespace ZoneEngine_New.Core.Movement.Net
{
    using System;

    using LostEden.Protocol.Netcode;

    using ZoneEngine_New.Core.Entities;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Whether a target is within a player's reach. What the player sees is a little old: the target was there a moment
    /// ago, and has moved on since on the server. An attack that would have reached the target where the player's client
    /// was drawing it counts, within narrow bounds, so that a player far from the server can still hit someone running.
    /// </summary>
    /// <remarks>
    /// EXPLOIT bounds. The client says which moment it is drawing, so the look back is limited in time
    /// (Gameplay.json movement.lagCompensationMs) and to <see cref="MostMeters"/> from where the target is: the most a lie
    /// can win. It only ever adds reach for the attacker's own range and sight; what hits, for how much and how often is
    /// not touched, and an NPC never gets it.
    /// </remarks>
    internal static class LagCompensation
    {
        internal const double MostMeters = 3.0;

        /// <param name="wholeMeters">The distance counts in whole metres, as a nano's range does.</param>
        /// <param name="tooFar">With false: it failed for distance where the target stands now, not for sight.</param>
        internal static bool Reaches(Character attacker, Character target, double range, out bool tooFar, bool wholeMeters = false)
        {
            Vector3 at = target.Position;
            tooFar = !IsWithin(attacker, target, at, range, wholeMeters);
            if (!tooFar && attacker.HasLineOfSightTo(target))
                return true;
            if (!TryGetSeenPlace(attacker, target, at, out Vector3 seen)
                || !IsWithin(attacker, target, seen, range, wholeMeters) || !attacker.HasLineOfSightTo(target, seen))
                return false;
            attacker.Playfield?.Movement?.Metrics.PastReach();
            tooFar = false;
            return true;
        }

        static bool IsWithin(Character attacker, Character target, Vector3 at, double range, bool wholeMeters)
        {
            double distance = attacker.GetEdgeDistanceTo(target, at);
            return (wholeMeters ? Math.Floor(distance) : distance) <= range;
        }

        static bool TryGetSeenPlace(Character attacker, Character target, Vector3 at, out Vector3 seen)
        {
            seen = at;
            if (attacker is not Player { Movement: { } link } || ReferenceEquals(attacker, target)
                || !ReferenceEquals(attacker.Playfield, target.Playfield) || target.Motor.History is not { } history
                || !link.TryGetViewTime(out uint view))
                return false;
            PlayfieldMovement playfield = link.Playfield;
            uint now = playfield.ServerTime;
            uint earliest = unchecked(now - (uint)playfield.LagCompensationMs);
            if (MovementNetcode.IsAfter(earliest, view))
                view = earliest;
            if (!MovementNetcode.IsAfter(now, view) || !history.TryGet(view, out float x, out float y, out float z))
                return false;
            double dx = x - at.x, dy = y - at.y, dz = z - at.z;
            if ((dx * dx) + (dy * dy) + (dz * dz) > MostMeters * MostMeters)
                return false;
            seen = new Vector3(x, y, z);
            return true;
        }
    }
}
