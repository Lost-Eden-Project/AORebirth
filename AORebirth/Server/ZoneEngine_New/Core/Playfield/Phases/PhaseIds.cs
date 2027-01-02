namespace ZoneEngine_New.Core.Playfield.Phases
{
    /// <summary>
    /// The ids of a playfield's phases (PlayfieldRules.json Split): the further copies of a crowded playfield that
    /// players are moved between without a loading screen. The playfield itself is phase 1 and keeps its own id; phase n
    /// has <see cref="First"/> + (n - 1) * 0x10000 + playfield, the block below the player market's copies
    /// (<see cref="PlayerShops.PlayerMarkets.FirstCopy"/>), which the dungeon ranges stop short of. The id alone says what
    /// to build, so a zone swap builds the same phases again.
    /// <para>
    /// A phase is never told to a client, and never stored: a character in one is saved on the playfield itself
    /// (<see cref="Playfield.PlaceId"/>).
    /// </para>
    /// </summary>
    public static class PhaseIds
    {
        public const int First = 0x7B000000;

        /// <summary>The most phases a playfield can have, the playfield itself included.</summary>
        public const int MostPhases = 0x100;

        public static bool IsPhase(int playfieldId) => playfieldId >= First && playfieldId < PlayerShops.PlayerMarkets.FirstCopy;

        /// <summary>The id of phase <paramref name="number"/> of <paramref name="playfield"/>; phase 1 is the playfield itself.</summary>
        public static bool TryCreate(int playfield, int number, out int phaseId)
        {
            phaseId = 0;
            if (playfield is <= 0 or > 0xFFFF || number is < 1 or > MostPhases)
                return false;
            phaseId = number == 1 ? playfield : First + ((number - 1) << 16) + playfield;
            return true;
        }

        /// <summary>The playfield a further phase is one of, and its number (2 up). False for any other id.</summary>
        public static bool TryDecode(int phaseId, out int playfield, out int number)
        {
            playfield = 0;
            number = 0;
            if (!IsPhase(phaseId))
                return false;
            int low = phaseId - First;
            playfield = low & 0xFFFF;
            number = (low >> 16) + 1;
            return playfield > 0 && number >= 2;
        }

        /// <summary>The playfield <paramref name="playfieldId"/> is a phase of; any other id as it is.</summary>
        public static int PlaceOf(int playfieldId) => TryDecode(playfieldId, out int playfield, out _) ? playfield : playfieldId;

        /// <summary>The phase's number: 1 for an id that is not a further phase.</summary>
        public static int NumberOf(int playfieldId) => TryDecode(playfieldId, out _, out int number) ? number : 1;
    }
}
