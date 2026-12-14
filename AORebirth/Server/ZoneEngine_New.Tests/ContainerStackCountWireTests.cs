#nullable enable

using System.Collections.Generic;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Inventory;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Team request #87: a backpack, chest or trade window holding a stack above 32767 showed it as 32767. The container
/// packet clamped Count to short.MaxValue, while the inventory pages send the unsigned 16-bit pattern the client reads.
/// </summary>
[TestClass]
public sealed class ContainerStackCountWireTests
{
    [TestMethod]
    public void AStackAbove32767InAContainerKeepsItsCountOnTheWire()
    {
        var bag = new Container(IdentityType.Container, 0, 21, 5001);
        Assert.IsTrue(bag.Add(0, Stack(50000)));
        Assert.IsTrue(bag.Add(1, Stack(1)));
        Assert.IsTrue(bag.Add(2, Stack(32768)));

        InventoryUpdateMessage message = bag.BuildInventoryUpdateMessage(
            new Identity { Type = IdentityType.SimpleChar, Instance = 7 }, bag.Identity, 64);

        Assert.AreEqual(3, message.Items.Length);
        Assert.AreEqual(50000, Decoded(message.Items[0].Count));
        Assert.AreEqual(1, Decoded(message.Items[1].Count));
        Assert.AreEqual(32768, Decoded(message.Items[2].Count));
    }

    /// <summary>The count as the client reads the 16-bit field: unsigned.</summary>
    static int Decoded(short wire) => unchecked((ushort)wire);

    static Item Stack(int count) => new()
    {
        LowId = 1, HighId = 1, Quality = 1, StackCount = count, Identity = Identity.None,
        Definition = new ItemTemplate { Id = 1, Quality = 1, Stats = new Dictionary<CharacterStat, int>() }
    };
}
