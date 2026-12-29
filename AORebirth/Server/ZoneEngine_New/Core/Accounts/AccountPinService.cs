namespace ZoneEngine_New.Core.Accounts
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Commands;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// GM PINs (account_gm_pins) on this zone: entering one unlocks the account's roles for the login that entered it. The
    /// unlock is kept on the character and in the database under that login's key (<see cref="IZoneSession.LoginKey"/>), so
    /// the next playfield, and another zone instance, find it again and another login does not. Database work and hashing run
    /// off the tick. No PIN is ever logged.
    /// </summary>
    public sealed class AccountPinService(StaffPins pins, AccountRoleService roles, IZoneLogger logger)
    {
        /// <summary>
        /// The hydration of a login, with the account's roles unlocked when this same login entered the PIN before. Reads the
        /// database only for an account with GM roles; when it cannot be read the roles stay locked. Off the tick.
        /// </summary>
        public CharacterHydrationResult Restore(CharacterHydrationResult hydration, string account, string loginKey)
        {
            ArgumentNullException.ThrowIfNull(hydration);
            StaffAccess access = hydration.Character.Access;
            if (access.Catalog == null || access is { Locked: false, Roles.Count: 0 })
                return hydration;
            try
            {
                if (!pins.IsUnlocked(account, loginKey))
                    return hydration;
            }
            catch (Exception exception)
            {
                logger.Error(exception, "The GM PIN state of character " + hydration.Character.Id.ToString(CultureInfo.InvariantCulture)
                    + " could not be read; it has to be entered again.");
                return hydration;
            }

            return hydration with
            {
                Character = hydration.Character with { Access = access.Catalog.Resolve(access.Held), StaffUnlockedLogin = loginKey }
            };
        }

        /// <summary>
        /// Checks <paramref name="pin"/> for the player's account, or makes it the account's first PIN, and unlocks its roles
        /// for this login. The answer goes to the player on their own tick.
        /// </summary>
        public Task Enter(Player player, IZoneSession session, string pin)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(session);
            string account = session.AccountName;
            string key = session.LoginKey;
            string by = NameOf(player);
            return Run(player, session, () =>
            {
                if (account.Length == 0 || key.Length == 0)
                    return ("This login has no account; log in again.", null);
                StaffPinResult result = pins.Enter(account, pin, key, by);
                Log(player, account, result);
                if (result.Outcome != StaffPinOutcome.Correct)
                    return (result.Message, null);
                string text = result.IsFirst ? result.Message : "PIN accepted.";
                return (StaffPin.Required ? text : text + " GM roles do not need it on this server yet.", () =>
                {
                    player.StaffUnlockedLogin = key;
                    roles.ApplyHeld(player, player.Access.Held);
                });
            });
        }

        /// <summary>A bare <c>.pin</c>: asks an account without a PIN to choose one, and gives any other <paramref name="usage"/>.</summary>
        public Task Ask(Player player, IZoneSession session, string usage)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(session);
            string account = session.AccountName;
            return Run(player, session, () => (account.Length == 0 || pins.HasPin(account) ? usage : StaffPin.ChooseText, null));
        }

        /// <summary>Replaces the player's own PIN, checking the old one as <see cref="Enter"/> does.</summary>
        public Task Change(Player player, IZoneSession session, string oldPin, string newPin)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(session);
            string account = session.AccountName;
            string key = session.LoginKey;
            string by = NameOf(player);
            return Run(player, session, () =>
            {
                if (account.Length == 0 || key.Length == 0)
                    return ("This login has no account; log in again.", null);
                if (StaffPin.Problem(newPin) is string problem)
                    return (problem, null);
                StaffPinResult result = pins.Change(account, oldPin, newPin, key, by);
                Log(player, account, result);
                if (result.Outcome != StaffPinOutcome.Correct)
                    return (result.Message, null);
                logger.Warn(string.Format(CultureInfo.InvariantCulture, "GM PIN changed account={0} by={1}", account, by));
                return ("Your GM PIN is changed.", () =>
                {
                    player.StaffUnlockedLogin = key;
                    roles.ApplyHeld(player, player.Access.Held);
                });
            });
        }

        /// <summary>
        /// Sets another account's PIN. Only for someone whose own PIN was entered in this login, whatever
        /// <see cref="StaffPin.Required"/> says, and who could grant every role the account holds: a stolen password must not
        /// be able to replace a PIN, nor a lesser GM an administrator's.
        /// </summary>
        public Task Set(Player player, IZoneSession session, Func<Task<(string? Account, string Error)>> resolve, string pin)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(resolve);
            StaffAccess access = player.Access;
            string by = NameOf(player);
            string own = session.AccountName;
            if (!player.IsStaffUnlocked)
                return Answer(player, session, "Enter your own PIN first: .pin <your PIN>.", null);
            if (!access.Has(StaffPermission.RoleGrant))
                return Answer(player, session, "You do not have the " + StaffPermission.RoleGrant + " permission.", null);
            if (StaffPin.Problem(pin) is string problem)
                return Answer(player, session, problem, null);

            return Run(player, session, async () =>
            {
                (string? account, string error) = await resolve().ConfigureAwait(false);
                if (account == null)
                    return (error, null);
                if (string.Equals(account, own, StringComparison.OrdinalIgnoreCase))
                    return ("Change your own with .pin change <old PIN> <new PIN>.", null);
                IReadOnlyList<string> held = await roles.Roles(account).ConfigureAwait(false);
                if (held.Count == 0)
                    return (account + " has no GM role.", null);
                // A role the definitions do not know could not be checked, so it is refused as well.
                string? beyond = held.FirstOrDefault(name => roles.Refusal(access, name, out _) != null);
                if (beyond != null)
                    return (account + " holds the role " + beyond + ", which you could not grant.", null);
                if (pins.Set(account, pin, by) is string refused)
                    return (refused, null);
                logger.Warn(string.Format(CultureInfo.InvariantCulture, "GM PIN set account={0} by={1}", account, by));
                // Whoever is in play unlocked with the old one is locked, here and on every other zone.
                await roles.RefreshEverywhere(account).ConfigureAwait(false);
                return ("The GM PIN of " + account + " is set. They enter it with .pin <PIN>.", null);
            });
        }

        void Log(Player player, string account, StaffPinResult result)
        {
            if (result.IsFirst)
            {
                // A warning, so one nobody expected is noticed: whoever has the password of an account without a PIN can choose it.
                logger.Warn(string.Format(CultureInfo.InvariantCulture, "GM PIN first set by its own account={0} character={1} by={2}",
                    account, player.Identity.Instance, NameOf(player)));
                return;
            }

            string line = string.Format(CultureInfo.InvariantCulture, "GM PIN {0} account={1} character={2} failures={3} waitSeconds={4}",
                result.Outcome, account, player.Identity.Instance, result.Failures, result.WaitSeconds);
            if (result.Outcome == StaffPinOutcome.Correct)
                logger.Info(line);
            else
                logger.Warn(line);
        }

        static string NameOf(Player player) => "gm:" + (string.IsNullOrEmpty(player.Name)
            ? player.Identity.Instance.ToString(CultureInfo.InvariantCulture)
            : player.Name);

        Task Run(Player player, IZoneSession session, Func<(string Text, Action? Apply)> work)
            => Run(player, session, () => Task.FromResult(work()));

        Task Run(Player player, IZoneSession session, Func<Task<(string Text, Action? Apply)>> work)
            => Task.Run(async () =>
            {
                string text;
                Action? apply;
                try
                {
                    (text, apply) = await work().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    logger.Error(exception, "A GM PIN could not be checked or set.");
                    (text, apply) = ("The PIN could not be checked. Try again.", null);
                }

                await Answer(player, session, text, apply).ConfigureAwait(false);
            });

        /// <summary>
        /// On the player's tick, and only while the login that asked is still the one playing the character; it may have
        /// changed playfield meanwhile, which is a new session of the same login.
        /// </summary>
        static Task Answer(Player player, IZoneSession session, string text, Action? apply)
        {
            player.Playfield?.DispatchPlayerProjection(player, () =>
            {
                if (player.Session is not { } now || !ReferenceEquals(now, session)
                    && (now.LoginKey.Length == 0 || !string.Equals(now.LoginKey, session.LoginKey, StringComparison.Ordinal)))
                    return;
                // The client reads angle brackets as markup and shows nothing of them.
                GmCommandFeedback.Send(now, player, text.Replace('<', '(').Replace('>', ')'));
                apply?.Invoke();
            });
            return Task.CompletedTask;
        }
    }
}
