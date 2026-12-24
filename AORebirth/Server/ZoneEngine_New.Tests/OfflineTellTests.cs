using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using AORebirth.Database;
using Cell.Core;
using ChatEngine.CoreServer;
using ChatEngine.Lists;
using ChatEngine.Packets;
using Dapper;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ChatClient = ChatEngine.CoreClient.Client;

namespace ZoneEngine_New.Tests;

/// <summary>
/// A tell to a player who is not online used to answer "Player not online." and drop the line. It now waits for the
/// player's next chat login, up to a full inbox of <see cref="OfflineTells.InboxSize"/> tells, and is delivered once.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("ChatNetwork")]
public sealed class OfflineTellTests
{
    const uint SenderId = 92001;
    const uint OfflineId = 92002;

    [TestMethod]
    public void ATellToAnOfflinePlayerWaitsAndReachesThemOnceAtLogin()
    {
        var store = new MemoryOfflineTellStore();
        var server = new ChatServer { OfflineTellStore = store };
        CapturingClient sender = LoggedIn(server, SenderId, "Summoner");
        CapturingClient? recipient = null;
        try
        {
            sender.Feed(TellFrame(OfflineId, "223 and 225 pet work"));

            CollectionAssert.AreEqual(
                MsgSystem.Create("Player not online. Your message will be delivered when they log in."),
                sender.Sent.Single());
            Assert.AreEqual(1, store.Waiting(OfflineId));

            recipient = LoggedIn(server, OfflineId, "Summons");
            Deliver(server, recipient);

            OfflineTell stored = store.Delivered.Single();
            Assert.AreEqual(3, recipient.Sent.Count);
            CollectionAssert.AreEqual(MsgSystem.Create("1 message arrived while you were offline."), recipient.Sent[0]);
            CollectionAssert.AreEqual(NameFrame(SenderId, "Summoner"), recipient.Sent[1]);
            CollectionAssert.AreEqual(
                MsgPrivate.Create(SenderId, Stamp(stored.SentAtUtc) + "223 and 225 pet work"),
                recipient.Sent[2]);

            // A relog, or the second login message, delivers nothing again.
            recipient.Sent.Clear();
            Deliver(server, recipient);
            Assert.AreEqual(0, recipient.Sent.Count);
            Assert.AreEqual(0, store.Waiting(OfflineId));
        }
        finally
        {
            sender.Dispose();
            recipient?.Dispose();
        }
    }

    /// <summary>
    /// EXPLOIT: a panel's button runs its command on whoever presses it, so a player could leave a GM a panel in an offline
    /// tell. A staff reader gets it broken, as in a live tell; another player gets it whole.
    /// </summary>
    [TestMethod]
    [DataRow("player", false)]
    [DataRow("helper", true)]
    public void APanelInAnOfflineTellIsBrokenForAStaffReader(string reader, bool broken)
    {
        const string Panel = "<a href=\"lepanel://v1z/Ab-_9\">Panel</a>";
        const string Command = "<a href=\"chatcmd:///command\">x</a>";
        var store = new MemoryOfflineTellStore();
        var server = new ChatServer { OfflineTellStore = store };
        CapturingClient sender = LoggedIn(server, SenderId, "Summoner");
        CapturingClient? recipient = null;
        try
        {
            sender.Feed(TellFrame(OfflineId, Panel + Command));

            recipient = LoggedIn(server, OfflineId, "Summons");
            if (broken)
                recipient.Character.Access = AORebirth.Core.Security.StaffRoleCatalog.Parse(
                    "{\"schemaVersion\":1,\"roles\":{\"helper\":{\"permissions\":[\"command.give\"]}}}", "test")
                    .Resolve(new[] { reader });
            Deliver(server, recipient);

            string text = TellText(recipient.Sent.Single(p => Opcode(p) == 30));
            Assert.AreEqual(!broken, text.Contains(Panel), text);
            Assert.IsFalse(text.Contains("<a href=\"chatcmd"), "links no player may send are broken for everyone: " + text);
        }
        finally
        {
            sender.Dispose();
            recipient?.Dispose();
        }
    }

