namespace ZoneEngine_New.Core.Modules
{
    using System;

    using AORebirth.Modules.Events;

    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// What the hits and heals running now come from (module API 1.26): a perk action, a proc, a special's item or a
    /// nano's tick, held for the thread while its functions run, so a nano one of them casts still counts as its. Item
    /// functions run synchronously on a playfield tick, so a thread static carries it without allocating.
    /// </summary>
    internal readonly record struct HitOrigin(HealthSource Source, int Id)
    {
        [ThreadStatic]
        static State t_current;

        internal struct State
        {
            public bool Active;
            public HitOrigin Origin;
            public Buff? AbsentCastersBuff;
        }

        /// <summary>
        /// The origin of a hit whose own is <paramref name="source"/> and <paramref name="id"/>: the running perk, proc or
        /// special, else a tick (with the hit's own nano id), else the hit's own.
        /// </summary>
        public static HitOrigin Of(HealthSource source, int id)
        {
            if (!t_current.Active)
                return new HitOrigin(source, id);
            return t_current.Origin.Source == HealthSource.NanoOverTime
                ? new HitOrigin(HealthSource.NanoOverTime, id)
                : t_current.Origin;
        }

        /// <summary>What a buff landing now remembers for its ticks: the perk or proc it came from; null for any other.</summary>
        public static HitOrigin? ForTicks
            => t_current.Active && t_current.Origin.Source is HealthSource.Perk or HealthSource.Proc ? t_current.Origin : null;

        /// <summary>The buff whose tick is running while its caster is not on the playfield; null otherwise.</summary>
        public static Buff? AbsentCastersBuff => t_current.AbsentCastersBuff;

        /// <summary>Everything until the scope ends comes from <paramref name="source"/>.</summary>
        public static Scope Begin(HealthSource source, int id)
            => Enter(new State { Active = true, Origin = new HitOrigin(source, id) });

        /// <summary>A tick (or the end) of <paramref name="nano"/>. <paramref name="casterPresent"/>: its caster is still on the playfield.</summary>
        public static Scope Tick(object nano, bool casterPresent)
        {
            var buff = nano as Buff;
            return Enter(new State
            {
                Active = true,
                Origin = buff?.LandedFrom ?? new HitOrigin(HealthSource.NanoOverTime, 0),
                AbsentCastersBuff = casterPresent ? null : buff
            });
        }

        /// <summary>What a death sets off is not the killing hit's.</summary>
        public static Scope None() => Enter(default);

        static Scope Enter(State state)
        {
            var scope = new Scope(t_current);
            t_current = state;
            return scope;
        }

        public readonly ref struct Scope
        {
            readonly State _outer;

            internal Scope(in State outer) => _outer = outer;

            public void Dispose() => t_current = _outer;
        }
    }

    /// <summary>What a hit was, given to <see cref="Entities.Character.ApplyDamage"/> for its <see cref="HealthResolvedEvent"/>.</summary>
    /// <param name="Absorbed">What the target's absorb layers took of it already.</param>
    /// <param name="Reflected">What the target's reflect turned away.</param>
    /// <param name="ShieldPart">Returned damage: how much of it is the damage shield's, the rest being reflect's.</param>
    internal readonly record struct HealthHit(HealthSource Source, int SourceId, int Slot, int DamageType, HealthResult Result,
        int Absorbed = 0, int Reflected = 0, int ShieldPart = 0)
    {
        /// <summary>A hit nothing more is known of.</summary>
        public static HealthHit Unknown(HealthResult result) => new(HealthSource.Other, 0, 0, 0, result);
    }
}
