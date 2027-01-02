namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// Team request 197: a Cranky Golem Eye (245320, Body Development -100) did not cost a low level character the Life it costs
/// on retail. Body Development below zero takes Life away like any other value; a living character always keeps 1, and the
/// gear neither kills nor heals whoever puts it on and takes it off.
/// </summary>
[TestClass]
public sealed class LowMaxHealthTests
{
    const int EyeBodyDevelopment = -100;

    [TestMethod]
    public void BodyDevelopmentBelowZeroTakesLifeAwayDownToOne()
    {
        // Opifex Nano-Technician, title level 3, level 53 (the request's character): 15 + 53 * (8 - 1) + 3 * BD.
        int none = Compute(53, 0);
        int perPoint = Compute(53, 1) - none;
        Assert.IsTrue(perPoint > 0);
        Assert.AreEqual(none + (6 * perPoint), Compute(53, 6), "above zero nothing changed");
        Assert.AreEqual(none - (20 * perPoint), Compute(53, -20));
        Assert.AreEqual(1, Compute(53, -1000));
        Assert.AreEqual(1, Compute(1, int.MinValue));
        Assert.AreEqual(int.MaxValue, Compute(220, int.MaxValue));

        static int Compute(int level, int bodyDevelopment)
            => MaxHealthCalculator.Compute((int)Breed.Opifex, (int)Profession.NanoTechnician, 3, level, bodyDevelopment);
    }

