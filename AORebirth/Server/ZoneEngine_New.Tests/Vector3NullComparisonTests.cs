namespace ZoneEngine_New.Tests;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Live report (v0.19.3 swap): a pet carried over in Wait mode with no wait position made
/// <c>PetController.Order(PetMode.Wait, null)</c> throw on <c>at != null</c>, and then every tick's
/// <c>PetWaitNode</c> threw on <c>spot != null</c>, failing its playfield's heartbeat. <c>!=</c> now handles null
/// the same way <c>==</c> does.
/// </summary>
[TestClass]
public sealed class Vector3NullComparisonTests
{
    [TestMethod]
    public void NotEqualsHandlesNullOnEitherSide()
    {
        Vector3? none = null;
        var spot = new Vector3(1, 2, 3);

        Assert.IsFalse(none != null);
        Assert.IsTrue(spot != null);
        Assert.IsTrue(none != spot);
        Assert.IsTrue(spot != none);
        Assert.IsFalse(spot != new Vector3(1, 2, 3));
        Assert.IsTrue(spot != new Vector3(1, 2, 4));
    }
}
