namespace ZoneEngine_New.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// Rubi-ka.org bug #746: aliens whose weapons have no damage hit for 1 on every swing. A hit for 0 or less is no hit.
/// </summary>
[TestClass]
public sealed class NoDamageHitTests
{
    const int Swings = 300;

    [TestMethod]
    public void AMonsterWeaponWithoutDamageNeverHitsAndShowsNothing()
    {
        using var world = new DamageToPetTests.World();
        world.Owner.Stats.Set(CharacterStat.Health, 5000);

        Swing(world, Weapon(0, 0));

        Assert.AreEqual(5000, world.Owner.Stats.Get(CharacterStat.Health));
        Assert.AreEqual(0, world.Sent<AttackInfoMessage>().Count(), "no hit is shown");
        Assert.AreEqual(0, world.Sent<MissedAttackInfoMessage>().Count(), "no miss either");
    }

    [TestMethod]
    public void ItsOnHitNanoStillLands()
    {
        using var world = new DamageToPetTests.World();
        int before = world.Owner.Stats.Get(CharacterStat.Health);
        Item weapon = Weapon(0, 0);
        weapon.Definition.SpellList[EventType.OnHit] = [Proc()];

        // 20% to hit at the least: swing until the nano has landed once.
        for (int i = 0; i < 2000 && world.Owner.Stats.Get(CharacterStat.Health) == before; i++)
            Swing(world, weapon, 1);

        Assert.AreEqual(1126, before - world.Owner.Stats.Get(CharacterStat.Health), "the nano alone, no 1 damage beside it");
        Assert.AreEqual(0, world.Sent<AttackInfoMessage>().Count());
    }

    [TestMethod]
    public void AMonsterWeaponWithDamageStillHits()
    {
        using var world = new DamageToPetTests.World();
        Assert.AreEqual(100, world.Swing(100));
        Assert.AreEqual(1, world.Swing(1), "1 damage of its own is a hit");
        Assert.AreEqual(2, world.Sent<AttackInfoMessage>().Count());
    }

    [TestMethod]
    public void NegativeAddDamageTakesAHitDownToNoHit()
    {
        Player player = TestWorld.CreatePlayer(1), target = TestWorld.CreatePlayer(2);
        Item weapon = Weapon(10, 10);

        player.Stats.Set(CharacterStat.MeleeDamageModifier, -9);
        DamageCalculator.DamageResult one = Roll(player, target, weapon);
        Assert.IsTrue(one.IsHit);
        Assert.AreEqual(1, one.Damage);

        foreach (int taken in new[] { -10, -500 })
        {
            player.Stats.Set(CharacterStat.MeleeDamageModifier, taken);
            DamageCalculator.DamageResult none = Roll(player, target, weapon);
            Assert.IsFalse(none.IsHit, taken.ToString());
            Assert.AreEqual(0, none.Damage);
        }
    }

    [TestMethod]
    public void APlayersWeaponWithoutDamageMissesOutright()
    {
        // No silent swing for a player: its procs would reach someone who was never shown an attack.
        DamageCalculator.DamageResult result = Roll(TestWorld.CreatePlayer(1), TestWorld.CreatePlayer(2), Weapon(0, 0));
        Assert.IsFalse(result.IsHit);
        Assert.IsFalse(result.NoDamage);
    }

    static DamageCalculator.DamageResult Roll(Character attacker, Character target, Item weapon)
        => DamageCalculator.CalculateFromWeapon(attacker, target, weapon, alwaysHits: true);

    static void Swing(DamageToPetTests.World world, Item item, int times = Swings)
    {
        var weapon = new CharacterWeapon { WireSlot = 0, Item = item };
        MethodInfo swing = typeof(Character).GetMethod("ProcessWeaponSwing", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < times; i++)
            swing.Invoke(world.Mob, [weapon]);
    }

    static ItemSpell Proc() => new()
    {
        FunctionType = (int)FunctionType.CastChance,
        Target = (int)ItemTarget.Target,
        TickCount = 1,
        Arguments = new List<object> { DamageToPetTests.NukeId, 100 },
        Requirements = new List<ItemRequirement>()
    };

    static Item Weapon(int min, int max) => new()
    {
        LowId = 900002,
        Definition = new ItemTemplate
        {
            Id = 900002,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.MinDamage] = min,
                [CharacterStat.MaxDamage] = max,
                [CharacterStat.DamageType] = (int)CharacterStat.MeleeAC
            }
        }
    };
}
