namespace AORebirth.Core.Security
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Text.RegularExpressions;

    // Compiled into ZoneEngine_New (C# 7.3), ChatEngine and LoginEngine: keep to C# 7.3 and no nullable annotations.

    /// <summary>
    /// Staff permission names: lower-case words joined by dots (<c>command.give</c>, <c>account.ban</c>,
    /// <c>chat.channel.gm</c>). A role may grant a pattern: <c>*</c> is every permission, <c>account.*</c> every permission
    /// under <c>account.</c>.
    /// </summary>
    public static class StaffPermission
    {
        public const string All = "*";

        /// <summary>Running the GM command <c>.name</c>: <c>command.name</c>.</summary>
        public const string CommandPrefix = "command.";

        /// <summary>.set on another character than yourself.</summary>
        public const string SetOther = "set.other";

        public const string AccountInfo = "account.info";

        public const string AccountHistory = "account.history";

        public const string AccountSuspend = "account.suspend";

        public const string AccountBan = "account.ban";

        public const string AccountUnban = "account.unban";

        /// <summary>
        /// Granting and revoking roles with .role. A role is only granted or revoked by someone who already holds every
        /// permission it gives and at least its GM level.
        /// </summary>
        public const string RoleGrant = "role.grant";

        /// <summary>Joining the GM chat channel (a ChatChannels.json Permission condition).</summary>
        public const string ChatChannelGm = "chat.channel.gm";

        /// <summary>Joining any raid or organization chat channel without being in it.</summary>
        public const string ChatChannelAny = "chat.channel.any";

        static readonly Regex Name = new Regex(@"^[a-z0-9_-]+(\.[a-z0-9_-]+)*$", RegexOptions.CultureInvariant);

        /// <summary>The permission that runs <c>.<paramref name="command"/></c>.</summary>
        public static string ForCommand(string command)
        {
            if (command == null)
            {
                throw new ArgumentNullException("command");
            }

            return CommandPrefix + command.ToLowerInvariant();
        }

        /// <summary>A permission name, or with <paramref name="allowPattern"/> also <c>*</c> and <c>name.*</c>.</summary>
        public static bool IsValid(string permission, bool allowPattern)
        {
            if (string.IsNullOrEmpty(permission))
            {
                return false;
            }

            if (permission == All)
            {
                return allowPattern;
            }

            if (permission.EndsWith(".*", StringComparison.Ordinal))
            {
                return allowPattern && Name.IsMatch(permission.Substring(0, permission.Length - 2));
            }

            return Name.IsMatch(permission);
        }

        /// <summary>
        /// Whether holding <paramref name="granted"/> gives <paramref name="requested"/>, which may itself be a pattern:
        /// <c>*</c> gives everything, <c>a.*</c> gives <c>a.b</c> and <c>a.b.*</c>, a name gives only itself.
        /// </summary>
        public static bool Covers(string granted, string requested)
        {
            if (string.IsNullOrEmpty(granted) || string.IsNullOrEmpty(requested))
            {
                return false;
            }

            if (granted == All)
            {
                return true;
            }

            if (requested == All)
            {
                return false;
            }

            if (granted.EndsWith(".*", StringComparison.Ordinal))
            {
                // "a.b.*" -> the prefix "a.b.", which "a.b.c" and "a.b.*" start with and "a.bc" does not.
                int prefixLength = granted.Length - 1;
                return requested.Length > prefixLength
                    && string.Compare(requested, 0, granted, 0, prefixLength, StringComparison.OrdinalIgnoreCase) == 0;
            }

            return string.Equals(granted, requested, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>One role of <see cref="StaffRoleCatalog"/>.</summary>
    public sealed class StaffRole
    {
        internal StaffRole(string name, string description, int gmLevel, IReadOnlyList<string> permissions, IReadOnlyList<string> inherits)
        {
            this.Name = name;
            this.Description = description;
            this.GmLevel = gmLevel;
            this.Permissions = permissions;
            this.Inherits = inherits;
            this.EffectivePermissions = permissions;
            this.EffectiveGmLevel = gmLevel;
        }

        public string Name { get; private set; }

        public string Description { get; private set; }

        /// <summary>The GmLevel this role itself sets (the client's GM flag); 0 sets none.</summary>
        public int GmLevel { get; private set; }

        /// <summary>The permissions listed on the role itself.</summary>
        public IReadOnlyList<string> Permissions { get; private set; }

        /// <summary>The roles whose permissions and GM level this one includes.</summary>
        public IReadOnlyList<string> Inherits { get; private set; }

        /// <summary>Its own permissions and every inherited role's.</summary>
        public IReadOnlyList<string> EffectivePermissions { get; internal set; }

        /// <summary>The highest GM level among this role and those it inherits.</summary>
        public int EffectiveGmLevel { get; internal set; }
    }

    /// <summary>
    /// What one account may do: its roles (plus <see cref="StaffRoleCatalog.EveryoneRole"/>) resolved against the
    /// catalog. Immutable; a role change builds a new one.
    /// </summary>
    public sealed class StaffAccess
    {
        /// <summary>No roles and no permissions: what an account has when no catalog is loaded.</summary>
        public static readonly StaffAccess None = new StaffAccess(new string[0], 0, new string[0]);

        readonly string[] permissions;

        internal StaffAccess(string[] roles, int gmLevel, string[] permissions)
        {
            this.Roles = Array.AsReadOnly(roles);
            this.GmLevel = gmLevel;
            this.permissions = permissions;
            this.Permissions = Array.AsReadOnly(permissions);
        }

        /// <summary>The account's roles the catalog knows, sorted; <see cref="StaffRoleCatalog.EveryoneRole"/> is not listed.</summary>
        public IReadOnlyList<string> Roles { get; private set; }

        /// <summary>The highest GM level among the roles: the character's GmLevel stat.</summary>
        public int GmLevel { get; private set; }

        /// <summary>Every permission and pattern the roles give.</summary>
        public IReadOnlyList<string> Permissions { get; private set; }

        /// <summary>Whether the roles give <paramref name="permission"/> (a name, or a pattern such as <c>account.*</c>).</summary>
        public bool Has(string permission)
        {
            for (int i = 0; i < this.permissions.Length; i++)
            {
                if (StaffPermission.Covers(this.permissions[i], permission))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether this account may grant or revoke <paramref name="role"/>: it holds every permission the role gives
        /// and at least the role's GM level, so no one hands out (or takes away) more than they have.
        /// </summary>
        public bool CanManage(StaffRole role)
        {
            if (role == null || role.EffectiveGmLevel > this.GmLevel)
            {
                return false;
            }

            foreach (string permission in role.EffectivePermissions)
            {
                if (!this.Has(permission))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Config/GmRoles.json: the staff roles, each a GM level and a set of permissions, optionally including other roles.
    /// Which accounts hold which role is the account_gm_roles table. The role named <see cref="EveryoneRole"/> applies to
    /// every account. Resolved like GmPermissions.json was: beside the GameData tree first, else beside the process.
    /// </summary>
    public sealed class StaffRoleCatalog
    {
        public const int CurrentVersion = 1;

        public const string ConfigFileName = "GmRoles.json";

        /// <summary>The role every account has without a row in account_gm_roles.</summary>
        public const string EveryoneRole = "everyone";

        /// <summary>account_gm_roles.Role is VARCHAR(32).</summary>
        public const int MaxRoleNameLength = 32;

        public static readonly StaffRoleCatalog Empty = new StaffRoleCatalog(new Dictionary<string, StaffRole>(StringComparer.OrdinalIgnoreCase));

        static readonly Regex RoleName = new Regex("^[a-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

        static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        readonly Dictionary<string, StaffRole> roles;

        StaffRoleCatalog(Dictionary<string, StaffRole> roles)
        {
            this.roles = roles;
            this.Everyone = this.Resolve(null);
        }

        /// <summary>Every role by name, <see cref="EveryoneRole"/> included when the file defines it.</summary>
        public IReadOnlyDictionary<string, StaffRole> Roles
        {
            get { return this.roles; }
        }

        /// <summary>The access of an account with no roles.</summary>
        public StaffAccess Everyone { get; private set; }

        public bool TryGet(string name, out StaffRole role)
        {
            role = null;
            return !string.IsNullOrWhiteSpace(name) && this.roles.TryGetValue(name.Trim(), out role);
        }

        /// <summary>
        /// The access <paramref name="heldRoles"/> give, with <see cref="EveryoneRole"/> always included. A name the
        /// catalog does not know gives nothing (a role removed from the file stops working at once).
        /// </summary>
        public StaffAccess Resolve(IEnumerable<string> heldRoles)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            var permissions = new List<string>();
            int gmLevel = 0;
            StaffRole everyone;
            if (this.roles.TryGetValue(EveryoneRole, out everyone))
            {
                AddPermissions(permissions, everyone.EffectivePermissions);
            }

            if (heldRoles != null)
            {
                foreach (string held in heldRoles)
                {
                    StaffRole role;
                    if (string.IsNullOrWhiteSpace(held) || !this.roles.TryGetValue(held.Trim(), out role)
                        || role.Name == EveryoneRole || !names.Add(role.Name))
                    {
                        continue;
                    }

                    gmLevel = Math.Max(gmLevel, role.EffectiveGmLevel);
                    AddPermissions(permissions, role.EffectivePermissions);
                }
            }

            return new StaffAccess(names.ToArray(), gmLevel, permissions.ToArray());
        }

        /// <summary>The names in a comma-separated list (a GROUP_CONCAT of account_gm_roles.Role); empty for null.</summary>
        public static IReadOnlyList<string> SplitRoles(string roles)
        {
            if (string.IsNullOrWhiteSpace(roles))
            {
                return new string[0];
            }

            return roles.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .ToArray();
        }

        public static string ResolvePath(string gameDataRoot)
        {
            if (string.IsNullOrWhiteSpace(gameDataRoot))
            {
                throw new ArgumentException("A GameData root is needed.", "gameDataRoot");
            }

            DirectoryInfo parent = Directory.GetParent(Path.GetFullPath(gameDataRoot));
            if (parent != null)
            {
                string besideGameData = Path.Combine(parent.FullName, "Config", ConfigFileName);
                if (File.Exists(besideGameData))
                {
                    return besideGameData;
                }
            }

            return Path.Combine(AppContext.BaseDirectory, "Config", ConfigFileName);
        }

        /// <summary>The file at <paramref name="path"/>; <see cref="Empty"/> (no one has any permission) when there is none.</summary>
        public static StaffRoleCatalog Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A path is needed.", "path");
            }

            return File.Exists(path) ? Parse(File.ReadAllText(path), path) : Empty;
        }

        public static StaffRoleCatalog Parse(string json, string source)
        {
            FileModel model;
            try
            {
                model = JsonSerializer.Deserialize<FileModel>(json ?? string.Empty, JsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException("GM roles config is invalid: " + source + " (" + exception.Message + ")", exception);
            }

            if (model == null)
            {
                throw new InvalidDataException("GM roles config is empty: " + source);
            }

            if (model.SchemaVersion != CurrentVersion)
            {
                throw new InvalidDataException(source + ": schemaVersion must be " + CurrentVersion + ".");
            }

            var roles = new Dictionary<string, StaffRole>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, RoleModel> entry in model.Roles ?? new Dictionary<string, RoleModel>())
            {
                string name = entry.Key ?? string.Empty;
                RoleModel role = entry.Value ?? new RoleModel();
                if (!RoleName.IsMatch(name))
                {
                    throw new InvalidDataException(source + ": role '" + name + "' must be 1 to 32 of a-z, 0-9, _ and -.");
                }

                if (role.GmLevel < 0)
                {
                    throw new InvalidDataException(source + ": roles." + name + ".gmLevel must be 0 or more.");
                }

                if (name == EveryoneRole && (role.GmLevel != 0 || (role.Inherits != null && role.Inherits.Count > 0)))
                {
                    throw new InvalidDataException(source + ": roles." + EveryoneRole + " applies to every account; it cannot set a gmLevel or inherit.");
                }

                var permissions = new List<string>();
                foreach (string permission in role.Permissions ?? new List<string>())
                {
                    if (!StaffPermission.IsValid(permission, allowPattern: true))
                    {
                        throw new InvalidDataException(source + ": roles." + name + " permission '" + permission
                            + "' must be lower-case words joined by dots, optionally ending in .*, or *.");
                    }

                    if (!permissions.Contains(permission))
                    {
                        permissions.Add(permission);
                    }
                }

                var inherits = new List<string>();
                foreach (string inherited in role.Inherits ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(inherited))
                    {
                        throw new InvalidDataException(source + ": roles." + name + ".inherits has an empty name.");
                    }

                    inherits.Add(inherited.Trim().ToLowerInvariant());
                }

                roles.Add(name, new StaffRole(name, role.Description ?? string.Empty, role.GmLevel, permissions.AsReadOnly(), inherits.AsReadOnly()));
            }

            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (StaffRole role in roles.Values)
            {
                Flatten(role, roles, resolved, new List<string>(), source);
            }

            return new StaffRoleCatalog(roles);
        }

        static void Flatten(StaffRole role, Dictionary<string, StaffRole> roles, HashSet<string> resolved, List<string> path, string source)
        {
            if (resolved.Contains(role.Name))
            {
                return;
            }

            if (path.Contains(role.Name))
            {
                throw new InvalidDataException(source + ": roles inherit in a circle: " + string.Join(" -> ", path) + " -> " + role.Name + ".");
            }

            path.Add(role.Name);
            var permissions = new List<string>(role.Permissions);
            int gmLevel = role.GmLevel;
            foreach (string inheritedName in role.Inherits)
            {
                StaffRole inherited;
                if (!roles.TryGetValue(inheritedName, out inherited))
                {
                    throw new InvalidDataException(source + ": roles." + role.Name + " inherits '" + inheritedName + "', which is not a role.");
                }

                if (inherited.Name == EveryoneRole)
                {
                    throw new InvalidDataException(source + ": roles." + role.Name + " cannot inherit " + EveryoneRole + "; every account has it already.");
                }

                Flatten(inherited, roles, resolved, path, source);
                AddPermissions(permissions, inherited.EffectivePermissions);
                gmLevel = Math.Max(gmLevel, inherited.EffectiveGmLevel);
            }

            path.RemoveAt(path.Count - 1);
            role.EffectivePermissions = permissions.AsReadOnly();
            role.EffectiveGmLevel = gmLevel;
            resolved.Add(role.Name);
        }

        static void AddPermissions(List<string> into, IEnumerable<string> permissions)
        {
            foreach (string permission in permissions)
            {
                if (!into.Contains(permission))
                {
                    into.Add(permission);
                }
            }
        }

        sealed class FileModel
        {
            public int SchemaVersion { get; set; }

            public Dictionary<string, RoleModel> Roles { get; set; }
        }

        sealed class RoleModel
        {
            public string Description { get; set; }

            public int GmLevel { get; set; }

            public List<string> Permissions { get; set; }

            public List<string> Inherits { get; set; }
        }
    }
}
