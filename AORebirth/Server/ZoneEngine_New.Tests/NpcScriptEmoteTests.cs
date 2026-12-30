namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Text.Json;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Chat;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using ChatMessageType = ZoneEngine_New.Core.Chat.ChatMessageType;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Team requests #100 / #131: an NPC script's Say with Type "Emote" is a vicinity line of mood byte 3, which the client
    /// prints as "&lt;name&gt; &lt;text&gt;" in the emote colour. It reaches the players a Say from the same NPC does, with the
    /// text unchanged. A player's own client cannot send mood 3 through the say path.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptEmoteTests
    {
        [TestMethod]
        public void EmoteIsMoodByteThreeAfterSayWhisperAndShout()
        {
            Assert.AreEqual(3, (byte)ChatMessageType.Emote);
#if STALE_TESTS
            Assert.AreEqual(3, (byte)AORebirth.ChatModules.Moderation.VicinityChatType.Emote, "The chat engine's moderation enum stays in step.");
#endif
        }

        [TestMethod]
        public void ASayWithTypeEmoteCompilesAndReachesThePlayersInSayRangeAsMoodThree()
        {
            using var world = new EmoteWorld();
            Player near = world.Player(1, new Vector3(5, 0, 0));
            Player far = world.Player(2, new Vector3(20, 0, 0));

            NpcScriptProgram? program = Compile("""{ "Text": "raises her fists", "Type": "Emote" }""", out List<string> problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            world.Npc.AttachScript(new NpcScriptRunner(program, ScriptArgs.Empty, world.Npc));
            world.Npc.Scripts!.Raise(NpcScriptTrigger.Signal, 2);
            world.Npc.Scripts.Tick(Environment.TickCount64);

            Assert.AreEqual(1, world.Chat.Lines.Count, "One vicinity line.");
            (int senderId, string? senderName, byte type, string text, IReadOnlyList<int> recipients) = world.Chat.Lines[0];
            Assert.AreEqual(world.Npc.Identity.Instance, senderId);
            Assert.AreEqual(world.Npc.Name, senderName, "The client prepends the sender's name; the server sends it as it does for a Say.");
            Assert.AreEqual(3, type, "Mood byte 3.");
            Assert.AreEqual("raises her fists", text, "The text goes out unchanged; the client adds the name.");
            CollectionAssert.AreEquivalent(new[] { near.Identity.Instance }, (System.Collections.ICollection)recipients,
                "Say range (10 m): the player at 5 m hears it, the one at 20 m does not.");
            Assert.IsFalse(recipients.Contains(far.Identity.Instance));
        }

        [TestMethod]
        public void AnEmoteReachesTheSamePlayersASayDoes()
        {
            using var world = new EmoteWorld();
            world.Player(1, new Vector3(9, 0, 0));
            world.Player(2, new Vector3(11, 0, 0));
            world.Player(3, new Vector3(0, 0, 3));
            VicinityChatRelay relay = world.Relay;

            relay.Speak(world.Npc, "hello", ChatMessageType.Say);
            relay.Speak(world.Npc, "waves", ChatMessageType.Emote);

            Assert.AreEqual(2, world.Chat.Lines.Count);
            CollectionAssert.AreEquivalent((System.Collections.ICollection)world.Chat.Lines[0].Recipients,
                (System.Collections.ICollection)world.Chat.Lines[1].Recipients);
            Assert.AreEqual(0, world.Chat.Lines[0].Type);
            Assert.AreEqual(3, world.Chat.Lines[1].Type);
        }

        [TestMethod]
        public void APlayerCannotSendMoodThreeThroughTheSayPath()
        {
            using var world = new EmoteWorld();
            Player speaker = world.Player(1, new Vector3(0, 0, 1));
            world.Player(2, new Vector3(3, 0, 0));

            var message = new TextMessage { Text = "pretends to be an NPC" };
            PropertyInfo range = typeof(TextMessage).GetProperty("Range")!;
            range.SetValue(message, range.PropertyType.IsEnum ? Enum.ToObject(range.PropertyType, 3) : Convert.ChangeType(3, range.PropertyType));
            world.Relay.Relay(speaker, message);
            Assert.AreEqual(0, world.Chat.Lines.Count, "A player's mood 3 is dropped, as it was before Emote had a range.");

            // The same player's ordinary say still goes out, to themself and the neighbour.
            range.SetValue(message, range.PropertyType.IsEnum ? Enum.ToObject(range.PropertyType, 0) : Convert.ChangeType(0, range.PropertyType));
            world.Relay.Relay(speaker, message);
            Assert.AreEqual(1, world.Chat.Lines.Count);
            Assert.AreEqual(0, world.Chat.Lines[0].Type);
            Assert.AreEqual(2, world.Chat.Lines[0].Recipients.Count);
        }

        static NpcScriptProgram? Compile(string sayOperand, out List<string> problems)
        {
            string json = """{ "Id": "Test_Emote", "Handlers": [ { "On": "Signal", "Event": 2, "Do": [ { "Say": """ + sayOperand + """ } ] } ] }""";
            using JsonDocument document = JsonDocument.Parse(json);
            problems = new List<string>();
            return new NpcScriptCompiler(NpcScriptAggroTests.TemplatesOnlyGameData.Create(_ => false))
                .CompileProgram("Test_Emote.json", document.RootElement, problems);
        }

        /// <summary>The chat-server link: keeps every vicinity line it is asked to send.</summary>
        sealed class CapturingChatLink : IChatEngineLink
        {
            public List<(int SenderId, string? SenderName, byte Type, string Text, IReadOnlyList<int> Recipients)> Lines { get; } = [];

            public void Start() { }
            public bool SendChatCommand(int characterId, string command) => true;
            public bool SendVicinity(int senderId, string? senderName, byte messageType, string text, IReadOnlyList<int> recipients)
            {
                Lines.Add((senderId, senderName, messageType, text, recipients));
                return true;
            }
            public bool SendAnonymousVicinity(string text, IReadOnlyList<int> recipients, byte[]? blob = null) => true;
            public bool SendOrganizationMessage(int organizationId, string text) => true;
            public void Dispose() { }
        }

        /// <summary>An NPC at the origin on a playfield with the vicinity relay, built without the playfield constructor.</summary>
        sealed class EmoteWorld : IDisposable
        {
            const int PlayfieldId = 6123;
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            public EmoteWorld()
            {
                Relay = new VicinityChatRelay(Chat, new Logger());
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new GameplaySettings())
                    .AddSingleton(Relay)
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);

                Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 1001 }, new Items())
                {
                    Playfield = _playfield, Attackable = true, Position = new Vector3(0, 0, 0), Name = "Nadia"
                };
                Npc.Stats.Set(CharacterStat.Level, 50);
                Npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                Npc.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(Npc);
                _locality.RegisterDynel(Npc);
            }

            public CapturingChatLink Chat { get; } = new();

            public VicinityChatRelay Relay { get; }

            public NpcCharacter Npc { get; }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            public Player Player(int id, Vector3 at)
            {
                var items = new Items();
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Hearer" + id };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = _playfield;
                player.Position = at;
                player.Stats.Set(CharacterStat.Level, 50);
                player.Stats.Set(CharacterStat.MaxHealth, 1000);
                player.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            public void Dispose() => _services.Dispose();
        }

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) => throw new AssertFailedException("WARN " + message);
            public void Error(string message) => throw new AssertFailedException("ERROR " + message);
            public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }

        sealed class Items : IItemBuilder
        {
            public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
                Identity? identity = null, byte[]? statsBlob = null)
                => new()
                {
                    LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                    InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = new ItemTemplate { Id = lowId, Quality = quality }
                };
            public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
                => throw new NotSupportedException();
            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
        }
    }
}
