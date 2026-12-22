namespace ZoneEngine_New.Tests;

using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;

/// <summary>
/// NPCs leave a player alone while their client loads a zone. A client that never said it had loaded was left alone for
/// ten seconds while it attacked, and got ten more by reconnecting.
/// </summary>
[TestClass]
public sealed class ZoneInProtectionTests
{
    static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void TheFirstAttackEndsItAndTheNextZoneBringsItBack()
    {
        Player player = TestWorld.CreatePlayer(1);
        Player target = TestWorld.CreatePlayer(2);
        player.MarkServerInPlay(Now);
        Assert.IsTrue(player.InZoneInGrace(Now.AddSeconds(5)), "a loading player is protected");

        PvpAttackerFlag.OnHostileAction(player, target);
        Assert.IsFalse(player.InZoneInGrace(Now.AddSeconds(5)));

        player.MarkServerInPlay(Now.AddMinutes(1));
        Assert.IsTrue(player.InZoneInGrace(Now.AddMinutes(1).AddSeconds(5)), "the next zone is a new start");
    }

    [TestMethod]
    public void ReconnectingIntoAFightBringsNoneAndAZoneChangeStillDoes()
    {
        Player player = TestWorld.CreatePlayer(1);
        player.MarkServerInPlay(Now, protect: false);
        Assert.IsFalse(player.InZoneInGrace(Now.AddSeconds(1)));

        player.ZoneReconnectPending = true;
        Assert.IsTrue(player.InZoneInGrace(Now.AddSeconds(1)), "nobody is hit before their client has arrived");
    }
}