    [TestMethod]
    public void AFullInboxRefusesTheNextTellAndTheSenderIsTold()
    {
        var store = new MemoryOfflineTellStore();
        var server = new ChatServer { OfflineTellStore = store };
        CapturingClient sender = LoggedIn(server, SenderId, "Summoner");
        CapturingClient? recipient = null;
        try
        {
            for (int index = 0; index < OfflineTells.InboxSize; index++)
            {
                Queue(server, sender, OfflineId, "tell " + index);
            }

            sender.Sent.Clear();
            Queue(server, sender, OfflineId, "one too many");
            CollectionAssert.AreEqual(
                MsgSystem.Create("Player not online, and their inbox is full (" + OfflineTells.InboxSize
                    + " messages). Your message was not sent."),
                sender.Sent.Single());

            recipient = LoggedIn(server, OfflineId, "Summons");
            Deliver(server, recipient);
            string[] received = recipient.Sent.Where(p => Opcode(p) == 30).Select(TellText).ToArray();
            Assert.AreEqual(OfflineTells.InboxSize, received.Length);
            for (int index = 0; index < received.Length; index++)
            {
                StringAssert.EndsWith(received[index], "] tell " + index, "oldest first");
            }

            // Delivered tells free the inbox.
            sender.Sent.Clear();
            recipient.Dispose();
            recipient = null;
            Queue(server, sender, OfflineId, "after login");
            CollectionAssert.AreEqual(
                MsgSystem.Create("Player not online. Your message will be delivered when they log in."),
                sender.Sent.Single());
        }
        finally
        {
            sender.Dispose();
            recipient?.Dispose();
        }
    }

    [TestMethod]
    public void ATellStoredJustAfterTheRecipientLoggedInReachesThemAtOnce()
    {
        var store = new MemoryOfflineTellStore();
        var server = new ChatServer { OfflineTellStore = store };
        CapturingClient sender = LoggedIn(server, SenderId, "Summoner");
        // Logged in and already past its own (empty) delivery when the sender's online check missed it.
        CapturingClient recipient = LoggedIn(server, OfflineId, "Summons");
        try
        {
            Deliver(server, recipient);
            Assert.AreEqual(0, recipient.Sent.Count);

            Queue(server, sender, OfflineId, "raced the login");

            Assert.AreEqual(1, recipient.Sent.Count(p => Opcode(p) == 30));
            Assert.AreEqual(0, store.Waiting(OfflineId), "not left waiting for a second login");
        }
        finally
        {
            sender.Dispose();
            recipient.Dispose();
        }
    }

    [TestMethod]
    public void ATellToNoCharacterOrAFailingStoreStillAnswersPlayerNotOnline()
    {
        var store = new MemoryOfflineTellStore();
        var server = new ChatServer { OfflineTellStore = store };
        CapturingClient sender = LoggedIn(server, SenderId, "Summoner");
        try
        {
            store.Missing.Add(OfflineId);
            Queue(server, sender, OfflineId, "nobody");
            CollectionAssert.AreEqual(MsgSystem.Create("Player not online."), sender.Sent.Single());

            sender.Sent.Clear();
            store.Missing.Clear();
            store.Fail = true;
            Queue(server, sender, OfflineId, "database down");
            CollectionAssert.AreEqual(MsgSystem.Create("Player not online."), sender.Sent.Single());

            // A login while the store is down sends nothing and does not throw out of the login.
            CapturingClient recipient = LoggedIn(server, OfflineId, "Summons");
            Deliver(server, recipient);
            Assert.AreEqual(0, recipient.Sent.Count);
            recipient.Dispose();
        }
        finally
        {
            sender.Dispose();
        }
    }

