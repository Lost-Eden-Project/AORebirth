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
        /// <summary>A mail change stored in the same transaction as the items and stats (null when none).</summary>
        public MailMutationData? Mail { get; set; }
        /// <summary>An NPC's timed flag stored in the same transaction as the items that paid for it (null when none).</summary>
        public NpcFlagData? NpcFlag { get; set; }
    }

    /// <summary>One <c>npc_script_state</c> row: a timed flag of the NPCs of one hash on one playfield.</summary>
    public sealed class NpcFlagData
    {
        public int PlayfieldId { get; set; }
        public string NpcHash { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long ExpiresAtUtcTicks { get; set; }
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
        Withdraw = 8,

        /// <summary>
        /// Opens a lapsed shop (no booth) again at PlayfieldId/TerminalInstance, paid up to PaidUntil; refused unless the
        /// shop is lapsed. The rent comes from the owner's credits, in the same transaction's stats.
        /// </summary>
        Reopen = 9,

        /// <summary>
        /// Pays PeriodSeconds more rent ahead on an open shop (PaidUntil moves on by it); refused unless the shop holds a
        /// booth. The rent comes from the owner's credits, in the same transaction's stats.
        /// </summary>
        PayRent = 10
    }

    /// <summary>
    /// One player shop change. Every kind but Sale is the owner's and checks that <see cref="OwnerId"/> still owns
    /// <see cref="ShopId"/>; a row count other than the one expected rolls the whole transaction back.
    /// </summary>
    public sealed class PlayerShopMutationData
    {
        public PlayerShopMutationKind Kind { get; set; }
        public int ShopId { get; set; }
        /// <summary>The character that rented the shop (its label's name); for a sale, the owner the buyer saw.</summary>
        public int OwnerId { get; set; }
        /// <summary>
        /// The login account (its username) the shop belongs to: every character of the account runs it, and the write
        /// is refused unless the acting character is on that account and the row holds it. Empty for a shop rented by a
        /// character before shops were account-wide (AccountId NULL), which only that character may empty and give up.
        /// </summary>
        public string Account { get; set; } = string.Empty;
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
        /// <summary>Rent, Reopen: when the rent paid runs out (Unix seconds).</summary>
        public long PaidUntil { get; set; }
        /// <summary>PayRent: how far the rent paid moves on (seconds).</summary>
        public int PeriodSeconds { get; set; }
        /// <summary>
        /// Sale: the row the sale leaves in player_shop_sales (its owner's notice and history); null stores none. The
        /// transaction then keeps only the shop's newest <see cref="SalesKept"/> rows.
        /// </summary>
        public PlayerShopSaleData Sale { get; set; }
        /// <summary>Sale: how many of the shop's newest sale rows are kept (1 or more).</summary>
        public int SalesKept { get; set; }
    }

    /// <summary>One stored sale of a player shop (player_shop_sales): what sold, to whom, for how much and when.</summary>
    public sealed class PlayerShopSaleData
    {
        public int ShopId { get; set; }
        public int OwnerId { get; set; }
        public int BuyerId { get; set; }
        public string BuyerName { get; set; } = string.Empty;
        public int LowId { get; set; }
        public int HighId { get; set; }
        public int Quality { get; set; }
        public int StackCount { get; set; }
        public int Price { get; set; }
        /// <summary>Unix seconds (UTC).</summary>
        public long SoldAt { get; set; }
    }

    /// <summary>
    /// The player_shop_sales reads: every shop's kept sales at startup, one shop's when it is read back, and an owner's
    /// unnotified sales, claimed (read and marked notified in one transaction) so each is announced once. Rows are
    /// written only by the sale's own transaction (<see cref="PlayerShopMutationData.Sale"/>).
    /// </summary>
    public interface IPlayerShopSalesPersistenceDao
    {
        /// <summary>The kept sales of every shop (<paramref name="shopId"/> 0) or of one shop, oldest first.</summary>
        IList<PlayerShopSaleData> LoadPlayerShopSales(int shopId);

        /// <summary>Up to <paramref name="limit"/> of the shop's sales not yet announced, oldest first, now marked announced.</summary>
        IList<PlayerShopSaleData> ClaimUnnotifiedPlayerShopSales(int shopId, int limit);
    }

    /// <summary>What a <see cref="PlayerShopRentMutationData"/> does: the server's own rent changes, with no character.</summary>
    public enum PlayerShopRentMutationKind
    {
        /// <summary>
        /// Frees the shop's booth (PlayfieldId and TerminalInstance NULL), keeping its items and balance; refused unless
        /// the shop still holds the booth and its rent paid still ends at PaidUntil.
        /// </summary>
        Lapse = 2
    }

    /// <summary>A rent change of one player shop, stored on its own; a row count other than one throws.</summary>
    public sealed class PlayerShopRentMutationData
    {
        public PlayerShopRentMutationKind Kind { get; set; }
        public int ShopId { get; set; }
        public int PlayfieldId { get; set; }
        public int TerminalInstance { get; set; }
        public long PaidUntil { get; set; }
    }

    /// <summary>A rented player shop row (player_shops).</summary>
    public sealed class PersistedPlayerShopData
    {
        public int ShopId { get; set; }
        /// <summary>The booth's playfield; 0 when the shop lapsed and holds no booth.</summary>
        public int PlayfieldId { get; set; }
        /// <summary>The booth; 0 when the shop lapsed.</summary>
        public int TerminalInstance { get; set; }
        /// <summary>When the rent paid runs out (Unix seconds).</summary>
        public long PaidUntil { get; set; }
        public int OwnerId { get; set; }
        public string OwnerName { get; set; }
        /// <summary>The login account's username the shop belongs to; empty for a character-only shop from before accounts.</summary>
        public string Account { get; set; } = string.Empty;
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

        /// <summary>
        /// Other base stats the character changed before this and nothing has stored, written in the same transaction as the
        /// item rows it takes along; may be negative (a faction standing). Never the cash.
        /// </summary>
        public IList<CharacterStatData> FinalStats { get; set; } = new List<CharacterStatData>();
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

    public enum MailMutationKind
    {
        /// <summary>
        /// Inserts the letter. Its item, if any, is moved into the mail container (item_instances ContainerType 0xC773,
        /// ContainerInstance the mail id, placement 0) by the same transaction, and the postage and credits come out of
        /// the sender's stats in it.
        /// </summary>
        Send = 1,

        /// <summary>Marks the letter read; a letter already read or gone changes nothing.</summary>
        MarkRead = 2,

        /// <summary>
        /// Empties the letter: refused unless it still has the sender, credits, charge and item the server read. The item's
        /// move to the reader and the credits in and out are in the same transaction; a cash-on-delivery letter
        /// also sends PaymentMailId to its sender with the credits paid.
        /// </summary>
        Take = 3,

        /// <summary>Deletes an empty letter; refused when it still holds credits, a cash-on-delivery charge or an item.</summary>
        Delete = 4,

        /// <summary>
        /// Gives the letter, with what it holds and no cash-on-delivery charge, back to its sender; refused unless it holds
        /// exactly what is expected, came from a character and was never returned before.
        /// </summary>
        Return = 5
    }

    /// <summary>
    /// One mail change, stored in the same transaction as the acting character's items and stats
    /// (<see cref="CharacterInventoryMutationData.Mail"/>). A check that fails throws, so nothing of the transaction is
    /// stored and the acting character is reloaded from storage: the server's memory and the letter's row disagree.
    /// </summary>
    public sealed class MailMutationData
    {
        public MailMutationKind Kind { get; set; }

        public int MailId { get; set; }

        /// <summary>Send: who gets the letter. Every other kind: the acting character, whose mailbox holds it.</summary>
        public int RecipientId { get; set; }

        /// <summary>Send: the acting character.</summary>
        public int SenderId { get; set; }

        /// <summary>Send and Return: the name the letter shows as its sender.</summary>
        public string SenderName { get; set; } = string.Empty;

        /// <summary>Send and Return (its new subject): the letter's subject.</summary>
        public string Subject { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        /// <summary>Send: credits for the recipient. Take and Return: the credits the letter must still hold.</summary>
        public long Credits { get; set; }

        /// <summary>Send: the cash-on-delivery charge. Take and Return: the charge the letter must still carry.</summary>
        public long Cod { get; set; }

        /// <summary>Send: the attached item. Take and Return: the item the letter must still hold. 0 for none.</summary>
        public int ItemInstanceId { get; set; }

        /// <summary>Take and Return: the letter's sender as the server read it.</summary>
        public int ExpectedSenderId { get; set; }

        /// <summary>Take of a cash-on-delivery letter: the id of the letter paying its sender.</summary>
        public int PaymentMailId { get; set; }

        public string PaymentSenderName { get; set; } = string.Empty;

        public string PaymentSubject { get; set; } = string.Empty;

        public string PaymentBody { get; set; } = string.Empty;

        /// <summary>
        /// Set by the write. Send and Return: the character the letter was for no longer exists, so the acting character
        /// keeps it. A sent letter is stored in their own mailbox, already returned; one they gave back stays where it is.
        /// </summary>
        public bool Undeliverable { get; set; }
    }

    /// <summary>A stored letter, as a mailbox reads it.</summary>
    public sealed class PersistedMailData
    {
        public int MailId { get; set; }
        public int SenderId { get; set; }
        public string SenderName { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public long Credits { get; set; }
        public long Cod { get; set; }
        public int ItemInstanceId { get; set; }
        public bool Returned { get; set; }
        public DateTime SentAtUtc { get; set; }
        public bool Read { get; set; }
        /// <summary>The sender still has a character (a return needs one to go to).</summary>
        public bool SenderExists { get; set; }
    }

    /// <summary>One character's mailbox as stored: its letters, newest first, and the items they hold.</summary>
    public sealed class PersistedMailboxData
    {
        public IList<PersistedMailData> Letters { get; set; } = new List<PersistedMailData>();
        public IList<PersistedItemData> Items { get; set; } = new List<PersistedItemData>();
    }

    /// <summary>The character a name names, and how many letters its mailbox holds.</summary>
    public sealed class MailRecipientData
    {
        public int CharacterId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Letters { get; set; }
    }

    /// <summary>The mail table's reads and the server's own expiry sweep. Letter changes go through a character's transaction.</summary>
    public interface IMailPersistenceDao
    {
        /// <summary>The character named <paramref name="name"/> (exactly one), or null.</summary>
        MailRecipientData? FindMailRecipient(string name);

        /// <summary>The newest <paramref name="limit"/> letters of the character's mailbox and the items they hold.</summary>
        PersistedMailboxData LoadMailbox(int characterId, int limit);

        int CountUnreadMail(int characterId);

        /// <summary>Deletes up to <paramref name="limit"/> letters sent before <paramref name="sentBeforeUtc"/> that hold nothing.</summary>
        int DeleteExpiredMail(DateTime sentBeforeUtc, int limit);

        /// <summary>
        /// Empties letters whose item no longer exists for anyone: retired from storage, or a mission key
        /// (<paramref name="missionKeyLowId"/>) that opens no mission any more. Nobody could take, return or delete them.
        /// Nothing is charged for them and their credits stay. Returns how many.
        /// </summary>
        int ReleaseDeadMailItems(int missionKeyLowId);
    }
}
