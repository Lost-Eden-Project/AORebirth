namespace ZoneEngine_New.Core.Helpers
{
    using System;
    using System.Linq;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// Side-effect-free hit/damage rolls. Ports legacy CombatStrikeDamageCalculator weapon math.
    /// </summary>
    public static class DamageCalculator
    {
        static readonly Random SharedRandom = new();
        static readonly object RandomSync = new();

        public readonly struct DamageResult
        {
            public DamageResult(bool isHit, int damage, HitType hitType, bool noDamage = false)
            {
                IsHit = isHit;
                Damage = damage;
                HitType = hitType;
                NoDamage = noDamage;
            }

            public bool IsHit { get; }

            /// <summary>Above 0 on every hit, except one with <see cref="NoDamage"/>.</summary>
            public int Damage { get; }

            /// <summary>
            /// A monster's weapon without any damage: some are made only to deliver their OnHit nano
            /// (AI_Ankari_Uri_Major 251651, CastChance 254847). Hit or miss, such a swing shows nothing.
            /// </summary>
            public bool NoDamage { get; }

            public HitType HitType { get; }
        }

        public static DamageResult CalculateFromWeapon(
            Character attacker,
            Character target,
            Item? weapon,
            CharacterStat? specialAttackStat = null,
            int? minDamageOverride = null,
            int? maxDamageOverride = null,
            int? critBonusOverride = null,
            bool alwaysHits = false,
            bool canCrit = true,
            int? attackSkillOverride = null,
            Item? heldWeapon = null)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);

            int weaponMin;
            int weaponMax;
            int weaponCritBonus;
            int rawDamageType;
            int amsCap;
            ItemTemplate? attackDefendSource;

            if (weapon != null && weapon.LowId > 0)
            {
                weaponMin = NormalizeStat(weapon.GetStat(CharacterStat.MinDamage));
                weaponMax = Math.Max(weaponMin, NormalizeStat(weapon.GetStat(CharacterStat.MaxDamage)));
                weaponCritBonus = NormalizeStat(weapon.GetStat(CharacterStat.DamageBonus));
                // A weapon in a monster's hand (CharacterWeapon.VisualHand) gives the hit its type and its MBS; the damage
                // range stays the monster weapon's (anarchaeology.github.io/theory/mob-damage.html).
                rawDamageType = NormalizeStat((heldWeapon ?? weapon).GetStat(CharacterStat.DamageType));
                // Fists, Martial Arts and Brawl items carry no DamageType: they hit as melee like any melee weapon, so
                // melee damage modifiers and Melee AC apply.
                if (rawDamageType == 0)
                    rawDamageType = MeleeDamageType;
                amsCap = NormalizeStat(heldWeapon?.GetStat(CharacterStat.AMSCap) ?? 0);
                if (amsCap <= 0)
                    amsCap = NormalizeStat(weapon.GetStat(CharacterStat.AMSCap));
                attackDefendSource = weapon.Definition;

                // Without min/max on the weapon the attacker's natural damage counts, if it has any.
                if (weaponMin <= 0 && weaponMax <= 0)
                {
                    weaponMin = Math.Max(
                        NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.MinDamage)),
                        NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.MaxDamage)));
                    weaponMax = weaponMin;
                    if (weaponCritBonus <= 0)
                        weaponCritBonus = NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.DamageBonus));
                    attackDefendSource = null;
                }
            }
            else
            {
                weaponMin = Math.Max(
                    NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.MinDamage)),
                    NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.MaxDamage)));
                weaponMax = weaponMin;
                weaponCritBonus = NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.DamageBonus));
                rawDamageType = 0;
                amsCap = 0;
                attackDefendSource = null;
            }

            // An over-equipped hand weapon hits for less: MinDamage, MaxDamage and DamageBonus lose 25% per level
            // (Gamecode.dll FUN_1009b337; level 4 = no damage).
            if (weapon != null && attackDefendSource != null && weapon.OverEquipLevel > 0)
            {
                weaponMin = Inventory.OverEquip.ScaleDamage(weaponMin, weapon.OverEquipLevel);
                weaponMax = Math.Max(weaponMin, Inventory.OverEquip.ScaleDamage(weaponMax, weapon.OverEquipLevel));
                weaponCritBonus = Inventory.OverEquip.ScaleDamage(weaponCritBonus, weapon.OverEquipLevel);
            }

            // Existing accepted NPC contracts may own numeric damage while the real
            // equipped template continues to own its attack/defense skill definition.
            weaponMin = minDamageOverride ?? weaponMin;
            weaponMax = maxDamageOverride ?? weaponMax;
            weaponCritBonus = critBonusOverride ?? weaponCritBonus;
            if (weaponMin < 0 || weaponMax < weaponMin)
                throw new ArgumentOutOfRangeException(nameof(minDamageOverride));
            bool noDamage = attacker is NpcCharacter && weaponMax <= 0 && weaponCritBonus <= 0;

            // A monster's (any NPC's) hits follow Gameplay.json monsterAttack; a player's do not.
            Configuration.GameplayMonsterAttack? monsterAttack = attacker is NpcCharacter
                ? attacker.Playfield?.GetService<Configuration.GameplaySettings>()?.MonsterAttack ?? DefaultMonsterAttack
                : null;

            // Specials use the weapon's own attack rating; the special's skill only shortens its recharge.
            // Backstab uses the Sneak Attack skill as its attack rating instead of the weapon's attack lines.
            int weaponSkill = attackSkillOverride.HasValue
                ? NormalizeStat(attackSkillOverride.Value)
                : ResolveAttackRating(attacker, attackDefendSource, addAllOffense: false);
            // A fighting monster's agg/def boosts its weapon skill, rounded down, up to 18%; Add All Off. is not boosted.
            if (monsterAttack != null && attacker is NpcCharacter { Brain.FightAggDef: int fightAggDef })
                weaponSkill = (int)((long)weaponSkill * (100 + monsterAttack.BoostPercent(fightAggDef)) / 100);
            // An item that checks AMS has the bonus in its skill already.
            int attackRating = weaponSkill + AddAllOffense(attacker)
                + (attackDefendSource?.Attack.ContainsKey(CharacterStat.AMS) == true ? 0 : AttackRatingBonus(attacker));
            int defenseRating = ResolveDefenseRating(target, attackDefendSource);
            int cappedAttackRating = amsCap > 0 ? Math.Min(attackRating, amsCap) : attackRating;
            // A monster's rating scales its damage only up to its cap (~3950); the full rating still rolls the hit and crit.
            if (monsterAttack is { DamageArCap: > 0 })
                cappedAttackRating = Math.Min(cappedAttackRating, monsterAttack.DamageArCap);

            // AggDef keeps its sign: a defensive bar (down to -100) makes the target harder to hit.
            double hitChance = HitChance(attackRating, defenseRating, StatCollection.Normalize(target.Stats.GetOrZero(CharacterStat.AggDef)));
            if (!alwaysHits && NextDouble() >= hitChance)
                return new DamageResult(false, 0, HitType.Normal, noDamage);
            if (noDamage)
                return new DamageResult(true, 0, HitType.Normal, noDamage);

            int overrideType = NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.DamageOverrideType));
            if (overrideType > 0)
                rawDamageType = overrideType;

            // Add Damage can be negative (retail): it then takes off the hit, down to no hit at all.
            int damageBonus = TryGetAddDamageStat(rawDamageType, out CharacterStat addDamageStat)
                ? StatCollection.Normalize(attacker.Stats.GetOrZero(addDamageStat))
                : 0;

            int targetArmorClass = ArmorClassAgainst(target, rawDamageType);

            // Aimed Shot and Sneak Attack / Backstab ignore armour and start from the weapon's max damage.
            if (specialAttackStat is CharacterStat.AimedShot or CharacterStat.SneakAttack)
            {
                targetArmorClass = 0;
                weaponMin = weaponMax;
            }

            // AR / 400 + 1 up to AR 1000, then a player's profession curve (GameData/ArMultipliers.json). NPCs and pets
            // never use a profession curve, whatever their Profession stat (The Beast is a Nano-Technician).
            double multiplier = ArMultiplierTable.For(
                attacker.Playfield?.GetService<IGameData>()?.RootPath,
                attacker.IsPlayer ? attacker.Stats.GetOrZero(CharacterStat.Profession) : null,
                cappedAttackRating);
            // A monster's scaled min, max and crit bonus are rounded up (Reimagine's measurements); a player's down.
            int minDamage = monsterAttack != null
                ? RoundUp(weaponMin * multiplier) + damageBonus
                : (int)(weaponMin * multiplier + damageBonus);
            // AC/10 comes off the maximum once, never below the minimum.
            int maxDamage = Math.Max(
                monsterAttack != null
                    ? (int)(RoundUp(weaponMax * multiplier) + damageBonus - (targetArmorClass / 10.0))
                    : (int)((weaponMax * multiplier) + damageBonus - (targetArmorClass / 10.0)),
                minDamage);

            HitType hitType = HitType.Normal;
            bool isBurst = specialAttackStat == CharacterStat.Burst;
            // Critical Increase is the crit percent: Character.BaseCriticalIncrease (the 3%) plus gear, buffs and perks.
            // Hit chance past 100% adds a sixth of the overflow (live: 150% hit chance, +8.3% crit).
            double critChance = NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.CriticalIncrease))
                + (Math.Max(0, hitChance - 1) * 100 / 6);
            // PvP rules (Gameplay.json pvp.critChancePercent) scale the chance against a player.
            Configuration.GameplayPvp pvp = attacker.Playfield?.GetService<Configuration.GameplaySettings>()?.Pvp ?? DefaultPvp;
            critChance = pvp.ScaleCritChance(attacker, target, critChance);
            // The target's Critical Decrease (stat 391, CritialResistance here) takes points off the chance.
            critChance -= NormalizeStat(target.Stats.GetOrZero(CharacterStat.CritialResistance));
            // A player's Deflect may turn a hit into a glancing one, rolled before the crit: it never crits and does half
            // damage (anarchaeology.github.io/theory/mob-damage.html). Monsters and pets by monsterAttack, players by pvp;
            // specials too, each bullet of a Burst or Full Auto on its own. A player's hits on a monster do not glance: no
            // measurement of a mob's Deflect against them.
            int deflect = target is Player ? NormalizeStat(target.Stats.GetOrZero(CharacterStat.Parry)) : 0;
            bool glances = deflect > 0
                && NextDouble() * 100 < (monsterAttack?.GlancePercent(deflect) ?? (attacker is Player ? pvp.GlancePercent(deflect) : 0));
            if (glances)
            {
                hitType = HitType.Glancing;
            }
            else if (canCrit && !isBurst && NextDouble() * 100 < critChance)
            {
                hitType = HitType.Critical;
                // The weapon's crit bonus scales with the same attack rating multiplier as its damage, on top of the
                // max hit after armour.
                minDamage = maxDamage + (monsterAttack != null
                    ? RoundUp(weaponCritBonus * multiplier)
                    : (int)(weaponCritBonus * multiplier));
                maxDamage = minDamage;
            }

            int rolledMaximum = Math.Max(maxDamage, minDamage);
            int damage = minDamage >= rolledMaximum
                ? minDamage
                : NextInt(minDamage, rolledMaximum + 1);

            // Halved with the Add Damage in it, before the soft cap (live: 830 less a 37 debuff glances for 396), so also
            // before a special's multiplier and cap and the PvP damage percent and hit cap.
            if (glances)
                damage /= 2;

            // A monster's hit past 10000 after armour counts half, past 13000 a quarter, as player Full Auto.
            if (monsterAttack != null)
                damage = SoftenPast(damage, monsterAttack.DamageSoftCapSteps);

            // TODO: Determine what to do with Rocket Launchers. Rocket-ammo weapons (Rocket Launcher 266989-266993,
            // Man Portable Anti-Vehicular Missile Launcher 264084) hit for 1 until then; a GM's hit for full damage.
            if (weapon != null && (AmmoType)NormalizeStat(weapon.GetStat(CharacterStat.AmmoType)) == AmmoType.Rockets
                && attacker.Stats.GetOrZero(CharacterStat.GmLevel) <= 0)
                damage = 1;

            // A hit for nothing is no hit: the smallest of 14,888 in the captures is 3 (bug #746).
            return damage > 0 ? new DamageResult(true, damage, hitType) : new DamageResult(false, 0, HitType.Normal);
        }

        static readonly Configuration.GameplayMonsterAttack DefaultMonsterAttack = new();

        static readonly Configuration.GameplayPvp DefaultPvp = new();

        /// <summary>Rounds a scaled damage up, ignoring floating-point dust (100 x 3.5 stays 350).</summary>
        static int RoundUp(double value) => (int)Math.Ceiling(value - 1e-9);

        /// <summary>
        /// Softens <paramref name="damage"/> past each of <paramref name="steps"/> (rising): what lies past the first counts
        /// half, past the next a quarter, and so on. [10000, 13000]: 14000 becomes 10000 + 1500 + 250 = 11750.
        /// </summary>
        internal static int SoftenPast(int damage, System.Collections.Generic.IReadOnlyList<int> steps)
        {
            int softened = 0;
            double rate = 1.0;
            int from = 0;
            foreach (int step in steps)
            {
                if (damage <= step)
                    break;
                softened += (int)((step - from) * rate);
                from = step;
                rate /= 2;
            }

            return softened + (int)((damage - from) * rate);
        }

        /// <summary>Stub for nano/spell damage; returns a miss until spell math is implemented.</summary>
        public static DamageResult CalculateFromSpell(Character attacker, Character target)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);
            return new DamageResult(false, 0, HitType.Normal);
        }

        /// <summary>
        /// Whether a hostile nano lands or is resisted. The nano's Attack skills alone (its nano skill lines weighted
        /// against the caster, no Add All Off.) make the attack rating; its Defend skills alone (the target's Nano Resist,
        /// no Add All Def.) make the defense rating. A perk action (<paramref name="nanoLandBonus"/> false) adds the
        /// caster's Add All Off. and the target's Add All Def.
        /// A nano without positively weighted Defend skills has no defense contest and lands without a roll. Nanos
        /// declaring defense skills roll <see cref="NanoLandChance"/>: the weapon hit curve with the target's
        /// aggressive/defensive bar, plus a flat 4%, so a nano always has about a 4% chance to land whatever the target's
        /// Nano Resist (strain resists, rolled before this, aside).
        /// Land-chance formula measured on live by Reimagine (https://anarchaeology.github.io/theory/nano-chance.html).
        /// A perk action (<paramref name="nanoLandBonus"/> false) keeps the plain hit curve at a neutral bar.
        /// </summary>
        public static bool ResolveNanoLand(
            Character caster,
            Character target,
            ItemTemplate nano,
            out int attackRating,
            out int defenseRating,
            out int landChancePercent,
            bool nanoLandBonus = true)
        {
            ArgumentNullException.ThrowIfNull(caster);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(nano);

            // A nano contests the caster's nano skills against the target's Nano Resist alone (Reimagine's measured
            // formula): Add All Off. and Add All Def. count only in a perk action's contest.
            attackRating = ResolveAttackRating(caster, nano, addAllOffense: !nanoLandBonus);
            defenseRating = 0;
            if (nano.Defend is not { Count: > 0 } || !nano.Defend.Values.Any(static weight => weight > 0))
            {
                landChancePercent = 100;
                return true;
            }

            defenseRating = ResolveDefenseRating(target, nano, addAllDefense: !nanoLandBonus);
            double landChance = nanoLandBonus
                ? NanoLandChance(attackRating, defenseRating, StatCollection.Normalize(target.Stats.GetOrZero(CharacterStat.AggDef)))
                : HitPercentage(attackRating, defenseRating, aggDef: 0);
            landChancePercent = (int)Math.Round(landChance * 100);
            return NextDouble() < landChance;
        }

        /// <summary>Flat land chance every hostile nano adds on top of the hit curve (Reimagine's measurements).</summary>
        public const double NanoLandFloor = 0.04;

        /// <summary>
        /// Nano land chance = 50% + (AR - DR) / (DR + |AR - DR|) + (min(target AggDef, 100) + 100) / 500 + 4%, held to 0-100%.
        /// AR is the nano's Attack skills weighted against the caster (Mind Control 50% + Time and Space 50% on
        /// 28602), without Add All Off.; DR its Defend skills weighted against the target (Nano Resist 100% on 28602, 75%
        /// on 45879), without Add All Def. The same curve as weapon hit chance with a flat 4% added, so at AR 0 against a
        /// fully defensive bar a nano still lands 4% of the time.
        /// Formula measured and credited to Reimagine: https://anarchaeology.github.io/theory/nano-chance.html
        /// </summary>
        public static double NanoLandChance(int attackRating, int defenseRating, int targetAggDef)
            => Math.Clamp(HitChance(attackRating, defenseRating, targetAggDef) + NanoLandFloor, 0, 1);

        /// <summary>
        /// The character's attack rating (the AMS stat, 22): its wielded weapon's Attack skills weighted against the
        /// character, plus Add All Off. and the bonuses on the stat itself, as a swing with that weapon rolls it. The main
        /// hand, else the combined martial arts slot, else the off hand; with no weapon, the bonuses alone.
        /// </summary>
        public static int ResolveAttackRating(Character attacker)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            CharacterWeapon? weapon = null;
            foreach (WeaponSlot slot in (ReadOnlySpan<WeaponSlot>)[WeaponSlot.MainHand, WeaponSlot.CombinedMA, WeaponSlot.OffHand])
            {
                if (attacker.Weapons.TryGetValue(slot, out weapon) && weapon != null)
                    break;
            }

            return ResolveAttackRating(attacker, weapon?.DamageItem?.Definition, expandAms: false) + AttackRatingBonus(attacker);
        }

        static int ResolveAttackRating(Character attacker, ItemTemplate? template, bool expandAms = true, bool addAllOffense = true)
        {
            int attackRating = 0;
            if (template?.Attack is { Count: > 0 })
            {
                foreach (System.Collections.Generic.KeyValuePair<CharacterStat, int> entry in template.Attack)
                {
                    // AMS (22) is the wielded weapon's attack rating (weapon skill + Add All Off.); the stat holds only
                    // the bonuses to it.
                    // An AMS-checked action (Force Opponent 252315) then adds Add All Off. again below. The weapon's
                    // own rating never expands AMS, so it cannot recurse.
                    int skill = entry.Key == CharacterStat.AMS
                        ? (expandAms ? Math.Max(0, ResolveAttackRating(attacker)) : 0)
                        : NormalizeStat(attacker.Stats.GetOrZero(entry.Key));
                    attackRating += (int)((long)entry.Value * skill / 100);
                }
            }

            return addAllOffense ? attackRating + AddAllOffense(attacker) : attackRating;
        }

        /// <summary>
        /// Add All Off. keeps its sign: a debuff below zero takes attack rating off the weapon skill (live: a -499
        /// Add All Off. debuff cuts a Nascense heckler's hits from 100 to 44). Only the final rating stops at zero, in the
        /// hit chance and the damage multiplier.
        /// </summary>
        static int AddAllOffense(Character attacker)
            => StatCollection.Normalize(attacker.Stats.GetOrZero(CharacterStat.AMSModifier));

        /// <summary>
        /// What nanos and worn items add to the attack rating itself (Modify AMS 22): Blackfist 215323 +400, Blessed by the
        /// Ancients 269709 +100, the Anun Tooth Trophy 248918 +20. It counts for weapon swings and for what checks AMS, not
        /// for nano skills. Nothing else writes the stat: its base is 0 on players and monsters.
        /// </summary>
        static int AttackRatingBonus(Character attacker)
            => StatCollection.Normalize(attacker.Stats.GetOrZero(CharacterStat.AMS));

        static int ResolveDefenseRating(Character target, ItemTemplate? template, bool addAllDefense = true)
        {
            int defenseRating = 0;
            if (template?.Defend is { Count: > 0 })
            {
                foreach (System.Collections.Generic.KeyValuePair<CharacterStat, int> entry in template.Defend)
                    defenseRating += (int)((long)entry.Value * NormalizeStat(target.Stats.GetOrZero(entry.Key)) / 100);
            }

            // Add All Def. keeps its sign like Add All Off.: a debuff below zero takes defense rating off the defense
            // skills. The hit chance counts a total under 1 as 1.
            return addAllDefense
                ? defenseRating + StatCollection.Normalize(target.Stats.GetOrZero(CharacterStat.DMSModifier))
                : defenseRating;
        }

        static double HitPercentage(int attackRating, int defenseRating, int aggDef)
            => Math.Clamp(HitChance(attackRating, defenseRating, aggDef), 0, 1);

        /// <summary>
        /// Hit chance = 50% + (AR - DR) / (DR + |AR - DR|) + (min(AggDef, 100) + 100) / 500, not held to 100%: what lies past
        /// 100% raises the crit chance (see <see cref="CalculateFromWeapon"/>). Never below 0. AR is the attack rating (attack
        /// skills + Add All Off.), DR the defense rating (defense skills + Add All Def.), AggDef the defender's
        /// aggressive/defensive bar, -100 (fully defensive, harder to hit) to 100 on the slider. The middle term is a
        /// soft S-curve of (AR - DR) / DR: it depends only on the AR/DR ratio, runs from -0.5 at AR 0 to toward +1, and
        /// equal leads and deficits move it equally. At AggDef 0, equal ratings hit 70% of the time, AR at 1.43 x DR or
        /// more always hits, and AR near 0 still hits 20% (0% against a fully defensive bar). A negative AR counts as 0
        /// and a DR under 1 counts as 1, so the denominator is always at least 1. The full (modified) AggDef counts up
        /// to 100: an item bonus (coffee, FoB) or a Shadowlands mob's hate-list climb (<see cref="Ai.NpcBrain"/>) past
        /// 100 speeds the defender's swings (<see cref="Entities.CharacterWeapon"/>) but makes it no easier to hit.
        /// Cap measured and credited to Reimagine; the nano land chance takes the same cap.
        /// </summary>
        static double HitChance(int attackRating, int defenseRating, int aggDef)
        {
            double attack = Math.Max(0, attackRating);
            double defense = Math.Max(1, defenseRating);
            double lead = attack - defense;
            double rating = lead / (defense + Math.Abs(lead));
            double aggression = (Math.Min(aggDef, NanoDelayCalculator.AggDefMax) + 100) / 500.0;
            return Math.Max(0, 0.5 + rating + aggression);
        }

        static bool TryGetArmorStat(int rawDamageType, out CharacterStat armorStat)
        {
            switch (rawDamageType)
            {
                case 90:
                    armorStat = CharacterStat.ProjectileAC;
                    return true;
                case 91:
                    armorStat = CharacterStat.MeleeAC;
                    return true;
                case 92:
                    armorStat = CharacterStat.EnergyAC;
                    return true;
                case 93:
                    armorStat = CharacterStat.ChemicalAC;
                    return true;
                case 94:
                    armorStat = CharacterStat.RadiationAC;
                    return true;
                case 95:
                    armorStat = CharacterStat.ColdAC;
                    return true;
                case 96:
                    armorStat = CharacterStat.PoisonAC;
                    return true;
                case 97:
                    armorStat = CharacterStat.FireAC;
                    return true;
                default:
                    armorStat = 0;
                    return false;
            }
        }

        /// <summary>
        /// The target's armour against a hit of damage type <paramref name="rawDamageType"/> (90-97, the AC stat ids), for
        /// weapon, nano and perk damage alike: AC/10 comes off the hit's maximum, never below its minimum. Armour only ever
        /// reduces damage: a negative AC counts as none (live: a level 13 Workman Striker hits a -405 Melee AC character
        /// for 14-32, its weapon's own range). 0 for a hit with no damage type.
        /// </summary>
        internal static int ArmorClassAgainst(Character target, int rawDamageType)
            => TryGetArmorStat(rawDamageType, out CharacterStat armorStat)
                ? Math.Max(0, NormalizeStat(target.Stats.GetOrZero(armorStat)))
                : 0;

        /// <summary>Whether <paramref name="stat"/> is an absorb layer (Absorb Projectile AC 238 to Absorb Nano AC 246).</summary>
        internal static bool IsAbsorbStat(CharacterStat stat)
            => stat is >= CharacterStat.AbsorbProjectileAC and <= CharacterStat.AbsorbNanoAC;

        /// <summary>The absorb layer a hit of damage type <paramref name="rawDamageType"/> (90-97) is taken out of first.</summary>
        internal static bool TryGetAbsorbStat(int rawDamageType, out CharacterStat absorbStat)
        {
            absorbStat = rawDamageType switch
            {
                90 => CharacterStat.AbsorbProjectileAC,
                91 => CharacterStat.AbsorbMeleeAC,
                92 => CharacterStat.AbsorbEnergyAC,
                93 => CharacterStat.AbsorbChemicalAC,
                94 => CharacterStat.AbsorbRadiationAC,
                95 => CharacterStat.AbsorbColdAC,
                96 => CharacterStat.AbsorbPoisonAC,
                97 => CharacterStat.AbsorbFireAC,
                _ => 0
            };
            return absorbStat != 0;
        }

        const int MeleeDamageType = 91;

        /// <summary>
        /// The damage type (90-97, the AC stat ids) a swing with <paramref name="weapon"/> deals, as
        /// <see cref="CalculateFromWeapon"/> resolves it: the weapon's DamageType, melee for a weapon without one, and the
        /// attacker's DamageOverrideType over either. 0 with no weapon and no override.
        /// </summary>
        internal static int ResolveDamageType(Character attacker, Item? weapon)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            int rawDamageType = 0;
            if (weapon != null && weapon.LowId > 0)
            {
                rawDamageType = NormalizeStat(weapon.GetStat(CharacterStat.DamageType));
                if (rawDamageType == 0)
                    rawDamageType = MeleeDamageType;
            }

            int overrideType = NormalizeStat(attacker.Stats.GetOrZero(CharacterStat.DamageOverrideType));
            return overrideType > 0 ? overrideType : rawDamageType;
        }

        /// <summary>
        /// The attacker's active damage type: what a swing with its armed weapon deals (the main hand, else the combined
        /// martial arts slot, else the off hand), with its DamageOverrideType over that. A Hit that names no damage type
        /// (Nano Feast 253119 [Health, -550, -690, 0]) deals this type. 0 with no weapon and no override.
        /// </summary>
        internal static int ResolveActiveDamageType(Character attacker)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            CharacterWeapon? weapon = null;
            foreach (WeaponSlot slot in (ReadOnlySpan<WeaponSlot>)[WeaponSlot.MainHand, WeaponSlot.CombinedMA, WeaponSlot.OffHand])
            {
                if (attacker.Weapons.TryGetValue(slot, out weapon) && weapon != null)
                    break;
            }

            return ResolveDamageType(attacker, weapon?.DamageTypeItem);
        }

        /// <summary>
        /// The defender's Reflect AC (share of the damage turned back, in percent) and Max Reflected Damage (most the
        /// attacker takes back) for a damage type (90-97).
        /// </summary>
        internal static bool TryGetReflectStats(int rawDamageType, out CharacterStat reflectStat, out CharacterStat maxReflectedStat)
        {
            (reflectStat, maxReflectedStat) = rawDamageType switch
            {
                90 => (CharacterStat.ReflectProjectileAC, CharacterStat.MaxReflectedProjectileDmg),
                91 => (CharacterStat.ReflectMeleeAC, CharacterStat.MaxReflectedMeleeDmg),
                92 => (CharacterStat.ReflectEnergyAC, CharacterStat.MaxReflectedEnergyDmg),
                93 => (CharacterStat.ReflectChemicalAC, CharacterStat.MaxReflectedChemicalDmg),
                94 => (CharacterStat.ReflectRadiationAC, CharacterStat.MaxReflectedRadiationDmg),
                95 => (CharacterStat.ReflectColdAC, CharacterStat.MaxReflectedColdDmg),
                96 => (CharacterStat.ReflectPoisonAC, CharacterStat.MaxReflectedPoisonDmg),
                97 => (CharacterStat.ReflectFireAC, CharacterStat.MaxReflectedFireDmg),
                _ => (CharacterStat.Unset, CharacterStat.Unset)
            };
            return reflectStat != CharacterStat.Unset;
        }

        /// <summary>The defender's Shield AC (damage every hit of the type costs the attacker) for a damage type (90-97).</summary>
        internal static bool TryGetShieldStat(int rawDamageType, out CharacterStat shieldStat)
        {
            shieldStat = rawDamageType switch
            {
                90 => CharacterStat.ShieldProjectileAC,
                91 => CharacterStat.ShieldMeleeAC,
                92 => CharacterStat.ShieldEnergyAC,
                93 => CharacterStat.ShieldChemicalAC,
                94 => CharacterStat.ShieldRadiationAC,
                95 => CharacterStat.ShieldColdAC,
                96 => CharacterStat.ShieldPoisonAC,
                97 => CharacterStat.ShieldFireAC,
                _ => 0
            };
            return shieldStat != 0;
        }

        /// <summary>The attacker's "Add. X Dam." stat for a damage type (90-97, the same ids as the AC stats).</summary>
        internal static bool TryGetAddDamageStat(int rawDamageType, out CharacterStat addDamageStat)
        {
            switch (rawDamageType)
            {
                case 90:
                    addDamageStat = CharacterStat.ProjectileDamageModifier;
                    return true;
                case 91:
                    addDamageStat = CharacterStat.MeleeDamageModifier;
                    return true;
                case 92:
                    addDamageStat = CharacterStat.EnergyDamageModifier;
                    return true;
                case 93:
                    addDamageStat = CharacterStat.ChemicalDamageModifier;
                    return true;
                case 94:
                    addDamageStat = CharacterStat.RadiationDamageModifier;
                    return true;
                case 95:
                    addDamageStat = CharacterStat.ColdDamageModifier;
                    return true;
                case 96:
                    addDamageStat = CharacterStat.PoisonDamageModifier;
                    return true;
                case 97:
                    addDamageStat = CharacterStat.FireDamageModifier;
                    return true;
                default:
                    addDamageStat = 0;
                    return false;
            }
        }

        // Floor negatives after Unset→0; combat math never wants either.
        static int NormalizeStat(int value)
            => value < 0 ? 0 : StatCollection.Normalize(value);

        static double NextDouble()
        {
            lock (RandomSync)
                return SharedRandom.NextDouble();
        }

        static int NextInt(int minimumInclusive, int maximumExclusive)
        {
            if (maximumExclusive <= minimumInclusive)
                return minimumInclusive;

            lock (RandomSync)
                return SharedRandom.Next(minimumInclusive, maximumExclusive);
        }
    }
}
