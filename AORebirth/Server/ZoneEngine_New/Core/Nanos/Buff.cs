namespace ZoneEngine_New.Core.Nanos
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>Why an active buff left NCU. Only <see cref="Cancelled"/> comes from the owner.</summary>
    public enum BuffRemovalReason
    {
        Expired,
        Cancelled,
        Death,

        /// <summary>A spell removed the buff. Ignores <see cref="ItemTemplate.CanCancel"/>.</summary>
        Stripped,
    }

    /// <summary>Result of asking a character to drop one buff.</summary>
    public enum BuffRemovalOutcome
    {
        Removed,
        NotFound,
        NotCancellable,
    }

    /// <summary>
    /// One applied instance of a <see cref="NanoSpell"/>. Expiry is a UTC deadline, never a
    /// countdown, so a stalled or skipped tick cannot extend a buff.
    /// </summary>
    public sealed class Buff : NanoSpell
    {
        /// <summary>Legacy duration ceiling (100 hours in centiseconds).</summary>
        public const int MaxDurationCentiseconds = 36000000;

        /// <summary>The count GameData writes for "every interval, without end".</summary>
        const int OpenEndedTickCount = 999_999;

        readonly List<PeriodicEffect> _periodic = new();

        Buff(NanoSpell spell, Identity source, int nanoInstance, DateTime expiresAtUtc)
            : base(spell)
        {
            Source = source;
            NanoInstance = nanoInstance;
            ExpiresAtUtc = expiresAtUtc;
            LandedFrom = Modules.HitOrigin.ForTicks;
        }

        /// <summary>
        /// Hits, drains and nano casts: the OnUse functions a buff can repeat or delay from its NCU entry. A drain ticks
        /// like a hit (Trader Extended Line of Credit drains its target's nano every tick, bug #522).
        /// </summary>
        internal static bool IsTimedFunction(ItemSpell spell)
            => (FunctionType)spell.FunctionType is FunctionType.Hit or FunctionType.DrainHit or FunctionType.CastNano
                or FunctionType.TeamCastNano or FunctionType.AreaCastNano or FunctionType.PlayfieldNano
                or FunctionType.CastOnPets or FunctionType.CastNanoIfPossible or FunctionType.NpcCastNanoIfPossible
                or FunctionType.CastNanoIfPossibleOnFightTarget or FunctionType.NpcCastNanoIfPossibleOnFightTarget;

        /// <summary>
        /// A spawn written with a TickCount over 1 brings its monster again every interval while the buff runs, like a
        /// repeating hit (Spawn Larvae Nano 289611: 20 larvae, one each 45 s; team request #207). A single spawn stays a
        /// one-shot of the land, so this is not one of <see cref="IsTimedFunction"/>. So does one written to go on until
        /// something else ends it: Exploding Cocoon Starter 257095 (999999 ticks) would bring a lootable Ankari'Heru every
        /// 20 s to the end of the nano from any cocoon left alive.
        /// </summary>
        internal static bool IsRepeatingSpawn(ItemSpell spell)
            => spell.TickCount > 1 && spell.TickCount < OpenEndedTickCount && spell.TickInterval > 0
                && (FunctionType)spell.FunctionType is FunctionType.SpawnMonster2 or FunctionType.SpawnMonsterRot;

        /// <summary>
        /// One tick after a delay (TickCount 1, TickInterval N): runs once, N centiseconds after landing, and not at the
        /// land. Proc buffs refresh this way: Soothing Herbs 263341 lasts 50 s and recasts itself at 45 s. Every function
        /// the land runs is delayed so, not only hits and casts: Self Termination 288457's Set Health 0 (TickInterval 370)
        /// kills its drone 3.7 s after the cast, after its GfxEffects at 1.5, 3 and 3.5 s (retail capture 2026-12-05). The
        /// buff's own modifiers (<see cref="IsBuffModifier"/>) hold for its whole life and are never delayed.
        /// </summary>
        internal static bool IsDelayedOnce(ItemSpell spell)
            => spell.TickCount == 1 && spell.TickInterval > 0 && (IsTimedFunction(spell) || !IsBuffModifier(spell));

        /// <summary>
        /// Functions a buff holds while it is in NCU, which every rebase applies (stat modifiers, flags, action
        /// restrictions, absorb pools, shape, procs), rather than effects its land runs once.
        /// </summary>
        internal static bool IsBuffModifier(ItemSpell spell)
            => (FunctionType)spell.FunctionType is FunctionType.Modify or FunctionType.ScalingModify or FunctionType.Skill
                or FunctionType.ModifyPercentage or FunctionType.MonsterShape or FunctionType.CanFly or FunctionType.SetFlag
                or FunctionType.ChangeActionRestriction or FunctionType.ChangeVariable or FunctionType.HeadMesh
                or FunctionType.AddOffProc or FunctionType.AddDefProc;

        /// <summary>Whether all the buff holds is a change of its holder's Scale ("Increase size by 100", 160067).</summary>
        internal bool OnlyChangesScale()
        {
            bool any = false;
            foreach (List<ItemSpell> spells in SpellList.Values)
            {
                foreach (ItemSpell spell in spells)
                {
                    if (!Inventory.StatModifierSpells.TryReadModify(spell, out CharacterStat stat, out _)
                        || !IsBuffModifier(spell) || stat != CharacterStat.Scale
                        || spell.Is(FunctionType.MonsterShape) || spell.Is(FunctionType.SetFlag))
                        return false;
                    any = true;
                }
            }

            return any;
        }

        /// <summary>
        /// Repeated hits, child-nano casts and spawns use their data-defined count and interval (centiseconds).
        /// Landing runs the first application; the rest run only while the parent buff remains active.
        /// A delayed single tick (<see cref="IsDelayedOnce"/>) is not run by the land; it falls due one interval
        /// after <paramref name="landedUtc"/>.
        /// </summary>
        void SchedulePeriodic(DateTime nowUtc, DateTime landedUtc, int hitsAlreadyDone)
        {
            _periodic.Clear();
            if (!SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells))
                return;

            for (int i = 0; i < spells.Count; i++)
            {
                ItemSpell spell = spells[i];
                if (IsDelayedOnce(spell))
                {
                    _periodic.Add(new PeriodicEffect(spell, 1, landedUtc.AddMilliseconds(spell.TickInterval * 10.0)));
                    continue;
                }

                if ((!IsTimedFunction(spell) && !IsRepeatingSpawn(spell)) || spell.TickCount <= 1 || spell.TickInterval == 0)
                    continue;

                int remaining = spell.TickCount - hitsAlreadyDone;
                if (remaining > 0)
                    _periodic.Add(new PeriodicEffect(spell, remaining, nowUtc.AddMilliseconds(spell.TickInterval * 10.0)));
            }
        }

        /// <summary>
        /// Periodic functions due by <paramref name="nowUtc"/>. A repeating tick that would land at or after expiry
        /// is dropped; a delayed single tick due exactly at expiry still runs (proc carrier 267028 lasts 1 cs and lands
        /// its self buff 267027 at 1 cs). Each returned entry is one tick.
        /// </summary>
        public void CollectDueTicks(DateTime nowUtc, List<ItemSpell> due)
        {
            ArgumentNullException.ThrowIfNull(due);
            for (int i = 0; i < _periodic.Count; i++)
            {
                PeriodicEffect effect = _periodic[i];
                bool runsAtExpiry = IsDelayedOnce(effect.Spell);
                while (effect.Remaining > 0 && effect.NextUtc <= nowUtc
                    && (effect.NextUtc < ExpiresAtUtc || (runsAtExpiry && effect.NextUtc == ExpiresAtUtc)))
                {
                    due.Add(effect.Spell);
                    effect.Remaining--;
                    effect.NextUtc = effect.NextUtc.AddMilliseconds(effect.Spell.TickInterval * 10.0);
                }
            }
        }

        /// <summary>
        /// Repeating functions that ask for a damage percent that just rose (<see cref="Entities.DamageByType"/>). They
        /// also run between their intervals, and keep their schedule: live's Urqhart had his melee shield up 0.7 s after
        /// he lost 6% to melee, not at the next 20 s tick of Adopt Damage 251942 (LiveCapture 2026-12-26).
        /// </summary>
        internal void CollectDamageChecks(int raised, List<ItemSpell> due)
        {
            for (int i = 0; i < _periodic.Count; i++)
            {
                PeriodicEffect effect = _periodic[i];
                if (effect.Remaining > 0 && !IsDelayedOnce(effect.Spell) && Entities.DamageByType.Reads(effect.Spell, raised))
                    due.Add(effect.Spell);
            }
        }

        sealed class PeriodicEffect(ItemSpell spell, int remaining, DateTime nextUtc)
        {
            public ItemSpell Spell { get; } = spell;

            public int Remaining { get; set; } = remaining;

            public DateTime NextUtc { get; set; } = nextUtc;
        }

        /// <summary>Caster identity. Kept so buffs can be attributed and audited.</summary>
        public Identity Source { get; }

        /// <summary>
        /// The perk action or proc this landed from, which its ticks still count as (module API 1.26); null for any other.
        /// Not stored: an entry restored at login ticks as an ordinary nano.
        /// </summary>
        internal Modules.HitOrigin? LandedFrom { get; }

        /// <summary>The caster's name, level and, for a pet, owning player, for a tick after the caster left. Not stored.</summary>
        internal string CasterName { get; private set; } = string.Empty;

        internal int CasterLevel { get; private set; }

        internal Identity CasterOwner { get; private set; }

        internal void RememberCaster(Entities.Character caster)
        {
            CasterName = Modules.ModuleHooks.FighterName(caster);
            CasterLevel = caster.Stats.GetOrZero(CharacterStat.Level);
            CasterOwner = Modules.ModuleHooks.PetOwnerIdentity(caster);
        }

        /// <summary>
        /// A playfield nano put this entry on its owner, or a nano such an entry casts did: it is the owner's own nano, so
        /// its later ticks run as the owner's too, as its landing did (<see cref="NanoRuntime.IsPlayfieldLandingOn"/>).
        /// Not stored: an entry restored at login ticks as its source's again.
        /// </summary>
        public bool IsPlayfieldLanding { get; internal set; }

        /// <summary>Per-character NCU entry id the client uses to address this buff.</summary>
        public int NanoInstance { get; }

        public DateTime ExpiresAtUtc { get; private set; }

        /// <summary>
        /// Brings the end forward by <paramref name="amount"/> (ReduceNanoStrainDuration). The caller removes a buff
        /// this runs out; periodic ticks already stop at the expiry (<see cref="CollectDueTicks"/>).
        /// </summary>
        internal void Shorten(TimeSpan amount)
        {
            if (amount > TimeSpan.Zero)
                ExpiresAtUtc -= amount;
        }

        /// <summary>
        /// Buff functions the target runs while the nano is up. Reapplied by every rebase,
        /// so a removed buff needs no inverse operation.
        /// </summary>
        public IReadOnlyList<ItemSpell> ModifierSpells
        {
            get
            {
                if (SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? use))
                    return use;
                return SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear) ? wear : [];
            }
        }

        /// <summary>
        /// The absorb layers this buff grants: ChangeVariable on an Absorb AC stat (238-246; 273386 gives 1334 to each of
        /// Projectile through Poison). The stat is the pool of damage of that type still absorbed. The owner adds the grant
        /// when the buff lands and takes back what is left of it when the buff leaves.
        /// </summary>
        public IEnumerable<(CharacterStat Stat, int Amount)> AbsorbGrants
        {
            get
            {
                IReadOnlyList<ItemSpell> spells = ModifierSpells;
                for (int i = 0; i < spells.Count; i++)
                {
                    ItemSpell spell = spells[i];
                    if (!spell.Is(FunctionType.ChangeVariable)
                        || !spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int amount))
                        continue;

                    var stat = (CharacterStat)statId;
                    if (amount > 0 && DamageCalculator.IsAbsorbStat(stat))
                        yield return (stat, amount);
                }
            }
        }

        /// <summary>What is left of this buff's grant to <paramref name="stat"/>.</summary>
        public int AbsorbLeft(CharacterStat stat)
            => _absorbLeft != null && _absorbLeft.TryGetValue(stat, out int left) ? left : 0;

        internal void SetAbsorbLeft(CharacterStat stat, int left)
        {
            _absorbLeft ??= new Dictionary<CharacterStat, int>();
            _absorbLeft[stat] = Math.Max(0, left);
        }

        /// <summary>Takes up to <paramref name="amount"/> off what this buff has left for <paramref name="stat"/>; returns what it took.</summary>
        internal int SpendAbsorb(CharacterStat stat, int amount)
        {
            int left = AbsorbLeft(stat);
            int spent = Math.Min(left, amount);
            if (spent > 0)
                _absorbLeft![stat] = left - spent;
            return spent;
        }

        /// <summary>What is left of each absorb layer this buff granted, by stat. Null until it grants one.</summary>
        Dictionary<CharacterStat, int>? _absorbLeft;

        /// <summary>Functions to run once when the buff leaves NCU.</summary>
        public IReadOnlyList<ItemSpell> TerminateSpells
            => SpellList.TryGetValue(EventType.OnTerminate, out List<ItemSpell>? spells) ? spells : [];

        /// <param name="untilRemoved">
        /// The entry ignores its TimeExist and lasts until something removes it (an NPC's death for a
        /// <see cref="NanoSpell.LastsUntilNpcDeath"/> nano).
        /// </param>
        public static Buff Create(NanoSpell spell, Identity source, int nanoInstance, DateTime nowUtc, bool untilRemoved = false)
        {
            ArgumentNullException.ThrowIfNull(spell);

            if (!spell.IsBuff)
            {
                throw new InvalidOperationException(
                    "Nano " + spell.Id + " is not a buff and cannot occupy NCU.");
            }

            int duration = untilRemoved ? MaxDurationCentiseconds : ClampedDuration(spell);
            var buff = new Buff(spell, source, nanoInstance, nowUtc.AddMilliseconds(duration * 10L));
            // The land runs the initial hit.
            buff.SchedulePeriodic(nowUtc, nowUtc, hitsAlreadyDone: 1);
            return buff;
        }

        /// <summary>
        /// Rebuilds a persisted buff. The stored deadline is kept as-is, so time spent offline
        /// counts against the buff instead of being refunded on login.
        /// </summary>
        public static Buff Restore(NanoSpell spell, Identity source, int nanoInstance, DateTime expiresAtUtc)
        {
            ArgumentNullException.ThrowIfNull(spell);
            var buff = new Buff(spell, source, nanoInstance, expiresAtUtc);
            // Ticks restart from now; the expiry cut in CollectDueTicks keeps them inside what is left. A delayed single
            // tick keeps its place before the stored expiry (a proc buff's self-recast stays 5 s before its end), and one
            // whose time passed while offline runs on the first tick.
            DateTime landedUtc = expiresAtUtc.AddMilliseconds(-ClampedDuration(spell) * 10L);
            buff.SchedulePeriodic(DateTime.UtcNow, landedUtc, hitsAlreadyDone: 1);
            return buff;
        }

        /// <summary>
        /// The NCU entry's lifetime: its duration within 1 cs and the ceiling, or the ceiling for one that runs until
        /// removed (TimeExist -1 read as 0 used to make it 1 cs, so it ended before its first tick).
        /// </summary>
        static int ClampedDuration(NanoSpell spell)
            => spell.RunsUntilRemoved
                ? MaxDurationCentiseconds
                : Math.Clamp(spell.DurationCentiseconds, 1, MaxDurationCentiseconds);

        public bool IsExpired(DateTime nowUtc) => nowUtc >= ExpiresAtUtc;

        /// <summary>Remaining lifetime in centiseconds, floored at 0.</summary>
        public int RemainingCentiseconds(DateTime nowUtc)
        {
            double remaining = (ExpiresAtUtc - nowUtc).TotalMilliseconds / 10.0;
            if (remaining <= 0)
                return 0;

            return remaining >= MaxDurationCentiseconds ? MaxDurationCentiseconds : (int)remaining;
        }

        /// <summary>
        /// True when this buff may leave for <paramref name="reason"/>. Only an owner-driven
        /// cancel can be refused; expiry, replacement, death and playfield exit always win.
        /// </summary>
        public bool TryCancel(BuffRemovalReason reason)
            => reason != BuffRemovalReason.Cancelled || CanCancel;
    }
}
