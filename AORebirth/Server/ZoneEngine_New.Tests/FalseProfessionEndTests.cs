#nullable enable

using System;
using System.Collections.Generic;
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

namespace ZoneEngine_New.Tests;

/// <summary>
/// rubi-ka.org bug #940: an Enforcer HP buff cast under False Profession: Enforcer (32041) stayed after the false
/// profession ended. 32041 ends with OnTerminate RemoveNanoStrain 1055 on its user; the "Mongo's" HP buffs (Troll 95698
/// ... Kraken 273322) are strain 151 and hold nano line 1055 as StackingLine3, which the strain removal never looked at.
/// </summary>
[TestClass]
public sealed class FalseProfessionEndTests
{
    const int FalseProfessionEnforcer = 32041;
    const int TrollHpBuff = 95698;
    const int OtherBuff = 81000;
    const int EnforcerOnlyLine = 1055;

    [TestMethod]
    public void TheEnforcerHpBuffEndsWhenFalseProfessionEnforcerEnds()
    {
        using var rig = new Rig();
        Land(rig.Player, Nano(FalseProfessionEnforcer, strain: 900,
            terminate: [new ItemSpell
            {
                FunctionType = (int)FunctionType.RemoveNanoStrain, Target = (int)ItemTarget.User,
                Arguments = [EnforcerOnlyLine], Requirements = []
            }]));
        Land(rig.Player, Nano(TrollHpBuff, strain: 151, stackingLine3: EnforcerOnlyLine));
        Land(rig.Player, Nano(OtherBuff, strain: 152));

        // The false profession runs out (a strip runs its OnTerminate as expiry does).
        Assert.IsTrue(NanoRuntime.StripBuff(rig.Player, FalseProfessionEnforcer));

        Assert.IsFalse(rig.Player.TryGetBuff(TrollHpBuff, out _), "the Enforcer HP buff goes with the false profession");
        Assert.IsTrue(rig.Player.TryGetBuff(OtherBuff, out _), "a buff off nano line 1055 stays");
    }

    [TestMethod]
    public void AStrainRemovalStillTakesABuffOfThatStrain()
    {
        using var rig = new Rig();
        Land(rig.Player, Nano(TrollHpBuff, strain: 151, stackingLine3: EnforcerOnlyLine));
        Land(rig.Player, Nano(OtherBuff, strain: 152));

        Assert.IsTrue(NanoRuntime.TryStripStrain(rig.Player, 151));

        Assert.IsFalse(rig.Player.TryGetBuff(TrollHpBuff, out _));
        Assert.IsTrue(rig.Player.TryGetBuff(OtherBuff, out _));
        Assert.IsFalse(NanoRuntime.TryStripStrain(rig.Player, 0), "an empty strain takes nothing");
        Assert.IsTrue(rig.Player.TryGetBuff(OtherBuff, out _));
    }

    static void Land(Player player, NanoSpell nano)
    {
        BuffApplyDecision decision = player.TryApplyBuff(nano, player.Identity, DateTime.UtcNow, out Buff? applied, out _);
        Assert.IsTrue(decision is BuffApplyDecision.Apply or BuffApplyDecision.Replace, "fixture: nano " + nano.Id + " lands (" + decision + ")");
        Assert.IsNotNull(applied);
    }

    static NanoSpell Nano(int id, int strain, int stackingLine3 = 0, List<ItemSpell>? terminate = null)
    {
        var stats = new Dictionary<CharacterStat, int>
        {
            [CharacterStat.TimeExist] = 60000,
            [CharacterStat.Level] = 10,
            [CharacterStat.MetaType] = strain,
            [CharacterStat.Can] = (int)CanFlags.ApplyOnFriendly
        };
        if (stackingLine3 > 0)
            stats[CharacterStat.StackingLine3] = stackingLine3;
        var spells = new Dictionary<EventType, List<ItemSpell>>();
        if (terminate != null)
            spells[EventType.OnTerminate] = terminate;
        return NanoSpell.From(new ItemTemplate { Id = id, Name = "Nano " + id, Quality = 1, Stats = stats, SpellList = spells, CanCancel = true });
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        readonly ServiceProvider _services;

        internal Rig()
        {
            var logger = new Logger();
            var items = new Items();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 7421 }, logger, items) { FirstName = "Fixer" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 7421, items);
            Player.Stats.Set(CharacterStat.MaxNCU, 500);
            Player.Stats.Set(CharacterStat.Level, 150);

            var registry = new DynelRegistry();
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4582, null))
                .AddSingleton<IInventoryRepository>(new NoRows())
                .AddSingleton<IItemBuilder>(items)
                .BuildServiceProvider();
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4582 });
            Set(playfield, "_serviceProvider", _services);
            Set(playfield, "_dynelRegistry", registry);
            Set(playfield, "_logger", logger);
            Set(playfield, "_pendingStatRebases", new System.Collections.Concurrent.ConcurrentDictionary<Character, byte>());
            Set(playfield, "_lifecycleSync", new System.Threading.Lock());
            Player.Playfield = playfield;
            Player.Position = new Vector3(10f, 0f, 10f);
            registry.Register(Player);
        }

        public void Dispose() => _services.Dispose();
    }

    static void Set(object target, string name, object value)
    {
        for (Type? at = target.GetType(); at != null; at = at.BaseType)
        {
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
            {
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().Name, name);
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
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => Create(lowId, highId, quality, source, stackCount);

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class NoRows : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => 1;
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) { }
    }
}
