namespace ZoneEngine_New.Tests;

using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Teams;

/// <summary>
/// rubi-ka.org bug #823: an item taken from an LE mission chest was never told in the Team Loot or Vicinity Loot
/// messages, as one taken from a corpse is. A take and a Need or Greed win both tell it now.
/// </summary>
public sealed partial class ChestNeedGreedTests
{
    [TestMethod]
    public void TakingFromAChestIsToldToTheTeamAndTheVicinity()
    {
        using var rig = new Rig();
        rig.FormTeam(TeamLootMode.FreeForAll);
        Item sword = rig.Stock(0, 51500101);
        Assert.IsTrue(rig.Chest.TryUse(rig.Leader), "the leader opens the chest");
        rig.Chat.Lines.Clear();

        Assert.IsTrue(rig.TryTake(rig.Leader, 0), "the leader takes the sword");

        AssertLootLine(rig, rig.Leader, sword);
        rig.Flush.HardFlush(rig.Leader);
        rig.AssertStorageMatchesMemory(sword);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AChestItemWonOnNeedIsToldToTheTeamAndTheVicinity()
    {
        using var rig = new Rig();
        rig.FormTeam(TeamLootMode.NeedOrGreed);
        Item rapier = rig.Stock(0, 51500102);
        Assert.IsTrue(rig.Chest.TryUse(rig.Member), "the member opens the chest");
        rig.Chat.Lines.Clear();

        rig.Loot(rig.Member, "need");
        rig.Loot(rig.Leader, "pass");

        Assert.AreSame(rapier, rig.Member.Inventory.Inventory.Content.Values.Single(), "fixture: the needer won the rapier");
        AssertLootLine(rig, rig.Member, rapier);
        rig.AssertNoFailure();
    }

    /// <summary>"&lt;looter&gt; looted &lt;item&gt; from &lt;chest&gt;.", once on Team Loot and once on Vicinity Loot.</summary>
    static void AssertLootLine(Rig rig, Player looter, Item item)
    {
        string expected = ClientFeedback.FormatText(ClientFeedback.LootedItemFrom, looter.Name ?? string.Empty, item.LowId,
            item.HighId > 0 ? item.HighId : item.LowId, item.Quality, item.Name ?? string.Empty, rig.Chest.Name);
        var team = rig.Chat.Lines.Where(line => line.Text == expected && line.Blob == VicinityChatRelay.TeamLootBlob[0]).ToList();
        var vicinity = rig.Chat.Lines.Where(line => line.Text == expected && line.Blob == VicinityChatRelay.VicinityLootBlob[0]).ToList();
        Assert.AreEqual(1, team.Count, "one Team Loot line");
        Assert.AreEqual(1, vicinity.Count, "one Vicinity Loot line");
        CollectionAssert.AreEquivalent(new[] { LeaderId, MemberId }, team[0].Recipients, "the whole team is told");
        CollectionAssert.Contains(vicinity[0].Recipients, MemberId, "a player beside the chest is told");
    }
}
