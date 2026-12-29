using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Cell.Core;
using ChatEngine;
using ChatEngine.Channels;
using ChatEngine.CoreServer;
using ChatEngine.Lists;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ChatClient = ChatEngine.CoreClient.Client;

namespace ZoneEngine_New.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("ChatNetwork")]
public sealed partial class ChatNetworkTests
{
    const uint SenderId = 91001;
    const uint RecipientId = 91002;

    [TestMethod]
    public void CompleteHtmlTellUsesTheActualParserAndOutboundPacket()
    {
        using var world = new ChatWorld();
        string html = Html(7000);

        world.Sender.Feed(TellFrame(RecipientId, html));

        AssertTells(world, html);
    }

    /// <summary>
    /// Bug 1276: a tell to a name nobody has also sent an online status for the "no such player" id, and the client
    /// listed it in the friends window as a grey entry without a name. Only the lookup result may be sent.
    /// </summary>
    [TestMethod]
    public void LookingUpANameNobodyHasAddsNoFriendEntry()
    {
        using var world = new ChatWorld();
        const string Nobody = "Nosuchnamefixture";

        world.Sender.Feed(NameLookupFrame(Nobody));

        CollectionAssert.AreEqual(
            ChatEngine.Packets.NameLookupResult.Create(uint.MaxValue, Nobody), world.Sender.Sent.Single());
        CollectionAssert.DoesNotContain(world.Sender.KnownClients, uint.MaxValue);
    }

    /// <summary>A real player's lookup still brings their id and online state, which the tell window shows.</summary>
    [TestMethod]
    public void LookingUpARealPlayerStillSendsTheirOnlineStatus()
    {
        var dao = AORebirth.Database.Dao.CharacterDao.Instance;
        int id = Enumerable.Range(1, 500).FirstOrDefault(i => !string.IsNullOrWhiteSpace(dao.GetCharacterNameById(i)));
        if (id == 0)
        {
            Assert.Inconclusive("needs a character in the database");
        }

        using var world = new ChatWorld();
        string name = dao.GetCharacterNameById(id);
        world.Sender.Feed(NameLookupFrame(name));

        Assert.AreEqual(2, world.Sender.Sent.Count);
        CollectionAssert.AreEqual(ChatEngine.Packets.NameLookupResult.Create((uint)id, name), world.Sender.Sent[0]);
        Assert.AreEqual(40, BinaryPrimitives.ReadUInt16BigEndian(world.Sender.Sent[1].AsSpan(0, 2)));
        Assert.AreEqual((uint)id, BinaryPrimitives.ReadUInt32BigEndian(world.Sender.Sent[1].AsSpan(4, 4)));
        CollectionAssert.Contains(world.Sender.KnownClients, (uint)id);
    }

    static byte[] NameLookupFrame(string name)
    {
        byte[] text = Encoding.Latin1.GetBytes(name);
        byte[] body = new byte[2 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(0, 2), checked((ushort)text.Length));
        text.CopyTo(body, 2);
        return Frame(21, body);
    }

    /// <summary>
    /// LE-13: 0 is "no group", which every ungrouped client is in. A message naming group 0 reached every ungrouped
    /// client (bots included) past the moderation filters; it now reaches nobody. A real group still gets its lines.
    /// </summary>
    [TestMethod]
    public void APrivateGroupMessageToGroupZeroReachesNobody()
    {
        using var world = new ChatWorld();
        Assert.AreEqual(0u, GroupOf(world.Sender), "the fixture clients are ungrouped");

        world.Sender.Feed(PrivateGroupFrame(0, "everyone?"));
        Assert.AreEqual(0, world.Recipient.Sent.Count, "an ungrouped sender reaches no one through group 0");

        SetGroup(world.Sender, SenderId);
        SetGroup(world.Recipient, SenderId);
        world.Sender.Feed(PrivateGroupFrame(SenderId, "group only"));
        Assert.AreEqual(1, world.Recipient.Sent.Count, "a real group still receives its lines");
    }

    /// <summary>A second login left the first connection open: unheard of by kicks, still posting.</summary>
    [TestMethod]
    public void AConnectionAnotherLoginReplacedIsClosedAndNoLongerSpeaks()
    {
        using var world = new ChatWorld();
        world.Sender.Feed(TellFrame(RecipientId, "before"));
        AssertTells(world, "before");

        using CapturingClient again = world.Client(SenderId, "HelpbotFixture");
        world.Recipient.Sent.Clear();
        world.Sender.Feed(TellFrame(RecipientId, "from the old connection"));
        Assert.AreEqual(0, world.Recipient.Sent.Count);

        again.Feed(TellFrame(RecipientId, "from the new one"));
        AssertTells(world, "from the new one");
    }

    [TestMethod]
    public void ATellsLinksCannotRunACommandOnTheReadersClient()
    {
        using var world = new ChatWorld();
        world.Sender.Feed(TellFrame(RecipientId, "<a href=\"text://<a href='chatcmd:///camp'>x</a>\">Loot</a> <a href=\"itemref://1/2/3\">Gun</a>"));

        AssertTells(world, "<a href=\"text://(a href='chatcmd:///camp'>x</a>\">Loot</a> <a href=\"itemref://1/2/3\">Gun</a>");
    }

