namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Commands.Setups;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// rubi-ka.org bugs driven the way the engine runs them: #655 (a proc landing on a player put that player's nano bar
/// into recharge), #776 (Mongo's taunt never broke a calm) and #522 (a drain over time, Trader Extended Line of Credit,
/// drained once at the land and never again).
/// </summary>
[TestClass]
public sealed class ProcCalmDrainFixesTests
{
    const int ProcId = 32001;
    const int CalmId = 32002;
    const int TauntId = 32003;
    const int DrainId = 32004;
    const int SelfId = 32005;

    static readonly DateTime Start = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    // #655 -----------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AProcLandingOnAPlayerDoesNotFinishACastOnThatPlayersClient()
    {
        NanoSpell proc = HostileProc();
        using var world = new World(new StubItemBuilder().Add(proc));
        Player victim = world.Player(1);
        NpcCharacter mob = world.Npc(2);
        World.SameCell(victim, mob);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(mob, victim, ProcId, world.Items, world.Inventory, Start, fromProc: true),
            "the proc lands");

        List<CharacterActionMessage> finishes = Finishes(world.Session(victim));
        Assert.AreEqual(0, finishes.Count,
            "a FinishNanoCasting for the victim's own character starts its client nano recharge");
        Assert.AreEqual(0, CastsNaming(world.Session(victim), victim).Count,
            "a CastNanoSpell naming the victim, with no finish, leaves its client a cast bar that never closes");
        Assert.IsFalse(victim.IsInNanoRecharge(Start.AddMilliseconds(1)), "and the server never locked the victim's casting");
    }

    // .give buff (stuck cast bar) -------------------------------------------------------------------------------------

    const int GivenBuffId = 32006;

    [TestMethod]
    public void GiveBuffOnAnotherPlayerLandsTheBuffWithNoCastOnAnyClient()
    {
        NanoSpell buff = GivenBuff();
        using var world = new World(new StubItemBuilder().Add(buff));
        Player gm = world.Player(1);
        Player other = world.Player(3);
        World.SameCell(gm, other);
        gm.SetTarget(other.Identity);

        Give(world, buff, gm, "buff", GivenBuffId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.IsTrue(other.Buffs.Any(b => b.Id == GivenBuffId), "the buff is in the other player's NCU");
        Assert.IsTrue(world.Session(other).Sent.OfType<CharacterActionMessage>()
                .Any(m => m.Action == CharacterActionType.SetNanoDuration && m.Target.Instance == GivenBuffId),
            "the other player's client is sent the buff's duration");
        foreach (Player player in new[] { gm, other })
        {
            Assert.AreEqual(0, world.Session(player).Sent.OfType<CastNanoSpellMessage>().Count(m => m.NanoId == GivenBuffId),
                "no client is told of a cast: a .give is none, and the record it opened never closed");
            Assert.AreEqual(0, Finishes(world.Session(player)).Count, "and none is finished, so no recharge starts");
        }
    }

    [TestMethod]
    public void GiveBuffOnYourselfLandsTheBuffWithNoCast()
    {
        NanoSpell buff = GivenBuff();
        using var world = new World(new StubItemBuilder().Add(buff));
        Player gm = world.Player(1);
        World.SameCell(gm);

        Give(world, buff, gm, "buff", GivenBuffId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.IsTrue(gm.Buffs.Any(b => b.Id == GivenBuffId));
        Assert.AreEqual(0, world.Session(gm).Sent.OfType<CastNanoSpellMessage>().Count(m => m.NanoId == GivenBuffId));
        Assert.AreEqual(0, Finishes(world.Session(gm)).Count, "a finish on the GM's own character would start their recharge");
        Assert.IsFalse(gm.IsInNanoRecharge(Start.AddMilliseconds(1)));
    }

    [TestMethod]
    public void ATeamBuffLandingOnAnotherPlayerOpensNoCastOnTheirClient()
    {
        NanoSpell buff = GivenBuff();
        using var world = new World(new StubItemBuilder().Add(buff));
        Player caster = world.Player(1);
        Player member = world.Player(3);
        World.SameCell(caster, member);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(caster, member, GivenBuffId, world.Items, world.Inventory, Start));

        Assert.IsTrue(member.Buffs.Any(b => b.Id == GivenBuffId));
        Assert.AreEqual(0, CastsNaming(world.Session(member), member).Count,
            "the member's client opens no cast record on its own character");
        Assert.AreEqual(0, Finishes(world.Session(member)).Count);
    }

    static void Give(World world, NanoSpell nano, Player gm, params string[] args)
    {
        var command = new GiveCommand(world.Items, new OneNanoCatalog(nano), Blank<InventoryFlushService>(),
            Blank<HashItemMinter>(), world.Inventory, Blank<QuestService>(), Blank<GiveSetupService>());
        command.Execute(new GmCommandContext(world.Session(gm), gm, args, command));
    }

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static List<CastNanoSpellMessage> CastsNaming(RecordingZoneSession session, Character character)
        => session.Sent.OfType<CastNanoSpellMessage>().Where(m => m.Identity == character.Identity).ToList();

    /// <summary>A friendly buff with a minute's duration, like 121335: it runs in NCU and raises max health.</summary>
    static NanoSpell GivenBuff()
        => TestNanos.Create(GivenBuffId, durationCentiseconds: 6000, attackDelay: 300,
            can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf, modifiers: [TestNanos.Modify(CharacterStat.MaxHealth, 5)]);

    sealed class OneNanoCatalog(NanoSpell nano) : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = nano;
            return aoid == nano.Id;
        }

        public ItemTemplate Require(int aoid)
            => TryGet(aoid, out ItemTemplate template) ? template : throw new KeyNotFoundException(aoid.ToString());
    }

    [TestMethod]
    public void AProcLandingOnAMonsterAndANanoLandingOnItsOwnCasterStillFinish()
    {
        NanoSpell proc = HostileProc();
        NanoSpell self = TestNanos.Create(SelfId, can: CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly,
            modifiers: [TestNanos.Modify(CharacterStat.MaxHealth, 5)]);
        using var world = new World(new StubItemBuilder().Add(proc).Add(self));
        Player player = world.Player(1);
        NpcCharacter mob = world.Npc(2);
        // The monster's packets go to its cell; the player watches from the same one.
        World.SameCell(player, mob);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, mob, ProcId, world.Items, world.Inventory, Start, fromProc: true));
        Assert.IsTrue(Finishes(world.Session(player)).Any(m => m.Identity == mob.Identity && m.Parameter2 == ProcId),
            "a monster recipient gets the live finish (capture 2026-10-02 Impale)");

        world.Session(player).Sent.Clear();
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, player, SelfId, world.Items, world.Inventory, Start));
        Assert.IsTrue(Finishes(world.Session(player)).Any(m => m.Identity == player.Identity && m.Parameter2 == SelfId),
            "a nano landing on its own caster gets the live finish (capture 2026-10-02 Dance of Fools)");
    }

    // #776 -----------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void MongoBreaksACalmThatBreaksOnANanoAttackAndTheMonsterThenHatesTheTaunter()
    {
        using var world = new World(new StubItemBuilder().Add(Taunt()));
        Player enforcer = world.Player(1);
        Player calmer = world.Player(3);
        NpcCharacter mob = world.Npc(2);
        NpcBrain brain = NpcBrain.Create(mob);
        // Empowered Sleep 224133's chances: never breaks on a debuff, always on a nano attack.
        Assert.AreEqual(BuffApplyDecision.Apply,
            mob.TryApplyBuff(Calm(breakOnSpellAttack: 100, breakOnDebuff: 0), calmer.Identity, Start, out _, out _));
        Assert.IsTrue(mob.IsPacified);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(enforcer, mob, TauntId, world.Items, world.Inventory, Start));

        Assert.IsFalse(mob.IsPacified, "the taunt rolls the calm's nano-attack break chance");
        Assert.IsFalse(mob.Buffs.Any(b => b.Id == CalmId));
        Assert.IsTrue(brain.Hate.ThreatOf(enforcer.Identity) >= 500f, "the taunt's threat lands once the calm is gone");
    }

    [TestMethod]
    public void ACalmThatNeverBreaksOnANanoAttackHoldsThroughMongoWhateverItsDebuffChance()
    {
        using var world = new World(new StubItemBuilder().Add(Taunt()));
        Player enforcer = world.Player(1);
        NpcCharacter mob = world.Npc(2);
        NpcBrain brain = NpcBrain.Create(mob);
        Assert.AreEqual(BuffApplyDecision.Apply,
            mob.TryApplyBuff(Calm(breakOnSpellAttack: 0, breakOnDebuff: 100), enforcer.Identity, Start, out _, out _));

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(enforcer, mob, TauntId, world.Items, world.Inventory, Start));

        Assert.IsTrue(mob.IsPacified);
        Assert.IsTrue(brain.Hate.IsEmpty, "a calmed monster keeps no hate");
        Assert.AreEqual(Identity.None, mob.FightingTarget);
    }

    // Alien Napalm (Lost Eden 2026-12-03: Mongo pulled a napalm, whose tower gun then killed the Enforcer) ----------

    /// <summary>MonsterData 259399's Features (Alien Napalm, Searing Flame): CanBeAttacked clear, as the client reads it.</summary>
    const int NapalmBodyFeatures = 0x20008000;

    const int AggressionEnhancerId = 32007;

    static NpcCharacter Napalm(World world, int id)
    {
        NpcCharacter napalm = world.Npc(id);
        napalm.Stats.Set(CharacterStat.Features, NapalmBodyFeatures);
        return napalm;
    }

    [TestMethod]
    public void MongoOnAnAlienNapalmIsRefusedAndTheNapalmNeverTurnsOnTheEnforcer()
    {
        using var world = new World(new StubItemBuilder().Add(Taunt()));
        Player enforcer = world.Player(1);
        NpcCharacter napalm = Napalm(world, 2);
        NpcBrain brain = NpcBrain.Create(napalm);
        World.SameCell(enforcer, napalm);

        Assert.IsFalse(NanoRuntime.TryApplyImmediate(enforcer, napalm, TauntId, world.Items, world.Inventory, Start),
            "the taunt is an attack on a body nobody may attack");
        Assert.IsTrue(brain.Hate.IsEmpty, "the napalm keeps no hate for the enforcer");
        Assert.AreEqual(Identity.None, napalm.FightingTarget, "so it never starts shooting");
        Assert.IsFalse(NanoCastFunctions.IsCaughtByHostileArea(enforcer, napalm),
            "and a hostile area (Mongo's spread, an area nuke) passes over it");
    }

    [TestMethod]
    public void AnAggressionEnhancerUsedOnAnAlienNapalmGivesItNoHate()
    {
        using var world = new World(new StubItemBuilder());
        Player enforcer = world.Player(1);
        NpcCharacter napalm = Napalm(world, 2);
        NpcBrain brain = NpcBrain.Create(napalm);
        World.SameCell(enforcer, napalm);
        var taunt = new ItemSpell
        {
            FunctionType = (int)FunctionType.TauntNpc,
            Target = (int)ItemTarget.Target,
            Arguments = [2000],
            Requirements = []
        };

        Assert.IsFalse(ItemUseFunctions.TryExecute(AggressionEnhancerId, napalm, enforcer, taunt, world.Inventory, world.Items),
            "an item's TauntNpc is refused on its own, not only behind the nano gate");
        Assert.IsTrue(brain.Hate.IsEmpty);

        NpcCharacter mob = world.Npc(3);
        NpcBrain mobBrain = NpcBrain.Create(mob);
        Assert.IsTrue(ItemUseFunctions.TryExecute(AggressionEnhancerId, mob, enforcer, taunt, world.Inventory, world.Items),
            "the same item still taunts an ordinary monster");
        Assert.IsTrue(mobBrain.Hate.ThreatOf(enforcer.Identity) >= 2000f);
    }

    [TestMethod]
    public void NobodyMayAttackAnAlienNapalmButItsOwnFireStillBurnsPlayers()
    {
        using var world = new World(new StubItemBuilder().Add(HostileProc()));
        Player player = world.Player(1);
        NpcCharacter napalm = Napalm(world, 2);
        NpcBrain.Create(napalm);
        World.SameCell(player, napalm);

        Assert.IsFalse(CombatRules.CanAttack(player, napalm), "the server refuses what the client refuses");
        Assert.IsTrue(CombatRules.CanAttack(napalm, player), "the napalm itself is no NoCombat NPC");
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(napalm, player, ProcId, world.Items, world.Inventory, Start),
            "its burn (a hostile nano it casts) still lands");
        Assert.AreEqual(90, player.Stats.GetOrZero(CharacterStat.Health));
    }

    // #522 -----------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void ANanoDrainOverTimeDrainsOnEveryTickNotOnlyAtTheLand()
    {
        NanoSpell drain = DrainOverTime(ticks: 4, intervalCentiseconds: 1500);
        using var world = new World(new StubItemBuilder().Add(drain));
        Player trader = world.Player(1);
        NpcCharacter mob = world.Npc(2);
        trader.Stats.Set(CharacterStat.CurrentNano, 100);
        mob.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
        mob.Stats.Set(CharacterStat.CurrentNano, 1000);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(trader, mob, DrainId, world.Items, world.Inventory, Start));
        Assert.AreEqual(950, mob.Stats.GetOrZero(CharacterStat.CurrentNano), "the land drains once");
        Assert.AreEqual(150, trader.Stats.GetOrZero(CharacterStat.CurrentNano));

        NanoRuntime.Tick(mob, Start.AddSeconds(15));
        NanoRuntime.Tick(mob, Start.AddSeconds(30));
        NanoRuntime.Tick(mob, Start.AddSeconds(45));
        NanoRuntime.Tick(mob, Start.AddSeconds(60));

        Assert.AreEqual(800, mob.Stats.GetOrZero(CharacterStat.CurrentNano), "three more ticks, four drains in all");
        Assert.AreEqual(300, trader.Stats.GetOrZero(CharacterStat.CurrentNano), "the trader gets every tick's share");
    }

    [TestMethod]
    public void ADrainTickWithItsCasterGoneTakesAndGivesNothing()
    {
        NanoSpell drain = DrainOverTime(ticks: 4, intervalCentiseconds: 1500);
        using var world = new World(new StubItemBuilder().Add(drain));
        Player trader = world.Player(1);
        NpcCharacter mob = world.Npc(2);
        trader.Stats.Set(CharacterStat.CurrentNano, 100);
        mob.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
        mob.Stats.Set(CharacterStat.CurrentNano, 1000);
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(trader, mob, DrainId, world.Items, world.Inventory, Start));

        world.Forget(trader);
        NanoRuntime.Tick(mob, Start.AddSeconds(15));

        Assert.AreEqual(950, mob.Stats.GetOrZero(CharacterStat.CurrentNano), "no caster to give it to, so nothing is taken");
        Assert.AreEqual(150, trader.Stats.GetOrZero(CharacterStat.CurrentNano));
    }

    // Nanos ----------------------------------------------------------------------------------------------------------

    static List<CharacterActionMessage> Finishes(RecordingZoneSession session)
        => session.Sent.OfType<CharacterActionMessage>().Where(m => m.Action == CharacterActionType.FinishNanoCasting).ToList();

    /// <summary>An instant hostile proc, like a transfusion rifle's frost slivers: a 10 point hit, no buff.</summary>
    static NanoSpell HostileProc()
        => TestNanos.Create(ProcId, durationCentiseconds: 0, rechargeDelay: 500, can: CanFlags.ApplyOnHostile,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Hit,
                    Target = (int)ItemTarget.Target,
                    Arguments = [(int)CharacterStat.Health, -10, -10, 0],
                    Requirements = []
                }
            ]);

    /// <summary>Mongo Slam!'s child 100194 in shape: an instant hostile TauntNpc for 500.</summary>
    static NanoSpell Taunt()
        => TestNanos.Create(TauntId, durationCentiseconds: 0, can: CanFlags.ApplyOnHostile,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.TauntNpc,
                    Target = (int)ItemTarget.Target,
                    Arguments = [500],
                    Requirements = []
                }
            ]);

    static NanoSpell Calm(int breakOnSpellAttack, int breakOnDebuff)
        => NanoSpell.From(new ItemTemplate
        {
            Id = CalmId,
            Name = "Calm",
            Quality = 1,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = 6000,
                [CharacterStat.Level] = 10,
                [CharacterStat.ChanceOfBreakOnSpellAttack] = breakOnSpellAttack,
                [CharacterStat.ChanceOfBreakOnDebuff] = breakOnDebuff,
                [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnHostile)
            },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] = [new ItemSpell { FunctionType = (int)FunctionType.Pacify, Arguments = [], Requirements = [] }]
            }
        });

    /// <summary>A nano-drain debuff: 50 nano from the target every tick, the caster getting it all back.</summary>
    static NanoSpell DrainOverTime(int ticks, uint intervalCentiseconds)
        => TestNanos.Create(DrainId, durationCentiseconds: 6000, can: CanFlags.ApplyOnHostile,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.DrainHit,
                    Target = (int)ItemTarget.Target,
                    Arguments = [(int)CharacterStat.CurrentNano, -50, -50, 0, 100],
                    TickCount = ticks,
                    TickInterval = intervalCentiseconds,
                    Requirements = []
                }
            ]);

    /// <summary>A bare playfield with a dynel registry, locality, item and inventory stubs.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, RecordingZoneSession> _sessions = new();

        public Playfield Playfield { get; }

        public IItemBuilder Items { get; }

        public IInventoryRepository Inventory { get; } = new StubInventoryRepository();

        public World(StubItemBuilder items)
        {
            Items = items;
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(Items)
                .AddSingleton(Inventory)
                .BuildServiceProvider();
            Playfield = BarePlayfield.Create(4582, _services);
        }

        public Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = Playfield;
            player.Position = new Vector3(0, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxNCU, 60);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _sessions[id] = session;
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
            npc.Stats.Set(CharacterStat.Side, 3);
            _registry.Register(npc);
            return npc;
        }

        public RecordingZoneSession Session(Player player) => _sessions[player.Identity.Instance];

        /// <summary>Puts the characters in one cell, so each sees what the others announce, as neighbours do in play.</summary>
        public static void SameCell(params Character[] characters)
        {
            Cell cell = new CellGrid(null, visibilityNeighborLevel: 0).ResolveCell(default);
            foreach (Character character in characters)
            {
                character.Cell = cell;
                cell.Add(character);
            }
        }

        public void Forget(Character character) => _registry.Unregister(character.Identity);

        public void Dispose() => _services.Dispose();
    }
}
