namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Factions;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Shadowlevels (200-220): XP stops at 200 and NPC kills in the Shadowlands pay Shadow Knowledge, 1000 XP to 1 SK, with
/// the XP rules (caps, death loss, death pool and its recovery, saves) applied to SK. The level bar the client draws is
/// LastXP/NextXP in SK: 0 / 80,000 at 200 (live capture 2026-11-29, a level 200 with 7,791 SK). Live's grey kill at 200
/// gave no SK of its own and recouped 1 from a pool of 517.
/// </summary>
[TestClass]
public sealed class ShadowKnowledgeTests
{
    const int CharacterId = 4402;

    // The level-200 XP total and the SK bars from Xp.json, as live sends them.
    const int Floor200Xp = 2_061_253_150;
    const int Bar199 = 73_393_900;
    const int Bar200 = 80_000;
    const int Bar201 = 96_000;

    // The last two shadowlevels, as live sends their SK bars (14,935,041 / 18,002,049 at 220).
    const int Sk219Start = 12_379_201;
    const int Bar219 = 2_555_840;
    const int Sk220Start = 14_935_041;
    const int Bar220 = 3_067_008;

    const int Redeemed = 572;
    const int Unredeemed = 569;
    const int Guardian = 566;

    const int NeutralSide = 0;
    const int ClanSide = 1;
    const int OmniSide = 2;

