namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// An NPC that is not in the fight (never aggroed, calmed or mezzed) kept healing the monster a player was fighting.
/// NPCs still buff each other and heal a hurt friend outside a fight; a friend in a fight gets their heals only while
/// they are in a fight too. Driven through the NPC's own nano caster and its brain's think, as the engine runs them.
/// </summary>
[TestClass]
public sealed class NpcHealOnlyInTheFightTests
{
    const int HealId = 33101;
    const int BuffId = 33102;
    const int CalmId = 33103;

    [TestMethod]
    public void AnUnaggroedNpcDoesNotHealTheFriendAPlayerIsFighting()
    {
        using var world = new World();
        Player player = world.Player(1);
        NpcCharacter healer = world.Npc(2, HealId);
        NpcCharacter fought = world.Npc(3);
        fought.Stats.Set(CharacterStat.Health, 10);
        fought.Brain!.Hate.Add(player.Identity, 100f);

        CastTick(healer);

        Assert.IsNull(healer.PendingCast, "a bystander does not keep the monster a player is fighting alive");
    }

    [TestMethod]
    public void ACalmedNpcDoesNotHealTheFriendAPlayerIsFighting()
    {
        using var world = new World();
        Player player = world.Player(1);
        NpcCharacter healer = world.Npc(2, HealId);
        NpcCharacter fought = world.Npc(3);
        fought.Stats.Set(CharacterStat.Health, 10);
        fought.Brain!.Hate.Add(player.Identity, 100f);
        healer.Brain!.Hate.Add(player.Identity, 100f);
        Assert.AreEqual(BuffApplyDecision.Apply,
            healer.TryApplyBuff(Calm(), player.Identity, DateTime.UtcNow, out _, out _));
        Assert.IsTrue(healer.IsPacified);
        ReadyToCast(healer);

        // The brain's think drops a calmed NPC's hate and then lets its nanos tick.
        healer.Brain.Tick(NpcAiRules.BrainThinkSeconds + 1);

        Assert.IsTrue(healer.Brain.Hate.IsEmpty, "a calm drops the healer out of the fight");
        Assert.IsNull(healer.PendingCast, "a calmed healer does not heal the monster a player is fighting");
    }

    [TestMethod]
    public void AnNpcInTheFightHealsItsHurtFriend()
    {
        using var world = new World();
        Player player = world.Player(1);
        NpcCharacter healer = world.Npc(2, HealId);
        NpcCharacter fought = world.Npc(3);
        fought.Stats.Set(CharacterStat.Health, 10);
        fought.Brain!.Hate.Add(player.Identity, 100f);
        healer.Brain!.Hate.Add(player.Identity, 100f);

        CastTick(healer);

        Assert.IsNotNull(healer.PendingCast, "a healer in the fight heals its friend");
        Assert.AreEqual(fought.Identity, healer.PendingCast!.Target);
    }

    [TestMethod]
    public void AnNpcOutOfAFightStillHealsAHurtFriendWhoIsNotFighting()
    {
        using var world = new World();
        world.Player(1);
        NpcCharacter healer = world.Npc(2, HealId);
        NpcCharacter friend = world.Npc(3);
        friend.Stats.Set(CharacterStat.Health, 10);

        CastTick(healer);

        Assert.IsNotNull(healer.PendingCast, "after a fight NPCs still patch each other up");
        Assert.AreEqual(friend.Identity, healer.PendingCast!.Target);
    }

    [TestMethod]
    public void AnUnaggroedNpcStillHealsItself()
    {
        using var world = new World();
        Player player = world.Player(1);
        NpcCharacter healer = world.Npc(2, HealId);
        healer.Stats.Set(CharacterStat.Health, 10);
        NpcCharacter fought = world.Npc(3);
        fought.Brain!.Hate.Add(player.Identity, 100f);

        CastTick(healer);

        Assert.IsNotNull(healer.PendingCast);
        Assert.AreEqual(healer.Identity, healer.PendingCast!.Target);
    }

