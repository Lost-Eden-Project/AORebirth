namespace ZoneEngine_New.Core.Modules
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Encodings.Web;
    using System.Text.Json;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;
    using AORebirth.Modules.Staff;
    using AORebirth.Modules.World;

    using ZoneEngine_New.Core.Accounts;
    using ZoneEngine_New.Core.Commands;

    /// <summary>
    /// <see cref="IStaffRoles"/> over the zone's <see cref="AccountRoleService"/> and <see cref="GmCommandDispatcher"/>, which
    /// are resolved on first use: modules load before either exists.
    /// </summary>
    internal sealed class ModuleStaffRoles(Func<AccountRoleService>? roles, Func<GmCommandDispatcher>? commands) : IStaffRoles
    {
        /// <summary>The engine's permissions that are not a command's.</summary>
        internal static readonly IReadOnlyList<StaffActionInfo> EngineActions =
        [
            new(StaffPermission.AccountBan, "Ban an account.", null),
            new(StaffPermission.AccountHistory, "See an account's past sanctions.", null),
            new(StaffPermission.AccountInfo, "See an account's details.", null),
            new(StaffPermission.AccountSuspend, "Suspend an account.", null),
            new(StaffPermission.AccountUnban, "Lift a ban or suspension.", null),
            new(StaffPermission.ChatChannelAny, "Join any raid or organization chat channel.", null),
            new(StaffPermission.ChatChannelGm, "Join the GM chat channel.", null),
            new(OnlineCommand.PlayfieldPermission, "See everyone online by playfield, hidden characters included.", null),
            new(StaffPermission.RoleGrant, "Grant and revoke roles that give no more than one's own.", null),
            new(StaffPermission.SetOther, "Use .set on another character.", null),
        ];

        AccountRoleService Roles => roles?.Invoke() ?? throw new InvalidOperationException("This zone has no GM role service.");

        public StaffRoleDocument Read()
        {
            StaffRoleDefinitions definitions = Roles.Definitions;
            return new StaffRoleDocument(definitions.Version, Write(definitions.Catalog));
        }

        public async Task<StaffRoleReplaceResult> Replace(string json, string? expectedVersion, string actor)
        {
            RoleDefinitionsResult result = await Roles.ReplaceDefinitions(json, expectedVersion, actor).ConfigureAwait(false);
            StaffRoleOutcome outcome = result.Outcome switch
            {
                StaffRoleReplaceOutcome.Replaced => StaffRoleOutcome.Replaced,
                StaffRoleReplaceOutcome.Rejected => StaffRoleOutcome.Rejected,
                StaffRoleReplaceOutcome.Stale => StaffRoleOutcome.Stale,
                StaffRoleReplaceOutcome.Busy => StaffRoleOutcome.Busy,
                _ => StaffRoleOutcome.Failed
            };
            return new StaffRoleReplaceResult(outcome, result.Reason, result.Version, result.Characters, result.Changed);
        }

        public async Task<StaffRoleRefreshResult> Refresh(string? account)
        {
            string? name = account?.Trim();
            if (name is { Length: 0 })
                throw new ArgumentException("An account name is needed, or null for every account in play.", nameof(account));
            RoleRefreshResult result = await Roles.RefreshEverywhere(name).ConfigureAwait(false);
            return new StaffRoleRefreshResult(result.Characters, result.Changed);
        }

        IReadOnlyList<(IGmCommand Command, string? ModuleId)> Registered
            => (commands?.Invoke() ?? throw new InvalidOperationException("This zone has no GM commands.")).Registered();

        public IReadOnlyList<StaffCommandInfo> Commands()
            => Registered
                .Select(x => new StaffCommandInfo(x.Command.Name, x.Command.Help.Summary, x.ModuleId))
                .ToArray();

        public IReadOnlyList<StaffActionInfo> Actions()
            => EngineActions
                .Concat(Registered.Where(x => x.Command is ModuleGmCommandAdapter).SelectMany(x => ((ModuleGmCommandAdapter)x.Command).Permissions
                    .Select(permission => new StaffActionInfo(permission.Key, permission.Value, x.ModuleId))))
                .DistinctBy(action => action.Permission, StringComparer.Ordinal)
                .OrderBy(action => action.Permission, StringComparer.Ordinal)
                .ToArray();

        /// <summary>The definitions as the file holds them, without its comments; reading it back gives the same roles.</summary>
        static string Write(StaffRoleCatalog catalog)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream,
                new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", StaffRoleCatalog.CurrentVersion);
                writer.WriteStartObject("roles");
                foreach (StaffRole role in catalog.Roles.Values)
                {
                    writer.WriteStartObject(role.Name);
                    writer.WriteString("description", role.Description);
                    writer.WriteNumber("gmLevel", role.GmLevel);
                    WriteNames(writer, "permissions", role.Permissions);
                    WriteNames(writer, "inherits", role.Inherits);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        static void WriteNames(Utf8JsonWriter writer, string property, IReadOnlyList<string> names)
        {
            writer.WriteStartArray(property);
            foreach (string name in names)
                writer.WriteStringValue(name);
            writer.WriteEndArray();
        }
    }

    /// <summary>Reading needs <c>read-gm-roles</c>; replacing and refreshing need <c>manage-gm-roles</c>.</summary>
    internal sealed class GatedStaffRoles(IStaffRoles roles, CapabilityGate gate) : IStaffRoles
    {
        public StaffRoleDocument Read()
        {
            gate.Require(ModuleCapabilities.ReadGmRoles);
            return roles.Read();
        }

        public Task<StaffRoleReplaceResult> Replace(string json, string? expectedVersion, string actor)
        {
            gate.Require(ModuleCapabilities.ManageGmRoles);
            return roles.Replace(json, expectedVersion, actor);
        }

        public Task<StaffRoleRefreshResult> Refresh(string? account)
        {
            gate.Require(ModuleCapabilities.ManageGmRoles);
            return roles.Refresh(account);
        }

        public IReadOnlyList<StaffCommandInfo> Commands()
        {
            gate.Require(ModuleCapabilities.ReadGmRoles);
            return roles.Commands();
        }

        public IReadOnlyList<StaffActionInfo> Actions()
        {
            gate.Require(ModuleCapabilities.ReadGmRoles);
            return roles.Actions();
        }
    }
}
