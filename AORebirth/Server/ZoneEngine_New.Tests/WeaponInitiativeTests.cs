namespace ZoneEngine_New.Tests
{
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Initiative and the auto-attack clock (Reimagine's live timings): 1 s off the attack per 600 init and off the
    /// recharge per 300, up to 1200; above 1200 a third as much (1800 and 900). Negative initiative is not floored at 0:
    /// a debuffed wielder swings slower.
    /// </summary>
    [TestClass]
    public sealed class WeaponInitiativeTests
    {
        [TestMethod]
        public void ADebuffedMobBelowZeroInitSwingsSlowerNotAsIfAtZero()
        {
            // A level 1 Leet with two 1.75 s / 1.75 s weapons at slider 0 under Uncontrollable Body Tremors (-1442 init):
            // live swings at 4.91 s (attack) and 12.21 s (attack + recharge).
            var leet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 5001 }, new StubItemBuilder());
            leet.Stats.Set(CharacterStat.Level, 1);
            leet.Stats.Set(CharacterStat.AggDef, 0, StatDetail.Base, dirty: true);
            CharacterWeapon weapon = Arm(leet, 1.75);

            SetFullInit(leet, weapon, -1442);

            Assert.AreEqual(4.90, weapon.AttackSpeed, 0.01, "attack lengthened by 1442/600");
            Assert.AreEqual(12.21, weapon.AttackSpeed + weapon.RechargeSpeed, 0.01, "recharge lengthened by 1442/300");
        }

        [TestMethod]
        public void InitAboveTwelveHundredCountsAThirdAsMuch()
        {
            Player player = TestWorld.CreatePlayer(5002);
            player.Stats.Set(CharacterStat.AggDef, 75, StatDetail.Base, dirty: true);
            CharacterWeapon weapon = Arm(player, 8.0);

            SetFullInit(player, weapon, 1200);
            Assert.AreEqual(8.0 - 2.0, weapon.AttackSpeed, 1e-9, "1200 init: 2 s off the attack");
            Assert.AreEqual(8.0 - 4.0, weapon.RechargeSpeed, 1e-9, "1200 init: 4 s off the recharge");

            // LoTV at 1663: 463 above the cap is 463/1800 off the attack and 463/900 off the recharge, not 463/600 and 463/300.
            SetFullInit(player, weapon, 1663);
            Assert.AreEqual(8.0 - 2.0 - 463 / 1800.0, weapon.AttackSpeed, 1e-9);
            Assert.AreEqual(8.0 - 4.0 - 463 / 900.0, weapon.RechargeSpeed, 1e-9);

            // Below the cap the single rate is unchanged.
            SetFullInit(player, weapon, 600);
            Assert.AreEqual(8.0 - 1.0, weapon.AttackSpeed, 1e-9);
            Assert.AreEqual(8.0 - 2.0, weapon.RechargeSpeed, 1e-9);
        }

        [TestMethod]
        public void HugeInitStillStopsAtTheOneSecondFloor()
        {
            Player player = TestWorld.CreatePlayer(5003);
            player.Stats.Set(CharacterStat.AggDef, 100, StatDetail.Base, dirty: true);
            CharacterWeapon weapon = Arm(player, 2.0);

            SetFullInit(player, weapon, 9000);

            Assert.AreEqual(1.0, weapon.AttackSpeed, 1e-9);
            Assert.AreEqual(1.0, weapon.RechargeSpeed, 1e-9);
        }

        static CharacterWeapon Arm(Character wielder, double baseSeconds)
        {
            var weapon = new CharacterWeapon();
            weapon.ConfigureBaseSpeeds(baseSeconds, baseSeconds);
            wielder.SetWeapon(WeaponSlot.MainHand, weapon);
            return weapon;
        }

        /// <summary>Sets the base so the weapon's full initiative skill (base plus attribute trickle) is <paramref name="full"/>.</summary>
        static void SetFullInit(Character wielder, CharacterWeapon weapon, int full)
        {
            CharacterStat skill = weapon.InitiativeSkill();
            int trickle = wielder.Stats.GetOrZero(skill) - wielder.Stats.GetOrZero(skill, StatDetail.Base);
            wielder.Stats.Set(skill, full - trickle, StatDetail.Base, dirty: true);
            Assert.AreEqual(full, wielder.Stats.GetOrZero(skill), "full initiative");
        }
    }
}
