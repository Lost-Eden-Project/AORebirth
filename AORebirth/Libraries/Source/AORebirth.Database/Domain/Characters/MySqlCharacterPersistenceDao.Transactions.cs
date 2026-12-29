namespace AORebirth.Database.Domain.Characters
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Linq;
#if AOREBIRTH_ZONE_NEW
    using LostEden.Protocol.GameData;
#else
    using SmokeLounge.AOtomation.Messaging.GameData;
#endif
    using AORebirth.Interfaces.Persistence.Characters;

    public sealed partial class MySqlCharacterPersistenceDao
    {
        public void SaveInventoryAndUploadedNanos(int characterId, IList<PersistedItemData> inserts,
            IList<ItemLocationData> locations, IList<int> uploadedNanoIds,
            IList<PersistedActiveNanoData>? activeNanos = null,
            IList<PersistedSkillLockData>? skillLocks = null)
        {
            if (inserts == null || locations == null || uploadedNanoIds == null) throw new ArgumentNullException("batch");
            if (inserts.Count == 0 && locations.Count == 0 && uploadedNanoIds.Count == 0 && activeNanos == null && skillLocks == null) return;
            if (skillLocks != null
                && (skillLocks.Any(l => l.StatId < 0 || l.ExpiresAtUtcTicks <= 0)
                    || skillLocks.Select(l => l.StatId).Distinct().Count() != skillLocks.Count))
                throw new ArgumentException("Invalid or duplicate skill lock.", nameof(skillLocks));
            if (activeNanos != null
                && (activeNanos.Any(n => n.NanoId <= 0 || n.NanoInstance <= 0 || n.DurationCentiseconds < 0 || n.ExpiresAtUtcTicks < 0)
                    // NanoInstance is the identity, not the strain: a buff and the nano it launches share a line on the
                    // caster (Refresh Outfit 223241 and its heal 216580, both line 588), and so does strain 0.
                    || activeNanos.Select(n => n.NanoInstance).Distinct().Count() != activeNanos.Count))
                throw new ArgumentException("Invalid or duplicate active nano identity.", nameof(activeNanos));
            Transaction((c, t) =>
            {
                WriteItems(c, t, inserts, locations);
                WriteUploadedNanos(c, t, characterId, uploadedNanoIds);
                if (activeNanos != null)
                {
                    Execute(c, t, "DELETE FROM charactersactivenanos WHERE CharacterId=@Id", "@Id", characterId);
                    foreach (var nano in activeNanos)
                        Execute(c, t, "INSERT INTO charactersactivenanos (CharacterId,NanoId,Strain,NanoInstance,DurationCentiseconds,ExpiresAtUtcTicks) "
                            + "VALUES (@Id,@Nano,@Strain,@Instance,@Duration,@Expiry)", "@Id", characterId,
                            "@Nano", nano.NanoId, "@Strain", nano.Strain, "@Instance", nano.NanoInstance,
                            "@Duration", nano.DurationCentiseconds, "@Expiry", nano.ExpiresAtUtcTicks);
                }
                if (skillLocks != null)
                {
                    Execute(c, t, "DELETE FROM characterskilllocks WHERE CharacterId=@Id", "@Id", characterId);
                    foreach (var skillLock in skillLocks)
                        Execute(c, t, "INSERT INTO characterskilllocks (CharacterId,StatId,ExpiresAtUtcTicks) VALUES (@Id,@Stat,@Expiry)",
                            "@Id", characterId, "@Stat", skillLock.StatId, "@Expiry", skillLock.ExpiresAtUtcTicks);
                }
                return 0;
            });
        }

        public IList<PersistedSkillLockData> LoadSkillLocks(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT StatId,ExpiresAtUtcTicks FROM characterskilllocks WHERE CharacterId=@Id ORDER BY StatId",
                r => new PersistedSkillLockData { StatId = r.GetInt32(0), ExpiresAtUtcTicks = r.GetInt64(1) }, "@Id", characterId);
        }

        public void CommitInventoryMutation(CharacterInventoryMutationData mutation)
        {
            if (mutation == null) throw new ArgumentNullException(nameof(mutation));
            if (mutation.CharacterId <= 0) throw new ArgumentOutOfRangeException(nameof(mutation));
            Transaction((c, t) =>
            {
                AssertExpectedSources(c, t, mutation);
                WriteItems(c, t, mutation.Inserts, mutation.Locations);
                AssertContainersEmpty(c, t, mutation.EmptyContainersBeforeRetire);
                WriteStacks(c, t, mutation.Stacks);
                WriteQualities(c, t, mutation.Qualities);
                WriteUploadedNanos(c, t, mutation.CharacterId, mutation.UploadedNanoIds);
                WriteStats(c, t, mutation.CharacterId, mutation.FinalStats);
                if (mutation.PlayerShop != null)
                    WritePlayerShop(c, t, mutation.CharacterId, mutation.PlayerShop);
                if (mutation.Mail != null)
                    WriteMail(c, t, mutation.CharacterId, mutation.Mail);
                if (mutation.NpcFlag != null)
                    WriteNpcFlag(c, t, mutation.NpcFlag);
                return 0;
            }, IsolationLevel.RepeatableRead); // Preserve the child-range gap lock even on READ COMMITTED servers.
        }

        /// <summary>
        /// The flag's end only ever moves later: hand-ins of several players are stored from their own lanes, in any order.
        /// Last in the transaction, so the one row they share is locked as briefly as possible.
        /// </summary>
        private static void WriteNpcFlag(IDbConnection c, IDbTransaction t, NpcFlagData flag)
        {
            if (flag.PlayfieldId <= 0 || string.IsNullOrEmpty(flag.NpcHash) || string.IsNullOrEmpty(flag.Name) || flag.ExpiresAtUtcTicks <= 0)
                throw new ArgumentException("An NPC flag needs its playfield, NPC, name and end.", nameof(flag));
            Execute(c, t, "INSERT INTO npc_script_state (PlayfieldId,NpcHash,Name,ExpiresAtUtcTicks) VALUES (@Playfield,@Hash,@Name,@Expires) "
                + "ON DUPLICATE KEY UPDATE ExpiresAtUtcTicks=GREATEST(ExpiresAtUtcTicks,@Expires)",
                "@Playfield", flag.PlayfieldId, "@Hash", flag.NpcHash, "@Name", flag.Name, "@Expires", flag.ExpiresAtUtcTicks);
        }

        /// <summary>
        /// A player shop change, after the same transaction's item rows are written. Every check that fails throws
        /// <see cref="InvalidOperationException"/>, so nothing of the transaction is stored and the acting character is
        /// reloaded from storage: the server's memory and the shop's rows disagree.
        /// </summary>
        /// <remarks>
        /// A shop belongs to a login account (player_shops.AccountId, one shop per account): any character of the account
        /// changes it, and a write names the account it expects (<see cref="PlayerShopMutationData.Account"/>) so a
        /// character on another account, or a shop row the account no longer holds, is refused. A shop from before
        /// accounts (AccountId NULL) is run only by the character that rented it, and only emptied and given up.
        /// </remarks>
        private static void WritePlayerShop(IDbConnection c, IDbTransaction t, int characterId, PlayerShopMutationData shop)
        {
            if (shop.ShopId <= 0)
                throw new ArgumentOutOfRangeException(nameof(shop), "A player shop change needs its shop.");
            if (shop.Kind == PlayerShopMutationKind.Sale)
            {
                WriteSale(c, t, characterId, shop);
                return;
            }
            int? account = null;
            if (string.IsNullOrEmpty(shop.Account))
            {
                if (shop.OwnerId != characterId)
                    throw new ArgumentException("Only the character that rented a character-only shop changes it.", nameof(shop));
            }
            else
            {
                (int id, string username) = AccountOf(c, t, characterId);
                if (!string.Equals(username, shop.Account, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The acting character is not on the shop's account.");
                account = id;
            }
            const int ShopItems = (int)IdentityType.PlayerShopInventory;
            switch (shop.Kind)
            {
                case PlayerShopMutationKind.Rent:
                    if (string.IsNullOrEmpty(shop.Name) || shop.PlayfieldId <= 0 || shop.TerminalInstance == 0 || shop.PaidUntil <= 0)
                        throw new ArgumentException("A rented shop needs its terminal, a name and its rent paid.", nameof(shop));
                    if (shop.OwnerId != characterId)
                        throw new ArgumentException("A shop is rented by the acting character.", nameof(shop));
                    // UX_player_shops_account refuses a second shop for the account, whichever zone instance rents it.
                    Execute(c, t, "INSERT INTO player_shops (ShopId,PlayfieldId,TerminalInstance,OwnerId,AccountId,Name,Balance,RentedAtUtc,PaidUntil) "
                        + "VALUES (@Shop,@Playfield,@Terminal,@Owner,@Account,@Name,0,UTC_TIMESTAMP(6),@Paid)",
                        "@Shop", shop.ShopId, "@Playfield", shop.PlayfieldId, "@Terminal", shop.TerminalInstance,
                        "@Owner", shop.OwnerId, "@Account", RequireAccount(account), "@Name", shop.Name, "@Paid", shop.PaidUntil);
                    return;
                case PlayerShopMutationKind.Reopen:
                    if (shop.PlayfieldId <= 0 || shop.TerminalInstance == 0 || shop.PaidUntil <= 0)
                        throw new ArgumentException("A reopened shop needs its terminal and its rent paid.", nameof(shop));
                    RequireAccount(account);
                    LockOwnedShop(c, t, shop, account);
                    if (Execute(c, t, "UPDATE player_shops SET PlayfieldId=@Playfield,TerminalInstance=@Terminal,PaidUntil=@Paid,LapsedAtUtc=NULL "
                            + "WHERE ShopId=@Shop AND PlayfieldId IS NULL",
                            "@Playfield", shop.PlayfieldId, "@Terminal", shop.TerminalInstance, "@Paid", shop.PaidUntil, "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The shop was not lapsed.");
                    return;
                case PlayerShopMutationKind.PayRent:
                    if (shop.PeriodSeconds <= 0)
                        throw new ArgumentOutOfRangeException(nameof(shop));
                    RequireAccount(account);
                    LockOwnedShop(c, t, shop, account);
                    if (Execute(c, t, "UPDATE player_shops SET PaidUntil=PaidUntil+@Seconds WHERE ShopId=@Shop AND PlayfieldId IS NOT NULL",
                            "@Seconds", (long)shop.PeriodSeconds, "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The shop has lapsed.");
                    return;
                case PlayerShopMutationKind.Rename:
                    if (string.IsNullOrEmpty(shop.Name))
                        throw new ArgumentException("A shop needs a name.", nameof(shop));
                    RequireAccount(account);
                    LockOwnedShop(c, t, shop, account);
                    Execute(c, t, "UPDATE player_shops SET Name=@Name WHERE ShopId=@Shop", "@Name", shop.Name, "@Shop", shop.ShopId);
                    return;
                case PlayerShopMutationKind.Abandon:
                    if (LockOwnedShop(c, t, shop, account) != 0)
                        throw new InvalidOperationException("The shop still holds credits.");
                    // The price of an item retired while it was for sale (a mission key, ContainerType 0) holds nothing.
                    Execute(c, t, "DELETE p FROM player_shop_items p INNER JOIN item_instances i ON i.InstanceId=p.ItemInstanceId "
                        + "WHERE p.ShopId=@Shop AND i.ContainerType=0", "@Shop", shop.ShopId);
                    if (Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE ContainerType=@Type AND ContainerInstance=@Shop",
                            "@Type", ShopItems, "@Shop", shop.ShopId) != 0
                        || Count(c, t, "SELECT COUNT(*) FROM player_shop_items WHERE ShopId=@Shop", "@Shop", shop.ShopId) != 0)
                        throw new InvalidOperationException("The shop still has items for sale.");
                    if (Execute(c, t, "DELETE FROM player_shops WHERE ShopId=@Shop AND Balance=0", "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The shop changed before it could be abandoned.");
                    Execute(c, t, "DELETE FROM player_shop_sales WHERE ShopId=@Shop", "@Shop", shop.ShopId);
                    return;
                case PlayerShopMutationKind.Stock:
                    if (shop.ItemInstanceId <= 0 || shop.Price <= 0 || shop.MaxItems <= 0)
                        throw new ArgumentOutOfRangeException(nameof(shop));
                    RequireAccount(account);
                    LockOwnedShop(c, t, shop, account, open: true);
                    if (Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE InstanceId=@Item AND ContainerType=@Type AND ContainerInstance=@Shop",
                            "@Item", shop.ItemInstanceId, "@Type", ShopItems, "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The stocked item is not in the shop.");
                    Execute(c, t, "INSERT INTO player_shop_items (ItemInstanceId,ShopId,Price) VALUES (@Item,@Shop,@Price)",
                        "@Item", shop.ItemInstanceId, "@Shop", shop.ShopId, "@Price", shop.Price);
                    if (Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE ContainerType=@Type AND ContainerInstance=@Shop",
                            "@Type", ShopItems, "@Shop", shop.ShopId) > shop.MaxItems)
                        throw new InvalidOperationException("The shop is full.");
                    return;
                case PlayerShopMutationKind.Price:
                    if (shop.ItemInstanceId <= 0 || shop.Price <= 0 || shop.Price == shop.ExpectedPrice)
                        throw new ArgumentOutOfRangeException(nameof(shop));
                    RequireAccount(account);
                    LockOwnedShop(c, t, shop, account, open: true);
                    if (Execute(c, t, "UPDATE player_shop_items SET Price=@Price WHERE ItemInstanceId=@Item AND ShopId=@Shop AND Price=@Expected",
                            "@Price", shop.Price, "@Item", shop.ItemInstanceId, "@Shop", shop.ShopId, "@Expected", shop.ExpectedPrice) != 1)
                        throw new InvalidOperationException("The item's price changed before it could be set.");
                    return;
                case PlayerShopMutationKind.Unstock:
                    if (shop.ItemInstanceId <= 0)
                        throw new ArgumentOutOfRangeException(nameof(shop));
                    LockOwnedShop(c, t, shop, account);
                    if (Execute(c, t, "DELETE FROM player_shop_items WHERE ItemInstanceId=@Item AND ShopId=@Shop",
                            "@Item", shop.ItemInstanceId, "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The item was not for sale in the shop.");
                    return;
                case PlayerShopMutationKind.Withdraw:
                    if (shop.Amount <= 0)
                        throw new ArgumentOutOfRangeException(nameof(shop));
                    if (LockOwnedShop(c, t, shop, account) < shop.Amount)
                        throw new InvalidOperationException("The shop does not hold that many credits.");
                    if (Execute(c, t, "UPDATE player_shops SET Balance=Balance-@Amount WHERE ShopId=@Shop AND Balance>=@Amount",
                            "@Amount", shop.Amount, "@Shop", shop.ShopId) != 1)
                        throw new InvalidOperationException("The shop's balance changed before the withdrawal.");
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shop), "Unknown player shop change.");
            }
        }

        /// <summary>The login account (login.Id and its username) of a character, through characters.Username.</summary>
        private static (int Id, string Username) AccountOf(IDbConnection c, IDbTransaction t, int characterId)
        {
            using (IDbCommand command = Command(c, t, "SELECT l.Id,l.Username FROM characters ch JOIN login l ON l.Username=ch.Username WHERE ch.Id=@Char",
                "@Char", characterId))
            using (IDataReader reader = command.ExecuteReader())
            {
                if (!reader.Read())
                    throw new InvalidOperationException("The character's account is unknown.");
                return (reader.GetInt32(0), reader.GetString(1));
            }
        }

        /// <summary>A change only an account's shop takes: a character-only shop from before accounts is only emptied and given up.</summary>
        private static int RequireAccount(int? account)
            => account ?? throw new InvalidOperationException("A shop from before accounts cannot be rented, reopened, renamed, stocked or paid for; take its items and credits back.");

        /// <summary>
        /// A purchase: the shop is still rented by the owner the buyer saw, by another account than the buyer's, the
        /// item still asks the price the buyer paid, and the balance can take it. The item row's move to the buyer is
        /// in the same transaction.
        /// </summary>
        private static void WriteSale(IDbConnection c, IDbTransaction t, int buyerId, PlayerShopMutationData shop)
        {
            if (shop.ItemInstanceId <= 0 || shop.ExpectedPrice <= 0 || shop.MaxBalance <= 0)
                throw new ArgumentOutOfRangeException(nameof(shop));
            long balance;
            int owner;
            int? account;
            using (IDbCommand command = Command(c, t, "SELECT OwnerId,Balance,AccountId FROM player_shops WHERE ShopId=@Shop AND PlayfieldId IS NOT NULL FOR UPDATE",
                "@Shop", shop.ShopId))
            using (IDataReader reader = command.ExecuteReader())
            {
                if (!reader.Read())
                    throw new InvalidOperationException("The shop is no longer rented.");
                owner = reader.GetInt32(0);
                balance = reader.GetInt64(1);
                account = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            }
            if (owner == buyerId || owner != shop.OwnerId)
                throw new InvalidOperationException("The shop's owner changed before the sale.");
            if (account.HasValue && AccountOf(c, t, buyerId).Id == account.Value)
                throw new InvalidOperationException("The buyer is on the shop's account.");
            if (balance + shop.ExpectedPrice > shop.MaxBalance)
                throw new InvalidOperationException("The shop cannot hold the sale's credits.");
            if (Execute(c, t, "DELETE FROM player_shop_items WHERE ItemInstanceId=@Item AND ShopId=@Shop AND Price=@Price",
                    "@Item", shop.ItemInstanceId, "@Shop", shop.ShopId, "@Price", shop.ExpectedPrice) != 1)
                throw new InvalidOperationException("The item was not for sale at that price.");
            if (Execute(c, t, "UPDATE player_shops SET Balance=Balance+@Price WHERE ShopId=@Shop",
                    "@Price", (long)shop.ExpectedPrice, "@Shop", shop.ShopId) != 1)
                throw new InvalidOperationException("The shop's balance could not take the sale.");
            if (shop.Sale != null)
                WriteSaleRow(c, t, buyerId, shop);
        }

        /// <summary>
        /// The sale's player_shop_sales row (unnotified), then the shop's rows beyond its newest
        /// <see cref="PlayerShopMutationData.SalesKept"/> go. The shop row is already locked FOR UPDATE, so sales of one
        /// shop never prune each other's rows out of order.
        /// </summary>
        private static void WriteSaleRow(IDbConnection c, IDbTransaction t, int buyerId, PlayerShopMutationData shop)
        {
            PlayerShopSaleData sale = shop.Sale;
            if (sale.ShopId != shop.ShopId || sale.OwnerId != shop.OwnerId || sale.BuyerId != buyerId || sale.Price != shop.ExpectedPrice
                || sale.StackCount <= 0 || sale.SoldAt <= 0 || shop.SalesKept <= 0)
                throw new ArgumentException("The sale's record does not match the sale.", nameof(shop));
            string buyer = sale.BuyerName ?? string.Empty;
            if (buyer.Length > 32)
                buyer = buyer.Substring(0, 32);
            Execute(c, t, "INSERT INTO player_shop_sales (ShopId,OwnerId,BuyerId,BuyerName,LowId,HighId,Quality,StackCount,Price,SoldAt,Notified) "
                + "VALUES (@Shop,@Owner,@Buyer,@Name,@Low,@High,@Ql,@Count,@Price,@At,0)",
                "@Shop", sale.ShopId, "@Owner", sale.OwnerId, "@Buyer", buyerId, "@Name", buyer, "@Low", sale.LowId, "@High", sale.HighId,
                "@Ql", sale.Quality, "@Count", sale.StackCount, "@Price", sale.Price, "@At", sale.SoldAt);
            // The derived table is materialized first, so MySQL lets the delete read the rows it prunes.
            Execute(c, t, "DELETE FROM player_shop_sales WHERE ShopId=@Shop AND SaleId<(SELECT Oldest FROM (SELECT SaleId AS Oldest "
                + "FROM player_shop_sales WHERE ShopId=@Shop ORDER BY SaleId DESC LIMIT 1 OFFSET @Skip) kept)",
                "@Shop", sale.ShopId, "@Skip", shop.SalesKept - 1);
        }

        /// <summary>
        /// Locks the shop row for whoever runs it (the account, or for a character-only shop its renting character) and
        /// returns its balance; throws when they no longer have it, or when <paramref name="open"/> and it lapsed (holds
        /// no booth). The row stays locked for the rest of the transaction, so the change that follows needs only its id.
        /// </summary>
        private static long LockOwnedShop(IDbConnection c, IDbTransaction t, PlayerShopMutationData shop, int? account, bool open = false)
        {
            string owned = account.HasValue ? "AccountId=@Key" : "AccountId IS NULL AND OwnerId=@Key";
            object key = account.HasValue ? account.Value : shop.OwnerId;
            using (IDbCommand command = Command(c, t, "SELECT Balance FROM player_shops WHERE ShopId=@Shop AND " + owned
                + (open ? " AND PlayfieldId IS NOT NULL" : string.Empty) + " FOR UPDATE",
                "@Shop", shop.ShopId, "@Key", key))
            {
                object balance = command.ExecuteScalar();
                if (balance == null || balance is DBNull)
                    throw new InvalidOperationException("The shop is not rented by its owner any more.");
                return Convert.ToInt64(balance, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        private static long Count(IDbConnection c, IDbTransaction t, string sql, params object[] parameters)
        {
            using (IDbCommand command = Command(c, t, sql, parameters))
                return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public IList<PersistedPlayerShopData> LoadPlayerShops()
        {
            return Query("SELECT s.ShopId,COALESCE(s.PlayfieldId,0),COALESCE(s.TerminalInstance,0),s.OwnerId,COALESCE(c.Name,''),s.Name,s.Balance,s.PaidUntil,"
                + "COALESCE(l.Username,'') FROM player_shops s LEFT JOIN characters c ON c.Id=s.OwnerId LEFT JOIN login l ON l.Id=s.AccountId",
                r => new PersistedPlayerShopData
                {
                    ShopId = r.GetInt32(0), PlayfieldId = r.GetInt32(1), TerminalInstance = r.GetInt32(2), OwnerId = r.GetInt32(3),
                    OwnerName = r.GetString(4), Name = r.GetString(5), Balance = r.GetInt64(6), PaidUntil = r.GetInt64(7), Account = r.GetString(8)
                });
        }

        /// <summary>
        /// The server's rent change of a shop, in its own transaction: the lapse that frees the booth. Refused (throws)
        /// unless the row is exactly what the server's memory says.
        /// </summary>
        public void WritePlayerShopRent(PlayerShopRentMutationData rent)
        {
            if (rent == null) throw new ArgumentNullException(nameof(rent));
            if (rent.ShopId <= 0 || rent.PlayfieldId <= 0 || rent.TerminalInstance == 0)
                throw new ArgumentOutOfRangeException(nameof(rent));
            Transaction((c, t) =>
            {
                switch (rent.Kind)
                {
                    case PlayerShopRentMutationKind.Lapse:
                        if (Execute(c, t, "UPDATE player_shops SET PlayfieldId=NULL,TerminalInstance=NULL,LapsedAtUtc=UTC_TIMESTAMP(6) "
                                + "WHERE ShopId=@Shop AND PlayfieldId=@Playfield AND TerminalInstance=@Terminal AND PaidUntil=@Paid",
                                "@Shop", rent.ShopId, "@Playfield", rent.PlayfieldId, "@Terminal", rent.TerminalInstance,
                                "@Paid", rent.PaidUntil) != 1)
                            throw new InvalidOperationException("The shop changed before it lapsed.");
                        return 0;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(rent), "Unknown player shop rent change.");
                }
            });
        }

        public IList<PersistedPlayerShopPriceData> LoadPlayerShopPrices()
        {
            // Not the price of an item retired while it was for sale: a price without its item locks the shop, for good.
            return Query("SELECT p.ItemInstanceId,p.ShopId,p.Price FROM player_shop_items p "
                + "LEFT JOIN item_instances i ON i.InstanceId=p.ItemInstanceId WHERE i.InstanceId IS NULL OR i.ContainerType<>0",
                r => new PersistedPlayerShopPriceData { ItemInstanceId = r.GetInt32(0), ShopId = r.GetInt32(1), Price = r.GetInt32(2) });
        }

        public IList<PersistedItemData> LoadPlayerShopItems()
        {
            return Query("SELECT " + ItemColumns + " FROM item_instances WHERE ContainerType=@Type",
                ReadItem, "@Type", (int)IdentityType.PlayerShopInventory);
        }

        public void CommitItemCredits(ItemCreditMutationData mutation)
        {
            if (mutation == null) throw new ArgumentNullException(nameof(mutation));
            if (mutation.Characters.Count < 1 || mutation.Characters.Count > 2
                || mutation.Characters.Any(c => c.CharacterId <= 0 || c.Cash < 0
                    || c.Currencies.Any(s => s.StatId == (int)CharacterStat.Cash || s.StatValue < 0)
                    || c.FinalStats.Any(s => s.StatId == (int)CharacterStat.Cash))
                || mutation.Characters.Select(c => c.CharacterId).Distinct().Count() != mutation.Characters.Count)
                throw new ArgumentException("One or two distinct positive character ids and nonnegative cash are required.", nameof(mutation));
            Transaction((c, t) =>
            {
                foreach (var character in mutation.Characters.OrderBy(x => x.CharacterId)) LockCharacter(c, t, character.CharacterId);
                WriteItems(c, t, mutation.Inserts, mutation.Locations);
                foreach (var character in mutation.Characters.OrderBy(x => x.CharacterId))
                {
                    WriteUploadedNanos(c, t, character.CharacterId, character.UploadedNanoIds);
                    WriteStats(c, t, character.CharacterId,
                        new[] { new CharacterStatData { StatId = (int)CharacterStat.Cash, StatValue = character.Cash } }
                            .Concat(character.Currencies).Concat(character.FinalStats).ToArray());
                }
                return 0;
            });
        }

        public IList<PersistedActiveNanoData> LoadActiveNanos(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT NanoId,Strain,NanoInstance,DurationCentiseconds,ExpiresAtUtcTicks FROM charactersactivenanos "
                + "WHERE CharacterId=@Id ORDER BY Strain,NanoInstance", r => new PersistedActiveNanoData
                { NanoId = r.GetInt32(0), Strain = r.GetInt32(1), NanoInstance = r.GetInt32(2),
                    DurationCentiseconds = r.GetInt32(3), ExpiresAtUtcTicks = r.GetInt64(4) }, "@Id", characterId);
        }

        public void CommitActiveNanos(IList<CharacterActiveNanoData> characters)
        {
            if (characters == null) throw new ArgumentNullException(nameof(characters));
            if (characters.Count == 0 || characters.Any(c => c.CharacterId <= 0)
                || characters.Select(c => c.CharacterId).Distinct().Count() != characters.Count)
                throw new ArgumentException("Distinct positive nano owners are required.", nameof(characters));
            foreach (var character in characters)
                if (character.ActiveNanos.Any(n => n.NanoId <= 0 || n.NanoInstance <= 0 || n.DurationCentiseconds < 0 || n.ExpiresAtUtcTicks < 0)
                    || character.ActiveNanos.Select(n => n.NanoInstance).Distinct().Count() != character.ActiveNanos.Count)
                    throw new ArgumentException("Invalid or duplicate active nano identity.", nameof(characters));
            Transaction((c, t) =>
            {
                foreach (var character in characters.OrderBy(x => x.CharacterId)) LockCharacter(c, t, character.CharacterId);
                foreach (var character in characters.OrderBy(x => x.CharacterId))
                {
                    Execute(c, t, "DELETE FROM charactersactivenanos WHERE CharacterId=@Id", "@Id", character.CharacterId);
                    foreach (var nano in character.ActiveNanos)
                        Execute(c, t, "INSERT INTO charactersactivenanos (CharacterId,NanoId,Strain,NanoInstance,DurationCentiseconds,ExpiresAtUtcTicks) "
                            + "VALUES (@Id,@Nano,@Strain,@Instance,@Duration,@Expiry)", "@Id", character.CharacterId,
                            "@Nano", nano.NanoId, "@Strain", nano.Strain, "@Instance", nano.NanoInstance,
                            "@Duration", nano.DurationCentiseconds, "@Expiry", nano.ExpiresAtUtcTicks);
                    WriteStats(c, t, character.CharacterId, character.BaseStats);
                }
                return 0;
            });
        }
    }

    /// <summary>
    /// Mail: letters (the mail table) and the items they hold (item_instances, ContainerType 0xC773, ContainerInstance
    /// the mail id, placement 0). Only the transaction of the character whose mailbox holds a letter changes it
    /// (<see cref="WriteMail"/>), and a send only inserts. The reads here and the expiry sweep run on their own; the sweep
    /// deletes only letters that hold nothing, which no character's change depends on.
    /// </summary>
    public sealed partial class MySqlCharacterPersistenceDao : IPlayerShopSalesPersistenceDao
    {
        private const string SaleColumns = "ShopId,OwnerId,BuyerId,BuyerName,LowId,HighId,Quality,StackCount,Price,SoldAt";

        public IList<PlayerShopSaleData> LoadPlayerShopSales(int shopId)
        {
            if (shopId < 0) throw new ArgumentOutOfRangeException(nameof(shopId));
            return shopId == 0
                ? Query("SELECT " + SaleColumns + " FROM player_shop_sales ORDER BY SaleId", ReadSale)
                : Query("SELECT " + SaleColumns + " FROM player_shop_sales WHERE ShopId=@Shop ORDER BY SaleId", ReadSale, "@Shop", shopId);
        }

        public IList<PlayerShopSaleData> ClaimUnnotifiedPlayerShopSales(int shopId, int limit)
        {
            if (shopId <= 0 || limit <= 0) throw new ArgumentOutOfRangeException(nameof(shopId));
            return Transaction<IList<PlayerShopSaleData>>((c, t) =>
            {
                var sales = new List<PlayerShopSaleData>();
                long last = 0;
                // Locked: a claim on another zone instance waits here, then finds them marked.
                using (IDbCommand command = Command(c, t, "SELECT SaleId," + SaleColumns + " FROM player_shop_sales "
                    + "WHERE ShopId=@Shop AND Notified=0 ORDER BY SaleId LIMIT @Limit FOR UPDATE", "@Shop", shopId, "@Limit", limit))
                using (IDataReader reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        last = reader.GetInt64(0);
                        sales.Add(ReadSale(reader, 1));
                    }
                }
                if (sales.Count > 0)
                    Execute(c, t, "UPDATE player_shop_sales SET Notified=1 WHERE ShopId=@Shop AND Notified=0 AND SaleId<=@Last",
                        "@Shop", shopId, "@Last", last);
                return sales;
            });
        }

        private static PlayerShopSaleData ReadSale(IDataRecord r) => ReadSale(r, 0);

        private static PlayerShopSaleData ReadSale(IDataRecord r, int first)
        {
            return new PlayerShopSaleData
            {
                ShopId = r.GetInt32(first), OwnerId = r.GetInt32(first + 1), BuyerId = r.GetInt32(first + 2), BuyerName = r.GetString(first + 3),
                LowId = r.GetInt32(first + 4), HighId = r.GetInt32(first + 5), Quality = r.GetInt32(first + 6),
                StackCount = r.GetInt32(first + 7), Price = r.GetInt32(first + 8), SoldAt = r.GetInt64(first + 9)
            };
        }
    }

    public sealed partial class MySqlCharacterPersistenceDao : IMailPersistenceDao
    {
        /// <summary>item_instances.ContainerType of an item a letter holds (the Mail Terminal identity type).</summary>
        public const int MailItemContainerType = 0xC773;

        private const string MailColumns = "m.MailId,m.SenderId,m.SenderName,m.Subject,m.Body,m.Credits,m.Cod,COALESCE(m.ItemInstanceId,0),"
            + "m.Returned,m.SentAtUtc,(m.ReadAtUtc IS NOT NULL),(s.Id IS NOT NULL)";

        public MailRecipientData? FindMailRecipient(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            IList<MailRecipientData> rows = Query("SELECT Id,Name FROM characters WHERE Name=@Name LIMIT 2",
                r => new MailRecipientData { CharacterId = r.GetInt32(0), Name = r.IsDBNull(1) ? string.Empty : r.GetString(1) },
                "@Name", name);
            if (rows.Count != 1 || rows[0].CharacterId <= 0) return null;
            MailRecipientData recipient = rows[0];
            recipient.Letters = (int)Query("SELECT COUNT(*) FROM mail WHERE RecipientId=@Id", r => r.GetInt64(0), "@Id", recipient.CharacterId)[0];
            return recipient;
        }

        public PersistedMailboxData LoadMailbox(int characterId, int limit)
        {
            if (characterId <= 0 || limit <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            var mailbox = new PersistedMailboxData
            {
                Letters = Query("SELECT " + MailColumns + " FROM mail m LEFT JOIN characters s ON s.Id=m.SenderId AND m.SenderId>0 "
                    + "WHERE m.RecipientId=@Id ORDER BY m.SentAtUtc DESC, m.MailId DESC LIMIT @Limit", ReadMail,
                    "@Id", characterId, "@Limit", limit)
            };
            var held = new List<int>();
            foreach (PersistedMailData letter in mailbox.Letters)
                if (letter.ItemInstanceId > 0) held.Add(letter.MailId);
            if (held.Count == 0) return mailbox;

            // One IN (...) query with a parameter per letter; ids never reach the SQL text.
            var sql = new System.Text.StringBuilder("SELECT " + ItemColumns + " FROM item_instances WHERE ContainerType=@Type AND ContainerInstance IN (");
            var parameters = new List<object> { "@Type", MailItemContainerType };
            for (int i = 0; i < held.Count; i++)
            {
                string parameter = "@Mail" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                sql.Append(i == 0 ? parameter : "," + parameter);
                parameters.Add(parameter);
                parameters.Add(held[i]);
            }
            sql.Append(')');
            mailbox.Items = Query(sql.ToString(), ReadItem, parameters.ToArray());
            return mailbox;
        }

        public int CountUnreadMail(int characterId)
        {
            if (characterId <= 0) return 0;
            return (int)Query("SELECT COUNT(*) FROM mail WHERE RecipientId=@Id AND ReadAtUtc IS NULL", r => r.GetInt64(0), "@Id", characterId)[0];
        }

        public int DeleteExpiredMail(DateTime sentBeforeUtc, int limit)
        {
            if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
            return Transaction((c, t) => Execute(c, t,
                "DELETE FROM mail WHERE SentAtUtc<@Before AND Credits=0 AND Cod=0 AND ItemInstanceId IS NULL ORDER BY SentAtUtc LIMIT "
                + limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "@Before", DateTime.SpecifyKind(sentBeforeUtc, DateTimeKind.Utc)));
        }

        public int ReleaseDeadMailItems(int missionKeyLowId)
        {
            const string Dead = "(i.ContainerType=0 OR (i.LowId=@Low AND NOT EXISTS "
                + "(SELECT 1 FROM questdungeonkeys k WHERE k.KeyInstanceId=i.InstanceId)))";
            int released = 0;
            // Read without locks, then judged again under them, item before letter as taking a letter locks them.
            foreach (int item in Query("SELECT i.InstanceId FROM mail m JOIN item_instances i ON i.InstanceId=m.ItemInstanceId WHERE " + Dead + " LIMIT 500",
                r => r.GetInt32(0), "@Low", missionKeyLowId))
            {
                released += Transaction((c, t) =>
                {
                    if (Execute(c, t, "UPDATE item_instances i SET i.ContainerType=0,i.ContainerInstance=0,i.ContainerPlacement=i.InstanceId "
                        + "WHERE i.InstanceId=@Item AND " + Dead, "@Item", item, "@Low", missionKeyLowId) == 0
                        && Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE InstanceId=@Item AND ContainerType=0", "@Item", item) == 0)
                        return 0;
                    return Execute(c, t, "UPDATE mail SET Cod=0,ItemInstanceId=NULL WHERE ItemInstanceId=@Item", "@Item", item);
                });
            }
            return released;
        }

        private static PersistedMailData ReadMail(IDataRecord r)
        {
            return new PersistedMailData
            {
                MailId = r.GetInt32(0), SenderId = r.GetInt32(1), SenderName = r.GetString(2), Subject = r.GetString(3),
                Body = r.GetString(4), Credits = r.GetInt64(5), Cod = r.GetInt64(6), ItemInstanceId = Convert.ToInt32(r.GetValue(7)),
                Returned = Convert.ToInt32(r.GetValue(8)) != 0, SentAtUtc = DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc),
                Read = Convert.ToInt32(r.GetValue(10)) != 0, SenderExists = Convert.ToInt32(r.GetValue(11)) != 0
            };
        }

        /// <summary>
        /// A mail change, after the same transaction's item rows and stats are written. Every check that fails throws, so
        /// nothing of the transaction is stored and the acting character is reloaded from storage.
        /// </summary>
        private static void WriteMail(IDbConnection c, IDbTransaction t, int characterId, MailMutationData mail)
        {
            if (mail.MailId <= 0)
                throw new ArgumentOutOfRangeException(nameof(mail), "A mail change needs its letter.");
            if (mail.Kind != MailMutationKind.Send && mail.RecipientId != characterId)
                throw new ArgumentException("Only the character whose mailbox holds a letter changes it.", nameof(mail));
            switch (mail.Kind)
            {
                case MailMutationKind.Send:
                    WriteMailSend(c, t, characterId, mail);
                    return;
                case MailMutationKind.MarkRead:
                    // Already read, or gone (emptied and swept): nothing to do.
                    Execute(c, t, "UPDATE mail SET ReadAtUtc=UTC_TIMESTAMP(6) WHERE MailId=@Mail AND RecipientId=@Me AND ReadAtUtc IS NULL",
                        "@Mail", mail.MailId, "@Me", characterId);
                    return;
                case MailMutationKind.Take:
                    WriteMailTake(c, t, characterId, mail);
                    return;
                case MailMutationKind.Delete:
                    if (MailItemCount(c, t, mail.MailId) != 0)
                        throw new InvalidOperationException("A letter that holds an item cannot be deleted.");
                    // Gone already is fine (the sweep took it); still there means it holds something, or is someone else's.
                    if (Execute(c, t, "DELETE FROM mail WHERE MailId=@Mail AND RecipientId=@Me AND Credits=0 AND Cod=0 AND ItemInstanceId IS NULL",
                            "@Mail", mail.MailId, "@Me", characterId) == 0
                        && Count(c, t, "SELECT COUNT(*) FROM mail WHERE MailId=@Mail", "@Mail", mail.MailId) != 0)
                        throw new InvalidOperationException("The letter still holds something, or is not the reader's.");
                    return;
                case MailMutationKind.Return:
                    WriteMailReturn(c, t, characterId, mail);
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mail), "Unknown mail change.");
            }
        }

        private static void WriteMailSend(IDbConnection c, IDbTransaction t, int characterId, MailMutationData mail)
        {
            if (mail.SenderId != characterId || mail.RecipientId <= 0 || mail.RecipientId == characterId)
                throw new ArgumentException("A letter is sent by the acting character to another character.", nameof(mail));
            if (mail.Credits < 0 || mail.Cod < 0 || mail.ItemInstanceId < 0
                || (mail.Cod > 0 && (mail.ItemInstanceId == 0 || mail.Credits > 0)))
                throw new ArgumentOutOfRangeException(nameof(mail), "Credits and a cash-on-delivery charge are not negative, "
                    + "a charge needs an item, and a letter carries credits or a charge, not both.");
            if (string.IsNullOrEmpty(mail.SenderName))
                throw new ArgumentException("A letter shows its sender's name.", nameof(mail));
            // Deleted since the sender's check: an ordinary refusal, not a disagreement between memory and storage, and
            // failing the transaction would undo everything else in it. The letter comes back to its sender with what it
            // holds, from the mail system (SenderId 0) and returned, so it can never go back or be charged for.
            mail.Undeliverable = Count(c, t, "SELECT COUNT(*) FROM characters WHERE Id=@Recipient", "@Recipient", mail.RecipientId) != 1;
            long held = MailItemCount(c, t, mail.MailId);
            if (mail.ItemInstanceId > 0
                ? held != 1 || Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE InstanceId=@Item AND ContainerType=@Type "
                    + "AND ContainerInstance=@Mail AND ContainerPlacement=0",
                    "@Item", mail.ItemInstanceId, "@Type", MailItemContainerType, "@Mail", mail.MailId) != 1
                : held != 0)
                throw new InvalidOperationException("The letter's item is not the one the same transaction put in it.");
            Execute(c, t, "INSERT INTO mail (MailId,RecipientId,SenderId,SenderName,Subject,Body,Credits,Cod,ItemInstanceId,Returned,SentAtUtc,ReadAtUtc) "
                + "VALUES (@Mail,@Recipient,@Sender,@Name,@Subject,@Body,@Credits,@Cod,@Item,@Returned,UTC_TIMESTAMP(6),NULL)",
                "@Mail", mail.MailId, "@Recipient", mail.Undeliverable ? characterId : mail.RecipientId,
                "@Sender", mail.Undeliverable ? 0 : characterId, "@Name", mail.SenderName,
                "@Subject", mail.Subject ?? string.Empty, "@Body", mail.Body ?? string.Empty, "@Credits", mail.Credits,
                "@Cod", mail.Undeliverable ? 0 : mail.Cod, "@Returned", mail.Undeliverable ? 1 : 0,
                "@Item", mail.ItemInstanceId > 0 ? (object)mail.ItemInstanceId : DBNull.Value);
        }

        private static void WriteMailTake(IDbConnection c, IDbTransaction t, int characterId, MailMutationData mail)
        {
            StoredLetter letter = LockLetter(c, t, mail.MailId, characterId);
            if (!letter.Found || letter.SenderId != mail.ExpectedSenderId || letter.Credits != mail.Credits || letter.Cod != mail.Cod
                || letter.ItemInstanceId != mail.ItemInstanceId)
                throw new InvalidOperationException("The letter changed before it could be emptied.");
            if (letter.Credits <= 0 && letter.ItemInstanceId <= 0)
                throw new InvalidOperationException("The letter holds nothing to take.");
            if (letter.Cod > 0 && (letter.ItemInstanceId <= 0 || letter.SenderId <= 0))
                throw new InvalidOperationException("A cash-on-delivery letter holds an item from a character.");
            // The same transaction's expected source locked the item in this letter and its location write moved it to
            // where the reader's memory has it now (the inventory slot it was taken to, or wherever the reader moved it
            // since, or nowhere when they destroyed it): all that is left to check is that the letter no longer holds it.
            if (MailItemCount(c, t, mail.MailId) != 0)
                throw new InvalidOperationException("The letter's item did not leave the letter.");
            if (Execute(c, t, "UPDATE mail SET Credits=0,Cod=0,ItemInstanceId=NULL,ReadAtUtc=COALESCE(ReadAtUtc,UTC_TIMESTAMP(6)) "
                    + "WHERE MailId=@Mail AND RecipientId=@Me", "@Mail", mail.MailId, "@Me", characterId) != 1)
                throw new InvalidOperationException("The letter could not be emptied.");
            if (letter.Cod <= 0)
                return;
            if (mail.PaymentMailId <= 0 || mail.PaymentMailId == mail.MailId || string.IsNullOrEmpty(mail.PaymentSenderName))
                throw new ArgumentOutOfRangeException(nameof(mail), "A cash-on-delivery take pays its sender with a letter of its own.");
            // The payment is the mail system's (SenderId 0) and returned already: it can never be sent back or charged again.
            Execute(c, t, "INSERT INTO mail (MailId,RecipientId,SenderId,SenderName,Subject,Body,Credits,Cod,ItemInstanceId,Returned,SentAtUtc,ReadAtUtc) "
                + "VALUES (@Mail,@Recipient,0,@Name,@Subject,@Body,@Credits,0,NULL,1,UTC_TIMESTAMP(6),NULL)",
                "@Mail", mail.PaymentMailId, "@Recipient", letter.SenderId, "@Name", mail.PaymentSenderName,
                "@Subject", mail.PaymentSubject ?? string.Empty, "@Body", mail.PaymentBody ?? string.Empty, "@Credits", letter.Cod);
        }

        private static void WriteMailReturn(IDbConnection c, IDbTransaction t, int characterId, MailMutationData mail)
        {
            StoredLetter letter = LockLetter(c, t, mail.MailId, characterId);
            if (!letter.Found || letter.SenderId != mail.ExpectedSenderId || letter.Credits != mail.Credits || letter.Cod != mail.Cod
                || letter.ItemInstanceId != mail.ItemInstanceId)
                throw new InvalidOperationException("The letter changed before it could be returned.");
            if (letter.Returned || letter.SenderId <= 0 || letter.SenderId == characterId)
                throw new InvalidOperationException("The letter cannot be returned: returned before, or not from another character.");
            if (string.IsNullOrEmpty(mail.SenderName))
                throw new ArgumentException("A returned letter shows its returner's name.", nameof(mail));
            // Deleted since the mailbox was read: the letter stays with its reader, whole, and the server reads it again.
            mail.Undeliverable = Count(c, t, "SELECT COUNT(*) FROM characters WHERE Id=@Sender", "@Sender", letter.SenderId) != 1;
            if (mail.Undeliverable)
                return;
            long held = MailItemCount(c, t, mail.MailId);
            if (letter.ItemInstanceId > 0
                ? held != 1 || Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE InstanceId=@Item AND ContainerType=@Type AND ContainerInstance=@Mail",
                    "@Item", letter.ItemInstanceId, "@Type", MailItemContainerType, "@Mail", mail.MailId) != 1
                : held != 0)
                throw new InvalidOperationException("The letter's item is not in it.");
            // The item row stays where it is (ContainerInstance is the letter): the letter itself changes hands.
            if (Execute(c, t, "UPDATE mail SET RecipientId=@Sender,SenderId=@Me,SenderName=@Name,Subject=@Subject,Cod=0,Returned=1,"
                    + "ReadAtUtc=NULL,SentAtUtc=UTC_TIMESTAMP(6) WHERE MailId=@Mail AND RecipientId=@Me AND Returned=0",
                    "@Sender", letter.SenderId, "@Me", characterId, "@Name", mail.SenderName, "@Subject", mail.Subject ?? string.Empty,
                    "@Mail", mail.MailId) != 1)
                throw new InvalidOperationException("The letter could not be returned.");
        }

        private static long MailItemCount(IDbConnection c, IDbTransaction t, int mailId)
            => Count(c, t, "SELECT COUNT(*) FROM item_instances WHERE ContainerType=@Type AND ContainerInstance=@Mail",
                "@Type", MailItemContainerType, "@Mail", mailId);

        private readonly struct StoredLetter
        {
            public StoredLetter(int senderId, long credits, long cod, int itemInstanceId, bool returned)
            {
                Found = true; SenderId = senderId; Credits = credits; Cod = cod; ItemInstanceId = itemInstanceId; Returned = returned;
            }

            public bool Found { get; }
            public int SenderId { get; }
            public long Credits { get; }
            public long Cod { get; }
            public int ItemInstanceId { get; }
            public bool Returned { get; }
        }

        /// <summary>Locks the reader's letter for the rest of the transaction; not found when it is not theirs (or gone).</summary>
        private static StoredLetter LockLetter(IDbConnection c, IDbTransaction t, int mailId, int readerId)
        {
            using (IDbCommand command = Command(c, t, "SELECT SenderId,Credits,Cod,COALESCE(ItemInstanceId,0),Returned FROM mail "
                + "WHERE MailId=@Mail AND RecipientId=@Me FOR UPDATE", "@Mail", mailId, "@Me", readerId))
            using (IDataReader reader = command.ExecuteReader())
            {
                if (!reader.Read())
                    return default;
                return new StoredLetter(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), Convert.ToInt32(reader.GetValue(3)),
                    Convert.ToInt32(reader.GetValue(4)) != 0);
            }
        }
    }
}
