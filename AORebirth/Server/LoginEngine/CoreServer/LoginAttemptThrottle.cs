namespace LoginEngine.CoreServer
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net;

    /// <summary>
    /// Slows repeated failed passwords. Every failure counts against the connecting address and against the account
    /// named; past the key's free failures each further failure locks it out for twice as long as the last, up to a cap,
    /// and a key with no failure for <see cref="ForgetAfter"/> starts over. The lockout is checked before the password
    /// hash is computed, so a guessing run costs no CPU once it is locked out.
    /// <para>
    /// A right password clears neither key: a guesser with an account of their own logged into it between guesses to
    /// start over. The account's own limit is far looser than one address can reach, so a stranger cannot lock a player
    /// out by failing at their name; it only slows a guess spread over many addresses, and never an address the account
    /// has logged in from before.
    /// </para>
    /// Self-contained (no engine types) so it can be exercised by the zone test project.
    /// </summary>
    public sealed class LoginAttemptThrottle
    {
        /// <summary>Failures an address may make before a lockout starts.</summary>
        public const int FreeFailures = 5;

        /// <summary>Failures an account may collect, over every address, before a lockout starts.</summary>
        public const int AccountFreeFailures = 50;

        /// <summary>
        /// An account's count falls by one this often. Without it one patient address, failing once per lockout, reached
        /// the account's limit in a few hours and could keep its owner out.
        /// </summary>
        public static readonly TimeSpan AccountForgivesOneEvery = TimeSpan.FromMinutes(1);

        /// <summary>A key with no failure for this long starts over.</summary>
        public static readonly TimeSpan ForgetAfter = TimeSpan.FromMinutes(15);

        /// <summary>The first lockout; each further failure doubles it up to the key's cap.</summary>
        public static readonly TimeSpan FirstLockout = TimeSpan.FromSeconds(2);

        public static readonly TimeSpan AddressLockoutCap = TimeSpan.FromMinutes(5);

        public static readonly TimeSpan AccountLockoutCap = TimeSpan.FromSeconds(30);

        /// <summary>Keys tracked at most; past it the expired and then the oldest entries are dropped.</summary>
        public const int MaxKeys = 100000;

        /// <summary>The engine's one throttle, over the real clock.</summary>
        public static readonly LoginAttemptThrottle Shared = new LoginAttemptThrottle(() => DateTime.UtcNow);

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>Account and address pairs a right password came from.</summary>
        private readonly HashSet<string> knownPairs = new HashSet<string>(StringComparer.Ordinal);

        private readonly Func<DateTime> clock;

        private readonly object sync = new object();

        public LoginAttemptThrottle(Func<DateTime> clock)
        {
            if (clock == null)
            {
                throw new ArgumentNullException("clock");
            }

            this.clock = clock;
        }

        /// <summary>
        /// True when neither the address nor the account is locked out now. An address the account has logged in from
        /// answers for its own failures only.
        /// </summary>
        public bool Allow(IPAddress address, string account)
        {
            DateTime now = this.clock();
            lock (this.sync)
            {
                if (this.LockedOut(AddressKey(address), now))
                {
                    return false;
                }

                string pair = PairKey(address, account);
                return (pair != null && this.knownPairs.Contains(pair)) || !this.LockedOut(AccountKey(account), now);
            }
        }

        /// <summary>A wrong password for <paramref name="account"/> from <paramref name="address"/>.</summary>
        public void RecordFailure(IPAddress address, string account)
        {
            DateTime now = this.clock();
            lock (this.sync)
            {
                this.Fail(AddressKey(address), now, FreeFailures, AddressLockoutCap, TimeSpan.Zero);
                this.Fail(AccountKey(account), now, AccountFreeFailures, AccountLockoutCap, AccountForgivesOneEvery);
                this.Trim(now);
            }
        }

        /// <summary>A correct password: this address is the account's from now on. No failure is forgiven.</summary>
        public void RecordSuccess(IPAddress address, string account)
        {
            string pair = PairKey(address, account);
            if (pair == null)
            {
                return;
            }

            lock (this.sync)
            {
                // Bounded memory beats a perfect record: an address forgotten here only loses its exemption.
                if (this.knownPairs.Count >= MaxKeys)
                {
                    this.knownPairs.Clear();
                }

                this.knownPairs.Add(pair);
            }
        }

        /// <summary>How long <paramref name="failures"/> failures in a row lock a key out, under <paramref name="cap"/>.</summary>
        public static TimeSpan LockoutFor(int failures, TimeSpan cap, int freeFailures = FreeFailures)
        {
            int over = failures - freeFailures;
            if (over <= 0)
            {
                return TimeSpan.Zero;
            }

            double seconds = FirstLockout.TotalSeconds * Math.Pow(2, Math.Min(over - 1, 30));
            return seconds >= cap.TotalSeconds ? cap : TimeSpan.FromSeconds(seconds);
        }

        private static string AddressKey(IPAddress address)
        {
            return address == null ? null : "a:" + address.ToString();
        }

        private static string AccountKey(string account)
        {
            return string.IsNullOrWhiteSpace(account) ? null : "u:" + account.Trim().ToLowerInvariant();
        }

        private static string PairKey(IPAddress address, string account)
        {
            string accountKey = AccountKey(account);
            return address == null || accountKey == null ? null : address + "|" + accountKey;
        }

        private bool LockedOut(string key, DateTime now)
        {
            Entry entry;
            return key != null && this.entries.TryGetValue(key, out entry) && entry.LockedUntil > now;
        }

        private void Fail(string key, DateTime now, int freeFailures, TimeSpan cap, TimeSpan forgivesOneEvery)
        {
            if (key == null)
            {
                return;
            }

            Entry entry;
            if (!this.entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                this.entries[key] = entry;
            }

            if (entry.LastFailure.Add(ForgetAfter) <= now)
            {
                entry.Failures = 0;
                entry.ForgivenUntil = now;
            }
            else if (forgivesOneEvery > TimeSpan.Zero)
            {
                long forgiven = (now - entry.ForgivenUntil).Ticks / forgivesOneEvery.Ticks;
                if (forgiven > 0)
                {
                    entry.Failures = (int)Math.Max(0, entry.Failures - forgiven);
                    entry.ForgivenUntil = entry.ForgivenUntil.AddTicks(forgiven * forgivesOneEvery.Ticks);
                }
            }

            entry.Failures++;
            entry.LastFailure = now;
            TimeSpan lockout = LockoutFor(entry.Failures, cap, freeFailures);
            entry.LockedUntil = lockout > TimeSpan.Zero ? now.Add(lockout) : DateTime.MinValue;
        }

        /// <summary>
        /// Keeps the table bounded: entries whose lockout is over and that have been quiet long enough to start over go
        /// first, then the oldest eighth. Never just the one too many: a flood of new names would read the whole table on
        /// every failure.
        /// </summary>
        private void Trim(DateTime now)
        {
            if (this.entries.Count <= MaxKeys)
            {
                return;
            }

            List<string> gone = this.entries
                .Where(pair => pair.Value.LockedUntil <= now && pair.Value.LastFailure.Add(ForgetAfter) <= now)
                .Select(pair => pair.Key).ToList();
            if (this.entries.Count - gone.Count > MaxKeys - (MaxKeys / 8))
            {
                gone = this.entries.OrderBy(pair => pair.Value.LastFailure).Take(MaxKeys / 8).Select(pair => pair.Key).ToList();
            }

            foreach (string key in gone)
            {
                this.entries.Remove(key);
            }
        }

        /// <summary>For logs: failures recorded against the account so far.</summary>
        public string Describe(string account)
        {
            lock (this.sync)
            {
                Entry entry;
                string key = AccountKey(account);
                return key != null && this.entries.TryGetValue(key, out entry)
                    ? entry.Failures.ToString(CultureInfo.InvariantCulture) + " failed attempt(s)"
                    : "no failed attempts";
            }
        }

        private sealed class Entry
        {
            public int Failures;

            public DateTime LastFailure;

            /// <summary>Up to when the count has already fallen with time.</summary>
            public DateTime ForgivenUntil;

            public DateTime LockedUntil;
        }
    }
}
