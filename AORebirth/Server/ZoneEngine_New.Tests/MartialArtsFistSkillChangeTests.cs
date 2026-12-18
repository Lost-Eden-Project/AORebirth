namespace ZoneEngine_New.Tests
{
    using System;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// The MA fist follows the Martial Arts skill as it moves. Before the fix it was picked only on a full rebase
    /// (login, zoning, a gear change), so Moonmist's +level Martial Arts never reached fist damage, and a fist picked
    /// while buffed kept hitting at the buffed QL after the buff ran out.
    /// </summary>
    [TestClass]
    public sealed class MartialArtsFistSkillChangeTests
    {
        static readonly Identity Self = new() { Type = IdentityType.SimpleChar, Instance = 42 };

        /// <summary>Moonmist's nano 248725: ScalingModify Martial Arts 200 at level 200, 40 seconds.</summary>
        static NanoSpell Moonmist() => TestNanos.Create(
            248725,
            durationCentiseconds: 4000,
            modifiers:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.ScalingModify,
                    Arguments = [(int)CharacterStat.MartialArts, 200],
                },
            ]);

        static Player MartialArtist(int martialArts)
        {
            var player = new Player(Self, new StubLogger(), new StubItemBuilder());
            player.Stats.Set(CharacterStat.Profession, (int)Profession.MartialArtist);
            player.Stats.Set(CharacterStat.Level, 220);
            player.Stats.Set(CharacterStat.MaxNCU, 200);
            player.Stats.Set(CharacterStat.MartialArts, martialArts);
            player.Rebase();
            return player;
        }

        static (int LowId, int HighId, int Quality) Expected(Player player)
            => MartialArtsFistResolver.Resolve(Profession.MartialArtist, player.Stats.GetOrOne(CharacterStat.MartialArts));

        static (int LowId, int HighId, int Quality) Armed(CharacterWeapon fist)
            => (fist.Item!.LowId, fist.Item.HighId, fist.Item.Quality);

        [TestMethod]
        public void MoonmistRaisesTheFistAndItDropsBackWhenTheBuffRunsOut()
        {
            Player player = MartialArtist(martialArts: 300);
            CharacterWeapon fist = player.Weapons[WeaponSlot.MainHand];
            Assert.IsTrue(fist.IsSyntheticFist);
            (int LowId, int HighId, int Quality) unbuffed = Armed(fist);
            Assert.AreEqual(Expected(player), unbuffed);

            // Mid-swing: the fist change must not restart the clock.
            fist.State = WeaponState.Recharging;

            int unbuffedSkill = player.Stats.GetOrOne(CharacterStat.MartialArts);
            var start = new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(BuffApplyDecision.Apply, player.TryApplyBuff(Moonmist(), Self, start, out _, out _));
            Assert.AreEqual(unbuffedSkill + 220, player.Stats.GetOrOne(CharacterStat.MartialArts), "+level Martial Arts at level 220");

            Assert.AreSame(fist, player.Weapons[WeaponSlot.MainHand], "a skill change re-picks the fist in place");
            Assert.AreEqual(WeaponState.Recharging, fist.State);
            Assert.AreEqual(Expected(player), Armed(fist));
            Assert.IsTrue(fist.Item!.Quality > unbuffed.Quality + 100,
                $"+220 Martial Arts lifts the fist about 110 QL (was {unbuffed.Quality}, now {fist.Item.Quality})");

            Assert.AreEqual(1, player.DrainExpiredBuffs(start.AddSeconds(40)).Count);
            Assert.AreEqual(unbuffed, Armed(player.Weapons[WeaponSlot.MainHand]),
                "a fist picked while buffed must not keep hitting at the buffed QL after the buff runs out");
        }

        [TestMethod]
        public void RaisingMartialArtsPastATierMovesTheFistToTheNextTier()
        {
            Player player = MartialArtist(martialArts: 900);
            (int LowId, int HighId, int Quality) before = Armed(player.Weapons[WeaponSlot.MainHand]);

            player.Stats.Set(CharacterStat.MartialArts, 1600);
            player.RebaseStats();

            (int LowId, int HighId, int Quality) after = Armed(player.Weapons[WeaponSlot.MainHand]);
            Assert.AreEqual(Expected(player), after);
            Assert.AreNotEqual(before.LowId, after.LowId, "past 1000 skill the fist is the tier 2 item");
        }
    }
}
