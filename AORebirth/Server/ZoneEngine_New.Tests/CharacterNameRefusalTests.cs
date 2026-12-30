namespace ZoneEngine_New.Tests
{
    using System.IO;

    using AORebirth.Core.Text;

    using LoginEngine.MessageHandlers;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using SmokeLounge.AOtomation.Messaging.Messages;
    using SmokeLounge.AOtomation.Messaging.Messages.SystemMessages;
    using SmokeLounge.AOtomation.Messaging.Serialization;

    /// <summary>
    /// Bug #29: a name nobody may have was refused as "already in use". The client picks its message by the reason sent:
    /// GUI.dll (0x1011fd2c..) shows NicknameTaken for 30 and NicknameInvalid ("Nickname is invalid or reserved.") for 31.
    /// </summary>
    [TestClass]
    public sealed class CharacterNameRefusalTests
    {
        [TestMethod]
        public void ABarredOrMalformedNameIsNotAllowedAndAnOrdinaryOneIs()
        {
            NameFilter filter = NameFilter.From(["zorgle"]);
            Assert.IsFalse(CreateCharacterHandler.IsNameAllowed("Zorgleman", filter), "a barred word");
            Assert.IsFalse(CreateCharacterHandler.IsNameAllowed("Bob", filter), "too short");
            Assert.IsFalse(CreateCharacterHandler.IsNameAllowed("Bo1bby", filter), "a digit inside");
            Assert.IsTrue(CreateCharacterHandler.IsNameAllowed("Bobby12", filter));
        }

        [TestMethod]
        public void TheRefusalCarriesTheReasonTheClientReads()
        {
            Assert.AreEqual(30, Sent(new NameInUseMessage()), "a taken name");
            Assert.AreEqual(31, Sent(new NameInUseMessage { Reason = NameInUseMessage.NameNotAllowed }), "a name nobody may have");
        }

        /// <summary>The last four bytes of the packet, big endian: the reason.</summary>
        static int Sent(NameInUseMessage message)
        {
            using var stream = new MemoryStream();
            new MessageSerializer().Serialize(stream, new Message
            {
                Header = new Header { PacketType = message.PacketType, Unknown = 1, Sender = 1, Receiver = 0xFFFF },
                Body = message
            });
            byte[] bytes = stream.ToArray();
            return (bytes[^4] << 24) | (bytes[^3] << 16) | (bytes[^2] << 8) | bytes[^1];
        }
    }
}
