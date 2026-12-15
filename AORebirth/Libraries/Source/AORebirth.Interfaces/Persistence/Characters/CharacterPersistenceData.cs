namespace AORebirth.Interfaces.Persistence.Characters
{
    using System;
    using System.Collections.Generic;

    /// <summary>Existing characters-row gameplay projection. Other character columns are never overwritten.</summary>
    public sealed class CharacterStateData
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public int Playfield { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float HeadingW { get; set; }
        public float HeadingX { get; set; }
        public float HeadingY { get; set; }
        public float HeadingZ { get; set; }

        /// <summary>The owning account's login.AccountFlags (read at load; never saved from here).</summary>
        public int AccountFlags { get; set; }

        /// <summary>The owning account's account_gm_roles.Role names, comma-separated (read at load; never saved from here).</summary>
        public string Roles { get; set; }
    }

    /// <summary>Persisted base value, not an effective value with equipment/nano modifiers applied.</summary>
    public sealed class CharacterStatData
    {
        public int StatId { get; set; }
        public int StatValue { get; set; }
    }

    public sealed class PersistedItemData
    {
        public int InstanceId { get; set; }
        public int ContainerType { get; set; }
        public int ContainerInstance { get; set; }
        public int ContainerPlacement { get; set; }
        public int ItemType { get; set; }
        public int LowId { get; set; }
        public int HighId { get; set; }
        public int Quality { get; set; }
        public int StackCount { get; set; }
        public int Source { get; set; }
        /// <summary>UTC DateTime ticks when a temporary item stops existing; null never expires.</summary>
        public long? ExpiresAtUtcTicks { get; set; }
    }

    public sealed class ItemLocationData
    {
        public int InstanceId { get; set; }
        public int ContainerType { get; set; }
        public int ContainerInstance { get; set; }
        public int ContainerPlacement { get; set; }
        /// <summary>Null preserves the stored count for a location-only operation.</summary>
        public int? StackCount { get; set; }
        /// <summary>Null preserves the stored expiry; a value replaces it (a temporary item's clock paused at logout).</summary>
        public long? ExpiresAtUtcTicks { get; set; }
    }

    public sealed class ItemStackData
    {
        public int InstanceId { get; set; }
        public int ExpectedCount { get; set; }
        public int FinalCount { get; set; }
    }

    /// <summary>A stored item instance whose QL changes in place (a leveling item following its wearer's level).</summary>
    public sealed class ItemQualityData
    {
        public int InstanceId { get; set; }
        public int ExpectedQuality { get; set; }
        public int FinalQuality { get; set; }
    }

    public sealed class CharacterInventoryMutationData
    {
        public int CharacterId { get; set; }
        /// <summary>Exact durable source rows to lock and compare before moving a shared persisted container item.</summary>
        public IList<PersistedItemData> ExpectedSources { get; set; } = new List<PersistedItemData>();
        public IList<PersistedItemData> Inserts { get; set; } = new List<PersistedItemData>();
        public IList<ItemLocationData> Locations { get; set; } = new List<ItemLocationData>();
        public IList<ItemStackData> Stacks { get; set; } = new List<ItemStackData>();
        public IList<ItemQualityData> Qualities { get; set; } = new List<ItemQualityData>();
        public IList<int> UploadedNanoIds { get; set; } = new List<int>();
        public IList<CharacterStatData> FinalStats { get; set; } = new List<CharacterStatData>();
        public IList<int> EmptyContainersBeforeRetire { get; set; } = new List<int>();
        /// <summary>A player shop change stored in the same transaction as the items and stats (null when none).</summary>
        public PlayerShopMutationData? PlayerShop { get; set; }
    }

    /// <summary>What a <see cref="PlayerShopMutationData"/> does to the shop's rows.</summary>
    public enum PlayerShopMutationKind
    {
        /// <summary>Inserts the shop row (owner, name, zero balance).</summary>
        Rent = 1,

        /// <summary>Sets the shop's name.</summary>
        Rename = 2,

        /// <summary>Deletes the shop row; refused unless the balance is zero and nothing is for sale.</summary>
        Abandon = 3,

        /// <summary>Inserts the asking price of an item the same transaction moves into the shop.</summary>
        Stock = 4,

        /// <summary>Changes an item's asking price.</summary>
        Price = 5,

        /// <summary>Deletes the asking price of an item the same transaction moves back to its owner.</summary>
        Unstock = 6,

        /// <summary>
        /// Deletes the asking price of an item the same transaction moves to its buyer (refused unless it still asks
        /// ExpectedPrice) and adds that price to the shop's balance.
        /// </summary>
        Sale = 7,

        /// <summary>Takes Amount from the shop's balance (refused unless the balance holds it).</summary>
        Withdraw = 8
    }

    /// <summary>
    /// One player shop change. Every kind but Sale is the owner's and checks that <see cref="OwnerId"/> still owns
    /// <see cref="ShopId"/>; a row count other than the one expected rolls the whole transaction back.
    /// </summary>
    public sealed class PlayerShopMutationData
    {
        public PlayerShopMutationKind Kind { get; set; }
        public int ShopId { get; set; }
        public int OwnerId { get; set; }
        public int PlayfieldId { get; set; }
        public int TerminalInstance { get; set; }
        public string Name { get; set; }
        public int ItemInstanceId { get; set; }
        public int Price { get; set; }
        public int ExpectedPrice { get; set; }
        public long Amount { get; set; }
        /// <summary>Stock: the most items the shop may hold, counted after this one.</summary>
        public int MaxItems { get; set; }
        /// <summary>Sale: the most the balance may hold after it.</summary>
        public long MaxBalance { get; set; }
    }

    /// <summary>A rented player shop row (player_shops).</summary>
    public sealed class PersistedPlayerShopData
    {
        public int ShopId { get; set; }
        public int PlayfieldId { get; set; }
        public int TerminalInstance { get; set; }
        public int OwnerId { get; set; }
        public string OwnerName { get; set; }
        public string Name { get; set; }
        public long Balance { get; set; }
    }

    /// <summary>The asking price of one item a player shop has for sale (player_shop_items).</summary>
    public sealed class PersistedPlayerShopPriceData
    {
        public int ItemInstanceId { get; set; }
        public int ShopId { get; set; }
        public int Price { get; set; }
    }

    public sealed class CharacterCreditData
    {
        public int CharacterId { get; set; }
        public int Cash { get; set; }
        public IList<int> UploadedNanoIds { get; set; } = new List<int>();

        /// <summary>Other currency stats (a VP shop's Victory Points) written in the same transaction as the cash.</summary>
        public IList<CharacterStatData> Currencies { get; set; } = new List<CharacterStatData>();
    }

    public sealed class ItemCreditMutationData
    {
        public IList<PersistedItemData> Inserts { get; set; } = new List<PersistedItemData>();
        public IList<ItemLocationData> Locations { get; set; } = new List<ItemLocationData>();
        public IList<CharacterCreditData> Characters { get; set; } = new List<CharacterCreditData>();
    }

    public sealed class PersistedActiveNanoData
    {
        public int NanoId { get; set; }
        public int Strain { get; set; }
        public int NanoInstance { get; set; }
        public int DurationCentiseconds { get; set; }
        public long ExpiresAtUtcTicks { get; set; }
    }

    public sealed class PersistedSkillLockData
    {
        public int StatId { get; set; }
        public long ExpiresAtUtcTicks { get; set; }
    }

    /// <summary>One LockPerk cooldown: perk id (charactersperks.PacketId) and absolute UTC expiry.</summary>
    public sealed class PersistedPerkLockData
    {
        public int PerkId { get; set; }
        public long ExpiresAtUtcTicks { get; set; }
    }

    /// <summary>One /pet rename
    public sealed class PersistedPetNameData
    {
        public int PetType { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>One name a player gave their own bag (characterbagnames), keyed by the bag's item instance.</summary>
    public sealed class PersistedBagNameData
    {
        public int BagInstanceId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>One nano line cooldown: the locked nano strain (stat 75) and absolute UTC expiry.</summary>
    public sealed class PersistedNanoLineLockData
    {
        public int NanoStrain { get; set; }
        public long ExpiresAtUtcTicks { get; set; }
    }

    /// <summary>One personal research tier in progress: its research (perk) id and the research XP it still needs.</summary>
    public sealed class PersistedResearchData
    {
        public int ResearchId { get; set; }
        public int RemainingXp { get; set; }
    }

    public sealed class CharacterActiveNanoData
    {
        public int CharacterId { get; set; }
        public IList<PersistedActiveNanoData> ActiveNanos { get; set; } = new List<PersistedActiveNanoData>();
        public IList<CharacterStatData> BaseStats { get; set; } = new List<CharacterStatData>();
    }
}
