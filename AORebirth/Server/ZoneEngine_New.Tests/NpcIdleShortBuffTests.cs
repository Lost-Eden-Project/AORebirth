namespace ZoneEngine_New.Tests;

using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #150 (bug #661): mission Enforcers recast Challenger (a 51 s buff) about once a minute while they stood
/// idle, so they were out of nano by the time a player reached them, and the cast text showed through the doors. Out of a
/// fight an NPC now casts only buffs lasting at least npcNanos idleBuffMinDurationSeconds (Gameplay.json ships 300); a
/// short one waits for the fight. Driven through the NPC's own nano caster, as its brain ticks it.
/// </summary>
[TestClass]
public sealed class NpcIdleShortBuffTests
{
    const int ChallengerId = 49746;
    const int LongBuffId = 33202;
    const int WrapperId = 33203;

    [TestMethod]
    public void AnIdleNpcDoesNotCastAShortBuff()
    {
        using var world = new World(idleBuffMinSeconds: 300);
        world.Player(1);
        NpcCharacter enforcer = world.Npc(2, ChallengerId);
        world.Npc(3);

        CastTick(enforcer);

        Assert.IsNull(enforcer.PendingCast, "a 51 s buff waits for a fight");
        Assert.IsFalse(enforcer.TryGetBuff(ChallengerId, out _));
    }

    [TestMethod]
    public void AnIdleNpcStillCastsALastingBuff()
    {
        using var world = new World(idleBuffMinSeconds: 300);
        world.Player(1);
        NpcCharacter buffer = world.Npc(2, LongBuffId);

        CastTick(buffer);

        Assert.IsNotNull(buffer.PendingCast, "a 10 minute buff is still cast idle");
        Assert.AreEqual(buffer.Identity, buffer.PendingCast!.Target);
    }

    [TestMethod]
    public void AShortBuffCastThroughAWrapperCountsAtItsChildsDuration()
    {
        using var world = new World(idleBuffMinSeconds: 300);
        world.Player(1);
        NpcCharacter enforcer = world.Npc(2, WrapperId);

        CastTick(enforcer);

        Assert.IsNull(enforcer.PendingCast, "the wrapper lands a 51 s buff, so it waits for a fight too");
    }

    [TestMethod]
    public void InAFightTheShortBuffIsCastWhenBuffsInCombatAreAllowed()
    {
        using var world = new World(idleBuffMinSeconds: 300, buffInCombat: true);
        Player player = world.Player(1);
        NpcCharacter enforcer = world.Npc(2, ChallengerId);
        enforcer.Brain!.Hate.Add(player.Identity, 100f);

        CastTick(enforcer);

        Assert.IsNotNull(enforcer.PendingCast, "in the fight the short buff is cast as buffInCombat allows");
        Assert.AreEqual(enforcer.Identity, enforcer.PendingCast!.Target);
    }

    [TestMethod]
    public void ASettingOfZeroCastsEveryBuffIdleAsBefore()
    {
        using var world = new World(idleBuffMinSeconds: 0);
        world.Player(1);
        NpcCharacter enforcer = world.Npc(2, ChallengerId);

        CastTick(enforcer);

        Assert.IsNotNull(enforcer.PendingCast);
    }

    [TestMethod]
    public void TheShippedConfigHoldsShortBuffsForTheFight()
    {
        GameplayNpcNanos shipped = GameplaySettings.Load(ShippedGameplayConfig()).NpcNanos;

        Assert.AreEqual(300d, shipped.IdleBuffMinDurationSeconds);
    }

    static string ShippedGameplayConfig([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Config", "Gameplay.json"));

    /// <summary>One cast attempt of the NPC's own nano caster, past its idle wait.</summary>
    static void CastTick(NpcCharacter npc)
    {
        object caster = typeof(NpcBrain).GetField("_nanos", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(npc.Brain)!;
        caster.GetType().GetField("_nextAttemptUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(caster, DateTime.MinValue);
        caster.GetType().GetMethod("Tick")!.Invoke(caster, [DateTime.UtcNow]);
    }

    static NanoSpell Buff(int id, int durationCentiseconds)
        => TestNanos.Create(id, durationCentiseconds: durationCentiseconds, attackDelay: 200,
            can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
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

    /// <summary>A nano of no duration of its own whose CastNano lands Challenger.</summary>
    static NanoSpell Wrapper()
        => TestNanos.Create(WrapperId, durationCentiseconds: 0, attackDelay: 200,
            can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
            modifiers: [new ItemSpell { FunctionType = (int)FunctionType.CastNano, Arguments = [ChallengerId], Requirements = [] }]);

    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality = new(4582, null);

        public Playfield Playfield { get; }

        public World(double idleBuffMinSeconds, bool buffInCombat = false)
        {
            var settings = new GameplaySettings
            {
                StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 },
                NpcNanos = new GameplayNpcNanos { IdleBuffMinDurationSeconds = idleBuffMinSeconds, BuffInCombat = buffInCombat }
            };
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(_locality)
                .AddSingleton(settings)
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(new StubItemBuilder()
                    // Challenger to Titan: TimeExist 5100 cs.
                    .Add(Buff(ChallengerId, 5100))
                    .Add(Buff(LongBuffId, 60000))
                    .Add(Wrapper()))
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
