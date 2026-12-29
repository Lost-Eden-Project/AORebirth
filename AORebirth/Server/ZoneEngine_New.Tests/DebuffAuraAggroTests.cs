namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;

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
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// An engineer's debuff aura (Disruptive Void Projector 154715, Null Space Disruptor 154725: the child at the land and
/// again every 20 s) debuffs the monsters around its owner without pulling them. The same debuff landed directly, or by
/// an area nano that runs once, does pull. Null Space Disruptor's debuff also carries a taunt, silent in the aura.
/// </summary>
[TestClass]
public sealed class DebuffAuraAggroTests
{
    const int OneShotArea = 900001;
    const int DamageAura = 900002;
    const int DamageChild = 900003;

    /// <summary>Loaded once: reading items.dat takes seconds.</summary>
    static readonly Lazy<ItemTemplateCatalog> Catalog = new(() => new ItemTemplateCatalog(new GameDataStore(new Logger()), new Logger()));

    [TestMethod]
    [DataRow(154715, 154701)]
    [DataRow(154725, 154711)]
    public void AnAuraDebuffsWithoutAggroAtTheLandAndOnEveryPulse(int aura, int child)
    {
        using var rig = new Rig(aura, child);
        DateTime start = DateTime.UtcNow;

        Assert.IsTrue(rig.Land(rig.Engineer, aura, start), "the aura runs on the engineer");
        AssertDebuffed(rig, child);
        Assert.IsFalse(rig.Brain.Hate.Contains(rig.Engineer.Identity), "the land's pulse draws no aggro");

        NanoRuntime.TryStripNano(rig.Mob, child);
        // Each pulse rolls the monster's nano resist, which may hold out against one of them.
        for (int pulse = 1; pulse <= 10 && !rig.Mob.TryGetBuff(child, out _); pulse++)
            NanoRuntime.Tick(rig.Engineer, start.AddSeconds(20 * pulse));

        AssertDebuffed(rig, child);
        Assert.IsFalse(rig.Brain.Hate.Contains(rig.Engineer.Identity), "nor does a later pulse");
    }

    [TestMethod]
    [DataRow(154715, 154701)]
    [DataRow(154725, 154711)]
    public void TheSameDebuffLandedDirectlyAggros(int aura, int child)
    {
        using var rig = new Rig(aura, child);

        Assert.IsTrue(rig.Land(rig.Mob, child, DateTime.UtcNow));

        Assert.IsTrue(rig.Brain.Hate.Contains(rig.Engineer.Identity));
    }

    [TestMethod]
    public void AnAreaDebuffThatRunsOnceAggros()
    {
        using var rig = new Rig(154715, 154701);

        rig.Land(rig.Engineer, OneShotArea, DateTime.UtcNow);

        AssertDebuffed(rig, 154701);
        Assert.IsTrue(rig.Brain.Hate.Contains(rig.Engineer.Identity));
    }

    [TestMethod]
    public void AnAuraThatDealsDamageStillAggros()
    {
        using var rig = new Rig(154715, 154701);

        rig.Land(rig.Engineer, DamageAura, DateTime.UtcNow);

        Assert.IsTrue(rig.Mob.Stats.GetOrZero(CharacterStat.Health) < 100000, "the aura hit the monster");
        Assert.IsTrue(rig.Brain.Hate.Contains(rig.Engineer.Identity));
    }

    /// <summary>Mongo Rampage! 204199 pulses a taunt and no debuff: taunting is all it is for.</summary>
    [TestMethod]
    public void AnAuraThatOnlyTauntsStillTaunts()
    {
        using var rig = new Rig(204199, 204200);

        rig.Land(rig.Engineer, 204199, DateTime.UtcNow);

        Assert.IsTrue(rig.Brain.Hate.Contains(rig.Engineer.Identity));
    }

    static void AssertDebuffed(Rig rig, int child)
        => Assert.IsTrue(rig.Mob.TryGetBuff(child, out _), "the monster runs the aura's debuff");

