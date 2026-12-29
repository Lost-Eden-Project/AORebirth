namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Loot;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Teams;

/// <summary>
/// Dust Brigade boss, 2026-12-29: two rollers died and were off the playfield when the last rolls closed. The client shows
/// an item locked from its roll's start until its result, and the result went only to rollers still on the playfield, so
/// the freed loot stayed locked for both of them when they came back.
/// </summary>
public sealed partial class ChestNeedGreedTests
{
    [TestMethod]
    public void ARollerWhoWasAwayWhenTheRollClosedGetsItsResultOnReturnAndLootsTheItem()
    {
        using var rig = new Rig();
        (Corpse corpse, Item item) = OpenCorpseRoll(rig);
        LootRollService rolls = rig.Service<LootRollService>();
        int rollId = rig.MemberSession.Sent.OfType<LootRollStartMessage>().Single().RollId;

        rig.Loot(rig.Member, "pass");
        Leave(rig);
        rig.Loot(rig.Leader, "pass");
        Assert.IsFalse(item.Locked, "nobody wanted it: it is free loot");
        Assert.AreEqual(1, Results(rig.LeaderSession), "the roller who stayed hears at once");
        rolls.Tick();
        Assert.AreEqual(0, Results(rig.MemberSession), "nothing is sent while the member is away");

        // Back on the playfield, first still loading.
        rig.MemberSession.State = SessionState.Loading;
        Return(rig);
        rolls.Tick();
        Assert.AreEqual(0, Results(rig.MemberSession), "nothing is sent before they are in play");
        rig.MemberSession.State = SessionState.InPlay;
        rolls.Tick();
        rolls.Tick();

        LootRollResultMessage result = rig.MemberSession.Sent.OfType<LootRollResultMessage>().Single();
        Assert.AreEqual(rollId, result.RollId);
        Assert.AreEqual(rig.Member.Identity, result.Identity);
        Assert.AreEqual(0, result.Winner);
        Assert.AreEqual(1, Results(rig.LeaderSession), "the leader is not told twice");

        Assert.IsTrue(corpse.TryUse(rig.Member));
        new InventoryMoveService(rig.Log, rig.Flush, rig.Actions).Handle(rig.Member, new ClientMoveItemToInventory
        {
            Identity = rig.Member.Identity,
            SourceContainer = new Identity { Type = IdentityType.Backpack, Instance = corpse.InventoryHandle << 16 },
            Slot = 0x6F
        });
        Assert.AreEqual(0, corpse.Loot.Content.Count);
        Assert.AreEqual(1, rig.Member.Inventory.Inventory.Content.Values.Count(held => ReferenceEquals(held, item)));
        rig.Flush.HardFlush(rig.Member);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AMissedResultNamesTheWinnerAndTheItemIsAwardedOnce()
    {
        using var rig = new Rig();
        (Corpse corpse, Item item) = OpenCorpseRoll(rig);
        rig.Loot(rig.Member, "greed");
        Leave(rig);
        rig.Loot(rig.Leader, "need");
        Assert.AreEqual(0, corpse.Loot.Content.Count);

        Return(rig);
        rig.Service<LootRollService>().Tick();

        Assert.AreEqual(LeaderId, rig.MemberSession.Sent.OfType<LootRollResultMessage>().Single().Winner);
        Assert.AreEqual(1, rig.Leader.Inventory.Inventory.Content.Values.Count(held => ReferenceEquals(held, item)));
        Assert.AreEqual(0, rig.Member.Inventory.Inventory.Content.Count, "a late result hands out nothing");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AMissedResultWaitsForTheReturningConnectionsHello()
    {
        using var rig = new Rig();
        OpenCorpseRoll(rig);
        rig.Loot(rig.Member, "pass");
        Leave(rig);
        rig.Loot(rig.Leader, "pass");

        // Zoning back brings a new connection: in play first, its hello after.
        var returned = new Session();
        rig.Member.EnterOnline(returned);
        Return(rig);
        LootRollService rolls = rig.Service<LootRollService>();
        rolls.Tick();
        Assert.AreEqual(0, Results(returned), "the new connection has not said hello yet");
        rig.Member.OnClientHello(returned);
        rolls.Tick();
        rolls.Tick();
        Assert.AreEqual(1, Results(returned));
        Assert.AreEqual(0, Results(rig.MemberSession));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AMissedChestResultArrivesOnReturn()
    {
        using var rig = new Rig();
        rig.Leader.OnClientHello();
        rig.Member.OnClientHello();
        rig.FormTeam(TeamLootMode.NeedOrGreed);
        Item item = rig.Stock(0, 51500402);
        Assert.IsTrue(rig.Chest.TryUse(rig.Leader));
        rig.Loot(rig.Member, "pass");
        Leave(rig);
        rig.Loot(rig.Leader, "pass");
        Return(rig);
        rig.Service<LootRollService>().Tick();

        Assert.AreEqual(1, Results(rig.MemberSession));
        Assert.IsTrue(rig.Chest.CanDistribute(item), "the chest item is free loot");
        rig.AssertStorageMatchesMemory(item);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AStockClientIsNeverSentAResult()
    {
        using var rig = new Rig();
        rig.Leader.OnClientHello();
        rig.FormTeam(TeamLootMode.NeedOrGreed);
        Corpse corpse = rig.AddCorpse();
        corpse.LootWinner = rig.Leader.Identity;
        Assert.IsTrue(corpse.Loot.Add(0, rig.Transient(51500403)));
        rig.Service<LootRollService>().OnCorpseSpawned(corpse);
        rig.Loot(rig.Member, "pass");
        rig.Loot(rig.Leader, "pass");
        rig.Service<LootRollService>().Tick();

        Assert.AreEqual(1, Results(rig.LeaderSession));
        Assert.AreEqual(0, Results(rig.MemberSession));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AMissedResultIsDroppedWithItsCorpse()
    {
        using var rig = new Rig();
        (Corpse corpse, _) = OpenCorpseRoll(rig);
        rig.Loot(rig.Member, "pass");
        Leave(rig);
        rig.Loot(rig.Leader, "pass");
        rig.Registry.Unregister(corpse.Identity);
        corpse.Playfield = null;
        rig.Service<LootRollService>().Tick();

        Return(rig);
        rig.Service<LootRollService>().Tick();
        Assert.AreEqual(0, Results(rig.MemberSession));
        rig.AssertNoFailure();
    }

    static (Corpse Corpse, Item Item) OpenCorpseRoll(Rig rig)
    {
        rig.Leader.OnClientHello();
        rig.Member.OnClientHello();
        rig.FormTeam(TeamLootMode.NeedOrGreed);
        Corpse corpse = rig.AddCorpse();
        corpse.LootWinner = rig.Leader.Identity;
        corpse.ReservedUntilUtc = DateTime.UtcNow.AddMinutes(5);
        Item item = rig.Transient(51500401);
        Assert.IsTrue(corpse.Loot.Add(0, item));
        rig.Service<LootRollService>().OnCorpseSpawned(corpse);
        Assert.IsTrue(item.Locked, "the item is up for a roll");
        return (corpse, item);
    }

    static int Results(Session session) => session.Sent.OfType<LootRollResultMessage>().Count();

    static void Leave(Rig rig)
    {
        rig.Registry.Unregister(rig.Member.Identity);
        rig.Member.Playfield = null;
    }

    static void Return(Rig rig)
    {
        rig.Member.Playfield = rig.Playfield;
        rig.Registry.Register(rig.Member);
    }
}
