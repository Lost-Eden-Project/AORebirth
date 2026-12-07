namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// One-shot OnWear / OnWield CastNano-family functions. Not part of rebase. Perks' pulsing ones run from Player.TickPerkPulses.
    /// </summary>
    internal static class WearCastNano
    {
        public static void ApplyContainer(
            Character wearer,
            Container page,
            bool includeWield,
            IItemBuilder items,
            IInventoryRepository inventory)
        {
            ArgumentNullException.ThrowIfNull(wearer);
            ArgumentNullException.ThrowIfNull(page);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(inventory);

            foreach (KeyValuePair<int, Item> slot in page.EnumerateSlots())
                ApplyItem(wearer, slot.Value, includeWield, items, inventory);
        }

        public static void ApplyItem(
            Character wearer,
            Item item,
            bool includeWield,
            IItemBuilder items,
            IInventoryRepository inventory)
        {
            ArgumentNullException.ThrowIfNull(wearer);
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(inventory);

            ApplyEvent(wearer, item, EventType.OnWear, items, inventory);
            if (includeWield)
                ApplyEvent(wearer, item, EventType.OnWield, items, inventory);
        }

        /// <summary>
        /// An NPC's death runs its equipment's OnTerminate cast functions as the NPC, still standing where it fell: The
        /// Great Ice Golem's wearable 296315 area-casts Chill of the Ice Golem 296314 (radius 40) on the players around it.
        /// Its SpawnMonster2 functions spawn too: the Kyr'Ozch Technician's Death Item 287997 brings TCDA, the Maid's
        /// 287564 LE20 (Kill Guardians), at the NPC or at the function's world position.
        /// </summary>
        public static void ApplyDeath(
            NpcCharacter npc,
            IItemBuilder items,
            IInventoryRepository inventory)
        {
            ArgumentNullException.ThrowIfNull(npc);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(inventory);

            foreach (KeyValuePair<int, Item> slot in npc.Equipment.EnumerateSlots())
                ApplyEvent(npc, slot.Value, EventType.OnTerminate, items, inventory, spawns: true);
        }

        static void ApplyEvent(
            Character wearer,
            Item item,
            EventType eventType,
            IItemBuilder items,
            IInventoryRepository inventory,
            bool spawns = false)
        {
            if (!item.SpellList.TryGetValue(eventType, out List<ItemSpell>? spells) || spells == null)
                return;

            for (int i = 0; i < spells.Count; i++)
            {
                ItemSpell spell = spells[i];
                bool spawn = spawns && spell.Is(FunctionType.SpawnMonster2);
                if ((!spawn && !IsCastFunction(spell)) || !spell.MeetsRequirements(wearer.Stats))
                    continue;

                using (ZoneEngine_New.Core.Metrics.TickStallWatch.Enter(spawn ? "equip.spawn" : "equip.cast", item.LowId))
                {
                    if (spawn)
                        ItemUseFunctions.SpawnMonster2(wearer, spell);
                    else
                        NanoCastFunctions.TryExecute(wearer, wearer, spell, items, inventory);
                }
            }
        }

        internal static bool IsCastFunction(ItemSpell spell)
            => spell.Is(FunctionType.CastNano)
                || spell.Is(FunctionType.CastNanoIfPossible)
                || spell.Is(FunctionType.NpcCastNanoIfPossible)
                || spell.Is(FunctionType.CastNanoIfPossibleOnFightTarget)
                || spell.Is(FunctionType.NpcCastNanoIfPossibleOnFightTarget)
                || spell.Is(FunctionType.AreaCastNano)
                || spell.Is(FunctionType.TeamCastNano)
                || spell.Is(FunctionType.PlayfieldNano);
    }
}
