namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Tradeskills;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A tradeskill whose result is an auto-consumed item (item flag Null + Can Consume, as 274728): the combine uses it
/// on the crafter, as loot, pickups and NPC gifts of one are, instead of putting it in the inventory. The used items are
/// retired in storage, the result never gets a slot or a row, and its OnUse runs once per combine.
/// </summary>
[TestClass]
public sealed class TradeskillAutoConsumedResultTests
{
    const int PlayerId = 52500001;
    const int SourceId = 248101, TargetId = 248102, AutoResultId = 248103, HeldResultId = 248104, FillerId = 248105;
    const int TargetApplyOn = 3;

    [TestMethod]
    public void TheResultIsUsedOnTheCrafterAndNeverHeld()
    {
        using var rig = new Rig(AutoResultId);
        Container page = rig.Player.Inventory.Inventory;
        Item source = rig.Add(page, page.Offset, SourceId);
        Item target = rig.Add(page, page.Offset + 1, TargetId);

        Assert.AreEqual(TradeskillService.CombineOutcome.Combined, rig.Combine(page.Offset, page.Offset + 1));

        Assert.AreEqual(80, rig.Player.Stats.GetOrZero(CharacterStat.Health), "the result's OnUse ran once on the crafter");
        Assert.AreEqual(0, page.Content.Count, "neither the used items nor the result is in the inventory");
        Assert.AreEqual(0, rig.Player.Inventory.Overflow.Content.Count, "the result is not parked in overflow");
        Assert.IsFalse(rig.Sent.OfType<TemplateActionMessage>().Any() || rig.Sent.OfType<ContainerAddItem>().Any(),
            "the client is not told a result arrived");
        CollectionAssert.AreEquivalent(new[] { page.Offset, page.Offset + 1 },
            rig.Sent.OfType<CharacterActionMessage>().Where(m => m.Action == CharacterActionType.DeleteItem)
                .Select(m => m.Target.Instance).ToArray(), "the client deletes both used items");

        rig.WaitStored();
        CollectionAssert.AreEquivalent(new[] { source.InstanceId, target.InstanceId }, rig.Store.Retired.ToArray(),
            "storage retires both used items, as memory did");
        Assert.AreEqual(0, rig.Store.Inserted.Count, "the result never gets a row");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void TheSameCombineCannotBeUsedTwice()
    {
        using var rig = new Rig(AutoResultId);
        Container page = rig.Player.Inventory.Inventory;
        rig.Add(page, page.Offset, SourceId);
        rig.Add(page, page.Offset + 1, TargetId);

        Assert.AreEqual(TradeskillService.CombineOutcome.Combined, rig.Combine(page.Offset, page.Offset + 1));
        Assert.AreNotEqual(TradeskillService.CombineOutcome.Combined, rig.Combine(page.Offset, page.Offset + 1),
            "a replayed combine on the emptied slots does nothing");

        Assert.AreEqual(80, rig.Player.Stats.GetOrZero(CharacterStat.Health), "the result was used once");
        rig.WaitStored();
        Assert.AreEqual(2, rig.Store.Retired.Count);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AFullInventoryDoesNotStopTheCombine()
    {
        // The recipe keeps the target, and the source is in a full inventory's slot: no slot is free before or after.
        using var rig = new Rig(AutoResultId, consumeTarget: false);
        Container page = rig.Player.Inventory.Inventory;
        Item source = rig.Add(page, page.Offset, SourceId);
        Item target = rig.Add(page, page.Offset + 1, TargetId);
        for (int slot = page.Offset + 2; slot < page.Offset + page.Capacity; slot++)
            rig.Add(page, slot, FillerId);

        Assert.AreEqual(TradeskillService.CombineOutcome.Combined, rig.Combine(page.Offset, page.Offset + 1));

        Assert.AreEqual(80, rig.Player.Stats.GetOrZero(CharacterStat.Health));
        Assert.IsFalse(page.Content.Values.Contains(source));
        Assert.AreSame(target, page.Content[page.Offset + 1], "the kept target stays");
        Assert.IsFalse(page.Content.Values.Any(item => item.LowId == AutoResultId));
        rig.WaitStored();
        CollectionAssert.AreEquivalent(new[] { source.InstanceId }, rig.Store.Retired.ToArray());
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void AnOrdinaryResultIsStillHeldAndNotUsed()
    {
        using var rig = new Rig(HeldResultId);
        Container page = rig.Player.Inventory.Inventory;
        rig.Add(page, page.Offset, SourceId);
        rig.Add(page, page.Offset + 1, TargetId);

        Assert.AreEqual(TradeskillService.CombineOutcome.Combined, rig.Combine(page.Offset, page.Offset + 1));

        Assert.AreEqual(50, rig.Player.Stats.GetOrZero(CharacterStat.Health), "an ordinary result is not used");
        Assert.AreEqual(HeldResultId, page.Content[page.Offset].LowId);
        rig.WaitStored();
        Assert.AreEqual(1, rig.Store.Inserted.Count, "the held result gets its row");
        rig.AssertNoFailure();
    }

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly Session Session = new();
        internal readonly Player Player;
        internal readonly Items ItemBuilder = new();
        internal readonly Store Store = new();
        internal readonly TradeskillRecipe Recipe;
        internal readonly TradeskillService Tradeskills;
        readonly InventoryFlushService _flush;
        int _nextInstance = 52510000;
        int _expectedBatches;

        internal Rig(int resultId, bool consumeTarget = true)
        {
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, Log, ItemBuilder) { FirstName = "Crafter" };
            Player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, ItemBuilder);
            Player.Stats.Set(CharacterStat.MaxHealth, 100, StatDetail.Base, dirty: false);
            Player.Stats.Set(CharacterStat.Health, 50, StatDetail.Base, dirty: false);
            Player.EnterOnline(Session);

            Player crafter = Player;
            _flush = new InventoryFlushService(id => id == PlayerId ? crafter : null, () => [crafter], Store, Log);
            var actions = new InventoryActionService(Store, _flush, new Ids(), Log);

            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(playfield, new Identity { Type = IdentityType.Playfield2, Instance = 801 });
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(playfield, new ServiceCollection()
                    .AddSingleton(Fake<IInventoryRepository>(_ => null)).AddSingleton<IItemBuilder>(ItemBuilder)
                    .AddSingleton(new PlayfieldLocality(801, null))
                    .BuildServiceProvider());
            Player.Playfield = playfield;

            Recipe = new TradeskillRecipe
            {
                Key = "auto-consumed-result", Source = [SourceId], Target = [TargetId],
                Result = new TradeskillResult { LowId = resultId, HighId = resultId },
                ResultQl = TradeskillResultQl.Fixed, FixedQl = 1, ConsumeSource = true, ConsumeTarget = consumeTarget
            };
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "auto-consumed-result-" + Guid.NewGuid().ToString("N"));
            Tradeskills = new TradeskillService(new TradeskillCatalog([Recipe]), actions, ItemBuilder,
                Fake<IItemTemplateCatalog>(_ => null), Log, Fake<IGameData>(method => method.Name == "get_RootPath" ? root : null));
        }

