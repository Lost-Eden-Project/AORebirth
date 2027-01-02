namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Phases;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Trade;

/// <summary>What the phases of a playfield agree on: their ids, the rule, the bosses and the shops they have between them.</summary>
[TestClass]
public sealed class PlayfieldPhaseRulesTests
{
    const int Place = 655;
    static readonly DateTime Start = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    // ---- Ids ----

    [TestMethod]
    public void A_phase_id_says_which_playfield_it_is_and_nothing_else_has_it()
    {
        foreach (int playfield in new[] { 1, 655, 4582, 0xFFFF })
        {
            Assert.IsTrue(PhaseIds.TryCreate(playfield, 1, out int itself));
            Assert.AreEqual(playfield, itself, "phase 1 is the playfield itself");
            Assert.IsFalse(PhaseIds.IsPhase(itself));
            for (int number = 2; number <= PlayfieldSplitRule.MostPhases; number++)
            {
                Assert.IsTrue(PhaseIds.TryCreate(playfield, number, out int id));
                Assert.IsTrue(PhaseIds.IsPhase(id));
                Assert.AreEqual(playfield, PhaseIds.PlaceOf(id));
                Assert.AreEqual(number, PhaseIds.NumberOf(id));
                Assert.IsTrue(id is >= 0x7B000000 and < 0x7C000000, "below the market, team and city copies, above the dungeons");
            }
        }

        foreach (int other in new[] { 0, -1, 0x00200000, 0x40000000, 0x7AFFFFFF, 0x7C000000, 0x7D000000, 0x7E000000, 0x7F000000 })
        {
            Assert.IsFalse(PhaseIds.IsPhase(other));
            Assert.AreEqual(other, PhaseIds.PlaceOf(other));
        }

        Assert.IsFalse(PhaseIds.TryCreate(0, 2, out _));
        Assert.IsFalse(PhaseIds.TryCreate(0x10000, 2, out _), "a copy has no phases");
        Assert.IsFalse(PhaseIds.TryCreate(655, 0, out _));
    }

    // ---- The rule ----

    [TestMethod]
    public void The_rule_has_its_defaults_and_a_bad_one_is_refused_whole()
    {
        PlayfieldSplitRule rule = Parse("\"Split\": { \"At\": 60 }")[Place].Split!;
        Assert.AreEqual((60, 12, 4, 40, 1800), (rule.At, rule.TeamRoom, rule.Max, rule.MergeAtOrDefault, rule.SharedRespawnSeconds));

        foreach (string bad in new[]
                 {
                     "\"Split\": { }", "\"Split\": { \"At\": 1 }", "\"Split\": { \"At\": 60, \"Max\": 1 }", "\"Split\": { \"At\": 60, \"Max\": 99 }",
                     "\"Split\": { \"At\": 60, \"MergeAt\": 61 }", "\"Split\": { \"At\": 60, \"TeamRoom\": -1 }",
                     "\"Split\": { \"At\": 60 }, \"Copies\": { \"Per\": \"Team\", \"Exit\": { \"Playfield\": 655, \"X\": 1, \"Y\": 1, \"Z\": 1 } }"
                 })
        {
            try
            {
                Parse(bad);
            }
            catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
            {
                continue;
            }

            Assert.Fail("accepted: " + bad);
        }

        var problems = new List<string>();
        Parse("\"Split\": { \"At\": 60, \"Mx\": 3 }", problems);
        Assert.IsTrue(problems.Single().Contains("Mx", StringComparison.Ordinal), "a misspelt setting is named");
    }

    [TestMethod]
    public void The_catalog_knows_which_playfields_split()
    {
        var catalog = new PlayfieldRuleCatalog(new Dictionary<int, PlayfieldRule> { [655] = new() { Split = new() { At = 60 } }, [656] = new() { NoSummon = true } });
        CollectionAssert.AreEqual(new[] { 655 }, catalog.SplitPlayfields.ToArray());
    }

    static Dictionary<int, PlayfieldRule> Parse(string rule, List<string>? problems = null)
        => PlayfieldRuleCatalog.Parse("{ \"Playfields\": { \"" + Place + "\": { " + rule + " } } }", problems);

    // ---- The bosses they share ----

    [TestMethod]
    public void A_boss_is_in_one_phase_and_its_death_starts_the_timer_for_all()
    {
        var shared = new SharedRespawns(_ => 0);
        object one = new(), two = new();
        shared.Begin(Place, 1800);
        Assert.IsTrue(shared.TryHold(Place, "boss", one));
        Assert.IsFalse(shared.TryHold(Place, "boss", two));
        Assert.IsFalse(shared.TryTake(Place, "boss", two, 40, alone: false, Start, out _));

        shared.Free(Place, "boss", two, Start);
        Assert.IsFalse(shared.TryTake(Place, "boss", two, 40, false, Start, out _), "only the phase that has it can say it died");
        shared.Free(Place, "boss", one, Start.AddHours(1));
        foreach (object phase in new[] { one, two })
            Assert.IsFalse(shared.TryTake(Place, "boss", phase, 1, false, Start.AddMinutes(59), out _), "nowhere before its time");
        Assert.IsTrue(shared.TryGetKilled(Place, "boss", out DateTime next));
        Assert.AreEqual(Start.AddHours(1), next);
    }