    [TestMethod]
    public void GreyKillAtLevel200RecoupsOneSkFromThePoolAndLeavesXpAlone()
    {
        using var rig = new Rig(level: 200, sk: 7_791, pool: 517);

        rig.Player.AwardXp(1, XpSource.Kill);

        Assert.AreEqual(7_792, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(516, rig.Pool);
        Assert.AreEqual(516, rig.Stat(CharacterStat.UnsavedXP));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.AreEqual(200, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(0, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.NextXP));
        CollectionAssert.Contains(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.DeathShadowKnowledgeRecouped, 1, 516));
        CollectionAssert.DoesNotContain(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.DeathXpRecouped, 1, 516));
    }

    [TestMethod]
    public void AMillionXpKillIsAThousandSk()
    {
        using var rig = new Rig(level: 200, sk: 0, pool: 0);

        rig.Player.AwardXp(1_000_000, XpSource.Kill);

        Assert.AreEqual(1_000, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
    }

    [TestMethod]
    public void OneKillIsCappedAtTenPercentOfTheSkBar()
    {
        using var rig = new Rig(level: 200, sk: 0, pool: 0);

        rig.Player.AwardXp(500_000_000, XpSource.Kill);

        Assert.AreEqual(Bar200 / 10, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void SkPastTheBarGainsAShadowlevelAndMovesTheBar()
    {
        using var rig = new Rig(level: 200, sk: Bar200 - 500, pool: 0);

        rig.Player.AwardXp(1_000_000, XpSource.Kill);

        Assert.AreEqual(Bar200 + 500, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(201, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Bar200 + Bar201, rig.Stat(CharacterStat.NextXP));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));

        // A shadowlevel is announced with ShadowLevel, not NewLevel: the client sets the stats from it and says the gain.
        Assert.IsFalse(rig.Session.Sent.OfType<NewLevelMessage>().Any());
        ShadowLevelMessage up = rig.Session.Sent.OfType<ShadowLevelMessage>().Single();
        Assert.AreEqual(201, up.Level);
        Assert.AreEqual(Bar200 + 500, up.SK);
        Assert.AreEqual(Bar200, up.LastXP);
        Assert.AreEqual(Bar200 + Bar201, up.NextXP);
        Assert.AreEqual(40, up.XPKillRange);
        Assert.AreEqual(1_000, up.SKGained);
    }

    [TestMethod]
    public void ReachingLevel200IsANewLevelWithThe200SkBar()
    {
        using var rig = new Rig(level: 199, sk: 0, pool: 0, xp: Floor200Xp - 10);

        rig.Player.AwardXp(1_000, XpSource.Kill);

        Assert.IsFalse(rig.Session.Sent.OfType<ShadowLevelMessage>().Any());
        NewLevelMessage up = rig.Session.Sent.OfType<NewLevelMessage>().Single();
        Assert.AreEqual(200, up.Level);
        Assert.AreEqual(0, up.LastLevelXp);
        Assert.AreEqual(Bar200, up.NextLevelXp);
    }

    [TestMethod]
    public void AKillOutsideTheShadowlandsPaysNothingSilently()
    {
        using var rig = new Rig(level: 200, sk: 100, pool: 50, shadowlands: false);

        rig.Player.AwardXp(1_000_000, XpSource.Kill);

        Assert.AreEqual(100, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(50, rig.Pool);
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.IsFalse(rig.Session.Sent.OfType<FeedbackMessage>()
            .Any(m => m.MessageId == ClientFeedback.NoShadowKnowledgeOutsideShadowlands));
    }

    [TestMethod]
    public void QuestRewardsPayNoSkAndNoXpAtShadowlevels()
    {
        using var rig = new Rig(level: 200, sk: 100, pool: 0);

        rig.Player.AwardXp(1_000_000, XpSource.Quest);

        Assert.AreEqual(100, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.AreEqual(200, rig.Stat(CharacterStat.Level));
    }

    /// <summary>Bug #1063: a quest at 200 and up gave no lost SK back.</summary>
    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AQuestAtAShadowlevelGivesLostSkBackAnywhere(bool shadowlands)
    {
        using var rig = new Rig(level: 200, sk: 100, pool: 1_200, shadowlands: shadowlands);

        // Half of 1,000,000 XP at 1,000 XP a point is 500 SK, then the 200 left: never more than was lost.
        rig.Player.AwardXp(1_000_000, XpSource.Quest);
        Assert.AreEqual(600, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(700, rig.Pool);
        for (int i = 0; i < 3; i++)
            rig.Player.AwardXp(1_000_000, XpSource.Quest);
        Assert.AreEqual(1_300, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
    }

    [TestMethod]
    public void AQuestsLostSkIsHeldToTheQuestCapAndOtherXpGivesNone()
    {
        using var rig = new Rig(level: 200, sk: 0, pool: 1_000_000);

        rig.Player.AwardXp(1_000_000, XpSource.Other);
        Assert.AreEqual(0, rig.Stat(CharacterStat.SK));

        // 20% of the SK bar is the most a quest counts for, and half of that comes back.
        rig.Player.AwardXp(int.MaxValue, XpSource.Quest);
        Assert.AreEqual(Bar200 / 10, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(1_000_000 - Bar200 / 10, rig.Pool);
    }

    [TestMethod]
    public void AQuestAt219WithAHugePoolStopsAtTheStartOf220()
    {
        using var rig = new Rig(level: 219, sk: Sk220Start - 1, pool: int.MaxValue);
        rig.Player.Stats.Set(CharacterStat.RegainXPPercentage, 650);

        for (int i = 0; i < 3; i++)
            rig.Player.AwardXp(int.MaxValue, XpSource.Quest);

        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void ADailyXpRewardAtAShadowlevelPaysItsPercentOfTheSkBarAnywhere()
    {
        using var rig = new Rig(level: 200, sk: 100, pool: 50, shadowlands: false);

        rig.Player.AwardLevelPercentXp(10);

        // 10% of the 80,000 SK bar, uncapped, outside the Shadowlands too, and the lost SK it gives back; no XP.
        Assert.AreEqual(100 + Bar200 / 10 + 50, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.IsFalse(rig.Session.Sent.OfType<FeedbackMessage>()
            .Any(m => m.MessageId == ClientFeedback.NoShadowKnowledgeOutsideShadowlands));
    }

    [TestMethod]
    public void ADailyXpRewardPastTheSkBarGainsAShadowlevel()
    {
        using var rig = new Rig(level: 200, sk: Bar200 - 100, pool: 0);

        rig.Player.AwardLevelPercentXp(1);

        Assert.AreEqual(201, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Bar200 - 100 + Bar200 / 100, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void EachSidesSkReadsItsOwnFactionWhateverTheMonster()
    {
        // Clan reads The Redeemed, Omni The Unredeemed, Neutral Guardian of Shadow, on every kill: an Unredeemed, a
        // Redeemed, a Guardian of Shadow and an unsided monster alike.
        foreach ((int side, int own) in new[] { (ClanSide, Redeemed), (OmniSide, Unredeemed), (NeutralSide, Guardian) })
        {
            foreach ((int mobStat, int mobValue) in new[] { (Unredeemed, 2_000), (Redeemed, 2_000), (Guardian, 2_000), (0, 0) })
            {
                using var rig = new Rig(level: 200, sk: 0, pool: 0);
                rig.Player.Stats.Set(CharacterStat.Side, side, StatDetail.Base);
                // Full standing with every other faction, a quarter of the max with the side's own.
                foreach (int other in new[] { Redeemed, Unredeemed, Guardian })
                    rig.Player.Stats.Set((CharacterStat)other, other == own ? 12_500 : 50_000, StatDetail.Base);

                rig.Kill(rig.Monster(mobStat, mobValue));

                string what = "side " + side + " killing mob stat " + mobStat;
                Assert.AreEqual(250, rig.Stat(CharacterStat.SK), what + ": 12,500 of 50,000 own-side standing is a quarter of 1,000 SK");
            }
        }
    }

    [TestMethod]
    public void OmniWithRedeemedButNoUnredeemedStandingEarnsNoSkAndIsToldUnredeemed()
    {
        // The old rule paid an omni full SK off Unredeemed monsters for Redeemed standing; an omni now needs Unredeemed.
        using var rig = new Rig(level: 200, sk: 0, pool: 40);
        rig.Player.Stats.Set(CharacterStat.Side, OmniSide, StatDetail.Base);
        rig.Player.Stats.Set((CharacterStat)Redeemed, 50_000, StatDetail.Base);
        rig.Player.Stats.Set((CharacterStat)Guardian, 50_000, StatDetail.Base);

        rig.Kill(rig.Monster(Unredeemed, 2_000));

        Assert.AreEqual(0, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(40, rig.Pool, "a kill that earns no SK recoups none either");
        CollectionAssert.Contains(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.ShadowKnowledgeNeedsFaction,
            new ClientFeedback.TextReference(ClientFeedback.FactionNameCategoryId, Unredeemed)));
    }

    [TestMethod]
    public void NeutralWithNoGuardianStandingEarnsNothingEvenFromAnUnsidedMonster()
    {
        using var rig = new Rig(level: 200, sk: 0, pool: 0);
        rig.Player.Stats.Set(CharacterStat.Side, NeutralSide, StatDetail.Base);
        rig.Player.Stats.Set((CharacterStat)Redeemed, 50_000, StatDetail.Base);
        rig.Player.Stats.Set((CharacterStat)Unredeemed, 50_000, StatDetail.Base);

        rig.Kill(rig.Monster(0, 0));

        Assert.AreEqual(0, rig.Stat(CharacterStat.SK));
        CollectionAssert.Contains(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.ShadowKnowledgeNeedsFaction,
            new ClientFeedback.TextReference(ClientFeedback.FactionNameCategoryId, Guardian)));
    }

    [TestMethod]
    public void StandingAboveTheMaxNeverPaysMoreThanTheFullSk()
    {
        using var rig = new Rig(level: 200, sk: 0, pool: 0);
        rig.Player.Stats.Set(CharacterStat.Side, ClanSide, StatDetail.Base);
        rig.Player.Stats.Set((CharacterStat)Redeemed, 900_000, StatDetail.Base);

        rig.Kill(rig.Monster(Unredeemed, 2_000));

        Assert.AreEqual(1_000, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void ASideWithoutAStandingAndAGmArePaidTheFullSk()
    {
        // A side set to 0 in Gameplay.json has no scale; a GM (side 6) has no side faction at all.
        var rules = new GameplayFactions { ShadowKnowledgeStandings = new GameplayShadowKnowledgeStandings { Clan = 0 } };
        foreach (int side in new[] { ClanSide, 6 })
        {
            using var rig = new Rig(level: 200, sk: 0, pool: 0);
            rig.Player.Stats.Set(CharacterStat.Side, side, StatDetail.Base);

            rig.Kill(rig.Monster(Unredeemed, 2_000), rules);

            Assert.AreEqual(1_000, rig.Stat(CharacterStat.SK), "side " + side);
        }
    }

    [TestMethod]
    public void GameplayJsonTiesEachSidesSkToItsFactionAndRejectsANonFactionStat()
    {
        GameplaySettings shipped = GameplaySettings.Load(RepoGameplayJson());
        GameplayShadowKnowledgeStandings standings = shipped.Factions.ShadowKnowledgeStandings;
        Assert.AreEqual(Guardian, standings.Neutral);
        Assert.AreEqual(Redeemed, standings.Clan);
        Assert.AreEqual(Unredeemed, standings.Omni);

        foreach (string bad in new[] { """{ "clan": 1 }""", """{ "omni": 600 }""", "null" })
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gameplay-sk-" + Guid.NewGuid().ToString("N") + ".json");
            System.IO.File.WriteAllText(path, "{ \"schemaVersion\": 1, \"stuckLocation\": { \"playfield\": 566, \"x\": 440, \"y\": 29, \"z\": 285 }"
                + ", \"factions\": { \"shadowKnowledgeStandings\": " + bad + " } }");
            try
            {
                Assert.ThrowsExactly<System.IO.InvalidDataException>(() => GameplaySettings.Load(path), bad);
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }
    }

    static string RepoGameplayJson([CallerFilePath] string here = "")
        => System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "..", "..", "Config", GameplaySettings.ConfigFileName));

    [TestMethod]
    public void ADeathAtAShadowlevelLosesTheSkSinceTheLastSaveIntoThePool()
    {
        using var rig = new Rig(level: 200, sk: 7_791, pool: 0);
        rig.Player.Stats.Set(CharacterStat.SavedXP, 3_020, StatDetail.Base);

        rig.Die();

        Assert.AreEqual(3_020, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(4_771, rig.Pool);
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        CollectionAssert.Contains(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.DeathShadowKnowledgeAddedToPool, 4_771));
    }

    [TestMethod]
    public void ADeathNeverTakesSkBelowTheShadowlevelsStart()
    {
        using var rig = new Rig(level: 201, sk: Bar200 + 1_000, pool: 0);

        rig.Die();

        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(1_000, rig.Pool);
        Assert.AreEqual(201, rig.Stat(CharacterStat.Level));
    }

    [TestMethod]
    public void KillsGiveBackNoMoreSkThanWasLost()
    {
        using var rig = new Rig(level: 200, sk: 7_000, pool: 0);
        rig.Player.Stats.Set(CharacterStat.SavedXP, 6_997, StatDetail.Base);
        rig.Die();
        Assert.AreEqual(3, rig.Pool);

        for (int i = 0; i < 6; i++)
            rig.Player.AwardXp(1, XpSource.Kill);

        // Three grey kills recoup the three lost; the other three recoup nothing and pay no SK of their own.
        Assert.AreEqual(7_000, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void TheInsuranceSaveAtAShadowlevelStoresSk()
    {
        using var rig = new Rig(level: 200, sk: 7_791, pool: 0);

        rig.Player.SaveHere();
        rig.Die();

        Assert.AreEqual(7_791, rig.Stat(CharacterStat.SavedXP));
        Assert.AreEqual(7_791, rig.Stat(CharacterStat.SK), "a save of the current SK makes the next death free");
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void ReachingLevel200ByXpStopsThereKeepsTheExcessXpAndWipesThePool()
    {
        using var rig = new Rig(level: 199, sk: 0, pool: 5_000_000, xp: Floor200Xp - 10);

        // 10% of the 199 bar: far more than the last 10 XP, and enough for 201 if XP still leveled past 200.
        rig.Player.AwardXp(Bar199, XpSource.Kill);

        Assert.AreEqual(200, rig.Stat(CharacterStat.Level));
        Assert.IsTrue(rig.Stat(CharacterStat.XP) > Floor200Xp + Bar200, "the XP past 200 stays on the XP stat");
        Assert.AreEqual(0, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.NextXP));
        // The kill recoups half its capped XP from the 5,000,000 lost; reaching 200 wipes the 1,330,305 left.
        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(0, rig.Stat(CharacterStat.UnsavedXP));
        CollectionAssert.Contains(rig.Texts(), ClientFeedback.FormatText(ClientFeedback.DeathXpRecouped, 3_669_695, 1_330_305));
    }

    [TestMethod]
    public void ALostXpPoolIsWipedOnReaching200AndNeverComesBackAsSk()
    {
        using var rig = new Rig(level: 199, sk: 0, pool: 9_000_000, xp: Floor200Xp - 10);

        rig.Player.AwardXp(1_000, XpSource.Kill);
        Assert.AreEqual(200, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(0, rig.Pool);

        // The next Shadowlands kill pays its own SK and recoups nothing.
        rig.Player.AwardXp(1_000_000, XpSource.Kill);
        Assert.AreEqual(1_000, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void SettingAShadowlevelPutsSkAtItsStartAndXpAt200sFloor()
    {
        using var rig = new Rig(level: 150, sk: 0, pool: 5_000, xp: 1_000);

        Assert.IsTrue(rig.Player.TrySetLevel(201));

        Assert.AreEqual(0, rig.Pool, "lost XP is wiped, not carried into the shadowlevels");
        Assert.AreEqual(201, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.AreEqual(Bar200, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Bar200 + Bar201, rig.Stat(CharacterStat.NextXP));
    }

    [TestMethod]
    public void ADailyRewardWithAHugePoolAt219StopsAtTheStartOf220()
    {
        using var rig = new Rig(level: 219, sk: Sk220Start - 1, pool: int.MaxValue);
        rig.Player.Stats.Set(CharacterStat.RegainXPPercentage, 650);

        rig.Player.AwardLevelPercentXp(100);
        rig.Player.AwardLevelPercentXp(100);
        rig.Player.AwardXp(1_000_000, XpSource.Quest);

        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void AQuestAt199WithAHugePoolStopsAt200AndDoesNotWrapTheXpTotal()
    {
        foreach (XpSource source in new[] { XpSource.Quest, XpSource.Daily })
        {
            using var rig = new Rig(level: 199, sk: 0, pool: int.MaxValue, xp: Floor200Xp - 1);
            rig.Player.Stats.Set(CharacterStat.RegainXPPercentage, 650);

            rig.Player.AwardXp(70_000_000, source);

            Assert.AreEqual(200, rig.Stat(CharacterStat.Level), source.ToString());
            Assert.IsTrue(rig.Stat(CharacterStat.XP) >= Floor200Xp, source + " XP " + rig.Stat(CharacterStat.XP));
            Assert.AreEqual(0, rig.Stat(CharacterStat.SK));
            Assert.AreEqual(0, rig.Pool, "reaching 200 wipes the pool");
        }
    }

    [TestMethod]
    public void AtLevel220KillsQuestsAndDailiesPayNothing()
    {
        using var rig = new Rig(level: 220, sk: Sk220Start, pool: 500);

        rig.Player.AwardXp(1_000_000, XpSource.Kill);
        rig.Player.AwardXp(1, XpSource.Kill);
        rig.Player.AwardXp(1_000_000, XpSource.Quest);
        rig.Player.AwardLevelPercentXp(100);

        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
        Assert.AreEqual(500, rig.Pool, "a kill at 220 recoups nothing from the pool either");
        Assert.IsFalse(rig.Session.Sent.OfType<ShadowLevelMessage>().Any());
    }

    [TestMethod]
    public void AtLevel220WithXpGainOffNothingGoesIntoThePool()
    {
        using var rig = new Rig(level: 220, sk: Sk220Start, pool: 0);
        rig.Player.SetXpGainOptions(0x10);

        rig.Player.AwardXp(1_000_000, XpSource.Kill);

        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void ReachingLevel220StopsSkAtItsStartAndWipesThePool()
    {
        using var rig = new Rig(level: 219, sk: Sk220Start - 10, pool: 1_000);

        // Half the 219 bar, uncapped: far past 220's start, enough for 221 if it existed.
        rig.Player.AwardLevelPercentXp(50);

        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK), "nothing carries past 220's start");
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Sk220Start + Bar220, rig.Stat(CharacterStat.NextXP));
        Assert.AreEqual(0, rig.Pool);
        Assert.AreEqual(0, rig.Stat(CharacterStat.UnsavedXP));

        rig.Player.AwardLevelPercentXp(100);
        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void ADeathAt220LosesNothing()
    {
        using var rig = new Rig(level: 220, sk: Sk220Start, pool: 0);

        rig.Die();

        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void TheGmLevelSetStopsAt220AndWipesThePoolThere()
    {
        using var rig = new Rig(level: 219, sk: Sk219Start, pool: 700);

        Assert.IsFalse(rig.Player.TrySetLevel(221));
        Assert.AreEqual(219, rig.Stat(CharacterStat.Level));

        Assert.IsTrue(rig.Player.TrySetLevel(220));
        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(0, rig.Pool);
    }

    [TestMethod]
    public void ALevel220WithStoredSkPastItsStartLogsInAtTheStart()
    {
        // SK a 220 earned before the cap held: it bought no level, and logging in rests it at 220's start.
        using var rig = new Rig(level: 220, sk: Sk220Start + 2_000_000, pool: 0);

        rig.Login();

        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Sk220Start + Bar220, rig.Stat(CharacterStat.NextXP));
    }

    [TestMethod]
    public void LoginSetsThePlayerOptionTheClientNeedsToDrawTheSkBarFromItsTotals()
    {
        // The client's bar at a shadowlevel is (SK - LastXP) / (NextXP - LastXP) only with PlayerOptions bit 1 set;
        // without it LastXP counts as 0 and a fresh 202 shows 176,000 of 291,200 instead of 0 of 115,200 (live report).
        using var rig = new Rig(level: 202, sk: Bar200 + Bar201, pool: 0);

        rig.Login();

        Assert.AreEqual(Character.CumulativeShadowKnowledgeOption, rig.Stat(CharacterStat.PlayerOptions) & Character.CumulativeShadowKnowledgeOption);
        Assert.AreEqual(Bar200 + Bar201, rig.Stat(CharacterStat.LastXP));
        Assert.AreEqual(Bar200 + Bar201 + 115_200, rig.Stat(CharacterStat.NextXP));
        Assert.AreEqual(Bar200 + Bar201, rig.Stat(CharacterStat.SK));
    }

    [TestMethod]
    public void TheSkBarOptionIsSetBelow200AndKeepsTheOtherPlayerOptionBits()
    {
        // Set before 200 is reached, and the other bits stay whatever the character stored.
        using var rig = new Rig(level: 150, sk: 0, pool: 0, xp: 500);
        rig.Player.Stats.Set(CharacterStat.PlayerOptions, 0x10, StatDetail.Base);

        rig.Login();

        Assert.AreEqual(0x10 | Character.CumulativeShadowKnowledgeOption, rig.Stat(CharacterStat.PlayerOptions));
    }

    [TestMethod]
    public void ItemSpellsCannotWriteLevelOrProgressPast220()
    {
        using var rig = new Rig(level: 220, sk: Sk220Start, pool: 0);

        Assert.IsFalse(rig.UseItemFunction(FunctionType.Set, (int)CharacterStat.Level, 221));
        Assert.IsFalse(rig.UseItemFunction(FunctionType.Hit, (int)CharacterStat.Level, 1, 1));
        Assert.IsFalse(rig.UseItemFunction(FunctionType.Set, (int)CharacterStat.SK, Sk220Start + Bar220));
        Assert.IsFalse(rig.UseItemFunction(FunctionType.Hit, (int)CharacterStat.SK, 5_000_000, 5_000_000));
        rig.UseItemFunction(FunctionType.Hit, (int)CharacterStat.XP, 1_000_000, 1_000_000);

        Assert.AreEqual(220, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Sk220Start, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
    }

    /// <summary>
    /// Bug #928: Penumbra Mission Reward 295122, "22018170 XP if you are above level 200, this xp will be converted to SK",
    /// paid nothing. Its whole worth is paid, past the 20% quest cap; the same hit from any other item still pays nothing.
    /// </summary>
    [TestMethod]
    public void AQuestsRewardItemPaysItsWholeXpInSkAtAShadowlevel()
    {
        using var rig = new Rig(level: 200, sk: 100, pool: 5_000, shadowlands: false);

        rig.UseItemFunction(FunctionType.Hit, (int)CharacterStat.XP, 22_018_170, 22_018_170);
        Assert.AreEqual(100, rig.Stat(CharacterStat.SK), "an ordinary item");

        rig.UseItemFunction(new SpellCriteria { QuestReward = true }, FunctionType.Hit, (int)CharacterStat.XP, 22_018_170, 22_018_170);
        Assert.AreEqual(100 + 22_018, rig.Stat(CharacterStat.SK));
        Assert.AreEqual(5_000, rig.Pool, "it gives nothing back from the death pool, as before 200");
        Assert.AreEqual(Floor200Xp, rig.Stat(CharacterStat.XP));
    }

    [TestMethod]
    public void AQuestsRewardItemPaysNothingAt220AndStaysCappedXpBelow200()
    {
        using var capped = new Rig(level: 220, sk: Sk220Start, pool: 0);
        capped.UseItemFunction(new SpellCriteria { QuestReward = true }, FunctionType.Hit, (int)CharacterStat.XP, 22_018_170, 22_018_170);
        Assert.AreEqual(Sk220Start, capped.Stat(CharacterStat.SK));
        Assert.AreEqual(220, capped.Stat(CharacterStat.Level));

        using var low = new Rig(level: 150, sk: 0, pool: 0, xp: 0);
        low.UseItemFunction(new SpellCriteria { QuestReward = true }, FunctionType.Hit, (int)CharacterStat.XP, 22_018_170, 22_018_170);
        Assert.AreEqual(200_000, low.Stat(CharacterStat.XP), "20% of the 1,000,000 bar");
    }

    [TestMethod]
    public void AFlatXpItemHitBelow200IsAnXpGrant()
    {
        using var rig = new Rig(level: 199, sk: 0, pool: 0, xp: Floor200Xp - 10);

        Assert.IsTrue(rig.UseItemFunction(FunctionType.Hit, (int)CharacterStat.XP, 1_000, 1_000));

        // It levels through the XP rules, so it stops at 200 like any other XP.
        Assert.AreEqual(200, rig.Stat(CharacterStat.Level));
        Assert.AreEqual(Floor200Xp + 990, rig.Stat(CharacterStat.XP));
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Session Session = new();
        internal readonly IGameData Data;
        readonly ServiceProvider _services;
        readonly Playfield _world = Blank<Playfield>();
        readonly Items _items = new();
        readonly Logger _log = new();

        internal Rig(int level, int sk, int pool, bool shadowlands = true, int? xp = null)
        {
            var levels = new Dictionary<int, XpLevelEntry>
            {
                [150] = new() { Level = 150, NextLevelXp = 1_000_000, FloorXp = 0 },
                [199] = new() { Level = 199, NextLevelXp = Bar199, FloorXp = Floor200Xp - Bar199, XpKillRange = 51 },
                [200] = new() { Level = 200, NextLevelXp = Bar200, FloorXp = Floor200Xp, XpKillRange = 51 },
                [201] = new() { Level = 201, NextLevelXp = Bar201, FloorXp = Floor200Xp + Bar200, XpKillRange = 40 },
                [202] = new() { Level = 202, NextLevelXp = 115_200, FloorXp = Floor200Xp + Bar200 + Bar201, XpKillRange = 35 },
                [219] = new() { Level = 219, NextLevelXp = Bar219, FloorXp = Floor200Xp + Sk219Start, XpKillRange = 24 },
                [220] = new() { Level = 220, NextLevelXp = Bar220, FloorXp = Floor200Xp + Sk220Start, XpKillRange = 25 }
            };
            IGameData data = Data = Fake<IGameData>((method, args) =>
            {
                if (method.Name == nameof(IGameData.TryGetXpLevel))
                {
                    bool found = levels.TryGetValue((int)args![0]!, out XpLevelEntry? entry);
                    args[1] = entry;
                    return found;
                }

                return method.ReturnType.IsValueType && method.ReturnType != typeof(void)
                    ? Activator.CreateInstance(method.ReturnType)
                    : null;
            });

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, _log, _items) { FirstName = "Shade" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            Player.Stats.Set(CharacterStat.Level, level);
            Player.Stats.Set(CharacterStat.XP, xp ?? Floor200Xp);
            Player.Stats.Set(CharacterStat.SK, sk, StatDetail.Base);
            Player.Stats.Set(CharacterStat.XPModifier, 0);
            Player.Stats.Set(CharacterStat.RegainXPPercentage, 0);
            Player.Stats.Set(CharacterStat.DeathXpPool, pool, StatDetail.Base);
            Player.Stats.Set(CharacterStat.UnsavedXP, pool, StatDetail.Base);
            Player.EnterOnline(Session);

            _services = new ServiceCollection()
                .AddSingleton(data)
                .AddSingleton(new GameplaySettings())
                .AddSingleton(new DynelRegistry())
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4001, null))
                .BuildServiceProvider();
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4001 });
            Set(_world, "<MetaData>k__BackingField",
                new PlayfieldMetaData { UnknownV9A = shadowlands ? PlayfieldEntryFlags.ShadowlandsMetaDataBit : 0 });
            Set(_world, "_serviceProvider", _services);
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_logger", _log);
            Player.Playfield = _world;
        }

        internal int Pool => Player.Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base);

        internal int Stat(CharacterStat stat) => Player.Stats.GetOrZero(stat, StatDetail.Base);

        internal List<string> Texts() => Session.Sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToList();

        /// <summary>A stand-in victim: only its faction stat is read.</summary>
        internal Player Monster(int factionStat, int value)
        {
            var monster = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId + 1 }, _log, _items);
            if (factionStat > 0)
                monster.Stats.Set((CharacterStat)factionStat, value, StatDetail.Base);
            return monster;
        }

        /// <summary>
        /// A 1,000,000 XP Shadowlands kill of <paramref name="monster"/>, scaled and named as the kill reward does it
        /// (Character's kill share: <see cref="KillFaction.ShadowKnowledgePercent"/>, then AwardXp).
        /// </summary>
        internal void Kill(Player monster, GameplayFactions? rules = null)
        {
            int percent = KillFaction.ShadowKnowledgePercent(rules ?? new GameplayFactions(), Player, out int faction);
            Player.AwardXp(1_000_000, XpSource.Kill, percent, faction);
        }

        /// <summary>The level bar and SK a zone-in sets from the stored stats (PlayerHydrator.ApplyXpThresholds).</summary>
        internal void Login()
            => typeof(PlayerHydrator).GetMethod("ApplyXpThresholds", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(new PlayerHydrator(_items, Data), [Player]);

        /// <summary>An item's spell function on the player, as using the item runs it.</summary>
        internal bool UseItemFunction(FunctionType function, params object[] arguments)
            => UseItemFunction(null, function, arguments);

        internal bool UseItemFunction(SpellCriteria? criteria, FunctionType function, params object[] arguments)
            => ItemUseFunctions.TryExecute(1, Player, null,
                new ItemSpell { FunctionType = (int)function, Arguments = new List<object>(arguments) },
                Fake<IInventoryRepository>((method, _) => method.ReturnType.IsValueType && method.ReturnType != typeof(void)
                    ? Activator.CreateInstance(method.ReturnType)
                    : null),
                _items, criteria);

        /// <summary>The death's XP/SK loss, as <see cref="Player.OnDeath"/> applies it.</summary>
        internal void Die()
            => typeof(Player).GetMethod("ApplyDeathXpLoss", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Player, [null]);

        public void Dispose() => _services.Dispose();
    }

    internal sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException("ERROR " + message);
        public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Items : IItemBuilder
    {
        // A level-up rebases weapons, which arms the martial arts fist.
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId,
                HighId = highId,
                Quality = quality,
                Source = source,
                StackCount = stackCount,
                InstanceId = instanceId,
                Identity = identity ?? Identity.None,
                Definition = CreateTemplate(lowId, highId, quality)
            };
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value)
        => (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertFailedException("No field " + name + " on " + target.GetType().Name)).SetValue(target, value);
}
