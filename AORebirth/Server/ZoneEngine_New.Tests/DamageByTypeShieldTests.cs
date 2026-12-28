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
using ZoneEngine_New.Core.Modules;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using HealthResult = AORebirth.Modules.Events.HealthResult;
using HealthSource = AORebirth.Modules.Events.HealthSource;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #227: Urqhart the Absorber puts up a reflect shield against a damage type once he has lost 6% of his
/// health to it. The chain is stock data (nanos 251931 to 251942); the stats Percent&lt;Type&gt;Damage it asks for were
/// never set, so no shield ever went up. Driven with the real nanos, hits and playfield ticks.
/// </summary>
[TestClass]
public sealed class DamageByTypeShieldTests
{
    const int AdoptDamage = 251942;
    const int MeleeShield = 251933;
    const int FireShield = 251932;
    const int FirstShield = 251931;
    const int LastShield = 251938;
    const int Melee = 91;
    const int Fire = 97;
    const int MaxHealth = 2_800_000;
    const int OnePercent = MaxHealth / 100;

    [TestMethod]
    public void SixPercentMeleeDamagePutsUpTheMeleeShieldAndNoOther()
    {
        using var rig = new Rig();
        rig.Hit(rig.Near, Melee, (6 * OnePercent) - 1);
        rig.Tick();
        Assert.AreEqual(5, rig.Percent(CharacterStat.PercentMeleeDamage));
        Assert.AreEqual(0, rig.Shields().Length, "5.99% is not 6%");

        rig.Hit(rig.Near, Melee, 1);
        Assert.AreEqual(6, rig.Percent(CharacterStat.PercentMeleeDamage));
        rig.Tick();

        CollectionAssert.AreEqual(new[] { MeleeShield }, rig.Shields(), "the melee shield, without waiting for the 20 s check");
        Assert.AreEqual(90, rig.Boss.Stats.GetOrZero(CharacterStat.ReflectMeleeAC), "it reflects 90%");
        Assert.AreEqual(0, rig.Percent(CharacterStat.PercentMeleeDamage), "the shield's Track write starts the count again");
    }

    [TestMethod]
    public void AShieldPerDamageTypeAndBothStayUpTogether()
    {
        using var rig = new Rig();
        rig.Hit(rig.Near, Melee, 6 * OnePercent);
        rig.Tick();
        rig.Hit(rig.Far, Fire, 6 * OnePercent);
        rig.Tick();

        CollectionAssert.AreEquivalent(new[] { MeleeShield, FireShield }, rig.Shields());
    }

    [TestMethod]
    public void AfterTheShieldEndsAnotherSixPercentBringsItBack()
    {
        using var rig = new Rig();
        rig.Hit(rig.Near, Melee, 6 * OnePercent);
        rig.Tick();
        Assert.IsTrue(NanoRuntime.StripBuff(rig.Boss, MeleeShield), "the shield ends");
        rig.Tick();
        Assert.AreEqual(0, rig.Shields().Length, "nothing was dealt since");

        rig.Hit(rig.Near, Melee, 5 * OnePercent);
        rig.Tick();
        Assert.AreEqual(0, rig.Shields().Length, "the first 6% are spent");
        rig.Hit(rig.Near, Melee, OnePercent);
        rig.Tick();
        CollectionAssert.AreEqual(new[] { MeleeShield }, rig.Shields());
    }

    /// <summary>The shield wipes his hate list: he goes on with the closest player, and keeps the health he is at.</summary>
    [TestMethod]
    public void HeTurnsOnTheClosestPlayerAfterAShieldAndDoesNotHeal()
    {
        using var rig = new Rig();
        rig.Boss.Brain!.Hate.Add(rig.Far.Identity, 1_000_000f);
        rig.Boss.SetFightingTarget(rig.Far.Identity);
        rig.Hit(rig.Far, Melee, 7 * OnePercent);
        int health = rig.Boss.Stats.GetOrZero(CharacterStat.Health);
        rig.Tick();
        Assert.IsTrue(rig.Boss.Brain.Hate.IsEmpty, "the hate list is wiped");
        Assert.AreEqual(Identity.None, rig.Boss.FightingTarget);

        for (int i = 0; i < 8; i++)
            rig.Boss.Brain.Tick(0.5);
        Assert.AreEqual(rig.Near.Identity, rig.Boss.FightingTarget, "the closest player");
        Assert.AreEqual(health, rig.Boss.Stats.GetOrZero(CharacterStat.Health), "a wipe is no reset");
    }

