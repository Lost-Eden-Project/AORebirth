namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using CharacterStat = ZoneEngine_New.Core.Characters.CharacterStat;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A nano that hands out a unique item is refused, before it costs anything, when the character it gives the item to
/// already holds it. That is the target for A Shirt for You (288603, SpawnItem on Target), whose caster was refused for
/// wearing the shirt (team request #231), and the caster for a pet shell, whoever is selected.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class UniqueGiftNanoTests
{
    const int GiftNano = 34001;
    const int ShellNano = 34002;
    /// <summary>A shell for the caster and a little healing for the target: not self-only, so the target stays selected.</summary>
    const int ShellAndHealNano = 34003;
    const int ShirtId = 34100;
    const int Cost = 50;

    static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void ACasterWhoHoldsTheShirtGivesOneToAPlayerWithoutIt()
    {
        using var world = new World();
        Player caster = world.Player(1, holdsShirt: true);
        Player target = world.Player(2);

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(caster, GiftNano, target.Identity, Now));

        Assert.AreEqual(1, Shirts(target), "the target got the shirt");
        Assert.AreEqual(1, Shirts(caster), "the caster kept their one");
        Assert.AreEqual(500 - Cost, caster.Stats.GetOrZero(CharacterStat.CurrentNano));

        Assert.AreEqual(NanoCastRefusal.UniqueItemHeld, NanoRuntime.TryStartCast(caster, GiftNano, target.Identity, Now.AddMinutes(1)));
        Assert.AreEqual(1, Shirts(target), "casting again gives no second one");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ATargetWhoHoldsTheShirtIsRefusedBeforeAnythingIsSpent(bool casterHoldsItToo)
    {
        using var world = new World();
        Player caster = world.Player(1, casterHoldsItToo);
        Player target = world.Player(2, holdsShirt: true);

        Assert.AreEqual(NanoCastRefusal.UniqueItemHeld, NanoRuntime.TryStartCast(caster, GiftNano, target.Identity, Now));

        Assert.AreEqual(500, caster.Stats.GetOrZero(CharacterStat.CurrentNano), "no nano is spent");
        Assert.IsNull(caster.PendingCast);
        Assert.AreEqual(1, Shirts(target));
        Assert.IsTrue(Sent(caster).OfType<FeedbackMessage>().Any(m => m.MessageId == ClientFeedback.TargetHasUniqueItem),
            "the caster is told the target has it");
        Assert.IsFalse(Sent(caster).OfType<FormatFeedbackMessage>().Any(), "not that they have it themselves");
        Assert.AreEqual(0, Sent(target).Count, "the target is not bothered");
    }

    [TestMethod]
    public void TheShirtCastOnOneselfFollowsOnesOwnItems()
    {
        using var world = new World();
        Player caster = world.Player(1);

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(caster, GiftNano, caster.Identity, Now));
        Assert.AreEqual(1, Shirts(caster));
        Assert.AreEqual(NanoCastRefusal.UniqueItemHeld, NanoRuntime.TryStartCast(caster, GiftNano, caster.Identity, Now.AddMinutes(1)));
        Assert.IsTrue(Sent(caster).OfType<FormatFeedbackMessage>().Any(), "You already have this unique item");
        Assert.AreEqual(1, Shirts(caster));
    }

    [TestMethod]
    [DataRow(ShellNano)]
    [DataRow(ShellAndHealNano)]
    public void ANanoThatGivesTheCasterAnItemReadsTheCasterWhoeverIsSelected(int nano)
    {
        using var world = new World();
        Player holder = world.Player(1, holdsShirt: true);
        Player other = world.Player(2);

        Assert.AreEqual(NanoCastRefusal.UniqueItemHeld, NanoRuntime.TryStartCast(holder, nano, other.Identity, Now));
        Assert.AreEqual(500, holder.Stats.GetOrZero(CharacterStat.CurrentNano));
        Assert.IsTrue(Sent(holder).OfType<FormatFeedbackMessage>().Any(), "You already have this unique item");

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(other, nano, holder.Identity, Now), "the target's items do not matter");
        Assert.AreEqual(1, Shirts(other));
        Assert.AreEqual(1, Shirts(holder));
    }

    /// <summary>Two casters' bars run at once at a target without the shirt: both start, one shirt comes of it.</summary>
    [TestMethod]
    public void TwoCastsRunningAtOnceGiveOneShirt()
    {
        using var world = new World(attackDelay: 300);
        Player first = world.Player(1, holdsShirt: true);
        Player second = world.Player(3);
        Player target = world.Player(2);

        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(first, GiftNano, target.Identity, Now));
        Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(second, GiftNano, target.Identity, Now));
        Assert.AreEqual(0, Shirts(target), "fixture: the bars are still running");
        NanoRuntime.Tick(first, Now.AddSeconds(10));
        Assert.AreEqual(1, Shirts(target));
        NanoRuntime.Tick(second, Now.AddSeconds(10));

        Assert.IsNull(second.PendingCast, "the second bar finished");
        Assert.AreEqual(1, Shirts(target));
        Assert.AreEqual(0, Shirts(second));
    }

    static int Shirts(Player player) => player.Inventory.EnumerateOwnedItems(null, includeBank: true).Count(item => item.LowId == ShirtId);

    static List<LostEden.Protocol.Messages.MessageBody> Sent(Player player) => ((RecordingZoneSession)player.Session!).Sent;

    static ItemTemplate Give(int id, ItemTarget receiver, int attackDelay, params ItemSpell[] more) => TestNanos.Create(id, durationCentiseconds: 0,
        nanoPointCost: Cost, attackDelay: attackDelay,
        modifiers:
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.SpawnItem, Target = (int)receiver, TickCount = 1,
                Arguments = ["SHRT", 1, 1, 0, 1, 0, 0, 0], Requirements = []
            },
            .. more
        ]);

    sealed class World : IDisposable
    {
        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly StubItemBuilder _items;

        internal World(int attackDelay = 0)
        {
            var catalog = new StubCatalog().Add(ShirtId, 1, flags: (int)ItemFlags.Unique);
            _items = new StubItemBuilder().Add(catalog.Require(ShirtId))
                .Add(Give(GiftNano, ItemTarget.Target, attackDelay)).Add(Give(ShellNano, ItemTarget.User, attackDelay))
                .Add(Give(ShellAndHealNano, ItemTarget.User, attackDelay, new ItemSpell
                {
                    FunctionType = (int)FunctionType.Hit, Target = (int)ItemTarget.Target, TickCount = 1,
                    Arguments = [(int)CharacterStat.Health, 1, 1, 0], Requirements = []
                }));
            Assert.IsFalse(NanoSpell.From(_items.CreateTemplate(ShellAndHealNano, ShellAndHealNano, 1)).IsSelfOnly, "fixture");
            var data = new StubGameData(new HashItemCatalog(new(), new() { ["SHRT"] = new HashInstance("SHRT", [ShirtId]) }));
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(new GameplaySettings())
                .AddSingleton<IGameData>(data)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IInventoryRepository>(new NothingStored())
                .AddSingleton(new HashItemMinter(data, catalog, _items))
                .BuildServiceProvider();
            _playfield = BarePlayfield.Create(4582, _services);
        }

        internal Player Player(int id, bool holdsShirt = false)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = _playfield;
            player.Position = new Vector3(id, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.MaxHealth, 1000);
            player.Stats.Set(CharacterStat.Health, 1000);
            player.Stats.Set(CharacterStat.MaxNCU, 60);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 500);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            // This playfield has no floor to land on: stand the body where it is, or it falls and may not cast.
            object body = typeof(CharacterMotor).GetField("_sim", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player.Motor)!;
            body.GetType().GetMethod("LandNow")!.Invoke(body, [0f]);
            Assert.IsTrue(player.TryAddUploadedNano(GiftNano) && player.TryAddUploadedNano(ShellNano)
                && player.TryAddUploadedNano(ShellAndHealNano), "fixture");
            if (holdsShirt)
                player.Inventory.Inventory.Content[70] = _items.CreateWithNewInstance(ShirtId, ShirtId, 1, ItemSource.Other);
            _registry.Register(player);
            session.Sent.Clear();
            return player;
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>Nothing in the bank or a bag; a cast writes no rows itself.</summary>
    sealed class NothingStored : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
    }
}