    [TestMethod]
    public void TheEyeTakesTheLifeItsSkillIsWorthAndGivesItBack()
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 6);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        int expected = MaxHealthCalculator.Compute((int)Breed.Opifex, (int)Profession.NanoTechnician, 3, 53, 6 + EyeBodyDevelopment);
        Assert.IsTrue(expected < full);

        Wear(player, CharacterStat.BodyDevelopment, EyeBodyDevelopment);
        Assert.AreEqual(expected, player.Stats.GetOrZero(CharacterStat.MaxHealth));
        Assert.AreEqual(expected, player.Stats.GetOrZero(CharacterStat.Health), "full stays full");

        TakeOff(player);
        Assert.AreEqual(full, player.Stats.GetOrZero(CharacterStat.MaxHealth));
        Assert.AreEqual(full, player.Stats.GetOrZero(CharacterStat.Health));
    }

    /// <summary>Enough of it leaves 1 life, also together with gear that takes Max Health itself, however often stats are rebuilt.</summary>
    [DataTestMethod]
    [DataRow(CharacterStat.BodyDevelopment, -5000)]
    [DataRow(CharacterStat.MaxHealth, -5000)]
    public void GearNeverTakesTheLastPointOfLife(CharacterStat stat, int value)
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 6);

        Wear(player, stat, value);
        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual(1, player.Stats.GetOrZero(CharacterStat.MaxHealth));
            Assert.AreEqual(1, player.Stats.GetOrZero(CharacterStat.Health));
            Assert.IsFalse(player.IsDead);
            player.RebaseStats();
        }
    }

    /// <summary>At 1 life the character is at full health by its own count; taking the gear off gives back what was left before.</summary>
    [TestMethod]
    public void PuttingItOnAndOffDoesNotHeal()
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 0);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        player.Stats.Set(CharacterStat.Health, full / 4, StatDetail.Base, dirty: true);

        for (int i = 0; i < 3; i++)
        {
            Wear(player, CharacterStat.BodyDevelopment, -5000);
            Assert.AreEqual(1, player.Stats.GetOrZero(CharacterStat.Health));
            TakeOff(player);
            Assert.AreEqual(full, player.Stats.GetOrZero(CharacterStat.MaxHealth));
            Assert.AreEqual(full / 4, player.Stats.GetOrZero(CharacterStat.Health));
        }
    }

    /// <summary>The same with a relog in between, which only keeps the percent that was left.</summary>
    [DataTestMethod]
    [DataRow(25)]
    [DataRow(1)]
    [DataRow(100)]
    public void ARelogWhileItIsOnDoesNotHealEither(int percent)
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 6);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        player.Stats.Set(CharacterStat.Health, percent == 100 ? full : (full * percent / 100) + 1, StatDetail.Base, dirty: true);
        Wear(player, CharacterStat.BodyDevelopment, -5000);
        int stored = player.Stats.GetOrZero(CharacterStat.PercentRemainingHealth);
        Assert.AreEqual(percent, stored, "the percent kept is what was left without the gear");

        Player back = NanoTechnician(level: 53, bodyDevelopment: 6, percent: stored, worn: -5000);
        Assert.AreEqual(1, back.Stats.GetOrZero(CharacterStat.Health));
        back.RebaseStats();
        TakeOff(back);

        Assert.AreEqual(full, back.Stats.GetOrZero(CharacterStat.MaxHealth));
        int left = back.Stats.GetOrZero(CharacterStat.Health);
        Assert.IsTrue(left <= full * percent / 100 && left >= 1, $"{left} of {full} at {percent} %");
    }

    /// <summary>
    /// What the smaller max holds back comes back in points, and what is healed meanwhile stays points: with the whole scaled
    /// by the max, 3 points healed at a max of 4 were a full heal once the gear was off.
    /// </summary>
    [DataTestMethod]
    [DataRow(-26, false)]
    [DataRow(-66, false)]
    [DataRow(-96, false)]
    [DataRow(-104, false)]
    [DataRow(-5000, false)]
    [DataRow(-26, true)]
    [DataRow(-66, true)]
    [DataRow(-104, true)]
    [DataRow(-5000, true)]
    public void HealingWhileItIsOnCountsInPoints(int worn, bool relog)
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 0);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        int hurt = full / 10;
        player.Stats.Set(CharacterStat.Health, hurt, StatDetail.Base, dirty: true);

        Wear(player, CharacterStat.BodyDevelopment, worn);
        int max = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        int before = player.Stats.GetOrZero(CharacterStat.Health);
        Assert.AreEqual(Math.Max(1, hurt * max / full), before, "the same share of the smaller max");
        player.Stats.Set(CharacterStat.Health, max, StatDetail.Base, dirty: true);
        int healed = max - before;

        if (relog)
            player = NanoTechnician(level: 53, bodyDevelopment: 0, percent: player.Stats.GetOrZero(CharacterStat.PercentRemainingHealth), worn: worn);
        player.RebaseStats();
        TakeOff(player);

        Assert.AreEqual(full, player.Stats.GetOrZero(CharacterStat.MaxHealth));
        int left = player.Stats.GetOrZero(CharacterStat.Health);
        if (relog)
            Assert.IsTrue(left <= hurt + healed && left >= hurt + healed - (full / 100) - 1, $"{left} after {hurt} + {healed}, a whole percent is stored");
        else
            Assert.AreEqual(hurt + healed, left);
    }

    /// <summary>Damage taken while it is on is not given back, and dying with it on is dying.</summary>
    [TestMethod]
    public void DamageWhileItIsOnStaysTaken()
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 0);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        Wear(player, CharacterStat.BodyDevelopment, -66);
        int max = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        player.Stats.Set(CharacterStat.Health, max - 50, StatDetail.Base, dirty: true);

        TakeOff(player);
        Assert.AreEqual(full - 50, player.Stats.GetOrZero(CharacterStat.Health));
    }

    /// <summary>
    /// What is held back is not a reserve for the fight: damage taken with the gear on stays taken through every rebuild of
    /// the stats and a max health buff coming and going, and a relog does not fill it up either.
    /// </summary>
    [TestMethod]
    public void WhatIsHeldBackDoesNotFillUpDamage()
    {
        Player player = NanoTechnician(level: 53, bodyDevelopment: 0);
        int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        Wear(player, CharacterStat.BodyDevelopment, -66);
        int max = player.Stats.GetOrZero(CharacterStat.MaxHealth);
        int hurt = max / 4;
        player.Stats.Set(CharacterStat.Health, hurt, StatDetail.Base, dirty: true);

        for (int i = 0; i < 5; i++)
        {
            player.RebaseStats();
            Assert.AreEqual(hurt, player.Stats.GetOrZero(CharacterStat.Health));
        }

        Item charm = TestWorld.CreateItem(lowId: 245321, highId: 245321, instanceId: 245321);
        charm.Definition.SpellList[EventType.OnWear] =
            [new ItemSpell { FunctionType = (int)FunctionType.Modify, Target = (int)ItemTarget.Wearer, Arguments = [(int)CharacterStat.MaxHealth, 500] }];
        for (int i = 0; i < 5; i++)
        {
            Assert.IsTrue(player.Inventory.Armor.Add(player.Inventory.Armor.Offset + 1, charm));
            player.RebaseStats();
            Assert.IsTrue(player.Stats.GetOrZero(CharacterStat.Health) <= hurt * (max + 500) / max, "no more than its share");
            Assert.IsNotNull(player.Inventory.Armor.Remove(player.Inventory.Armor.Offset + 1));
            player.RebaseStats();
            int health = player.Stats.GetOrZero(CharacterStat.Health);
            Assert.IsTrue(health <= hurt && health >= hurt - (2 * (i + 1)), $"{health} of {hurt}, rounded down");
        }

        TakeOff(player);
        Assert.IsTrue(player.Stats.GetOrZero(CharacterStat.Health) <= full - max + hurt, "the damage is still there with the gear off");

        int percent = player.Stats.GetOrZero(CharacterStat.PercentRemainingHealth);
        Player back = NanoTechnician(level: 53, bodyDevelopment: 0, percent: percent, worn: -66);
        Assert.AreEqual(max * percent / 100, back.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsTrue(percent < 100);

        // Full is still full in it, through a buff and a relog.
        Player whole = NanoTechnician(level: 53, bodyDevelopment: 0, percent: 100, worn: -66);
        Assert.AreEqual(max, whole.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsTrue(whole.Inventory.Armor.Add(whole.Inventory.Armor.Offset + 1, charm));
        whole.RebaseStats();
        Assert.AreEqual(max + 500, whole.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsNotNull(whole.Inventory.Armor.Remove(whole.Inventory.Armor.Offset + 1));
        whole.RebaseStats();
        Assert.AreEqual(max, whole.Stats.GetOrZero(CharacterStat.Health));
        TakeOff(whole);
        Assert.AreEqual(full, whole.Stats.GetOrZero(CharacterStat.Health));
    }

    /// <summary>
    /// A max health buff on top, put on and taken off in every order around the gear, with healing to full at the smallest
    /// max: never more than what was there, as a share of the whole, and the points healed.
    /// </summary>
    [TestMethod]
    public void NoOrderOfGearAndABuffHealsMoreThanWasHealed()
    {
        for (int seed = 1; seed <= 300; seed++)
        {
            var random = new Random(seed);
            Player player = NanoTechnician(level: 53, bodyDevelopment: 0);
            int full = player.Stats.GetOrZero(CharacterStat.MaxHealth);
            player.Stats.Set(CharacterStat.Health, full / 10, StatDetail.Base, dirty: true);
            double budget = full / 10;
            int gear = 0, buff = 0;
            for (int step = 0; step < 40; step++)
            {
                int had = player.Stats.GetOrZero(CharacterStat.Health);
                bool moved = true;
                switch (random.Next(4))
                {
                    case 0:
                        if (gear != 0)
                            Assert.IsNotNull(player.Inventory.Armor.Remove(player.Inventory.Armor.Offset));
                        gear = gear != 0 ? 0 : random.Next(1, 120);
                        if (gear != 0)
                            Put(player, 0, CharacterStat.BodyDevelopment, -gear);
                        break;
                    case 1:
                        if (buff != 0)
                            Assert.IsNotNull(player.Inventory.Armor.Remove(player.Inventory.Armor.Offset + 1));
                        int was = full + buff;
                        buff = buff != 0 ? 0 : random.Next(1, 600);
                        if (buff != 0)
                            Put(player, 1, CharacterStat.MaxHealth, buff);
                        budget = budget * (full + buff) / was;
                        break;
                    case 2:
                        int hit = Math.Min(had - 1, random.Next(0, 20));
                        player.Stats.Set(CharacterStat.Health, had - hit, StatDetail.Base, dirty: true);
                        budget -= hit;
                        had -= hit;
                        moved = false;
                        break;
                    default:
                        int missing = player.Stats.GetOrZero(CharacterStat.MaxHealth) - player.Stats.GetOrZero(CharacterStat.Health);
                        int heal = Math.Min(missing, random.Next(0, 4));
                        player.Stats.Set(CharacterStat.Health, player.Stats.GetOrZero(CharacterStat.Health) + heal, StatDetail.Base, dirty: true);
                        budget += heal;
                        had += heal;
                        moved = false;
                        break;
                }
                player.RebaseStats();
                int health = player.Stats.GetOrZero(CharacterStat.Health);
                Assert.IsTrue(moved || health == had, $"seed {seed} step {step}: a rebuild moved {had} to {health}");
                budget = Math.Max(1, budget); // A shrinking max never takes the last point.
                Assert.IsTrue(health >= 1 && health <= budget + 0.001 && health <= player.Stats.GetOrZero(CharacterStat.MaxHealth),
                    $"seed {seed} step {step}: {health}, at most {budget}");
            }
        }

        static void Put(Player player, int slot, CharacterStat stat, int value)
        {
            Item gear = TestWorld.CreateItem(lowId: 245320 + slot, highId: 245320 + slot, instanceId: 245320 + slot);
            gear.Definition.SpellList[EventType.OnWear] =
                [new ItemSpell { FunctionType = (int)FunctionType.Modify, Target = (int)ItemTarget.Wearer, Arguments = [(int)stat, value] }];
            Assert.IsTrue(player.Inventory.Armor.Add(player.Inventory.Armor.Offset + slot, gear));
        }
    }

    static Player NanoTechnician(int level, int bodyDevelopment, int percent = 100, int worn = 0)
    {
        Player player = TestWorld.CreatePlayer(53);
        player.Stats.Set(CharacterStat.Breed, (int)Breed.Opifex);
        player.Stats.Set(CharacterStat.Profession, (int)Profession.NanoTechnician);
        player.Stats.Set(CharacterStat.TitleLevel, 3);
        player.Stats.Set(CharacterStat.Level, level);
        player.Stats.Set(CharacterStat.BodyDevelopment, bodyDevelopment);
        player.Stats.Set(CharacterStat.PercentRemainingHealth, percent);
        if (worn != 0)
            Wear(player, CharacterStat.BodyDevelopment, worn);
        else
            player.RebaseStats();
        return player;
    }

    static void Wear(Player player, CharacterStat stat, int value)
    {
        Item gear = TestWorld.CreateItem(lowId: 245320, highId: 245320, instanceId: 245320);
        gear.Definition.SpellList[EventType.OnWear] =
            [new ItemSpell { FunctionType = (int)FunctionType.Modify, Target = (int)ItemTarget.Wearer, Arguments = [(int)stat, value] }];
        Assert.IsTrue(player.Inventory.Armor.Add(player.Inventory.Armor.Offset, gear));
        player.RebaseStats();
    }

    static void TakeOff(Player player)
    {
        Assert.IsNotNull(player.Inventory.Armor.Remove(player.Inventory.Armor.Offset));
        player.RebaseStats();
    }
}
