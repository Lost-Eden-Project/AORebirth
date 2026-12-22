namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;

    using ZoneEngine_New.Core.Accounts;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// <c>.role</c>: the GM roles of Config/GmRoles.json and who holds them (account_gm_roles). Listing and looking need
    /// command.role; granting and revoking also need role.grant and every permission and the GM level of the role
    /// (<see cref="AccountRoleService.Refusal"/>). Database work runs on a worker thread; the answer comes back on the GM's
    /// own tick.
    /// </summary>
    public sealed class RoleCommand(AccountRoleService roles, AccountSanctionService accounts) : IGmConfirmedCommand
    {
        public string Name => "role";

        public string Usage => ".role list | info <role> | show <target> | grant <target> <role> | revoke <target> <role> | refresh <target>|all";

        public GmCommandHelp Help { get; } = new(
            "Lists the GM roles, shows an account's roles, and grants or revokes them.",
            [
                new(".role list", "Every role with its GM level and what it is for."),
                new(".role info <role>", "Every permission a role gives, inherited ones included."),
                new(".role show <target>", "The roles an account holds."),
                new(".role grant <target> <role>", "Gives the account a role (role.grant)."),
                new(".role revoke <target> <role>", "Takes a role from the account (role.grant)."),
                new(".role refresh <target>", "Applies the account's roles as stored now, e.g. after a database or website edit."),
                new(".role refresh all", "The same for every account in play, on every zone."),
            ],
            [
                new(".role list", "The roles."),
                new(".role info moderator", "What a moderator may do."),
                new(".role show Bob", "The roles of the account owning Bob."),
                new(".role grant account:bob123 support", "Make account bob123 a support GM."),
                new(".role revoke Bob gamemaster", "Take the gamemaster role from Bob's account."),
                new(".role refresh Bob", "Bob's account had a role changed in the database: apply it now."),
            ],
            "The target is an account or character name; use account:NAME or char:NAME when a name is both. A role is granted "
            + "or revoked only by someone holding every permission it gives and at least its GM level. The account's "
            + "characters in play get the change at once; roles are defined in Config/GmRoles.json. A role written straight "
            + "to the database applies at the next login, or at once with .role refresh.");

        public bool NeedsConfirmation(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            return args.Length == 3 && args[0].ToLowerInvariant() is ("grant" or "revoke")
                && roles.Refusal(context.Player.Access, args[2], out _) == null;
        }

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            string action = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
            switch (action)
            {
                case "list" when args.Length == 1:
                    GmCommandFeedback.SendLines(context.Session, context.Player, List());
                    return;
                case "info" when args.Length == 2:
                    GmCommandFeedback.SendLines(context.Session, context.Player, Info(args[1]));
                    return;
                case "show" when args.Length == 2:
                    Run(context, args[1], async account =>
                    {
                        IReadOnlyList<string> held = await roles.Roles(account).ConfigureAwait(false);
                        return [Describe(account, held)];
                    });
                    return;
                case "refresh" when args.Length == 2 && string.Equals(args[1], "all", StringComparison.OrdinalIgnoreCase):
                    Answer(context, async () =>
                    {
                        RoleRefreshResult result = await roles.RefreshEverywhere(null).ConfigureAwait(false);
                        return [Refreshed("Every account in play", result), "Other zones refresh their own players."];
                    });
                    return;
                case "refresh" when args.Length == 2:
                    Run(context, args[1], async account =>
                    {
                        RoleRefreshResult result = await roles.RefreshEverywhere(account).ConfigureAwait(false);
                        IReadOnlyList<string> held = await roles.Roles(account).ConfigureAwait(false);
                        return [Refreshed(account, result), Describe(account, held)];
                    });
                    return;
                case "grant" when args.Length == 3:
                case "revoke" when args.Length == 3:
                    Change(context, args[1], args[2], action == "grant");
                    return;
            }

            context.SendUsage("Usage: " + Usage);
        }

        void Change(GmCommandContext context, string target, string roleName, bool grant)
        {
            // Refused before the account is even looked up: no database work for someone who may not do this.
            StaffAccess grantor = context.Player.Access;
            string? refusal = roles.Refusal(grantor, roleName, out _);
            if (refusal != null)
            {
                GmCommandFeedback.SendError(context.Session, context.Player, refusal);
                return;
            }

            string by = "gm:" + (string.IsNullOrEmpty(context.Player.Name)
                ? context.Player.Identity.Instance.ToString(CultureInfo.InvariantCulture)
                : context.Player.Name);
            string role = roleName.Trim().ToLowerInvariant();
            Run(context, target, async account =>
            {
                RoleChangeResult result = await roles.Change(grantor, by, account, role, grant).ConfigureAwait(false);
                if (!result.Ok)
                    return [result.Error];
                string what = result.Changed
                    ? (grant ? "Granted " : "Revoked ") + role + (grant ? " to " : " from ") + account + "."
                    : account + (grant ? " already has " : " does not have ") + role + ".";
                return [what, Describe(account, result.Roles)];
            });
        }

        IEnumerable<string> List()
        {
            yield return "GM roles (" + StaffRoleCatalog.ConfigFileName + "):";
            foreach (StaffRole role in roles.Catalog.Roles.Values.OrderBy(r => r.EffectiveGmLevel).ThenBy(r => r.Name, StringComparer.Ordinal))
            {
                yield return string.Format(CultureInfo.InvariantCulture, "  {0} (GM level {1}, {2} permissions){3}", role.Name,
                    role.EffectiveGmLevel, role.EffectivePermissions.Count,
                    role.Description.Length == 0 ? string.Empty : ": " + role.Description);
            }
        }

        IEnumerable<string> Info(string roleName)
        {
            if (!roles.Catalog.TryGet(roleName, out StaffRole? role) || role == null)
            {
                yield return "No role named '" + roleName + "'. See .role list.";
                yield break;
            }

            yield return string.Format(CultureInfo.InvariantCulture, "{0}: GM level {1}{2}", role.Name, role.EffectiveGmLevel,
                role.Inherits.Count == 0 ? string.Empty : ", includes " + string.Join(", ", role.Inherits));
            if (role.Description.Length > 0)
                yield return "  " + role.Description;
            foreach (string permission in role.EffectivePermissions.OrderBy(p => p, StringComparer.Ordinal))
                yield return "  " + permission;
        }

        static string Refreshed(string who, RoleRefreshResult result)
            => string.Format(CultureInfo.InvariantCulture, "{0}: roles re-read; {1} character(s) in play here, {2} changed.", who,
                result.Characters, result.Changed);

        static string Describe(string account, IReadOnlyList<string> held)
            => account + " roles: " + (held.Count == 0 ? "(none)" : string.Join(", ", held));

        /// <summary>Resolves <paramref name="target"/> and runs <paramref name="work"/> on it off the tick; its lines go back to the GM.</summary>
        void Run(GmCommandContext context, string target, Func<string, Task<IEnumerable<string>>> work)
            => Answer(context, async () =>
            {
                (string? account, string error) = await accounts.Resolve(target).ConfigureAwait(false);
                return account == null ? [error] : await work(account).ConfigureAwait(false);
            });

        /// <summary>Runs <paramref name="work"/> off the tick; its lines go back to the GM on the GM's own tick.</summary>
        static void Answer(GmCommandContext context, Func<Task<IEnumerable<string>>> work)
        {
            Player gm = context.Player;
            IZoneSession session = context.Session;
            _ = Task.Run(async () =>
            {
                IEnumerable<string> lines;
                try
                {
                    lines = await work().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    lines = ["Command failed: " + exception.Message];
                }

                gm.Playfield?.DispatchPlayerProjection(gm, () =>
                {
                    if (ReferenceEquals(gm.Session, session))
                        GmCommandFeedback.SendLines(session, gm, lines);
                });
            });
        }
    }
}
