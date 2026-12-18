namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A pet put in Wait with no position, as a zone swap's re-summon restores one: the order threw (Vector3's != calls
/// Equals on its null left side), the pet stayed in Wait with no WaitPosition, and its brain's wait node threw the same
/// way on every tick, failing the playfield's whole heartbeat twice a second (v0.19.3 swap, character 1979's Engineer
/// Warbot). The pet now waits where it stands and the tick runs.
/// </summary>
[TestClass]
public sealed class PetWaitWithoutPositionTests
{
    const double Think = 0.5;

    [TestMethod]
    public void AWaitOrderWithNoPositionIsTakenAndLeavesNoPost()
    {
        using var world = new PetWorld();
        Player owner = world.Player(1, new Vector3(0, 0, 0));
        NpcCharacter pet = world.Pet(owner, 11, new Vector3(-3, 0, 0));

        pet.Pet!.Order(PetMode.Wait, at: null);

        Assert.AreEqual(PetMode.Wait, pet.Pet.Mode);
        Assert.IsNull(pet.Pet.WaitPosition);
    }

    [TestMethod]
    public void APetWaitingWithNoPostTicksAndHoldsStill()
    {
        using var world = new PetWorld();
        Player owner = world.Player(1, new Vector3(0, 0, 0));
        var at = new Vector3(-3, 0, 0);
        NpcCharacter pet = world.Pet(owner, 11, at);
        pet.Pet!.Order(PetMode.Wait, at: null);

        for (int i = 0; i < 4; i++)
            pet.Brain!.Tick(Think);

        Assert.AreEqual(at, pet.Position, "a pet waiting with no post waits where it stands");
        Assert.AreEqual(PetMode.Wait, pet.Pet.Mode);
    }

    [TestMethod]
    public void AWaitOrderAtASpotStillKeepsItsPost()
    {
        using var world = new PetWorld();
        Player owner = world.Player(1, new Vector3(0, 0, 0));
        NpcCharacter pet = world.Pet(owner, 11, new Vector3(-3, 0, 0));
        var post = new Vector3(-3, 0, 0);

        pet.Pet!.Order(PetMode.Wait, post);
        pet.Brain!.Tick(Think);

        Assert.AreEqual(post, pet.Pet.WaitPosition);
        Assert.IsFalse(ReferenceEquals(post, pet.Pet.WaitPosition), "the post is a copy, not the caller's vector");
    }

    sealed class PetWorld : IDisposable
    {
        const int PlayfieldId = 0x0FF00438;

        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;
        readonly Playfield _playfield;

        public PetWorld()
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(new GameplaySettings())
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());
            Set("<FightModes>k__BackingField", DistrictFightModes.None);
        }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        public Player Player(int id, Vector3 at)
        {
            var items = new Items();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items)
            {
                FirstName = "Owner" + id,
                Session = SilentProxy<IZoneSession>.Create()
            };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Playfield = _playfield;
            player.Position = at;
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            Place(player);
            return player;
        }

        public NpcCharacter Pet(Player owner, int id, Vector3 at)
        {
            var pet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
            {
                Playfield = _playfield,
                Attackable = true,
                Position = at
            };
            pet.Stats.Set(CharacterStat.Level, 60);
            pet.Stats.Set(CharacterStat.MaxHealth, 100);
            pet.Stats.Set(CharacterStat.Health, 100);
            Place(pet);
            var controller = new PetController(owner, PetTypes.Attack, "wait-pet", 60, expiresUtc: null);
            pet.BindPet(controller);
            NpcBrain.CreatePet(pet, controller);
            owner.OwnedPets.Add(pet);
            return pet;
        }

        void Place(Dynel dynel)
        {
            _registry.Register(dynel);
            _services.GetRequiredService<PlayfieldLocality>().RegisterDynel(dynel);
        }

        public void Dispose() => _services.Dispose();
    }

    class SilentProxy<T> : DispatchProxy where T : class
    {
        internal static T Create() => DispatchProxy.Create<T, SilentProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? returnType = targetMethod?.ReturnType;
            return returnType == null || returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
        }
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

    sealed class Items : IItemBuilder
    {
        int _next = 710000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
