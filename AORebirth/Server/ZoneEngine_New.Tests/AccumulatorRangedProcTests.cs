namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #795: the Trader perk Accumulator 210830 fired on melee hits. It writes its proc to the stat slots (ProcNano1
/// 210941, ProcChance1 17) with ProcInitiative1 4, and its text says it fires "when attacking with ranged weapons"; Agent
/// Toxic Shock 226911 sets the same 4 ("This will only occur on ranged attacks"). A slot with ProcInitiative 4 now fires
/// only on a hit from a ranged weapon (AmmoType 1 or more); fists and melee weapons never fire it. Other slots fire on
/// any weapon as before (Keeper Sanctifier 210484 carries 3). The proc here is a 100% self heal so a firing shows.
/// </summary>
[TestClass]
public sealed class AccumulatorRangedProcTests
{
    const int ProcNano = 900210;
    const int RangedOnly = 4;
    const int Heal = 50;

    [TestMethod]
    public void ARangedOnlyStatProcNeverFiresOnAMeleeHitOrAFist()
    {
        using var world = new World();
        Player trader = world.NewPlayer(7951, procInitiative: RangedOnly);
        NpcCharacter enemy = world.NewNpc(7952);

        ProcRules.OnWeaponHit(trader, enemy, Weapon(ammoType: 0));
        ProcRules.OnWeaponHit(trader, enemy, weapon: null);

        Assert.AreEqual(1000, trader.Stats.GetOrZero(CharacterStat.Health), "No proc from a melee weapon or a fist.");
    }

    [TestMethod]
    public void ARangedOnlyStatProcFiresOnARangedHit()
    {
        using var world = new World();
        Player trader = world.NewPlayer(7951, procInitiative: RangedOnly);
        NpcCharacter enemy = world.NewNpc(7952);

        ProcRules.OnWeaponHit(trader, enemy, Weapon(ammoType: 1));

        Assert.AreEqual(1000 + Heal, trader.Stats.GetOrZero(CharacterStat.Health), "A ranged hit fires the proc.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public void AnyOtherStatProcStillFiresOnAMeleeHit(int procInitiative)
    {
        using var world = new World();
        Player keeper = world.NewPlayer(7951, procInitiative);
        NpcCharacter enemy = world.NewNpc(7952);

        ProcRules.OnWeaponHit(keeper, enemy, Weapon(ammoType: 0));

        Assert.AreEqual(1000 + Heal, keeper.Stats.GetOrZero(CharacterStat.Health));
    }

    /// <summary>A hand weapon: ItemClass Weapon; AmmoType 0 is melee, 1 or more ranged (the client's split).</summary>
    static Item Weapon(int ammoType) => new()
    {
        LowId = 900300,
        HighId = 900300,
        Quality = 1,
        Definition = new ItemTemplate
        {
            Id = 900300,
            Quality = 1,
            Name = ammoType > 0 ? "Pistol" : "Sword",
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.ItemClass] = (int)ItemClass.Weapon,
                [CharacterStat.AmmoType] = ammoType
            }
        }
    };

    /// <summary>The proc nano: an instant heal of its holder (every function names the Wearer, so it is the holder's own).</summary>
    static ItemTemplate ProcTemplate() => new()
    {
        Id = ProcNano,
        Name = "Proc " + ProcNano,
        Quality = 1,
        Stats = new Dictionary<CharacterStat, int> { [CharacterStat.TimeExist] = 0, [CharacterStat.Level] = 0 },
        SpellList = new Dictionary<EventType, List<ItemSpell>>
        {
            [EventType.OnUse] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Hit,
                    Target = (int)ItemTarget.Wearer,
                    TickCount = 1,
                    Arguments = [(int)CharacterStat.Health, Heal, Heal, 0]
                }
            ]
        }
    };

    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly Items _items = new();

        public World()
        {
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, new System.Threading.Lock());
            typeof(PlayfieldManager).GetField("_playersByCharacterId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, new Dictionary<int, Player>());
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            _services = new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(manager)
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton(NoInventoryRepository())
                .BuildServiceProvider();
            Set(_playfield, "_serviceProvider", _services);
            Set(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_playfield, "_lifecycleSync", new System.Threading.Lock());
            Set(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4582 });
            Set(_playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
        }

        /// <summary>A player whose proc slot 1 holds the proc at 100% with <paramref name="procInitiative"/>, as Accumulator writes it.</summary>
        public Player NewPlayer(int id, int procInitiative)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), _items)
            {
                FirstName = "Trader" + id
            };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 150, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxHealth, 5000, StatDetail.Base);
            player.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.ProcNano1, ProcNano, StatDetail.Base);
            player.Stats.Set(CharacterStat.ProcChance1, 100, StatDetail.Base);
            player.Stats.Set(CharacterStat.ProcInitiative1, procInitiative, StatDetail.Base);
            player.EnterOnline(new Session());
            player.Playfield = _playfield;
            player.Position = new Vector3(10, 4, 12);
            return player;
        }

        public NpcCharacter NewNpc(int id)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, _items);
            npc.Stats.Set(CharacterStat.Level, 150, StatDetail.Base);
            npc.Stats.Set(CharacterStat.MaxHealth, 5000, StatDetail.Base);
            npc.Stats.Set(CharacterStat.Health, 5000, StatDetail.Base);
            npc.Playfield = _playfield;
            npc.Position = new Vector3(11, 4, 12);
            return npc;
        }

        public void Dispose() => _services.Dispose();

        static void Set(Playfield playfield, string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => throw new NotSupportedException();

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => lowId == ProcNano ? ProcTemplate() : new() { Id = 0, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException("ERROR " + message);
        public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    static IInventoryRepository NoInventoryRepository()
        => Fake<IInventoryRepository>((method, _) => method.ReturnType.IsValueType && method.ReturnType != typeof(void)
            ? Activator.CreateInstance(method.ReturnType)
            : null);

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
