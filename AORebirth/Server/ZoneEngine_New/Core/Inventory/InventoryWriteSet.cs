namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;
    using LostEden.Protocol.GameData;
    using ZoneEngine_New.Core.Data;

    /// <summary>
    /// The rows one queued inventory transaction writes for one character, complete when it is queued on the tick: the
    /// dirty inventory as it stands then (<see cref="Capture"/>) with the plan's own rows over it (places and retires,
    /// with whether each item had a row). Storage so goes through states memory has been in: a row written into a slot
    /// always has the row that left that slot moved by the same transaction or an earlier one, and nothing that happens
    /// after the plan is written ahead of what was queued before it. A retry writes the same rows again.
    /// </summary>
    /// <remarks>
    /// An item whose insert is queued counts as persisted from the moment it is queued (<see cref="Item.IsPersisted"/>),
    /// so a dirty entry made for it afterwards resolves to a location update, written behind that insert. A dirty entry
    /// made while the plan was being applied (<see cref="PlayerInventory.DirtySequence"/>) wins over the plan's place.
    /// </remarks>
    internal sealed class InventoryWriteSet
    {
        readonly Dictionary<int, ItemInstanceRecord> _inserts = new();
        readonly Dictionary<int, ItemLocationUpdate> _locations = new();
        readonly Dictionary<int, long> _sequences = new();
        readonly HashSet<int> _nanos = new();

        public IReadOnlyCollection<ItemInstanceRecord> Inserts => _inserts.Values;

        public IReadOnlyCollection<ItemLocationUpdate> Locations => _locations.Values;

        public int[] UploadedNanos => [.. _nanos];

        public bool IsEmpty => _inserts.Count == 0 && _locations.Count == 0 && _nanos.Count == 0;

        /// <summary>
        /// Takes everything the character has dirty now, for a transaction queued in the same gate section. The rows it
        /// inserts count as persisted from here on. The caller holds the player's persistence gate until it has queued
        /// the transaction, so the lane's own dirty flush cannot run in between.
        /// </summary>
        public static InventoryWriteSet Capture(Entities.Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!System.Threading.Monitor.IsEntered(player.PersistenceGate))
                throw new InvalidOperationException("Capturing dirty inventory requires the player's persistence gate.");
            var writes = new InventoryWriteSet();
            PlayerInventory.InventoryDirtyFlush? taken = player.Inventory.TakeDirty();
            taken?.MarkNewlyPersisted();
            writes.Fold(taken, player.DrainDirtyUploadedNanos());
            return writes;
        }

        /// <summary>A stored row moves to <paramref name="location"/>, whatever was folded for it before.</summary>
        public void Relocate(ItemLocationUpdate location)
        {
            _inserts.Remove(location.InstanceId);
            _locations[location.InstanceId] = location;
        }

        /// <summary>Folds a dirty flush taken after everything already folded: its entries win over earlier folds.</summary>
        public void Fold(PlayerInventory.InventoryDirtyFlush? newer, IReadOnlyList<int> newerNanos)
        {
            foreach (int nano in newerNanos)
                _nanos.Add(nano);
            if (newer == null)
                return;
            foreach (ItemInstanceRecord insert in newer.Inserts)
            {
                _locations.Remove(insert.InstanceId);
                _inserts[insert.InstanceId] = insert;
                _sequences[insert.InstanceId] = newer.SequenceOf(insert.InstanceId);
            }
            foreach (ItemLocationUpdate update in newer.Updates)
            {
                if (_inserts.TryGetValue(update.InstanceId, out ItemInstanceRecord? queued))
                    _inserts[update.InstanceId] = ReHome(queued, update.ContainerType, update.ContainerInstance, update.ContainerPlacement, update.StackCount,
                        update.ExpiresAtUtcTicks);
                else
                    _locations[update.InstanceId] = update;
                _sequences[update.InstanceId] = newer.SequenceOf(update.InstanceId);
            }
        }

        /// <summary>
        /// The plan (made at <paramref name="planSequence"/>) puts <paramref name="item"/> at a place with
        /// <paramref name="count"/>. A dirty entry made for it after the plan is newer and stays; otherwise an item that
        /// had no row when the plan was made is inserted there, one that had a row is moved there.
        /// </summary>
        public void Place(Item item, bool hadRow, Identity container, int placement, int count, long planSequence)
        {
            ArgumentNullException.ThrowIfNull(item);
            int id = item.InstanceId;
            bool newerFolded = _sequences.TryGetValue(id, out long sequence) && sequence > planSequence;
            if (hadRow)
            {
                if (!newerFolded)
                {
                    _inserts.Remove(id);
                    // With its clock: a traded item's giver may still have had this login's deadline waiting to be stored.
                    _locations[id] = new ItemLocationUpdate(id, (int)container.Type, container.Instance, placement, count,
                        item.StoredExpiryTicks);
                }
                return;
            }

            if (newerFolded)
            {
                // Moved since the plan: its queued insert goes where the move put it (Fold re-homed a queued insert;
                // an update folded before any insert was queued becomes the insert here).
                if (_locations.Remove(id, out ItemLocationUpdate moved))
                    _inserts[id] = ReHome(item.ToRecord(container, placement, count), moved.ContainerType, moved.ContainerInstance,
                        moved.ContainerPlacement, moved.StackCount, moved.ExpiresAtUtcTicks);
                return;
            }
            _locations.Remove(id);
            _inserts[id] = item.ToRecord(container, placement, count);
        }

        /// <summary>
        /// The plan retires <paramref name="item"/>: nothing folded for it is written; its row, when it had one, moves to
        /// <paramref name="graveyard"/> at <paramref name="placement"/>.
        /// </summary>
        public void Retire(Item item, bool hadRow, Identity graveyard, int placement)
        {
            ArgumentNullException.ThrowIfNull(item);
            int id = item.InstanceId;
            _inserts.Remove(id);
            _locations.Remove(id);
            if (hadRow)
                _locations[id] = new ItemLocationUpdate(id, (int)graveyard.Type, graveyard.Instance, placement);
        }

        /// <summary>The plan gives the item no row at all (a never-stored item merged away, or one another character now holds).</summary>
        public void Drop(int instanceId)
        {
            _inserts.Remove(instanceId);
            _locations.Remove(instanceId);
        }

        static ItemInstanceRecord ReHome(ItemInstanceRecord queued, int containerType, int containerInstance, int placement, int? count,
            long? expiresAtUtcTicks) => new()
        {
            InstanceId = queued.InstanceId,
            ContainerType = containerType,
            ContainerInstance = containerInstance,
            ContainerPlacement = placement,
            ItemType = queued.ItemType,
            LowId = queued.LowId,
            HighId = queued.HighId,
            Quality = queued.Quality,
            StackCount = count ?? queued.StackCount,
            Source = queued.Source,
            ExpiresAtUtcTicks = expiresAtUtcTicks ?? queued.ExpiresAtUtcTicks
        };
    }
}
