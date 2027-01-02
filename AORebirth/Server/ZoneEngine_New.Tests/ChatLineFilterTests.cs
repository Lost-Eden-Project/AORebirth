using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using AORebirth.ChatModules.Moderation;
using AORebirth.World.Contracts.V1;
using Cell.Core;
using ChatEngine.Channels;
using ChatEngine.CoreServer;
using ChatEngine.Packets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ChatClient = ChatEngine.CoreClient.Client;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Chat module line filters (chat module API 1.2): a player's channel line or say/whisper/shout goes through the modules'
/// filters before anyone receives it, the way ChatEngine delivers it (a real channel frame through the client parser, a
/// real World vicinity event), and a broken filter never costs the player their line.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("ChatNetwork")]
public sealed class ChatLineFilterTests
{
    const uint SpeakerId = 92001;
    const uint ListenerId = 92002;
    const uint ChannelId = 0x0000BEEF;
    static readonly byte[] Block = { 0x00, 0x00 };

    [TestMethod]
    public void OffensiveWordInAChannelIsReplacedForEveryMemberAndModule()
    {
        using var world = new FilterWorld(new WordFilter("bitch", "sweety"));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "you bitch", Block));

        Assert.AreEqual("you sweety", ChannelText(world.Listener.SingleOfType(65)));
        Assert.AreEqual("you sweety", ChannelText(world.Speaker.SingleOfType(65)), "The speaker sees what was delivered.");
        byte[] relayed = world.Listener.SingleOfType(65);
        CollectionAssert.AreEqual(Block, relayed.Skip(relayed.Length - Block.Length).ToArray(), "The block is relayed as sent.");
        Assert.AreEqual(relayed.Length - 4, (int)BinaryPrimitives.ReadUInt16BigEndian(relayed.AsSpan(2, 2)));
    }

    [TestMethod]
    public void EveryFilteredChannelTypeIsCovered()
    {
        foreach (ChannelType type in new[] { ChannelType.General, ChannelType.Shopping, ChannelType.Team, ChannelType.Raid, ChannelType.Organization })
        {
            var filter = new WordFilter("bitch", "sweety");
            using var world = new FilterWorld(filter, type);

            world.Speaker.Feed(ChannelFrame(type, ChannelId, "bitch", Block));

            Assert.AreEqual("sweety", ChannelText(world.Listener.SingleOfType(65)), type.ToString());
            Assert.AreEqual(ChatLineScope.Channel, filter.Seen.Single().Scope);
            Assert.AreEqual((byte)type, filter.Seen.Single().Channel!.Type);
        }
    }

    [TestMethod]
    public void BlockedChannelLineReachesNobodyAndTellsTheSpeakerWhy()
    {
        using var world = new FilterWorld(new BlockFilter("You are gagged for 9 more minutes."));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "let me talk", Block));

        Assert.AreEqual(0, world.Listener.Sent.Count, "A gagged line reached a channel member.");
        Assert.AreEqual(1, world.Speaker.Sent.Count);
        CollectionAssert.AreEqual(MsgSystem.Create("You are gagged for 9 more minutes."), world.Speaker.Sent[0]);
    }

    [TestMethod]
    public void AFilterThatThrowsNeverCostsThePlayerTheLine()
    {
        using var world = new FilterWorld(new ThrowingFilter(), new WordFilter("bitch", "sweety"));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch please", Block));
        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "still here", Block));

        CollectionAssert.AreEqual(new[] { "sweety please", "still here" },
            world.Listener.OfType(65).Select(ChannelText).ToArray());
    }

    [TestMethod]
    public void AnInvalidReplacementIsIgnored()
    {
        using var world = new FilterWorld(new ReplaceWith(string.Empty), new ReplaceWith(new string('x', 1025)));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "hello", Block));

        Assert.AreEqual("hello", ChannelText(world.Listener.SingleOfType(65)));
    }

    [TestMethod]
    public void FiltersRunInLoadOrderAndTheFirstBlockEndsTheChain()
    {
        var first = new WordFilter("bitch", "sweety");
        var second = new BlockFilter(null);
        var third = new WordFilter("sweety", "darling");
        using var world = new FilterWorld(first, second, third);

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch", Block));

        Assert.AreEqual("sweety", second.Seen.Single().Text, "The second filter sees the first one's text.");
        Assert.AreEqual("bitch", second.Seen.Single().OriginalText);
        Assert.AreEqual(0, third.Seen.Count, "A filter after the block still ran.");
        Assert.AreEqual(0, world.Listener.Sent.Count);
        Assert.AreEqual(0, world.Speaker.Sent.Count, "A block without a notice sent the speaker something.");
    }

    [TestMethod]
    public void AReaderWhoOptedOutGetsTheChannelLineAsSaidAndEveryoneElseTheFilteredOne()
    {
        using var world = new FilterWorld(new WordFilter("bitch", "sweety", id => id == ListenerId));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "you bitch", Block));

        Assert.AreEqual("you bitch", ChannelText(world.Listener.SingleOfType(65)));
        Assert.AreEqual("you sweety", ChannelText(world.Speaker.SingleOfType(65)), "The speaker reads by its own setting.");
        byte[] original = world.Listener.SingleOfType(65);
        CollectionAssert.AreEqual(Block, original.Skip(original.Length - Block.Length).ToArray());
        Assert.AreEqual(original.Length - 4, (int)BinaryPrimitives.ReadUInt16BigEndian(original.AsSpan(2, 2)));
    }

    [TestMethod]
    public void AReaderWhoOptedOutHearsVicinityAsSaid()
    {
        foreach (VicinityChatType type in new[] { VicinityChatType.Say, VicinityChatType.Whisper, VicinityChatType.Shout })
        {
            using var world = new FilterWorld(new WordFilter("bitch", "sweety", id => id == ListenerId));

            world.Vicinity(SpeakerId, null, (byte)type, "bitch");

            CollectionAssert.Contains(world.Listener.Sent.Select(Hex).ToList(),
                Hex(MsgVicinity.Create(SpeakerId, "bitch", (byte)type)), type.ToString());
            CollectionAssert.Contains(world.Speaker.Sent.Select(Hex).ToList(),
                Hex(MsgVicinity.Create(SpeakerId, "sweety", (byte)type)), type.ToString());
        }
    }

    [TestMethod]
    public void OptingOutKeepsTheGuardAgainstCommandLinks()
    {
        // EXPLOIT guard: the unfiltered line goes through the same link cleaning as the filtered one.
        const string line = "bitch <a href='chatcmd:///macro x /quit'>click</a>";
        using var plain = new FilterWorld();
        using var world = new FilterWorld(new WordFilter("bitch", "sweety", id => id == ListenerId));

        plain.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, line, Block));
        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, line, Block));
        plain.Vicinity(SpeakerId, null, (byte)VicinityChatType.Say, line);
        world.Vicinity(SpeakerId, null, (byte)VicinityChatType.Say, line);

        CollectionAssert.AreEqual(plain.Listener.Sent.Select(Hex).ToList(), world.Listener.Sent.Select(Hex).ToList());
        Assert.AreNotEqual(line, ChannelText(world.Listener.SingleOfType(65)), "The command link was not broken.");
    }

    [TestMethod]
    public void AReplacementForEveryoneAndABlockBeatTheOptOut()
    {
        using (var world = new FilterWorld(new WordFilter("bitch", "sweety", _ => true), new WordFilter("secret", "...")))
        {
            world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch secret", Block));
            Assert.AreEqual("sweety ...", ChannelText(world.Listener.SingleOfType(65)));
        }

        using (var world = new FilterWorld(new WordFilter("secret", "..."), new WordFilter("bitch", "sweety", _ => true)))
        {
            world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch secret", Block));
            Assert.AreEqual("bitch ...", ChannelText(world.Listener.SingleOfType(65)));
        }

        using (var world = new FilterWorld(new WordFilter("bitch", "sweety", _ => true), new BlockFilter(null)))
        {
            world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch", Block));
            Assert.AreEqual(0, world.Listener.Sent.Count, "A gagged line reached a reader who opted out of the word filter.");
        }
    }

    [TestMethod]
    public void AReaderMustOptOutOfBothFiltersToGetTheLineBeforeBoth()
    {
        using var world = new FilterWorld(new WordFilter("bitch", "sweety", _ => true),
            new WordFilter("damn", "darn", id => id == ListenerId));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "damn bitch", Block));

        Assert.AreEqual("damn bitch", ChannelText(world.Listener.SingleOfType(65)));
        Assert.AreEqual("darn sweety", ChannelText(world.Speaker.SingleOfType(65)));
    }

    [TestMethod]
    public void AReaderChoiceThatThrowsGivesTheFilteredLine()
    {
        using var world = new FilterWorld(new WordFilter("bitch", "sweety", _ => throw new InvalidOperationException("broken")));

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch", Block));

        Assert.AreEqual("sweety", ChannelText(world.Listener.SingleOfType(65)));
    }

    [TestMethod]
    public void TheClientSetsAndAsksForAModuleOptionAndOnlyItGetsTheAnswer()
    {
        using var world = new FilterWorld();
        string stored = "on";
        using var answered = new System.Threading.AutoResetEvent(false);
        world.Listener.Sending = _ => answered.Set();
        world.AddOption("wordfilter", (player, value) =>
        {
            Assert.AreEqual(ListenerId, player.CharacterId);
            return stored = value.Length == 0 ? stored : value;
        });

        foreach ((string value, string expected) in new[] { ("", "on"), ("off", "off"), ("", "off") })
        {
            world.Listener.Sent.Clear();
            world.Listener.Feed(OptionFrame("WordFilter", value));
            Assert.IsTrue(answered.WaitOne(5000), "No answer.");
            CollectionAssert.AreEqual(OptionFrame("wordfilter", expected), world.Listener.Sent.Single());
        }

        world.Listener.Sent.Clear();
        world.Listener.Feed(OptionFrame("nosuchoption", "on"));
        world.Listener.Feed(OptionFrame("wordfilter", new string('x', 65)));
        Assert.IsFalse(answered.WaitOne(200), "An option no module has, or an overlong value, was answered.");
        Assert.AreEqual("off", stored);
        Assert.AreEqual(0, world.Speaker.Sent.Count, "Another player was told.");
    }

    [TestMethod]
    public void AnOptionPacketWithoutModulesIsIgnored()
    {
        using var world = new FilterWorld();
        world.Listener.Feed(OptionFrame("wordfilter", "off"));
        world.Listener.Feed(new byte[] { 0, 120, 0, 2, 0, 0 });
        Assert.AreEqual(0, world.Listener.Sent.Count);
    }

    [TestMethod]
    public void CommandLinesAreNeverFiltered()
    {
        var filter = new BlockFilter("gagged");
        using var world = new FilterWorld(filter);

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, ".gm bitch", Block));

        Assert.AreEqual(0, filter.Seen.Count, "A '.' command went through the line filter.");
        Assert.AreEqual(0, world.Speaker.Sent.Count);
    }

    [TestMethod]
    public void VicinitySayWhisperAndShoutAreFiltered()
    {
        foreach (VicinityChatType type in new[] { VicinityChatType.Say, VicinityChatType.Whisper, VicinityChatType.Shout })
        {
            var filter = new WordFilter("bitch", "sweety");
            using var world = new FilterWorld(filter);

            world.Vicinity(SpeakerId, null, (byte)type, "bitch");

            CollectionAssert.Contains(world.Listener.Sent.Select(Hex).ToList(),
                Hex(MsgVicinity.Create(SpeakerId, "sweety", (byte)type)), type.ToString());
            CollectionAssert.DoesNotContain(world.Listener.Sent.Select(Hex).ToList(),
                Hex(MsgVicinity.Create(SpeakerId, "bitch", (byte)type)));
            ChatLine seen = filter.Seen.Single();
            Assert.AreEqual(ChatLineScope.Vicinity, seen.Scope);
            Assert.AreEqual(type, seen.VicinityType);
            Assert.IsNull(seen.Channel);
            Assert.AreEqual("Speaker", seen.SenderName);
        }
    }

    [TestMethod]
    public void BlockedVicinityLineReachesNobodyAndTellsTheSpeakerWhy()
    {
        using var world = new FilterWorld(new BlockFilter("You are gagged."));

        world.Vicinity(SpeakerId, null, (byte)VicinityChatType.Shout, "hear me");

        Assert.AreEqual(0, world.Listener.Sent.Count, "A gagged shout reached a listener.");
        Assert.AreEqual(1, world.Speaker.Sent.Count);
        CollectionAssert.AreEqual(MsgSystem.Create("You are gagged."), world.Speaker.Sent[0]);
    }

    [TestMethod]
    public void NpcSpeechIsNeverFiltered()
    {
        var filter = new BlockFilter("blocked");
        using var world = new FilterWorld(filter);

        world.Vicinity(123456, "Wounded Dockworker", (byte)VicinityChatType.Say, "Help me");

        Assert.AreEqual(0, filter.Seen.Count);
        CollectionAssert.Contains(world.Listener.Sent.Select(Hex).ToList(),
            Hex(MsgVicinity.Create(123456, "Help me", (byte)VicinityChatType.Say)));
    }

    [TestMethod]
    public void WithoutFiltersLinesAreUntouched()
    {
        using var world = new FilterWorld();

        world.Speaker.Feed(ChannelFrame(ChannelType.General, ChannelId, "bitch", Block));
        world.Vicinity(SpeakerId, null, (byte)VicinityChatType.Say, "bitch");

        Assert.AreEqual("bitch", ChannelText(world.Listener.SingleOfType(65)));
        CollectionAssert.Contains(world.Listener.Sent.Select(Hex).ToList(),
            Hex(MsgVicinity.Create(SpeakerId, "bitch", (byte)VicinityChatType.Say)));
    }

    [TestMethod]
    public void APlayerLineOnACantSendChannelReachesNobody()
    {
        var filter = new WordFilter("x", "y");
        using var world = new FilterWorld(ChannelType.Towers, ChannelFlags.CantSend, filter);

        world.Speaker.Feed(ChannelFrame(ChannelType.Towers, ChannelId, "anyone want my tower?", Block));

        Assert.AreEqual(0, world.Listener.Sent.Count, "A player's line reached a read-only channel's members.");
        Assert.AreEqual(0, world.Speaker.Sent.Count, "A player's line was echoed on a read-only channel.");
        Assert.AreEqual(0, filter.Seen.Count, "A read-only channel's player line reached the modules.");
    }

    [TestMethod]
    public void TheServerStillAnnouncesOnACantSendChannel()
    {
        using var world = new FilterWorld(ChannelType.Towers, ChannelFlags.CantSend);

        world.Announce(ChannelType.Towers, ChannelId, "All Towers", "Omni-Tek attacked Clan Tower in Greater Tir County.");

        Assert.AreEqual(1, world.Listener.Sent.Count, "The announcement did not reach the channel.");
        Assert.AreEqual(1, world.Speaker.Sent.Count);
    }

    [TestMethod]
    public void AShippedTowerChannelIsReadOnly()
    {
        IReadOnlyList<ChannelDefinition> channels = ChannelCatalog.LoadRuntime().Channels;
        foreach (string name in new[] { "All Towers", "Tower Battle Outcome" })
        {
            ChannelDefinition channel = channels.Single(x => x.Name == name);
            Assert.AreEqual(ChannelType.Towers, channel.Type, name);
            Assert.IsTrue((channel.Flags & ChannelFlags.CantSend) != 0, name + " lets players post.");
        }
    }

    [TestMethod]
    public void TheShippedGmChannelIsJoinedByTheChatChannelGmPermissionNotByGmLevel()
    {
        using var world = new FilterWorld();
        ChannelDefinition gm = ChannelCatalog.LoadRuntime().Channels.Single(x => x.Type == ChannelType.GM);
        var roles = AORebirth.Core.Security.StaffRoleCatalog.Parse(
            """{ "schemaVersion": 1, "roles": { "support": { "permissions": [ "chat.channel.gm" ] }, "builder": { "gmLevel": 1000, "permissions": [ "command.spawn" ] } } }""",
            "test");

        bool Joins(AORebirth.Core.Security.StaffAccess access)
        {
            world.Speaker.Character.Access = access;
            var context = new ChannelJoinContext(world.Speaker);
            return gm.Conditions.All(condition => condition.IsMet(context));
        }

        Assert.IsFalse(Joins(AORebirth.Core.Security.StaffAccess.None), "A player.");
        Assert.IsFalse(Joins(roles.Resolve(["builder"])), "A high GM level without chat.channel.gm.");
        Assert.IsTrue(Joins(roles.Resolve(["support"])), "chat.channel.gm with no GM level.");
        Assert.AreEqual(1000, roles.Resolve(["builder"]).GmLevel);
        world.Speaker.Character.Access = roles.Resolve(["builder"]);
        Assert.AreEqual(1000, world.Speaker.Character.CharacterGMLevel, "The chat GM flag is the roles' GM level.");
    }

    [TestMethod]
    public void ChangedRoleDefinitionsReachACharacterAlreadyInChat()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gm-roles-" + Guid.NewGuid().ToString("N"));
        string saved = System.IO.Path.Combine(root, "GmRoles.json");
        string? configured = Environment.GetEnvironmentVariable(AORebirth.Core.Security.StaffRoleSource.PathVariable);
        AORebirth.Core.Security.StaffRoleCatalog previous = ChatEngine.CoreClient.Character.RoleCatalog;
        System.IO.Directory.CreateDirectory(root);
        void Save(string permission) => System.IO.File.WriteAllText(saved,
            "{ \"schemaVersion\": 1, \"roles\": { \"support\": { \"permissions\": [ \"" + permission + "\" ] } } }");
        try
        {
            Save("chat.channel.gm");
            Environment.SetEnvironmentVariable(AORebirth.Core.Security.StaffRoleSource.PathVariable, saved);
            using var world = new FilterWorld();
            ConfiguredChannel gm = world.OnlyTheGmChannel();
            world.Speaker.Character.Access = ChatEngine.CoreClient.Character.RoleCatalog.Resolve(["support"]);
            Assert.IsTrue(gm.AddClient(world.Speaker));
            world.Speaker.Sent.Clear();

            // EXPLOIT guard: the permission is taken from the role, so the holder is out of the channel at once.
            Save("command.spawn");
            world.SweepRoles();
            Assert.IsFalse(world.Speaker.Character.Access.Has("chat.channel.gm"));
            Assert.IsFalse(world.Speaker.Channels.Contains(gm));
            Assert.IsFalse(gm.RemoveClient(world.Speaker), "The channel still delivered to it.");
            Assert.AreEqual(1, world.Speaker.OfType(61).Count(), "The client's tab was not closed.");

            // And given back: it joins without a relog. Somebody without the role is left alone.
            Save("chat.*");
            world.SweepRoles();
            Assert.IsTrue(world.Speaker.Channels.Contains(gm));
            Assert.AreEqual(1, world.Speaker.OfType(60).Count());
            Assert.AreEqual(0, world.Listener.Sent.Count);
            Assert.IsFalse(world.Listener.Channels.Contains(gm));

            // Definitions that cannot be read change nothing.
            System.IO.File.WriteAllText(saved, "{ broken");
            world.SweepRoles();
            Assert.IsTrue(world.Speaker.Character.Access.Has("chat.channel.gm"));

            // A bot is in a raid's chat only through chat.channel.any, so it goes with that permission.
            world.Speaker.IsBot = true;
            var raid = new RaidChannel(77);
            raid.AddClient(world.Speaker);
            Save("chat.channel.gm");
            world.SweepRoles();
            Assert.IsFalse(world.Speaker.Channels.Contains(raid));
            Assert.IsTrue(world.Speaker.Channels.Contains(gm));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AORebirth.Core.Security.StaffRoleSource.PathVariable, configured);
            ChatEngine.CoreClient.Character.RoleCatalog = previous;
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes);

    /// <summary>Chat packet type 120, the same both ways: string count, option name, value.</summary>
    static byte[] OptionFrame(string name, string value)
    {
        var body = new List<byte> { 0, 2 };
        foreach (string text in new[] { name, value })
        {
            body.Add((byte)(text.Length >> 8));
            body.Add((byte)text.Length);
            body.AddRange(Encoding.Latin1.GetBytes(text));
        }

        return new byte[] { 0, 120, (byte)(body.Count >> 8), (byte)body.Count }.Concat(body).ToArray();
    }

    /// <summary>The client's channel line: type, channel id, text, block.</summary>
    static byte[] ChannelFrame(ChannelType type, uint channelId, string text, byte[] block)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(text);
        byte[] body = new byte[5 + 2 + bytes.Length + 2 + block.Length];
        body[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1, 4), channelId);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(5, 2), (ushort)bytes.Length);
        bytes.CopyTo(body, 7);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(7 + bytes.Length, 2), (ushort)block.Length);
        block.CopyTo(body, 9 + bytes.Length);
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), 65);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>The text of a relayed channel line: header, channel type and id, sender id, then the text string.</summary>
    static string ChannelText(byte[] packet)
    {
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(13, 2));
        return Encoding.Latin1.GetString(packet, 15, length);
    }

    sealed class FilterWorld : IDisposable
    {
        static readonly Assembly Chat = typeof(ChatServer).Assembly;
        readonly ChatServer server = new();
        readonly object host;
        readonly List<object> deliveries = new();
        public readonly CapturingClient Speaker;
        public readonly CapturingClient Listener;

        public FilterWorld(params IChatLineFilter[] filters) : this(ChannelType.General, filters)
        {
        }

        public FilterWorld(IChatLineFilter filter, ChannelType type) : this(type, new[] { filter })
        {
        }

        /// <summary>A ChatChannels.json channel with <paramref name="flags"/>, joined the way a login joins it.</summary>
        public FilterWorld(ChannelType type, ChannelFlags flags, params IChatLineFilter[] filters) : this(type, filters, flags)
        {
        }

        FilterWorld(ChannelType type, IChatLineFilter[] filters, ChannelFlags? configuredFlags = null)
        {
            Speaker = Client(SpeakerId, "Speaker");
            Listener = Client(ListenerId, "Listener");
            if (configuredFlags is ChannelFlags flags)
            {
                var channel = new ConfiguredChannel(
                    new ChannelDefinition(ChannelId, type, "Fixture", flags, Array.Empty<ChannelCondition>()));
                server.Channels.Add(channel);
                foreach (CapturingClient member in new[] { Speaker, Listener })
                {
                    Assert.IsTrue(channel.AddClient(member));
                    byte[] join = member.SingleOfType(60);
                    int flagsAt = 11 + BinaryPrimitives.ReadUInt16BigEndian(join.AsSpan(9, 2));
                    Assert.AreEqual((uint)flags, BinaryPrimitives.ReadUInt32BigEndian(join.AsSpan(flagsAt, 4)),
                        "The client was not told the channel's flags at join.");
                    member.Sent.Clear();
                }
            }
            else
            {
                var channel = new ChannelBase(default, type, ChannelId, "Fixture");
                server.Channels.Add(channel);
                Speaker.Channels.Add(channel);
                Listener.Channels.Add(channel);
            }

            Speaker.KnownClients.Add(ListenerId);
            Listener.KnownClients.Add(SpeakerId);

            Type hostType = Chat.GetType("ChatEngine.Modules.ChatModuleHost", throwOnError: true)!;
            host = hostType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(ChatServer) })!
                .Invoke(new object[] { server });
            MethodInfo add = hostType.GetMethod("AddLineFilter", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int index = 0; index < filters.Length; index++)
            {
                add.Invoke(host, new object[] { "Fixture" + index, filters[index] });
            }

            typeof(ChatServer).GetField("Modules", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(server, host);
        }

        /// <summary>Adds a client option the way a loaded module's is added, with a delivery thread of its own.</summary>
        public void AddOption(string name, Func<AORebirth.ChatModules.Players.ChatPlayerInfo, string, string?> handler)
        {
            Type type = Chat.GetType("ChatEngine.Modules.ChatModuleDelivery", throwOnError: true)!;
            object delivery = Activator.CreateInstance(type, "Fixture", NLog.LogManager.GetCurrentClassLogger())!;
            deliveries.Add(delivery);
            host.GetType().GetMethod("AddClientOption", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(host, new object[] { name, handler, delivery });
        }

        /// <summary>
        /// Leaves the shipped GM channel as the only static one, so that no other channel's conditions ask a database for the
        /// character's side or level.
        /// </summary>
        public ConfiguredChannel OnlyTheGmChannel()
        {
            FieldInfo field = typeof(ChatServer).GetField("staticChannels", BindingFlags.Instance | BindingFlags.NonPublic)!;
            ConfiguredChannel gm = ((ConfiguredChannel[])field.GetValue(server)!).Single(x => x.channelType == ChannelType.GM);
            field.SetValue(server, new[] { gm });
            return gm;
        }

        public void SweepRoles() =>
            typeof(ChatServer).GetMethod("SweepRoles", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(server, null);

        /// <summary>A vicinity line from the zone, through World, as the chat server receives it.</summary>
        public void Vicinity(uint senderId, string? npcName, byte type, string text)
        {
            var vicinity = new VicinityMessage { Sender = (int)senderId, SenderName = npcName ?? string.Empty, ChannelType = type, Text = text };
            vicinity.Recipients.Add((int)SpeakerId);
            vicinity.Recipients.Add((int)ListenerId);
            typeof(ChatServer).GetMethod("OnWorldMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(server, new object[] { new WorldToService { Chat = new ChatEvent { Vicinity = vicinity } } });
        }

        /// <summary>A server line from the zone (Notum Wars), as World hands it to the chat server.</summary>
        public void Announce(ChannelType type, uint channelId, string senderName, string text) =>
            typeof(ChatServer).GetMethod("SendChannelMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(server, new object[] { type, channelId, senderName, text });

        CapturingClient Client(uint id, string name)
        {
            var client = new CapturingClient(server);
            client.Character.CharacterId = id;
            client.Character.characterName = name;
            // A player, set here so no database is asked for the GM roles.
            client.Character.Access = AORebirth.Core.Security.StaffAccess.None;
            bool registered = (bool)typeof(ChatServer).GetMethod("RegisterClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(server, new object[] { client })!;
            Assert.IsTrue(registered);
            // Bound to its character, as after SelectCharacter: the parser drops channel lines before this.
            typeof(ChatClient).GetMethod("MarkChatReady", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, null);
            return client;
        }

        public void Dispose()
        {
            foreach (object delivery in deliveries)
            {
                delivery.GetType().GetMethod("Stop")!.Invoke(delivery, new object[] { TimeSpan.FromSeconds(5) });
            }

            Speaker.Dispose();
            Listener.Dispose();
        }
    }

    sealed class CapturingClient : ChatClient
    {
        public readonly List<byte[]> Sent = new();
        public Action<byte[]>? Sending;

        public CapturingClient(ChatServer server) : base(server)
        {
        }

        public IEnumerable<byte[]> OfType(ushort opcode) =>
            Sent.Where(packet => BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0, 2)) == opcode);

        public byte[] SingleOfType(ushort opcode) => OfType(opcode).Single();

        public override void Send(byte[] packet, int offset, int length)
        {
            Sent.Add(packet.AsSpan(offset, length).ToArray());
            Sending?.Invoke(packet);
        }

        public void Feed(byte[] frame)
        {
            _offset = 0;
            _remainingLength = frame.Length;
            Assert.IsTrue(OnReceive(BufferSegment.CreateSegment((byte[])frame.Clone(), 0, frame.Length)));
        }
    }

    abstract class RecordingFilter : IChatLineFilter
    {
        public readonly List<ChatLine> Seen = new();

        public ChatFilterResult Filter(ChatLine line)
        {
            Seen.Add(line);
            return Decide(line);
        }

        protected abstract ChatFilterResult Decide(ChatLine line);
    }

    sealed class WordFilter(string word, string replacement, Func<uint, bool>? keepsOriginal = null) : RecordingFilter
    {
        protected override ChatFilterResult Decide(ChatLine line) =>
            line.Text.Contains(word, StringComparison.OrdinalIgnoreCase)
                ? Replaced(line.Text.Replace(word, replacement, StringComparison.OrdinalIgnoreCase))
                : ChatFilterResult.Pass;

        ChatFilterResult Replaced(string text) =>
            keepsOriginal == null ? ChatFilterResult.Replace(text) : ChatFilterResult.Replace(text, keepsOriginal);
    }

    sealed class BlockFilter(string? notice) : RecordingFilter
    {
        protected override ChatFilterResult Decide(ChatLine line) => ChatFilterResult.Block(notice);
    }

    sealed class ReplaceWith(string text) : RecordingFilter
    {
        protected override ChatFilterResult Decide(ChatLine line) => ChatFilterResult.Replace(text);
    }

    sealed class ThrowingFilter : IChatLineFilter
    {
        public ChatFilterResult Filter(ChatLine line) => throw new InvalidOperationException("broken module");
    }
}
