namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// An NPC's equipment cast with an Interval (TickCount 1, TickInterval N centiseconds, as a buff's delayed single tick:
    /// <see cref="Buff.IsDelayedOnce"/>) runs N after its event, not at it. The Xan 12-man's Green Tower wears Xan Tower
    /// NCU Wipe 281038: OnWear CastOnPf Notum Disconnect 281039 at Interval 400, OnTerminate CastOnPf 281064 and Notum
    /// Reconnect 281041 at Interval 10. Retail (LiveCapture 2026-12-12): towers killed 1-2 s after they appeared never cast
    /// the wipe, and each death cast its OnTerminate on every player. An OnWear one is dropped when its wearer dies or
    /// leaves first; a death one runs while the body still stands (team request #152).
    /// </summary>
    public sealed partial class SpawnService
    {
        /// <summary>Equipment casts waiting for their interval on this playfield; more are dropped with a warning.</summary>
        const int MaxPendingEquipmentCasts = 256;

        /// <summary>The longest wait an OnWear cast takes.</summary>
        const long MaxEquipmentCastDelayMs = 600_000;

        /// <summary>
        /// A death cast runs from the dead NPC, which stands only until its corpse swap: it waits no longer than that.
        /// </summary>
        const long MaxDeathCastDelayMs = Character.CorpseSwapDelayMilliseconds - 500;

        /// <param name="Death">An OnTerminate cast: it runs from the dead NPC.</param>
        readonly record struct PendingEquipmentCast(long DueMs, NpcCharacter Wearer, Item Item, ItemSpell Spell, bool Death);

        List<PendingEquipmentCast>? _pendingEquipmentCasts;
        List<PendingEquipmentCast>? _dueEquipmentCasts;
        bool _equipmentCastOverflowWarned;

        /// <summary>
        /// Queues <paramref name="spell"/>, one of <paramref name="item"/>'s event casts on <paramref name="wearer"/>, to run
        /// its interval from now. False when the queue is full.
        /// </summary>
        internal bool ScheduleEquipmentCast(NpcCharacter wearer, Item item, ItemSpell spell, bool death, long nowMs)
        {
            ArgumentNullException.ThrowIfNull(wearer);
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(spell);

            List<PendingEquipmentCast> pending = _pendingEquipmentCasts ??= new List<PendingEquipmentCast>();
            if (pending.Count >= MaxPendingEquipmentCasts)
            {
                if (!_equipmentCastOverflowWarned)
                {
                    _equipmentCastOverflowWarned = true;
                    _logger?.Warn("Equipment casts: " + MaxPendingEquipmentCasts.ToString(CultureInfo.InvariantCulture)
                        + " waiting; further ones are dropped");
                }

                return false;
            }

            long delay = Math.Clamp(spell.TickInterval * 10L, 0, death ? MaxDeathCastDelayMs : MaxEquipmentCastDelayMs);
            pending.Add(new PendingEquipmentCast(nowMs + delay, wearer, item, spell, death));
            return true;
        }

        /// <summary>Runs the queued equipment casts that are due. Called from <see cref="Tick"/>.</summary>
        internal void RunDueEquipmentCasts(long nowMs)
        {
            List<PendingEquipmentCast>? pending = _pendingEquipmentCasts;
            if (pending == null || pending.Count == 0)
                return;

            // Taken out first: a cast can kill a tower, whose death queues its own casts here.
            List<PendingEquipmentCast> due = _dueEquipmentCasts ??= new List<PendingEquipmentCast>();
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].DueMs > nowMs)
                    continue;

                due.Add(pending[i]);
                pending.RemoveAt(i--);
            }

            try
            {
                for (int i = 0; i < due.Count; i++)
                    RunEquipmentCast(due[i]);
            }
            finally
            {
                due.Clear();
            }
        }

        void RunEquipmentCast(PendingEquipmentCast cast)
        {
            NpcCharacter wearer = cast.Wearer;
            Playfield? playfield = wearer.Playfield;
            if (playfield == null || !ReferenceEquals(playfield.GetService<SpawnService>(), this))
                return;
            if (!cast.Death && (wearer.IsDead || !Wears(wearer, cast.Item)))
                return;
            if (!cast.Spell.MeetsRequirements(wearer.Stats))
                return;
            if (playfield.GetService<IItemBuilder>() is not { } items
                || playfield.GetService<IInventoryRepository>() is not { } inventory)
                return;

            using (Metrics.TickStallWatch.Enter("equip.cast", cast.Item.LowId))
                NanoCastFunctions.TryExecute(wearer, wearer, cast.Spell, items, inventory);
        }

        static bool Wears(NpcCharacter wearer, Item item)
        {
            foreach (KeyValuePair<int, Item> slot in wearer.Equipment.EnumerateSlots())
            {
                if (ReferenceEquals(slot.Value, item))
                    return true;
            }

            return false;
        }
    }
}
