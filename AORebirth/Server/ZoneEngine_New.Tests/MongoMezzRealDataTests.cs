namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

[TestClass]
public sealed class MongoMezzRealDataTests
{
    const int Mezz = 224133;
    const int MongoSlam = 100198;
    const int MongoChild = 100194;

    static readonly DateTime Start = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void MongoSlamBreaksEmpoweredSleepOnEveryMonsterItReaches()
    {
        var runtime = new GameDataStore(new Logger());
        var catalog = new ItemTemplateCatalog(runtime, new Logger());
        var items = new StubItemBuilder();
        foreach (int id in new[] { Mezz, MongoSlam, MongoChild })
        {
            if (!catalog.TryGet(id, out ItemTemplate template))
                Assert.Inconclusive("The runtime items.dat lacks " + id + ".");
            items.Add(template);
        }

        var registry = new DynelRegistry();
        IInventoryRepository inventory = new StubInventoryRepository();
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton(new PlayfieldLocality(4582, null))
            .AddSingleton(new WorldSimulationAccess())
            .AddSingleton<IItemBuilder>(items)
            .AddSingleton(inventory)
            .BuildServiceProvider();
        Playfield playfield = BarePlayfield.Create(4582, services);

        Player enforcer = MakePlayer(1, playfield, registry);
        enforcer.Stats.Set(CharacterStat.Profession, 9);
        enforcer.Stats.Set(CharacterStat.PsychologicalModification, 1000);
        Player mezzer = MakePlayer(3, playfield, registry);
        var mob = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, new StubItemBuilder())
        {
            Playfield = playfield,
            Attackable = true,
            Position = new Vector3(3, 0, 0)
        };
        mob.Stats.Set(CharacterStat.Level, 60);
        mob.Stats.Set(CharacterStat.MaxHealth, 100);
        mob.Stats.Set(CharacterStat.Health, 100);
        mob.Stats.Set(CharacterStat.MaxNCU, 60);
        mob.Stats.Set(CharacterStat.Side, 3);
        registry.Register(mob);
        NpcBrain brain = NpcBrain.Create(mob);
        var second = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 4 }, new StubItemBuilder())
        {
            Playfield = playfield,
            Attackable = true,
            Position = new Vector3(4, 0, 0)
        };
        second.Stats.Set(CharacterStat.Level, 60);
        second.Stats.Set(CharacterStat.MaxHealth, 100);
        second.Stats.Set(CharacterStat.Health, 100);
        second.Stats.Set(CharacterStat.MaxNCU, 60);
        second.Stats.Set(CharacterStat.Side, 3);
        registry.Register(second);
        NpcBrain secondBrain = NpcBrain.Create(second);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(mezzer, mob, Mezz, items, inventory, Start), "Empowered Sleep lands");
        Assert.IsTrue(mob.IsPacified);
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(mezzer, second, Mezz, items, inventory, Start));

        // The Enforcer stands 3 m from the mezzed monster and 4 m from the other; Mongo Slam! reaches 20 m.
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(enforcer, enforcer, MongoSlam, items, inventory, Start));

        Assert.IsFalse(mob.Buffs.Any(b => b.Id == Mezz), "Mongo Slam! breaks Empowered Sleep");
        Assert.IsFalse(mob.IsPacified);
        Assert.IsTrue(brain.Hate.ThreatOf(enforcer.Identity) >= 2000f, "the woken monster hates the Enforcer");
        Assert.IsFalse(second.IsPacified, "every mezzed monster in range wakes");
        Assert.IsTrue(secondBrain.Hate.ThreatOf(enforcer.Identity) >= 2000f);
    }

    static Player MakePlayer(int id, Playfield playfield, DynelRegistry registry)
    {
        Player player = TestWorld.CreatePlayer(id);
        player.Playfield = playfield;
        player.Position = new Vector3(0, 0, 0);
        player.Stats.Set(CharacterStat.Level, 200);
        player.Stats.Set(CharacterStat.MaxHealth, 1000);
        player.Stats.Set(CharacterStat.Health, 500);
        player.Stats.Set(CharacterStat.MaxNCU, 60);
        player.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
        player.Stats.Set(CharacterStat.CurrentNano, 500);
        var session = new RecordingZoneSession { State = SessionState.InPlay };
        session.BindPlayer(player);
        player.Session = session;
        registry.Register(player);
        return player;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
