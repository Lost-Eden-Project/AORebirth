namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Loot;
using ZoneEngine_New.Core.Teams;

/// <summary>
/// rubi-ka.org bug 1088: a member needed a boss's Special Edition Kyr'Ozch Shotgun, the rest passed, and the Team Loot tab
/// said "Nobody won ...; it is free to loot." The needer's bags and overflow were full, so the award failed, and only their
/// own feedback said why. The team then broke up to regroup, the corpse was still reserved to the kill's team, and the
/// needer could no longer open it. The result line now names who wanted the item and could not take it, and every member
/// put on the corpse's rolls keeps its loot rights while it is reserved, team or no team.
/// </summary>
public sealed partial class ChestNeedGreedTests
{
    const string Shotgun = "Special Edition Kyr'Ozch Shotgun";

    [TestMethod]
    public void ANeederWithFullBagsIsNamedAndCanStillLootTheCorpseAfterTheTeamBreaksUp()
    {
        using var rig = new Rig();
        rig.Member.Name = "Member";
        rig.FormTeam(TeamLootMode.NeedOrGreed);
        Corpse corpse = rig.AddCorpse();
        corpse.LootWinner = rig.Leader.Identity;
        corpse.ReservedUntilUtc = DateTime.UtcNow.AddMinutes(5);
        Item shotgun = new()
        {
            LowId = 288289, HighId = 288289, Quality = 150, Source = ItemSource.Loot, InstanceId = 51500301,
            Definition = new ItemTemplate { Id = 288289, Quality = 150, Name = Shotgun }
        };
        Assert.IsTrue(corpse.Loot.Add(0, shotgun));
        rig.Service<LootRollService>().OnCorpseSpawned(corpse);
        Assert.IsTrue(shotgun.Locked, "the shotgun is up for a roll");

        rig.FillInventory(rig.Member);
        FillOverflow(rig, rig.Member);
        rig.Chat.Lines.Clear();
        rig.Loot(rig.Member, "need");
        rig.Loot(rig.Leader, "pass");

        Assert.AreSame(shotgun, corpse.Loot.Content[0], "the shotgun stayed in the corpse");
        Assert.IsFalse(shotgun.Locked, "it is free loot now");
        string result = rig.Chat.Lines.Single(line => line.Blob == VicinityChatRelay.TeamLootBlob[0]
            && line.Text.Contains("free to loot", StringComparison.Ordinal)).Text;
        StringAssert.StartsWith(result, "Member could not take " + Shotgun + "; it is free to loot.",
            "the team is told who wanted it, not that nobody won it");

        // The team breaks up to regroup; the corpse is still reserved to the kill's team.
        rig.Teams.TryHandle(rig.Member, new CharacterActionMessage
        {
            Identity = rig.Member.Identity, Action = CharacterActionType.LeaveTeam, Target = rig.Member.Identity
        });
        Assert.IsFalse(rig.Teams.AreTeammates(rig.Leader, rig.Member), "fixture: the member left the team");

        // The needer makes room and loots the shotgun.
        (int slot, Item filler) = rig.Member.Inventory.Inventory.Content.First();
        rig.Member.Inventory.Inventory.Content.Remove(slot);
        Assert.IsTrue(corpse.TryUse(rig.Member), "a member who rolled on the corpse may still open it");
        new InventoryMoveService(rig.Log, rig.Flush, rig.Actions).Handle(rig.Member, new ClientMoveItemToInventory
        {
            Identity = rig.Member.Identity,
            SourceContainer = new Identity { Type = IdentityType.Backpack, Instance = (corpse.InventoryHandle << 16) | 0 },
            Slot = 0x6F
        });
        Assert.AreEqual(0, corpse.Loot.Content.Count, "the shotgun left the corpse");
        Assert.IsTrue(rig.Member.Inventory.Inventory.Content.Values.Any(held => ReferenceEquals(held, shotgun)),
            "the needer holds the shotgun, once");
        Assert.IsFalse(rig.Member.Inventory.Inventory.Content.Values.Contains(filler));
        rig.Flush.HardFlush(rig.Member);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void APlayerWhoWasNotOnTheRollsCannotOpenAReservedCorpse()
    {
        using var rig = new Rig();
        Corpse corpse = rig.AddCorpse();
        corpse.LootWinner = rig.Leader.Identity;
        corpse.ReservedUntilUtc = DateTime.UtcNow.AddMinutes(5);
        Assert.IsTrue(corpse.Loot.Add(0, rig.Transient(51500201)));
        // No team, so no rolls and nobody shares the winner's rights.
        rig.Service<LootRollService>().OnCorpseSpawned(corpse);

        Assert.IsFalse(corpse.TryUse(rig.Member), "an outsider is refused while the corpse is reserved");
        Assert.IsTrue(corpse.TryUse(rig.Leader), "the winner opens it");
    }

    static void FillOverflow(Rig rig, Player player)
    {
        Container overflow = player.Inventory.Overflow;
        int id = 51700000;
        while (overflow.Content.Count < OverflowGrants.Capacity(player) && overflow.FindFreeSlot() is int slot and >= 0)
        {
            Item filler = rig.Transient(++id);
            Assert.IsTrue(overflow.Add(slot, filler));
        }
    }
}
