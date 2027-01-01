namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;

/// <summary>
/// Rubi-ka.org bug #935: Blackfist did nothing to a Shadowbreed's hits. Its +400 is on the attack rating itself (AMS 22),
/// which nothing read. Every swing here hits and never crits, and the weapon's min equals its
/// max, so each damage is exact: 100 x (1 + AR / 400).
/// </summary>
[TestClass]
public sealed class AttackRatingBonusTests
{
    const int Blackfist = 215323;

    [TestMethod]
    public void AnAttackRatingBonusCountsOnceInASwing()
    {
        Player player = Fighter(1), target = Target();
        Assert.AreEqual(350, Hit(player, target, Weapon(CharacterStat.MartialArts)));

        player.Stats.Set(CharacterStat.AMS, 400);
        Assert.AreEqual(450, Hit(player, target, Weapon(CharacterStat.MartialArts)), "1400 attack rating");

        player.Stats.Set(CharacterStat.AMS, -400);
        Assert.AreEqual(250, Hit(player, target, Weapon(CharacterStat.MartialArts)), "600 attack rating");
    }

    [TestMethod]
    public void WhatChecksTheAttackRatingGetsTheBonusOnce()
    {
        Player player = Fighter(1), target = Target();
        Assert.AreEqual(0, DamageCalculator.ResolveAttackRating(player));
        Assert.AreEqual(100, Hit(player, target, Weapon(CharacterStat.AMS)));

        player.Stats.Set(CharacterStat.AMS, 400);
        Assert.AreEqual(400, DamageCalculator.ResolveAttackRating(player), "no weapon in hand: the bonus alone");
        Assert.AreEqual(200, Hit(player, target, Weapon(CharacterStat.AMS)), "400 attack rating, not 800");
    }

    [TestMethod]
    public void ANanoSkillContestTakesNoAttackRatingBonus()
    {
        Player player = Fighter(1), target = Target();
        player.Stats.Set(CharacterStat.AMS, 400);
        ItemTemplate nano = Weapon(CharacterStat.MartialArts).Definition;

        DamageCalculator.ResolveNanoLand(player, target, nano, out int attackRating, out _, out _);

        Assert.AreEqual(1000, attackRating);
    }

    [TestMethod]
    public void BlackfistRaisesTheHitsAndItsEndTakesThatBack()
    {
        ItemTemplateCatalog catalog = Catalog();
        Player player = Fighter(1), target = Target();
        NanoSpell nano = Nano(catalog, Blackfist);

        player.TryApplyBuff(nano, player.Identity, DateTime.UtcNow, out _, out _);
        Assert.AreEqual(450, Hit(player, target, Weapon(CharacterStat.MartialArts)));

        Assert.IsTrue(NanoRuntime.StripBuff(player, Blackfist));
        Assert.AreEqual(350, Hit(player, target, Weapon(CharacterStat.MartialArts)), "nothing stays behind");
    }

    static ItemTemplateCatalog Catalog()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, GameDataPaths.ItemsFileName)))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");
        return new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
    }

    static NanoSpell Nano(ItemTemplateCatalog catalog, int id)
    {
        Assert.IsTrue(catalog.TryGet(id, out ItemTemplate template));
        return NanoSpell.From(template);
    }

    static Player Fighter(int id)
    {
        Player player = TestWorld.CreatePlayer(id, "Fighter" + id);
        player.Stats.Set(CharacterStat.Level, 200);
        player.Stats.Set(CharacterStat.MaxHealth, 20000);
        player.Stats.Set(CharacterStat.Health, 20000);
        player.Stats.Set(CharacterStat.MaxNCU, 500);
        player.Stats.Set(CharacterStat.MartialArts, 1000);
        return player;
    }

    static Player Target() => Fighter(2);

    static int Hit(Character attacker, Character target, Item weapon)
    {
        DamageCalculator.DamageResult result = DamageCalculator.CalculateFromWeapon(attacker, target, weapon, alwaysHits: true, canCrit: false);
        Assert.IsTrue(result.IsHit);
        return result.Damage;
    }

    static Item Weapon(CharacterStat attackSkill) => new()
    {
        LowId = 900001,
        Definition = new ItemTemplate
        {
            Id = 900001,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.MinDamage] = 100, [CharacterStat.MaxDamage] = 100 },
            Attack = { [attackSkill] = 100 }
        }
    };
}
