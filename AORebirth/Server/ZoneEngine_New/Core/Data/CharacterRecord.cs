namespace ZoneEngine_New.Core.Data
{
    /// <summary>
    /// Minimal characters-row projection for zone login (no schema changes).
    /// Built once by the repository and never mutated afterwards.
    /// </summary>
    public sealed record CharacterRecord
    {
        public int Id { get; init; }

        public string? Name { get; init; }

        public string? FirstName { get; init; }

        public string? LastName { get; init; }

        public int Playfield { get; init; }

        public float X { get; init; }

        public float Y { get; init; }

        public float Z { get; init; }

        public float HeadingW { get; init; }

        public float HeadingX { get; init; }

        public float HeadingY { get; init; }

        public float HeadingZ { get; init; }

        /// <summary>The owning account's login.AccountFlags; the character's AccountFlags stat is set from it.</summary>
        public int AccountFlags { get; init; }

        /// <summary>The owning account's account_gm_roles rows (role names), as stored.</summary>
        public System.Collections.Generic.IReadOnlyList<string> Roles { get; init; } = System.Array.Empty<string>();

        /// <summary>
        /// <see cref="Roles"/> resolved against Config/GmRoles.json by CharacterHydrationService; the player's
        /// <c>Access</c> and GmLevel stat are set from it.
        /// </summary>
        public AORebirth.Core.Security.StaffAccess Access { get; init; } = AORebirth.Core.Security.StaffAccess.None;

        /// <summary>The login (<c>IZoneSession.LoginKey</c>) that entered the account's GM PIN, when it is this one; else null.</summary>
        public string? StaffUnlockedLogin { get; init; }

        /// <summary>The highest GM level among the account's roles; the character's GmLevel stat.</summary>
        public int GmLevel => Access.GmLevel;
    }
}
