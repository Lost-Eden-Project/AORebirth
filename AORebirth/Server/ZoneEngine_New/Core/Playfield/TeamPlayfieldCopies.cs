namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Teams;

    /// <summary>
    /// Private copies of an ordinary playfield (PlayfieldRules.json Copies): live put each team entering Alappaa (4336)
    /// through Penumbra's terminal into a Playfield2 copy of its own. A copy's id carries the playfield it copies and a
    /// slot: <see cref="First"/> + slot * 0x10000 + playfield, the block below the city insides
    /// (<see cref="Cities.CityInsides.FirstPlayfield"/>), which the dungeon ranges stop short of. The id alone says what
    /// to build, so a login inside a copy after a restart builds it again (fresh).
    /// <para>
    /// Which team holds which copy lives in this zone process only (no table): a team keeps its copy while the team
    /// exists, and a slot whose copy is not loaded and has not been entered for <see cref="ReclaimAfter"/> goes to the
    /// next team that needs one. Several zone processes do not share it.
    /// </para>
    /// </summary>
    public static class TeamPlayfieldCopies
    {
        /// <summary>First team copy id.</summary>
        public const int First = 0x7D000000;

        /// <summary>Slots per playfield: 1..255 (bits 16-23).</summary>
        public const int MaxSlot = 0xFF;

        /// <summary>
        /// How long a team's claim on a copy that is not loaded is kept for that team alone: covers a copy still being
        /// built for its first entrant, after which the playfield is loaded and the claim holds anyway.
        /// </summary>
        public static readonly TimeSpan ReclaimAfter = TimeSpan.FromMinutes(2);

        sealed class Claim(int teamId, int resource, int copyId)
        {
            public int TeamId { get; } = teamId;
            public int Resource { get; } = resource;
            public int CopyId { get; } = copyId;
            public DateTime LastEntryUtc;
        }

        static readonly object s_sync = new();
        static readonly Dictionary<(int Team, int Resource), Claim> s_byTeam = new();
        static readonly Dictionary<int, Claim> s_byCopy = new();

        public static bool IsTeamCopy(int playfieldId) => playfieldId >= First && playfieldId < Cities.CityInsides.FirstPlayfield;

        /// <summary>
        /// The holder a character's own copy is claimed under: the character, negated, so it never equals a team id (always
        /// positive) and a character never holds a team's claim or the reverse.
        /// </summary>
        public static int SoloHolder(int characterId) => -characterId;

        /// <summary>
        /// Who <paramref name="player"/> enters a copy as: the holder whose copy it is. 0 when <paramref name="per"/> asks a
        /// team and the player is in none. Team ids are handed out a raid's worth apart (<see cref="TeamService"/>, and the
        /// world server's), so a raid team's id plus its number is no other team's.
        /// </summary>
        public static int HolderFor(Player player, TeamService? teams, PlayfieldCopyHolder per)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (per == PlayfieldCopyHolder.Character)
                return SoloHolder(player.Identity.Instance);
            if (teams == null || !teams.TryGetTeamSeat(player, out int teamId, out int raidGroup))
                return per == PlayfieldCopyHolder.TeamOrCharacter ? SoloHolder(player.Identity.Instance) : 0;
            return per == PlayfieldCopyHolder.RaidTeam ? teamId + Math.Max(raidGroup, 0) : teamId;
        }

        public static bool TryCreate(int resourcePlayfieldId, int slot, out int copyId)
        {
            copyId = 0;
            if (resourcePlayfieldId <= 0 || resourcePlayfieldId > 0xFFFF || slot < 1 || slot > MaxSlot)
                return false;
            copyId = First + (slot << 16) + resourcePlayfieldId;
            return true;
        }

        /// <summary>The playfield a team copy copies, and its slot.</summary>
        public static bool TryDecode(int copyId, out int resourcePlayfieldId, out int slot)
        {
            resourcePlayfieldId = 0;
            slot = 0;
            if (!IsTeamCopy(copyId))
                return false;
            int low = copyId - First;
            resourcePlayfieldId = low & 0xFFFF;
            slot = low >> 16;
            return resourcePlayfieldId > 0 && slot is >= 1 and <= MaxSlot;
        }

        /// <summary>
        /// The copy of <paramref name="resourcePlayfieldId"/> that team <paramref name="teamId"/> enters: the one it already
        /// holds, else the lowest free slot. A slot is taken while its copy is loaded (<paramref name="isLoaded"/>) or its
        /// claim was entered within <see cref="ReclaimAfter"/>. False when <paramref name="maxCopies"/> copies are taken.
        /// </summary>
        public static bool TryEnter(int teamId, int resourcePlayfieldId, int maxCopies, Func<int, bool> isLoaded, DateTime nowUtc,
            out int copyId)
        {
            ArgumentNullException.ThrowIfNull(isLoaded);
            copyId = 0;
            if (teamId == 0 || resourcePlayfieldId <= 0 || resourcePlayfieldId > 0xFFFF)
                return false;

            lock (s_sync)
            {
                if (s_byTeam.TryGetValue((teamId, resourcePlayfieldId), out Claim? held))
                {
                    held.LastEntryUtc = nowUtc;
                    copyId = held.CopyId;
                    return true;
                }

                int taken = 0;
                int free = 0;
                int limit = Math.Clamp(maxCopies, 1, MaxSlot);
                for (int slot = 1; slot <= MaxSlot; slot++)
                {
                    TryCreate(resourcePlayfieldId, slot, out int candidate);
                    bool claimed = s_byCopy.TryGetValue(candidate, out Claim? claim) && nowUtc - claim.LastEntryUtc < ReclaimAfter;
                    if (claimed || isLoaded(candidate))
                        taken++;
                    else if (free == 0)
                        free = candidate;
                }

                if (taken >= limit || free == 0)
                    return false;

                if (s_byCopy.Remove(free, out Claim? stale))
                    s_byTeam.Remove((stale.TeamId, stale.Resource));
                var entry = new Claim(teamId, resourcePlayfieldId, free) { LastEntryUtc = nowUtc };
                s_byTeam[(teamId, resourcePlayfieldId)] = entry;
                s_byCopy[free] = entry;
                copyId = free;
                return true;
            }
        }

        /// <summary>
        /// A copy nobody here holds (built again by a login after a restart) goes to <paramref name="teamId"/> when that team
        /// holds no other copy of the playfield. True when the team holds <paramref name="copyId"/> afterwards.
        /// </summary>
        public static bool TryAdopt(int teamId, int copyId, DateTime nowUtc)
        {
            if (teamId == 0 || !TryDecode(copyId, out int resource, out _))
                return false;

            lock (s_sync)
            {
                if (s_byCopy.TryGetValue(copyId, out Claim? holder))
                    return holder.TeamId == teamId;
                if (s_byTeam.ContainsKey((teamId, resource)))
                    return false;

                var entry = new Claim(teamId, resource, copyId) { LastEntryUtc = nowUtc };
                s_byTeam[(teamId, resource)] = entry;
                s_byCopy[copyId] = entry;
                return true;
            }
        }

        /// <summary>The copy of <paramref name="resourcePlayfieldId"/> that <paramref name="holder"/> has in this process; 0 when none.</summary>
        public static int CopyOf(int holder, int resourcePlayfieldId)
        {
            lock (s_sync)
                return s_byTeam.TryGetValue((holder, resourcePlayfieldId), out Claim? claim) ? claim.CopyId : 0;
        }

        /// <summary>
        /// Gives <paramref name="copyId"/> to <paramref name="holder"/>: a raid that broke up goes on as a new team
        /// (<see cref="RaidLockGuard"/>). False when it is not <paramref name="from"/>'s any more (two at the door at once),
        /// or the new holder has another copy of the playfield, loaded or being built.
        /// </summary>
        public static bool TryHandOver(int copyId, int from, int holder, Func<int, bool> isLoaded, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(isLoaded);
            if (holder == 0 || !TryDecode(copyId, out int resource, out _))
                return false;

            lock (s_sync)
            {
                if ((s_byCopy.TryGetValue(copyId, out Claim? held) ? held.TeamId : 0) != from)
                    return false;
                if (s_byTeam.TryGetValue((holder, resource), out Claim? other) && other.CopyId != copyId)
                {
                    if (nowUtc - other.LastEntryUtc < ReclaimAfter || isLoaded(other.CopyId))
                        return false;
                    s_byCopy.Remove(other.CopyId);
                }

                s_byTeam.Remove((from, resource));
                var entry = new Claim(holder, resource, copyId) { LastEntryUtc = nowUtc };
                s_byTeam[(holder, resource)] = entry;
                s_byCopy[copyId] = entry;
                return true;
            }
        }

        /// <summary>The team holding <paramref name="copyId"/> in this process; 0 when none does.</summary>
        public static int HolderOf(int copyId)
        {
            lock (s_sync)
                return s_byCopy.TryGetValue(copyId, out Claim? claim) ? claim.TeamId : 0;
        }

        /// <summary>Tests: forgets every claim.</summary>
        internal static void Reset()
        {
            lock (s_sync)
            {
                s_byTeam.Clear();
                s_byCopy.Clear();
            }
        }
    }
}
