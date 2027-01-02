namespace ZoneEngine_New.Core.Movement
{
    using System;

    using N3Lite;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// KnockBack (53230) <c>[metres, radius, centiseconds]</c>: throws a character away from whoever did it, metres long and
    /// down again after that time (<see cref="CharacterMotor.KnockBack"/>). Measured in the stock client: of the line between the
    /// two, metres long, only the level part counts (Might of Madness 286003 [40, 0, 400] moved its target by
    /// (7.7, -4.3, -39.0)).
    /// <para>
    /// With a radius it throws everyone that near (<see cref="IsCaught"/>; Cast Aside 285196 [30, 12, 200]). Metres of -1 is
    /// read as a pull, all the way to whoever did it: every nano that has it is named for one (Clarion Call 301153,
    /// Grasped! 303335, The First Sun 304852). No capture of a pull has been seen.
    /// </para>
    /// <para>
    /// Checked against live captures (The Collector 2026-12-17, 52 throws): the heights in the air, the landing places, a second
    /// throw in the air and the moments the altars took a shade all agree.
    /// </para>
    /// </summary>
    internal static class Knockback
    {
        /// <summary>Longer than any in the game's data (Laser Targetting Designator 259783, 12 s).</summary>
        const float MostSeconds = 15f;

        internal static bool Execute(Character target, Character? source, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int meters) || !spell.TryReadInt(1, out int radius)
                || !spell.TryReadInt(2, out int centiseconds) || meters == 0 || centiseconds <= 0)
                return false;

            float seconds = MathF.Min(centiseconds / 100f, MostSeconds);
            if (radius <= 0)
            {
                Throw(target, source ?? target, meters, seconds);
                return true;
            }

            Character caster = source ?? target;
            if (target.Playfield is not { } playfield || playfield.GetService<DynelRegistry>() is not { } registry)
                return false;
            foreach (Dynel dynel in registry.Dynels())
            {
                if (dynel is Character candidate && !candidate.IsDead && !ReferenceEquals(candidate, target)
                    && ReferenceEquals(candidate.Playfield, playfield) && target.Distance3D(candidate) <= radius
                    && IsCaught(caster, candidate) && target.HasLineOfSightTo(candidate))
                    Throw(candidate, target, meters, seconds);
            }

            return true;
        }

        /// <summary>
        /// An NPC's area throws the NPCs around it as well as its enemies: The Collector's Cast Aside threw its own shades with
        /// the players on live, up to six at once. EXPLOIT guard: a player's or a pet's catches only what a hostile area of
        /// theirs would, so nobody throws the people who may not be attacked.
        /// </summary>
        static bool IsCaught(Character caster, Character candidate)
            => NanoCastFunctions.IsCaughtByHostileArea(caster, candidate)
                || (caster is NpcCharacter { PetOwner: null } && candidate is NpcCharacter { PetOwner: null });

        static void Throw(Character target, Character from, int meters, float seconds)
        {
            if (!CanBeThrown(target))
                return;

            (float x, float z) = Offset(target, from, meters);
            target.Motor.KnockBack(x, z, seconds);
        }

        static bool CanBeThrown(Character target) => target switch
        {
            { IsDead: true } or { Playfield: null } or { IsPhasing: true } => false,
            NpcCharacter npc => npc is { Attackable: true, IsImmobile: false } && npc.Brain is not { IsEvading: true },
            Player player => player.Session is not { IsTransferring: true },
            _ => true
        };

        static (float X, float Z) Offset(Character target, Character from, int meters)
        {
            Vector3 at = target.Position, origin = from.Position;
            double dx = at.x - origin.x, dy = at.y - origin.y, dz = at.z - origin.z;
            bool apart = ReferenceEquals(from.Playfield, target.Playfield);
            if (meters < 0)
                return apart ? ((float)-dx, (float)-dz) : (0f, 0f);

            double length = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            if (apart && length > 0.01)
                return ((float)(dx / length * meters), (float)(dz / length * meters));

            // Nobody else did it (a pool of magma it walked into): back the way it came.
            float yaw = target.Motor.YawRadians;
            return (-MathF.Sin(yaw) * meters, -MathF.Cos(yaw) * meters);
        }
    }
}
