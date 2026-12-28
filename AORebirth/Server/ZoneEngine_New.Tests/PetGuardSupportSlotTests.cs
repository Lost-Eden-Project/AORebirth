namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Chat;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// An Engineer's support pet (PRM0, and the Predator/Marauder dogs) shares the Support slot with the
    /// Metaphysicist's mezz pets. Every pet of that slot used to be taken for a mezz pet, so /pet guard put the
    /// Engineer's pet on follow and it never defended its owner. Only the pets PetTypes.json lists under MezzPets turn
    /// guard into follow.
    /// </summary>
    [TestClass]
    public sealed class PetGuardSupportSlotTests
    {
        const string EngineerPet = "PRM0";
        const string MezzPet = "DEMD";
        const string ServiceTower = "PWZQ";
        const string HealPet = "HLPT";
        const string GuardLine = "I will guard you with my life, master!";

        [TestMethod]
        public void TowerCommandsReachOnlyServiceTowersAndPetCommandsNeverThem()
        {
            using var world = new PetWorld();
            PetController pet = world.Pet(EngineerPet);
            PetController tower = world.Pet(ServiceTower, 5001);
            world.Pets.Command(world.Owner, PetCommandCode.Follow, []);
            Assert.AreEqual(PetMode.Follow, pet.Mode);

            // "/tower wait": the client sends the pet command with no pets named and its tower flag set.
            PetMode petBefore = pet.Mode;
            world.Pets.Command(world.Owner, PetCommandCode.Wait, [], towers: true);
            Assert.AreEqual(PetMode.Wait, tower.Mode, "the service tower obeys /tower");
            Assert.AreEqual(petBefore, pet.Mode, "the attack pet ignores /tower");

            // "/pet follow": every pet but the tower.
            world.Pets.Command(world.Owner, PetCommandCode.Follow, [], towers: false);
            Assert.AreEqual(PetMode.Follow, pet.Mode);
            Assert.AreEqual(PetMode.Wait, tower.Mode, "/pet never moves a service tower");
        }

        [TestMethod]
        public void EngineerSupportPetGuardsWhenToldToGuard()
        {
            using var world = new PetWorld();
            PetController pet = world.Pet(EngineerPet);

            world.Pets.Command(world.Owner, PetCommandCode.Follow, []);
            Assert.AreEqual(PetMode.Follow, pet.Mode);

            world.Pets.Command(world.Owner, PetCommandCode.Guard, []);
            Assert.AreEqual(PetMode.Guard, pet.Mode, "/pet guard puts the Engineer's support pet on guard");
        }

        [TestMethod]
        public void MezzPetStillFollowsWhenToldToGuard()
        {
            using var world = new PetWorld();
            PetController pet = world.Pet(MezzPet);

            world.Pets.Command(world.Owner, PetCommandCode.Guard, []);
            Assert.AreEqual(PetMode.Follow, pet.Mode, "a mezz pet's guard is follow: it only fights when sent");
        }

        /// <summary>
        /// Bug #899 (team request #91): /pet guard put the pet on guard but it said nothing, while follow, wait,
        /// attack and terminate each answer. Every kind of pet that takes the order (a guarding pet, a heal pet, a
        /// mezz pet) now answers its owner with a Guard line from PetReplies.json, like the other orders.
        /// </summary>
        [TestMethod]
        public void EveryPetAnswersItsOwnerWhenToldToGuard()
        {
            foreach (string hash in new[] { EngineerPet, MezzPet, HealPet })
            {
                using var world = new PetWorld();
                world.Pet(hash, hash == HealPet ? PetTypes.Heal : null);

                world.Pets.Command(world.Owner, PetCommandCode.Guard, []);

                Assert.AreEqual(1, world.Chat.Lines.Count, hash + ": the pet answers /pet guard once");
                (string text, IReadOnlyList<int> recipients, byte[]? blob) = world.Chat.Lines[0];
                StringAssert.EndsWith(text, ": " + GuardLine, hash + ": the Guard line from PetReplies.json");
                StringAssert.Contains(text, "'s pet, ", hash + ": the answer is the owner's pet speaking");
                CollectionAssert.AreEqual(new[] { world.Owner.Identity.Instance }, (System.Collections.ICollection)recipients,
                    hash + ": only the owner hears it");
                CollectionAssert.AreEqual(VicinityChatRelay.PetAnswerBlob, blob, hash + ": sent as a pet answer");
            }
        }

        [TestMethod]
        public void PetReportShowsTheNumbersBehindThePercentages()
            => Assert.AreEqual(
                "Predator M-30: Health: 50% (2500/5000) Nano: 25% (300/1200) NCU: 0/137 Position: 3230,866",
                ReportOf("Predator M-30", 2500, 5000, 300, 1200));

        [TestMethod]
        public void PetReportOfALongNameKeepsItsPosition()
        {
            string line = ReportOf(new string('N', 80), 1234567, 1234567, 123456, 123456);

            StringAssert.StartsWith(line, "NNN");
            StringAssert.EndsWith(line, " Position: 3230,866");
            Assert.AreEqual(ClientFeedback.MaxTextArgumentLength, line.Length);
        }

        /// <summary>The line the owner is sent for /pet report.</summary>
        static string ReportOf(string name, int health, int maxHealth, int nano, int maxNano)
        {
            using var world = new PetWorld();
            world.Pet(EngineerPet);
            NpcCharacter pet = world.Owner.OwnedPets.All.Single();
            pet.Name = name;
            pet.Position = new Vector3(3230.7, 0, 866.2);
            pet.Stats.Set(CharacterStat.MaxHealth, maxHealth);
            pet.Stats.Set(CharacterStat.Health, health);
            pet.Stats.Set(CharacterStat.MaxNanoEnergy, maxNano);
            pet.Stats.Set(CharacterStat.CurrentNano, nano);
            pet.Stats.Set(CharacterStat.MaxNCU, 137);
            var session = new Session();
            world.Owner.Session = session;

            world.Pets.Command(world.Owner, PetCommandCode.Report, []);

            string message = session.Sent.OfType<FormatFeedbackMessage>().Single().Message;
            string prefix = ClientFeedback.FormatText(ClientFeedback.PlainText);
            // The empty message is prefix + its terminator; the argument adds 's' and a length byte before the text.
            int start = message.IndexOf('s', prefix.Length - 1) + 2;
            return message.Substring(start, message[start - 1] - 1);
        }

        [TestMethod]
        public void ShippedPetRepliesHaveAGuardLine()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            if (!File.Exists(Path.Combine(root, PetReplyCatalog.FileName)))
                Assert.Inconclusive("No PetReplies.json in the resolved GameData root.");

            Assert.IsNotNull(PetReplyCatalog.For(root).Pick(PetCommandCode.Guard), "a pet has something to say to /pet guard");
        }

        [TestMethod]
        public void ShippedCatalogKeepsEngineerPetsOffTheMezzList()
        {
            PetTypeCatalog catalog = PetTypeCatalog.For(GameDataPaths.ResolveRuntimeRoot());
            if (catalog.Count == 0)
                Assert.Inconclusive("No PetTypes.json in the resolved GameData root.");

            foreach (string hash in new[] { "PRM0", "PDM3", "UPPE", "ADPE", "SMPE", "MIPE", "MAM4", "MLMA", "RMM6" })
            {
                Assert.AreEqual(PetTypes.Support, catalog.TypeOf(hash), hash + " is a Support pet");
                Assert.IsFalse(catalog.IsMezzPet(hash), hash + " is an Engineer pet, not a mezz pet");
            }

            Assert.IsTrue(catalog.IsMezzPet("DEMD"), "Deranged Mindreaver is a Metaphysicist mezz pet");
        }

        /// <summary>A bare playfield with a PetService and a pet catalog holding one Engineer and one mezz pet.</summary>
        sealed class PetWorld : IDisposable
        {
            const int PlayfieldId = 4583;

            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly string _root;
            readonly Playfield _playfield;
            int _nextNpc = 2000;

            public PetWorld()
            {
                _root = Path.Combine(Path.GetTempPath(), "PetGuardSupportSlotTests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_root);
                File.WriteAllText(Path.Combine(_root, PetTypeCatalog.FileName),
                    "{\"DefaultType\":1,\"MezzPets\":[\"" + MezzPet + "\"],\"Types\":{\"" + EngineerPet + "\":2001,\""
                    + MezzPet + "\":2001,\"" + ServiceTower + "\":5001,\"" + HealPet + "\":" + PetTypes.Heal + "}}");
                File.WriteAllText(Path.Combine(_root, PetReplyCatalog.FileName),
                    "{\"Guard\":[\"" + GuardLine + "\"],\"Follow\":[\"I shall follow you, master!\"]}");

                IGameData data = RootOnlyGameData.For(_root);
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(data)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new VicinityChatRelay(Chat, new Logger()))
                    .BuildServiceProvider();
                _playfield = CreatePlayfield(PlayfieldId, _services);
                Pets = new PetService(_playfield, data, new Logger());

                var items = new Items();
                Owner = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 1 }, new Logger(), items)
                {
                    FirstName = "Engineer"
                };
                Owner.Inventory.Apply(new CharacterHydrationResult(), 1, items);
                Owner.Playfield = _playfield;
                Owner.Position = new Vector3(0, 0, 0);
                Owner.Stats.Set(CharacterStat.Level, 100);
                Owner.Stats.Set(CharacterStat.MaxHealth, 1000);
                Owner.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(Owner);
            }

            public PetService Pets { get; }

            public CapturingChatLink Chat { get; } = new();

            public Player Owner { get; }

            /// <summary>A summoned pet of <paramref name="hash"/>, typed by the catalog as SummonPet types it.</summary>
            public PetController Pet(string hash) => Pet(hash, null);

            /// <summary>A summoned pet of <paramref name="hash"/>; <paramref name="expectedType"/> the type its catalog entry must give (Support when null).</summary>
            public PetController Pet(string hash, int? expectedType)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = ++_nextNpc }, new Items())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = new Vector3(1.5, 0, 0)
                };
                npc.Stats.Set(CharacterStat.Level, 100);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(npc);

                int type = PetTypeCatalog.For(_root).TypeOf(hash);
                Assert.AreEqual(expectedType ?? PetTypes.Support, type, "fixture: the pet is in its slot");
                var controller = new PetController(Owner, type, hash, 100, expiresUtc: null);
                npc.BindPet(controller);
                Owner.OwnedPets.Add(npc);
                return controller;
            }

            static Playfield CreatePlayfield(int playfieldId, IServiceProvider services)
            {
                var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = playfieldId });
                Set(playfield, "_serviceProvider", services);
                Set(playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set(playfield, "_lifecycleSync", new System.Threading.Lock());
                Set(playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
                return playfield;
            }

            static void Set(Playfield playfield, string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);

            public void Dispose()
            {
                _services.Dispose();
                try
                {
                    Directory.Delete(_root, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }

        /// <summary>The chat-server link: keeps every anonymous vicinity line it is asked to send.</summary>
        sealed class CapturingChatLink : IChatEngineLink
        {
            public List<(string Text, IReadOnlyList<int> Recipients, byte[]? Blob)> Lines { get; } = [];

            public void Start() { }
            public bool SendChatCommand(int characterId, string command) => true;
            public bool SendVicinity(int senderId, string? senderName, byte messageType, string text, IReadOnlyList<int> recipients) => true;
            public bool SendAnonymousVicinity(string text, IReadOnlyList<int> recipients, byte[]? blob = null)
            {
                Lines.Add((text, recipients, blob));
                return true;
            }
            public bool SendOrganizationMessage(int organizationId, string text) => true;
            public void Dispose() { }
        }

        /// <summary>An IGameData that only knows its root: PetService reads its catalogs from there.</summary>
        class RootOnlyGameData : DispatchProxy
        {
            string _root = string.Empty;

            public static IGameData For(string root)
            {
                IGameData data = Create<IGameData, RootOnlyGameData>();
                ((RootOnlyGameData)(object)data)._root = root;
                return data;
            }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
                => targetMethod?.Name == "get_RootPath"
                    ? _root
                    : throw new NotSupportedException(targetMethod?.Name);
        }

        sealed class Session : IZoneSession
        {
            public List<MessageBody> Sent { get; } = [];
            public SessionState State { get; set; } = SessionState.InPlay;
            public Player? Player { get; private set; }
            public void BindPlayer(Player player) => Player = player;
            public void UnbindPlayer() => Player = null;
            public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
            public void Send(byte[] packet) { }
            public void Send(MessageBody body) => Sent.Add(body);
            public void Send(MessageBody body, int sender, int receiver) => Sent.Add(body);
            public void SendInitiateCompression() { }
            public void Close() => State = SessionState.Closed;
        }

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }

        sealed class Items : IItemBuilder
        {
            public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
                Identity? identity = null, byte[]? statsBlob = null) => new()
                {
                    LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                    InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
                };

            public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
                => Create(lowId, highId, quality, source, stackCount);

            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
        }
    }
}
