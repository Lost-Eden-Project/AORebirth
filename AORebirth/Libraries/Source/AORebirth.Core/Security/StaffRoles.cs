namespace AORebirth.Core.Security
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Text.RegularExpressions;
    using System.Threading;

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
        public static readonly StaffAccess None = new StaffAccess(new string[0], 0, new string[0], new string[0], null, false);

        readonly string[] permissions;

        internal StaffAccess(string[] roles, int gmLevel, string[] permissions, string[] held, StaffRoleCatalog catalog, bool locked)
        {
            this.Locked = locked;
            this.Held = Array.AsReadOnly(held);
            this.Catalog = catalog;
            this.Roles = Array.AsReadOnly(roles);
            this.GmLevel = gmLevel;
            this.permissions = permissions;
            this.Permissions = Array.AsReadOnly(permissions);
        }

        /// <summary>
        /// Every role name the account was resolved with, also one the catalog does not know, so changed definitions can be
        /// applied without reading the account again.
        /// </summary>
        public IReadOnlyList<string> Held { get; private set; }

        /// <summary>
        /// The account holds GM roles, but its PIN was not entered (<see cref="StaffPin"/>): only what every account has is
        /// given, and <see cref="Roles"/> is empty.
        /// </summary>
        public bool Locked { get; private set; }

        /// <summary>The definitions this was resolved against; null for <see cref="None"/>.</summary>
        public StaffRoleCatalog Catalog { get; private set; }

        /// <summary>Whether <paramref name="other"/> has the same roles, GM level and permissions.</summary>
        public bool Gives(StaffAccess other)
        {
            return ReferenceEquals(this, other)
                || (other != null
                    && this.Locked == other.Locked
                    && this.GmLevel == other.GmLevel
                    && this.Roles.SequenceEqual(other.Roles, StringComparer.Ordinal)
                    && new HashSet<string>(this.permissions, StringComparer.OrdinalIgnoreCase).SetEquals(other.permissions));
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
            return this.Resolve(heldRoles, false);
        }

        /// <summary>
        /// As <see cref="Resolve(IEnumerable{string})"/>; with <paramref name="locked"/> the held roles give nothing until the
        /// account's PIN is entered. An account whose roles give nothing anyway is not locked.
        /// </summary>
        public StaffAccess Resolve(IEnumerable<string> heldRoles, bool locked)
        {
            string[] held = heldRoles == null ? new string[0] : heldRoles.ToArray();
            var names = new SortedSet<string>(StringComparer.Ordinal);
            var permissions = new List<string>();
            int gmLevel = 0;
            StaffRole everyone;
            if (this.roles.TryGetValue(EveryoneRole, out everyone))
            {
                AddPermissions(permissions, everyone.EffectivePermissions);
            }

            string[] everyonesPermissions = permissions.ToArray();
            foreach (string name in held)
            {
                StaffRole role;
                if (string.IsNullOrWhiteSpace(name) || !this.roles.TryGetValue(name.Trim(), out role)
                    || role.Name == EveryoneRole || !names.Add(role.Name))
                {
                    continue;
                }

                gmLevel = Math.Max(gmLevel, role.EffectiveGmLevel);
                AddPermissions(permissions, role.EffectivePermissions);
            }

            if (locked && names.Count > 0)
            {
                return new StaffAccess(new string[0], 0, everyonesPermissions, held, this, true);
            }

            return new StaffAccess(names.ToArray(), gmLevel, permissions.ToArray(), held, this, false);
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

        /// <summary>
        /// The definitions in force: the ones staff saved (<see cref="StaffRoleSource.EditedPath"/>) once there are any, else
        /// the ones shipped with the build.
        /// </summary>
        public static string ResolvePath(string gameDataRoot)
        {
            string edited = StaffRoleSource.EditedPath();
            return edited != null && File.Exists(edited) ? edited : ShippedPath(gameDataRoot);
        }

        /// <summary>The definitions shipped with the build: beside the GameData tree, else beside the process.</summary>
        public static string ShippedPath(string gameDataRoot)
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

            return File.Exists(path) ? Parse(StaffRoleSource.ReadText(path), path) : Empty;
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

    /// <summary>One version of the role definitions.</summary>
    public sealed class StaffRoleDefinitions
    {
        internal StaffRoleDefinitions(StaffRoleCatalog catalog, string version, string path)
        {
            this.Catalog = catalog;
            this.Version = version;
            this.Path = path;
        }

        public StaffRoleCatalog Catalog { get; private set; }

        /// <summary>The SHA-256 of the file's text, in hex; empty when there is no file.</summary>
        public string Version { get; private set; }

        /// <summary>The file they were read from.</summary>
        public string Path { get; private set; }
    }

    public enum StaffRoleReplaceOutcome
    {
        /// <summary>Stored, and in force here.</summary>
        Replaced,

        /// <summary>The definitions are not valid; nothing changed.</summary>
        Rejected,

        /// <summary>The definitions are no longer the version the caller edited; nothing changed.</summary>
        Stale,

        /// <summary>Another engine is replacing them; nothing changed.</summary>
        Busy,

        /// <summary>The file could not be written; nothing changed.</summary>
        Failed
    }

    /// <summary>
    /// The role definitions in force in this process. They start as the ones staff saved, or the shipped GmRoles.json while
    /// nobody has saved any, and are replaced while running: by <see cref="TryReplace"/> here, or by <see cref="Reload"/>
    /// after another engine did. Zone, chat and login share the saved file, which lives outside the build and outside
    /// GameData: a deploy does not replace it, and being allowed to edit GameData does not give anyone GM permissions.
    /// </summary>
    public sealed class StaffRoleSource
    {
        /// <summary>Names the saved file; unset, it is kept in the folder the engines already share.</summary>
        public const string PathVariable = "AO_REBIRTH_GMROLES_PATH";

        /// <summary>The private folder zone, chat and login share for session handoffs (ZoneHandoffStore); kept over deploys.</summary>
        const string SharedDirectoryVariable = "AO_REBIRTH_SESSION_OWNERSHIP_DIR";

        /// <summary>How long a replacement waits for one another engine is making.</summary>
        static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

        readonly object sync = new object();
        readonly string editedPath;
        StaffRoleDefinitions current;

        /// <summary>The version of the saved file that was last refused, so it is reported once.</summary>
        string refusedVersion;

        StaffRoleSource(StaffRoleDefinitions current, string editedPath)
        {
            this.current = current;
            this.editedPath = editedPath;
        }

        /// <summary>
        /// Reads the definitions in force. Throws <see cref="InvalidDataException"/> when the file is not valid.
        /// </summary>
        /// <param name="shippedPath">The build's GmRoles.json.</param>
        /// <param name="editedPath">Where saved definitions are kept; null when this process has no such place.</param>
        public static StaffRoleSource Open(string shippedPath, string editedPath)
        {
            string path = editedPath != null && File.Exists(editedPath) ? editedPath : shippedPath;
            StaffRoleDefinitions definitions = File.Exists(path)
                ? Read(path)
                : new StaffRoleDefinitions(StaffRoleCatalog.Empty, string.Empty, path);
            return new StaffRoleSource(definitions, editedPath);
        }

        /// <summary>Definitions that never change.</summary>
        public static implicit operator StaffRoleSource(StaffRoleCatalog catalog)
        {
            return catalog == null ? null : new StaffRoleSource(new StaffRoleDefinitions(catalog, string.Empty, string.Empty), null);
        }

        /// <summary>
        /// Where saved definitions are kept: <see cref="PathVariable"/>, else gm-roles/GmRoles.json in the shared folder. Null
        /// when neither is set (on Windows it is then in the user's local application data).
        /// </summary>
        public static string EditedPath()
        {
            string configured = Environment.GetEnvironmentVariable(PathVariable);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.GetFullPath(configured.Trim());
            }

            string shared = Environment.GetEnvironmentVariable(SharedDirectoryVariable);
            if (string.IsNullOrWhiteSpace(shared))
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                {
                    return null;
                }

                shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AORebirth");
            }

            return Path.Combine(Path.GetFullPath(shared), "gm-roles", StaffRoleCatalog.ConfigFileName);
        }

        public StaffRoleDefinitions Current
        {
            get { return Volatile.Read(ref this.current); }
        }

        public StaffRoleCatalog Catalog
        {
            get { return this.Current.Catalog; }
        }

        /// <summary>
        /// Takes up definitions another engine saved. True when they changed. Ones that cannot be read leave the current ones
        /// in force, and <paramref name="error"/> says why, once per version. A saved file that is gone changes nothing: going
        /// back to the shipped roles could give back what staff took away.
        /// </summary>
        public bool Reload(out string error)
        {
            error = null;
            if (this.editedPath == null)
            {
                return false;
            }

            lock (this.sync)
            {
                string version = null;
                try
                {
                    if (!File.Exists(this.editedPath))
                    {
                        return false;
                    }

                    string json = ReadText(this.editedPath);
                    version = VersionOf(json);
                    if (version == this.current.Version || version == this.refusedVersion)
                    {
                        return false;
                    }

                    Volatile.Write(ref this.current,
                        new StaffRoleDefinitions(StaffRoleCatalog.Parse(json, this.editedPath), version, this.editedPath));
                    this.refusedVersion = null;
                    return true;
                }
                catch (Exception exception) when (exception is InvalidDataException || exception is IOException
                    || exception is UnauthorizedAccessException)
                {
                    // A file that could not be read is tried again; one that was read and refused is not.
                    if (version != null)
                    {
                        this.refusedVersion = version;
                    }

                    error = exception.Message;
                    return false;
                }
            }
        }

        /// <summary>
        /// Checks <paramref name="json"/> (the whole content of a GmRoles.json), saves it for every engine and puts it in force
        /// here. The file is written whole beside the old one and then renamed over it. With
        /// <paramref name="expectedVersion"/> it is refused when that is not the version in force, so two editors cannot
        /// overwrite each other.
        /// </summary>
        public StaffRoleReplaceOutcome TryReplace(string json, string expectedVersion, out string reason)
        {
            StaffRoleCatalog catalog;
            try
            {
                catalog = StaffRoleCatalog.Parse(json, StaffRoleCatalog.ConfigFileName);
            }
            catch (InvalidDataException exception)
            {
                reason = exception.Message;
                return StaffRoleReplaceOutcome.Rejected;
            }

            if (this.editedPath == null)
            {
                reason = "This server has no place to keep edited GM roles: set " + PathVariable + ".";
                return StaffRoleReplaceOutcome.Failed;
            }

            lock (this.sync)
            {
                string temporary = null;
                try
                {
                    string directory = Path.GetDirectoryName(this.editedPath);
                    Directory.CreateDirectory(directory);
                    using (FileStream writer = LockForWriting(this.editedPath + ".lock"))
                    {
                        if (writer == null)
                        {
                            reason = "Another change of the GM roles is running.";
                            return StaffRoleReplaceOutcome.Busy;
                        }

                        string unreadable;
                        this.Reload(out unreadable);
                        if (expectedVersion != null && !string.Equals(expectedVersion, this.current.Version, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = "The GM roles changed since they were read.";
                            return StaffRoleReplaceOutcome.Stale;
                        }

                        temporary = Path.Combine(directory, StaffRoleCatalog.ConfigFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
                        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                            file.Write(bytes, 0, bytes.Length);
                            file.Flush(true);
                        }

                        MoveOver(temporary, this.editedPath);
                        temporary = null;
                        this.refusedVersion = null;
                        Volatile.Write(ref this.current, new StaffRoleDefinitions(catalog, VersionOf(json), this.editedPath));
                        reason = string.Empty;
                        return StaffRoleReplaceOutcome.Replaced;
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    reason = "The GM roles could not be saved: " + exception.Message;
                    return StaffRoleReplaceOutcome.Failed;
                }
                finally
                {
                    if (temporary != null)
                    {
                        try
                        {
                            File.Delete(temporary);
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                }
            }
        }

        /// <summary>The file's text, read without keeping another engine from renaming a new one over it.</summary>
        internal static string ReadText(string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        static StaffRoleDefinitions Read(string path)
        {
            string json = ReadText(path);
            return new StaffRoleDefinitions(StaffRoleCatalog.Parse(json, path), VersionOf(json), path);
        }

        static string VersionOf(string json)
        {
            using (SHA256 hash = SHA256.Create())
            {
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(json))).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        /// <summary>The file only one engine at a time can hold open, or null when another still held it after <see cref="LockWait"/>.</summary>
        static FileStream LockForWriting(string path)
        {
            DateTime until = DateTime.UtcNow + LockWait;
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (File.Exists(path))
                {
                    if (DateTime.UtcNow >= until)
                    {
                        return null;
                    }

                    Thread.Sleep(50);
                }
            }
        }

        /// <summary>Renames over the old file. Windows refuses while another engine is reading it, which takes a moment.</summary>
        static void MoveOver(string source, string target)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(source, target, true);
                    return;
                }
                catch (Exception exception) when (attempt < 20 && (exception is IOException || exception is UnauthorizedAccessException))
                {
                    Thread.Sleep(25);
                }
            }
        }
    }
}
