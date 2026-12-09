namespace ZoneEngine_New.Tests;

using System;
using System.Linq;
using System.Net;

using LoginEngine.CoreServer;
using LoginEngine.MessageHandlers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SmokeLounge.AOtomation.Messaging.Messages;
using SmokeLounge.AOtomation.Messaging.Messages.SystemMessages;

using LoginSerializer = AORebirth.Core.Components.MessageSerializer;

/// <summary>
/// Team request #114: a login the failed-login throttle refused was sent "invalid username or password", the same as a
/// wrong password, so a locked-out player typing the right password was told it was wrong and kept retrying into the
/// lockout. The refusal now carries its own LoginError value.
/// </summary>
[TestClass]
public sealed class LoginLockoutErrorTests
{
    static readonly IPAddress Player = IPAddress.Parse("198.51.100.20");

    [TestMethod]
    public void ALockedOutLoginIsToldItIsLockedOutNotThatThePasswordWasWrong()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var throttle = new LoginAttemptThrottle(() => now);

        for (int i = 0; i < LoginAttemptThrottle.FreeFailures; i++)
        {
            Assert.IsNull(UserCredentialsHandler.ThrottleRefusal(throttle.Allow, Player, "Pilgrim"),
                "failure " + i + " is still free, so the password is checked");
            throttle.RecordFailure(Player, "Pilgrim");
        }

        throttle.RecordFailure(Player, "Pilgrim");

        LoginError? refusal = UserCredentialsHandler.ThrottleRefusal(throttle.Allow, Player, "Pilgrim");
        Assert.AreEqual(LoginError.TooManyFailedLogins, refusal, "the locked-out login is refused for too many failed logins");
        Assert.AreNotEqual(LoginError.InvalidUserNamePassword, refusal, "not reported as a wrong password");

        now += LoginAttemptThrottle.FirstLockout;
        Assert.IsNull(UserCredentialsHandler.ThrottleRefusal(throttle.Allow, Player, "Pilgrim"),
            "once the lockout is over the password is checked again");
    }

    [TestMethod]
    public void TheLockoutErrorIsItsOwnValueOnTheWire()
    {
        Assert.AreEqual(0x6D, (int)LoginError.TooManyFailedLogins);
        Assert.AreEqual(
            Enum.GetValues(typeof(LoginError)).Length,
            Enum.GetValues(typeof(LoginError)).Cast<int>().Distinct().Count(),
            "every login error has its own value");

        byte[] lockedOut = Serialize(LoginError.TooManyFailedLogins);
        byte[] wrongPassword = Serialize(LoginError.InvalidUserNamePassword);

        Assert.AreEqual(wrongPassword.Length, lockedOut.Length, "same message shape as a wrong password");
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0x6D }, lockedOut.Skip(lockedOut.Length - 4).ToArray(),
            "the error is the message's last big-endian int");
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0x6A }, wrongPassword.Skip(wrongPassword.Length - 4).ToArray());

        var decoded = new LoginSerializer().Deserialize(lockedOut).Body as LoginErrorMessage;
        Assert.IsNotNull(decoded, "the bytes read back as a login error");
        Assert.AreEqual(LoginError.TooManyFailedLogins, decoded.Error);
    }

    static byte[] Serialize(LoginError error)
    {
        var body = new LoginErrorMessage { Error = error };
        var message = new Message
        {
            Body = body,
            Header = new Header
            {
                MessageId = 0xDFDF,
                PacketType = body.PacketType,
                Unknown = 0x0001,
                Sender = 0x00000001,
                Receiver = 0x00001F83,
            },
        };
        return new LoginSerializer().Serialize(message);
    }
}
