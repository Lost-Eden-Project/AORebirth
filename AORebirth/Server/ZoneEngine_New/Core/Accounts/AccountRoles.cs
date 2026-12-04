namespace ZoneEngine_New.Core.Accounts
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;

    using Dapper;

    using LostEden.Protocol.Messages.N3Messages;

    using MySqlConnector;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>The account_gm_roles rows of login accounts, by the account name exactly as login stores it.</summary>
    public interface IAccountRoleRepository
    {
        /// <summary>The account's roles, sorted; empty when it has none or does not exist.</summary>
        IReadOnlyList<string> Roles(string account);

        /// <summary>The roles of each of <paramref name="accounts"/>, by account name (ignoring case); one with none is missing.</summary>
        IReadOnlyDictionary<string, IReadOnlyList<string>> RolesOf(IReadOnlyCollection<string> accounts);

        /// <summary>Gives the account <paramref name="role"/>. False when it already had it or there is no such account.</summary>
        bool Grant(string account, string role, string grantedBy);

        /// <summary>Takes <paramref name="role"/> from the account. False when it did not have it.</summary>
        bool Revoke(string account, string role);
    }

    public sealed class MySqlAccountRoleRepository : IAccountRoleRepository
    {
        /// <summary>account_gm_roles.GrantedBy is VARCHAR(64); a longer name is cut.</summary>
        public const int MaxGrantedByLength = 64;

        static MySqlConnection Open()
        {
            var connection = new MySqlConnection(MySqlConnectionSettings.GetRequiredConnectionString());
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public IReadOnlyList<string> Roles(string account)
        {
            using MySqlConnection connection = Open();
            return connection.Query<string>(
                "SELECT r.Role FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId WHERE l.Username=@Account ORDER BY r.Role",
                new { Account = account }).ToArray();
        }

        /// <summary>Accounts per query: a refresh of everyone in play reads them in a few round trips, not one per account.</summary>
        const int RolesOfBatch = 500;

        public IReadOnlyDictionary<string, IReadOnlyList<string>> RolesOf(IReadOnlyCollection<string> accounts)
        {
            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            if (accounts.Count == 0)
                return result;
            using MySqlConnection connection = Open();
            foreach (string[] batch in accounts.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(RolesOfBatch))
            {
                foreach (IGrouping<string, AccountRoleRow> rows in connection.Query<AccountRoleRow>(
                        "SELECT l.Username AS Account, r.Role FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId "
                        + "WHERE l.Username IN @Accounts ORDER BY r.Role", new { Accounts = batch })
                    .GroupBy(row => row.Account, StringComparer.OrdinalIgnoreCase))
                {
                    result[rows.Key] = rows.Select(row => row.Role).ToArray();
                }
            }

            return result;
        }

        sealed class AccountRoleRow
        {
            public string Account { get; set; } = string.Empty;

            public string Role { get; set; } = string.Empty;
        }

        public bool Grant(string account, string role, string grantedBy)
        {
            string by = grantedBy ?? string.Empty;
            if (by.Length > MaxGrantedByLength)
                by = by[..MaxGrantedByLength];
            using MySqlConnection connection = Open();
            // INSERT IGNORE on the (AccountId, Role) key: granting a role twice, or from two GMs at once, keeps one row.
            return connection.Execute(
                "INSERT IGNORE INTO account_gm_roles (AccountId, Role, GrantedAtUtc, GrantedBy) "
                + "SELECT Id, @Role, UTC_TIMESTAMP(6), @By FROM login WHERE Username=@Account LIMIT 1",
                new { Account = account, Role = role, By = by }) == 1;
        }

        public bool Revoke(string account, string role)
        {
            using MySqlConnection connection = Open();
            return connection.Execute(
                "DELETE r FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId WHERE l.Username=@Account AND r.Role=@Role",
                new { Account = account, Role = role }) > 0;
        }
    }

    /// <summary>What a refresh did on this zone instance: accounts read, their characters in play, and how many of those changed.</summary>
    public sealed record RoleRefreshResult(int Accounts, int Characters, int Changed);

    /// <summary>What a grant or revoke did: <see cref="Error"/> is empty when it was allowed.</summary>
    public sealed record RoleChangeResult(bool Changed, string Error, IReadOnlyList<string> Roles)
    {
        public bool Ok => Error.Length == 0;
    }

    /// <summary>
    /// Grants and revokes GM roles (account_gm_roles) and brings a changed account's characters in play up to date: here at
    /// once, on other zone instances through World, and everywhere else at their next zone-in, which resolves the roles
    /// again (CharacterHydrationService).
    /// </summary>
    public sealed class AccountRoleService
    {
        /// <summary>An account's roles changed on another zone instance: its account name, or <see cref="AllAccounts"/>.</summary>
        const string RolesChangedCommand = "account.roles";

        /// <summary>The <see cref="RolesChangedCommand"/> argument for "every account in play" (no login name is "*").</summary>
        const string AllAccounts = "*";

        readonly IAccountRoleRepository _repository;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IZoneLogger _logger;
        readonly ZoneEngine_New.Core.World.WorldCommands? _commands;

        public AccountRoleService(IAccountRoleRepository repository, StaffRoleCatalog catalog, Lazy<PlayfieldManager> playfields,
            IZoneLogger logger, ZoneEngine_New.Core.World.WorldCommands? commands = null)
        {
            ArgumentNullException.ThrowIfNull(repository);
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(playfields);
            ArgumentNullException.ThrowIfNull(logger);
            _repository = repository;
            Catalog = catalog;
            _playfields = playfields;
            _logger = logger;
            _commands = commands;
            _commands?.Register(RolesChangedCommand, command =>
            {
                if (command.Arguments.Count == 0 || string.IsNullOrWhiteSpace(command.Arguments[0]))
                    return;
                string account = command.Arguments[0].Trim();
                _ = Task.Run(() => SafeRefresh(account == AllAccounts ? null : account));
            });
        }

        public StaffRoleCatalog Catalog { get; }

        /// <summary>
        /// Why <paramref name="grantor"/> may not grant or revoke <paramref name="roleName"/>, or null when it may. Only
        /// someone holding role.grant, every permission of the role and at least its GM level changes it, so no one hands
        /// out more than they have, or takes a role from someone who outranks them in it.
        /// </summary>
        public string? Refusal(StaffAccess grantor, string roleName, out StaffRole? role)
        {
            ArgumentNullException.ThrowIfNull(grantor);
            role = null;
            if (!grantor.Has(StaffPermission.RoleGrant))
                return "You do not have the " + StaffPermission.RoleGrant + " permission.";
            string name = (roleName ?? string.Empty).Trim().ToLowerInvariant();
            if (name == StaffRoleCatalog.EveryoneRole)
                return "Every account has the " + StaffRoleCatalog.EveryoneRole + " role; it is not granted.";
            if (!Catalog.TryGet(name, out StaffRole? found) || found == null)
                return "No role named '" + name + "' in " + StaffRoleCatalog.ConfigFileName + ".";
            if (!grantor.CanManage(found))
                return "You can only grant or revoke a role whose every permission and GM level (" +
                    found.EffectiveGmLevel.ToString(CultureInfo.InvariantCulture) + ") you hold yourself.";
            role = found;
            return null;
        }

        /// <summary>The account's roles, read off the tick.</summary>
        public Task<IReadOnlyList<string>> Roles(string account)
            => Task.Run(() => _repository.Roles(account));

        /// <summary>
        /// Grants (or with <paramref name="grant"/> false, revokes) <paramref name="roleName"/> on
        /// <paramref name="account"/> for <paramref name="grantor"/>, checked by <see cref="Refusal"/> before anything is
        /// written. Runs off the tick; the account's characters in play pick the change up on their own ticks.
        /// </summary>
        public Task<RoleChangeResult> Change(StaffAccess grantor, string grantorName, string account, string roleName, bool grant)
        {
            string? refusal = Refusal(grantor, roleName, out StaffRole? role);
            if (refusal != null)
                return Task.FromResult(new RoleChangeResult(false, refusal, Array.Empty<string>()));

            return Task.Run(() =>
            {
                bool changed = grant ? _repository.Grant(account, role!.Name, grantorName) : _repository.Revoke(account, role!.Name);
                IReadOnlyList<string> roles = _repository.Roles(account);
                if (changed)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture, "GM role {0} account={1} role={2} by={3} roles={4}",
                        grant ? "granted" : "revoked", account, role.Name, grantorName, string.Join(",", roles)));
                    Apply(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { [account] = roles });
                    if (_commands != null)
                        _ = _commands.BroadcastAsync(RolesChangedCommand, account);
                }

                return new RoleChangeResult(changed, string.Empty, roles);
            });
        }

        /// <summary>
        /// Reads account_gm_roles again for <paramref name="account"/>, or for every account in play when null, and applies it
        /// to their characters in play: here, and on every other zone instance through World. For a role written straight to
        /// the database (the website, SQL, the LoginEngine console), which otherwise applies at the next login. The result is
        /// this instance's; the others refresh on their own.
        /// </summary>
        public Task<RoleRefreshResult> RefreshEverywhere(string? account)
        {
            return Task.Run(() =>
            {
                RoleRefreshResult here = Refresh(account);
                if (_commands != null)
                    _ = _commands.BroadcastAsync(RolesChangedCommand, account ?? AllAccounts);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "GM roles refreshed account={0} accounts={1} characters={2} changed={3}",
                    account ?? AllAccounts, here.Accounts, here.Characters, here.Changed));
                return here;
            });
        }

        RoleRefreshResult SafeRefresh(string? account)
        {
            try
            {
                return Refresh(account);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "GM roles of " + (account ?? "every account in play") + " could not be refreshed; they apply at the next login.");
                return new RoleRefreshResult(0, 0, 0);
            }
        }

        /// <summary>Reads the roles of <paramref name="account"/> (null: every account in play here) and applies them here.</summary>
        internal RoleRefreshResult Refresh(string? account)
        {
            IReadOnlyCollection<string> accounts = account != null
                ? [account]
                : _playfields.Value.SnapshotPlayers()
                    .Select(player => player.Session?.AccountName ?? string.Empty)
                    .Where(name => name.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            if (accounts.Count == 0)
                return new RoleRefreshResult(0, 0, 0);

            IReadOnlyDictionary<string, IReadOnlyList<string>> stored = _repository.RolesOf(accounts);
            var roles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in accounts)
                roles[name] = stored.TryGetValue(name, out IReadOnlyList<string>? held) ? held : Array.Empty<string>();
            (int characters, int changed) = Apply(roles);
            return new RoleRefreshResult(accounts.Count, characters, changed);
        }

        /// <summary>
        /// Applies each account's roles to its characters in play here, on their own ticks. A character whose roles are
        /// already those is left alone and not told. Returns the characters found and how many change.
        /// </summary>
        (int Characters, int Changed) Apply(IReadOnlyDictionary<string, IReadOnlyList<string>> roles)
        {
            var access = new Dictionary<string, StaffAccess>(StringComparer.OrdinalIgnoreCase);
            int characters = 0;
            int changed = 0;
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (player.Session is not { } session || player.Playfield is not Playfield playfield
                    || !roles.TryGetValue(session.AccountName, out IReadOnlyList<string>? held))
                    continue;

                if (!access.TryGetValue(session.AccountName, out StaffAccess? resolved))
                    access[session.AccountName] = resolved = Catalog.Resolve(held);
                characters++;
                if (Same(player.Access, resolved))
                    continue;

                changed++;
                playfield.DispatchPlayerProjection(player, () =>
                {
                    if (!Same(player.Access, resolved))
                        ApplyTo(player, resolved);
                });
            }

            return (characters, changed);
        }

        static bool Same(StaffAccess a, StaffAccess b)
            => ReferenceEquals(a, b) || (a.GmLevel == b.GmLevel && a.Roles.SequenceEqual(b.Roles, StringComparer.Ordinal));

        /// <summary>
        /// Gives <paramref name="player"/> <paramref name="access"/> and the GmLevel it carries, and tells it. On the
        /// player's tick.
        /// </summary>
        internal static void ApplyTo(Player player, StaffAccess access)
        {
            player.Access = access;
            if (player.Stats.GetOrZero(CharacterStat.GmLevel) != access.GmLevel)
                player.Stats.Set(CharacterStat.GmLevel, access.GmLevel, StatDetail.Base, dirty: true);
            player.Session?.Send(new ChatTextMessage
            {
                Identity = player.Identity,
                Text = "Your GM roles are now: " + (access.Roles.Count == 0 ? "(none)" : string.Join(", ", access.Roles)) + ".",
                Unknown1 = 0,
                Unknown2 = 0
            });
        }
    }
}
