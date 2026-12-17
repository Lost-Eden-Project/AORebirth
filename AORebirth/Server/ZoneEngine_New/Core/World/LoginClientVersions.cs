namespace ZoneEngine_New.Core.World
{
    using System.Collections.Concurrent;

    /// <summary>
    /// The version string each character's client sent at login, as World passes it to this zone's handoff
    /// (<c>AdmitClient.client_version</c>), for modules to read through <c>SessionInfo.ClientVersion</c> (module API 1.24).
    /// Keyed by character, not connection: the zone only learns it at a login handoff, so a character who reached this zone
    /// another way (a zone swap's transfer) has none until their next login. One entry per character that logged in here,
    /// replaced at each login. Thread-safe.
    /// </summary>
    internal static class LoginClientVersions
    {
        static readonly ConcurrentDictionary<int, string> Versions = new();

        /// <summary>World is handing <paramref name="characterId"/> to this zone at login with this version string.</summary>
        public static void Remember(int characterId, string? clientVersion)
        {
            if (characterId <= 0)
                return;
            string version = (clientVersion ?? string.Empty).TrimEnd('\0');
            if (version.Length == 0)
                Versions.TryRemove(characterId, out _);
            else
                Versions[characterId] = version;
        }

        /// <summary>The version string from the character's last login here, or empty when this zone never saw one.</summary>
        public static string For(int characterId)
            => Versions.TryGetValue(characterId, out string? version) ? version : string.Empty;
    }
}