    [TestMethod]
    public void When_it_is_due_one_phase_gets_it_by_how_many_players_it_has()
    {
        // Ten of a hundred in the small phase: rolls 0 to 9 are its own if it asked first.
        Assert.AreEqual(1, WhoGetsIt(9));
        Assert.AreEqual(2, WhoGetsIt(10));
        Assert.AreEqual(2, WhoGetsIt(99));

        static int WhoGetsIt(int roll)
        {
            int of = 0;
            var shared = new SharedRespawns(total => { of = total; return roll; });
            object small = new(), large = new();
            shared.Begin(Place, 1800);
            bool smallGot = false, largeGot = false;
            for (DateTime now = Start; now < Start.AddSeconds(6); now = now.AddSeconds(0.5))
            {
                smallGot |= shared.TryTake(Place, "boss", small, 10, false, now, out _);
                largeGot |= shared.TryTake(Place, "boss", large, 90, false, now, out _);
            }

            Assert.AreEqual(100, of);
            Assert.IsTrue(smallGot ^ largeGot, "one of them, never both");
            return smallGot ? 1 : 2;
        }
    }

    [TestMethod]
    public void A_phase_that_was_picked_and_does_not_come_loses_its_turn()
    {
        var shared = new SharedRespawns(_ => 0);
        object gone = new(), here = new();
        shared.Begin(Place, 1800);
        Assert.IsFalse(shared.TryTake(Place, "boss", gone, 10, false, Start, out _));
        bool got = false;
        DateTime at = Start;
        for (; at < Start.AddSeconds(30) && !got; at = at.AddSeconds(1))
            got = shared.TryTake(Place, "boss", here, 10, false, at, out _);
        Assert.IsTrue(got, "EXPLOIT: nobody can keep a boss from everyone by asking and leaving");
        Assert.IsTrue(at < Start.AddSeconds(15));
    }

    [TestMethod]
    public void A_boss_given_up_alive_is_the_same_boss_in_the_next_phase()
    {
        var shared = new SharedRespawns(_ => 0);
        object one = new(), two = new();
        shared.Begin(Place, 1800);
        Assert.IsTrue(shared.TryTake(Place, "boss", one, 1, alone: true, Start, out SharedRespawns.Grant first));
        Assert.IsFalse(first.HasSpawned);

        shared.GiveUp(Place, "boss", one, spawned: true, held: null, Start.AddMinutes(1));
        Assert.IsTrue(shared.TryTake(Place, "boss", two, 1, alone: true, Start.AddMinutes(1), out SharedRespawns.Grant second), "at once");
        Assert.IsTrue(second.HasSpawned);
        shared.GiveUp(Place, "boss", one, true, null, Start.AddMinutes(2));
        Assert.IsFalse(shared.TryTake(Place, "boss", one, 1, true, Start.AddMinutes(2), out _), "the phase that had it has no say any more");
    }

    [TestMethod]
    public void A_place_that_never_split_shares_nothing()
    {
        var shared = new SharedRespawns(_ => 0);
        Assert.IsFalse(shared.IsShared(Place));
        Assert.IsFalse(shared.TryHold(Place, "boss", new object()));
        shared.Begin(Place, 1800);
        shared.Begin(Place, 60);
        Assert.AreEqual(1800, shared.RespawnSecondsOf(Place), "the phases agree on the first value for good");
    }

    // ---- The shops ----

    [TestMethod]
    public void A_shop_has_the_same_goods_in_every_phase_until_nobody_used_it_for_a_while()
    {
        var shared = new SharedShopStock();
        ShopStockSlot[] goods = [new ShopStockSlot(1, 2, 30), new ShopStockSlot(3, 4, 50)];
        ShopStock here = new(), there = new();
        here.TakeOver(goods);
        Assert.IsNull(shared.Current(Place, "shop"));
        shared.Used(Place, "shop", here);
        here.OpenTrade();
        CollectionAssert.AreEqual(goods, shared.Current(Place, "shop"), "EXPLOIT: a phase more is not a roll more");
        Assert.IsNull(shared.Current(Place, "another"));
        Assert.IsNull(shared.Current(656, "shop"));

        LongAgo(here);
        CollectionAssert.AreEqual(goods, shared.Current(Place, "shop"), "EXPLOIT: nor while the window is held open in one of them");
        here.CloseTrade();
        CollectionAssert.AreEqual(goods, shared.Current(Place, "shop"), "nor right after");

        there.TakeOver(goods);
        shared.Used(Place, "shop", there);
        LongAgo(here);
        CollectionAssert.AreEqual(goods, shared.Current(Place, "shop"), "the other phase used it since");
        LongAgo(there);
        Assert.IsNull(shared.Current(Place, "shop"), "then it is due for new goods as any shop is");

        static void LongAgo(ShopStock stock) => typeof(ShopStock)
            .GetField("_idleSinceMs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(stock, Environment.TickCount64 - (ShopStock.IdleRefreshMinutes * 60_000L));
    }
}
