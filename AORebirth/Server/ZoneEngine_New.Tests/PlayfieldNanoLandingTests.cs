namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Teams;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A playfield nano (CastOnPf) reaches each player as their own cast, the way retail sends it (team request #130,
    /// capture 2026-12-06T13:10:38Z, DB1): CastNanoSpell naming the player as caster and target, Unknown1 = 1, then the
    /// buff's SetNanoDuration, and no FinishNanoCasting; a CastNano child the landing runs on the same player is shown the
    /// same way. A nano another character lands on a player any other way still shows nothing (bug #655).
    /// </summary>
    [TestClass]
    public sealed class PlayfieldNanoLandingTests
    {
        const int ParentId = 269663;
        const int ChildId = 270012;
        const int FriendlyId = 281064;
        const int MachineGrindsId = 274102;
        const int XanBlessingId = 274101;

        /// <summary>Flag 0x80000 (NoTimerNotify), which every nano of the retail DB1 capture carries (Flags 638976).</summary>
        const NanoFlags Instant = NanoFlags.NoTimerNotify;

        static NanoSpell Friendly() => TestNanos.Create(FriendlyId, can: CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly, flags: Instant);

        /// <summary>
        /// Team request #172 (bug #1103), DB2: the red artifact's playfield nano The Machine Grinds to Life 274102
        /// (instant) casts Xan Blessing of the Enemy 274101 (Flags 114688: IsBuff, IsHostile, NotRemovable, no 0x80000)
        /// on its players. A CastNanoSpell for that child opened a cast record the client waits on for a finish that
        /// never came: the player could cast no nano and loot nothing ("Please wait") until they zoned. The child still
        /// lands, and reaches the player as its SetNanoDuration with no cast to wait on.
        /// </summary>
        [TestMethod]
        public void ANonInstantChildOfAPlayfieldNanoLandsWithNoCastLeftOpenOnThePlayer()
        {
            NanoSpell blessing = TestNanos.Create(XanBlessingId, durationCentiseconds: 6000,
                can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
                flags: NanoFlags.IsBuff | NanoFlags.NotRemovable | NanoFlags.IsHostile);
            NanoSpell grinds = TestNanos.Create(MachineGrindsId, durationCentiseconds: 0,
                can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
                flags: Instant | NanoFlags.NotRemovable,
                modifiers: [new ItemSpell { FunctionType = (int)FunctionType.CastNano, Arguments = [XanBlessingId] }]);
            var items = new StubItemBuilder().Add(grinds).Add(blessing);
            using var world = new World(items);
            NpcCharacter artifact = world.Npc(900);
            Player healer = world.Player(1);

            Assert.IsTrue(Use(artifact, items, FunctionType.PlayfieldNano, MachineGrindsId));

            Assert.IsTrue(healer.TryGetBuff(XanBlessingId, out _), "the blessing still lands");
            List<MessageBody> sent = world.Sent(healer);
            // The defect: CastNanoSpell 274101 to the player, never finished.
            Assert.IsFalse(sent.OfType<CastNanoSpellMessage>().Any(m => m.NanoId == XanBlessingId),
                "no cast record is opened for a nano the client would wait on");
            Assert.IsFalse(sent.OfType<CharacterActionMessage>().Any(m => m.Action == CharacterActionType.FinishNanoCasting),
                "no finish either: it would lock the blessing's school on the player");
            Assert.IsTrue(sent.OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.SetNanoDuration && m.Target.Instance == XanBlessingId),
                "the blessing reaches the player as its duration");
            // Every cast the player was shown is one the client runs without waiting.
            Assert.IsTrue(sent.OfType<CastNanoSpellMessage>().All(m => items.CreateTemplate(m.NanoId, m.NanoId, 1)
                is var template && ((NanoFlags)template.Flags & NanoFlags.NoTimerNotify) != 0));
        }

        [TestMethod]
        public void ANonInstantPlayfieldNanoItselfOpensNoCastOnThePlayer()
        {
            var items = new StubItemBuilder()
                .Add(TestNanos.Create(FriendlyId, can: CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly, flags: NanoFlags.IsBuff));
            using var world = new World(items);
            NpcCharacter tower = world.Npc(900);
            Player player = world.Player(1);

            Assert.IsTrue(Use(tower, items, FunctionType.PlayfieldNano, FriendlyId));

            Assert.IsTrue(player.TryGetBuff(FriendlyId, out _));
            Assert.AreEqual(0, world.Sent(player).OfType<CastNanoSpellMessage>().Count());
        }

        [TestMethod]
        public void ABossPlayfieldNanoIsShownToEveryPlayerAsTheirOwnCast()
        {
            var items = new StubItemBuilder()
                .Add(Friendly());
            using var world = new World(items);
            NpcCharacter boss = world.Npc(900);
            Player first = world.Player(1);
            Player second = world.Player(2);

            Assert.IsTrue(Use(boss, items, FunctionType.PlayfieldNano, FriendlyId));

            foreach (Player player in new[] { first, second })
            {
                Assert.IsTrue(player.TryGetBuff(FriendlyId, out _), $"player {player.Identity.Instance} buff");
                AssertOwnCastThenDuration(player, FriendlyId);
                Assert.IsFalse(world.Sent(player).OfType<CharacterActionMessage>()
                    .Any(m => m.Action == CharacterActionType.FinishNanoCasting), "no FinishNanoCasting");
            }

            // The boss is not told it cast anything on them.
            Assert.IsFalse(world.Sent(first).OfType<CastNanoSpellMessage>().Any(m => m.Caster.Instance == 900));
        }

        [TestMethod]
        public void TheChildAHostilePlayfieldNanoCastsOnThePlayerIsShownAsTheirOwnCastToo()
        {
            NanoSpell child = TestNanos.Create(ChildId, durationCentiseconds: 18000, can: CanFlags.ApplyOnHostile, flags: Instant);
            NanoSpell parent = TestNanos.Create(
                ParentId,
                durationCentiseconds: 100,
                can: CanFlags.ApplyOnHostile,
                // Retail's 269663 holds a 1 s NCU entry (SetNanoDuration 100) around the child it casts.
                flags: NanoFlags.IsBuff | Instant,
                modifiers: [new ItemSpell { FunctionType = (int)FunctionType.CastNano, Arguments = [ChildId] }]);
            var items = new StubItemBuilder().Add(parent).Add(child);
            using var world = new World(items);
            NpcCharacter boss = world.Npc(900);
            Player player = world.Player(1);

            Assert.IsTrue(Use(boss, items, FunctionType.PlayfieldNano, ParentId));

            Assert.IsTrue(player.TryGetBuff(ParentId, out _), "parent landed");
            Assert.IsTrue(player.TryGetBuff(ChildId, out Buff? debuff), "child landed");
            // Aggro and attribution stay with the boss.
            Assert.AreEqual(900, debuff!.Source.Instance);

            List<MessageBody> sent = world.Sent(player);
            int[] casts = sent.OfType<CastNanoSpellMessage>().Select(m => m.NanoId).ToArray();
            CollectionAssert.AreEqual(new[] { ParentId, ChildId }, casts);
            foreach (CastNanoSpellMessage cast in sent.OfType<CastNanoSpellMessage>())
            {
                Assert.AreEqual(player.Identity, cast.Identity);
                Assert.AreEqual(player.Identity, cast.Target);
                Assert.AreEqual(player.Identity, cast.Caster);
                Assert.AreEqual(1, cast.Unknown1);
            }

            // Retail order: parent cast, parent duration, child cast, child duration; no finish.
            int[] order = sent
                .Select(m => m switch
                {
                    CastNanoSpellMessage c => c.NanoId,
                    CharacterActionMessage { Action: CharacterActionType.SetNanoDuration } d => -d.Target.Instance,
                    _ => 0
                })
                .Where(v => v != 0)
                .ToArray();
            CollectionAssert.AreEqual(new[] { ParentId, -ParentId, ChildId, -ChildId }, order);
            Assert.IsFalse(sent.OfType<CharacterActionMessage>().Any(m => m.Action == CharacterActionType.FinishNanoCasting));
        }

        [TestMethod]
        public void APlayersOwnPlayfieldNanoLandsOnThemWithoutAFinish()
        {
            var items = new StubItemBuilder()
                .Add(Friendly());
            using var world = new World(items);
            Player player = world.Player(1);

            Assert.IsTrue(Use(player, items, FunctionType.PlayfieldNano, FriendlyId));

            Assert.IsTrue(player.TryGetBuff(FriendlyId, out _));
            AssertOwnCastThenDuration(player, FriendlyId);
            Assert.IsFalse(world.Sent(player).OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.FinishNanoCasting));
        }

        [TestMethod]
        public void ANanoAnotherCharacterLandsDirectlyStillShowsThePlayerNoCast()
        {
            var items = new StubItemBuilder()
                .Add(Friendly());
            using var world = new World(items);
            NpcCharacter boss = world.Npc(900);
            Player player = world.Player(1);

            Assert.IsTrue(UseOn(boss, player, items, FunctionType.CastNano, FriendlyId));

            // Bug #655: the buff arrives as its SetNanoDuration alone.
            Assert.IsTrue(player.TryGetBuff(FriendlyId, out _));
            List<MessageBody> sent = world.Sent(player);
            Assert.AreEqual(0, sent.OfType<CastNanoSpellMessage>().Count());
            Assert.IsFalse(sent.OfType<CharacterActionMessage>().Any(m => m.Action == CharacterActionType.FinishNanoCasting));
            Assert.IsTrue(sent.OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.SetNanoDuration && m.Target.Instance == FriendlyId));
        }

        [TestMethod]
        public void APlayersOwnItemCastOnThemselvesStillFinishes()
        {
            var items = new StubItemBuilder()
                .Add(Friendly());
            using var world = new World(items);
            Player player = world.Player(1);

            Assert.IsTrue(Use(player, items, FunctionType.CastNano, FriendlyId));

            List<MessageBody> sent = world.Sent(player);
            AssertOwnCastThenDuration(player, FriendlyId);
            Assert.IsTrue(sent.OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.FinishNanoCasting && m.Parameter2 == FriendlyId));
        }

        static void AssertOwnCastThenDuration(Player player, int nanoId)
        {
            List<MessageBody> sent = ((RecordingZoneSession)player.Session!).Sent;
            int castAt = sent.FindIndex(m => m is CastNanoSpellMessage c && c.NanoId == nanoId);
            Assert.IsTrue(castAt >= 0, "CastNanoSpell sent to the player");
            var cast = (CastNanoSpellMessage)sent[castAt];
            Assert.AreEqual(player.Identity, cast.Identity);
            Assert.AreEqual(player.Identity, cast.Target);
            Assert.AreEqual(player.Identity, cast.Caster);
            Assert.AreEqual(1, cast.Unknown1);
            int durationAt = sent.FindIndex(
                m => m is CharacterActionMessage { Action: CharacterActionType.SetNanoDuration } d && d.Target.Instance == nanoId);
            Assert.IsTrue(durationAt > castAt, "SetNanoDuration follows the CastNanoSpell");
        }

        static bool Use(Character user, StubItemBuilder items, FunctionType function, int nanoId)
            => UseOn(user, user, items, function, nanoId);

        static bool UseOn(Character user, Character target, StubItemBuilder items, FunctionType function, int nanoId)
        {
            var template = new ItemTemplate
            {
                Id = 9000,
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] = [new ItemSpell { FunctionType = (int)function, Arguments = [nanoId] }]
                }
            };
            return template.ExecuteOnUseSpells(target, NoInventory.Create(), items, source: user);
        }

        /// <summary>An inventory store that stores nothing: these landings carry no items.</summary>
        class NoInventory : DispatchProxy
        {
            internal static IInventoryRepository Create() => DispatchProxy.Create<IInventoryRepository, NoInventory>();

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                Type? returnType = targetMethod?.ReturnType;
                return returnType == null || returnType == typeof(void) || !returnType.IsValueType
                    ? null
                    : Activator.CreateInstance(returnType);
            }
        }

        sealed class World : IDisposable
        {
            readonly ServiceProvider _services;
            readonly DynelRegistry _registry = new();
            readonly PlayfieldManager _manager;
            readonly Playfield _playfield;

            public World(StubItemBuilder items)
            {
                _manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
                Set(_manager, "_sync", new Lock());
                Set(_manager, "_playersByCharacterId", new Dictionary<int, Player>());
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new TeamService(dispatchOnOwner: (_, action) => action()))
                    .AddSingleton(_manager)
                    .AddSingleton<WorldSimulationAccess>()
                    .AddSingleton<IItemBuilder>(items)
                    .AddSingleton(NoInventory.Create())
                    .BuildServiceProvider();
                _playfield = BarePlayfield.Create(4001, _services);
            }

            public Player Player(int id)
            {
                Player player = TestWorld.CreatePlayer(id);
                player.Stats.Set(CharacterStat.MaxNCU, 60);
                player.Stats.Set(CharacterStat.Level, 60);
                var session = new RecordingZoneSession();
                session.BindPlayer(player);
                player.Session = session;
                player.Playfield = _playfield;
                player.Position = new Vector3(id, 0, 0);
                _registry.Register(player);
                _manager.RegisterPlayer(player);
                return player;
            }

            public NpcCharacter Npc(int id)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Position = new Vector3(0, 0, 0),
                    Attackable = true
                };
                npc.Stats.Set(CharacterStat.MaxNCU, 60);
                npc.Stats.Set(CharacterStat.Level, 200);
                _registry.Register(npc);
                return npc;
            }

            public List<MessageBody> Sent(Player player) => ((RecordingZoneSession)player.Session!).Sent;

            public void Dispose() => _services.Dispose();

            static void Set(object target, string field, object value)
                => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
        }
    }
}