    const string Pins = "<a href=\"lepins://v1z/YwvO-_\">Pins: Skroog</a>";
    const string Panel = "<a href=\"text://<a href='lepanel://v1z/Ab-_9'>x</a>\">w</a> <a href=\"lepanel://v1p/id/1/2/Ab\">p</a>";
    const string BrokenPanel = "<a href=\"text://(a href='lepanel://v1z/Ab-_9'>x</a>\">w</a> (a href=\"lepanel://v1p/id/1/2/Ab\">p</a>";

    /// <summary>
    /// Team request #212: pins and panels reach a player wherever chat is relayed. A panel's button runs a command the
    /// reader is not shown, so a GM gets a player's or a bot's panel broken, and still gets the pins.
    /// </summary>
    [DataTestMethod]
    [DataRow("tell")]
    [DataRow("group")]
    [DataRow("channel")]
    [DataRow("vicinity")]
    public void PinsAndPanelsReachPlayersAndOnlyThePanelsAreBrokenForAGm(string route)
    {
        const string Line = Pins + " " + Panel;
        const string Guarded = Pins + " " + BrokenPanel;
        foreach (bool bot in new[] { false, true })
        {
            using var world = new ChatWorld();
            world.Sender.IsBot = bot;
            Assert.AreEqual(Line, Heard(world, route, Line), "a player");

            world.Recipient.Character.Access = Staff("gm");
            Assert.AreEqual(Guarded, Heard(world, route, Line), "a GM");
            world.Recipient.Character.Access = Staff("helper");
            Assert.AreEqual(Guarded, Heard(world, route, Line), "a role with commands but no GM level");
            Assert.AreEqual(Pins, Heard(world, route, Pins), "pins alone");
        }
    }

    [DataTestMethod]
    [DataRow("tell")]
    [DataRow("group")]
    [DataRow("channel")]
    [DataRow("vicinity")]
    public void AGmGetsThePanelsOfStaffOfTheSameLevelButNotOfTheirBots(string route)
    {
        using var world = new ChatWorld();
        world.Sender.Character.Access = Staff("gm");
        world.Recipient.Character.Access = Staff("gm");
        Assert.AreEqual(Panel, Heard(world, route, Panel));

        world.Sender.IsBot = true;
        Assert.AreEqual(BrokenPanel, Heard(world, route, Panel), "a bot may pass on a player's panel");

        world.Sender.IsBot = false;
        world.Sender.Character.Access = Staff("helper");
        Assert.AreEqual(BrokenPanel, Heard(world, route, Panel), "lower staff");
    }

    [TestMethod]
    public void AnLftCommentKeepsItsPanelForPlayersAndNotForAGm()
    {
        using var world = new ChatWorld();
        // Listed already: a first registration right after the login is taken for the client's echo.
        LftRegistry.Upsert(SenderId, "before");
        byte[] text = Encoding.UTF8.GetBytes(Panel);
        world.Sender.Feed(Frame(1500, Join(new[] { (byte)(text.Length >> 8), (byte)text.Length }, text)));

        Assert.IsTrue(LftRegistry.TryGetComment(SenderId, out string comment));
        Assert.AreEqual(Panel, comment);
        // LftSearch passes each comment through this; the search itself reads the database.
        Assert.AreEqual(Panel, ChatEngine.Packets.PanelLinks.ForReader(comment, world.Sender, world.Recipient));
        world.Recipient.Character.Access = Staff("gm");
        Assert.AreEqual(BrokenPanel, ChatEngine.Packets.PanelLinks.ForReader(comment, world.Sender, world.Recipient));
    }

    static AORebirth.Core.Security.StaffAccess Staff(string role) =>
        AORebirth.Core.Security.StaffRoleCatalog.Parse(
            "{\"schemaVersion\":1,\"roles\":{\"gm\":{\"gmLevel\":2,\"permissions\":[\"*\"]},\"helper\":{\"permissions\":[\"command.give\"]}}}",
            "test").Resolve(new[] { role });

