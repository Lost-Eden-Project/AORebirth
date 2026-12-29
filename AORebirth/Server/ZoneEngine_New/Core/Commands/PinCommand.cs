namespace ZoneEngine_New.Core.Commands
{
    using System;

    using AORebirth.Core.Security;

    using ZoneEngine_New.Core.Accounts;
    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// A command whose arguments are secret, and which staff run while their roles are locked: the dispatcher asks it, not a
    /// permission, who may run it, and gives logs and the audit event only <see cref="AuditArgs"/>.
    /// </summary>
    public interface IGmSecretCommand : IGmCommand
    {
        /// <summary>For anyone else the command does not exist.</summary>
        bool ExistsFor(Player player);

        /// <summary>The arguments that are not secret.</summary>
        string[] AuditArgs(string[] args);
    }

    /// <summary><c>.pin</c>: unlocks the account's GM roles for this login (<see cref="AccountPinService"/>).</summary>
    public sealed class PinCommand(AccountPinService pins, AccountSanctionService accounts) : IGmSecretCommand
    {
        public string Name => StaffPin.CommandName;

        public string Usage => ".pin <PIN> | change <old PIN> <new PIN> | set <target> <PIN>";

        public GmCommandHelp Help { get; } = new(
            "Unlocks your GM roles for this login, and changes or sets GM PINs.",
            [
                new(".pin <PIN>", "Unlocks your GM roles until you log out. The first one you type becomes your PIN."),
                new(".pin change <old PIN> <new PIN>", "Replaces your PIN."),
                new(".pin set <target> <PIN>", "Sets another account's PIN (role.grant, and every role it holds)."),
            ],
            [
                new(".pin set account:bob123 <PIN>", "Bob forgot his PIN."),
            ],
            "A PIN is 6 to 12 digits. Typed in say it unlocks the game; typed in a tell or a chat channel it unlocks chat too, "
            + "and nobody else sees it. After 5 wrong PINs the account waits 15 minutes. A forgotten PIN is reset by an "
            + "administrator or at the LoginEngine console (setpin).");

        public bool ExistsFor(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            return player.Access.Locked || player.Access.Roles.Count > 0;
        }

        public string[] AuditArgs(string[] args)
        {
            ArgumentNullException.ThrowIfNull(args);
            if (args.Length == 3 && Is(args[0], "set"))
                return StaffPin.LooksLikePin(args[1]) ? ["set"] : ["set", args[1]]; // The two the wrong way round.
            return args.Length == 3 && Is(args[0], "change") ? ["change"] : [];
        }

        /// <summary>Whether <paramref name="args"/> enter a PIN, which is allowed from a chat connection still locked.</summary>
        internal static bool IsEntry(string[] args) => args.Length == 1;

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            if (args.Length == 0)
                _ = pins.Ask(context.Player, context.Session, "Usage: " + Usage);
            else if (IsEntry(args))
                _ = pins.Enter(context.Player, context.Session, args[0]);
            else if (args.Length == 3 && Is(args[0], "change"))
                _ = pins.Change(context.Player, context.Session, args[1], args[2]);
            else if (args.Length == 3 && Is(args[0], "set"))
                _ = pins.Set(context.Player, context.Session, () => accounts.Resolve(args[1]), args[2]);
            else
                context.SendUsage("Usage: " + Usage);
        }

        static bool Is(string typed, string word) => string.Equals(typed, word, StringComparison.OrdinalIgnoreCase);
    }
}
