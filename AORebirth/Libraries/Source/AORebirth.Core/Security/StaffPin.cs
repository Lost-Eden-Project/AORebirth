namespace AORebirth.Core.Security
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Globalization;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.RegularExpressions;

    using AORebirth.Core.Encryption;

    // Compiled into ZoneEngine_New, ChatEngine and LoginEngine: keep to C# 7.3 and no nullable annotations.

    /// <summary>
    /// The GM PIN: with <see cref="Required"/> on, an account's GM roles give nothing until its PIN is entered after
    /// logging in, so a stolen password alone gives no GM powers.
    /// </summary>
    public static class StaffPin
    {
        /// <summary>1 or true locks GM roles until the PIN is entered. Read when an engine starts; set it on zone and chat alike.</summary>
        public const string RequiredVariable = "AO_REBIRTH_GM_PIN_REQUIRED";

        /// <summary>The command, without its dot.</summary>
        public const string CommandName = "pin";

        public const int MinLength = 6;

        public const int MaxLength = 12;

        /// <summary>Wrong PINs in a row before the account has to wait.</summary>
        public const int MaxFailures = 5;

        /// <summary>The wait, and how long a wrong PIN counts.</summary>
        public const int LockoutSeconds = 15 * 60;

        /// <summary>What someone whose account has no PIN is told. No angle brackets: the client reads them as markup.</summary>
        public static readonly string ChooseText = "You have no GM PIN yet. To choose it, type .pin and the PIN you want, "
            + MinLength + " to " + MaxLength + " digits.";

        /// <summary>Whether GM roles are locked until the PIN is entered.</summary>
        public static bool Required { get; set; } = IsOn(Environment.GetEnvironmentVariable(RequiredVariable));

        public static bool IsOn(string value)
        {
            string trimmed = value == null ? string.Empty : value.Trim();
            return trimmed == "1" || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Why <paramref name="pin"/> cannot be a PIN, or null when it can.</summary>
        public static string Problem(string pin)
        {
            bool ok = pin != null && pin.Length >= MinLength && pin.Length <= MaxLength;
            for (int i = 0; ok && i < pin.Length; i++)
            {
                ok = pin[i] >= '0' && pin[i] <= '9';
            }

            return ok ? null : "A PIN is " + MinLength + " to " + MaxLength + " digits.";
        }

        /// <summary>
        /// Whether a line staff typed looks like a PIN entry gone wrong, which must not be said, relayed or logged: digits as
        /// long as a PIN, alone or anywhere behind a first word that is "pin" or a slip of it (pni, pim, pinn), with or
        /// without the dot and the space.
        /// </summary>
        public static bool LooksLikePin(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            int start = 0;
            while (start < text.Length && !char.IsLetterOrDigit(text[start]))
            {
                start++;
            }

            int end = start;
            while (end < text.Length && char.IsLetter(text[end]))
            {
                end++;
            }

            if (end == start)
            {
                // No word: only a line that is nothing but the digits.
                return OnlyDigits.IsMatch(text);
            }

            return IsNearlyPin(text.Substring(start, end - start).ToLowerInvariant()) && PinDigits.IsMatch(text, end);
        }

        static readonly Regex OnlyDigits = new Regex(@"^\W*[0-9]{6,12}\W*$", RegexOptions.CultureInvariant);

        static readonly Regex PinDigits = new Regex("[0-9]{6,}", RegexOptions.CultureInvariant);

        /// <summary>"pin" with a letter wrong, missing, doubled or added, or its letters in another order.</summary>
        static bool IsNearlyPin(string word)
        {
            if (word.Length < 2 || word.Length > 5)
            {
                return false;
            }

            if (word.Trim('p', 'i', 'n').Length == 0)
            {
                return true;
            }

            if (word.Length == 3)
            {
                int same = (word[0] == 'p' ? 1 : 0) + (word[1] == 'i' ? 1 : 0) + (word[2] == 'n' ? 1 : 0);
                return same == 2;
            }

            for (int i = 0; word.Length == 4 && i < 4; i++)
            {
                if (word.Remove(i, 1) == CommandName)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Splits a ".pin args" line (any number of dots, any case). False when <paramref name="text"/> is another line.
        /// </summary>
        public static bool TryReadCommand(string text, out string[] args)
        {
            args = new string[0];
            string trimmed = text == null ? string.Empty : text.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] != '.')
            {
                return false;
            }

            string[] parts = trimmed.TrimStart('.').Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !string.Equals(parts[0], CommandName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            args = new string[parts.Length - 1];
            Array.Copy(parts, 1, args, 0, args.Length);
            return true;
        }

        /// <summary>
        /// What an unlock is tied to: the cookies World gave this login. The client shows the same ones for every zone change,
        /// to every zone instance, and gets new ones at its next login. Only their hash is kept.
        /// </summary>
        public static string LoginKey(int characterId, uint cookie1, uint cookie2)
        {
            using (SHA256 hash = SHA256.Create())
            {
                byte[] bytes = Encoding.ASCII.GetBytes("gm-pin:" + characterId.ToString(CultureInfo.InvariantCulture) + ":"
                    + cookie1.ToString("x8", CultureInfo.InvariantCulture) + cookie2.ToString("x8", CultureInfo.InvariantCulture));
                return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
            }
        }
    }

    public enum StaffPinOutcome
    {
        Correct,
        Wrong,

        /// <summary>The account has no PIN, and what was typed cannot be its first: its roles stay locked until one is chosen or set.</summary>
        NotSet,

        /// <summary>The account had no PIN, but got one while this one was being made its first. Nothing was checked or changed.</summary>
        SetMeanwhile,

        /// <summary>Too many wrong PINs: nothing was checked.</summary>
        LockedOut
    }

    /// <summary>What entering a PIN did.</summary>
    public sealed class StaffPinResult
    {
        public StaffPinResult(StaffPinOutcome outcome, int failures, int waitSeconds, string pinHash = null, bool isFirst = false)
        {
            this.IsFirst = isFirst;
            this.PinHash = pinHash;
            this.Outcome = outcome;
            this.Failures = failures;
            this.WaitSeconds = waitSeconds;
        }

        public StaffPinOutcome Outcome { get; private set; }

        /// <summary>The stored hash the PIN matched, for <see cref="StaffPins.IsCurrent"/>; null unless it was right.</summary>
        public string PinHash { get; private set; }

        /// <summary>The account had no PIN and this one is now its PIN.</summary>
        public bool IsFirst { get; private set; }

        /// <summary>Wrong PINs in a row, this one included.</summary>
        public int Failures { get; private set; }

        /// <summary>Seconds until another PIN is accepted; 0 when one is now.</summary>
        public int WaitSeconds { get; private set; }

        /// <summary>The line for the one who typed it; empty when it was the account's PIN already.</summary>
        public string Message
        {
            get
            {
                switch (this.Outcome)
                {
                    case StaffPinOutcome.Correct:
                        return this.IsFirst
                            ? "New GM PIN set: the one you just typed is now this account's PIN. If you mistyped it, ask an administrator to reset it."
                            : string.Empty;
                    case StaffPinOutcome.NotSet:
                        return StaffPin.ChooseText;
                    case StaffPinOutcome.SetMeanwhile:
                        return "Your PIN was not set: this account was given a GM PIN a moment ago. Type .pin and that PIN.";
                    case StaffPinOutcome.LockedOut:
                        return "Too many wrong PINs. Try again in " + Minutes(this.WaitSeconds) + ".";
                    default:
                        return this.WaitSeconds > 0
                            ? "Wrong PIN. Too many wrong PINs: try again in " + Minutes(this.WaitSeconds) + "."
                            : "Wrong PIN (" + this.Failures + " of " + StaffPin.MaxFailures + ").";
                }
            }
        }

        static string Minutes(int seconds)
        {
            int minutes = Math.Max(1, (seconds + 59) / 60);
            return minutes + (minutes == 1 ? " minute" : " minutes");
        }
    }

    /// <summary>An account_gm_pins row while an attempt is charged to it.</summary>
    public struct StaffPinCharge
    {
        /// <summary>The stored hash; null when the account has no PIN.</summary>
        public string PinHash;

        /// <summary>Wrong PINs in a row with this attempt counted as one.</summary>
        public int Failures;

        /// <summary>Seconds the account still had to wait before this attempt; above 0 the attempt was refused.</summary>
        public int RefusedForSeconds;
    }

    /// <summary>The account_gm_pins rows, by login account name.</summary>
    public interface IStaffPinStore
    {
        /// <summary>
        /// Counts an attempt as wrong before it is checked, in one transaction on the account's row, so attempts made at
        /// the same time, from any engine, cannot get past the limit. Refused, and not counted, while the account waits.
        /// </summary>
        StaffPinCharge Charge(string account);

        /// <summary>
        /// Clears the failures and, with <paramref name="loginKey"/>, records the login it unlocked. False when the PIN is no
        /// longer <paramref name="pinHash"/> (it was changed meanwhile).
        /// </summary>
        bool Succeed(string account, string pinHash, string loginKey);

        /// <summary>Whether <paramref name="loginKey"/> is the login the account's PIN last unlocked.</summary>
        bool IsUnlocked(string account, string loginKey);

        /// <summary>Sets the PIN, clears the failures and the unlocked login. False when there is no such account.</summary>
        bool Set(string account, string pinHash, string setBy);

        /// <summary>
        /// Gives an account that holds a GM role and has no PIN its first one, unlocked for <paramref name="loginKey"/> when
        /// that is not null, in one write. False, and nothing changed, when it has a PIN already.
        /// </summary>
        bool SetFirst(string account, string pinHash, string setBy, string loginKey);

        /// <summary>Whether the account has a PIN.</summary>
        bool HasPin(string account);

        /// <summary>
        /// Puts <paramref name="newHash"/> in place of <paramref name="oldHash"/>, unlocked for <paramref name="loginKey"/>, in one
        /// write. False, and nothing changed, when the PIN is no longer <paramref name="oldHash"/>.
        /// </summary>
        bool Replace(string account, string oldHash, string newHash, string setBy, string loginKey);

        /// <summary>Whether the account's PIN is still <paramref name="pinHash"/>.</summary>
        bool IsCurrent(string account, string pinHash);

        /// <summary>Removes the PIN: the next one entered for the account becomes its PIN. False when it had none.</summary>
        bool Clear(string account);

        /// <summary>Every account holding a GM role, and whether it has a PIN.</summary>
        IReadOnlyList<KeyValuePair<string, bool>> StaffAccounts();
    }

    /// <summary>Entering and setting GM PINs over an <see cref="IStaffPinStore"/>. Slow on purpose (the hash): never on a tick.</summary>
    public sealed class StaffPins
    {
        readonly IStaffPinStore store;

        public StaffPins(IStaffPinStore store)
        {
            if (store == null)
            {
                throw new ArgumentNullException("store");
            }

            this.store = store;
        }

        /// <summary>
        /// Checks <paramref name="pin"/>. When it is right, <paramref name="loginKey"/> is the login the account is unlocked
        /// for; null (a chat connection keeps its own unlock) leaves the recorded one alone. For an account with GM roles and no
        /// PIN it becomes the PIN, set by <paramref name="setBy"/>.
        /// </summary>
        public StaffPinResult Enter(string account, string pin, string loginKey, string setBy)
        {
            string ignored;
            StaffPinResult result = this.Enter(account, pin, loginKey, out ignored);
            if (result.Outcome != StaffPinOutcome.NotSet || StaffPin.Problem(pin) != null)
            {
                return result;
            }

            string hash = PasswordHash.CreateHash(pin);
            // EXPLOIT guard: another login, or an administrator, may have set one since; that one stays.
            if (this.store.SetFirst(account, hash, setBy, loginKey))
            {
                return new StaffPinResult(StaffPinOutcome.Correct, 0, 0, hash, true);
            }

            return this.store.HasPin(account) ? new StaffPinResult(StaffPinOutcome.SetMeanwhile, 0, 0) : result;
        }

        public bool HasPin(string account)
        {
            return this.store.HasPin(account);
        }

        StaffPinResult Enter(string account, string pin, string loginKey, out string pinHash)
        {
            StaffPinCharge charge = this.store.Charge(account);
            pinHash = charge.PinHash;
            if (charge.PinHash == null)
            {
                return new StaffPinResult(StaffPinOutcome.NotSet, 0, 0);
            }

            if (charge.RefusedForSeconds > 0)
            {
                return new StaffPinResult(StaffPinOutcome.LockedOut, charge.Failures, charge.RefusedForSeconds);
            }

            if (StaffPin.Problem(pin) == null && PasswordHash.ValidatePassword(pin, charge.PinHash)
                && this.store.Succeed(account, charge.PinHash, loginKey))
            {
                return new StaffPinResult(StaffPinOutcome.Correct, 0, 0, charge.PinHash);
            }

            return new StaffPinResult(StaffPinOutcome.Wrong, charge.Failures,
                charge.Failures >= StaffPin.MaxFailures ? StaffPin.LockoutSeconds : 0);
        }

        public bool IsUnlocked(string account, string loginKey)
        {
            return !string.IsNullOrEmpty(account) && !string.IsNullOrEmpty(loginKey) && this.store.IsUnlocked(account, loginKey);
        }

        /// <summary>
        /// Sets the account's PIN; whoever is unlocked with the old one is locked. Null when done, else why not. Who may do
        /// this is the caller's to decide.
        /// </summary>
        public string Set(string account, string pin, string setBy)
        {
            string problem = StaffPin.Problem(pin);
            if (problem != null)
            {
                return problem;
            }

            return this.store.Set(account, PasswordHash.CreateHash(pin), setBy) ? null : "No account named " + account + ".";
        }

        /// <summary>Replaces the PIN after checking the old one, as <see cref="Enter"/> does; this login stays unlocked.</summary>
        public StaffPinResult Change(string account, string oldPin, string newPin, string loginKey, string setBy)
        {
            string oldHash;
            StaffPinResult result = this.Enter(account, oldPin, loginKey, out oldHash);
            if (result.Outcome != StaffPinOutcome.Correct)
            {
                return result;
            }

            string newHash = PasswordHash.CreateHash(newPin);
            // EXPLOIT guard: an administrator who reset the PIN while the old one was being checked must not be overwritten.
            return this.store.Replace(account, oldHash, newHash, setBy, loginKey)
                ? new StaffPinResult(StaffPinOutcome.Correct, 0, 0, newHash)
                : new StaffPinResult(StaffPinOutcome.Wrong, 0, 0);
        }

        /// <summary>Whether the PIN a <see cref="StaffPinResult.PinHash"/> was right for is still the account's.</summary>
        public bool IsCurrent(string account, string pinHash)
        {
            return !string.IsNullOrEmpty(account) && !string.IsNullOrEmpty(pinHash) && this.store.IsCurrent(account, pinHash);
        }

        public bool Clear(string account)
        {
            return this.store.Clear(account);
        }

        public IReadOnlyList<KeyValuePair<string, bool>> StaffAccounts()
        {
            return this.store.StaffAccounts();
        }
    }

    /// <summary>The account_gm_pins table. All times are the database's, so engines on different clocks agree.</summary>
    public sealed class SqlStaffPinStore : IStaffPinStore
    {
        /// <summary>account_gm_pins.SetBy is VARCHAR(64).</summary>
        const int MaxSetByLength = 64;

        readonly Func<IDbConnection> open;

        /// <param name="open">An open connection to the game database; disposed after each call.</param>
        public SqlStaffPinStore(Func<IDbConnection> open)
        {
            if (open == null)
            {
                throw new ArgumentNullException("open");
            }

            this.open = open;
        }

        public StaffPinCharge Charge(string account)
        {
            using (IDbConnection connection = this.open())
            using (IDbTransaction transaction = connection.BeginTransaction())
            {
                var charge = new StaffPinCharge();
                int accountId;
                using (IDbCommand read = Command(connection, transaction,
                    "SELECT p.AccountId, p.PinHash, "
                    + "CASE WHEN p.LastFailedAtUtc > UTC_TIMESTAMP(6) - INTERVAL " + StaffPin.LockoutSeconds + " SECOND THEN p.Failures ELSE 0 END, "
                    + "CASE WHEN p.LockedUntilUtc > UTC_TIMESTAMP(6) THEN TIMESTAMPDIFF(SECOND, UTC_TIMESTAMP(6), p.LockedUntilUtc) + 1 ELSE 0 END "
                    + "FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId WHERE l.Username=@account FOR UPDATE",
                    "@account", account))
                using (IDataReader row = read.ExecuteReader())
                {
                    if (!row.Read())
                    {
                        return charge;
                    }

                    accountId = Convert.ToInt32(row.GetValue(0), CultureInfo.InvariantCulture);
                    charge.PinHash = row.GetString(1);
                    charge.Failures = Convert.ToInt32(row.GetValue(2), CultureInfo.InvariantCulture);
                    charge.RefusedForSeconds = Convert.ToInt32(row.GetValue(3), CultureInfo.InvariantCulture);
                }

                if (charge.RefusedForSeconds > 0)
                {
                    return charge;
                }

                // A wait that is over starts the count again.
                charge.Failures = charge.Failures >= StaffPin.MaxFailures ? 1 : charge.Failures + 1;
                using (IDbCommand write = Command(connection, transaction,
                    "UPDATE account_gm_pins SET Failures=@failures, LastFailedAtUtc=UTC_TIMESTAMP(6), LockedUntilUtc="
                    + (charge.Failures >= StaffPin.MaxFailures
                        ? "UTC_TIMESTAMP(6) + INTERVAL " + StaffPin.LockoutSeconds + " SECOND"
                        : "NULL")
                    + " WHERE AccountId=@id",
                    "@failures", charge.Failures, "@id", accountId))
                {
                    write.ExecuteNonQuery();
                }

                transaction.Commit();
                return charge;
            }
        }

        public bool Succeed(string account, string pinHash, string loginKey)
        {
            using (IDbConnection connection = this.open())
            {
                using (IDbCommand write = Command(connection, null,
                    "UPDATE account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId SET p.Failures=0, p.LastFailedAtUtc=NULL, "
                    + "p.LockedUntilUtc=NULL"
                    + (loginKey == null ? string.Empty : ", p.UnlockedLogin=@key, p.UnlockedAtUtc=UTC_TIMESTAMP(6)")
                    + " WHERE l.Username=@account AND p.PinHash=@hash",
                    "@key", loginKey, "@account", account, "@hash", pinHash))
                {
                    write.ExecuteNonQuery();
                }

                // Read back: the affected-row count depends on the connection's matched/changed setting.
                return Count(connection,
                    "SELECT COUNT(*) FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId "
                    + "WHERE l.Username=@account AND p.PinHash=@hash" + (loginKey == null ? string.Empty : " AND p.UnlockedLogin=@key"),
                    "@account", account, "@hash", pinHash, "@key", loginKey) == 1;
            }
        }

        public bool IsUnlocked(string account, string loginKey)
        {
            using (IDbConnection connection = this.open())
            {
                return Count(connection,
                    "SELECT COUNT(*) FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId "
                    + "WHERE l.Username=@account AND p.UnlockedLogin=@key", "@account", account, "@key", loginKey) == 1;
            }
        }

        public bool Set(string account, string pinHash, string setBy)
        {
            string by = Shorten(setBy);
            using (IDbConnection connection = this.open())
            {
                using (IDbCommand write = Command(connection, null,
                    "INSERT INTO account_gm_pins (AccountId, PinHash, SetAtUtc, SetBy) "
                    + "SELECT Id, @hash, UTC_TIMESTAMP(6), @by FROM login WHERE Username=@account LIMIT 1 "
                    + "ON DUPLICATE KEY UPDATE PinHash=@hash, SetAtUtc=UTC_TIMESTAMP(6), SetBy=@by, Failures=0, LastFailedAtUtc=NULL, "
                    + "LockedUntilUtc=NULL, UnlockedLogin=NULL, UnlockedAtUtc=NULL",
                    "@hash", pinHash, "@by", by, "@account", account))
                {
                    write.ExecuteNonQuery();
                }

                return IsCurrent(connection, account, pinHash);
            }
        }

        public bool SetFirst(string account, string pinHash, string setBy, string loginKey)
        {
            using (IDbConnection connection = this.open())
            {
                using (IDbCommand write = Command(connection, null,
                    "INSERT INTO account_gm_pins (AccountId, PinHash, SetAtUtc, SetBy"
                    + (loginKey == null ? string.Empty : ", UnlockedLogin, UnlockedAtUtc") + ") "
                    + "SELECT l.Id, @hash, UTC_TIMESTAMP(6), @by" + (loginKey == null ? string.Empty : ", @key, UTC_TIMESTAMP(6)")
                    + " FROM login l WHERE l.Username=@account AND EXISTS (SELECT 1 FROM account_gm_roles r WHERE r.AccountId=l.Id) LIMIT 1 "
                    // A PIN already there is left as it is.
                    + "ON DUPLICATE KEY UPDATE PinHash=account_gm_pins.PinHash",
                    "@hash", pinHash, "@by", Shorten(setBy), "@key", loginKey, "@account", account))
                {
                    write.ExecuteNonQuery();
                }

                // The hash is salted, so it is there only when this write put it there.
                return IsCurrent(connection, account, pinHash);
            }
        }

        public bool HasPin(string account)
        {
            using (IDbConnection connection = this.open())
            {
                return Count(connection,
                    "SELECT COUNT(*) FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId WHERE l.Username=@account",
                    "@account", account) == 1;
            }
        }

        public bool Replace(string account, string oldHash, string newHash, string setBy, string loginKey)
        {
            using (IDbConnection connection = this.open())
            {
                using (IDbCommand write = Command(connection, null,
                    "UPDATE account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId SET p.PinHash=@new, p.SetAtUtc=UTC_TIMESTAMP(6), "
                    + "p.SetBy=@by, p.Failures=0, p.LastFailedAtUtc=NULL, p.LockedUntilUtc=NULL, p.UnlockedLogin=@key, "
                    + "p.UnlockedAtUtc=UTC_TIMESTAMP(6) WHERE l.Username=@account AND p.PinHash=@old",
                    "@new", newHash, "@by", Shorten(setBy), "@key", loginKey, "@account", account, "@old", oldHash))
                {
                    write.ExecuteNonQuery();
                }

                return IsCurrent(connection, account, newHash);
            }
        }

        public bool IsCurrent(string account, string pinHash)
        {
            using (IDbConnection connection = this.open())
            {
                return IsCurrent(connection, account, pinHash);
            }
        }

        static bool IsCurrent(IDbConnection connection, string account, string pinHash)
        {
            return Count(connection,
                "SELECT COUNT(*) FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId "
                + "WHERE l.Username=@account AND p.PinHash=@hash", "@account", account, "@hash", pinHash) == 1;
        }

        static string Shorten(string setBy)
        {
            string by = setBy ?? string.Empty;
            return by.Length > MaxSetByLength ? by.Substring(0, MaxSetByLength) : by;
        }

        public bool Clear(string account)
        {
            using (IDbConnection connection = this.open())
            using (IDbCommand write = Command(connection, null,
                "DELETE p FROM account_gm_pins p INNER JOIN login l ON l.Id=p.AccountId WHERE l.Username=@account", "@account", account))
            {
                return write.ExecuteNonQuery() > 0;
            }
        }

        public IReadOnlyList<KeyValuePair<string, bool>> StaffAccounts()
        {
            var accounts = new List<KeyValuePair<string, bool>>();
            using (IDbConnection connection = this.open())
            using (IDbCommand read = Command(connection, null,
                "SELECT l.Username, MAX(p.AccountId IS NOT NULL) FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId "
                + "LEFT JOIN account_gm_pins p ON p.AccountId=r.AccountId GROUP BY l.Id, l.Username ORDER BY l.Username"))
            using (IDataReader row = read.ExecuteReader())
            {
                while (row.Read())
                {
                    accounts.Add(new KeyValuePair<string, bool>(row.GetString(0),
                        Convert.ToInt32(row.GetValue(1), CultureInfo.InvariantCulture) != 0));
                }
            }

            return accounts;
        }

        static long Count(IDbConnection connection, string sql, params object[] parameters)
        {
            using (IDbCommand command = Command(connection, null, sql, parameters))
            {
                return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        /// <summary>The statement with its name, value, name, value ... parameters; one with a null value is left out.</summary>
        static IDbCommand Command(IDbConnection connection, IDbTransaction transaction, string sql, params object[] parameters)
        {
            IDbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i + 1 < parameters.Length; i += 2)
            {
                if (parameters[i + 1] == null)
                {
                    continue;
                }

                IDbDataParameter parameter = command.CreateParameter();
                parameter.ParameterName = (string)parameters[i];
                parameter.Value = parameters[i + 1];
                command.Parameters.Add(parameter);
            }

            return command;
        }
    }
}
