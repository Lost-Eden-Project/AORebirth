namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// Team request #229: the Gauntlet's entrance portal (290396) stood for minutes and showed "Temporary: 17:59:32", the
/// item's own TimeExist, because its spawn message carried no TimeExist. Live sends what this portal has left, last.
/// </summary>
[TestClass]
public sealed class TemporaryWorldItemTimeTests
{
    [TestMethod]
    public void ATemporaryPortalSendsTheTimeItHasLeftLast()
    {
        (Stat stat, int value) = Sent(templateTime: 6480000, TimeSpan.FromMinutes(6))[^1];
        Assert.AreEqual((Stat)CharacterStat.TimeExist, stat);
        Assert.IsTrue(value is > 35900 and <= 36000, "six minutes, not " + value);
    }

    /// <summary>Whoever comes into sight later is told the time left then.</summary>
    [TestMethod]
    public void ALaterArrivalSeesTheTimerFurtherDown()
    {
        (Stat _, int value) = Sent(6480000, TimeSpan.FromSeconds(30))[^1];
        Assert.IsTrue(value is > 2900 and <= 3000);
        Assert.AreEqual(0, Sent(6480000, TimeSpan.FromSeconds(-1))[^1].Value, "never below 0");
    }

    [TestMethod]
    public void AnItemWithoutATimeOfItsOwnOrThatStaysLooksAsBefore()
    {
        Assert.AreEqual((Stat)CharacterStat.MultipleCount, Sent(templateTime: 0, TimeSpan.FromMinutes(6))[^1].Stat);
        Assert.AreEqual((Stat)CharacterStat.MultipleCount, Sent(6480000, lifetime: null)[^1].Stat);
    }

    static List<(Stat Stat, int Value)> Sent(int templateTime, TimeSpan? lifetime)
    {
        var template = new ItemTemplate { Id = 290396, Name = "Entrance: The Gauntlet", Quality = 1 };
        if (templateTime > 0)
            template.Stats[CharacterStat.TimeExist] = templateTime;
        var item = new WorldItem(new Identity { Type = IdentityType.Terminal, Instance = 1 }, template, 290396, 290396, 1)
        {
            ExpiresAtUtc = DateTime.UtcNow + lifetime
        };
        return ((SimpleItemFullUpdateMessage)item.BuildSpawnMessage()).Stats.Select(pair => (pair.Value1, pair.Value2)).ToList();
    }
}
