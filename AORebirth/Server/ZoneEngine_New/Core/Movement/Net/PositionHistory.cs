namespace ZoneEngine_New.Core.Movement.Net
{
    using LostEden.Protocol.Netcode;

    /// <summary>Where a character was during the last second or so, by the server's clock. A ring: the oldest place gives way.</summary>
    public sealed class PositionHistory
    {
        const int Length = 48;

        /// <summary>Two places further apart in time than this are not one walk: the character stood at the first until the second.</summary>
        const int WalkGapMs = 120;

        readonly (uint Time, float X, float Y, float Z)[] _places = new (uint, float, float, float)[Length];
        int _next;
        int _count;

        /// <summary>A place later than the ones before it. One no later than the newest replaces it.</summary>
        public void Note(uint time, float x, float y, float z)
        {
            if (_count > 0)
            {
                ref (uint Time, float X, float Y, float Z) newest = ref _places[(_next + Length - 1) % Length];
                if (newest.X == x && newest.Y == y && newest.Z == z)
                    return;
                if (!MovementNetcode.IsAfter(time, newest.Time))
                {
                    newest = (newest.Time, x, y, z);
                    return;
                }
            }

            _places[_next] = (time, x, y, z);
            _next = (_next + 1) % Length;
            if (_count < Length)
                _count++;
        }

        /// <summary>
        /// Where it was at <paramref name="time"/>. False when that is after its newest place, where it still is, or before
        /// anything known of it.
        /// </summary>
        public bool TryGet(uint time, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            (uint Time, float X, float Y, float Z) after = default;
            for (int i = 0; i < _count; i++)
            {
                (uint Time, float X, float Y, float Z) place = _places[(_next + Length - 1 - i) % Length];
                if (!MovementNetcode.IsAfter(place.Time, time))
                {
                    if (i == 0)
                        return false;
                    int gap = MovementNetcode.Difference(after.Time, place.Time);
                    int into = MovementNetcode.Difference(time, place.Time);
                    float part = gap <= 0 ? 0f : gap <= WalkGapMs ? into / (float)gap : 0f;
                    x = place.X + ((after.X - place.X) * part);
                    y = place.Y + ((after.Y - place.Y) * part);
                    z = place.Z + ((after.Z - place.Z) * part);
                    return true;
                }

                after = place;
            }

            return false;
        }
    }
}