    /// <summary>The text of the one line the recipient gets when the sender says <paramref name="line"/>.</summary>
    static string Heard(ChatWorld world, string route, string line)
    {
        const int TeamId = 41969562;
        int textOffset;
        world.Recipient.Sent.Clear();
        switch (route)
        {
            case "tell":
                world.Sender.Feed(TellFrame(RecipientId, line));
                textOffset = 8;
                break;
            case "group":
                SetGroup(world.Sender, SenderId);
                SetGroup(world.Recipient, SenderId);
                world.Sender.Feed(PrivateGroupFrame(SenderId, line));
                textOffset = 12;
                break;
            case "channel":
                foreach (uint id in new[] { SenderId, RecipientId })
                    ZoneAnswers(world.Server, id, "#aorebirth-team-join " + TeamId);
                world.Recipient.Sent.Clear();
                byte[] text = Encoding.UTF8.GetBytes(line);
                byte[] body = new byte[5 + 2 + text.Length + 2];
                body[0] = (byte)ChannelType.Team;
                BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(1, 4), TeamId);
                BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(5, 2), checked((ushort)text.Length));
                text.CopyTo(body, 7);
                world.Sender.Feed(Frame(65, body));
                textOffset = 13;
                break;
            default:
                InvokeChatServer(world.Server, "DistributeVicinityChat", new AORebirth.Communication.Messages.VicinityChatMessage
                {
                    SenderId = (int)SenderId,
                    Text = line,
                    CharacterIds = new List<int> { (int)RecipientId }
                });
                textOffset = -1;
                break;
        }

        byte[] packet = world.Recipient.Sent.Single();
        Assert.AreEqual(packet.Length - 4, (int)BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2)));
        // A vicinity line has the sender's id and name length before its text.
        if (textOffset < 0)
            textOffset = Encoding.UTF8.GetString(packet).IndexOf("a href", StringComparison.Ordinal) - 3;
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(textOffset, 2));
        return Encoding.UTF8.GetString(packet, textOffset + 2, length);
    }

    static PropertyInfo PrivateGroupProperty => typeof(ChatClient).GetProperty("PrivateGroupId", BindingFlags.Instance | BindingFlags.NonPublic)!;

    static uint GroupOf(ChatClient client) => (uint)PrivateGroupProperty.GetValue(client)!;

    static void SetGroup(ChatClient client, uint groupId) => PrivateGroupProperty.SetValue(client, groupId);

    static byte[] PrivateGroupFrame(uint groupId, string message)
    {
        byte[] text = Encoding.UTF8.GetBytes(message);
        byte[] body = new byte[6 + text.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0, 4), groupId);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), checked((ushort)text.Length));
        text.CopyTo(body, 6);
        return Frame(57, body);
    }

    [TestMethod]
    public void OneByteReceivesWaitForTheWholeHeaderAndBody()
    {
        using var world = new ChatWorld();
        const string html = "<a href=\"text://<font color='#00ff00'>modules</font>\">open</a>";
        byte[] frame = TellFrame(RecipientId, html);
        for (int index = 0; index < frame.Length; index++)
        {
            world.Sender.Feed(frame.AsSpan(index, 1));
            if (index + 1 < frame.Length)
            {
                Assert.AreEqual(0, world.Recipient.Sent.Count, "A partial frame was dispatched at byte " + index);
            }
        }

        AssertTells(world, html);
    }

    [TestMethod]
    public void SevenKilobyteHtmlSurvivesEveryTwoChunkBoundary()
    {
        using var world = new ChatWorld();
        string html = Html(7000);
        byte[] frame = TellFrame(RecipientId, html);
        byte[] expected = TellFrame(SenderId, html, new byte[] { 0 });
        // Reuse one real server and its clients rather than allocate thousands of fixture worlds.
        for (int split = 1; split < frame.Length; split++)
        {
            world.Recipient.Sent.Clear();
            world.Sender.Feed(frame.AsSpan(0, split));
            Assert.AreEqual(0, world.Recipient.Sent.Count, "Premature dispatch at split " + split);

            world.Sender.Feed(frame.AsSpan(split));

            Assert.AreEqual(1, world.Recipient.Sent.Count, "Wrong tell count at split " + split);
            CollectionAssert.AreEqual(expected, world.Recipient.Sent[0], "HTML changed at split " + split);
        }
    }

    [TestMethod]
    public void CoalescedFramesDispatchInOrderAndRetainPartialHeaderAndBodyTails()
    {
        using var world = new ChatWorld();
        string[] messages = { Html(2500), "second tell", "<a href=\"text://third\">tail</a>" };
        byte[] third = TellFrame(RecipientId, messages[2]);
        byte[] firstReceive = Join(TellFrame(RecipientId, messages[0]), TellFrame(RecipientId, messages[1]), third[..2]);

        world.Sender.Feed(firstReceive);
        AssertTells(world, messages[..2]);
        world.Sender.Feed(third.AsSpan(2, third.Length - 3));
        AssertTells(world, messages[..2]);
        world.Sender.Feed(third.AsSpan(third.Length - 1));

        AssertTells(world, messages);
    }

    [TestMethod]
    public void TellBurstCrossingReceiveSegmentsRetainsEveryMessage()
    {
        using var world = new ChatWorld();
        string[] messages = { Html(7000), "second:" + Html(7000), "third:" + Html(7000) };
        byte[] wire = Join(messages.Select(message => TellFrame(RecipientId, message)).ToArray());
        Assert.IsTrue(wire.Length > ClientBase.BufferSize * 2);

        world.Sender.FeedInReceiveSegments(wire);

        AssertTells(world, messages);
    }

    [TestMethod]
    public void ValidMultibyteUtf8IsDecodedOnlyAfterAllItsBytesArrive()
    {
        using var world = new ChatWorld();
        const string html = "<a href=\"text://é漢🙂<br>κόσμος\">módules</a>";
        byte[] frame = TellFrame(RecipientId, html);
        for (int index = 0; index < frame.Length; index++)
        {
            world.Sender.Feed(frame.AsSpan(index, 1));
        }

        AssertTells(world, html);
    }

    [TestMethod]
    public void NonzeroSegmentOffsetPreservesTheFrameBytes()
    {
        using var world = new ChatWorld();
        const string text = "a frame in a pooled segment";

        world.Sender.Feed(TellFrame(RecipientId, text), segmentOffset: 23);

        AssertTells(world, text);
    }

    [TestMethod]
    public void UnknownOpcodeDisconnectsTheSenderInsteadOfSwallowingTheFollowingTell()
    {
        using var world = new ChatWorld();
        Assert.IsTrue(world.Sender.HasSocket);

        world.Sender.Feed(Join(Frame(0x7FFE, new byte[] { 0xAA, 0xBB }), TellFrame(RecipientId, "after unknown opcode")));

        // No resync point exists, so the stream is dropped: the sender reconnects rather than talking into a void.
        Assert.IsFalse(world.Sender.HasSocket);
        Assert.AreEqual(0, world.Recipient.Sent.Count);
    }

    /// <summary>
    /// Lost Eden 2026-11-26: Nadybot answered a player with a tell longer than the 16-bit frame length, so its
    /// length fields wrapped. The server relayed the wrapped prefix, then read the leftover text as frame headers
    /// and silently swallowed every later tell from the bot for ten minutes while the bot saw no error.
    /// </summary>
    [TestMethod]
    public void TellWhoseFrameLengthWrappedDisconnectsTheBotSoLaterTellsAreNotSilentlyLost()
    {
        using var world = new ChatWorld();
        const int textLength = 70000;
        byte[] text = Encoding.ASCII.GetBytes(new string('x', textLength));
        byte[] body = new byte[8 + textLength];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0, 4), RecipientId);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), unchecked((ushort)textLength));
        text.CopyTo(body, 6);
        byte[] oversized = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(0, 2), 30);
        BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(2, 2), unchecked((ushort)body.Length));
        body.CopyTo(oversized, 4);

        world.Sender.FeedInReceiveSegments(Join(oversized, TellFrame(RecipientId, "the next answer")));

        // The wrapped prefix is self-consistent and goes out as live showed; the garbage after it ends the stream.
        Assert.AreEqual(1, world.Recipient.Sent.Count);
        byte[] relayed = world.Recipient.Sent[0];
        Assert.AreEqual(textLength % 65536, (int)BinaryPrimitives.ReadUInt16BigEndian(relayed.AsSpan(8, 2)));
        Assert.IsFalse(world.Sender.HasSocket);
    }

    [TestMethod]
    public void PingRepliesRetainIndependentOwnedFrameBuffers()
    {
        using var world = new ChatWorld();
        world.Sender.RetainPacketBuffers = true;
        byte[] first = Frame(100, new byte[] { 1, 2, 3 });
        byte[] second = Frame(100, new byte[] { 4, 5, 6, 7 });
        byte[] received = Join(first, second);

        world.Sender.Feed(received);

        Assert.AreEqual(2, world.Sender.Sent.Count);
        Assert.AreNotSame(world.Sender.Sent[0], world.Sender.Sent[1]);
        Array.Fill(received, (byte)0xCC);
        world.Sender.Feed(Frame(100, new byte[] { 8, 9 }));
        CollectionAssert.AreEqual(first, world.Sender.Sent[0]);
        CollectionAssert.AreEqual(second, world.Sender.Sent[1]);
    }

    [TestMethod]
    public void AChatFloodIsDisconnectedWhileABusyBotIsNot()
    {
        using var world = new ChatWorld();
        byte[] ping = Frame(100, new byte[] { 1, 2 });

        // A bot's burst at login: over the packet budget (the rest is dropped), but no attack.
        for (int i = 0; i < 2000; i++)
            world.Sender.Feed(ping);
        Assert.IsTrue(world.Sender.HasSocket, "a busy bot stays connected");

        for (int i = 0; i < 100_000 && world.Sender.HasSocket; i++)
            world.Sender.Feed(ping);
        Assert.IsFalse(world.Sender.HasSocket, "a flood is disconnected");
    }

    [TestMethod]
    public void AHandlerDisposingItsClientStopsTheCoalescedTail()
    {
        using var world = new ChatWorld();
        world.Sender.DisposeOnSend = true;
        byte[] first = Frame(100, new byte[] { 1, 2 });
        Assert.IsTrue(world.Sender.HasSocket);

        world.Sender.Feed(Join(first, Frame(100, new byte[] { 3, 4 })));

        Assert.AreEqual(1, world.Sender.Sent.Count);
        CollectionAssert.AreEqual(first, world.Sender.Sent[0]);
        Assert.IsFalse(world.Sender.HasSocket);
    }

    [TestMethod, Timeout(10000)]
    public void ActualReceiveDisposingPingHandlerClosesAndReleasesItsOperationSegment()
    {
        using var pair = new ClientSendTests.LoopbackPair();
        using var server = new ChatServer();
        using var receiveExited = new ManualResetEventSlim();
        using var client = new CapturingClient(server, pair.Sender)
        {
            DisposeOnSend = true,
            DisposedReceiveExited = receiveExited
        };
        // As every login does before it is chat-ready: only the registered session of a character is heard.
        client.Character.CharacterId = SenderId;
        InvokeChatServer(server, "RegisterClient", client);
        byte[] first = Frame(100, new byte[] { 1, 2 });
        byte[] wire = Join(first, Frame(100, new byte[] { 3, 4 }));
        pair.Peer.SendTimeout = 2000;
        int sent = 0;
        while (sent < wire.Length)
        {
            int count = pair.Peer.Send(wire.AsSpan(sent), SocketFlags.None);
            Assert.IsTrue(count > 0, "The fixture socket closed before both Ping frames were queued.");
            sent += count;
        }

        client.BeginReceive();

        Assert.IsTrue(receiveExited.Wait(TimeSpan.FromSeconds(2)), "The actual receive path did not return from its disposing Ping handler.");
        Assert.AreEqual(1, client.Sent.Count);
        CollectionAssert.AreEqual(first, client.Sent[0]);
        Assert.IsNull(client.TcpSocket);
        BufferSegment received = client.ReceivedSegment!;
        Assert.IsNotNull(received);
        Assert.IsTrue(SpinWait.SpinUntil(() => received.Uses == 0, TimeSpan.FromSeconds(2)),
            "The actual receive callback retained its operation segment after disposal.");
    }

    [TestMethod]
    public void ZeroBodyLftUncheckAndFollowingTellBothReachTheirHandlers()
    {
        using var world = new ChatWorld();
        LftRegistry.Upsert(SenderId, "looking for a team");
        Assert.IsTrue(LftRegistry.IsListed(SenderId));

        world.Sender.Feed(Join(Frame(1501, Array.Empty<byte>()), TellFrame(RecipientId, "after LFT uncheck")));

        Assert.IsFalse(LftRegistry.IsListed(SenderId));
        AssertTells(world, "after LFT uncheck");
    }

    [TestMethod]
    public void MaximumUnsignedBodyLengthIsBufferedAcross8192ByteReceives()
    {
        using var world = new ChatWorld();
        byte[] frame = Frame(100, Enumerable.Repeat((byte)0xAB, ushort.MaxValue).ToArray());
        Assert.AreEqual(ushort.MaxValue + 4, frame.Length);
        for (int offset = 0; offset < frame.Length; offset += ClientBase.BufferSize)
        {
            int count = Math.Min(ClientBase.BufferSize, frame.Length - offset);
            world.Sender.Feed(frame.AsSpan(offset, count));
            if (offset + count < frame.Length)
            {
                Assert.AreEqual(0, world.Sender.Sent.Count, "An incomplete maximum-sized ping was echoed.");
            }
        }

        Assert.AreEqual(1, world.Sender.Sent.Count);
        CollectionAssert.AreEqual(frame, world.Sender.Sent[0]);
    }

    [TestMethod]
    public void MalformedTellStringCannotBeForwardedAsTruncatedHtml()
    {
        using var world = new ChatWorld();
        byte[] malformed = TellFrame(RecipientId, "<a>");
        BinaryPrimitives.WriteUInt16BigEndian(malformed.AsSpan(8, 2), 1000);

        Assert.ThrowsExactly<EndOfStreamException>(() => world.Sender.Feed(malformed));

        Assert.AreEqual(0, world.Recipient.Sent.Count);
    }

    [TestMethod]
    public void PacketReaderRejectsShortByteReads()
    {
        byte[] body = { 1, 2 };
        using var reader = new PacketReader(ref body);

        Assert.ThrowsExactly<EndOfStreamException>(() => reader.ReadBytes(3));
    }

    [TestMethod]
    public void PacketReaderRejectsStringsWhoseDeclaredBytesAreMissing()
    {
        byte[] body = { 0, 5, (byte)'a', (byte)'b' };
        using var reader = new PacketReader(ref body);

        Assert.ThrowsExactly<EndOfStreamException>(() => reader.ReadString());
    }

    [TestMethod]
    public void PacketReaderPreservesExistingInvalidUtf8ReplacementBehavior()
    {
        byte[] body = { 0, 2, 0xC3, 0x28 };
        using var reader = new PacketReader(ref body);

        Assert.AreEqual(Encoding.UTF8.GetString(body, 2, 2), reader.ReadString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PacketWriterRejectsAStringWhoseUtf8ByteCountExceedsUInt16(bool multibyte)
    {
        string text = multibyte ? new string('é', 32768) : new string('a', ushort.MaxValue + 1);
        Assert.AreEqual(ushort.MaxValue + 1, Encoding.UTF8.GetByteCount(text));
        var writer = new PacketWriter(30);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => writer.WriteString(text));
    }

    [TestMethod]
    public void PacketWriterRejectsAnOversizedBodyInsteadOfWrappingItsLength()
    {
        var writer = new PacketWriter(100);
        writer.WriteBytes(new byte[ushort.MaxValue + 1]);

        Assert.ThrowsExactly<InvalidOperationException>(() => writer.Finish());
    }

    [TestMethod]
    public void PacketWriterAcceptsTheExactUnsignedBodyLimit()
    {
        var writer = new PacketWriter(100);
        writer.WriteBytes(new byte[ushort.MaxValue]);

        byte[] frame = writer.Finish();

        Assert.AreEqual(ushort.MaxValue + 4, frame.Length);
        Assert.AreEqual(ushort.MaxValue, (int)BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2, 2)));
    }

    [TestMethod]
    public void PacketWriterAndReaderRoundTripTheLargestStringThatFitsAWholeBody()
    {
        string text = new('x', ushort.MaxValue - 2);
        var writer = new PacketWriter(100);
        writer.WriteString(text);
        byte[] frame = writer.Finish();
        using var reader = new PacketReader(ref frame);
        Assert.AreEqual((ushort)100, reader.ReadUInt16());
        Assert.AreEqual(ushort.MaxValue, reader.ReadUInt16());

        Assert.AreEqual(text, reader.ReadString());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void PacketWriterPreservesTheExistingEmptyStringEncoding(string? text)
    {
        var writer = new PacketWriter(100);
        writer.WriteString(text!);

        CollectionAssert.AreEqual(new byte[] { 0, 100, 0, 3, 0, 1, 0 }, writer.Finish());
    }

    /// <summary>
    /// Team request #118: a /camp relog the server takes as a reconnect keeps the zone's team (its roster already sent
    /// the team join), and the game client's chat login (message 0) never asked for it again, so Team chat stayed
    /// "not available". Each login, the first and a reconnect, now asks the zone, and the zone's answer puts the new
    /// connection in its team and raid channels.
    /// </summary>
    [TestMethod]
    public void GameClientChatLoginAndReconnectRejoinTheTeamAndRaidChannels()
    {
        const uint characterId = 91003;
        const int teamId = 41969561;
        var server = new RecordingChatServer();
        CapturingClient first = LoggedInGameClient(server, characterId);
        CapturingClient? second = null;
        try
        {
            CollectionAssert.AreEqual(new[] { (91003, "#aorebirth-chat-online") }, server.ZoneCommands);
            ZoneAnswers(server, characterId, "#aorebirth-team-join " + teamId);
            Assert.IsTrue(InChannel(first, ChannelType.Team, teamId));

            // The relog: a new connection for the same character, while the zone keeps the team and sends no join.
            server.ZoneCommands.Clear();
            second = LoggedInGameClient(server, characterId);
            Assert.IsFalse(InChannel(second, ChannelType.Team, teamId), "joined before the zone answered");
            CollectionAssert.AreEqual(new[] { (91003, "#aorebirth-chat-online") }, server.ZoneCommands);

            second.Sent.Clear();
            ZoneAnswers(server, characterId, "#aorebirth-team-join " + teamId);
            ZoneAnswers(server, characterId, "#aorebirth-raid-convert " + teamId);
            Assert.IsTrue(InChannel(second, ChannelType.Team, teamId));
            Assert.IsTrue(InChannel(second, ChannelType.Raid, teamId));
            // Team and raid channel join packets (opcode 60) reach the new connection.
            Assert.AreEqual(2, second.Sent.Count(p => p.Length > 1 && p[0] == 0 && p[1] == 60));
        }
        finally
        {
            first.Dispose();
            second?.Dispose();
        }
    }

    [TestMethod]
    public void BotChatLoginDoesNotAskTheZoneForATeam()
    {
        var server = new RecordingChatServer();
        var bot = new CapturingClient(server) { IsBot = true };
        bot.Character.CharacterId = 91004;
        try
        {
            InvokeChatServer(server, "AddClientToChannels", bot);
            Assert.AreEqual(0, server.ZoneCommands.Count);
        }
        finally
        {
            bot.Dispose();
        }
    }

    static CapturingClient LoggedInGameClient(ChatServer server, uint characterId)
    {
        var client = new CapturingClient(server);
        client.Character.CharacterId = characterId;
        client.Character.characterName = "Rejoiner";
        Assert.IsTrue((bool)InvokeChatServer(server, "RegisterClient", client)!);
        // The tail both chat logins share (Authenticate message 0, LoginCharacter message 3).
        InvokeChatServer(server, "AddClientToChannels", client);
        return client;
    }

    static void ZoneAnswers(ChatServer server, uint characterId, string command) =>
        InvokeChatServer(server, "OnWorldMessage", new AORebirth.World.Contracts.V1.WorldToService
        {
            Chat = new AORebirth.World.Contracts.V1.ChatEvent
            {
                ToCharacter = new AORebirth.World.Contracts.V1.CharacterChatCommand
                {
                    CharacterId = unchecked((int)characterId),
                    Command = command
                }
            }
        });

    static object? InvokeChatServer(ChatServer server, string method, object argument) =>
        typeof(ChatServer).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(server, new[] { argument });

    static bool InChannel(ChatClient client, ChannelType type, int channelId) =>
        client.Channels.Any(c => c.channelType == type && c.ChannelId == unchecked((uint)channelId));

    sealed class RecordingChatServer : ChatServer
    {
        public readonly List<(int, string)> ZoneCommands = new();

        protected override void SendZoneCommand(int characterId, string command) =>
            ZoneCommands.Add((characterId, command));
    }

    static string Html(int utf8Bytes)
    {
        const string prefix = "<a href=\"text://<font color='#00ff00'>!modules</font><br>";
        const string suffix = "\">Modules</a>";
        return prefix + new string('m', utf8Bytes - Encoding.UTF8.GetByteCount(prefix + suffix)) + suffix;
    }

    static byte[] TellFrame(uint characterId, string message, byte[]? blob = null)
    {
        byte[] text = Encoding.UTF8.GetBytes(message);
        blob ??= Array.Empty<byte>();
        byte[] body = new byte[8 + text.Length + blob.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0, 4), characterId);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), checked((ushort)text.Length));
        text.CopyTo(body, 6);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(6 + text.Length, 2), checked((ushort)blob.Length));
        blob.CopyTo(body, 8 + text.Length);
        return Frame(30, body);
    }

    static byte[] Frame(ushort opcode, byte[] body)
    {
        byte[] frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), opcode);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), checked((ushort)body.Length));
        body.CopyTo(frame, 4);
        return frame;
    }

    static byte[] Join(params byte[][] parts)
    {
        byte[] joined = new byte[parts.Sum(part => part.Length)];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(joined, offset);
            offset += part.Length;
        }
        return joined;
    }

    static void AssertTells(ChatWorld world, params string[] messages)
    {
        Assert.AreEqual(messages.Length, world.Recipient.Sent.Count);
        for (int index = 0; index < messages.Length; index++)
        {
            byte[] actual = world.Recipient.Sent[index];
            Assert.AreEqual(actual.Length - 4, (int)BinaryPrimitives.ReadUInt16BigEndian(actual.AsSpan(2, 2)));
            CollectionAssert.AreEqual(TellFrame(SenderId, messages[index], new byte[] { 0 }), actual);
        }
    }

    /// <summary>
    /// EXPLOIT: a banned account was taken out of the game but kept its chat connection, and went on talking for as long as
    /// it stayed open.
    /// </summary>
    [TestMethod]
    public void ABannedAccountsOpenChatConnectionIsClosed()
    {
        using var world = new ChatWorld();
        SetInternal(world.Sender, "AccountName", "Banned");
        SetInternal(world.Recipient, "AccountName", "Fine");
        string[] blocked = [];
        SetInternal(world.Server, "FindBlockedAccounts",
            (Func<IReadOnlyCollection<string>, IReadOnlyCollection<string>>)(asked => asked.Where(blocked.Contains).ToArray()));

        Assert.AreEqual(0, Sweep(world), "nobody is banned yet");
        Assert.IsTrue(world.Server.ConnectedClients.ContainsKey(SenderId));

        blocked = ["Banned"];
        Assert.AreEqual(1, Sweep(world));

        Assert.IsFalse(world.Server.ConnectedClients.ContainsKey(SenderId), "the banned account is off the chat");
        Assert.IsTrue(world.Server.ConnectedClients.ContainsKey(RecipientId), "nobody else is");
    }

    static int Sweep(ChatWorld world)
        => (int)typeof(ChatServer).GetMethod("RemoveSanctionedClients", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(world.Server, null)!;

    static void SetInternal(object target, string name, object? value)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        for (Type? type = target as Type ?? target.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, Any) is { } field) { field.SetValue(target is Type ? null : target, value); return; }
            if (type.GetProperty(name, Any) is { CanWrite: true } property) { property.SetValue(target is Type ? null : target, value); return; }
        }
        throw new MissingMemberException(name);
    }

    /// <summary>
    /// EXPLOIT: wrong chat passwords were counted per address only, so guesses at one account from many addresses were never
    /// slowed. The account counts too, over every address.
    /// </summary>
    [TestMethod]
    public void WrongChatPasswordsFromManyAddressesLockTheAccount()
    {
        using var world = new ChatWorld();
        Type authenticate = typeof(ChatServer).Assembly.GetType("ChatEngine.PacketHandlers.Authenticate")!;
        FieldInfo find = authenticate.GetField("FindAccount", BindingFlags.Static | BindingFlags.NonPublic)!;
        object real = find.GetValue(null)!;
        int lookups = 0;
        // Every account exists here, with a password nothing matches. The stored account's type is the engine's own.
        Type stored = find.FieldType.GetGenericArguments()[1];
        Func<string, object> account = name =>
        {
            lookups++;
            object found = Activator.CreateInstance(stored)!;
            SetInternal(found, "Username", name);
            SetInternal(found, "Password", "not-a-hash");
            return found;
        };
        var asked = System.Linq.Expressions.Expression.Parameter(typeof(string));
        find.SetValue(null, System.Linq.Expressions.Expression.Lambda(find.FieldType, System.Linq.Expressions.Expression.Convert(
            System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(account), asked), stored), asked).Compile());
        try
        {
            string guessed = "guessed" + Guid.NewGuid().ToString("N");
            string refusal = string.Empty;
            for (int guess = 0; guess < 200 && refusal != "too many failed logins"; guess++)
                refusal = Guess(authenticate, world.Sender, guessed, "10.0." + guess / 250 + "." + (guess % 250 + 1));
            Assert.AreEqual("too many failed logins", refusal, "each guess came from a new address");
            int before = lookups;
            Assert.AreEqual("too many failed logins", Guess(authenticate, world.Sender, guessed, "10.9.9.9"));
            Assert.AreEqual(before, lookups, "a locked account is refused before its password is looked at");
            Assert.AreNotEqual("too many failed logins", Guess(authenticate, world.Sender, guessed + "x", "10.9.9.9"), "other accounts are not");
            Assert.AreNotEqual("too many failed logins", Guess(authenticate, world.Sender, guessed, "127.0.0.1"), "a bot on this machine is not locked out by strangers");
        }
        finally
        {
            find.SetValue(null, real);
        }
    }

    static string Guess(Type authenticate, ChatClient client, string account, string address)
    {
        SetInternal(client, "AcceptedAddress", System.Net.IPAddress.Parse(address));
        client.ServerSalt = "00112233445566778899aabbccddeeff";
        object?[] args = [client, account, "wrong-key", null, null, true];
        Assert.IsFalse((bool)authenticate.GetMethod("TryVerifyAccount", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args)!);
        return (string)args[4]!;
    }

    sealed class ChatWorld : IDisposable
    {
        readonly ChatServer server = new();
        public ChatServer Server => server;
        public readonly CapturingClient Sender;
        public readonly CapturingClient Recipient;

        public ChatWorld()
        {
            Sender = Client(SenderId, "HelpbotFixture");
            Recipient = Client(RecipientId, "ReceiverFixture");
            Recipient.KnownClients.Add(SenderId);
        }

        public CapturingClient Client(uint id, string name)
        {
            var client = new CapturingClient(server);
            // Character(0) avoids the normal DAO name lookup; the fixture supplies authenticated-state fields.
            client.Character.CharacterId = id;
            client.Character.characterName = name;
            bool registered = (bool)typeof(ChatServer).GetMethod("RegisterClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(server, new object[] { client })!;
            Assert.IsTrue(registered);
            return client;
        }

        public void Dispose()
        {
            LftRegistry.Remove(SenderId);
            Sender.Dispose();
            Recipient.Dispose();
        }
    }

    sealed class CapturingClient : ChatClient
    {
        byte[] pending = Array.Empty<byte>();
        public readonly List<byte[]> Sent = new();
        public bool RetainPacketBuffers;
        public bool DisposeOnSend;
        public bool HasSocket => _tcpSock != null;
        public BufferSegment? ReceivedSegment;
        public ManualResetEventSlim? DisposedReceiveExited;

        public CapturingClient(ChatServer server, Socket? socket = null) : base(server)
        {
            if (socket != null)
            {
                _tcpSock.Dispose();
                _tcpSock = socket;
            }

            // The fixture stands for a connection that already proved its character; Parser drops anything else.
            typeof(ChatClient).GetMethod("MarkChatReady", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, null);
            // A plain player: the GM line flag otherwise reads the fixture character's roles from the database.
            Character.Access = AORebirth.Core.Security.StaffAccess.None;
        }

        protected override bool OnReceive(BufferSegment buffer)
        {
            ReceivedSegment = buffer;
            try { return base.OnReceive(buffer); }
            finally
            {
                if (!HasSocket)
                {
                    DisposedReceiveExited?.Set();
                }
            }
        }

        public override void Send(byte[] packet, int offset, int length)
        {
            if (RetainPacketBuffers)
            {
                Assert.AreEqual(0, offset);
                Assert.AreEqual(packet.Length, length);
                Sent.Add(packet);
            }
            else
            {
                Sent.Add(packet.AsSpan(offset, length).ToArray());
            }
            if (DisposeOnSend)
            {
                Dispose();
            }
        }

        public void FeedInReceiveSegments(byte[] wire)
        {
            for (int offset = 0; offset < wire.Length && HasSocket; offset += ClientBase.BufferSize)
            {
                // ProcessReceive stops reading a disposed client; a disconnected stream gets no further chunk.
                Feed(wire.AsSpan(offset, Math.Min(ClientBase.BufferSize, wire.Length - offset)));
            }
        }

        public void Feed(ReadOnlySpan<byte> chunk, int segmentOffset = 0)
        {
            byte[] received = new byte[pending.Length + chunk.Length];
            pending.CopyTo(received, 0);
            chunk.CopyTo(received.AsSpan(pending.Length));
            byte[] storage = new byte[segmentOffset + received.Length];
            received.CopyTo(storage, segmentOffset);
            _offset = 0;
            _remainingLength = received.Length;
            bool consumed = OnReceive(BufferSegment.CreateSegment(storage, segmentOffset, received.Length));
            pending = consumed ? Array.Empty<byte>() : received.AsSpan(_offset, _remainingLength).ToArray();
            if (consumed)
            {
                _remainingLength = 0;
            }
        }
    }
}
