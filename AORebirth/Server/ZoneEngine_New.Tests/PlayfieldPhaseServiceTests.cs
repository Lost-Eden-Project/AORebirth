namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Playfield.Phases;

using Vector3 = AORebirth.Core.Vector.Vector3;

using static ZoneEngine_New.Tests.PlayfieldPhaseRig;

/// <summary>
/// When a crowded playfield gets another phase, who arrives in which, who is moved and when it closes again
/// (<see cref="PhaseService"/>), on real playfields and their own heartbeats.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlayfieldPhaseServiceTests
{
    static PlayfieldSplitRule Four() => new() { At = 4, TeamRoom = 2, Max = 2 };

    /// <summary>With no boss there is only one of over all phases, the place is the same in each.</summary>
    static PlayfieldSplitRule Same() => new() { At = 4, TeamRoom = 2, Max = 2, SharedRespawnSeconds = 0 };

    [TestMethod]
    public void A_full_playfield_gets_a_phase_and_new_arrivals_go_there()
    {
        using var w = new PlayfieldPhaseRig(Four());
        for (int id = 1; id <= 3; id++)
            Assert.AreEqual(Place, w.Arrive(id).Playfield!.Identity.Instance);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(w.Phases.IsOnlyPhase(w.Phase(1)), "three of four: nothing is built");

        w.Arrive(4);
        w.Phases.Tick(DateTime.UtcNow);
        w.Until(() => w.Loaded(2) != null, "full: the next phase is made ready");
        Assert.IsTrue(w.Phases.Keeps(w.Loaded(1)!), "the playfield itself stays loaded while it has phases");
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(w.Phases.Keeps(w.Loaded(2)!), "and the empty one waits for somebody");

        Player fifth = w.Arrive(5);
        Assert.AreSame(w.Loaded(2), fifth.Playfield);
        Assert.AreEqual(Place, fifth.Playfield!.ClientPlayfieldId, "the client is told the same playfield");
        Assert.AreEqual(4, w.In(w.Loaded(1)!));
    }

    /// <summary>ICC Shuttleport, the Condemned Subway and the Temple of Three Winds, by the rules and the GameData of the server.</summary>
    [DataTestMethod]
    [DataRow(4582, 64)]
    [DataRow(127, 32)]
    [DataRow(1931, 32)]
    public void The_listed_playfields_split(int place, int at)
    {
        var rules = new PlayfieldRuleCatalog(GameDataPaths.ResolveRuntimeRoot());
        Assert.AreEqual(0, rules.LoadProblems.Count, string.Join("\n", rules.LoadProblems));
        Assert.AreEqual(at, rules.TryGet(place, out PlayfieldRule rule) ? rule.Split?.At : null);

        using var w = Listed(place);
        // Whoever is above its level is thrown out at once.
        w.Level = 10;
        Vector3 entrance = Entrance(place);

        var crowd = new List<Player>();
        for (int id = 1; id <= at; id++)
            crowd.Add(w.Arrive(id, entrance));
        Assert.IsTrue(crowd.All(player => player.Playfield!.Identity.Instance == place));
        w.Phases.Tick(DateTime.UtcNow);
        w.Until(() => w.Loaded(2) != null, "the second phase is made ready", 60);
        w.Phases.Tick(DateTime.UtcNow);

        Player next = w.Arrive(at + 1, entrance);
        Assert.AreSame(w.Loaded(2), next.Playfield);
        Assert.AreEqual(place, next.Playfield!.ClientPlayfieldId);
        Assert.AreEqual(at, w.In(w.Loaded(1)!));

        // Their team is in the other one: they are brought to it, without a loading screen.
        w.Team(crowd[0], next);
        LongFree(crowd[0], next);
        w.Seconds(20, () => ReferenceEquals(next.Playfield, crowd[0].Playfield) && !next.IsPhasing && !crowd[0].IsPhasing);
        Assert.AreSame(crowd[0].Playfield, next.Playfield, string.Join("\n", w.Log.TakeLast(10)));
    }

    [TestMethod]
    public void Until_the_next_phase_is_ready_everybody_still_gets_in()
    {
        using var w = new PlayfieldPhaseRig(Four());
        for (int id = 1; id <= 7; id++)
            Assert.AreEqual(Place, w.Arrive(id).Playfield!.Identity.Instance, "nobody waits for a phase to be built");
    }

    [TestMethod]
    public void When_all_phases_are_full_the_emptiest_takes_more()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield two = w.Phase(2);
        for (int id = 1; id <= 8; id++)
            w.Arrive(id);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.AreEqual(4, w.In(w.Phase(1)));
        Assert.AreEqual(4, w.In(two));
        Assert.IsNull(w.Loaded(3), "Max is two");

        w.Arrive(9);
        Assert.AreEqual(9, w.In(w.Phase(1)) + w.In(two));
    }

    [TestMethod]
    public void A_playfield_without_the_rule_never_splits()
    {
        using var w = new PlayfieldPhaseRig((PlayfieldSplitRule?)null);
        for (int id = 1; id <= 6; id++)
            Assert.AreEqual(Place, w.Arrive(id).Playfield!.Identity.Instance);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(w.Phases.IsOnlyPhase(w.Phase(1)));
        Assert.IsNull(w.Loaded(2));
    }

    [TestMethod]
    public void Who_comes_back_goes_where_they_were()
    {
        using var w = new PlayfieldPhaseRig(Four());
        w.Phase(1);
        Playfield two = w.Phase(2);
        for (int id = 1; id <= 4; id++)
            w.Arrive(id);
        Player fifth = w.Arrive(5);
        Assert.AreSame(two, fifth.Playfield);
        w.Phases.Tick(DateTime.UtcNow);

        w.Leave(fifth);
        w.Leave(w.Manager.FindPlayer(1, out Player? first) ? first! : throw new AssertFailedException());

        // EXPLOIT: there is room in the fuller phase now, and zoning or logging out is no way to change phase.
        Assert.AreSame(two, w.Arrive(5).Playfield);
    }

    [TestMethod]
    public void Who_arrives_goes_to_their_team_and_a_raid_goes_over_every_limit()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player leader = w.Enter(1, two), member = w.Enter(2, one);
        w.Team(leader, member);
        for (int id = 10; id < 14; id++)
            w.Enter(id, two);
        Assert.AreEqual(5, w.In(two));
        Assert.AreEqual(one.Identity.Instance, w.Phases.Route(Place, 77), "full for anybody else");
        Assert.AreEqual(two.Identity.Instance, w.Phases.Route(Place, 2), "but not for the team");

        w.Enter(14, two);
        // Six there: At and TeamRoom together.
        Assert.AreEqual(one.Identity.Instance, w.Phases.Route(Place, 2), "until there is no room for the team either");

        Assert.IsTrue(w.Manager.Teams.ConvertToRaid(leader));
        Assert.AreEqual(two.Identity.Instance, w.Phases.Route(Place, 2), "a raid is never split");
    }

    [TestMethod]
    public void A_team_is_brought_together_even_where_the_place_differs_a_little_later()
    {
        // The boss there is only one of over all phases stands in theirs, and would be gone before their eyes.
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        // Before anyone is in phase 1, or it might come there.
        w.Until(() => { Warm(two); return BossIn(two) != null; }, "the boss is in phase 2");
        Player leader = w.Enter(1, one), member = w.Enter(2, two);
        w.Team(leader, member);
        LongFree(member);
        w.Seconds(10);
        Assert.IsTrue(w.IsIn(member, two), "it is given time to be the same");
        StringAssert.Contains(string.Join("\n", w.Phases.Describe(Place)), "it is not the same there (" + Boss + ")");

        w.Seconds(20, () => w.IsIn(member, one));
        Assert.IsTrue(w.IsIn(member, one), string.Join("\n", w.Phases.Describe(Place)));
    }

    [TestMethod]
    public void Teaming_up_brings_you_to_your_team_but_not_as_often_as_you_like()
    {
        using var w = new PlayfieldPhaseRig(Same());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player leader = w.Enter(1, one), member = w.Enter(2, two);
        Player other = w.Enter(3, two);

        void TeamUp(Player with, Player who)
        {
            w.Team(with, who);
            LongFree(who);
        }

        TeamUp(leader, member);
        w.Seconds(15, () => w.IsIn(member, one));
        Assert.IsTrue(w.IsIn(member, one), "joined the team: " + string.Join("\n", w.Phases.Describe(Place)));
        Assert.IsTrue(w.IsIn(leader, one), "the leader stays where they are");

        LeaveTeam(w, member);
        TeamUp(other, member);
        w.Seconds(15, () => w.IsIn(member, two));
        Assert.IsTrue(w.IsIn(member, two), "a second time");

        LeaveTeam(w, member);
        TeamUp(leader, member);
        w.Seconds(8);
        Assert.IsTrue(w.IsIn(member, two), "EXPLOIT: the third time in ten minutes they stay where they are");
    }

    [TestMethod]
    public void A_phase_that_is_hardly_used_closes_and_its_players_go_back()
    {
        using var w = new PlayfieldPhaseRig(Same());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player stays = w.Enter(1, one), moved = w.Enter(2, two);
        DateTime now = DateTime.UtcNow;
        w.Phases.Tick(now);
        w.Phases.Tick(now + PhaseService.QuietFor + TimeSpan.FromSeconds(1));
        Assert.IsFalse(Closing(w), "quiet, but too young");
        // The players are free, and a clear place is waiting; only the time is missing.
        now = DateTime.UtcNow - PhaseService.OldEnough;
        using var old = new PlayfieldPhaseRig(Same());
        Playfield first = old.Phase(1), second = old.Phase(2);
        Player here = old.Enter(1, first), there = old.Enter(2, second);
        old.Phases.Tick(now);
        old.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(Closing(old));
        Assert.AreEqual(first.Identity.Instance, old.Phases.Route(Place, 77), "nobody is sent to a phase that closes");

        old.Seconds(15, () => old.IsIn(there, first));
        Assert.IsTrue(old.IsIn(there, first), string.Join("\n", old.Phases.Describe(Place)));
        Assert.IsTrue(old.IsIn(here, first));
        old.Phases.Tick(DateTime.UtcNow);
        Assert.IsFalse(old.Phases.Keeps(second), "the empty phase may be unloaded");
        Assert.IsTrue(w.IsIn(stays, one) && w.IsIn(moved, two));
    }

    [TestMethod]
    public void A_phase_that_closes_opens_again_when_it_is_needed()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        w.Enter(1, one);
        w.Phases.Tick(DateTime.UtcNow - PhaseService.OldEnough);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(Closing(w));
        for (int id = 2; id <= 4; id++)
            w.Arrive(id);
        Assert.AreEqual(4, w.In(one));

        Assert.AreSame(two, w.Arrive(5).Playfield);
        Assert.IsFalse(Closing(w));
    }

    [TestMethod]
    public void Nobody_is_put_next_to_something_that_attacks_them()
    {
        using var w = new PlayfieldPhaseRig(Same());
        Playfield one = w.Phase(1), two = w.Phase(2);
        w.Enter(1, one);
        Player moved = w.Enter(2, two);
        NpcCharacter? hostile = OnTick(one, () => one.GetRequiredService<IGameData>().TryResolveMobTemplate("CYGA", 70, out var template)
            ? one.GetRequiredService<SpawnService>().SpawnMob(template, one.SnapFeetToFloor(new Vector3(Quiet.x + 15, Quiet.y, Quiet.z)), level: 70, attachDefaultBrain: false)
            : null);
        if (hostile == null)
            Assert.Inconclusive("The runtime GameData lacks the monster.");
        w.Phases.Tick(DateTime.UtcNow - PhaseService.OldEnough);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(Closing(w));

        w.Seconds(7);
        Assert.IsTrue(w.IsIn(moved, two), "it waits");

        OnTick(one, () => one.GetRequiredService<SpawnService>().DespawnNpc(hostile));
        w.Seconds(8, () => w.IsIn(moved, one));
        Assert.IsTrue(w.IsIn(moved, one), "until the place is clear");
    }

    [TestMethod]
    public void Too_many_are_thinned_out_the_last_to_come_first_and_teams_stay_whole()
    {
        using var w = new PlayfieldPhaseRig(Same());
        Playfield one = w.Phase(1);
        Player[] early = [.. Enumerable.Range(1, 3).Select(id => w.Enter(id, one))];
        w.Phases.Tick(DateTime.UtcNow.AddMinutes(-5));
        Player[] late = [.. Enumerable.Range(4, 5).Select(id => w.Enter(id, one))];
        w.Team(late[0], late[1]);
        // Eight where four belong and two more may come for their team.
        Playfield two = w.Phase(2);
        w.Seconds(20, () => w.In(two) >= 4);
        w.Seconds(3);

        Assert.IsTrue(early.Count(player => w.IsIn(player, one)) >= 2, "who was here first stays as long as anybody can");
        Assert.IsTrue(late[2..].All(player => w.IsIn(player, two)), "the last to come go first");
        Assert.AreSame(late[0].Playfield, late[1].Playfield, "the team is together");
        Assert.AreEqual(8, w.In(one) + w.In(two));
    }

    [TestMethod]
    public void Staff_see_the_phases_and_can_go_to_one()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player staff = w.Enter(1, one);
        IReadOnlyList<string> lines = w.Phases.Describe(Place);
        Assert.AreEqual(3, lines.Count, string.Join("\n", lines));

        string? Go(int number) => OnTick(staff.Playfield!, () => w.Phases.MoveStaff(staff, number));
        Assert.IsNotNull(Go(1), "here already");
        Assert.IsNotNull(Go(3), "no such phase");
        Assert.IsNull(Go(2));
        w.Until(() => w.IsIn(staff, two), "there");
    }

    [TestMethod]
    public void A_boss_with_a_long_respawn_is_in_one_phase_and_its_death_counts_in_both()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1);
        Warm(one);
        w.Until(() => BossIn(one) != null, "the boss is there");
        Playfield two = w.Phase(2);
        for (int i = 0; i < 20; i++)
        {
            Warm(one, two);
            System.Threading.Thread.Sleep(250);
        }

        Assert.IsTrue(MonstersIn(two) > 5, "the other phase has its own monsters");
        Assert.IsNull(BossIn(two), "EXPLOIT: a phase more is not a boss more");

        NpcCharacter boss = BossIn(one)!;
        OnTick(one, () => boss.OnDeath());
        for (int i = 0; i < 20; i++)
        {
            Warm(one, two);
            System.Threading.Thread.Sleep(250);
        }

        Assert.IsNull(BossIn(one), "killed");
        Assert.IsNull(BossIn(two), "EXPLOIT: nor is it waiting next door");
        // Neither is it when the phases are gone and built again.
        two.Dispose();
        w.NoErrors();
    }

    [TestMethod]
    public void A_boss_whose_phase_goes_away_is_there_for_the_other()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield two = w.Phase(2);
        Warm(two);
        w.Until(() => { Warm(two); return BossIn(two) != null; }, "the boss is in phase 2");
        Playfield one = w.Phase(1);
        Warm(one);
        System.Threading.Thread.Sleep(1500);
        Assert.IsNull(BossIn(one));

        two.Dispose();
        w.Until(() => { Warm(one); return BossIn(one) != null; }, "and then in the other");
    }

    [TestMethod]
    public void What_seldom_comes_back_is_shared_however_short_its_timer()
    {
        // EXPLOIT: ten minutes and one percent is a boss every seventeen hours, and a new phase had it for certain.
        using var w = new PlayfieldPhaseRig(Four(), spawns =>
        {
            foreach (PlayfieldSpawnEntry entry in spawns.Spawns.Where(entry => entry.HashText == Boss))
                (entry.RespawnTime, entry.RespawnChance) = (600, 1);
        });
        Playfield one = w.Phase(1);
        w.Until(() => { Warm(one); return BossIn(one) != null; }, "the boss is there");
        OnTick(one, () => BossIn(one)!.OnDeath());
        for (int build = 0; build < 2; build++)
        {
            Playfield two = w.Phase(2);
            for (int i = 0; i < 14; i++)
            {
                Warm(one, two);
                System.Threading.Thread.Sleep(250);
            }

            Assert.IsTrue(MonstersIn(two) > 5);
            Assert.IsNull(BossIn(two));
            foreach (Playfield phase in new[] { one, two })
            {
                HashSpawnPoint[] points = [.. (IEnumerable<HashSpawnPoint>)typeof(HashSpawnSystem)
                    .GetField("_allPoints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(phase.GetRequiredService<HashSpawnSystem>())!];
                Assert.IsTrue(points.Any(point => point.RespawnChance == 1) && points.Where(point => point.RespawnChance == 1)
                    .All(point => point.SharedKey != null), "EXPLOIT: or every phase has its own throw of the dice for it");
                Assert.IsTrue(points.Any(point => point.SharedKey == null), "and the common ones are everywhere");
            }

            w.Unload(two);
        }
    }

    [TestMethod]
    public void A_further_phase_needs_luck_for_what_needs_luck()
    {
        // Nothing is shared here: every point comes back one time in a hundred.
        using var w = new PlayfieldPhaseRig(new PlayfieldSplitRule { At = 4, Max = 2, SharedRespawnSeconds = 0 }, spawns =>
        {
            foreach (PlayfieldSpawnEntry entry in spawns.Spawns)
                entry.RespawnChance = 1;
        });
        Playfield one = w.Phase(1), two = w.Phase(2);
        for (int i = 0; i < 20; i++)
        {
            Warm(one, two);
            System.Threading.Thread.Sleep(250);
        }

        Assert.IsTrue(MonstersIn(one) > 10, "the playfield itself is populated at its first load, as ever: " + MonstersIn(one));
        Assert.IsTrue(MonstersIn(two) < MonstersIn(one) / 3, "EXPLOIT: a phase that is built again and again is not: " + MonstersIn(two));
    }

    [TestMethod]
    public void Two_phases_that_load_at_the_same_time_know_of_each_other()
    {
        // After a zone swap the players of both log in at once: phase 1 was being built when phase 2 looked for it.
        using var w = new PlayfieldPhaseRig(Four());
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Call(string name, params object[] with) => typeof(PlayfieldManager).GetMethod(name, hidden)!.Invoke(w.Manager, with);
        var one = (Playfield)Call("ConstructPlayfield", Place)!;
        Playfield two = w.Phase(2);
        Assert.AreSame(one, Call("Publish", Place, one));

        for (int i = 0; i < 24; i++)
        {
            Warm(one, two);
            System.Threading.Thread.Sleep(250);
        }

        Assert.IsTrue(BossIn(one) != null ^ BossIn(two) != null, "EXPLOIT: one boss, not two and not none");
    }

    [TestMethod]
    public void Nobody_keeps_a_boss_by_refusing_to_leave_a_phase_that_closes()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield two = w.Phase(2);
        w.Until(() => { Warm(two); return BossIn(two) != null; }, "the boss is in phase 2");
        Playfield one = w.Phase(1);
        Player stays = w.Enter(1, two), helper = w.Enter(2, two);
        OnTick(two, () => two.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>().Handle(stays,
            new TradeMessage { Identity = stays.Identity, Target = helper.Identity, Action = TradeAction.Open }));
        DateTime closes = DateTime.UtcNow - PhaseService.ClosingTime;
        w.Phases.Tick(closes - PhaseService.OldEnough);
        w.Phases.Tick(closes);
        Assert.IsTrue(Closing(w));
        Warm(one, two);
        System.Threading.Thread.Sleep(1000);
        Assert.IsNotNull(BossIn(two), "for a while it stays");

        w.Phases.Tick(DateTime.UtcNow);

        w.Until(() => { Warm(one, two); return BossIn(one) != null; }, "then it is where the others are");
        Assert.IsNull(BossIn(two));
        Assert.IsTrue(w.IsIn(stays, two), "the trade was not cut short");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Zoning_to_your_team_is_a_team_move_too(bool throughAnotherThatSplits)
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player here = w.Enter(1, one), there = w.Enter(2, two);
        Player hops = w.Enter(3, one);
        w.Phases.Tick(DateTime.UtcNow);

        Player Again(Player leader)
        {
            if (w.Manager.Teams.GetTeam(hops) != null)
                LeaveTeam(w, hops);
            w.Team(leader, hops);
            if (throughAnotherThatSplits)
            {
                // EXPLOIT: only the last playfield was remembered, so a step into another one made them new here.
                Playfield elsewhere = w.Manager.GetOrCreate(Elsewhere), from = hops.Playfield!;
                OnTick(from, () => from.GetRequiredService<DynelRegistry>().UnregisterExact(hops));
                hops.Playfield = elsewhere;
                OnTick(elsewhere, () => elsewhere.GetRequiredService<DynelRegistry>().Register(hops));
                w.Phases.Tick(DateTime.UtcNow);
                OnTick(elsewhere, () => elsewhere.GetRequiredService<DynelRegistry>().UnregisterExact(hops));
                hops.Playfield = from;
                OnTick(from, () => from.GetRequiredService<DynelRegistry>().Register(hops));
            }

            // Out to another playfield and back: what the server asks for somebody who is on none of its phases.
            using PlayfieldAdmission admission = w.Manager.AcquirePlayfield(Place, 3);
            using (PlayfieldAdmission again = w.Manager.AcquirePlayfield(Place, 3))
                Assert.AreSame(admission.Playfield, again.Playfield, "asked twice, counted once");
            if (!ReferenceEquals(hops.Playfield, admission.Playfield))
                w.Move(admission.Playfield, hops);
            w.Phases.Tick(DateTime.UtcNow);
            return hops;
        }

        Assert.AreSame(two, Again(there).Playfield);
        Assert.AreSame(one, Again(here).Playfield);
        Assert.AreSame(one, Again(there).Playfield, "EXPLOIT: the third time in ten minutes they come back to where they were");
    }

    [TestMethod]
    public void A_summon_to_the_other_phase_is_a_team_move_too()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player caster = w.Enter(1, two), member = w.Enter(2, one);
        w.Team(caster, member);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.IsTrue(w.Phases.AllowSummon(caster, two), "within the phase there is nothing to count");
        Assert.IsTrue(w.Phases.AllowSummon(member, two));
        Assert.IsTrue(w.Phases.AllowSummon(member, two));
        Assert.IsFalse(w.Phases.AllowSummon(member, two), "EXPLOIT: a caster in each phase is a door between them");

        // And as the nano does it: nobody moves, and the caster is told.
        OnTick(two, () => Assert.IsTrue(ZoneEngine_New.Core.Teams.SummonService.SummonTeam(caster)));
        w.Until(() => w.SessionOf(caster).Sent.OfType<ChatTextMessage>().Any(line => line.Text.Contains("can't be brought")), "the caster is told");
        Assert.IsTrue(w.IsIn(member, one));

        Player fighter = w.Enter(3, one);
        OnTick(one, fighter.NotePlayerFight);
        Assert.IsFalse(w.Phases.AllowSummon(fighter, two), "EXPLOIT: nor is it the way out of a fight with a player");
    }

    [TestMethod]
    public void Shops_remember_their_goods_before_the_playfield_splits()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1);
        Assert.IsTrue(w.Phases.IsOnlyPhase(one));
        Assert.IsTrue(w.Phases.MaySplit(one), "EXPLOIT: or the first further phase rolls goods of its own");
    }

    [TestMethod]
    public void A_boss_nobody_is_near_is_there_for_whoever_comes_in_any_phase()
    {
        using var w = new PlayfieldPhaseRig(Four());
        Playfield one = w.Phase(1), two = w.Phase(2);
        SleepAfter(one, 2);
        Warm(one);
        w.Until(() => { Warm(one); return BossIn(one) != null; }, "the boss is in phase 1");
        w.Until(() => BossIn(one) == null, "everyone left: it sleeps");

        w.Until(() => { Warm(two); return BossIn(two) != null; }, "somebody comes in phase 2");
        for (int i = 0; i < 12; i++)
        {
            Warm(one, two);
            System.Threading.Thread.Sleep(250);
        }

        Assert.IsNull(BossIn(one), "EXPLOIT: and while it is there it is not here");
        Assert.IsNotNull(BossIn(two));
    }

    static void Warm(params Playfield[] playfields)
    {
        foreach (Playfield playfield in playfields)
            OnTick(playfield, () => playfield.GetRequiredService<PlayfieldLocality>().WarmFor(NearBoss, 5));
    }

    static NpcCharacter? BossIn(Playfield playfield)
        => OnTick(playfield, () => playfield.GetRequiredService<DynelRegistry>().Dynels().OfType<NpcCharacter>()
            .FirstOrDefault(npc => npc.Name == "Commander Jocasta" && !npc.IsDead));

    static int MonstersIn(Playfield playfield)
        => OnTick(playfield, () => playfield.GetRequiredService<DynelRegistry>().Dynels().OfType<NpcCharacter>().Count());

    static bool Closing(PlayfieldPhaseRig w) => w.Phases.Describe(Place).Any(line => line.Contains("closing", StringComparison.Ordinal));

    static void LeaveTeam(PlayfieldPhaseRig w, Player player)
    {
        w.Manager.Teams.TryHandle(player, new CharacterActionMessage { Identity = player.Identity, Action = CharacterActionType.LeaveTeam });
        Assert.IsNull(w.Manager.Teams.GetTeam(player), "left the team");
    }
}
