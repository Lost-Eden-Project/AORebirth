namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;

    using AODB.Common.RDBObjects;

    using ZoneEngine_New.Core.Entities;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    public static class WallZoneLandingResolver
    {
        /// <summary>
        /// A destination line shorter than this is a landing point, and its own height is the landing height: the
        /// Shadowlands stack zones over each other (4872 Adonis at Y 113 drops into 4873 Adonis Abyss's water, whose
        /// line sits at Y 102), so the height the character left at is wrong there. Longer lines are zone edges whose
        /// two end heights say nothing about the terrain between them (655/670: a blend lands 16-31 units underground),
        /// so a crossing there keeps the character's own height, which neighbouring edges share.
        /// </summary>
        public const float PointLineMaxLength = 20f;

        public static bool TryResolve(
            DestinationsCatalog destinations,
            ZoneTriggerVolume wall,
            float factor,
            Vector3 currentPosition,
            out int destPlayfieldId,
            out Vector3 landing)
        {
            destPlayfieldId = wall.DestPlayfieldId;
            landing = currentPosition;
            if (destPlayfieldId <= 0)
                return false;

            if (!destinations.TryGetDestination(destPlayfieldId, wall.DestIndex, out PlayfieldDestination? dest)
                || dest == null)
                dest = wall.BorderBack;
            if (dest == null)
                return false;

            // The factor is how far along this side's segment (A to B) the crossing was. The other side's line is
            // usually that playfield's own wall segment, wound the other way (655 (200,204)->(2763,193) lands on 670
            // (2772,4520)->(231,4528)): when the two run opposite, the same spot is the same distance from the far end.
            float sourceX = wall.SegBx - wall.SegAx;
            float sourceZ = wall.SegBz - wall.SegAz;
            if ((sourceX * (dest.EndX - dest.StartX)) + (sourceZ * (dest.EndZ - dest.StartZ)) < 0f)
                factor = 1f - factor;

            float newX = ((dest.EndX - dest.StartX) * factor) + dest.StartX;
            float newZ = ((dest.EndZ - dest.StartZ) * factor) + dest.StartZ;
            float dist = MathF.Sqrt(
                ((dest.EndX - dest.StartX) * (dest.EndX - dest.StartX))
                + ((dest.EndZ - dest.StartZ) * (dest.EndZ - dest.StartZ)));
            if (dist > 1e-4f)
            {
                float headX = (dest.EndX - dest.StartX) / dist;
                float headZ = (dest.EndZ - dest.StartZ) / dist;
                newX -= headZ * 8f;
                newZ += headX * 8f;
            }

            float newY = dist < PointLineMaxLength
                ? ((dest.EndY - dest.StartY) * factor) + dest.StartY
                : (float)currentPosition.y;
            landing = new Vector3(newX, newY, newZ);
            return true;
        }

        /// <summary>
        /// The landing line of a border whose own line number the destination playfield does not have: the destination's
        /// wall segment that leads back over the same border. The source playfield's destination line along the crossed
        /// segment is where that segment lands, so its number names the segment. Wherever retail's line does exist it is
        /// this same segment. Null when the two playfields do not pair up.
        /// </summary>
        internal static PlayfieldDestination? FindBorderBack(
            DestinationsCatalog destinations, int sourcePlayfieldId, PlayfieldWall a, PlayfieldWall b, PlayfieldWalls? destinationWalls)
        {
            if (destinationWalls?.WallGroups == null)
                return null;

            for (int number = 1; number <= byte.MaxValue; number++)
            {
                if (!destinations.TryGetDestination(sourcePlayfieldId, (byte)number, out PlayfieldDestination? own) || own == null)
                    continue;
                if (!(Meets(own.StartX, own.StartZ, a) && Meets(own.EndX, own.EndZ, b))
                    && !(Meets(own.StartX, own.StartZ, b) && Meets(own.EndX, own.EndZ, a)))
                    continue;

                foreach (PlayfieldWallGroup group in destinationWalls.WallGroups)
                {
                    int count = group?.Walls?.Count ?? 0;
                    for (int i = 0; count >= 2 && i < count; i++)
                    {
                        PlayfieldWall start = group!.Walls[i];
                        PlayfieldWall end = group.Walls[(i + 1) % count];
                        if (end.DestinationPlayfield == sourcePlayfieldId && end.DestinationIndex == number)
                            return new PlayfieldDestination
                            {
                                StartX = start.X, StartY = start.Y, StartZ = start.Z,
                                EndX = end.X, EndY = end.Y, EndZ = end.Z
                            };
                    }
                }
            }

            return null;

            static bool Meets(float x, float z, PlayfieldWall wall) => MathF.Abs(x - wall.X) < 1f && MathF.Abs(z - wall.Z) < 1f;
        }
    }
}
