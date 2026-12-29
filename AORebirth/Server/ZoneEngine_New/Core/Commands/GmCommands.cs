namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;

    using AORebirth.Core.Security;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;

    public sealed class GmCommandContext
    {
        public GmCommandContext(IZoneSession session, Player player, string[] args, IGmCommand? command = null)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            Player = player ?? throw new ArgumentNullException(nameof(player));
            Args = args ?? Array.Empty<string>();
            Command = command;
        }

        public IZoneSession Session { get; }

        public Player Player { get; }

        public string[] Args { get; }

        /// <summary>The command being run; null when a context is built outside the dispatcher.</summary>
        public IGmCommand? Command { get; }

        /// <summary>Whether the issuer's roles give <paramref name="permission"/> (an action inside a command).</summary>
        public bool Has(string permission) => Player.Access.Has(permission);

        /// <summary>
        /// Checks an action permission inside a command: false, with a red line naming the permission, when the issuer
        /// lacks it.
        /// </summary>
        public bool Require(string permission)
        {
            if (Has(permission))
                return true;
            GmCommandFeedback.SendError(Session, Player, "You do not have the " + permission + " permission.");
            return false;
        }

        /// <summary>
        /// A malformed call: <paramref name="problem"/> in red (default: invalid arguments), then a link to the
        /// command's help popup.
        /// </summary>
        public void SendUsage(string? problem = null)
        {
            if (Command == null)
            {
                GmCommandFeedback.Send(Session, Player, problem ?? "Invalid arguments.");
                return;
            }

            GmCommandFeedback.SendError(Session, Player, problem ?? "Invalid arguments for ." + Command.Name + ".");
            GmCommandFeedback.Send(Session, Player, GmCommandHelpAoml.BuildLink(Command));
        }

        /// <summary>Look-at player if selected, otherwise the command issuer.</summary>
        public Player ResolveSubject()
        {
            if (TryResolveSubject(out Player subject, requirePlayerTarget: false))
                return subject;
            return Player;
        }

        /// <summary>
        /// Look-at character (player or NPC) if selected, otherwise the command issuer.
        /// Sends feedback and returns false when a look-at target is set but is not a character.
        /// </summary>
        public bool TryResolveCharacter(out Character subject)
        {
            subject = Player;
            Identity target = Player.Target;
            if (target == Identity.None || target.Instance == 0 || target == Player.Identity)
                return true;

            Playfield? playfield = Player.Playfield;
            if (playfield == null)
            {
                GmCommandFeedback.Send(Session, Player, "Not on a playfield.");
                return false;
            }

            if (TryFindTargetCharacter(playfield, target, out subject))
                return true;

            subject = Player;
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            Identity canonical = CanbeAffected(target.Instance);
            if (registry.TryGet(target, out _) || registry.TryGet(canonical, out _))
            {
                GmCommandFeedback.Send(Session, Player, "Target is not a character.");
                return false;
            }

            GmCommandFeedback.Send(Session, Player, "Unknown target.");
            return false;
        }

        /// <summary>
        /// Resolves the look-at player when one is selected.
        /// When <paramref name="requirePlayerTarget"/> is true and a look-at target is set but is
        /// not a player, sends feedback and returns false (does not fall back to self).
        /// </summary>
        public bool TryResolveSubject(out Player subject, bool requirePlayerTarget = true)
        {
            subject = Player;
            Identity target = Player.Target;
            if (target == Identity.None || target.Instance == 0 || target == Player.Identity)
                return true;

            Playfield? playfield = Player.Playfield;
            if (playfield == null)
            {
                if (requirePlayerTarget)
                    GmCommandFeedback.Send(Session, Player, "Not on a playfield.");
                return !requirePlayerTarget;
            }

            if (TryFindTargetPlayer(playfield, target, out subject))
                return true;

            subject = Player;
            if (!requirePlayerTarget)
                return true;

            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            Identity canonical = CanbeAffected(target.Instance);
            if (registry.TryGet(target, out _) || registry.TryGet(canonical, out _))
            {
                GmCommandFeedback.Send(Session, Player, "Target is not a player.");
                return false;
            }

            GmCommandFeedback.Send(Session, Player, "Unknown target.");
            return false;
        }

        static bool TryFindTargetPlayer(Playfield playfield, Identity target, out Player subject)
        {
            if (TryFindTargetCharacter(playfield, target, out Character character) && character is Player player)
            {
                subject = player;
                return true;
            }

            subject = null!;
            return false;
        }

        static bool TryFindTargetCharacter(Playfield playfield, Identity target, out Character subject)
        {
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            if (registry.TryGet(target, out Dynel? dynel) && dynel is Character direct)
            {
                subject = direct;
                return true;
            }

            // Look-at sometimes carries a mismatched Type; characters are CanbeAffected.
            Identity canonical = CanbeAffected(target.Instance);
            if (target != canonical
                && registry.TryGet(canonical, out dynel)
                && dynel is Character byType)
            {
                subject = byType;
                return true;
            }

            if (playfield.GetRequiredService<PlayfieldManager>().FindPlayer(target.Instance, out Player found))
            {
                subject = found;
                return true;
            }

            subject = null!;
            return false;
        }

        static Identity CanbeAffected(int instance)
            => new Identity { Type = IdentityType.SimpleChar, Instance = instance };
    }

    /// <summary>
    /// A ".name args" command. Running it needs the permission <c>command.name</c> from one of the issuer's roles
    /// (Config/GmRoles.json); actions inside it check their own permissions with <see cref="GmCommandContext.Require"/>.
    /// </summary>
    public interface IGmCommand
    {
        string Name { get; }

        string Usage { get; }

        /// <summary>Verbose help: the popup for <c>-h</c>, a malformed call, or a failure.</summary>
        GmCommandHelp Help { get; }

        void Execute(GmCommandContext context);
    }

    public static class GmCommandFeedback
    {
        public static void Send(IZoneSession session, Player player, string text)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(text);

            session.Send(
                new ChatTextMessage
                {
                    Identity = player.Identity,
                    Text = text,
                    Unknown1 = 0,
                    Unknown2 = 0
                });
        }

        /// <summary>A command error line in red.</summary>
        public static void SendError(IZoneSession session, Player player, string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            Send(session, player, DiagAoml.Color(DiagAoml.Red, text.Replace("<", "(", StringComparison.Ordinal)
                .Replace(">", ")", StringComparison.Ordinal)));
        }

        public static void SendLines(
            IZoneSession session,
            Player player,
            IEnumerable<string> lines,
            int maxLines = 200)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(lines);

            int count = 0;
            foreach (string line in lines)
            {
                if (count >= maxLines)
                {
                    Send(session, player, "... truncated");
                    return;
                }

                Send(session, player, line);
                count++;
            }
        }
    }

    public sealed class GmCommandDispatcher
    {
        // Never changed once published: a module hot reload swaps in a new table, so playfield ticks read it without a lock.
        private Dictionary<string, IGmCommand> _commands;

        // Which module owns each module command, for a hot reload to replace exactly those.
        private readonly Dictionary<string, string> _moduleOwners = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _rebindSync = new();
        private readonly ZoneEngine_New.Core.Logging.IZoneLogger? _logger;
        private readonly StaffRoleSource? _roles;

        /// <summary>Calls waiting for their issuer's typed code (<see cref="IGmConfirmedCommand"/>).</summary>
        internal GmCommandConfirmation Confirmation { get; } = new();

        public GmCommandDispatcher(
            IEnumerable<IGmCommand> commands,
            ZoneEngine_New.Core.Modules.ZoneModuleHost? modules = null,
            ZoneEngine_New.Core.Logging.IZoneLogger? logger = null,
            StaffRoleSource? roles = null)
        {
            ArgumentNullException.ThrowIfNull(commands);
            _logger = logger;
            _roles = roles;
            var table = new Dictionary<string, IGmCommand>(StringComparer.OrdinalIgnoreCase);
            foreach (IGmCommand command in commands)
            {
                ArgumentNullException.ThrowIfNull(command);
                table[command.Name] = command;
            }

            // Module commands never replace a built-in: a clash unloads that module (BindGmCommands).
            if (modules != null)
            {
                foreach ((string moduleId, AORebirth.Modules.Commands.ModuleGmCommand command) in modules.BindGmCommands(table.Keys.ToArray()))
                {
                    table.Add(command.Name, new ZoneEngine_New.Core.Modules.ModuleGmCommandAdapter(moduleId, command, logger));
                    _moduleOwners[command.Name] = moduleId;
                }

                modules.AttachGmCommandBinder(RebindModule);
            }

            WarnUngranted(table.Keys);
            _commands = table;
        }

        /// <summary>The permission that runs <paramref name="command"/>: <c>command.name</c>.</summary>
        public static string PermissionOf(IGmCommand command) => StaffPermission.ForCommand(command.Name);

        /// <summary>Every command registered now, by name, and the id of the module that added it (null for a built-in).</summary>
        public IReadOnlyList<(IGmCommand Command, string? ModuleId)> Registered()
        {
            lock (_rebindSync)
                return Volatile.Read(ref _commands).Values
                    .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(command => (command, _moduleOwners.GetValueOrDefault(command.Name)))
                    .ToArray();
        }

        /// <summary>A command no role grants cannot be run by anyone; say so at startup rather than leave it a mystery.</summary>
        void WarnUngranted(IEnumerable<string> names)
        {
            if (_roles == null || _logger == null)
                return;
            StaffRoleCatalog catalog = _roles.Catalog;
            foreach (string name in names)
            {
                string permission = StaffPermission.ForCommand(name);
                if (!catalog.Roles.Values.Any(role => role.EffectivePermissions.Any(granted => StaffPermission.Covers(granted, permission))))
                    _logger.Warn("No role in " + StaffRoleCatalog.ConfigFileName + " grants " + permission + "; nobody can run ." + name + ".");
            }
        }

        /// <summary>
        /// Replaces the commands of one module (a hot reload): its old ones go, the new ones come in. Null when done;
        /// otherwise why nothing changed (a name already taken).
        /// </summary>
        string? RebindModule(string moduleId, IReadOnlyList<AORebirth.Modules.Commands.ModuleGmCommand> commands)
        {
            lock (_rebindSync)
            {
                var table = new Dictionary<string, IGmCommand>(Volatile.Read(ref _commands), StringComparer.OrdinalIgnoreCase);
                string[] previous = _moduleOwners.Where(x => string.Equals(x.Value, moduleId, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Key).ToArray();
                foreach (string name in previous)
                    table.Remove(name);

                foreach (AORebirth.Modules.Commands.ModuleGmCommand command in commands)
                {
                    if (table.ContainsKey(command.Name))
                        return "Module " + moduleId + " GM command ." + command.Name + " clashes with an existing command.";
                    table[command.Name] = new ZoneEngine_New.Core.Modules.ModuleGmCommandAdapter(moduleId, command, _logger);
                }

                WarnUngranted(commands.Select(c => c.Name));
                foreach (string name in previous)
                    _moduleOwners.Remove(name);
                foreach (AORebirth.Modules.Commands.ModuleGmCommand command in commands)
                    _moduleOwners[command.Name] = moduleId;
                Volatile.Write(ref _commands, table);
                return null;
            }
        }

        /// <summary>
        /// Runs <paramref name="text"/> when it is a ".name args" command line (vicinity chat, or a chat-server channel
        /// or tell relayed through World). False when it is not a command. <paramref name="lockedChat"/>: it came through a
        /// chat connection that has not entered the account's GM PIN.
        /// </summary>
        public bool TryExecuteText(IZoneSession session, Player player, string? text, bool lockedChat = false)
        {
            if (string.IsNullOrEmpty(text) || text[0] != '.')
                return false;

            string trimmed = text.TrimStart('.');
            string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return true;

            string[] args = parts.Length > 1 ? parts[1..] : Array.Empty<string>();
            // EXPLOIT guard: chat needs only the account's password, so a stolen one could connect to chat as a GM in play
            // and have the commands it relayed run with the roles that GM had unlocked.
            // With the PIN not required yet it still changes and sets none.
            bool pin = string.Equals(parts[0], StaffPin.CommandName, StringComparison.OrdinalIgnoreCase);
            if (lockedChat && player.Access.Roles.Count > 0 && !(pin && PinCommand.IsEntry(args)) && (StaffPin.Required || pin))
            {
                GmCommandFeedback.SendError(session, player,
                    "This chat connection has not entered your PIN. Type .pin and your PIN here first, or use the command in say.");
                return true;
            }

            TryExecute(session, player, parts[0], args);
            return true;
        }

        public void TryExecute(IZoneSession session, Player player, string name, string[] args)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(name);
            args ??= Array.Empty<string>();

            StaffAccess access = player.Access;
            Dictionary<string, IGmCommand> commands = Volatile.Read(ref _commands);
            bool confirmed = string.Equals(name, GmCommandConfirmation.CommandName, StringComparison.OrdinalIgnoreCase);
            IGmCommand? command;
            if (confirmed)
            {
                // The issuer's roles are checked again below, as they are now.
                command = Confirmation.Redeem(player, args, out args, out string refused);
                if (command == null)
                {
                    GmCommandFeedback.SendError(session, player, refused);
                    return;
                }
            }
            else if (!commands.TryGetValue(name, out command) || command is IGmSecretCommand hidden && !hidden.ExistsFor(player))
            {
                GmCommandFeedback.SendError(session, player, "Unknown command: ." + name);
                GmCommandFeedback.Send(session, player, GmCommandHelpAoml.BuildIndexLink(commands.Values, access));
                return;
            }

            // A command the issuer's roles do not grant answers the same as an unknown one would not: it is named, so
            // a GM can ask for the right role, but nothing about it runs or is shown.
            string permission = PermissionOf(command);
            var secret = command as IGmSecretCommand;
            if (secret == null && !access.Has(permission))
            {
                GmCommandFeedback.SendError(session, player, "You do not have the " + permission + " permission.");
                return;
            }

            var context = new GmCommandContext(session, player, args, command);
            if (GmCommandHelpAoml.IsHelpRequest(args))
            {
                GmCommandFeedback.Send(session, player, GmCommandHelpAoml.BuildLink(command));
                return;
            }

            if (!confirmed && command is IGmConfirmedCommand guarded && guarded.NeedsConfirmation(context))
            {
                GmCommandFeedback.Send(session, player, Confirmation.Ask(player, command, args));
                return;
            }

            // What logs and the audit event are given.
            string[] shown = secret == null ? args : secret.AuditArgs(args);
            int gmLevel = access.GmLevel;
            Playfield? issuedOn = player.Playfield;
            // Every executed command is logged with what it cost the tick it ran on: a 270 ms, 725 MB text command on
            // Lost Eden (2026-12-20) could not be attributed because nothing recorded which command a GM had run.
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                using (Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.Gm,
                    Modules.ModuleHooks.SourceOf(player) with { Detail = command.Name, DetailId = gmLevel }))
                    command.Execute(context);
            }
            catch (Exception exception)
            {
                LogExecuted(player, command.Name, shown, startedAt, allocatedBefore, "failed: " + exception.Message);
                context.SendUsage(string.Format(CultureInfo.InvariantCulture, "Command failed: {0}", exception.Message));
                return;
            }

            LogExecuted(player, command.Name, shown, startedAt, allocatedBefore, "ok");

            // Only a command that ran is audited; a refusal for permission or a throw raises nothing.
            Modules.ModuleHooks.GmCommandUsed(issuedOn, player, command.Name, shown, gmLevel, permission, access.Roles,
                AORebirth.Modules.Events.GmCommandOutcome.Executed);
        }

        void LogExecuted(Player player, string name, string[] args, long startedAt, long allocatedBefore, string outcome)
        {
            if (_logger == null)
                return;

            double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            long allocatedKb = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / 1024;
            _logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "GM command .{0} {1} by {2} ({3}) on playfield {4}: {5}, {6:F1} ms, {7} KB allocated",
                name,
                string.Join(' ', args),
                player.Name ?? string.Empty,
                player.Identity.Instance,
                player.Playfield?.Identity.Instance ?? 0,
                outcome,
                elapsedMs,
                allocatedKb));
        }
    }
}
