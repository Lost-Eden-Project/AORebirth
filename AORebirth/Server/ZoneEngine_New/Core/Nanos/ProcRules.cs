namespace ZoneEngine_New.Core.Nanos
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// Weapon-hit procs. AddOffProc [chance %, nano] fires on a connecting weapon hit the holder makes; AddDefProc fires
    /// when a weapon hit connects with the holder. A proc lives on an active buff's OnUse (Ritualistic Touch 210353
    /// [25, 210341]), a worn item's OnWear (Ofab helmets' AddDefProc) or the swinging weapon's OnHit. A worn weapon's
    /// offensive procs only fire on that weapon's own hits. Each source rolls its own chance. A proc nano whose every
    /// function names only the User or Wearer is the holder's own (Healing Herbs 266736; Ferocious Hits 266724 and
    /// Aesir Absorption 263362 carry the hostile flag but are the holder's buffs); any other lands on the opponent,
    /// hostile or not (210341 drains the struck target). Shade's Caress 275242 is a defensive proc on the Shade's enemy
    /// whose friendly heal 275243 names the Target: it heals whoever hits that enemy, not the enemy (bug #677). A proc
    /// is not the holder's choice, so a friendly one landed on an opponent does not mark the holder as helping them.
    /// </summary>
    internal static class ProcRules
    {
        /// <summary>A connecting weapon hit: the attacker's offensive procs, then the defender's defensive ones.</summary>
        /// <param name="heldWeapon">The weapon in a monster's hand the hit was shown as; its offensive procs roll too.</param>
        public static void OnWeaponHit(Character attacker, Character defender, Item? weapon, Item? heldWeapon = null)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(defender);
            if (attacker.IsDead || defender.IsDead || ReferenceEquals(attacker, defender))
                return;

            Fire(attacker, defender, Collect(attacker, FunctionType.AddOffProc, weapon, heldWeapon));
            if (!attacker.IsDead && !defender.IsDead)
                Fire(defender, attacker, Collect(defender, FunctionType.AddDefProc, weapon: null));
        }

        static List<(int Chance, int NanoId)>? Collect(Character holder, FunctionType kind, Item? weapon, Item? heldWeapon = null)
        {
            List<(int Chance, int NanoId)>? procs = null;
            IReadOnlyList<Buff> buffs = holder.Buffs;
            for (int i = 0; i < buffs.Count; i++)
                Add(buffs[i].SpellList, EventType.OnUse, kind, ref procs);

            if (holder is Player player && player.Inventory.IsHydrated)
            {
                // Items a playshift requirement holds off proc nothing.
                foreach (Item item in player.Inventory.Armor.Content.Values)
                    if (!item.PlayshiftSuppressed)
                        Add(item.SpellList, EventType.OnWear, kind, ref procs);
                foreach (Item item in player.Inventory.Implant.Content.Values)
                    if (!item.PlayshiftSuppressed)
                        Add(item.SpellList, EventType.OnWear, kind, ref procs);
                // Wielded weapons: defensive procs from any of them, offensive ones from the weapon that hit.
                foreach (Item item in player.Inventory.Equipment.Content.Values)
                {
                    if (item.PlayshiftSuppressed)
                        continue;
                    if (kind == FunctionType.AddDefProc || ReferenceEquals(item, weapon))
                        Add(item.SpellList, EventType.OnWear, kind, ref procs);
                }
            }
            else if (holder is NpcCharacter npc)
            {
                foreach (Item item in npc.Equipment.Content.Values)
                {
                    if (kind == FunctionType.AddDefProc || ReferenceEquals(item, weapon) || ReferenceEquals(item, heldWeapon))
                        Add(item.SpellList, EventType.OnWear, kind, ref procs);
                }
            }

            if (kind == FunctionType.AddOffProc && weapon != null)
                Add(weapon.SpellList, EventType.OnHit, kind, ref procs);
            if (kind == FunctionType.AddOffProc)
                AddStatProcs(holder, weapon, ref procs);
            return procs;
        }

        /// <summary>
        /// The four proc slots a character's stats hold: the nano (552-555), its chance in percent (556-559) and the
        /// kind of attack it fires on (ProcInitiative, 539-542).
        /// </summary>
        static readonly (CharacterStat Nano, CharacterStat Chance, CharacterStat Initiative)[] StatProcSlots =
        [
            (CharacterStat.ProcNano1, CharacterStat.ProcChance1, CharacterStat.ProcInitiative1),
            (CharacterStat.ProcNano2, CharacterStat.ProcChance2, CharacterStat.ProcInitiative2),
            (CharacterStat.ProcNano3, CharacterStat.ProcChance3, CharacterStat.ProcInitiative3),
            (CharacterStat.ProcNano4, CharacterStat.ProcChance4, CharacterStat.ProcInitiative4),
        ];

        /// <summary>
        /// ProcInitiative 4: the slot's proc fires only on ranged attacks. Every item that sets it says so: Trader
        /// Accumulator 210830 ("when attacking with ranged weapons") and Agent Toxic Shock 226911-226917 ("This will only
        /// occur on ranged attacks"). The only other value in the data, 3, is on Keeper Sanctifier 210484 and the
        /// Keeper/Enforcer NF test items; it is not restricted here.
        /// </summary>
        const int RangedProcInitiative = 4;

        /// <summary>
        /// Offensive procs written to the holder's proc slots rather than given as AddOffProc: a perk's OnWear or a
        /// buff's ChangeVariable sets ProcNanoN and ProcChanceN (Keeper Sanctifier 210484: [553, 210478] [557, 13]; Trader
        /// Accumulator 210830: [552, 210941] [556, 17]; MA Disharmony 211783: [552, 233816] [556, 50]). A slot whose
        /// ProcInitiativeN is <see cref="RangedProcInitiative"/> is left out when <paramref name="weapon"/> is not a
        /// ranged weapon (bug #795: Accumulator fired on melee hits).
        /// </summary>
        static void AddStatProcs(Character holder, Item? weapon, ref List<(int Chance, int NanoId)>? procs)
        {
            foreach ((CharacterStat nanoStat, CharacterStat chanceStat, CharacterStat initiativeStat) in StatProcSlots)
            {
                int nanoId = holder.Stats.GetOrZero(nanoStat);
                int chance = holder.Stats.GetOrZero(chanceStat);
                if (nanoId <= 0 || chance <= 0)
                    continue;
                if (holder.Stats.GetOrZero(initiativeStat) == RangedProcInitiative && !IsRangedWeapon(weapon))
                    continue;
                (procs ??= new List<(int, int)>()).Add((Math.Min(chance, 100), nanoId));
            }
        }

        /// <summary>The client's melee/ranged split, as <see cref="CharacterWeapon.IsRanged"/>: a weapon with AmmoType 1 or more.</summary>
        static bool IsRangedWeapon(Item? weapon)
            => weapon != null && weapon.IsWieldableCombatWeapon() && weapon.GetStat(CharacterStat.AmmoType) >= 1;

        static void Add(Dictionary<EventType, List<ItemSpell>> spellList, EventType eventType, FunctionType kind,
            ref List<(int Chance, int NanoId)>? procs)
        {
            if (!spellList.TryGetValue(eventType, out List<ItemSpell>? spells))
                return;

            for (int i = 0; i < spells.Count; i++)
            {
                ItemSpell spell = spells[i];
                if (!spell.Is(kind) || !spell.TryReadInt(0, out int first) || !spell.TryReadInt(1, out int second))
                    continue;

                // [chance %, nano]; a few entries list the nano first (AddDefProc [267590, ...]).
                (int chance, int nanoId) = first > 100 && second <= 100 ? (second, first) : (first, second);
                if (chance > 0 && nanoId > 0)
                    (procs ??= new List<(int, int)>()).Add((Math.Min(chance, 100), nanoId));
            }
        }

        static void Fire(Character holder, Character opponent, List<(int Chance, int NanoId)>? procs)
        {
            if (procs == null)
                return;

            Playfield? playfield = holder.Playfield;
            IItemBuilder? items = playfield?.GetService<IItemBuilder>();
            IInventoryRepository? inventory = playfield?.GetService<IInventoryRepository>();
            if (items == null || inventory == null)
                return;

            DateTime now = DateTime.UtcNow;
            foreach ((int chance, int nanoId) in procs)
            {
                if (Random.Shared.Next(100) >= chance || holder.IsDead)
                    continue;

                ItemTemplate template = items.CreateTemplate(nanoId, nanoId, quality: 1);
                if (template.Id != nanoId)
                    continue;

                NanoSpell spell = NanoSpell.From(template);
                Character recipient = spell.ActsOnlyOnRunner ? holder : opponent;
                if (recipient.IsDead)
                    continue;
                using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Begin(AORebirth.Modules.Events.HealthSource.Proc, nanoId);
                NanoRuntime.TryApplyImmediate(holder, recipient, nanoId, items, inventory, now, fromProc: true);
            }
        }
    }
}
