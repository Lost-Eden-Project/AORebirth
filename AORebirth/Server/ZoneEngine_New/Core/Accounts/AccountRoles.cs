namespace ZoneEngine_New.Core.Accounts
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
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

    /// <summary>What replacing the role definitions did; the counts are this zone instance's.</summary>
    public sealed record RoleDefinitionsResult(StaffRoleReplaceOutcome Outcome, string Reason, string Version, int Characters, int Changed);

    /// <summary>
    /// Grants and revokes GM roles (account_gm_roles) and brings a changed account's characters in play up to date: here at
    /// once, on other zone instances through World, and everywhere else at their next zone-in, which resolves the roles
    /// again (CharacterHydrationService). Changed role definitions (GmRoles.json) reach everyone in play the same way: a
    /// sweep takes up definitions another engine saved, and resolves again any character still on older ones.
    /// </summary>
    public sealed class AccountRoleService : IDisposable
    {
        static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(2);

        /// <summary>An account's roles changed on another zone instance: its account name, or <see cref="AllAccounts"/>.</summary>
        const string RolesChangedCommand = "account.roles";

        /// <summary>The <see cref="RolesChangedCommand"/> argument for "every account in play" (no login name is "*").</summary>
        const string AllAccounts = "*";

        readonly IAccountRoleRepository _repository;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IZoneLogger _logger;
        readonly ZoneEngine_New.Core.World.WorldCommands? _commands;
        readonly StaffRoleSource _definitions;
        Timer? _sweep;
        /// <summary>How soon a PIN changed outside the game locks whoever used the old one.</summary>
        const long PinCheckIntervalMs = 10_000;

        readonly StaffPins? _pins;
        long _pinsCheckedMs = -PinCheckIntervalMs;
        int _sweeping;

        public AccountRoleService(IAccountRoleRepository repository, StaffRoleSource definitions, Lazy<PlayfieldManager> playfields,
            IZoneLogger logger, ZoneEngine_New.Core.World.WorldCommands? commands = null, StaffPins? pins = null)
        {
            ArgumentNullException.ThrowIfNull(repository);
            ArgumentNullException.ThrowIfNull(definitions);
            ArgumentNullException.ThrowIfNull(playfields);
            ArgumentNullException.ThrowIfNull(logger);
            _repository = repository;
            _definitions = definitions;
            _playfields = playfields;
            _logger = logger;
            _commands = commands;
            _pins = pins;
            _commands?.Register(RolesChangedCommand, command =>
            {
                if (command.Arguments.Count == 0 || string.IsNullOrWhiteSpace(command.Arguments[0]))
                    return;
                string account = command.Arguments[0].Trim();
                _ = Task.Run(() =>
                {
                    Sweep();
                    SafeRefresh(account == AllAccounts ? null : account);
                });
            });
        }

        /// <summary>The role definitions in force now.</summary>
        public StaffRoleCatalog Catalog => _definitions.Catalog;

        /// <summary>The definitions in force with their version.</summary>
        public StaffRoleDefinitions Definitions => _definitions.Current;

        /// <summary>Starts the sweep; called once the zone's playfields exist.</summary>
        public void Start() => _sweep ??= new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);

        public void Dispose() => _sweep?.Dispose();

        /// <summary>
        /// Takes up role definitions another engine saved, and resolves again every character in play still on older ones,
        /// also one that was zoning in while they changed.
        /// </summary>
        internal void Sweep()
        {
            if (Interlocked.Exchange(ref _sweeping, 1) != 0)
                return;
            try
            {
                if (_definitions.Reload(out string? error))
                    _logger.Info("GM role definitions reloaded version=" + _definitions.Current.Version);
                else if (error != null)
                    _logger.Error("The saved GM role definitions were not taken up; the previous ones stay in force: " + error);
                ApplyDefinitions();
                if (Environment.TickCount64 - _pinsCheckedMs >= PinCheckIntervalMs)
                {
                    _pinsCheckedMs = Environment.TickCount64;
                    DropReplacedUnlocks();
                }
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "GM role definitions or GM PINs could not be applied; they are tried again.");
            }
            finally
            {
                Volatile.Write(ref _sweeping, 0);
            }
        }

        /// <summary>
        /// Checks <paramref name="json"/> (the whole content of a GmRoles.json), saves it for every engine and applies it to
        /// everyone in play: here at once, on the other zone instances through World, in chat within its next check. Who may
        /// do this is the caller's to decide. Unless the outcome is Replaced nothing changed, and the reason says why.
        /// </summary>
        public Task<RoleDefinitionsResult> ReplaceDefinitions(string json, string? expectedVersion, string changedBy)
        {
            return Task.Run(() =>
            {
                StaffRoleReplaceOutcome outcome = _definitions.TryReplace(json, expectedVersion, out string reason);
                string version = _definitions.Current.Version;
                if (outcome != StaffRoleReplaceOutcome.Replaced)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture, "GM role definitions not replaced by={0} outcome={1} reason={2}",
                        changedBy, outcome, reason));
                    return new RoleDefinitionsResult(outcome, reason, version, 0, 0);
                }

                (int characters, int changed) = ApplyDefinitions();
                if (_commands != null)
                    _ = _commands.BroadcastAsync(RolesChangedCommand, AllAccounts);
                _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                    "GM role definitions replaced by={0} version={1} roles={2} characters={3} changed={4}",
                    changedBy, version, string.Join(",", Catalog.Roles.Keys.OrderBy(x => x, StringComparer.Ordinal)), characters, changed));
                return new RoleDefinitionsResult(outcome, string.Empty, version, characters, changed);
            });
        }

        /// <summary>
        /// Resolves the roles each character already holds against the definitions in force, for those on older ones. No
        /// database read: the accounts' roles did not change.
        /// </summary>
        (int Characters, int Changed) ApplyDefinitions()
        {
            StaffRoleCatalog catalog = Catalog;
            int characters = 0;
            int changed = 0;
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (player.Session == null || player.Playfield is not Playfield playfield)
                    continue;
                characters++;
                StaffAccess access = player.Access;
                if (ReferenceEquals(access.Catalog, catalog))
                    continue;
                if (!access.Gives(catalog.Resolve(access.Held, player.StaffRolesLocked)))
                    changed++;
                playfield.DispatchPlayerProjection(player, () => ApplyHeld(player, player.Access.Held));
            }

            return (characters, changed);
        }

        /// <summary>
        /// On the player's tick: what <paramref name="held"/> give under the definitions in force at this moment, so that
        /// changes queued in any order end on the newest ones. Nothing while the account's PIN is needed and this login has
        /// not entered it. A player is only told when something changed for them.
        /// </summary>
        internal void ApplyHeld(Player player, IReadOnlyList<string> held)
        {
            StaffAccess before = player.Access;
            StaffAccess now = Catalog.Resolve(held, player.StaffRolesLocked);
            if (before.Gives(now))
                player.Access = now;
            else
                ApplyTo(player, now);
        }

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
            DropReplacedUnlocks();
            (int characters, int changed) = Apply(roles);
            return new RoleRefreshResult(accounts.Count, characters, changed);
        }

        /// <summary>
        /// A PIN set or removed since (in game, on the website, at the LoginEngine console) ends the unlock made with the old
        /// one: the characters it unlocked are locked, on their own ticks. One read for each unlocked character.
        /// </summary>
        void DropReplacedUnlocks()
        {
            if (_pins == null)
                return;
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (player.StaffUnlockedLogin is not { Length: > 0 } key || player.Session is not { } session
                    || player.Playfield is not Playfield playfield || _pins.IsUnlocked(session.AccountName, key))
                    continue;
                playfield.DispatchPlayerProjection(player, () =>
                {
                    if (!string.Equals(player.StaffUnlockedLogin, key, StringComparison.Ordinal))
                        return;
                    player.StaffUnlockedLogin = null;
                    ApplyHeld(player, player.Access.Held);
                });
            }
        }

        /// <summary>
        /// Applies each account's roles to its characters in play here, on their own ticks. A character whose roles are
        /// already those is left alone and not told. Returns the characters found and how many change.
        /// </summary>
        (int Characters, int Changed) Apply(IReadOnlyDictionary<string, IReadOnlyList<string>> roles)
        {
            StaffRoleCatalog catalog = Catalog;
            int characters = 0;
            int changed = 0;
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                if (player.Session is not { } session || player.Playfield is not Playfield playfield
                    || !roles.TryGetValue(session.AccountName, out IReadOnlyList<string>? held))
                    continue;

                characters++;
                if (!player.Access.Gives(catalog.Resolve(held, player.StaffRolesLocked)))
                    changed++;
                playfield.DispatchPlayerProjection(player, () => ApplyHeld(player, held));
            }

            return (characters, changed);
        }

        /// <summary>
        /// Gives <paramref name="player"/> <paramref name="access"/> and the GmLevel it carries, and tells it. On the
        /// player's tick.
        /// </summary>
        internal static void ApplyTo(Player player, StaffAccess access)
        {
            StaffAccess before = player.Access;
            player.Access = access;
            if (player.Stats.GetOrZero(CharacterStat.GmLevel) != access.GmLevel)
                player.Stats.Set(CharacterStat.GmLevel, access.GmLevel, StatDetail.Base, dirty: true);
            if (before.Locked != access.Locked)
                player.ReconcileHidden();
            // What every account may do can change too; a player without a role is not told about roles.
            if (before.Roles.Count == 0 && access.Roles.Count == 0)
                return;
            player.Session?.Send(new ChatTextMessage
            {
                Identity = player.Identity,
                Text = before.Roles.SequenceEqual(access.Roles, StringComparer.Ordinal)
                    ? "What your GM roles allow has changed."
                    : "Your GM roles are now: " + (access.Roles.Count == 0 ? "(none)" : string.Join(", ", access.Roles)) + ".",
                Unknown1 = 0,
                Unknown2 = 0
            });
        }
    }
}