    [TestMethod]
    public void AResetStartsEveryTypeAgain()
    {
        using var rig = new Rig();
        rig.Hit(rig.Near, Melee, 5 * OnePercent);
        rig.Hit(rig.Near, Fire, 5 * OnePercent);
        rig.Boss.OnReset();
        Assert.AreEqual(0, rig.Percent(CharacterStat.PercentMeleeDamage));
        Assert.AreEqual(0, rig.Percent(CharacterStat.PercentFireDamage));

        rig.Hit(rig.Near, Melee, 5 * OnePercent);
        rig.Tick();
        Assert.AreEqual(5, rig.Percent(CharacterStat.PercentMeleeDamage));
        Assert.AreEqual(0, rig.Shields().Length);
    }

    /// <summary>The counters are the server's own: a hit on any NPC sends no more stats than before.</summary>
    [TestMethod]
    public void TheCountersAreNeverSent()
    {
        using var rig = new Rig();
        rig.Boss.Stats.ClearDirty(CharacterStat.Health);
        rig.Hit(rig.Near, 0, OnePercent);
        rig.Hit(rig.Near, Melee, 3 * OnePercent);
        Assert.AreEqual(3, rig.Percent(CharacterStat.PercentMeleeDamage), "a hit without a type counts for none");
        Assert.IsFalse(rig.Boss.Stats.DrainDirty().Any(pair => (int)pair.Value1 is >= (int)CharacterStat.PercentFireDamage and <= (int)CharacterStat.TrackFireDamage));
    }

    sealed class Rig : IDisposable
    {
        static readonly Lazy<ItemTemplateCatalog> Catalog = new(() => new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger()));

        readonly ServiceProvider _services;
        internal readonly NpcCharacter Boss;
        internal readonly Player Near;
        internal readonly Player Far;
        internal DateTime Now = DateTime.UtcNow;

        internal Rig()
        {
            ItemTemplateCatalog catalog = Catalog.Value;
            if (!catalog.TryGet(AdoptDamage, out _))
                Assert.Inconclusive("The runtime items.dat lacks " + AdoptDamage + ".");
            var items = new ItemBuilder(catalog, new StubLogger());
            IInventoryRepository inventory = new StubInventoryRepository();
            var registry = new DynelRegistry();
            var locality = new PlayfieldLocality(4582, null);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(items)
                .AddSingleton(inventory)
                .BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(4582, _services);

            Boss = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 900 }, items)
            {
                Playfield = playfield, Attackable = true, Position = new Vector3(0, 0, 0)
            };
            Boss.Stats.Set(CharacterStat.Level, 300);
            Boss.Stats.Set(CharacterStat.MaxHealth, MaxHealth);
            Boss.Stats.Set(CharacterStat.Health, MaxHealth);
            Boss.Stats.Set(CharacterStat.Side, 3);
            Boss.Stats.Set(CharacterStat.BreedHostility, 100);
            // As his template has them.
            for (CharacterStat track = CharacterStat.TrackProjectileDamage; track <= CharacterStat.TrackFireDamage; track++)
                Boss.Stats.Set(track, 1);
            registry.Register(Boss);
            locality.RegisterDynel(Boss);
            NpcBrain.Create(Boss, new Vector3(0, 0, 0));

            Near = Add(1, 3);
            Far = Add(2, 9);
            // Where a debuff leaves him: the trigger 251939 broke and cast this.
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(Boss, Boss, AdoptDamage, items, inventory, Now), "Adopt Damage runs");

            Player Add(int id, float x)
            {
                Player player = TestWorld.CreatePlayer(id);
                player.Playfield = playfield;
                player.Position = new Vector3(x, 0, 0);
                player.Stats.Set(CharacterStat.Level, 220);
                player.Stats.Set(CharacterStat.MaxHealth, 20000);
                player.Stats.Set(CharacterStat.Health, 20000);
                player.Stats.Set(CharacterStat.Side, 1);
                registry.Register(player);
                locality.RegisterDynel(player);
                return player;
            }
        }

        internal int Percent(CharacterStat stat) => Boss.Stats.GetOrZero(stat);

        internal void Hit(Player attacker, int damageType, int damage)
            => Boss.ApplyDamage(attacker, damage, HitType.Normal, returnedHit: false,
                new HealthHit(HealthSource.Weapon, 0, 0, damageType, HealthResult.Hit));

        internal void Tick()
        {
            Now = Now.AddSeconds(0.1);
            NanoRuntime.Tick(Boss, Now);
            Boss.Rebase();
        }

        internal int[] Shields() => Boss.Buffs.Select(buff => buff.Id).Where(id => id is >= FirstShield and <= LastShield).ToArray();

        public void Dispose() => _services.Dispose();
    }
}
