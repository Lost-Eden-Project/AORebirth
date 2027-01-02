namespace ZoneEngine_New.Core.Characters
{
    using System.Collections.Generic;

    using ZoneEngine_New.Core.Data;

    /// <summary>
    /// Everything a login loads for one character. A record: change one member with <c>with</c>, which keeps every
    /// other one. Never rebuild it member by member: a member left out loads as empty, and the next save of that set
    /// then stores the empty set over the character's own (the login that dropped trained perks and research).
    /// </summary>
    public sealed record CharacterHydrationResult
    {
        public CharacterRecord Character { get; init; } = null!;

        public IReadOnlyList<StatRecord> Stats { get; init; } = [];

        public IReadOnlyList<ItemInstanceRecord> Items { get; init; } = [];

        public IReadOnlyList<int> UploadedNanoIds { get; init; } = [];

        /// <summary>Stored NCU. Entries whose deadline already passed are dropped on apply.</summary>
        public IReadOnlyList<ActiveNanoRecord> ActiveNanos { get; init; } = [];

        /// <summary>Stored LockSkill cooldowns. Expired entries are dropped on apply.</summary>
        public IReadOnlyList<SkillLockRecord> SkillLocks { get; init; } = [];

        /// <summary>Trained perk ids from charactersperks.</summary>
        public IReadOnlyList<int> TrainedPerkIds { get; init; } = [];

        /// <summary>Stored LockPerk cooldowns (StatId = perk id). Expired entries are dropped on apply.</summary>
        public IReadOnlyList<SkillLockRecord> PerkLocks { get; init; } = [];

        /// <summary>Personal research tiers in progress from characterresearch.</summary>
        public IReadOnlyList<ResearchProgressRecord> Research { get; init; } = [];

        /// <summary>Stored nano line cooldowns (StatId = nano strain). Expired entries are dropped on apply.</summary>
        public IReadOnlyList<SkillLockRecord> NanoLineLocks { get; init; } = [];

        /// <summary>Stored raid locks (characterraidlocks). Expired entries are dropped on apply.</summary>
        public IReadOnlyList<RaidLockRecord> RaidLocks { get; init; } = [];

        /// <summary>Stored /pet rename names per pet type from characterpetnames.</summary>
        public IReadOnlyList<PetNameRecord> PetNames { get; init; } = [];

        /// <summary>Stored names of the character's bags from characterbagnames.</summary>
        public IReadOnlyList<BagNameRecord> BagNames { get; init; } = [];

        /// <summary>The organizations row for the character's Clan stat, or null when it has none.</summary>
        /// <summary>The character's org_members row with its organization; null when it belongs to none.</summary>
        public ZoneEngine_New.Core.Organizations.OrgMembershipRow? Organization { get; init; }

        public bool IsSpawnReady => CharacterHydrationValidator.Validate(this).IsValid;
    }
}