    /// <summary>
    /// The MySQL store against the local database: limits, refusal for an unknown character, oldest-first take, and two
    /// takes racing for one recipient never both getting a tell. Inconclusive without migration 20261221_offline_tells.
    /// </summary>
    [TestMethod]
    public void MySqlStoreKeepsTheLimitsAndHandsEachTellOutOnce()
    {
        const uint testSender = 0x7FFFFF01;
        int[] characters;
        using (IDbConnection connection = Connector.GetConnection())
        {
            if (connection.ExecuteScalar<long>(
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'offline_tells'") == 0)
            {
                Assert.Inconclusive("migration 20261221_offline_tells.sql is not applied to this database");
            }

            characters = connection.Query<int>(
                "SELECT c.Id FROM characters c WHERE NOT EXISTS (SELECT 1 FROM offline_tells t WHERE t.RecipientId = c.Id) "
                + "ORDER BY c.Id LIMIT 2").ToArray();
        }

        if (characters.Length < 2)
        {
            Assert.Inconclusive("needs two characters with no tells waiting");
        }

        uint first = (uint)characters[0];
        uint second = (uint)characters[1];
        var store = new MySqlOfflineTellStore();
        DateTime now = new DateTime(2026, 12, 21, 14, 5, 0, DateTimeKind.Utc);
        try
        {
            Assert.AreEqual(OfflineTellResult.Queued, store.Queue(first, testSender, "Tester", "one", false, now, 2, 3));
            Assert.AreEqual(OfflineTellResult.Queued, store.Queue(first, testSender, "Tester", "two <a>x</a>", true, now, 2, 3));
            Assert.AreEqual(OfflineTellResult.InboxFull, store.Queue(first, testSender, "Tester", "three", false, now, 2, 3));
            Assert.AreEqual(OfflineTellResult.Queued, store.Queue(second, testSender, "Tester", "four", false, now, 2, 3));
            Assert.AreEqual(OfflineTellResult.SenderLimit, store.Queue(second, testSender, "Tester", "five", false, now, 2, 3));
            Assert.AreEqual(OfflineTellResult.NoSuchCharacter, store.Queue(0x7FFFFFF0, testSender, "Tester", "six", false, now, 2, 3));

            // Two logins racing: the row lock hands every tell to exactly one of them.
            IReadOnlyList<OfflineTell>[] takes = Task.WhenAll(
                Task.Run(() => store.Take(first)), Task.Run(() => store.Take(first))).GetAwaiter().GetResult();
            OfflineTell[] taken = takes.SelectMany(t => t).ToArray();
            CollectionAssert.AreEqual(new[] { "one", "two <a>x</a>" }, taken.Select(t => t.Message).ToArray());
            Assert.IsTrue(takes.Any(t => t.Count == 0), "one take got everything, the other nothing");
            Assert.AreEqual(testSender, taken[0].SenderId);
            Assert.AreEqual("Tester", taken[0].SenderName);
            Assert.IsFalse(taken[0].Gm);
            Assert.IsTrue(taken[1].Gm);
            Assert.AreEqual(now, taken[0].SentAtUtc);
            Assert.AreEqual(DateTimeKind.Utc, taken[0].SentAtUtc.Kind);

            Assert.AreEqual(0, store.Take(first).Count);
            Assert.AreEqual("four", store.Take(second).Single().Message);
        }
        finally
        {
            using IDbConnection connection = Connector.GetConnection();
            connection.Execute("DELETE FROM offline_tells WHERE SenderId = @Sender", new { Sender = unchecked((int)testSender) });
        }
    }

    static string Stamp(DateTime sentAtUtc) =>
        "[" + sentAtUtc.ToString("MMM d HH:mm", CultureInfo.InvariantCulture) + " UTC] ";

    static ushort Opcode(byte[] packet) => BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0, 2));

