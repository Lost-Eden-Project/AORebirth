namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Player-reported combat and nano defects from the rubi-ka.org tracker, each driven the way the engine runs it:
/// #691 (a queued special on a mob that died left the client waiting), #539 (a calmed monster never regenerated),
/// #323 (a resisted cast finished with a result the client did not know), #625/#318 (no "executes ... within your
/// NCU" line for the player a nano landed on), #204 (a debuff landing mid-bar failed the cast) and #308 (a hostile
/// nano's end-of-run Self function acted on the caster instead of the holder) and #812 (an announced cast left open on
/// the client by a duplicate land or a death blocked every later cast).
/// </summary>
[TestClass]
public sealed class ReportedCombatAndNanoFixesTests
{
    const int CalmId = 31001;
    const int BuffId = 31002;
    const int GatedId = 31003;
    const int ParentId = 31004;
    const int ChildId = 31005;
    const int InstantId = 31006;
    const int HostileId = 31007;

    static readonly DateTime Start = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void AQueuedSpecialWhoseTargetIsGoneTellsTheClientTheAttackEnded()
    {
        using var world = new World();
        Player attacker = world.Player(1, CanFlags.Brawl);
        NpcCharacter target = world.Npc(2);
        Assert.IsTrue(SpecialAttacks.Queue(attacker, target, CharacterStat.Brawl));
        world.Session(attacker).Sent.Clear();

        world.Forget(target);
        attacker.TickQueuedSpecials();

        CharacterActionMessage ended = world.Session(attacker).Sent.OfType<CharacterActionMessage>()
            .Single(m => m.Action == CharacterActionType.StartingAttackFailed);
        Assert.AreEqual(2, ended.Parameter2, "the same close-out a refused attack start sends");
        Assert.AreEqual(attacker.Identity, ended.Identity);
    }

    [TestMethod]
    public void ACalmedMonsterIsOutOfCombatUnlessSomeoneIsFightingIt()
    {
        using var world = new World();
        Player player = world.Player(1, CanFlags.Brawl);
        NpcCharacter npc = world.Npc(2);
        npc.SetFightingTarget(player.Identity);
        Assert.IsTrue(npc.IsInCombat);

        NanoSpell calm = TestNanos.Create(CalmId, can: CanFlags.ApplyOnHostile,
            modifiers: [new ItemSpell { FunctionType = (int)FunctionType.Pacify, Arguments = [] }]);
        Assert.AreEqual(BuffApplyDecision.Apply, npc.TryApplyBuff(calm, player.Identity, Start, out _, out _));
        Assert.IsTrue(npc.IsPacified);

        Assert.IsFalse(npc.IsInCombat, "A calmed monster has no fight of its own.");

        player.SetFightingTarget(npc.Identity);
        Assert.IsTrue(npc.IsInCombat, "Being fought keeps it in combat, calm or not.");
    }

    [TestMethod]
    public void AMonsterRegeneratesWhileAttackedButNotWhileAttacking()
    {
        using var world = new World();
        Player player = world.Player(1, CanFlags.Brawl);
        NpcCharacter npc = world.Npc(2);
        npc.Stats.Set(CharacterStat.HealDelta, 5);
        npc.Stats.Set(CharacterStat.Health, 50);
        int HealthAfterTick()
        {
            npc.Tick(30); // one health tick: 29 s at no Stamina
            return npc.Stats.GetOrZero(CharacterStat.Health);
        }

        player.SetFightingTarget(npc.Identity);
        Assert.AreEqual(55, HealthAfterTick(), "Attacked but not attacking: it regenerates.");

        npc.SetFightingTarget(player.Identity);
        Assert.AreEqual(55, HealthAfterTick(), "Attacking: no regeneration.");

        NanoSpell calm = TestNanos.Create(CalmId, can: CanFlags.ApplyOnHostile,
            modifiers: [new ItemSpell { FunctionType = (int)FunctionType.Pacify, Arguments = [] }]);
        Assert.AreEqual(BuffApplyDecision.Apply, npc.TryApplyBuff(calm, player.Identity, DateTime.UtcNow, out _, out _));
        Assert.AreEqual(60, HealthAfterTick(), "Calmed: it attacks no one, so it regenerates even while attacked.");
    }

