namespace AORebirth.Modules.Events
{
    using AORebirth.Modules.World;

    /// <summary>Whether health was taken or given back (module API 1.26).</summary>
    public enum HealthKind
    {
        Damage,
        Heal
    }

    /// <summary>What took health or gave it back (module API 1.26).</summary>
    public enum HealthSource
    {
        /// <summary>A weapon's, a fist's or a monster's own swing.</summary>
        Weapon = 0,

        /// <summary>A special attack, with what its item does.</summary>
        Special = 1,

        /// <summary>A nano landing.</summary>
        Nano = 2,

        /// <summary>A nano's later ticks, with the nanos they cast, and what it does as it ends.</summary>
        NanoOverTime = 3,

        /// <summary>A perk action, with the nanos it casts and their ticks.</summary>
        Perk = 4,

        /// <summary>A proc: a weapon's own OnHit, or a nano's; ticks included.</summary>
        Proc = 5,

        /// <summary>A used item.</summary>
        Item = 6,

        /// <summary>Damage the target's reflect sent back at whoever hit it.</summary>
        Reflect = 7,

        /// <summary>A damage shield's answer to a hit.</summary>
        DamageShield = 8,

        /// <summary>Anything else.</summary>
        Other = 9
    }

    /// <summary>How a hit landed (module API 1.26). A heal is always <see cref="Hit"/>.</summary>
    public enum HealthResult
    {
        Hit,
        Critical,
        Glancing,
        Missed,
        Evaded,
        Resisted,

        /// <summary>An attack shield (Keeper Ward) took the whole hit.</summary>
        Blocked
    }

    /// <summary>
    /// One hit, miss or heal between any two characters: players, pets and creatures alike (module API 1.26). Raised after
    /// the health changed and before a killing hit's death is handled. A struct: raising it allocates nothing.
    /// </summary>
    public readonly struct HealthResolvedEvent
    {
        public int PlayfieldId { get; init; }

        /// <summary>When the engine raised it, on <see cref="IZoneClock"/>.</summary>
        public long Timestamp { get; init; }

        /// <summary>
        /// Who did it; empty when nobody did. A nano's tick names the nano's caster, also when that character has left the
        /// playfield.
        /// </summary>
        public EntityRef Actor { get; init; }

        /// <summary>The player who owns the actor when it is a pet; empty otherwise.</summary>
        public EntityRef ActorOwner { get; init; }

        /// <summary>The actor's name; empty when unknown (the departed caster of a nano restored at login).</summary>
        public string ActorName { get; init; }

        public int ActorLevel { get; init; }

        public EntityRef Target { get; init; }

        /// <summary>The player who owns the target when it is a pet; empty otherwise.</summary>
        public EntityRef TargetOwner { get; init; }

        public string TargetName { get; init; }

        public int TargetLevel { get; init; }

        public HealthKind Kind { get; init; }

        public HealthSource Source { get; init; }

        /// <summary>
        /// Weapon: the weapon's low item id, 0 unarmed. Special: its stat id. Nano, NanoOverTime: the nano id. Perk: the
        /// perk action's item template id. Proc: the nano that procced, else the weapon's low item id. Item: its low id.
        /// Else 0.
        /// </summary>
        public int SourceId { get; init; }

        /// <summary>Weapon: the slot AttackInfo is sent with; else 0.</summary>
        public int Slot { get; init; }

        /// <summary>The damage type's AC stat (90 to 97), or 0.</summary>
        public int DamageType { get; init; }

        public HealthResult Result { get; init; }

        /// <summary>Health really taken or given back; 0 for a miss.</summary>
        public int Amount { get; init; }

        /// <summary>Overkill, or overheal.</summary>
        public int Over { get; init; }

        /// <summary>What the target's absorb layers and nano shield took.</summary>
        public int Absorbed { get; init; }

        /// <summary>What the target's reflect turned away.</summary>
        public int Reflected { get; init; }

        /// <summary>The target's health after it.</summary>
        public int HealthAfter { get; init; }

        public int MaxHealth { get; init; }

        /// <summary>This hit killed the target.</summary>
        public bool Killed { get; init; }
    }

    /// <summary>
    /// A buff's absorb layer took damage for its wearer (module API 1.26). Raised once for each buff that gave, ahead of
    /// the <see cref="HealthResolvedEvent"/> of the hit it was spent on.
    /// </summary>
    public readonly struct AbsorbSpentEvent
    {
        public int PlayfieldId { get; init; }

        /// <summary>When the engine raised it, on <see cref="IZoneClock"/>.</summary>
        public long Timestamp { get; init; }

        /// <summary>Who cast the buff, also when that character has left the playfield.</summary>
        public EntityRef Caster { get; init; }

        /// <summary>The player who owns the caster when it is a pet; empty otherwise.</summary>
        public EntityRef CasterOwner { get; init; }

        /// <summary>The caster's name; empty when unknown.</summary>
        public string CasterName { get; init; }

        public EntityRef Wearer { get; init; }

        public int NanoId { get; init; }

        public int Amount { get; init; }
    }

    /// <summary>A playfield's tick, about once a second (module API 1.26).</summary>
    public readonly struct PlayfieldPulseEvent
    {
        public int PlayfieldId { get; init; }

        /// <summary>When the engine raised it, on <see cref="IZoneClock"/>.</summary>
        public long Timestamp { get; init; }
    }
}
