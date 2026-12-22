namespace ZoneEngine_New.Tests;

using System;
using System.Net;

using LoginEngine.CoreServer;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// LE-15: a wrong password only disconnected, so a guessing run was limited by nothing but the connection count and
/// every guess cost a 200,000-iteration hash. The throttle locks the address and the account out after a few failures,
/// for a growing time, before the hash is computed. A right password used to clear both, so a guesser logged into an
/// account of their own every few guesses and was never locked out; and one address could lock any player out by name.
/// </summary>
[TestClass]
public sealed class LoginAttemptThrottleTests
{
    static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.7");
    static readonly IPAddress Victim = IPAddress.Parse("198.51.100.9");

    [TestMethod]
    public void AFewFailuresAreFreeThenTheAddressAndAccountAreLockedOutForAGrowingTime()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);

        for (int i = 0; i < LoginAttemptThrottle.FreeFailures; i++)
        {
            Assert.IsTrue(throttle.Allow(Attacker, "Mike"), "failure " + i + " is still free");
            throttle.RecordFailure(Attacker, "Mike");
        }
        Assert.IsTrue(throttle.Allow(Attacker, "Mike"), "the free failures alone lock nothing");

        throttle.RecordFailure(Attacker, "Mike");
        Assert.IsFalse(throttle.Allow(Attacker, "Mike"), "the next failure locks out");
        Assert.IsFalse(throttle.Allow(Attacker, "someone-else"), "the address is locked out for every account");
        Assert.IsTrue(throttle.Allow(Victim, "mike"), "one address's failures do not keep the owner out");
        Assert.IsTrue(throttle.Allow(Victim, "someone-else"), "another address and account are untouched");

        clock.Advance(LoginAttemptThrottle.FirstLockout);
        Assert.IsTrue(throttle.Allow(Attacker, "Mike"), "the first lockout is over");
        throttle.RecordFailure(Attacker, "Mike");
        Assert.IsFalse(throttle.Allow(Attacker, "Mike"));
        clock.Advance(LoginAttemptThrottle.FirstLockout);
        Assert.IsFalse(throttle.Allow(Attacker, "Mike"), "the second lockout is twice as long");
        clock.Advance(LoginAttemptThrottle.FirstLockout);
        Assert.IsTrue(throttle.Allow(Attacker, "Mike"));
    }

    [TestMethod]
    public void GuessesFromManyAddressesLockTheAccountButNotAnAddressItIsKnownFrom()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);
        throttle.RecordSuccess(Victim, "Mike");
        for (int i = 0; i <= LoginAttemptThrottle.AccountFreeFailures; i++)
            throttle.RecordFailure(new IPAddress(new byte[] { 10, 0, 0, (byte)i }), "Mike");

        Assert.IsFalse(throttle.Allow(Attacker, "Mike"), "a fresh address gets no guess");
        Assert.IsTrue(throttle.Allow(Victim, "mike"), "the owner's own address still logs in");
        Assert.IsTrue(throttle.Allow(Attacker, "someone-else"));

        for (int i = 0; i < 40; i++)
            throttle.RecordFailure(Attacker, "Mike");
        clock.Advance(LoginAttemptThrottle.AccountLockoutCap);
        Assert.IsTrue(throttle.Allow(IPAddress.Parse("198.51.100.77"), "Mike"), "the account lockout is short");
        clock.Advance(LoginAttemptThrottle.AddressLockoutCap);
        Assert.IsTrue(throttle.Allow(Attacker, "Mike"), "the address lockout never exceeds its cap");
    }

    [TestMethod]
    public void LoggingIntoAnAccountOfOnesOwnForgivesNoGuess()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);
        int guesses = 0;
        for (int i = 0; i < 200; i++)
        {
            if (throttle.Allow(Attacker, "Mike"))
            {
                throttle.RecordFailure(Attacker, "Mike");
                guesses++;
            }

            if (throttle.Allow(Attacker, "own-account"))
                throttle.RecordSuccess(Attacker, "own-account");
        }

        Assert.AreEqual(LoginAttemptThrottle.FreeFailures + 1, guesses);
    }

    /// <summary>One address, guessing at every moment it may for a day, still never locks the owner out elsewhere.</summary>
    [TestMethod]
    public void OnePatientAddressNeverLocksTheAccount()
    {
        foreach (int restAfter in new[] { int.MaxValue, 6, 10, 13, 14 })
        {
            var clock = new Clock();
            var throttle = new LoginAttemptThrottle(clock.Now);
            int guesses = 0;
            for (int second = 0; second < 86_400; second++)
            {
                if (throttle.Allow(Attacker, "Mike"))
                {
                    throttle.RecordFailure(Attacker, "Mike");
                    if (++guesses % restAfter == 0)
                    {
                        clock.Advance(LoginAttemptThrottle.ForgetAfter);
                        second += (int)LoginAttemptThrottle.ForgetAfter.TotalSeconds;
                    }
                }

                Assert.IsTrue(throttle.Allow(Victim, "Mike"), "after " + guesses + " guesses");
                clock.Advance(TimeSpan.FromSeconds(1));
            }
        }
    }

    [TestMethod]
    public void AFewMistakesAreForgottenAfterAQuietWhile()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);
        for (int day = 0; day < 10; day++)
        {
            for (int i = 0; i < LoginAttemptThrottle.FreeFailures; i++)
            {
                Assert.IsTrue(throttle.Allow(Victim, "Mike"));
                throttle.RecordFailure(Victim, "Mike");
            }

            Assert.IsTrue(throttle.Allow(Victim, "Mike"));
            throttle.RecordSuccess(Victim, "Mike");
            clock.Advance(LoginAttemptThrottle.ForgetAfter);
        }
    }

    [TestMethod]
    public void AnUnknownAddressStillCountsAgainstTheAccount()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);
        for (int i = 0; i <= LoginAttemptThrottle.AccountFreeFailures; i++)
            throttle.RecordFailure(null!, "Mike");

        Assert.IsFalse(throttle.Allow(null!, "Mike"));
        Assert.IsFalse(throttle.Allow(Victim, "Mike"));
        Assert.IsTrue(throttle.Allow(null!, "someone-else"));
    }

    [TestMethod]
    public void LockoutsDoubleFromTheFirstAndStopAtTheCap()
    {
        Assert.AreEqual(TimeSpan.Zero, LoginAttemptThrottle.LockoutFor(LoginAttemptThrottle.FreeFailures, LoginAttemptThrottle.AddressLockoutCap));
        Assert.AreEqual(LoginAttemptThrottle.FirstLockout, LoginAttemptThrottle.LockoutFor(LoginAttemptThrottle.FreeFailures + 1, LoginAttemptThrottle.AddressLockoutCap));
        Assert.AreEqual(LoginAttemptThrottle.FirstLockout + LoginAttemptThrottle.FirstLockout,
            LoginAttemptThrottle.LockoutFor(LoginAttemptThrottle.FreeFailures + 2, LoginAttemptThrottle.AddressLockoutCap));
        Assert.AreEqual(LoginAttemptThrottle.AddressLockoutCap, LoginAttemptThrottle.LockoutFor(1000, LoginAttemptThrottle.AddressLockoutCap));
        Assert.AreEqual(LoginAttemptThrottle.AccountLockoutCap, LoginAttemptThrottle.LockoutFor(1000, LoginAttemptThrottle.AccountLockoutCap));
    }

    [TestMethod]
    public void TheTableStaysBoundedUnderAFloodOfAddresses()
    {
        var clock = new Clock();
        var throttle = new LoginAttemptThrottle(clock.Now);
        for (int i = 0; i < LoginAttemptThrottle.MaxKeys + 500; i++)
            throttle.RecordFailure(new IPAddress(new byte[] { 10, (byte)(i >> 16), (byte)(i >> 8), (byte)i }), "acct" + i);

        // Every failure adds two keys, so the table was trimmed many times over; the latest failure is still known.
        Assert.IsTrue(throttle.Allow(Victim, "fresh"));
        Assert.AreEqual("1 failed attempt(s)", throttle.Describe("acct" + (LoginAttemptThrottle.MaxKeys + 499)));
    }

    sealed class Clock
    {
        DateTime _now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        public DateTime Now() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
