namespace ZoneEngine_New.Tests;

using System;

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

/// <summary>
/// Bug #829: a monster calmed in the middle of a fight did not regenerate, so the player could rest, recast a pet and
/// carry on from where the calm started. Driven with the real Contemplation 155577 landing on a monster that is
/// fighting the caster, its brain thinking as the engine runs it.
/// </summary>
[TestClass]
public sealed class CalmedMonsterRegenRealDataTests
{
    const int Contemplation = 155577;

    [TestMethod]
    public void AMonsterCalmedMidFightRegeneratesUntilTheCalmEnds()
    {
        var runtime = new GameDataStore(new Logger());
        var catalog = new ItemTemplateCatalog(runtime, new Logger());
        if (!catalog.TryGet(Contemplation, out ItemTemplate calm))
            Assert.Inconclusive("The runtime items.dat lacks " + Contemplation + ".");
        var items = new StubItemBuilder();
        items.Add(calm);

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

        Player crat = TestWorld.CreatePlayer(1);
        crat.Playfield = playfield;
        crat.Position = new Vector3(0, 0, 0);
        crat.Stats.Set(CharacterStat.Level, 200);
        crat.Stats.Set(CharacterStat.Profession, 8);
        crat.Stats.Set(CharacterStat.MaxHealth, 1000);
        crat.Stats.Set(CharacterStat.Health, 1000);
        crat.Stats.Set(CharacterStat.MaxNCU, 60);
        crat.Stats.Set(CharacterStat.MaxNanoEnergy, 5000);
        crat.Stats.Set(CharacterStat.CurrentNano, 5000);
        crat.Stats.Set(CharacterStat.PsychologicalModification, 2000);
        var session = new RecordingZoneSession { State = SessionState.InPlay };
        session.BindPlayer(crat);
        crat.Session = session;
        registry.Register(crat);

        var mob = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, new StubItemBuilder())
        {
            Playfield = playfield,
            Attackable = true,
            Position = new Vector3(3, 0, 0)
        };
        // A monster template as NpcTemplates.json carries one: HealDelta MaxHealth/120 every HealInterval 1 s (15115
        // of the templates), Stamina under 100 (where the players' Stamina interval is 29 s).
        mob.Stats.Set(CharacterStat.Level, 60);
        mob.Stats.Set(CharacterStat.MaxHealth, 12000);
        mob.Stats.Set(CharacterStat.Health, 6000);
        mob.Stats.Set(CharacterStat.HealDelta, 100);
        mob.Stats.Set(CharacterStat.HealInterval, 1);
        mob.Stats.Set(CharacterStat.Stamina, 50);
        mob.Stats.Set(CharacterStat.MaxNCU, 60);
        mob.Stats.Set(CharacterStat.Side, 3);
        registry.Register(mob);
        NpcBrain brain = NpcBrain.Create(mob);

        // The fight: the monster hates the bureaucrat and swings at it; the bureaucrat fights back.
        brain.Hate.Add(crat.Identity, 500f);
        mob.SetFightingTarget(crat.Identity);
        crat.SetFightingTarget(mob.Identity);
        Assert.IsTrue(mob.IsInCombat);

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(crat, mob, Contemplation, items, inventory, DateTime.UtcNow), "Contemplation lands");
        Assert.IsTrue(mob.IsPacified, "Contemplation calms");

        // The calmer stops fighting to rest, as the reporter did.
        crat.SetFightingTarget(Identity.None);

        // Twenty seconds of the calm, ticked as the playfield does (NpcCharacter.Tick thinks, then the base tick).
        int before = mob.Stats.GetOrZero(CharacterStat.Health);
        for (int second = 0; second < 20; second++)
            mob.Tick(1.0);

        Assert.IsTrue(mob.IsPacified, "still calmed");
        int after = mob.Stats.GetOrZero(CharacterStat.Health);
        Assert.IsTrue(after >= before + 19 * 100,
            "A calmed monster heals its HealDelta every HealInterval second: health " + before + " -> " + after);
    }

    [TestMethod]
    public void AMonsterAttackingStillDoesNotRegenerateAtItsOwnInterval()
    {
        var mob = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, new StubItemBuilder())
        {
            Attackable = true
        };
        var registry = new DynelRegistry();
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton(new PlayfieldLocality(4582, null))
            .AddSingleton(new WorldSimulationAccess())
            .AddSingleton<IItemBuilder>(new StubItemBuilder())
            .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
            .BuildServiceProvider();
        mob.Playfield = BarePlayfield.Create(4582, services);
        mob.Stats.Set(CharacterStat.MaxHealth, 12000);
        mob.Stats.Set(CharacterStat.Health, 6000);
        mob.Stats.Set(CharacterStat.HealDelta, 100);
        mob.Stats.Set(CharacterStat.HealInterval, 1);
        registry.Register(mob);
        Player victim = TestWorld.CreatePlayer(1);
        victim.Playfield = mob.Playfield;
        victim.Stats.Set(CharacterStat.MaxHealth, 1000);
        victim.Stats.Set(CharacterStat.Health, 1000);
        registry.Register(victim);
        mob.SetFightingTarget(victim.Identity);

        for (int second = 0; second < 20; second++)
            mob.Tick(1.0);

        Assert.AreEqual(6000, mob.Stats.GetOrZero(CharacterStat.Health), "No natural regeneration while it attacks.");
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