    [TestMethod]
    public void AResistedCastFinishesWithLiveResultThree()
    {
        using var world = new World();
        Player caster = world.Player(1);
        MethodInfo finish = typeof(NanoRuntime).GetMethod("AnnounceCastFinished", BindingFlags.Static | BindingFlags.NonPublic)!;

        finish.Invoke(null, [caster, BuffId, false]);
        finish.Invoke(null, [caster, BuffId, true]);

        List<CharacterActionMessage> finishes = world.Session(caster).Sent.OfType<CharacterActionMessage>()
            .Where(m => m.Action == CharacterActionType.FinishNanoCasting).ToList();
        Assert.AreEqual(2, finishes.Count);
        Assert.AreEqual(3, finishes[0].Parameter1, "resisted");
        Assert.AreEqual(1, finishes[1].Parameter1, "landed");
    }

    [TestMethod]
    public void ThePlayerANanoLandsOnIsToldWhoExecutedWhatWithinTheirNcu()
    {
        NanoSpell buff = TestNanos.Create(BuffId, can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf, attackDelay: 100);
        using var world = new World(new StubItemBuilder().Add(buff));
        Player caster = world.Player(1);
        caster.Name = "Buffer";
        Player mate = world.Player(2, x: 3);
        Assert.IsTrue(caster.TryAddUploadedNano(BuffId));
        string line = ClientFeedback.FormatText(ClientFeedback.ExecutesWithinYourNcu, "Buffer", buff.Name);

        caster.BeginNanoCast(new PendingNanoCast(buff, mate.Identity, 0, 100, Start));
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.AreEqual(1, mate.Buffs.Count, "the cast landed");
        Assert.IsTrue(world.Session(mate).Sent.OfType<FormatFeedbackMessage>().Any(m => m.Message == line),
            "the recipient reads who executed what within their NCU");
        Assert.IsFalse(world.Session(caster).Sent.OfType<FormatFeedbackMessage>().Any(m => m.Message == line),
            "the caster keeps its own executed line");

        caster.BeginNanoCast(new PendingNanoCast(buff, caster.Identity, 0, 100, Start.AddSeconds(30)));
        NanoRuntime.Tick(caster, Start.AddSeconds(32));
        Assert.AreEqual(1, caster.Buffs.Count);
        Assert.IsFalse(world.Session(caster).Sent.OfType<FormatFeedbackMessage>().Any(m => m.Message.Contains("Buffer")),
            "a self cast gets no second line");
    }

    [TestMethod]
    public void AHostileNanoAMonsterCastsTellsThePlayerItForcesTheirNcuToRunIt()
    {
        NanoSpell debuff = TestNanos.Create(HostileId, can: CanFlags.ApplyOnHostile, attackDelay: 100);
        Assert.IsTrue(debuff.IsHostile);
        using var world = new World(new StubItemBuilder().Add(debuff));
        Player victim = world.Player(1);
        NpcCharacter caster = world.Npc(2);
        caster.Name = "Baffix";
        caster.Stats.Set(CharacterStat.Side, 3);
        string forced = ClientFeedback.FormatText(ClientFeedback.ForcesYourNcuToRun, "Baffix", debuff.Name);
        string executed = ClientFeedback.FormatText(ClientFeedback.ExecutesWithinYourNcu, "Baffix", debuff.Name);

        caster.BeginNanoCast(new PendingNanoCast(debuff, victim.Identity, 0, 100, Start));
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.AreEqual(1, victim.Buffs.Count, "the debuff landed");
        List<string> lines = world.Session(victim).Sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToList();
        CollectionAssert.Contains(lines, forced, "the victim reads who forced what into their NCU");
        CollectionAssert.DoesNotContain(lines, executed, "a hostile nano is not announced as executed within the NCU");
    }

