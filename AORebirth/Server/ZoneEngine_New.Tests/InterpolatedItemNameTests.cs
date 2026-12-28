namespace ZoneEngine_New.Tests;

using AORebirth.Enums;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// Bug #1144, team request #218: a Belt Component Platform between its QL 20 and QL 40 templates is named by the nearer
/// one in the client (the higher on a tie) and was always named by the lower one in the server's messages.
/// </summary>
[TestClass]
public sealed class InterpolatedItemNameTests
{
    const int Low = 36782;
    const int High = 36777;

    [TestMethod]
    public void AnItemBetweenTwoTemplatesIsNamedByTheNearerOne()
    {
        var logger = new StubLogger();
        var catalog = new ItemTemplateCatalog(new GameDataStore(logger), logger);
        if (!catalog.TryGet(Low, out ItemTemplate low) || !catalog.TryGet(High, out ItemTemplate high))
        {
            Assert.Inconclusive("The runtime items.dat lacks the Belt Component Platforms.");
            return;
        }

        Assert.AreEqual((20, 40), (low.Quality, high.Quality));
        Assert.AreNotEqual(low.Name, high.Name);
        var items = new ItemBuilder(catalog, logger);
        foreach ((int quality, string name) in new[]
        {
            (20, low.Name), (29, low.Name), (30, high.Name), (39, high.Name), (40, high.Name)
        })
        {
            Assert.AreEqual(name, items.Create(Low, High, quality, ItemSource.Other).Name, "QL " + quality);
            Assert.AreEqual(name, ItemBuilder.NameAt(catalog, Low, High, quality), "in a player shop, QL " + quality);
        }

        Assert.AreEqual(low.Name, ItemBuilder.NameAt(catalog, Low, Low, 20));
        Assert.AreEqual(string.Empty, ItemBuilder.NameAt(catalog, 999_999_999, 999_999_999, 1));
    }
}
