namespace AORebirth.World.Collision
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    /// <summary>
    /// Picks a dungeon room cell. A point belongs to the room on its own floor: a placed room's box is a floor
    /// separation tall from that room's own base, so a lower floor's box reaches up into the next floor, and of the
    /// boxes holding a point the one based highest (nearest below it) wins. Nested rooms on one base: smallest
    /// containing AABB wins; otherwise nearest.
    /// </summary>
    public static class DungeonRoomCellResolver
    {
        /// <summary>Bases closer than this are the same floor (float noise), so volume decides between them.</summary>
        const float SameBaseTolerance = 0.01f;

        /// <summary>
        /// Rooms based less than this apart can be one floor when the point is on the lower one's tiles: a room's own
        /// floor may rise past its neighbours' bases (Herne's room in playfield 4211 is based at 3 and rises to 12, where
        /// its neighbours are based; bug 1010). Generated floors stand far further apart (59 m or more).
        /// </summary>
        const float OneFloorReach = 16f;

        /// <summary>
        /// The room a point with no room history is in. Only boxes on the point's floor count: the box based highest
        /// and any based less than half a floor (half its box height) under it. Of those, the rooms whose own floor
        /// tiles the point stands on (<see cref="DungeonRoomBounds.OnFootprint"/>) come first, so a point on a side
        /// room's floor inside a big hall's box, or on the hall's floor at a neighbour's box edge, is the room it stands
        /// in; then the box based highest, then the smallest. Outside every box, the nearest.
        /// </summary>
        public static int Resolve(IReadOnlyList<DungeonRoomBounds> rooms, Vector3 position)
        {
            ArgumentNullException.ThrowIfNull(rooms);
            if (rooms.Count == 0)
                throw new ArgumentException("Dungeon room list is empty.", nameof(rooms));

            int bestNear = rooms[0].Index;
            float bestDistance = float.MaxValue;
            float topBase = float.MinValue;
            for (int i = 0; i < rooms.Count; i++)
            {
                DungeonRoomBounds room = rooms[i];
                float distance = room.DistanceSquared(position);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestNear = room.Index;
                }

                if (room.Contains(position) && room.Min.Y > topBase)
                    topBase = room.Min.Y;
            }

            if (topBase == float.MinValue)
                return bestNear;

            int bestContain = -1;
            bool bestOnTiles = false;
            float bestBase = float.MinValue;
            float bestVolume = float.MaxValue;
            for (int i = 0; i < rooms.Count; i++)
            {
                DungeonRoomBounds room = rooms[i];
                if (!room.Contains(position))
                    continue;

                bool onTiles = room.OnFootprint(position);
                if (IsFloorBelow(room, topBase, onTiles))
                    continue;

                if (bestOnTiles && !onTiles)
                    continue;

                if (onTiles == bestOnTiles)
                {
                    bool higherFloor = room.Min.Y > bestBase + SameBaseTolerance;
                    bool sameFloor = !higherFloor && room.Min.Y >= bestBase - SameBaseTolerance;
                    if (!higherFloor && !(sameFloor && room.Volume < bestVolume))
                        continue;
                }

                bestOnTiles = onTiles;
                bestBase = room.Min.Y;
                bestVolume = room.Volume;
                bestContain = room.Index;
            }

            return bestContain >= 0 ? bestContain : bestNear;
        }

        /// <summary>
        /// Whether <paramref name="room"/>, whose box holds a point, is a floor below the box based at
        /// <paramref name="topBase"/> that holds it too: based more than half a floor (half its box height) under it, and,
        /// with the point on the room's own tiles, also <see cref="OneFloorReach"/> or more.
        /// </summary>
        public static bool IsFloorBelow(in DungeonRoomBounds room, float topBase, bool onTiles)
            => room.Min.Y < topBase - (0.5f * (room.Max.Y - room.Min.Y))
                && !(onTiles && topBase - room.Min.Y < OneFloorReach);

        /// <summary>
        /// Whether <paramref name="room"/> holds <paramref name="position"/> on its own floor: its box contains the
        /// point and no other box containing the point is based higher, but for a room of the same floor
        /// (<see cref="OneFloorReach"/>) that has no tile there while this one does. A character standing at a floor's height is
        /// inside the lower floor's box too, which must not keep it in that room. A room that knows its floor tiles
        /// also lets go when the point is off its tiles and on another room's on the same floor: an L-shaped hall's box
        /// takes in whole side rooms, and a dynel that walked into one must be in that room, not still in the hall.
        /// Off every room's tiles (a doorway, a wall), the room keeps it.
        /// </summary>
        public static bool HoldsOnFloor(IReadOnlyList<DungeonRoomBounds> rooms, in DungeonRoomBounds room, Vector3 position)
        {
            ArgumentNullException.ThrowIfNull(rooms);
            if (!room.Contains(position))
                return false;

            bool onTiles = room.OnFootprint(position);
            for (int i = 0; i < rooms.Count; i++)
            {
                DungeonRoomBounds other = rooms[i];
                if (other.Index == room.Index || other.Min.Y <= room.Min.Y + SameBaseTolerance || !other.Contains(position))
                    continue;
                if (onTiles && other.HasFootprint && other.Min.Y - room.Min.Y < OneFloorReach && !other.OnFootprint(position))
                    continue;
                return false;
            }

            if (!room.HasFootprint || onTiles)
                return true;

            // A floor below reaching up has its tiles under the point, not at it.
            for (int i = 0; i < rooms.Count; i++)
            {
                DungeonRoomBounds other = rooms[i];
                if (other.Index != room.Index && other.Contains(position) && other.OnFootprint(position)
                    && !IsFloorBelow(other, room.Min.Y, onTiles: true))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Whether <paramref name="room"/> is the only room that can hold <paramref name="position"/>: its box contains
        /// the point and no other box does, apart from a floor below's reaching up. A placed room's box is the bounding
        /// box of an often irregular room (<see cref="DungeonRoomBounds.FromPlaced"/>), a metre past its tiles, so a
        /// hall's box takes in whole side rooms and every box overlaps its neighbours at the walls and doorways. Which of
        /// the rooms holding a point a dynel's cell says is a matter of history: the room it came from keeps it while
        /// that box still holds it, and a spawn takes the box based highest, then the smallest. Rooms on one floor stand
        /// at their templates' own heights (a few metres apart), so a box is a floor below only when its base is more
        /// than half a floor (half this room's box height) under this room's. A decision that needs the room to be
        /// right (which rooms a sight line crosses) asks this instead of <see cref="HoldsOnFloor"/>.
        /// </summary>
        public static bool HoldsAlone(IReadOnlyList<DungeonRoomBounds> rooms, in DungeonRoomBounds room, Vector3 position)
        {
            ArgumentNullException.ThrowIfNull(rooms);
            if (!room.Contains(position))
                return false;

            float floorBelow = room.Min.Y - (0.5f * (room.Max.Y - room.Min.Y));
            for (int i = 0; i < rooms.Count; i++)
            {
                DungeonRoomBounds other = rooms[i];
                if (other.Index == room.Index)
                    continue;
                if (other.Min.Y >= floorBelow && other.Contains(position))
                    return false;
            }

            return true;
        }
    }
}
