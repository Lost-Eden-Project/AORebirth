namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Playfield.Phases;

using Vector3 = AORebirth.Core.Vector.Vector3;

using static ZoneEngine_New.Tests.PlayfieldPhaseRig;

/// <summary>
/// Nobody gets a boss a second time by changing phase, and nobody is moved to where the place around them looks different,
/// in the Condemned Subway: a dungeon of many rooms, its bosses back within ten minutes and so in every phase.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlayfieldPhaseKillTests
{
    const int Subway = 127;

    /// <summary>One of a kind, far from the entrance.</summary>
    const string SubwayBoss = "MENI";

    static HashSpawnPoint[] Points(Playfield playfield) => [.. (IEnumerable<HashSpawnPoint>)typeof(HashSpawnSystem)
        .GetField("_allPoints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(playfield.GetRequiredService<HashSpawnSystem>())!];

    static HashSpawnPoint Boss(Playfield playfield) => OnTick(playfield, () => Points(playfield).Single(point => point.HashText == SubwayBoss));

    static NpcCharacter? Standing(Playfield playfield, HashSpawnPoint point)
        => OnTick(playfield, () => point.MembersSnapshot().OfType<NpcCharacter>().FirstOrDefault(npc => !npc.IsDead));

    static NpcCharacter Wake(PlayfieldPhaseRig w, Playfield playfield, HashSpawnPoint point)
    {
        w.Until(() =>
        {
            OnTick(playfield, () => playfield.GetRequiredService<PlayfieldLocality>().WarmFor(point.Sites[0].Centre, 20));
            return Standing(playfield, point) != null;
        }, point.HashText + " stands");
        return Standing(playfield, point)!;
    }

    /// <summary>The killer does a little of the damage, and it dies; what it leaves is gone.</summary>
    static void Kill(PlayfieldPhaseRig w, Playfield playfield, HashSpawnPoint point, Player? killer)
    {
        NpcCharacter npc = Wake(w, playfield, point);
        OnTick(playfield, () =>
        {
            if (killer != null)
                npc.ApplyDamage(killer, 5, HitType.Normal);
            npc.OnDeath();
        });
        w.Until(() => OnTick(playfield, () => point.MemberCount == 0), "it is remains now");
        OnTick(playfield, () =>
        {
            foreach (Corpse corpse in playfield.GetRequiredService<DynelRegistry>().Dynels().OfType<Corpse>().ToArray())
                playfield.GetRequiredService<SpawnService>().DespawnCorpse(corpse);
        });
    }

    static bool IsDeadFor(Playfield playfield, HashSpawnPoint point) => OnTick(playfield,
        () => point is { MemberCount: 0, State: HashSpawnState.Dead } && point.NextSpawnTime > DateTime.UtcNow.AddMinutes(1));

    static bool IsClosing(PlayfieldPhaseRig w, int place) => w.Phases.Describe(place).Any(line => line.Contains("closing", StringComparison.Ordinal));

    static double TeamMovesLeft(PlayfieldPhaseRig w, int characterId) => (double)typeof(PhaseService)
        .GetMethod("TeamMovesLeft", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .Invoke(w.Phases, [characterId, DateTime.UtcNow])!;

    static Dictionary<string, DateTime> KillsOf(PlayfieldPhaseRig w, int place, Player player)
    {
        var kills = new Dictionary<string, DateTime>();
        w.Phases.CollectKills([player], place, kills);
        return kills;
    }

    /// <summary>Kills the boss there with a teammate who only watches, and logs in again at the entrance.</summary>
    static (Player Killer, Player Healer) KillAndComeBack(PlayfieldPhaseRig w, Playfield one)
    {
        HashSpawnPoint boss = Boss(one);
        Vector3 beside = boss.Sites[0].Centre, entrance = Entrance(Subway);
        Wake(w, one, boss);
        Player killer = w.Enter(1, one, beside), healer = w.Enter(2, one, beside);
        w.Team(killer, healer);
        Kill(w, one, boss, killer);
        w.Leave(killer);
        w.Leave(healer);
        killer = w.Enter(1, one, entrance);
        healer = w.Enter(2, one, entrance);
        foreach (Player player in new[] { killer, healer })
            w.Manager.Teams.TryHandle(player, new CharacterActionMessage { Identity = player.Identity, Action = CharacterActionType.LeaveTeam });
        var seen = new Dictionary<string, DateTime>();
        OnTick(one, () => one.GetRequiredService<HashSpawnSystem>().CollectAround([killer, healer], seen));
        Assert.IsFalse(seen.ContainsKey(boss.Key!), "it is nowhere near them");
        return (killer, healer);
    }

    [TestMethod]
    public void A_boss_is_dead_wherever_those_who_killed_it_go()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        Wake(w, two, there);
        (_, Player healer) = KillAndComeBack(w, one);
        Assert.IsNotNull(Wake(w, two, there));

        w.Move(two, healer);
        Assert.IsTrue(IsDeadFor(two, there), "EXPLOIT: a second phase is not a second boss, for whoever healed them either");
    }

    [TestMethod]
    public void Somebody_who_had_no_part_in_it_takes_no_boss_from_anyone()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        KillAndComeBack(w, one);
        Player stranger = w.Enter(3, one, Entrance(Subway));
        Wake(w, two, there);
        w.Move(two, stranger);
        Assert.IsFalse(IsDeadFor(two, there));
    }

    [TestMethod]
    public void Nobody_is_brought_to_a_boss_they_killed_while_somebody_is_at_it()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        NpcCharacter alive = Wake(w, two, there);
        Player leader = w.Enter(5, two, there.Sites[0].Centre);
        (Player killer, _) = KillAndComeBack(w, one);
        w.Phases.Tick(DateTime.UtcNow);

        // Joining them, being summoned by them and zoning to them are all the same door.
        w.Team(leader, killer);
        LongFree(killer);
        Assert.IsFalse(w.Phases.AllowSummon(killer, two), "EXPLOIT: a summon");
        w.Seconds(24);
        Assert.IsTrue(w.IsIn(killer, one), "EXPLOIT: a team move, however long it waits");
        Assert.AreSame(alive, Standing(two, there));
        Assert.IsTrue(w.SessionOf(killer).Sent.OfType<ChatTextMessage>().Any(line => line.Text.Contains("can still be killed where your team is")), "they are told");
        // Out to another playfield, still in the team, and back in.
        OnTick(one, () => one.GetRequiredService<DynelRegistry>().UnregisterExact(killer));
        killer.Playfield = null;
        Assert.IsTrue(w.Manager.Teams.AreTeammates(leader, killer));
        Assert.AreEqual(one.Identity.Instance, w.Phases.Route(Subway, 1), "EXPLOIT: zoning out and in");
        killer.Playfield = one;
        OnTick(one, () => one.GetRequiredService<DynelRegistry>().Register(killer));

        // Dead there as well: there is nothing left to gain.
        Kill(w, two, there, null);
        LongFree(killer);
        w.Seconds(20, () => w.IsIn(killer, two));
        Assert.IsTrue(w.IsIn(killer, two), string.Join("\n", w.Phases.Describe(Subway)));
    }

    [TestMethod]
    public void A_boss_killed_in_a_phase_that_is_gone_is_dead_in_the_one_that_stays()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint here = Boss(one), there = Boss(two);
        Wake(w, two, there);
        Player killer = w.Enter(1, two, there.Sites[0].Centre);
        Kill(w, two, there, killer);
        w.Leave(killer);
        w.Unload(two);

        Wake(w, one, here);
        w.Enter(3, one, Entrance(Subway));
        Assert.IsFalse(IsDeadFor(one, here), "somebody else comes");
        w.Enter(1, one, Entrance(Subway));
        Assert.IsTrue(IsDeadFor(one, here), "EXPLOIT: logging out until the phase is gone");
    }

    [TestMethod]
    public void What_is_back_before_its_time_counts_as_new()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1);
        HashSpawnPoint boss = Boss(one);
        Wake(w, one, boss);
        Player killer = w.Enter(1, one, boss.Sites[0].Centre);
        Kill(w, one, boss, killer);
        var kills = new Dictionary<string, DateTime>();
        w.Phases.CollectKills([killer], Subway, kills);
        CollectionAssert.AreEquivalent(new[] { boss.Key }, kills.Keys);

        OnTick(one, () => boss.NextSpawnTime = DateTime.UtcNow);
        NpcCharacter again = Wake(w, one, boss);
        OnTick(one, () => Assert.IsTrue(one.GetRequiredService<HashSpawnSystem>().TryRespawnNow(again)));
        kills.Clear();
        w.Phases.CollectKills([killer], Subway, kills);
        Assert.AreEqual(0, kills.Count);
    }

    /// <summary>Indoors the whole playfield is near for an NPC that looks for enemies; for what players see, rooms count.</summary>
    [TestMethod]
    public void In_a_dungeon_what_was_killed_in_a_room_is_dead_there_though_somebody_is_in_another()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint here = Boss(one), there = Boss(two);
        Wake(w, two, there);
        Wake(w, one, here);
        w.Enter(4, two, Entrance(Subway));
        Player player = w.Enter(1, one, here.Sites[0].Centre);
        // Nobody's kill, only seen.
        Kill(w, one, here, null);
        Assert.IsNotNull(Wake(w, two, there));
        w.Move(two, player);
        Assert.IsTrue(IsDeadFor(two, there));
    }

    [TestMethod]
    public void Nobody_is_merged_to_where_the_place_looks_different_until_the_phase_is_late()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        // Somebody stands beside a monster that was killed in the phase they are to go to.
        HashSpawnPoint here = Boss(one), there = Boss(two);
        Wake(w, one, here);
        Wake(w, two, there);
        Kill(w, one, here, null);
        w.Enter(4, one, Entrance(Subway));
        Player player = w.Enter(1, two, there.Sites[0].Centre);
        // Nor is there anything hostile left near it, which would keep them away for itself.
        OnTick(one, () =>
        {
            foreach (NpcCharacter npc in one.GetRequiredService<DynelRegistry>().Dynels().OfType<NpcCharacter>().ToArray())
                if (Math.Abs(npc.Position.x - player.Position.x) < 60 && Math.Abs(npc.Position.z - player.Position.z) < 60)
                    one.GetRequiredService<SpawnService>().DespawnNpc(npc);
        });
        LongFree(player);
        DateTime closed = DateTime.UtcNow - PhaseService.ClosingTime + TimeSpan.FromSeconds(16);
        w.Phases.Tick(closed - PhaseService.OldEnough);
        w.Phases.Tick(closed);

        w.Seconds(10);
        Assert.IsTrue(w.IsIn(player, two), "what stands before them would be gone");
        StringAssert.Contains(string.Join("\n", w.Phases.Describe(Subway)), "it is not the same there");

        w.Seconds(25, () => w.IsIn(player, one));
        Assert.IsTrue(w.IsIn(player, one), "but a phase does close: " + string.Join("\n", w.Phases.Describe(Subway)));
    }

    [TestMethod]
    public void A_boss_that_is_dead_there_too_but_back_sooner_is_a_second_boss()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        Kill(w, two, there, null);
        OnTick(two, () => there.NextSpawnTime = DateTime.UtcNow.AddSeconds(100));
        // Somebody waits for it there, so that it can't be put off.
        Player leader = w.Enter(5, two, there.Sites[0].Centre);
        (Player killer, _) = KillAndComeBack(w, one);
        w.Team(leader, killer);
        LongFree(killer);
        w.Seconds(25);
        Assert.IsTrue(w.IsIn(killer, one), "EXPLOIT: a hundred seconds later it is there again");

        // At the same time as theirs it is no second one.
        OnTick(two, () => there.NextSpawnTime = KillsOf(w, Subway, killer).Values.Single());
        w.Seconds(12, () => w.IsIn(killer, two));
        Assert.IsTrue(w.IsIn(killer, two), string.Join("\n", w.Phases.Describe(Subway)));
    }

    /// <summary>Uklesh the Frozen's death brings Khalum, and his Aztur the Immortal. Neither has a spawn of his own.</summary>
    [TestMethod]
    public void Whom_a_boss_brings_with_its_death_is_killed_once_as_well()
    {
        const int Temple = 1931;
        using var w = Listed(Temple);
        w.Level = 10;
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint here = OnTick(one, () => Points(one).Single(point => point.HashText == "UKTH")),
            there = OnTick(two, () => Points(two).Single(point => point.HashText == "UKTH"));

        NpcCharacter Called(Playfield playfield, string hash)
        {
            NpcCharacter? npc = null;
            w.Until(() => (npc = OnTick(playfield, () => playfield.GetRequiredService<DynelRegistry>().Dynels().OfType<NpcCharacter>()
                .FirstOrDefault(other => !other.IsDead && other.MobTemplate?.Hash == hash))) != null, hash + " comes");
            return npc!;
        }

        Wake(w, one, here);
        Player player = w.Enter(1, one, here.Sites[0].Centre);
        Kill(w, one, here, null);
        NpcCharacter khalum = Called(one, "KHAL");
        Assert.AreEqual(0, KillsOf(w, Temple, player).Count, "they had no part in the first");
        OnTick(one, () =>
        {
            khalum.ApplyDamage(player, 5, HitType.Normal);
            khalum.OnDeath();
        });
        NpcCharacter aztur = Called(one, "THTE");
        CollectionAssert.AreEquivalent(new[] { here.Key }, KillsOf(w, Temple, player).Keys, "EXPLOIT: the second counts as the first");
        OnTick(one, () => aztur.DespawnAsDeath());
        w.Leave(player);
        player = w.Enter(1, one, Entrance(Temple));

        // The team has kept Khalum for them.
        Kill(w, two, there, null);
        khalum = Called(two, "KHAL");
        Player leader = w.Enter(5, two, Entrance(Temple));
        w.Team(leader, player);
        LongFree(player);
        w.Seconds(25);
        Assert.IsTrue(w.IsIn(player, one), "EXPLOIT: he can be killed again there");

        OnTick(two, () => two.GetRequiredService<SpawnService>().DespawnNpc(khalum));
        w.Seconds(12, () => w.IsIn(player, two));
        Assert.IsTrue(w.IsIn(player, two), string.Join("\n", w.Phases.Describe(Temple)));
    }

    [TestMethod]
    public void Zoning_out_of_a_phase_that_closes_does_not_lead_to_a_boss_they_killed()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint here = Boss(one);
        Wake(w, one, here);
        w.Enter(5, one, here.Sites[0].Centre);
        (Player killer, Player healer) = KillAndComeBack(w, two);
        DateTime now = DateTime.UtcNow;
        w.Phases.Tick(now - PhaseService.OldEnough);
        w.Phases.Tick(now);
        Assert.IsTrue(IsClosing(w, Subway));

        w.Leave(killer);
        w.Phases.Tick(DateTime.UtcNow);
        Assert.AreEqual(two.Identity.Instance, w.Phases.Route(Subway, 1), "EXPLOIT: somebody is at it where everyone else goes");
        Assert.AreEqual(one.Identity.Instance, w.Phases.Route(Subway, 77), "whoever did not kill it goes there");
        Assert.IsTrue(w.IsIn(healer, two));
    }

    [TestMethod]
    public void What_they_killed_is_dead_there_before_they_go_so_nobody_can_step_up_to_it_meanwhile()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        Wake(w, two, there);
        Player leader = w.Enter(5, two, Entrance(Subway));
        (Player killer, _) = KillAndComeBack(w, one);
        w.Team(leader, killer);
        LongFree(killer);
        bool before = false;
        w.Seconds(30, () =>
        {
            if (!before && w.IsIn(killer, one) && IsDeadFor(two, there) && w.IsIn(killer, one))
            {
                before = true;
                w.Enter(9, two, there.Sites[0].Centre);
            }

            return w.IsIn(killer, two);
        });
        Assert.IsTrue(w.IsIn(killer, two), string.Join("\n", w.Phases.Describe(Subway)));
        Assert.IsTrue(before, "EXPLOIT: a friend beside it at the right moment kept it alive");
        Assert.AreEqual(1, TeamMovesLeft(w, 1), 0.2, "one move, counted once");
        Assert.IsTrue(IsDeadFor(two, there));
    }

    [TestMethod]
    public void A_teammate_who_was_not_there_has_killed_nothing()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint here = Boss(one);
        Wake(w, one, here);
        Player killer = w.Enter(1, one, here.Sites[0].Centre), elsewhere = w.Enter(2, two, Entrance(Subway));
        w.Team(killer, elsewhere);
        Kill(w, one, here, killer);
        Assert.AreEqual(1, KillsOf(w, Subway, killer).Count);
        Assert.AreEqual(0, KillsOf(w, Subway, elsewhere).Count, "EXPLOIT: or one team empties every phase of its bosses");
    }

    [TestMethod]
    public void A_new_phase_with_an_old_number_is_another_phase()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        Wake(w, two, there);
        Player killer = w.Enter(1, two, there.Sites[0].Centre);
        Kill(w, two, there, killer);
        w.Leave(killer);
        w.Unload(two);
        w.Phases.Tick(DateTime.UtcNow);

        Playfield again = w.Phase(2);
        HashSpawnPoint back = Boss(again);
        Wake(w, again, back);
        w.Enter(1, again, Entrance(Subway));
        Assert.IsTrue(IsDeadFor(again, back), "EXPLOIT: the phase is built anew with everything in it");
    }

    [TestMethod]
    public void Whoever_loots_a_boss_has_killed_it()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1);
        HashSpawnPoint here = Boss(one);
        NpcCharacter boss = Wake(w, one, here);
        Player killer = w.Enter(1, one, here.Sites[0].Centre), friend = w.Enter(2, one, here.Sites[0].Centre);
        OnTick(one, () =>
        {
            boss.ApplyDamage(killer, 5, HitType.Normal);
            boss.OnDeath();
        });
        Corpse? corpse = null;
        w.Until(() => (corpse = OnTick(one, () => one.GetRequiredService<DynelRegistry>().Dynels().OfType<Corpse>().FirstOrDefault())) != null, "the remains");
        Assert.AreEqual(0, KillsOf(w, Subway, friend).Count);
        OnTick(one, () =>
        {
            corpse!.ReservedUntilUtc = DateTime.UtcNow;
            Assert.IsTrue(corpse.TryUse(friend));
        });
        CollectionAssert.AreEquivalent(new[] { here.Key }, KillsOf(w, Subway, friend).Keys, "EXPLOIT: loot in one phase, kill in the next");
    }

    [TestMethod]
    public void What_was_despawned_nobody_has_killed()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1);
        HashSpawnPoint here = Boss(one);
        NpcCharacter boss = Wake(w, one, here);
        Player fighter = w.Enter(1, one, here.Sites[0].Centre);
        OnTick(one, () =>
        {
            boss.ApplyDamage(fighter, 5, HitType.Normal);
            boss.DespawnAsDeath();
        });
        Assert.AreEqual(0, KillsOf(w, Subway, fighter).Count);
    }

    [TestMethod]
    public void Calling_a_move_off_after_it_took_the_boss_away_there_costs_the_move()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        HashSpawnPoint there = Boss(two);
        Wake(w, two, there);
        Player leader = w.Enter(5, two, Entrance(Subway));
        (Player killer, _) = KillAndComeBack(w, one);
        w.Team(leader, killer);
        LongFree(killer);
        bool taken = false;
        w.Seconds(30, () =>
        {
            if (taken || !IsDeadFor(two, there))
                return taken;
            w.Manager.Teams.TryHandle(killer, new CharacterActionMessage { Identity = killer.Identity, Action = CharacterActionType.LeaveTeam });
            return taken = true;
        });
        Assert.IsTrue(taken, string.Join("\n", w.Phases.Describe(Subway)));
        Assert.AreEqual(1, TeamMovesLeft(w, 1), 0.2, "EXPLOIT: or they empty the other phases of their bosses without ever going there");
    }

    [TestMethod]
    public void An_older_kill_does_not_shorten_a_later_one()
    {
        using var w = Listed(Subway);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one, Entrance(Subway));
        DateTime later = DateTime.UtcNow.AddMinutes(10);
        w.Phases.NoteKill(one, "boss", later, [1]);
        w.Phases.NoteKill(two, "boss", later.AddMinutes(-3), [1]);
        Assert.AreEqual(later, KillsOf(w, Subway, player)["boss"], "EXPLOIT: by looting what a friend killed earlier");
        w.Phases.NoteKill(two, "boss", later.AddMinutes(3), [1]);
        Assert.AreEqual(later.AddMinutes(3), KillsOf(w, Subway, player)["boss"]);
    }

    [TestMethod]
    public void Where_everything_is_full_nobody_is_sent_to_a_boss_they_killed()
    {
        using var w = new PlayfieldPhaseRig(new PlayfieldSplitRule { At = 2, TeamRoom = 1, Max = 2 });
        Playfield one = w.Phase(1), two = w.Phase(2);
        for (int id = 2; id <= 5; id++)
            w.Enter(id, one);
        w.Enter(6, two);
        w.Enter(7, two);
        foreach (int id in new[] { 1, 8 })
        {
            Player player = w.Enter(id, one);
            w.Phases.Tick(DateTime.UtcNow);
            if (id == 1)
                w.Phases.NoteKill(one, "boss", DateTime.UtcNow.AddMinutes(10), [1]);
            w.Leave(player);
        }

        Assert.AreEqual(two.Identity.Instance, w.Phases.Route(Place, 8), "the least crowded");
        Assert.AreEqual(one.Identity.Instance, w.Phases.Route(Place, 1), "EXPLOIT: somebody may be at it there");
    }
}