    [TestMethod]
    public void AnUnaggroedNpcStillBuffsTheFriendAPlayerIsFighting()
    {
        using var world = new World();
        Player player = world.Player(1);
        NpcCharacter buffer = world.Npc(2, BuffId);
        NpcCharacter fought = world.Npc(3);
        fought.Brain!.Hate.Add(player.Identity, 100f);
        Assert.AreEqual(BuffApplyDecision.Apply,
            buffer.TryApplyBuff(world.Buff, buffer.Identity, DateTime.UtcNow, out _, out _));

        CastTick(buffer);

        Assert.IsNotNull(buffer.PendingCast, "buffs between NPCs are unchanged");
        Assert.AreEqual(fought.Identity, buffer.PendingCast!.Target);
    }

    /// <summary>One cast attempt of the NPC's own nano caster, past its idle wait.</summary>
    static void CastTick(NpcCharacter npc)
    {
        object caster = ReadyToCast(npc);
        caster.GetType().GetMethod("Tick")!.Invoke(caster, [DateTime.UtcNow]);
    }

    /// <summary>Clears the caster's randomised first wait so the next tick tries to cast.</summary>
    static object ReadyToCast(NpcCharacter npc)
    {
        object caster = typeof(NpcBrain).GetField("_nanos", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(npc.Brain)!;
        caster.GetType().GetField("_nextAttemptUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(caster, DateTime.MinValue);
        return caster;
    }

    /// <summary>An instant friendly heal with a two second cast, so the cast is still pending when looked at.</summary>
    static NanoSpell Heal()
        => TestNanos.Create(HealId, durationCentiseconds: 0, attackDelay: 200, can: CanFlags.ApplyOnFriendly,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Hit,
                    Target = (int)ItemTarget.Target,
                    Arguments = [(int)CharacterStat.Health, 50, 50, 0],
                    Requirements = []
                }
            ]);

    static NanoSpell Buff()
        => TestNanos.Create(BuffId, durationCentiseconds: 60000, attackDelay: 200, can: CanFlags.ApplyOnFriendly,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Modify,
                    Target = (int)ItemTarget.Target,
                    Arguments = [(int)CharacterStat.MaxNanoEnergy, 10],
                    Requirements = []
                }
            ]);

    static NanoSpell Calm()
        => NanoSpell.From(new ItemTemplate
        {
            Id = CalmId,
            Name = "Calm",
            Quality = 1,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = 6000,
                [CharacterStat.Level] = 10,
                [CharacterStat.ChanceOfBreakOnSpellAttack] = 0,
                [CharacterStat.ChanceOfBreakOnDebuff] = 0,
                [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnHostile)
            },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] = [new ItemSpell { FunctionType = (int)FunctionType.Pacify, Arguments = [], Requirements = [] }]
            }
        });

    /// <summary>A bare playfield with a dynel registry, locality and an item builder that knows the heal and buff.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality = new(4582, null);

        public NanoSpell Buff { get; } = NpcHealOnlyInTheFightTests.Buff();

        public Playfield Playfield { get; }

        public World()
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(_locality)
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(new StubItemBuilder().Add(Heal()).Add(Buff))
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .BuildServiceProvider();
            Playfield = BarePlayfield.Create(4582, _services);
        }

        public Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = Playfield;
            player.Position = new Vector3(0, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.Side, 1);
            _registry.Register(player);
            _locality.RegisterDynel(player);
            return player;
        }

        public NpcCharacter Npc(int id, int nanoId = 0)
        {
            var at = new Vector3(id, 0, 0);
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder())
            {
                Playfield = Playfield,
                Attackable = true,
                Position = at
            };
            npc.Stats.Set(CharacterStat.Level, 60);
            npc.Stats.Set(CharacterStat.MaxHealth, 100);
            npc.Stats.Set(CharacterStat.Health, 100);
            npc.Stats.Set(CharacterStat.MaxNCU, 60);
            npc.Stats.Set(CharacterStat.Side, 3);
            if (nanoId != 0)
                Assert.IsTrue(npc.TryAddUploadedNano(nanoId));
            _registry.Register(npc);
            _locality.RegisterDynel(npc);
            NpcBrain.Create(npc, at);
            return npc;
        }

        public void Dispose() => _services.Dispose();
    }
}