    sealed class Rig : IDisposable
    {
        readonly ServiceProvider _services;
        readonly StubItemBuilder _items = new();
        readonly IInventoryRepository _inventory = new StubInventoryRepository();

        internal Player Engineer { get; }

        internal NpcCharacter Mob { get; }

        internal NpcBrain Brain { get; }

        internal Rig(int aura, int child)
        {
            ItemTemplateCatalog catalog = Catalog.Value;
            if (!catalog.TryGet(aura, out ItemTemplate auraNano) || !catalog.TryGet(child, out ItemTemplate childNano))
            {
                Assert.Inconclusive("The runtime items.dat lacks " + aura + " or " + child + ".");
                throw new InvalidOperationException();
            }

            _items.Add(auraNano);
            _items.Add(childNano);
            _items.Add(Nano(OneShotArea, 0, 0, Area(child, tickCount: 1, tickInterval: 0)));
            _items.Add(Nano(DamageAura, 0, 100000, Area(DamageChild, tickCount: 50, tickInterval: 2000)));
            _items.Add(Nano(DamageChild, NanoFlags.IsHostile, 0, new ItemSpell
            {
                FunctionType = (int)FunctionType.Hit,
                Target = (int)ItemTarget.Target,
                TickCount = 1,
                Arguments = new List<object> { (int)CharacterStat.Health, -500, -500, 0 },
                Requirements = new List<ItemRequirement>()
            }));

            var registry = new DynelRegistry();
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton(_inventory)
                .BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(4582, _services);

            Engineer = TestWorld.CreatePlayer(1);
            Engineer.Playfield = playfield;
            Engineer.Position = new Vector3(0, 0, 0);
            Engineer.Stats.Set(CharacterStat.Level, 200);
            Engineer.Stats.Set(CharacterStat.Profession, 6);
            Engineer.Stats.Set(CharacterStat.MaxHealth, 1000);
            Engineer.Stats.Set(CharacterStat.Health, 1000);
            Engineer.Stats.Set(CharacterStat.MaxNCU, 500);
            foreach (CharacterStat skill in new[]
                     {
                         CharacterStat.MaterialMetamorphosis, CharacterStat.BiologicalMetamorphosis,
                         CharacterStat.PsychologicalModification, CharacterStat.MaterialCreation,
                         CharacterStat.SpaceTime, CharacterStat.SensoryImprovement
                     })
                Engineer.Stats.Set(skill, 3000);
            registry.Register(Engineer);

            Mob = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, new StubItemBuilder())
            {
                Playfield = playfield,
                Attackable = true,
                Position = new Vector3(3, 0, 0)
            };
            Mob.Stats.Set(CharacterStat.Level, 60);
            Mob.Stats.Set(CharacterStat.MaxHealth, 100000);
            Mob.Stats.Set(CharacterStat.Health, 100000);
            Mob.Stats.Set(CharacterStat.MaxNCU, 500);
            Mob.Stats.Set(CharacterStat.Side, 3);
            registry.Register(Mob);
            Brain = NpcBrain.Create(Mob);
        }

        internal bool Land(Character target, int nanoId, DateTime nowUtc)
            => NanoRuntime.TryApplyImmediate(Engineer, target, nanoId, _items, _inventory, nowUtc);

        public void Dispose() => _services.Dispose();

        static ItemSpell Area(int child, int tickCount, uint tickInterval)
            => new()
            {
                FunctionType = (int)FunctionType.AreaCastNano,
                Target = (int)ItemTarget.User,
                TickCount = tickCount,
                TickInterval = tickInterval,
                Arguments = new List<object> { child, 10 },
                Requirements = new List<ItemRequirement>()
            };

        static ItemTemplate Nano(int id, NanoFlags flags, int duration, params ItemSpell[] onUse)
            => new()
            {
                Id = id,
                Name = "Test nano " + id,
                Quality = 1,
                Flags = (int)flags,
                Stats = new Dictionary<CharacterStat, int> { [CharacterStat.TimeExist] = duration },
                SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = new List<ItemSpell>(onUse) }
            };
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