    [TestMethod]
    public void AHostileNanoThatIsNotACharactersCastPrintsNoNcuLine()
    {
        NanoSpell debuff = TestNanos.Create(HostileId, can: CanFlags.ApplyOnHostile);
        using var world = new World(new StubItemBuilder().Add(debuff));
        Player victim = world.Player(1);
        NpcCharacter source = world.Npc(2);
        source.Name = "Baffix";
        source.Stats.Set(CharacterStat.Side, 3);

        // A proc, an item use or a nano's own child lands through the immediate path, not a character's cast.
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(source, victim, HostileId, new StubItemBuilder().Add(debuff),
            new StubInventoryRepository(), Start, fromProc: true));

        Assert.AreEqual(1, victim.Buffs.Count, "the debuff landed");
        string forced = ClientFeedback.FormatText(ClientFeedback.ForcesYourNcuToRun, "Baffix", debuff.Name);
        string executed = ClientFeedback.FormatText(ClientFeedback.ExecutesWithinYourNcu, "Baffix", debuff.Name);
        Assert.IsFalse(world.Session(victim).Sent.OfType<FormatFeedbackMessage>().Any(m => m.Message == forced || m.Message == executed),
            "no NCU line for a nano no character cast");
    }

    [TestMethod]
    public void ANanoAGmGivesReadsAsExecutedWithinTheNcuEvenAHostileOne()
    {
        NanoSpell debuff = TestNanos.Create(HostileId, can: CanFlags.ApplyOnHostile);
        var items = new StubItemBuilder().Add(debuff);
        using var world = new World(items);
        Player gm = world.Player(1);
        gm.Name = "GameMaster";
        Player subject = world.Player(2, x: 3);
        string executed = ClientFeedback.FormatText(ClientFeedback.ExecutesWithinYourNcu, "GameMaster", debuff.Name);
        string forced = ClientFeedback.FormatText(ClientFeedback.ForcesYourNcuToRun, "GameMaster", debuff.Name);

        // The .give nano path: no cast, no land announce, combat legality waived.
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(gm, subject, HostileId, items, new StubInventoryRepository(), Start,
            gmApply: true, announceLand: false));

        Assert.AreEqual(1, subject.Buffs.Count, "the nano landed");
        List<string> lines = world.Session(subject).Sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToList();
        CollectionAssert.Contains(lines, executed, "the subject reads that the GM executed it within their NCU");
        CollectionAssert.DoesNotContain(lines, forced, "a GM's give is not a forced run");
        Assert.IsFalse(world.Session(gm).Sent.OfType<FormatFeedbackMessage>().Any(m => m.Message == executed),
            "the GM gets no NCU line");
    }

    [TestMethod]
    public void ADebuffLandingWhileTheBarRunsDoesNotFailTheCast()
    {
        NanoSpell gated = NanoSpell.From(new ItemTemplate
        {
            Id = GatedId,
            Name = "Gated buff",
            Quality = 10,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = 6000,
                [CharacterStat.Level] = 10,
                [CharacterStat.AttackDelay] = 100,
                [CharacterStat.Can] = unchecked((int)(CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf))
            },
            Actions =
            [
                new ItemAction
                {
                    ActionType = (int)ActionType.ToUse,
                    Requirements =
                    [
                        new ItemRequirement
                        {
                            StatNumber = (int)CharacterStat.NanoProgramming, Operator = (int)Operator.GreaterThan, Value = 100
                        }
                    ]
                }
            ],
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] = [TestNanos.Modify(CharacterStat.MaxHealth, 10)]
            }
        });
        using var world = new World(new StubItemBuilder().Add(gated));
        Player caster = world.Player(1);
        Assert.IsTrue(caster.TryAddUploadedNano(GatedId));

        caster.Stats.Set(CharacterStat.NanoProgramming, 50);
        Assert.IsFalse(NanoRuntime.CanStartCast(caster, gated, caster, Start), "the up-front gate still reads the requirement");
        caster.Stats.Set(CharacterStat.NanoProgramming, 150);
        Assert.IsTrue(NanoRuntime.CanStartCast(caster, gated, caster, Start));

        caster.BeginNanoCast(new PendingNanoCast(gated, caster.Identity, 0, 100, Start));
        // A skill drain lands while the bar runs.
        caster.Stats.Set(CharacterStat.NanoProgramming, 50);
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.AreEqual(1, caster.Buffs.Count, "the cast that started with its requirements met lands");
        Assert.IsFalse(world.Session(caster).Sent.OfType<CharacterActionMessage>()
            .Any(m => m.Action == CharacterActionType.InterruptNanoCasting));
        Assert.IsFalse(world.Session(caster).Sent.OfType<FeedbackMessage>()
            .Any(m => m.MessageId == ClientFeedback.CheckItemRequirements));
    }

    [TestMethod]
    public void AHostileNanoEndingCastsItsSelfFunctionOnTheHolderNotTheCaster()
    {
        NanoSpell child = TestNanos.Create(ChildId, durationCentiseconds: 30000,
            can: CanFlags.ApplyOnHostile | CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf);
        NanoSpell parent = TestNanos.Create(ParentId, durationCentiseconds: 500, can: CanFlags.ApplyOnHostile,
            terminate:
            [
                new ItemSpell { FunctionType = (int)FunctionType.CastNano, Target = (int)ItemTarget.Self, Arguments = [ChildId] }
            ]);
        Assert.IsTrue(parent.IsHostile);
        using var world = new World(new StubItemBuilder().Add(child).Add(parent));
        Player victim = world.Player(1);
        NpcCharacter boss = world.Npc(2);

        Assert.AreEqual(BuffApplyDecision.Apply, victim.TryApplyBuff(parent, boss.Identity, Start, out _, out _));
        NanoRuntime.Tick(victim, Start.AddSeconds(6));

        Assert.IsTrue(victim.Buffs.Any(b => b.Id == ChildId), "the end-of-run field lands on the player it held");
        Assert.IsFalse(victim.Buffs.Any(b => b.Id == ParentId));
        Assert.IsFalse(boss.Buffs.Any(b => b.Id == ChildId), "not on the boss who cast it");
    }

    [TestMethod]
    public void ADoubleStartPacketForAnInstantNanoNeverLeavesTheClientCastOpen()
    {
        // Instant, no recharge: the second start packet of one click passes every start gate and is announced.
        NanoSpell instant = TestNanos.Create(InstantId, can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf);
        using var world = new World(new StubItemBuilder().Add(instant));
        Player caster = world.Player(1);
        Assert.IsTrue(caster.TryAddUploadedNano(InstantId));

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(caster, InstantId, caster.Identity, Start));
        Assert.AreEqual(NanoCastRefusal.None,
            NanoRuntime.TryStartCast(caster, InstantId, caster.Identity, Start.AddMilliseconds(50)));

        Assert.AreEqual(1, caster.Buffs.Count, "the duplicate still lands once");
        AssertEveryCastClosed(world.Session(caster), InstantId, expectedCasts: 2);
        Assert.IsTrue(world.Session(caster).Sent.OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.InterruptNanoCasting && m.Parameter1 == InstantId),
            "the duplicate is answered with an interrupt for that nano");

        // Past the land window the player casts again: the client is not stuck.
        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(caster, InstantId, caster.Identity, Start.AddSeconds(2)));
        AssertEveryCastClosed(world.Session(caster), InstantId, expectedCasts: 3);
    }

    [TestMethod]
    public void DyingMidCastInterruptsTheCastOnTheClient()
    {
        NanoSpell buff = TestNanos.Create(BuffId, can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf, attackDelay: 300);
        using var world = new World(new StubItemBuilder().Add(buff));
        Player caster = world.Player(1);
        Assert.IsTrue(caster.TryAddUploadedNano(BuffId));

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(caster, BuffId, caster.Identity, Start));
        Assert.IsTrue(caster.IsCastingNano, "a cast bar is running");

        NanoRuntime.ClearBuffsOnDeath(caster);

        Assert.IsFalse(caster.IsCastingNano);
        AssertEveryCastClosed(world.Session(caster), BuffId, expectedCasts: 1);
        CharacterActionMessage interrupt = world.Session(caster).Sent.OfType<CharacterActionMessage>()
            .Single(m => m.Action == CharacterActionType.InterruptNanoCasting);
        Assert.AreEqual(BuffId, interrupt.Parameter1, "InterruptNanoCasting names the nano in Parameter1");
    }

    [TestMethod]
    public void ACharmEndingMidCastInterruptsTheCast()
    {
        NanoSpell buff = TestNanos.Create(BuffId, can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf, attackDelay: 300);
        using var world = new World(new StubItemBuilder().Add(buff));
        Player caster = world.Player(1);
        caster.BeginNanoCast(new PendingNanoCast(buff, caster.Identity, 0, 300, Start));

        NanoRuntime.ClearBuffsOnCharmEnd(caster);

        Assert.IsFalse(caster.IsCastingNano);
        Assert.IsTrue(world.Session(caster).Sent.OfType<CharacterActionMessage>()
            .Any(m => m.Action == CharacterActionType.InterruptNanoCasting && m.Parameter1 == BuffId));

        world.Session(caster).Sent.Clear();
        NanoRuntime.ClearBuffsOnCharmEnd(caster);
        Assert.IsFalse(world.Session(caster).Sent.OfType<CharacterActionMessage>().Any(),
            "no cast in flight, nothing to interrupt");
    }

    /// <summary>
    /// The client keeps a cast record per announced CastNanoSpell until FinishNanoCasting (Parameter2 = nano) or
    /// InterruptNanoCasting (Parameter1 = nano) answers it, and refuses every cast while one is open (bug #812).
    /// </summary>
    static void AssertEveryCastClosed(RecordingZoneSession session, int nanoId, int expectedCasts)
    {
        int started = session.Sent.OfType<CastNanoSpellMessage>().Count(m => m.NanoId == nanoId);
        List<CharacterActionMessage> actions = session.Sent.OfType<CharacterActionMessage>().ToList();
        int closed = actions.Count(m => m.Action == CharacterActionType.FinishNanoCasting && m.Parameter2 == nanoId)
            + actions.Count(m => m.Action == CharacterActionType.InterruptNanoCasting && m.Parameter1 == nanoId);
        Assert.AreEqual(expectedCasts, started, "casts announced");
        Assert.AreEqual(started, closed, "every announced cast is finished or interrupted");
    }

    /// <summary>A bare playfield with a dynel registry, locality, item and inventory stubs: enough for casts and specials.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, RecordingZoneSession> _sessions = new();

        public Playfield Playfield { get; }

        public World(StubItemBuilder? items = null)
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(items ?? new StubItemBuilder())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .BuildServiceProvider();
            Playfield = BarePlayfield.Create(4582, _services);
        }

        public Player Player(int id, CanFlags weaponCan = 0, double x = 0)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = Playfield;
            player.Position = new Vector3(x, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxNCU, 60);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 500);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _sessions[id] = session;
            if (weaponCan != 0)
            {
                player.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon
                {
                    Item = TestWorld.CreateItem(lowId: 2001, highId: 2001, name: "Starter Sword", can: weaponCan)
                });
            }

            _registry.Register(player);
            return player;
        }

        public NpcCharacter Npc(int id)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder())
            {
                Playfield = Playfield,
                Attackable = true,
                Position = new Vector3(1, 0, 0)
            };
            npc.Stats.Set(CharacterStat.Level, 60);
            npc.Stats.Set(CharacterStat.MaxHealth, 100);
            npc.Stats.Set(CharacterStat.Health, 100);
            npc.Stats.Set(CharacterStat.MaxNCU, 60);
            _registry.Register(npc);
            return npc;
        }

        public RecordingZoneSession Session(Player player) => _sessions[player.Identity.Instance];

        public void Forget(NpcCharacter npc) => _registry.Unregister(npc.Identity);

        public void Dispose() => _services.Dispose();
    }
}
