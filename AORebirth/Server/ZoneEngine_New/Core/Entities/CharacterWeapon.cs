namespace ZoneEngine_New.Core.Entities
{
    using System;

    using AORebirth.Enums;

    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;

    using LostEden.Protocol.GameData;

    public enum WeaponSlot : byte
    {
        None = 0,
        MainHand = 1,
        OffHand = 2,
        CombinedMA = 3,

        /// <summary>
        /// NPC template weapon ordinals 0..15 (not player WeaponPage slots): the monster weapons in template equipment
        /// order, which is also the AttackInfo wire slot retail uses for them (an alien specialist carries ten).
        /// </summary>
        Npc0 = 10,
        Npc1 = 11,
        Npc2 = 12,
        Npc3 = 13,
        Npc4 = 14,
        Npc5 = 15,
        Npc6 = 16,
        Npc7 = 17,
        Npc8 = 18,
        Npc9 = 19,
        Npc10 = 20,
        Npc11 = 21,
        Npc12 = 22,
        Npc13 = 23,
        Npc14 = 24,
        Npc15 = 25
    }

    public enum WeaponState
    {
        Attacking,
        Recharging
    }

    /// <summary>
    /// Per-slot auto-attack clock. Base delays come from the armed <see cref="Item"/>;
    /// effective speeds are refreshed from the wielder's AggDef.
    /// </summary>
    public sealed class CharacterWeapon
    {
        public const double DefaultAttackSpeedSeconds = 1.0;

        public const double DefaultRechargeSpeedSeconds = 1.0;

        public const double DefaultMeleeAttackRange = 4.0;

        const double MinCycleSeconds = 1.0;

        double _timer;

        public Item? Item { get; set; }

        /// <summary>
        /// Value written to AttackInfo slot fields.
        /// Negative means derive from <see cref="LogicalSlot"/> (players). NPCs set 0..15 for template weapon ordinals.
        /// </summary>
        public int WireSlot { get; set; } = -1;

        /// <summary>
        /// NPC right-hand weapon: how the swing is shown (the right-hand AttackInfo slot instead of the monster weapon's
        /// SAW tag), and its damage type, MBS and procs. Damage range, attack skill and timing stay with the monster
        /// weapon <see cref="Item"/>, whose own procs still run.
        /// </summary>
        public Item? VisualHand { get; set; }

        /// <summary>Item whose AttackRange this weapon uses. Falls back to <see cref="Item"/>.</summary>
        public Item? RangeSource { get; set; }

        /// <summary>Item that rolls damage for this weapon's swings: the armed item (an NPC's monster weapon).</summary>
        public Item? DamageItem => Item;

        /// <summary>
        /// Item whose DamageType the swing deals. The client labels a hit by the weapon it sees it come from, so a swing
        /// shown as the visible hand weapon (a Vanguard Watcher's rifle: projectile) deals that type, whatever the
        /// monster weapon behind it says; every other swing deals its own item's type.
        /// </summary>
        public Item? DamageTypeItem => VisualHand ?? Item;

        /// <summary>
        /// NPC SAW / AttackInfo weapon tag (4-char packed int). Zero for player hands / fists.
        /// Must match SpecialAttack.Unknown3 when non-zero.
        /// </summary>
        public int SawTag { get; set; }

        /// <summary>NPC SAW SpecialAttack.Unknown4 (e.g. SIW1, EPAH). Empty when unused.</summary>
        public string SawTagName { get; set; } = string.Empty;

        /// <summary>
        /// True when this is a server-minted MA fist, not an inventory WeaponPage item.
        /// </summary>
        public bool IsSyntheticFist { get; set; }

        /// <summary>Dictionary key this weapon was armed under.</summary>
        public WeaponSlot LogicalSlot { get; set; } = WeaponSlot.None;

        public double BaseAttackSpeed { get; private set; } = DefaultAttackSpeedSeconds;

        public double BaseRechargeSpeed { get; private set; } = DefaultRechargeSpeedSeconds;

        /// <summary>Effective attack phase length after initiative and AggDef.</summary>
        public double AttackSpeed { get; private set; } = DefaultAttackSpeedSeconds;

        /// <summary>Effective recharge phase length after initiative and AggDef.</summary>
        public double RechargeSpeed { get; private set; } = DefaultRechargeSpeedSeconds;

        public WeaponState State { get; set; } = WeaponState.Attacking;

        public Character? Wielder { get; set; }

        public bool IsFullyCharged => State == WeaponState.Attacking && _timer >= AttackSpeed;

        /// <summary>Seconds of recharge this weapon still owes for its last swing; 0 while it is attacking.</summary>
        public double RechargeRemaining => State == WeaponState.Recharging ? Math.Max(0.0, RechargeSpeed - _timer) : 0.0;

        /// <summary>
        /// While a reload runs (<see cref="Inventory.WeaponAmmo"/>), until this time, the weapon neither swings nor
        /// advances its clock. Kept on the gun itself, with its rounds: the weapons are armed anew whenever a worn item
        /// changes, which must not end a reload.
        /// </summary>
        public bool IsReloading => Item is Item gun && DateTime.UtcNow < gun.ReloadingUntilUtc;

        /// <summary>The clip ran dry on the last shot: <see cref="Inventory.WeaponAmmo"/> reloads once that shot is shown.</summary>
        internal bool ReloadPending { get; set; }

        public event Action? Attacked;

        public double GetAttackRange()
        {
            Item? source = RangeSource ?? Item;
            if (source == null)
                return DefaultMeleeAttackRange;

            int range = Math.Max(0, StatCollection.Normalize(source.GetStat(CharacterStat.AttackRange)));
            if (range <= 0)
                return DefaultMeleeAttackRange;

            // The client's weapon range (Gamecode.dll 0x1009a9b2): the weapon's AttackRange raised by the wielder's
            // WeaponRange percent, truncated, at most 40.
            int weaponRange = StatCollection.Normalize(Wielder?.Stats.Get(CharacterStat.WeaponRange) ?? 0);
            return Math.Min(MaxAttackRange, (int)(range + (long)range * weaponRange / 100.0));
        }

        /// <summary>The client never lets a weapon reach further than this.</summary>
        public const int MaxAttackRange = 40;

        public bool IsInRange()
        {
            Character? wielder = Wielder;
            Character? target = wielder?.TryResolveFightingTarget();
            if (wielder == null || target == null)
                return false;

            return wielder.GetEdgeDistanceTo(target) <= GetAttackRange();
        }

        /// <summary>
        /// A swing from this weapon would land now: a target, in this weapon's range and in sight, and not a ranged
        /// weapon on the move.
        /// </summary>
        public bool CanHitNow()
        {
            Character? wielder = Wielder;
            Character? target = wielder?.TryResolveFightingTarget();
            return wielder != null && target != null
                && !(IsRanged() && wielder.Motor.HoldsFire)
                && Movement.Net.LagCompensation.Reaches(wielder, target, GetAttackRange(), out _);
        }

        /// <summary>
        /// Advances the attack/recharge clock. Returns true when this tick consumed a swing.
        /// </summary>
        public bool Tick(double deltaTime)
        {
            if (deltaTime <= 0.0)
                return false;

            if (IsRanged() && Wielder?.Motor.HoldsFire == true)
                return false;

            if (IsReloading)
                return false;

            _timer += deltaTime;

            if (State == WeaponState.Attacking && _timer >= AttackSpeed)
            {
                Character? wielder = Wielder;
                Character? target = wielder?.TryResolveFightingTarget();
                if (wielder == null || target == null
                    || !Movement.Net.LagCompensation.Reaches(wielder, target, GetAttackRange(), out _))
                    return false;

                // Recharging before the hit lands: a proc of it that re-arms the weapons must see the recharge owed.
                _timer = 0.0;
                State = WeaponState.Recharging;
                Attacked?.Invoke();
                return true;
            }

            if (State == WeaponState.Recharging && _timer >= RechargeSpeed)
            {
                _timer = 0.0;
                State = WeaponState.Attacking;
            }

            return false;
        }

        /// <summary>
        /// The client's melee/ranged split (Gamecode.dll 0x1008088f, used by the dual-wield check 0x1006914e to pick
        /// Multi Melee or Multi Ranged): a weapon is melee when its AmmoType is below 1 and ranged otherwise.
        /// InitiativeType and Attack skills do not decide it, so a cyberdeck (AmmoType 10, Material Creation) is ranged.
        /// </summary>
        public bool IsRanged()
            => DamageItem is Item style
                && style.IsWieldableCombatWeapon()
                && style.GetStat(CharacterStat.AmmoType) >= 1;

        public void ResetAttack()
        {
            _timer = 0.0;
            State = WeaponState.Attacking;
        }

        /// <summary>
        /// Starts this weapon <paramref name="seconds"/> short of recharged, for a swing another weapon in its hand made.
        /// More than its own recharge is kept in full.
        /// </summary>
        public void OweRecharge(double seconds)
        {
            if (seconds <= 0.0)
                return;

            _timer = RechargeSpeed - seconds;
            State = WeaponState.Recharging;
        }

        public void ConfigureBaseSpeeds(double attackSpeedSeconds, double rechargeSpeedSeconds)
        {
            BaseAttackSpeed = attackSpeedSeconds > 0.0
                ? attackSpeedSeconds
                : DefaultAttackSpeedSeconds;
            BaseRechargeSpeed = rechargeSpeedSeconds > 0.0
                ? rechargeSpeedSeconds
                : DefaultRechargeSpeedSeconds;
            RefreshEffectiveSpeeds();
        }

        /// <summary>
        /// Recompute effective cycle from base delays, the wielder's initiative skill and AggDef:
        /// attack = Base - Init/600 - skew, recharge = Base - Init/300 - skew, each floored at 1s. Initiative past
        /// <see cref="NanoDelayCalculator.InitiativeSoftCap"/> counts a third as much (attack 1 s per 1800, recharge 1 s
        /// per 900), and negative initiative lengthens both phases (Reimagine's live timings: a level 1 Leet at -1442
        /// init, a Heckler at -736, LoTV at 1663).
        /// The full AggDef is taken as it is, not held to the slider's -100..100: an item bonus takes a player past 100,
        /// and a Shadowlands mob's slider climbs with the players on its hate list (<see cref="Ai.NpcBrain"/>, up to 150
        /// by Reimagine's measurements), swinging faster each step. Only the player's own slider request is clamped
        /// (<see cref="MessageHandlers.SetStatMessageHandler"/>).
        /// </summary>
        public void RefreshEffectiveSpeeds()
        {
            double skewSeconds = 0.0;
            int initiative = 0;
            if (Wielder != null)
            {
                int aggDef = Wielder.Stats.Get(CharacterStat.AggDef);
                if (!StatCollection.IsUnset(aggDef))
                    skewSeconds = (aggDef - 75) / 100.0;

                // Full value: base + modifiers + attribute trickle. Not floored at 0: a debuffed wielder swings slower.
                initiative = Wielder.Stats.GetOrZero(InitiativeSkill());
            }

            AttackSpeed = Math.Max(MinCycleSeconds, BaseAttackSpeed - InitiativeSeconds(initiative, 600.0) - skewSeconds);
            RechargeSpeed = Math.Max(MinCycleSeconds, BaseRechargeSpeed - InitiativeSeconds(initiative, 300.0) - skewSeconds);
        }

        /// <summary>
        /// Seconds <paramref name="initiative"/> takes off a phase: one second per <paramref name="initPerSecond"/> up to
        /// the soft cap, one per three times that above it.
        /// </summary>
        static double InitiativeSeconds(int initiative, double initPerSecond)
            => initiative <= NanoDelayCalculator.InitiativeSoftCap
                ? initiative / initPerSecond
                : NanoDelayCalculator.InitiativeSoftCap / initPerSecond
                    + (initiative - NanoDelayCalculator.InitiativeSoftCap) / (initPerSecond * 3.0);

        /// <summary>
        /// The weapon's InitiativeType (440) names the skill: Melee Init, Ranged Init or Physical Init.
        /// Without one, ranged weapons use Ranged Init, fists Physical Init, anything else Melee Init.
        /// </summary>
        public CharacterStat InitiativeSkill()
        {
            WeaponFlags flags = DamageItem?.GetWeaponFlags() ?? WeaponFlags.None;
            if ((flags & WeaponFlags.Ranged) != 0)
                return CharacterStat.RangedInit;
            if ((flags & WeaponFlags.Unarmed) != 0)
                return CharacterStat.PhysicalInit;
            if ((flags & WeaponFlags.Melee) != 0)
                return CharacterStat.MeleeInit;
            if (IsRanged())
                return CharacterStat.RangedInit;
            return IsSyntheticFist || DamageItem == null ? CharacterStat.PhysicalInit : CharacterStat.MeleeInit;
        }

        public static bool IsInitiativeStat(CharacterStat stat)
            => stat is CharacterStat.MeleeInit or CharacterStat.RangedInit or CharacterStat.PhysicalInit;
    }
}
