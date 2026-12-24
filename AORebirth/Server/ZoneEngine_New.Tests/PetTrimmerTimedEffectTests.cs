namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug 1174: Trimmer - Divert Energy to Offense (88378) did nothing to a robot pet. Its TimedEffect (53014) rows were
/// stored on the pet, but only a player's rebase applied running timed effects, so the pet hit no harder and kept its
/// armour. Each case uses the trimmer's own rows (QL 200: +40 Add All Off., +40 projectile/melee/energy damage, -1000
/// projectile/melee/energy/fire AC for 5 minutes) on the owner's pet the way an item use runs them, rebases the pet as
/// the playfield does, and fails if the pet's hit or armour ignores the trimmer.
/// </summary>
[TestClass]
public sealed class PetTrimmerTimedEffectTests
{
    const int TrimmerId = 88378;
    const int TrimmerCentiseconds = 30000;
    const int WeaponDamage = 100;
    const int PetArmor = 1500;

    [TestMethod]
    public void TheTrimmerRaisesThePetsDamageAndLowersItsArmor()
    {
        using var world = new TrimmerWorld();

        Assert.AreEqual(WeaponDamage, world.PetHit(), "an untrimmed pet hits for its weapon's damage");

        world.UseTrimmer();

        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.AMSModifier));
        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.MeleeDamageModifier));
        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.ProjectileDamageModifier));
        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.EnergyDamageModifier));
        Assert.AreEqual(PetArmor - 1000, world.Pet.Stats.GetOrZero(CharacterStat.MeleeAC));
        Assert.AreEqual(PetArmor - 1000, world.Pet.Stats.GetOrZero(CharacterStat.FireAC));
        // +40 Add All Off. is AR 40 (x1.1), then +40 melee damage on top.
        Assert.AreEqual((int)(WeaponDamage * 1.1) + 40, world.PetHit(), "a trimmed pet hits harder");
    }

    [TestMethod]
    public void UsingTheTrimmerAgainRefreshesItInsteadOfStacking()
    {
        using var world = new TrimmerWorld();

        world.UseTrimmer();
        world.UseTrimmer();
        world.UseTrimmer();

        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.MeleeDamageModifier));
        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.AMSModifier));
        Assert.AreEqual(PetArmor - 1000, world.Pet.Stats.GetOrZero(CharacterStat.MeleeAC));
    }

    [TestMethod]
    public void TheTrimmerEndsAfterFiveMinutes()
    {
        using var world = new TrimmerWorld();
        world.UseTrimmer();

        world.TickEffects(DateTime.UtcNow.AddMinutes(4));
        Assert.AreEqual(40, world.Pet.Stats.GetOrZero(CharacterStat.MeleeDamageModifier), "still running at 4 minutes");

        world.TickEffects(DateTime.UtcNow.AddMinutes(5).AddSeconds(1));
        Assert.AreEqual(0, world.Pet.Stats.GetOrZero(CharacterStat.MeleeDamageModifier));
        Assert.AreEqual(0, world.Pet.Stats.GetOrZero(CharacterStat.AMSModifier));
        Assert.AreEqual(PetArmor, world.Pet.Stats.GetOrZero(CharacterStat.MeleeAC));
        Assert.AreEqual(WeaponDamage, world.PetHit(), "the pet hits as before once the trimmer ends");
    }

    /// <summary>The trimmer's TimedEffect rows as items.dat holds them for QL 200, each applied on the event target.</summary>
    static ItemTemplate Trimmer()
    {
        var rows = new List<ItemSpell>();
        foreach ((CharacterStat stat, int amount) in (ReadOnlySpan<(CharacterStat, int)>)
                 [
                     (CharacterStat.AMSModifier, 40), (CharacterStat.ProjectileDamageModifier, 40),
                     (CharacterStat.MeleeDamageModifier, 40), (CharacterStat.EnergyDamageModifier, 40),
                     (CharacterStat.ProjectileAC, -1000), (CharacterStat.MeleeAC, -1000),
                     (CharacterStat.EnergyAC, -1000), (CharacterStat.FireAC, -1000)
                 ])
            rows.Add(new ItemSpell
            {
                FunctionType = (int)FunctionType.TimedEffect,
                Target = (int)ItemTarget.Target,
                Arguments = [(int)stat, amount, TrimmerCentiseconds]
            });

        return new ItemTemplate
        {
            Id = TrimmerId,
            Name = "Trimmer - Divert Energy to Offense",
            Quality = 200,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Level] = 200 },
            SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = rows }
        };
    }

    sealed class TrimmerWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly StubItemBuilder _items = new();
        readonly Playfield _playfield;
        readonly Item _petWeapon;
        readonly NpcCharacter _enemy;

        public Player Owner { get; }
        public NpcCharacter Pet { get; }

        public TrimmerWorld()
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new ZoneEngine_New.Core.WorldSimulation.WorldSimulationAccess())
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = 4582 });
            Set(_playfield, "<ResourceId>k__BackingField", 4582);
            Set(_playfield, "_lifecycleSync", new Lock());
            Set(_playfield, "_logger", new StubLogger());
            Set(_playfield, "_serviceProvider", _services);
            Set(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());

            Owner = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 1 }, new StubLogger(), _items)
            {
                FirstName = "Trimmer"
            };
            Owner.Inventory.Apply(new CharacterHydrationResult(), 1, _items);
            Owner.Playfield = _playfield;
            Owner.Position = new Vector3(0, 0, 0);
            Owner.Stats.Set(CharacterStat.Level, 200);
            _registry.Register(Owner);

            Pet = Npc(1001, "Robot", new Vector3(2, 0, 0));
            foreach (CharacterStat ac in (ReadOnlySpan<CharacterStat>)
                     [CharacterStat.ProjectileAC, CharacterStat.MeleeAC, CharacterStat.EnergyAC, CharacterStat.FireAC])
                Pet.Stats.Set(ac, PetArmor);
            Pet.BindPet(new PetController(Owner, PetTypes.Attack, "synthetic-robot", 200, expiresUtc: null));
            Pet.Rebase();

            _enemy = Npc(2001, "Target", new Vector3(4, 0, 0));
            _petWeapon = new Item
            {
                LowId = 900174, HighId = 900174, Quality = 200,
                Definition = new ItemTemplate
                {
                    Id = 900174,
                    Quality = 200,
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.MinDamage] = WeaponDamage,
                        [CharacterStat.MaxDamage] = WeaponDamage,
                        [CharacterStat.DamageType] = 91
                    }
                }
            };
        }

        NpcCharacter Npc(int instance, string name, Vector3 at)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, _items)
            {
                Playfield = _playfield,
                Position = at,
                Name = name
            };
            npc.Stats.Set(CharacterStat.Level, 200);
            npc.Stats.Set(CharacterStat.MaxHealth, 10000);
            npc.Stats.Set(CharacterStat.Health, 10000);
            _registry.Register(npc);
            return npc;
        }

        /// <summary>The owner uses the trimmer on the pet as an item use runs it, then the playfield rebases the pet.</summary>
        public void UseTrimmer()
        {
            Assert.IsTrue(Trimmer().ExecuteOnUseSpells(Pet, new StubInventoryRepository(), _items, source: Owner));
            Pet.Rebase();
        }

        /// <summary>The pet's character tick at <paramref name="nowUtc"/> drops expired effects; the rebase follows.</summary>
        public void TickEffects(DateTime nowUtc)
        {
            typeof(Character).GetMethod("TickTimedEffects", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Pet, [nowUtc]);
            Pet.Rebase();
        }

        /// <summary>One sure, non-critical melee swing of the pet's weapon at an unarmoured enemy.</summary>
        public int PetHit()
        {
            DamageCalculator.DamageResult hit = DamageCalculator.CalculateFromWeapon(Pet, _enemy, _petWeapon,
                alwaysHits: true, canCrit: false);
            Assert.IsTrue(hit.IsHit);
            return hit.Damage;
        }

        public void Dispose() => _services.Dispose();
    }

    static void Set(object target, string name, object value)
        => (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertFailedException(target.GetType().Name + " has no field " + name)).SetValue(target, value);

    sealed class StubLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) => throw new AssertFailedException(message + ": " + exception, exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class StubItemBuilder : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount, InstanceId = instanceId,
                Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => Create(lowId, highId, quality, source, stackCount);

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class StubInventoryRepository : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => throw new NotSupportedException();
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
    }
}
