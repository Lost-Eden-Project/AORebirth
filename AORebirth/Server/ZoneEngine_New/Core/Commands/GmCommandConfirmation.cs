namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Globalization;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// A command with a call that hurts someone or cannot be undone. The dispatcher runs such a call only once its issuer
    /// has typed the code it answers with.
    /// </summary>
    public interface IGmConfirmedCommand : IGmCommand
    {
        /// <summary>
        /// Whether this call must be confirmed. Only a call that would do something: a malformed one, or one the issuer
        /// may not make, is false and is refused by <see cref="IGmCommand.Execute"/> as always.
        /// </summary>
        bool NeedsConfirmation(GmCommandContext context);
    }

    /// <summary>
    /// EXPLOIT guard: a link a player sends can make a GM's client send any command, without asking. It cannot know the
    /// code answered to that GM alone. A wrong code drops the waiting command and refuses new ones for a while, so one
    /// link full of guesses gets a single try.
    /// </summary>
    internal sealed class GmCommandConfirmation
    {
        public const string CommandName = "confirm";
        const long WaitMs = 60_000;
        const long PenaltyMs = 60_000;

        sealed class Waiting
        {
            public IGmCommand? Command;
            public string[] Args = Array.Empty<string>();
            public int Code;
            public long ExpiresAt;
            public long RefusedUntil;
        }

        readonly ConditionalWeakTable<Player, Waiting> _waiting = new();

        /// <summary>Milliseconds; a test sets its own.</summary>
        internal Func<long> Clock { get; set; } = () => Environment.TickCount64;

        /// <summary>Holds the call until its code comes. Returns the line for the issuer.</summary>
        public string Ask(Player player, IGmCommand command, string[] args)
        {
            Waiting waiting = _waiting.GetOrCreateValue(player);
            lock (waiting)
            {
                long now = Clock();
                if (now < waiting.RefusedUntil)
                    return string.Format(CultureInfo.InvariantCulture,
                        "A wrong code was entered. Commands that need one are refused for {0} more seconds.",
                        (waiting.RefusedUntil - now + 999) / 1000);
                waiting.Command = command;
                waiting.Args = (string[])args.Clone();
                waiting.Code = RandomNumberGenerator.GetInt32(10_000, 100_000);
                waiting.ExpiresAt = now + WaitMs;
                return string.Format(CultureInfo.InvariantCulture,
                    "To run .{0} {1} type .{2} {3} within {4} seconds. If you did not type that command, ignore this.",
                    command.Name, AORebirth.Core.Text.PlayerText.Plain(string.Join(' ', args)), CommandName, waiting.Code, WaitMs / 1000);
            }
        }

        /// <summary>The call the code was for, once. Null with the reason in <paramref name="refused"/>.</summary>
        public IGmCommand? Redeem(Player player, string[] typed, out string[] args, out string refused)
        {
            args = Array.Empty<string>();
            if (!_waiting.TryGetValue(player, out Waiting? waiting))
            {
                refused = "Nothing is waiting to be confirmed.";
                return null;
            }

            lock (waiting)
            {
                IGmCommand? command = waiting.Command;
                waiting.Command = null;
                long now = Clock();
                if (command == null || now >= waiting.ExpiresAt)
                {
                    refused = "Nothing is waiting to be confirmed.";
                    return null;
                }

                if (typed.Length != 1 || !int.TryParse(typed[0], NumberStyles.None, CultureInfo.InvariantCulture, out int code)
                    || code != waiting.Code)
                {
                    waiting.RefusedUntil = now + PenaltyMs;
                    refused = "That is not the code. The command was dropped.";
                    return null;
                }

                args = waiting.Args;
                refused = string.Empty;
                return command;
            }
        }
    }
}
