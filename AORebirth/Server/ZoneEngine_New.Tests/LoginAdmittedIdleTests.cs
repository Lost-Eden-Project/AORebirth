namespace ZoneEngine_New.Tests;

using LoginEngine.CoreServer;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Team request #113: an admitted login connection (past the password check) sitting on character select, or one whose
/// client vanished without a close, held one of the address's connection slots for as long as the socket lived, so
/// players behind the same address were refused. The sweep now drops an admitted connection that has not started its
/// zone handoff within AO_REBIRTH_LOGIN_ADMITTED_IDLE_SECONDS (default 600).
/// </summary>
[TestClass]
public sealed class LoginAdmittedIdleTests
{
    [TestMethod]
    public void AnAdmittedConnectionStillOnCharacterSelectPastTheLimitIsIdle()
    {
        Assert.IsTrue(LoginServer.IsIdleOnCharacterSelect(admitted: true, handoffStarted: false, secondsSinceAdmitted: 601, idleSeconds: 600));
        Assert.IsFalse(LoginServer.IsIdleOnCharacterSelect(admitted: true, handoffStarted: false, secondsSinceAdmitted: 599, idleSeconds: 600),
            "Within the limit the player is still choosing a character.");
        Assert.IsFalse(LoginServer.IsIdleOnCharacterSelect(admitted: true, handoffStarted: false, secondsSinceAdmitted: 600, idleSeconds: 600),
            "Exactly the limit is not past it.");
    }

    [TestMethod]
    public void AConnectionInZoneHandoffOrNotYetAdmittedIsTheOtherTimersBusiness()
    {
        Assert.IsFalse(LoginServer.IsIdleOnCharacterSelect(admitted: true, handoffStarted: true, secondsSinceAdmitted: 5000, idleSeconds: 600),
            "The handoff timer owns a connection whose character was picked.");
        Assert.IsFalse(LoginServer.IsIdleOnCharacterSelect(admitted: false, handoffStarted: false, secondsSinceAdmitted: 5000, idleSeconds: 600),
            "The admission timeout owns a connection that never authenticated.");
    }

    [TestMethod]
    public void ALimitOfZeroNeverDrops()
    {
        Assert.IsFalse(LoginServer.IsIdleOnCharacterSelect(admitted: true, handoffStarted: false, secondsSinceAdmitted: 1e9, idleSeconds: 0));
    }

    [TestMethod]
    public void TheOperatorLimitIsReadWithinBoundsElseTheDefault()
    {
        Assert.AreEqual(600, LoginServer.DefaultAdmittedIdleSeconds);
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds(null));
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds(""));
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds("soon"));
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds("0"), "0 would never drop; it is not accepted from the environment.");
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds("-1"));
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds("29"), "Below the 30 s floor.");
        Assert.AreEqual(600, LoginServer.ResolveAdmittedIdleSeconds("86401"), "Above the one-day ceiling.");
        Assert.AreEqual(30, LoginServer.ResolveAdmittedIdleSeconds("30"));
        Assert.AreEqual(1800, LoginServer.ResolveAdmittedIdleSeconds(" 1800 "));
        Assert.AreEqual(86400, LoginServer.ResolveAdmittedIdleSeconds("86400"));
    }
}
