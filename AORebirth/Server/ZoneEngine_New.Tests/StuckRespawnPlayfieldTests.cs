namespace ZoneEngine_New.Tests;

using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug 1361: /stuck in a new-character area (4833) sent a level 1 character to the general stuck location (566), far from
/// the start it had not finished. The areas listed in the shipped Gameplay.json go to the save point or the start instead.
/// </summary>
[TestClass]
public sealed class StuckRespawnPlayfieldTests
{
    const int StartPlayfield = 4582;

    [TestMethod]
    [DataRow(4833)]
    [DataRow(4582)]
    [DataRow(6553)]
    public void ANewCharacterGoesBackToTheStart(int playfield)
    {
        (int destination, Vector3 landing) = Resolve(playfield, player => { });
        Assert.AreEqual(StartPlayfield, destination);
        Assert.AreEqual(930.0, landing.x, 0.01);
    }

    [TestMethod]
    public void ASavePointComesFirst()
    {
        (int destination, Vector3 landing) = Resolve(4833, player => player.StoreSavePoint(6553, new Vector3(100, 20, 300)));
        Assert.AreEqual(6553, destination);
        Assert.AreEqual(100.0, landing.x, 0.01);
    }

    [TestMethod]
    public void AnywhereElseStillGoesToTheStuckLocation()
    {
        GameplaySettings settings = Shipped();
        (int destination, _) = Resolve(655, player => { });
        Assert.AreEqual(settings.StuckLocation!.Playfield, destination);
        Assert.AreNotEqual(StartPlayfield, destination);
    }

    static (int Playfield, Vector3 Landing) Resolve(int playfieldId, Action<Player> arrange)
    {
        string root = Path.Combine(Path.GetTempPath(), "aorebirth-stuck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "NewCharacter.json"),
                "{\"StartLocation\":{\"Playfield\":" + StartPlayfield + ",\"X\":930,\"Y\":24,\"Z\":760}}");
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton<IGameData>(new GameDataStore(new StubLogger(), null, root)).AddSingleton(new PlayfieldRuleCatalog(RepoGameData())).BuildServiceProvider();
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            void Field(string name, object value)
                => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
            Field("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = playfieldId });
            Field("_serviceProvider", services);

            Player player = TestWorld.CreatePlayer(81001);
            arrange(player);
            var stuck = new StuckService(Shipped(), new Lazy<PlayfieldManager>(() => throw new InvalidOperationException()));
            object?[] arguments = [player, playfield, 0, default(Vector3)];
            Assert.IsTrue((bool)typeof(StuckService).GetMethod("TryResolveDestination", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(stuck, arguments)!);
            return ((int)arguments[2]!, (Vector3)arguments[3]!);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The repository's own PlayfieldRules.json.</summary>
    static string RepoGameData([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "GameData"));

    static GameplaySettings Shipped([CallerFilePath] string source = "")
        => GameplaySettings.Load(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "Config", "Gameplay.json")));
}