        internal IEnumerable<MessageBody> Sent => Session.Sent;

        internal TradeskillService.CombineOutcome Combine(int sourceSlot, int targetSlot)
        {
            TradeskillService.CombineOutcome outcome = Tradeskills.TryCombineDrag(Player,
                new Identity { Type = IdentityType.Inventory, Instance = sourceSlot },
                new Identity { Type = IdentityType.Inventory, Instance = targetSlot });
            if (outcome == TradeskillService.CombineOutcome.Combined)
                _expectedBatches++;
            return outcome;
        }

        internal Item Add(Container page, int slot, int lowId)
        {
            Item item = ItemBuilder.Create(lowId, lowId, 1, ItemSource.Loot, instanceId: Interlocked.Increment(ref _nextInstance));
            item.IsPersisted = true;
            Assert.IsTrue(page.Add(slot, item));
            return item;
        }

        internal void WaitStored()
        {
            _flush.HardFlush(Player);
            Assert.IsTrue(SpinWait.SpinUntil(() => Store.Batches >= _expectedBatches, TimeSpan.FromSeconds(10)),
                "the combine's transaction was stored");
        }

        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, Log.Problems);
            Assert.IsFalse(Player.IsPersistenceQuarantined);
        }

        public void Dispose() => _flush.Dispose();
    }

    static T Fake<T>(Func<MethodInfo, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? value = Handler!(targetMethod!);
            if (value != null || targetMethod!.ReturnType == typeof(void) || !targetMethod.ReturnType.IsValueType)
                return value;
            return Activator.CreateInstance(targetMethod.ReturnType);
        }
    }

    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence
    {
        internal readonly ConcurrentBag<int> Retired = new();
        internal readonly ConcurrentBag<int> Inserted = new();
        int _batches;

        internal int Batches => Volatile.Read(ref _batches);

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }

        public void Persist(TradePersistenceBatch batch) { }

        public void Persist(InventoryMutationBatch batch)
        {
            foreach (ItemInstanceRecord insert in batch.Inserts)
                Inserted.Add(insert.InstanceId);
            foreach (ItemLocationUpdate update in batch.Locations.Where(u => u.ContainerType == (int)IdentityType.None))
                Retired.Add(update.InstanceId);
            Interlocked.Increment(ref _batches);
        }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly ConcurrentQueue<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Enqueue(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Enqueue(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Templates: <see cref="AutoResultId"/> is auto-consumed and heals 30 on use; the rest are plain.</summary>
    sealed class Items : IItemBuilder
    {
        int _next = 52520000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
        {
            if (lowId != AutoResultId)
                return new ItemTemplate { Id = lowId, Quality = quality, Name = "item " + lowId };
            return new ItemTemplate
            {
                Id = lowId, Quality = quality, Name = "item " + lowId, Flags = (int)ItemFlags.Null,
                Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = unchecked((int)(uint)CanFlags.Consume) },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.Hit, Target = TargetApplyOn,
                            Arguments = [(int)CharacterStat.Health, 30, 30, 0]
                        }
                    ]
                }
            };
        }

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 52530000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
