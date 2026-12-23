namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

/// <summary>
/// Armor that grows with its wearer changes its quality as it is put on. Put on before it was ever stored (looted and worn
/// within the save delay), the quality change named a row that did not exist: storage refused the whole save, the armor was
/// lost and the player disconnected.
/// </summary>
[TestClass]
public sealed class LevelingArmorSaveTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LevelingArmorWornBeforeOrAfterItsFirstSaveIsStoredAtItsNewQuality(bool stored)
    {
        using var rig = new Rig();
        Item armor = rig.Wear(stored);

        Assert.IsTrue(rig.Moves.RescaleLevelingArmor(rig.Player), "the armor grows to the wearer's level");
        rig.Flush.HardFlush(rig.Player);

        Item worn = rig.Player.Inventory.Armor.Content[rig.Slot];
        Assert.AreEqual(armor.InstanceId, worn.InstanceId);
        Assert.AreEqual(60, worn.Quality);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, "the player stays connected");
        Assert.AreEqual((60, (int)IdentityType.ArmorPage, rig.Slot), rig.Store.Rows[armor.InstanceId], "storage holds what is worn");
        Assert.AreEqual(1, rig.Store.Rows.Count);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player = TestWorld.CreatePlayer(52400001);
        internal readonly Store Store = new();
        internal readonly InventoryFlushService Flush;
        internal readonly InventoryMoveService Moves;
        readonly ServiceProvider _services;

        internal int Slot => Player.Inventory.Armor.Offset;

        internal Rig()
        {
            var log = new StubLogger();
            Player.Stats.Set(CharacterStat.Level, 60);
            var session = new RecordingZoneSession { State = ZoneEngine_New.Core.Network.SessionState.InPlay };
            session.BindPlayer(Player);
            Player.Session = session;
            Flush = new InventoryFlushService(_ => null, () => [Player], Store, log);
            var actions = new InventoryActionService(Store, Flush, new Ids(), log);
            Moves = new InventoryMoveService(log, Flush, actions);
            _services = new ServiceCollection().AddSingleton(new DynelRegistry()).AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton<IItemBuilder>(new StubItemBuilder()).AddSingleton(Flush).AddSingleton(actions).AddSingleton(Moves).BuildServiceProvider();
            Player.Playfield = BarePlayfield.Create(4582, _services);
        }

        /// <summary>Leveling armor of quality 1 in the first armor slot: stored, or looted a moment ago.</summary>
        internal Item Wear(bool stored)
        {
            Item armor = TestWorld.CreateItem(lowId: 5300, highId: 5300, instanceId: 52410001);
            armor.Definition.Stats[CharacterStat.MoreFlags] = 0x800;
            armor.IsPersisted = stored;
            Assert.IsTrue(Player.Inventory.Armor.Add(Slot, armor));
            if (stored)
                Store.Rows[armor.InstanceId] = (1, (int)IdentityType.ArmorPage, Slot);
            else
                Player.Inventory.MarkDirty(armor, Player.Inventory.Armor, Slot);
            return armor;
        }

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 52420000;
        public int Allocate() => ++_next;
    }

    /// <summary>item_instances with the DAO's rule: a quality change must name a row that still has the expected quality.</summary>
    sealed class Store : ICharacterCoalesceCommit, IInventoryMutationPersistence
    {
        internal readonly Dictionary<int, (int Quality, int Type, int Slot)> Rows = new();

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
            => Write(inserts, updates);

        public void Persist(InventoryMutationBatch batch)
        {
            // As MySqlCharacterPersistenceDao.CommitInventoryMutation: the rows first, then the qualities, or none of it.
            var before = new Dictionary<int, (int Quality, int Type, int Slot)>(Rows);
            Write(batch.Inserts, batch.Locations);
            foreach (ItemQualityUpdate quality in batch.Qualities)
            {
                if (!Rows.TryGetValue(quality.InstanceId, out var row) || row.Quality != quality.ExpectedQuality)
                {
                    Rows.Clear();
                    foreach (var stored in before)
                        Rows.Add(stored.Key, stored.Value);
                    throw new InvalidOperationException("Item quality changed for InstanceId=" + quality.InstanceId);
                }
                Rows[quality.InstanceId] = row with { Quality = quality.FinalQuality };
            }
        }

        void Write(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
        {
            foreach (ItemInstanceRecord insert in inserts)
                Rows.Add(insert.InstanceId, (insert.Quality, insert.ContainerType, insert.ContainerPlacement));
            foreach (ItemLocationUpdate update in updates)
                Rows[update.InstanceId] = Rows[update.InstanceId] with { Type = update.ContainerType, Slot = update.ContainerPlacement };
        }
    }
}
