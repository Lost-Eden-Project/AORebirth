namespace AORebirth.Modules.Staff
{
    using System.Collections.Generic;
    using System.Threading.Tasks;

    /// <summary>
    /// The GM role definitions (GmRoles.json) and what they can grant (module API 1.25). Safe from any thread, but not during
    /// <see cref="IZoneModule.Initialize"/>. The engine checks only that definitions are valid: who may change what is the
    /// caller's to decide.
    /// </summary>
    public interface IStaffRoles
    {
        /// <summary>The definitions in force. Needs <c>read-gm-roles</c>.</summary>
        StaffRoleDocument Read();

        /// <summary>
        /// Replaces the definitions with <paramref name="json"/>, the whole content of a GmRoles.json. They are checked, saved
        /// where zone, chat and login all read them and where a deploy does not replace them, and applied to everyone in play
        /// in every zone and in chat. Unless the outcome is <see cref="StaffRoleOutcome.Replaced"/> nothing changed. Needs
        /// <c>manage-gm-roles</c>.
        /// </summary>
        /// <param name="json">The definitions.</param>
        /// <param name="expectedVersion">The version they were edited from; null replaces whatever is in force.</param>
        /// <param name="actor">Who changed them, for the server log.</param>
        Task<StaffRoleReplaceResult> Replace(string json, string? expectedVersion, string actor);

        /// <summary>
        /// Reads an account's roles again (by login name; null for every account in play) and applies them to its characters in
        /// play, here and on every other zone instance. Needs <c>manage-gm-roles</c>.
        /// </summary>
        Task<StaffRoleRefreshResult> Refresh(string? account);

        /// <summary>Every GM command registered now, by name, modules' included. Needs <c>read-gm-roles</c>.</summary>
        IReadOnlyList<StaffCommandInfo> Commands();

        /// <summary>
        /// The permissions that are not a command's: the engine's and those modules declare
        /// (<see cref="Commands.ModuleGmCommand.Permissions"/>). Needs <c>read-gm-roles</c>.
        /// </summary>
        IReadOnlyList<StaffActionInfo> Actions();
    }

    /// <summary>
    /// The definitions in force. <paramref name="Json"/> is a GmRoles.json with its schemaVersion and roles, without
    /// comments; <paramref name="Version"/> changes whenever they do.
    /// </summary>
    public sealed record StaffRoleDocument(string Version, string Json);

    public enum StaffRoleOutcome
    {
        /// <summary>Saved and in force.</summary>
        Replaced,

        /// <summary>Not valid; the reason says what is wrong.</summary>
        Rejected,

        /// <summary>The version in force is not the expected one.</summary>
        Stale,

        /// <summary>Another change is running.</summary>
        Busy,

        /// <summary>They could not be saved.</summary>
        Failed
    }

    /// <summary>
    /// What a replacement did. <paramref name="Reason"/> is empty when replaced; <paramref name="Version"/> is the one in
    /// force afterwards. The counts are this zone instance's: characters in play, and how many of them it changed.
    /// </summary>
    public sealed record StaffRoleReplaceResult(StaffRoleOutcome Outcome, string Reason, string Version, int Characters, int Changed);

    /// <summary>This zone instance's characters of the account in play, and how many of them changed.</summary>
    public sealed record StaffRoleRefreshResult(int Characters, int Changed);

    /// <summary>A GM command: its permission is <c>command.</c> and its name. <paramref name="Module"/> is null for a built-in.</summary>
    public sealed record StaffCommandInfo(string Name, string Description, string? Module);

    /// <summary>A permission that is not a command's. <paramref name="Module"/> is the module that declared it, or null.</summary>
    public sealed record StaffActionInfo(string Permission, string Description, string? Module);
}
