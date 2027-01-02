namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Playfield.Phases;

using static ZoneEngine_New.Tests.PlayfieldPhaseRig;

/// <summary>
/// The move between two phases of a playfield (<see cref="PhaseMove"/>): no loading screen, nothing lost, nothing twice,
/// and no way out of anything.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlayfieldPhaseMoveTests
{
    static readonly PlayfieldSplitRule Rule = new() { At = 50 };

    [TestMethod]
    public void A_moved_player_leaves_one_crowd_and_joins_the_other_without_a_loading_screen()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player moved = w.Enter(1, one), stays = w.Enter(2, one), there = w.Enter(3, two);
        w.Until(() => w.SessionOf(moved).WasShown(stays) && w.SessionOf(stays).WasShown(moved), "the two see each other");
        Assert.IsFalse(w.SessionOf(there).HeardOf(moved), "nobody in the other phase hears of them");
        var position = moved.Position;
        foreach (Player player in new[] { moved, stays, there })
            w.SessionOf(player).Clear();

        w.Move(two, moved);

        Assert.IsTrue(w.SessionOf(moved).LostSightOf(stays), "who stays behind is gone for the one who moved");
        Assert.IsTrue(w.SessionOf(stays).LostSightOf(moved), "and the one who moved for who stays behind");
        Assert.IsTrue(w.SessionOf(moved).WasShown(there), "who is there is shown to the one who came");
        Assert.IsTrue(w.SessionOf(there).WasShown(moved), "and the one who came to who is there");
        Assert.IsFalse(w.SessionOf(moved).Sent.Any(body => body is PlayfieldAnarchyFMessage or N3TeleportMessage or FullCharacterMessage),
            "the client is not told to load anything");
        Assert.AreEqual(position.x, moved.Position.x, 0.01, "nobody is put anywhere else");
        Assert.AreEqual(position.z, moved.Position.z, 0.01);
        Assert.AreEqual(SessionState.InPlay, w.SessionOf(moved).State);
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(moved.Identity, out _)), "nothing of them is left behind");
        Assert.AreEqual(Place, moved.Playfield!.ClientPlayfieldId, "for the client it is the same playfield");
        Assert.AreEqual(Place, moved.Playfield.PlaceId);
    }

    [TestMethod]
    public void A_group_never_loses_sight_of_each_other()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player first = w.Enter(1, one), second = w.Enter(2, one);
        w.Until(() => w.SessionOf(first).WasShown(second) && w.SessionOf(second).WasShown(first), "the two see each other");
        w.SessionOf(first).Clear();
        w.SessionOf(second).Clear();

        w.Move(two, first, second);

        Assert.IsFalse(w.SessionOf(first).HeardOf(second), "no despawn, no second spawn");
        Assert.IsFalse(w.SessionOf(second).HeardOf(first));
        Assert.IsTrue(OnTick(two, () => two.GetRequiredService<PlayfieldLocality>().IsVisibleTo(first, second)), "the server knows they see each other");
        // And it goes on from there: when one leaves, the other is told.
        w.Move(one, first);
        Assert.IsTrue(w.SessionOf(second).LostSightOf(first));
    }

    [TestMethod]
    public void What_the_client_sent_meanwhile_is_done_in_order_where_the_player_went()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one);
        var order = new System.Collections.Concurrent.ConcurrentQueue<(int Number, int Playfield)>();
        void Say(int number) => player.Phase.EnqueueInput(new PlayfieldActionInboundItem
        {
            Action = () => order.Enqueue((number, player.Playfield!.Identity.Instance))
        });

        OnTick(one, () =>
        {
            Say(1);
            Assert.IsNull(w.Begin(two, player));
            for (int i = 2; i <= 20; i++)
                Say(i);
        });
        w.Until(() => order.Count == 20 && w.IsIn(player, two), "everything was done");

        CollectionAssert.AreEqual(Enumerable.Range(1, 20).ToArray(), order.Select(entry => entry.Number).ToArray());
        Assert.AreEqual(one.Identity.Instance, order.First().Playfield, "what was sent before the move is done before it");
        Assert.IsTrue(order.Skip(1).All(entry => entry.Playfield == two.Identity.Instance), "the rest after it");
    }

    [TestMethod]
    public void A_pet_goes_along_and_stays_its_owners()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player owner = w.Enter(1, one), other = w.Enter(2, one);
        NpcCharacter? pet = OnTick(one, () => one.GetRequiredService<PetService>().Summon(owner, "RMM6", 0, 0));
        if (pet == null)
            Assert.Inconclusive("The runtime GameData lacks the pet.");
        w.Until(() => w.SessionOf(other).WasShown(pet), "the pet is seen");
        int health = pet.Stats.GetOrZero(CharacterStat.Health);
        w.SessionOf(owner).Clear();

        w.Move(two, owner);

        Assert.AreSame(two, pet.Playfield);
        Assert.IsFalse(pet.IsPhasing);
        Assert.IsTrue(owner.OwnedPets.All.Contains(pet));
        Assert.AreEqual(health, pet.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsTrue(OnTick(two, () => two.GetRequiredService<DynelRegistry>().TryGet(pet.Identity, out Dynel? there) && ReferenceEquals(there, pet)));
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(pet.Identity, out _)), "one pet, not two");
        Assert.IsTrue(w.SessionOf(other).LostSightOf(pet));
        Assert.IsFalse(w.SessionOf(owner).HeardOf(pet), "its owner never loses sight of it");
    }

    [TestMethod]
    public void Nobody_is_moved_out_of_something()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one), other = w.Enter(2, one);

        void Refused(string expected, Action start, Action stop)
        {
            OnTick(one, start);
            LongFree(player);
            Assert.AreEqual(expected, w.Begin(two, player));
            OnTick(one, stop);
            Assert.AreEqual("was busy a moment ago", w.Begin(two, player), "and not at once after: " + expected);
            LongFree(player);
        }

        Refused("casting", () => player.BeginNanoCast(Cast(w)), () => player.CancelNanoCast());
        Refused("trading", () => OpenTrade(one, player, other), () => one.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>().Cancel(player, "test"));
        Refused("not connected", () => w.SessionOf(player).State = SessionState.Loading, () => w.SessionOf(player).State = SessionState.InPlay);
        Refused("loading", () => player.ZoneReconnectPending = true, () => player.ZoneReconnectPending = false);
        Refused("following someone", () => player.Motor.BeginFollow(other), () => player.Motor.EndFollow());

        // A teleport to a playfield that is still loading must find them where it left them.
        var pending = (System.Collections.Concurrent.ConcurrentDictionary<int, int>)typeof(PlayfieldManager)
            .GetField("_pendingMoveByCharacter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(w.Manager)!;
        Refused("changing playfield", () => pending[1] = 655, () => pending.TryRemove(1, out _));

        // What one of their items brought stands there for them.
        NpcCharacter? called = OnTick(one, () => one.GetRequiredService<ZoneEngine_New.Core.GameData.IGameData>().TryResolveMobTemplate("CYGA", 70, out var template)
            ? one.GetRequiredService<SpawnService>().SpawnMob(template, player.Position, level: 70, attachDefaultBrain: false) : null);
        Assert.IsNotNull(called);
        called.SpawnedOn = player.Identity;
        Assert.AreEqual("has called someone", w.Begin(two, player));
        OnTick(one, () => one.GetRequiredService<SpawnService>().DespawnNpc(called));

        // Who came because of a kill is there for the killers, with or without an end to it.
        NpcCharacter first = SpawnScripted(one, player.Position, null);
        NpcCharacter second = SpawnScripted(one, player.Position, first);
        LongFree(player);
        w.Until(() => OnTick(one, () => one.GetRequiredService<PlayfieldLocality>().IsVisibleTo(second, player)), "they see them");
        OnTick(one, () => first.DespawnAsDeath());
        Assert.AreEqual("has called someone", w.Begin(two, player));
        OnTick(one, () => one.GetRequiredService<SpawnService>().DespawnNpc(second));

        OnTick(one, player.NotePlayerFight);
        LongFree(player);
        Assert.AreEqual("fought a player", w.Begin(two, player), "a fight with a player holds for a minute");
        Assert.AreSame(one, player.Playfield);
    }

    [TestMethod]
    public void Right_after_a_move_players_can_neither_attack_nor_be_attacked_by_players()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield two = w.Phase(2);
        Player moved = w.Enter(1, w.Phase(1)), there = w.Enter(2, two);

        w.Move(two, moved);

        DateTime now = DateTime.UtcNow;
        Assert.IsTrue(moved.InZoneInGrace(now), "monsters leave them alone");
        Assert.IsTrue(moved.Phase.IsSettling(now));
        Assert.IsFalse(CombatRules.CanAttack(there, moved));
        Assert.IsFalse(CombatRules.CanAttack(moved, there));
        // EXPLOIT: the first blow must not open a fight that the other side could not see coming.
        moved.EndZoneInGrace();
        Assert.IsFalse(moved.InZoneInGrace(now), "monsters may answer an attack at once");
        Assert.IsTrue(moved.Phase.IsSettling(now), "players still can't fight");
        Assert.IsFalse(moved.Phase.IsSettling(now + PlayerPhase.SettlingTime), "and then they can");
    }

    [TestMethod]
    public void Remains_come_along_only_when_nobody_else_sees_them()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player winner = w.Enter(1, one);
        Corpse corpse = RemainsOf(w, one, winner);
        int loot = corpse.Loot.Content.Count;
        Assert.IsTrue(loot > 0);
        w.Until(() => w.SessionOf(winner).WasShown(corpse), "the remains are seen");

        // Somebody else stands by: the remains stay, and while they are the winner's so does the winner.
        Player other = w.Enter(2, one);
        w.Until(() => w.SessionOf(other).WasShown(corpse), "the other sees them");
        LongFree(winner);
        Assert.AreEqual("has remains to loot", w.Begin(two, winner));
        Assert.AreSame(one, corpse.Playfield);

        w.Move(two, other);
        w.SessionOf(winner).Clear();
        w.Move(two, winner);

        Assert.AreSame(two, corpse.Playfield);
        Assert.AreEqual(loot, corpse.Loot.Content.Count, "with everything in them");
        Assert.IsTrue(OnTick(two, () => two.GetRequiredService<DynelRegistry>().TryGet(corpse.Identity, out Dynel? there) && ReferenceEquals(there, corpse)));
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(corpse.Identity, out _)), "once, not twice");
        Assert.IsFalse(w.SessionOf(winner).HeardOf(corpse), "the winner never loses sight of them");
        Assert.IsTrue(w.SessionOf(other).WasShown(corpse), "whoever is there sees them now");
    }

    /// <summary>A monster whose spawn point is not shared, by its point, in <paramref name="playfield"/>.</summary>
    static NpcCharacter? At(Playfield playfield, string point) => OnTick(playfield, () => playfield.GetRequiredService<DynelRegistry>()
        .Dynels().OfType<NpcCharacter>().FirstOrDefault(npc => npc.SpawnPointKey == point && !npc.IsDead));

    static HashSpawnPoint[] Points(Playfield playfield) => [.. (IEnumerable<HashSpawnPoint>)typeof(HashSpawnSystem)
        .GetField("_allPoints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(playfield.GetRequiredService<HashSpawnSystem>())!];

    /// <summary>Both phases awake around a common monster of nine minutes' respawn; returns its point and where it stands.</summary>
    static (string Point, Vector3 Near) CommonMonster(PlayfieldPhaseRig w, Playfield one, Playfield two)
    {
        HashSpawnPoint point = Points(one).First(point => point.SharedKey == null && point.RespawnChance == 100 && point.RespawnTimeSeconds is > 60 and < 1800
            && !point.IsStatic);
        Vector3 centre = point.Sites[0].Centre;
        w.Until(() =>
        {
            foreach (Playfield playfield in new[] { one, two })
                OnTick(playfield, () => playfield.GetRequiredService<PlayfieldLocality>().WarmFor(centre, 30));
            return At(one, point.Key!) != null && At(two, point.Key!) != null;
        }, "it stands in both phases");
        return (point.Key!, centre);
    }

    [TestMethod]
    public void What_was_killed_around_a_player_is_dead_where_they_go()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        (string point, Vector3 near) = CommonMonster(w, one, two);
        Player player = w.Enter(1, one, near);
        int others = OnTick(two, () => Points(two).Count(other => other.Key != point && other.MemberCount > 0));
        OnTick(one, () => At(one, point)!.OnDeath());
        w.Until(() => OnTick(one, () => Points(one).Single(other => other.Key == point).MemberCount == 0), "it is remains now");
        DateTime due = OnTick(one, () => Points(one).Single(other => other.Key == point).NextSpawnTime);

        w.Move(two, player);

        Assert.IsNull(At(two, point), "EXPLOIT: the same monster is not there to be killed twice");
        HashSpawnPoint there = Points(two).Single(other => other.Key == point);
        Assert.AreEqual(due, there.NextSpawnTime, "it comes back when it would have");
        Assert.IsTrue(OnTick(two, () => Points(two).Count(other => other.Key != point && other.MemberCount > 0)) >= others, "nothing else is gone");

        // And not before, though the player stands there.
        System.Threading.Thread.Sleep(1500);
        Assert.IsNull(At(two, point));
        OnTick(two, () => there.NextSpawnTime = DateTime.UtcNow);
        w.Until(() => At(two, point) != null, "then it is back");
    }

    [TestMethod]
    public void What_was_killed_elsewhere_does_not_vanish_in_front_of_somebody()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        (string point, Vector3 near) = CommonMonster(w, one, two);
        Player player = w.Enter(1, one, near), there = w.Enter(2, two, near);
        NpcCharacter seen = At(two, point)!;
        // Right after the kill, while the body still falls.
        OnTick(one, () => At(one, point)!.OnDeath());

        w.Move(two, player);
        Assert.AreSame(seen, At(two, point));

        // Nor does somebody who waits for it to come back wait longer.
        OnTick(two, () => seen.OnDeath());
        w.Until(() => OnTick(two, () => Points(two).Single(other => other.Key == point).MemberCount == 0), "it is remains now");
        DateTime due = Points(two).Single(other => other.Key == point).NextSpawnTime;
        w.Until(() => OnTick(one, () => Points(one).Single(other => other.Key == point).MemberCount == 0), "so it is where they come from");
        OnTick(one, () => Points(one).Single(other => other.Key == point).NextSpawnTime = due.AddMinutes(5));
        Player late = w.Enter(3, one, near);
        w.Move(two, late);
        Assert.AreEqual(due, Points(two).Single(other => other.Key == point).NextSpawnTime);
        Assert.IsTrue(w.IsIn(there, two));
    }

    static NpcCharacter SpawnScripted(Playfield playfield, Vector3 at, NpcCharacter? owner) => OnTick(playfield, () =>
    {
        Assert.IsTrue(playfield.GetRequiredService<ZoneEngine_New.Core.GameData.IGameData>().TryResolveMobTemplate("CYGA", 70, out var template));
        NpcCharacter npc = playfield.GetRequiredService<SpawnService>().SpawnMob(template, at, level: 70, spawnSource: SpawnSource.Script, attachDefaultBrain: false);
        npc.ScriptOwner = owner;
        return npc;
    });

    [TestMethod]
    public void Nobody_who_left_alive_counts_as_killed_and_no_scene_is_broken_off()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        (string point, Vector3 near) = CommonMonster(w, one, two);
        Player player = w.Enter(1, one, near);
        // Its script sends it away when its scene is over.
        OnTick(one, () => At(one, point)!.DespawnAsDeath());
        NpcCharacter stays = At(two, point)!;
        w.Move(two, player);
        Assert.AreSame(stays, At(two, point));

        // Back where it was killed; over there it is in the middle of a scene with somebody it called.
        OnTick(two, () => stays.OnDeath());
        w.Until(() => OnTick(two, () => Points(two).Single(other => other.Key == point).MemberCount == 0), "it is remains now");
        OnTick(one, () => Points(one).Single(other => other.Key == point).NextSpawnTime = DateTime.UtcNow);
        w.Until(() => { OnTick(one, () => one.GetRequiredService<PlayfieldLocality>().WarmFor(near, 30)); return At(one, point) != null; }, "it is back in phase 1");
        NpcCharacter talks = At(one, point)!;
        SpawnScripted(one, near, talks);
        w.Move(one, player);
        Assert.AreSame(talks, At(one, point));
    }

    [TestMethod]
    public void What_is_dying_is_dead_too_and_its_killer_waits_for_the_remains()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        (string point, Vector3 near) = CommonMonster(w, one, two);
        Player killer = w.Enter(1, one, near), other = w.Enter(2, one, near);
        NpcCharacter falls = At(one, point)!;
        LongFree(killer, other);
        OnTick(one, () =>
        {
            ((KillRewardResolver)typeof(Character).GetField("_killRewards", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(falls)!).Record(killer.Identity, 100);
            falls.OnDeath(killer);
            Assert.AreEqual("has remains to loot", w.Begin(two, killer));
            LongFree(other);
            Assert.IsNull(w.Begin(two, other));
        });
        w.Until(() => w.IsIn(other, two), "who has nothing to do with it goes");
        Assert.IsNull(At(two, point), "and it is dead there");
    }

    [TestMethod]
    public void A_monster_that_only_had_no_luck_was_not_killed()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        (string point, Vector3 near) = CommonMonster(w, one, two);
        Player player = w.Enter(1, one, near);
        OnTick(one, () => At(one, point)!.OnDeath());
        w.Until(() => OnTick(one, () => Points(one).Single(other => other.Key == point).MemberCount == 0), "it is remains now");
        OnTick(one, () => Points(one).Single(other => other.Key == point).MissedItsChance = true);
        w.Move(two, player);
        Assert.IsNotNull(At(two, point));
    }

    [TestMethod]
    public void Every_phase_has_the_same_monsters_in_the_same_places()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        static string[] Layout(Playfield playfield) => [.. Points(playfield).Select(point => point.Key + " "
            + string.Join(",", point.Sites.Select(site => site.Centre.xf + "/" + site.Centre.zf))).OrderBy(line => line, StringComparer.Ordinal)];
        Playfield Load(int number)
        {
            Assert.IsTrue(PhaseIds.TryCreate(Elsewhere, number, out int id));
            return w.Manager.GetOrCreate(id);
        }

        string[] first = Layout(Load(1));
        Assert.IsTrue(Points(Load(1)).Count(point => point.FromDistrictsFile) > 20, "scattered over a district");
        CollectionAssert.AreEqual(first, Layout(Load(2)));
        CollectionAssert.AreEqual(first, Layout(Load(3)));
    }

    [TestMethod]
    public void Open_remains_keep_their_looter()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player winner = w.Enter(1, one);
        Corpse corpse = RemainsOf(w, one, winner);
        OnTick(one, () => Assert.IsTrue(corpse.TryUse(winner), "the winner opens them"));
        LongFree(winner);

        Assert.IsNotNull(w.Begin(two, winner));
        Assert.AreSame(one, winner.Playfield);
        Assert.AreSame(one, corpse.Playfield);
    }

    [TestMethod]
    public void A_connection_lost_on_the_way_leaves_the_player_where_they_were_going()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one);

        OnTick(two, () =>
        {
            Assert.IsNull(w.Begin(two, player));
            w.Until(() => player.IsPhasing, "on the way");
            // The connection goes while nobody has them.
            PhaseSession session = w.SessionOf(player);
            session.State = SessionState.Closed;
            player.Session = null;
            player.EnterLinkDead(TimeSpan.FromMinutes(1));
        });
        w.Until(() => w.IsIn(player, two), "they arrive all the same");
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(player.Identity, out _)));
    }

    [TestMethod]
    public void A_login_that_comes_for_somebody_who_was_moved_meanwhile_finds_them()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one);
        var again = new PhaseSession { State = SessionState.Loading };
        var login = new PendingReconnectInboundItem { Session = again, CharacterId = 1 };

        OnTick(two, () =>
        {
            Assert.IsNull(w.Begin(two, player));
            w.Until(() => player.IsPhasing, "on the way");
            Assert.IsTrue(one.TryEnqueue(login), "the login was sent to where they were");
            System.Threading.Thread.Sleep(200);
        });
        w.Until(() => again.State == SessionState.InPlay, "logged in");

        Assert.AreSame(again, player.Session);
        Assert.IsTrue(w.IsIn(player, two), "one character, where it went");
        Assert.AreEqual(1, w.Manager.SnapshotPlayers().Count);
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(player.Identity, out _)));
    }

    [TestMethod]
    public void A_dropped_item_goes_with_its_owner_once()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player owner = w.Enter(1, one), other = w.Enter(2, one);
        WorldItem? dropped = OnTick(one, () => w.Manager.ItemTemplates.TryGet(Junk, out _)
            ? one.GetRequiredService<SpawnService>().SpawnDroppedItem(w.Items.Create(Junk, Junk, 1, ItemSource.Loot), owner.Position, owner.Rotation, owner.Identity, TimeSpan.FromMinutes(5))
            : null);
        if (dropped == null)
            Assert.Inconclusive("The runtime items.dat lacks the item.");

        w.Move(two, other);
        Assert.AreSame(one, dropped.Playfield, "it is not theirs");
        w.Move(two, owner);

        Assert.AreSame(two, dropped.Playfield);
        Assert.IsTrue(OnTick(two, () => two.GetRequiredService<DynelRegistry>().TryGet(dropped.Identity, out Dynel? there) && ReferenceEquals(there, dropped)));
        Assert.IsFalse(OnTick(one, () => one.GetRequiredService<DynelRegistry>().TryGet(dropped.Identity, out _)), "EXPLOIT: never in both");
    }

    [TestMethod]
    public void A_phase_that_closes_with_somebody_on_the_way_saves_them()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one);
        System.Threading.Tasks.Task closing = null!;

        OnTick(two, () =>
        {
            Assert.IsNull(w.Begin(two, player));
            w.Until(() => player.IsPhasing, "on the way");
            closing = System.Threading.Tasks.Task.Run(two.Dispose);
            w.Until(() => two.IsDisposed, "it is closing");
        });
        Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(20)));

        Assert.IsNotNull(w.Saved.LastOf(1), "saved");
        Assert.AreEqual(Place, w.Saved.LastOf(1)!.Playfield, "as standing in the playfield itself");
        Assert.IsFalse(w.Manager.FindPlayer(1, out _), "and logged out: nobody is left without a playfield");
    }

    [TestMethod]
    public void Nobody_is_lost_whenever_the_phase_they_go_to_closes()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1);
        Player player = w.Enter(1, one);
        int stayed = 0;
        for (int round = 0; round < 10; round++)
        {
            Playfield two = w.Phase(2);
            LongFree(player);
            var closing = new System.Threading.Tasks.Task(() => w.Unload(two));
            OnTick(one, () =>
            {
                Assert.IsNull(w.Begin(two, player));
                // Before the departure, as it runs, and after it.
                if (round == 0)
                    closing.RunSynchronously();
            });
            if (round > 0)
            {
                System.Threading.Thread.Sleep(round * 4);
                closing.Start();
            }

            Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(20)));
            Assert.IsFalse(player.IsPhasing, "round " + round + ": nobody has them");
            if (w.Manager.FindPlayer(1, out _))
            {
                stayed++;
                Assert.IsTrue(w.IsIn(player, one), "round " + round + ": called off");
                bool heard = false;
                player.Phase.EnqueueInput(new PlayfieldActionInboundItem { Action = () => heard = true });
                w.Until(() => heard, "round " + round + ": and they are listened to");
                continue;
            }

            Assert.AreEqual(Place, w.Saved.LastOf(1)?.Playfield, "round " + round + ": saved and logged out");
            w.Saved.Locations.Clear();
            player = w.Enter(1, one);
        }

        Assert.IsTrue(stayed > 0);
    }

    [TestMethod]
    public void A_move_called_off_changes_nothing()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield one = w.Phase(1), two = w.Phase(2);
        Player player = w.Enter(1, one), other = w.Enter(2, one);
        w.Until(() => w.SessionOf(player).WasShown(other), "the two see each other");
        w.SessionOf(player).Clear();
        bool done = false;

        OnTick(one, () =>
        {
            Assert.IsNull(w.Begin(two, player));
            // Before the departure comes up, something starts.
            player.BeginNanoCast(Cast(w));
            player.Phase.EnqueueInput(new PlayfieldActionInboundItem { Action = () => done = ReferenceEquals(player.Playfield, one) });
        });
        w.Until(() => done, "what they did meanwhile is done where they are");

        Assert.IsTrue(w.IsIn(player, one));
        Assert.IsFalse(player.IsPhasing);
        Assert.IsFalse(w.SessionOf(player).HeardOf(other), "nobody was told anything");
        Assert.IsFalse(two.HasTransfersInFlight, "and the other phase does not wait for them");
        Assert.IsFalse(one.HasTransfersInFlight);
    }

    [TestMethod]
    public void A_character_is_stored_as_standing_in_the_playfield_itself()
    {
        using var w = new PlayfieldPhaseRig(Rule);
        Playfield two = w.Phase(2);
        Player player = w.Enter(1, w.Phase(1));
        w.Move(two, player);

        OnTick(two, () => two.GetRequiredService<SpawnService>().LogoutPlayer(player));

        Assert.AreEqual(Place, w.Saved.LastOf(1)!.Playfield, "no phase id is ever stored: the phase may be gone at the next login");
    }

    static Corpse RemainsOf(PlayfieldPhaseRig w, Playfield playfield, Player winner)
    {
        Corpse? corpse = OnTick(playfield, () =>
        {
            SpawnService spawn = playfield.GetRequiredService<SpawnService>();
            if (!w.Manager.ItemTemplates.TryGet(Junk, out _)
                || !playfield.GetRequiredService<ZoneEngine_New.Core.GameData.IGameData>().TryResolveMobTemplate("CYGA", 70, out var template))
                return null;
            NpcCharacter dead = spawn.SpawnMob(template, winner.Position, winner.Rotation, 70);
            var remains = new Corpse(new Identity { Type = IdentityType.Corpse, Instance = 77_000_001 }, dead,
                playfield.GetRequiredService<ZoneEngine_New.Core.GameData.IGameData>()) 
            {
                LootWinner = winner.Identity,
                ReservedUntilUtc = DateTime.UtcNow.AddMinutes(5)
            };
            spawn.DespawnNpc(dead);
            remains.Playfield = playfield;
            Assert.IsTrue(remains.Loot.Add(0, w.Items.Create(Junk, Junk, 1, ItemSource.Loot)));
            playfield.GetRequiredService<DynelRegistry>().Register(remains);
            playfield.GetRequiredService<PlayfieldLocality>().RegisterDynel(remains);
            return remains;
        });
        if (corpse == null)
            Assert.Inconclusive("The runtime GameData lacks what the remains are made of.");
        return corpse;
    }

    const int Junk = 297315;

    static void OpenTrade(Playfield playfield, Player player, Player partner)
    {
        ZoneEngine_New.Core.Trade.TradeService trades = playfield.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>();
        trades.Handle(player, new TradeMessage { Identity = player.Identity, Target = partner.Identity, Action = TradeAction.Open });
        Assert.IsTrue(trades.TryGetSession(player, out _), "a trade opens");
    }

    static ZoneEngine_New.Core.Nanos.PendingNanoCast Cast(PlayfieldPhaseRig w)
    {
        if (!w.Manager.ItemTemplates.TryGet(SomeNano, out ItemTemplate template))
            Assert.Inconclusive("The runtime items.dat lacks nano " + SomeNano + ".");
        return new ZoneEngine_New.Core.Nanos.PendingNanoCast(ZoneEngine_New.Core.Nanos.NanoSpell.From(template), Identity.None, 0, 6000, DateTime.UtcNow);
    }

    const int SomeNano = 274322;
}