    /// <summary>The text of a PrivateMessage (30): sender(4), then a 16-bit length and the text.</summary>
    static string TellText(byte[] packet)
    {
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(8, 2));
        return Encoding.Latin1.GetString(packet, 10, length);
    }

    static CapturingClient LoggedIn(ChatServer server, uint characterId, string name)
    {
        var client = new CapturingClient(server);
        client.Character.CharacterId = characterId;
        client.Character.characterName = name;
        Assert.IsTrue((bool)Invoke(server, "RegisterClient", client)!);
        return client;
    }

    static void Deliver(ChatServer server, ChatClient client) => Invoke(server, "DeliverOfflineTells", client);

    static void Queue(ChatServer server, ChatClient sender, uint recipientId, string message) =>
        Invoke(server, "QueueOfflineTell", sender, recipientId, message, false);

    static object? Invoke(ChatServer server, string method, params object[] arguments) =>
        typeof(ChatServer).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(server, arguments);

    /// <summary>PlayerName (20): the character id, then its name, so the tell window can show who sent it.</summary>
    static byte[] NameFrame(uint characterId, string name)
    {
        byte[] text = Encoding.Latin1.GetBytes(name);
        byte[] frame = new byte[4 + 4 + 2 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), 20);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), checked((ushort)(frame.Length - 4)));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), characterId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), checked((ushort)text.Length));
        text.CopyTo(frame, 10);
        return frame;
    }

    static byte[] TellFrame(uint characterId, string message)
    {
        byte[] text = Encoding.UTF8.GetBytes(message);
        byte[] body = new byte[8 + text.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0, 4), characterId);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), checked((ushort)text.Length));
        text.CopyTo(body, 6);
        byte[] frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), 30);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), checked((ushort)body.Length));
        body.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>The store contract in memory: the same limits and take-once rule as the MySQL store.</summary>
    sealed class MemoryOfflineTellStore : IOfflineTellStore
    {
        readonly object sync = new();
        readonly List<(uint Recipient, OfflineTell Tell)> rows = new();
        long nextId;
        public readonly HashSet<uint> Missing = new();
        public readonly List<OfflineTell> Delivered = new();
        public bool Fail;

        public int Waiting(uint recipientId)
        {
            lock (sync) return rows.Count(r => r.Recipient == recipientId);
        }

        public OfflineTellResult Queue(
            uint recipientId, uint senderId, string senderName, string message, bool gm, DateTime sentAtUtc,
            int inboxSize, int senderLimit)
        {
            if (Fail) throw new InvalidOperationException("store down");
            lock (sync)
            {
                if (Missing.Contains(recipientId)) return OfflineTellResult.NoSuchCharacter;
                if (rows.Count(r => r.Recipient == recipientId) >= inboxSize) return OfflineTellResult.InboxFull;
                if (rows.Count(r => r.Tell.SenderId == senderId) >= senderLimit) return OfflineTellResult.SenderLimit;
                rows.Add((recipientId, new OfflineTell
                {
                    TellId = ++nextId, SenderId = senderId, SenderName = senderName, Message = message, Gm = gm,
                    SentAtUtc = sentAtUtc
                }));
                return OfflineTellResult.Queued;
            }
        }

        public IReadOnlyList<OfflineTell> Take(uint recipientId)
        {
            if (Fail) throw new InvalidOperationException("store down");
            lock (sync)
            {
                OfflineTell[] taken = rows.Where(r => r.Recipient == recipientId).Select(r => r.Tell).OrderBy(t => t.TellId).ToArray();
                rows.RemoveAll(r => r.Recipient == recipientId);
                Delivered.AddRange(taken);
                return taken;
            }
        }
    }

    sealed class CapturingClient : ChatClient
    {
        public readonly List<byte[]> Sent = new();

        public CapturingClient(ChatServer server) : base(server)
        {
            typeof(ChatClient).GetMethod("MarkChatReady", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, null);
            Character.Access = AORebirth.Core.Security.StaffAccess.None;
        }

        public override void Send(byte[] packet, int offset, int length) => Sent.Add(packet.AsSpan(offset, length).ToArray());

        public void Feed(byte[] wire)
        {
            _offset = 0;
            _remainingLength = wire.Length;
            Assert.IsTrue(OnReceive(BufferSegment.CreateSegment(wire, 0, wire.Length)));
        }
    }
}
