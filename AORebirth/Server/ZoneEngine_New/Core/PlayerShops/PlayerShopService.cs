namespace ZoneEngine_New.Core.PlayerShops
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading.Tasks;

    using AORebirth.Modules.Events;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Modules;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Trade;
    using ZoneEngine_New.Core.World;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// Player shops: a character rents a "Shop for Rent" terminal (<see cref="PlayerShopTerminal"/>), names it, puts
    /// tradeable items from their inventory up for sale at their own prices, and takes the credits its sales bring in.
    /// Anyone else buys from it at those prices: no Computer Literacy or vendor modifier applies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A shop belongs to the renter's login account (<see cref="PlayerShop.Account"/>): an account has one shop, and every
    /// character of the account runs it (stocks, prices, withdraws, renames, pays rent, reopens, gives up) and is told of
    /// its sales; none of them buys from it. The booth's label keeps the renting character's name. A shop rented before
    /// shops were account-wide (<see cref="PlayerShop.IsCharacterOnly"/>) lapsed with its migration: only its renting
    /// character empties and gives it up, and their account may rent a shop of its own beside it.
    /// </para>
    /// <para>
    /// An item for sale keeps its instance id: its item_instances row moves to the shop (container 0x790, the shop id, the
    /// shop slot) and on to its buyer, and is never reminted. Every action changes memory on the shop's playfield tick and
    /// is stored afterwards in the acting character's lane (<see cref="InventoryActionService.TryCommit"/>): the item
    /// rows, the character's credits and the shop's rows in one transaction, which the database refuses unless the shop's
    /// rows are what memory says (a sale also locks the item's row exactly where the shop holds it).
    /// </para>
    /// <para>
    /// Writes of one item never cross lanes out of order: a listing whose last change is not stored yet is pending, and
    /// nothing may buy, reprice or take it back until it is (<see cref="PlayerShop"/>). The balance counts only stored
    /// sales and a withdrawal lowers it at once, so memory never offers credits storage does not hold. A write that can no
    /// longer be known to have stored (its character quarantined) locks the shop until the next start, which reads it from
    /// storage: nothing at a locked shop can be bought, taken or withdrawn.
    /// </para>
    /// <para>
    /// Shops stand in copies of the player market (<see cref="PlayerMarkets"/>) and pay rent every period. Renting pays the
    /// first period from the character's credits; the owner pays every later one, ahead of time, at the booth. Rent is
    /// never taken from the shop's balance: when the time paid for runs out the shop lapses, on its copy's tick and
    /// through the rent writer (one write at a time, with no character's lane). Once that is stored its booth is free,
    /// while its items and balance stay stored under its id, and its owner reclaims them or reopens the shop at any free
    /// booth. A lapse is decided only while nothing else of the shop is pending, and storage refuses it unless the shop's
    /// row is what memory says; a refused one locks the shop until it is read back.
    /// </para>
    /// <para>
    /// Market Terminals (<see cref="PlayerMarketTerminal"/>) search what every open shop has for sale, from snapshots each
    /// shop publishes on its own tick, and send a player to the copy that holds a shop.
    /// </para>
    /// <para>
    /// Every sale leaves a row (player_shop_sales) in the buyer's own sale transaction, so only a stored sale is ever
    /// shown or announced. The shop keeps its newest <see cref="GameplayPlayerShops.SalesHistory"/> sales in memory for its
    /// owner's history at the booth, served from memory a page at a time. Its owner is told of each sale once: the zone
    /// instance they are on claims their unannounced rows (read and marked in one transaction) off the tick and prints
    /// them on their tick, when a sale stores (another instance is asked through World, <see cref="SoldCommand"/>) and
    /// when they log in, for what sold while they were away.
    /// </para>
    /// </remarks>
    public sealed class PlayerShopService
    {
        /// <summary>Writes a shop may have outstanding at once; more are refused as busy (a flood of price changes).</summary>
        const int MaxPendingWrites = 16;

        /// <summary>Least time between two renames of a shop: each one is stored and told to everyone on its playfield.</summary>
        internal const int RenameIntervalSeconds = 10;

        /// <summary>How far from the terminal a viewer keeps receiving its updates.</summary>
        const float ViewRange = 15f;

        /// <summary>Longest market search text.</summary>
        internal const int MaxSearchText = 40;

        /// <summary>Least time between one player's market searches.</summary>
        const long SearchIntervalMs = 500;

        /// <summary>World command: a sale of the shop owned by the character whose id is the argument stored.</summary>
        public const string SoldCommand = "playershop.sold";

        /// <summary>Sales one history page holds.</summary>
        internal const int HistoryPageSize = 25;

        /// <summary>Least time between one player's history pages.</summary>
        const long HistoryIntervalMs = 250;

        /// <summary>Sales a notice names one by one; the rest are summed up.</summary>
        internal const int NoticeLines = 5;

        readonly InventoryActionService _inventory;
        readonly TradeService _trades;
        readonly IPlayerShopRepository _repository;
        readonly IItemBuilder _items;
        readonly IItemInstanceIdAllocator _ids;
        readonly GameplayPlayerShops _rules;
        readonly IGameData _gameData;
        readonly IItemTemplateCatalog _templates;
        readonly IZoneLogger _logger;

        /// <summary>Playfield instance → terminal instance → its shop.</summary>
        readonly ConcurrentDictionary<int, ConcurrentDictionary<int, PlayerShop>> _byPlayfield = new();

        /// <summary>
        /// Login account (its username, case ignored) → its one shop, open or lapsed. Claimed before a rent is applied, so
        /// two characters of one account renting at once cannot both pass here; storage's unique key stops two instances.
        /// </summary>
        readonly ConcurrentDictionary<string, PlayerShop> _byAccount = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Renting character → its shop from before accounts (<see cref="PlayerShop.IsCharacterOnly"/>): lapsed, and only
        /// that character empties and gives it up. Its account may rent a shop of its own beside it.
        /// </summary>
        readonly ConcurrentDictionary<int, PlayerShop> _characterOnly = new();

        /// <summary>Shop id → shop, open or lapsed.</summary>
        readonly ConcurrentDictionary<int, PlayerShop> _byId = new();

        /// <summary>
        /// Playfield instance → the lapsed shops whose writes its tick settles (where their owners last used a booth for
        /// them); 0 holds the lapsed shops nobody has come back for.
        /// </summary>
        readonly ConcurrentDictionary<int, ConcurrentDictionary<int, PlayerShop>> _attended = new();

        /// <summary>Character → when they last searched the market (Environment.TickCount64).</summary>
        readonly ConcurrentDictionary<int, long> _lastSearch = new();

        /// <summary>Shop → when its owner was last warned of its rent at login (Unix seconds).</summary>
        readonly ConcurrentDictionary<int, long> _warned = new();

        /// <summary>Character → when they last asked for a history page (Environment.TickCount64).</summary>
        readonly ConcurrentDictionary<int, long> _lastHistory = new();

        /// <summary>Shop → a claim of its sales is running (1), and another was asked for meanwhile (2).</summary>
        readonly ConcurrentDictionary<int, int> _claims = new();

        readonly Lazy<PlayfieldManager>? _playfields;
        readonly WorldCommands? _commands;

        readonly List<Player> _players = new();
        readonly object _rentSync = new();
        Task _rentWrites = Task.CompletedTask;
        int _started;

        public PlayerShopService(InventoryActionService inventory, TradeService trades, IPlayerShopRepository repository,
            IItemBuilder items, IItemInstanceIdAllocator ids, GameplaySettings settings, IGameData gameData,
            IItemTemplateCatalog templates, IZoneLogger logger, Lazy<PlayfieldManager>? playfields = null, WorldCommands? commands = null)
        {
            _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            _trades = trades ?? throw new ArgumentNullException(nameof(trades));
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _items = items ?? throw new ArgumentNullException(nameof(items));
            _ids = ids ?? throw new ArgumentNullException(nameof(ids));
            _rules = (settings ?? throw new ArgumentNullException(nameof(settings))).PlayerShops;
            _gameData = gameData ?? throw new ArgumentNullException(nameof(gameData));
            _templates = templates ?? throw new ArgumentNullException(nameof(templates));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _playfields = playfields;
            _commands = commands;
            FindOnline = id => _playfields != null && _playfields.Value.FindPlayer(id, out Player player) ? player : null;
            OnlinePlayers = () => _playfields != null ? _playfields.Value.SnapshotPlayers() : Array.Empty<Player>();
            Background = work => Task.Run(work);
            Dispatch = DispatchOnTick;
            PlayerMarkets.ConfigureTerminals(_rules.MarketTerminalItems);
        }

        /// <summary>The character's authoritative player on this instance, or null. Tests replace it.</summary>
        internal Func<int, Player?> FindOnline { get; set; }

        /// <summary>Every player in play on this instance (to find one of a shop's account). Tests replace it.</summary>
        internal Func<IReadOnlyList<Player>> OnlinePlayers { get; set; }

        /// <summary>Runs a blocking read off the tick. Tests run it at once.</summary>
        internal Action<Action> Background { get; set; }

        /// <summary>Runs an action on the player's tick, if they are still in play here. Tests run it at once.</summary>
        internal Action<Player, Action> Dispatch { get; set; }

        public GameplayPlayerShops Rules => _rules;

        /// <summary>Now; tests move it on.</summary>
        internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

        long Now => Clock().ToUnixTimeSeconds();

        int PeriodSeconds => (int)_rules.RentPeriod.TotalSeconds;

        int MaxPaidSeconds => (int)Math.Min(int.MaxValue, (long)PeriodSeconds * _rules.MaxPrepaidPeriods);

        /// <summary>Tests: the rent writes queued so far, done.</summary>
        internal Task RentWritesIdle()
        {
            lock (_rentSync)
                return _rentWrites;
        }

        /// <summary>
        /// Reads every rented shop and what it holds, before any client connects. A shop whose rows disagree (an item
        /// without a price, a price without its item, two items in one slot, a slot out of range) is loaded locked.
        /// </summary>
        public void Start()
        {
            if (System.Threading.Interlocked.Exchange(ref _started, 1) != 0)
                return;
            PlayerShopSnapshot snapshot = _repository.LoadAll();
            var byId = new Dictionary<int, PlayerShop>();
            foreach (PlayerShopRecord record in snapshot.Shops)
            {
                bool lapsed = record.PlayfieldId == 0 || record.TerminalInstance == 0;
                var shop = new PlayerShop(record.ShopId, lapsed ? 0 : record.PlayfieldId, lapsed ? 0 : record.TerminalInstance, record.OwnerId,
                    record.OwnerName, record.Name, record.Balance, record.PaidUntil, record.Account);
                bool placed = lapsed ? Attended(0).TryAdd(shop.ShopId, shop) : Terminals(record.PlayfieldId).TryAdd(record.TerminalInstance, shop);
                if (!placed || !Register(shop) || !_byId.TryAdd(shop.ShopId, shop))
                    throw new InvalidOperationException("Player shop rows are inconsistent: shop " + record.ShopId
                        + " shares its terminal, account or renting character with another.");
                if (!lapsed && !PlayerMarkets.IsMarketCopy(record.PlayfieldId))
                    Lock(shop, "its booth is not in a market copy");
                else if (!lapsed && shop.IsCharacterOnly)
                    Lock(shop, "a shop from before accounts holds a booth (its migration lapses it)");
                byId.Add(shop.ShopId, shop);
            }

            var priced = new HashSet<int>();
            foreach (ItemInstanceRecord row in snapshot.Items)
            {
                if (!byId.TryGetValue(row.ContainerInstance, out PlayerShop? shop))
                {
                    _logger.Error("Player shop item row has no shop item=" + row.InstanceId + " shop=" + row.ContainerInstance);
                    continue;
                }
                if (TryLoadListing(shop, row, snapshot))
                    priced.Add(row.InstanceId);
            }
            foreach ((int itemId, int shopId) in snapshot.ShopByItem)
            {
                if (!priced.Contains(itemId) && byId.TryGetValue(shopId, out PlayerShop? shop))
                    Lock(shop, "price row for item " + itemId + " has no item");
            }
            foreach (PlayerShopSaleRecord sale in snapshot.KeptSales)
            {
                if (byId.TryGetValue(sale.ShopId, out PlayerShop? shop))
                    shop.AddSale(sale, _rules.SalesHistory);
            }

            // Owners are told of what sold while they were away when they log in, and of sales another instance stored.
            if (_playfields != null)
                _playfields.Value.PlayerRegistered += OnPlayerRegistered;
            _commands?.Register(SoldCommand, OnSoldElsewhere);

            // Searchable before any copy is entered: a copy's tick republishes a shop only when it changes.
            foreach (PlayerShop shop in byId.Values)
                Publish(shop);

            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Player shops loaded shops={0} lapsed={1} items={2}",
                snapshot.Shops.Count, byId.Values.Count(shop => shop.IsLapsed), priced.Count));
        }

        void Lock(PlayerShop shop, string reason)
        {
            shop.Locked = true;
            shop.Touch();
            _logger.Error(string.Format(CultureInfo.InvariantCulture,
                "Player shop {0} locked (owner {1}, playfield {2}, terminal {3}): {4}",
                shop.ShopId, shop.OwnerId, shop.PlayfieldId, shop.TerminalInstance, reason));
        }

        /// <summary>
        /// One stored item row as a listing of <paramref name="shop"/>; a row without a usable price, slot or template
        /// locks the shop (its rows disagree) and is skipped.
        /// </summary>
        bool TryLoadListing(PlayerShop shop, ItemInstanceRecord row, PlayerShopSnapshot snapshot)
        {
            if (!snapshot.PricesByItem.TryGetValue(row.InstanceId, out int price) || price <= 0
                || !snapshot.ShopByItem.TryGetValue(row.InstanceId, out int shopId) || shopId != shop.ShopId
                || row.ContainerPlacement < 0 || row.ContainerPlacement >= _rules.MaxItems
                || shop.Listings.ContainsKey(row.ContainerPlacement)
                || !_items.TryFromInstanceRecord(row, out Item item))
            {
                Lock(shop, "item " + row.InstanceId + " has no usable price, slot or template");
                return false;
            }
            shop.AddListing(new PlayerShopListing(item, row.ContainerPlacement, price));
            return true;
        }

        /// <summary><see cref="ReadBack"/>, by one playfield's tick at a time.</summary>
        bool Recover(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop)
        {
            if (!shop.TryBeginReadBack())
                return false;
            try
            {
                return ReadBack(playfield, shop);
            }
            finally
            {
                shop.EndReadBack();
            }
        }

        /// <summary>
        /// Reads a shop whose memory can no longer be trusted back from storage, on its playfield's tick, once nothing of
        /// it is pending: a shop row restores its listings, balance, rent and name, puts it at the booth the row holds (or
        /// lapsed, at none) and unlocks it; no row (its rent, or its abandon, never stored) releases its booth. A read that
        /// fails leaves the shop locked until the next start. True when the shop changed.
        /// </summary>
        bool ReadBack(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop)
        {
            PlayerShopSnapshot snapshot;
            try
            {
                snapshot = _repository.LoadShop(shop.ShopId);
            }
            catch (Exception exception)
            {
                // Memory is not known to match storage: nothing is done at the shop on it.
                shop.RecoverFromStorage = false;
                _logger.Error(exception, "Player shop " + shop.ShopId + " could not be read back from storage; it stays locked until the next start");
                Lock(shop, "it could not be read back from storage");
                return true;
            }

            PlayerShopRecord? record = snapshot.Shops.FirstOrDefault(stored => stored.ShopId == shop.ShopId);
            bool stillThere = record != null && !shop.IsLapsed
                && record.PlayfieldId == shop.PlayfieldId && record.TerminalInstance == shop.TerminalInstance;
            if (!shop.IsLapsed && !stillThere)
                ReleaseBooth(playfield, shop);
            Unplace(shop);
            if (record == null)
            {
                shop.RecoverFromStorage = false;
                Unregister(shop);
                _byId.TryRemove(new KeyValuePair<int, PlayerShop>(shop.ShopId, shop));
                _logger.Info("Player shop " + shop.ShopId + " is not stored (owner " + shop.OwnerId + ", terminal " + shop.TerminalInstance
                    + "): released for rent");
                return true;
            }

            shop.ResetFromStorage(record.Name, record.Balance, record.PaidUntil);
            int here = playfield.Identity.Instance;
            if (record.PlayfieldId == 0 || record.TerminalInstance == 0)
            {
                shop.PlayfieldId = 0;
                shop.TerminalInstance = 0;
                shop.AttendedPlayfield = here;
                Attended(here)[shop.ShopId] = shop;
            }
            else
            {
                shop.PlayfieldId = record.PlayfieldId;
                shop.TerminalInstance = record.TerminalInstance;
                if (!Terminals(record.PlayfieldId).TryAdd(record.TerminalInstance, shop))
                {
                    shop.AttendedPlayfield = here;
                    Attended(here)[shop.ShopId] = shop;
                    Lock(shop, "its stored booth is held by another shop");
                    return true;
                }
                if (!stillThere && record.PlayfieldId == here && TryGetTerminal(playfield, record.TerminalInstance, out PlayerShopTerminal booth))
                    BroadcastName(booth, shop.Name, shop.OwnerName);
            }

            foreach (ItemInstanceRecord row in snapshot.Items)
            {
                if (row.ContainerInstance == shop.ShopId && !TryLoadListing(shop, row, snapshot))
                    return true;
            }
            foreach ((int itemId, int shopId) in snapshot.ShopByItem)
            {
                if (shopId == shop.ShopId && !shop.Listings.Values.Any(listing => listing.Item.InstanceId == itemId))
                {
                    Lock(shop, "price row for item " + itemId + " has no item");
                    return true;
                }
            }
            foreach (PlayerShopSaleRecord sale in snapshot.KeptSales)
            {
                if (sale.ShopId == shop.ShopId)
                    shop.AddSale(sale, _rules.SalesHistory);
            }
            _logger.Info("Player shop " + shop.ShopId + " read back from storage: items=" + shop.Count
                + " balance=" + shop.Balance.ToString(CultureInfo.InvariantCulture) + " lapsed=" + shop.IsLapsed);
            return true;
        }

        /// <summary>The shop's booth on <paramref name="playfield"/> is free again: its viewers see it for rent and its label clears.</summary>
        void ReleaseBooth(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop)
        {
            if (shop.PlayfieldId != playfield.Identity.Instance || !TryGetTerminal(playfield, shop.TerminalInstance, out PlayerShopTerminal terminal))
                return;
            foreach (Player viewer in shop.Viewers.ToArray())
                SendView(viewer, terminal, null);
            shop.PruneViewers(_ => true);
            BroadcastName(terminal, string.Empty, string.Empty);
        }

        /// <summary>Takes the shop out of its booth's map and out of any lapsed set.</summary>
        void Unplace(PlayerShop shop)
        {
            if (shop.PlayfieldId != 0 && _byPlayfield.TryGetValue(shop.PlayfieldId, out ConcurrentDictionary<int, PlayerShop>? terminals))
                terminals.TryRemove(new KeyValuePair<int, PlayerShop>(shop.TerminalInstance, shop));
            if (_attended.TryGetValue(shop.AttendedPlayfield, out ConcurrentDictionary<int, PlayerShop>? lapsed))
                lapsed.TryRemove(new KeyValuePair<int, PlayerShop>(shop.ShopId, shop));
        }

        /// <summary>
        /// A market copy is being built on this zone instance: its shops are read back from storage on its first ticks,
        /// before anyone can act at them. Until now another instance may have run the copy (the old instance during a
        /// zone swap, which this one read its shops from before it stopped), so what this one remembers of them may be
        /// stale; acting on that would have storage refuse the write and disconnect the player. A shop the other instance
        /// rented, moved, lapsed or gave up since is put where storage has it (<see cref="PlaceAsStored"/>). Off every tick.
        /// </summary>
        /// <param name="running">The copy already runs here (rebuilt in place): its shops are this instance's own, so none is moved.</param>
        public void ReadBackCopy(int playfieldId, bool running = false)
        {
            if (!PlayerMarkets.IsMarketCopy(playfieldId))
                return;
            foreach (PlayerShop shop in Terminals(playfieldId).Values)
                shop.RecoverFromStorage = true;
            if (running)
                return;
            try
            {
                PlaceAsStored(playfieldId, _repository.LoadAll().Shops);
            }
            catch (Exception exception)
            {
                // The shops known here are still read back one by one on the first tick.
                _logger.Error(exception, "Player shops of market copy " + playfieldId.ToString(CultureInfo.InvariantCulture)
                    + " could not be compared with storage; one rented on another instance is missing until the next start");
            }
        }

        /// <summary>
        /// Storage retired an item this shop had for sale (a mission key whose mission ended): the shop is read back, so
        /// its owner is not disconnected for taking back what is gone. A lapsed shop nobody attends is read back anyway
        /// when its owner next uses a booth for it.
        /// </summary>
        public void ItemRetired(int shopId)
        {
            if (_byId.TryGetValue(shopId, out PlayerShop? shop) && (!shop.IsLapsed || shop.AttendedPlayfield != 0))
                shop.RecoverFromStorage = true;
        }

        /// <summary>
        /// Puts the copy's shops where storage has them, before the copy runs: a shop without a row is forgotten, one that
        /// left or came to the copy is moved, and one this instance never heard of is added. Without that a booth rented
        /// on the old instance during a swap stood here for rent, and its owner could reach neither items nor credits.
        /// What a shop holds is read on the copy's first tick, or when its owner first uses a booth for it (lapsed).
        /// </summary>
        void PlaceAsStored(int playfieldId, IReadOnlyList<PlayerShopRecord> records)
        {
            Dictionary<int, PlayerShopRecord> stored = records.ToDictionary(record => record.ShopId);
            var moved = new List<(PlayerShop Shop, PlayerShopRecord Record)>();
            foreach (PlayerShop shop in Terminals(playfieldId).Values)
            {
                if (shop.HasPendingWrites || stored.ContainsKey(shop.ShopId))
                    continue;
                Unplace(shop);
                Unregister(shop);
                _byId.TryRemove(new KeyValuePair<int, PlayerShop>(shop.ShopId, shop));
            }

            foreach (PlayerShopRecord record in records)
            {
                bool lapsed = record.PlayfieldId == 0 || record.TerminalInstance == 0;
                int at = lapsed ? 0 : record.PlayfieldId;
                if (_byId.TryGetValue(record.ShopId, out PlayerShop? known))
                {
                    bool touchesCopy = at == playfieldId || known.PlayfieldId == playfieldId;
                    if (!touchesCopy || known.HasPendingWrites || (known.PlayfieldId == at && known.TerminalInstance == (lapsed ? 0 : record.TerminalInstance)))
                        continue;
                    Unplace(known);
                    moved.Add((known, record));
                    continue;
                }

                var added = new PlayerShop(record.ShopId, 0, 0, record.OwnerId, record.OwnerName, record.Name, record.Balance,
                    record.PaidUntil, record.Account);
                // One shop per account: another one here for the account has been given up since, or storage held no second.
                if (!added.IsCharacterOnly && _byAccount.TryGetValue(added.Account, out PlayerShop? former)
                    && !stored.ContainsKey(former.ShopId) && !former.HasPendingWrites)
                {
                    Unplace(former);
                    Unregister(former);
                    _byId.TryRemove(new KeyValuePair<int, PlayerShop>(former.ShopId, former));
                }
                if (!Register(added))
                {
                    _logger.Error("Player shop " + record.ShopId + " rented on another instance shares its account with a shop here; not added");
                    continue;
                }
                _byId[added.ShopId] = added;
                moved.Add((added, record));
            }

            foreach ((PlayerShop shop, PlayerShopRecord record) in moved)
            {
                bool lapsed = record.PlayfieldId == 0 || record.TerminalInstance == 0;
                shop.PlayfieldId = lapsed ? 0 : record.PlayfieldId;
                shop.TerminalInstance = lapsed ? 0 : record.TerminalInstance;
                shop.AttendedPlayfield = 0;
                shop.RecoverFromStorage = !lapsed;
                if (lapsed || !Terminals(record.PlayfieldId).TryAdd(record.TerminalInstance, shop))
                    Attended(0)[shop.ShopId] = shop;
                if (!lapsed && !ReferenceEquals(Terminals(record.PlayfieldId).GetValueOrDefault(record.TerminalInstance), shop))
                    Lock(shop, "its stored booth is held by another shop");
            }
        }

        ConcurrentDictionary<int, PlayerShop> Attended(int playfieldId) => _attended.GetOrAdd(playfieldId, _ => new());

        ConcurrentDictionary<int, PlayerShop> Terminals(int playfieldId) => _byPlayfield.GetOrAdd(playfieldId, _ => new());

        public bool TryGetShop(int playfieldId, int terminalInstance, out PlayerShop shop)
        {
            shop = null!;
            return _byPlayfield.TryGetValue(playfieldId, out ConcurrentDictionary<int, PlayerShop>? terminals)
                && terminals.TryGetValue(terminalInstance, out shop!);
        }

        /// <summary>The player's account's shop (open or lapsed), else their shop from before accounts.</summary>
        public bool TryGetShopOf(Player player, out PlayerShop shop)
        {
            ArgumentNullException.ThrowIfNull(player);
            shop = ShopOf(player)!;
            return shop != null;
        }

        /// <summary>The shop of a login account (its username), open or lapsed.</summary>
        public bool TryGetShopOfAccount(string account, out PlayerShop shop)
        {
            shop = null!;
            return !string.IsNullOrEmpty(account) && _byAccount.TryGetValue(account, out shop!);
        }

        /// <summary>A character's shop from before accounts, if it still has one to empty and give up.</summary>
        public bool TryGetCharacterOnlyShopOf(int ownerId, out PlayerShop shop) => _characterOnly.TryGetValue(ownerId, out shop!);

        /// <summary>Claims the shop for its account (or, from before accounts, its renting character); false when they already have one.</summary>
        bool Register(PlayerShop shop)
            => shop.IsCharacterOnly ? _characterOnly.TryAdd(shop.OwnerId, shop) : _byAccount.TryAdd(shop.Account, shop);

        void Unregister(PlayerShop shop)
        {
            if (shop.IsCharacterOnly)
                _characterOnly.TryRemove(new KeyValuePair<int, PlayerShop>(shop.OwnerId, shop));
            else
                _byAccount.TryRemove(new KeyValuePair<string, PlayerShop>(shop.Account, shop));
        }

        /// <summary>The login account a player acts for (its username); empty when the session names none, and then no account's shop is theirs.</summary>
        static string AccountOf(Player player) => player.Session?.AccountName ?? string.Empty;

        /// <summary>Whether the player runs the shop: any character of its account, or for a shop from before accounts its renting character.</summary>
        static bool Owns(Player player, PlayerShop shop)
            => shop.IsCharacterOnly
                ? shop.OwnerId == player.Identity.Instance
                : string.Equals(AccountOf(player), shop.Account, StringComparison.OrdinalIgnoreCase);

        /// <summary>The player's account's shop (open or lapsed), else their shop from before accounts, else null.</summary>
        PlayerShop? ShopOf(Player player)
        {
            string account = AccountOf(player);
            if (account.Length > 0 && _byAccount.TryGetValue(account, out PlayerShop? shop))
                return shop;
            return _characterOnly.TryGetValue(player.Identity.Instance, out shop) ? shop : null;
        }

        public bool TryGetShopById(int shopId, out PlayerShop shop) => _byId.TryGetValue(shopId, out shop!);

        /// <summary>
        /// On the playfield tick: settles stored writes of its shops (and of the lapsed shops attended here), reads back
        /// those that need it (as many as fit <see cref="ReadBackBudget"/>, the rest on the next ticks), lapses a shop whose paid rent ran out, refreshes viewers, and
        /// republishes what a market search sees of each shop that changed.
        /// </summary>
        public void Tick(ZoneEngine_New.Core.Playfield.Playfield playfield)
        {
            ArgumentNullException.ThrowIfNull(playfield);
            int here = playfield.Identity.Instance;
            long readBackStarted = 0;
            if (_byPlayfield.TryGetValue(here, out ConcurrentDictionary<int, PlayerShop>? terminals))
            {
                long now = Now;
                foreach (PlayerShop shop in terminals.Values)
                {
                    bool locked = shop.Locked;
                    bool changed = shop.HasPendingWrites && shop.Settle();
                    if (changed && shop.Locked && !locked)
                        _logger.Error("Player shop " + shop.ShopId + " locked: a write was refused, or its character was quarantined before it was stored");
                    if (shop.RecoverFromStorage && !shop.HasPendingWrites && MayReadBack(ref readBackStarted))
                        changed |= Recover(playfield, shop);
                    changed |= LapseUnpaid(playfield, shop, now);
                    if (changed)
                        RefreshShop(playfield, shop);
                    Publish(shop);
                }
            }

            if (_attended.TryGetValue(here, out ConcurrentDictionary<int, PlayerShop>? lapsed))
            {
                foreach (PlayerShop shop in lapsed.Values)
                {
                    bool changed = shop.HasPendingWrites && shop.Settle();
                    if (shop.RecoverFromStorage && !shop.HasPendingWrites && MayReadBack(ref readBackStarted))
                        changed |= Recover(playfield, shop);
                    if (changed)
                        RefreshShop(playfield, shop);
                    Publish(shop);
                }
            }
        }

        /// <summary>
        /// How long one tick may spend reading shops back. A full market copy reads each of its shops (63 took 176 ms) when
        /// it is built; a shop still waiting answers Busy, as it does before its first tick, and nothing is done at it.
        /// </summary>
        internal TimeSpan ReadBackBudget { get; set; } = TimeSpan.FromMilliseconds(8);

        /// <summary>Whether this tick may read another shop back: always one, so every shop gets its turn, then while the budget lasts.</summary>
        bool MayReadBack(ref long started)
        {
            if (started == 0)
            {
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                return true;
            }
            return System.Diagnostics.Stopwatch.GetElapsedTime(started) < ReadBackBudget;
        }

        /// <summary>
        /// The time paid for ran out: the shop lapses, whatever its balance holds (only its owner pays rent). Only while
        /// nothing else of the shop is pending, so a payment on its way counts, and the lapse is decided on the stored
        /// rent paid. Rent that costs nothing never runs out. True when the shop changed.
        /// </summary>
        bool LapseUnpaid(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop, long now)
        {
            if (_rules.RentCost <= 0 || now < shop.PaidUntil || shop.IsLapsed || shop.Lapsing || shop.Opening || shop.Closing || shop.Locked
                || shop.AwaitsStorage || shop.HasPendingWrites || !PlayerMarkets.IsMarketCopy(shop.PlayfieldId))
                return false;

            var lapse = new PlayerShopRentWrite(PlayerShopRentWriteKind.Lapse, shop.ShopId, shop.PlayfieldId, shop.TerminalInstance, shop.PaidUntil);
            shop.Lapsing = true;
            QueueRent(lapse, shop.Track(null, () => Lapsed(playfield, shop)));
            AuditSystem("rent unpaid, lapsing", shop, _rules.RentCost);
            shop.Touch();
            return true;
        }

        /// <summary>The lapse is stored: the booth is free, and the shop waits, lapsed, for its owner.</summary>
        void Lapsed(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop)
        {
            ReleaseBooth(playfield, shop);
            Unplace(shop);
            shop.PlayfieldId = 0;
            shop.TerminalInstance = 0;
            shop.Lapsing = false;
            shop.AttendedPlayfield = playfield.Identity.Instance;
            shop.AttendedTerminal = null;
            Attended(shop.AttendedPlayfield)[shop.ShopId] = shop;
            AuditSystem("lapsed", shop, 0);
        }

        /// <summary>Stores a rent change on the rent writer, one at a time; the shop's tick settles its token.</summary>
        void QueueRent(PlayerShopRentWrite write, PlayerShopWriteToken token)
        {
            lock (_rentSync)
            {
                _rentWrites = _rentWrites.ContinueWith(_ =>
                {
                    try
                    {
                        _repository.WriteRent(write);
                        token.MarkStored();
                    }
                    catch (Exception exception)
                    {
                        _logger.Error(exception, "Player shop " + write.ShopId + " rent " + write.Kind + " was not stored; the shop locks until it is read back");
                        token.MarkFailed();
                    }
                }, TaskScheduler.Default);
            }
        }

        /// <summary>
        /// The copy of the player market a character walking in goes to: their own shop's, else the lowest copy with a
        /// booth to rent (one nobody rents, or whose shop is about to lapse). False, with a chat line, when there is no
        /// market or no copy has room.
        /// </summary>
        public bool TryChooseMarketCopy(Player player, out int copyId)
        {
            ArgumentNullException.ThrowIfNull(player);
            copyId = 0;
            if (!PlayerMarkets.TryGetMarket(_gameData, out PlayerMarkets.Market market))
            {
                RequirementFeedback.SendText(player, "The player market is closed.");
                return false;
            }
            return TryChooseMarketCopy(player, market, out copyId);
        }

        internal bool TryChooseMarketCopy(Player player, PlayerMarkets.Market market, out int copyId)
        {
            copyId = 0;
            if (ShopOf(player) is PlayerShop own && !own.IsLapsed && PlayerMarkets.IsMarketCopy(own.PlayfieldId))
            {
                copyId = own.PlayfieldId;
                return true;
            }

            long now = Now;
            for (int slot = 1; slot <= PlayerMarkets.MaxSlot; slot++)
            {
                PlayerMarkets.TryCreateCopy(slot, out int copy);
                if (!_byPlayfield.TryGetValue(copy, out ConcurrentDictionary<int, PlayerShop>? terminals))
                {
                    copyId = copy;
                    return true;
                }
                int held = 0;
                foreach (PlayerShop shop in terminals.Values)
                {
                    if (!shop.Closing && !WillLapse(shop, now))
                        held++;
                }
                if (held < market.Booths.Count)
                {
                    copyId = copy;
                    return true;
                }
            }
            RequirementFeedback.SendText(player, "Every booth in the player market is rented.");
            return false;
        }

        /// <summary>Its paid rent ran out: its booth will be free once the copy's tick lapses it.</summary>
        bool WillLapse(PlayerShop shop, long now)
            => !shop.Opening && !shop.Locked && _rules.RentCost > 0 && now >= shop.PaidUntil;

        /// <summary>The terminal was used: shows the shop (or the rent offer) to a client that reads player shops.</summary>
        public void Open(Player player, PlayerShopTerminal terminal)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(terminal);
            if (!player.SpeaksExtendedMessages)
            {
                RequirementFeedback.SendText(player, "Player shops need the Lost Eden client.");
                return;
            }
            if (!CanAct(player, terminal))
                return;
            if (Find(terminal) is PlayerShop shop)
            {
                shop.AddViewer(player);
                SendView(player, terminal, shop);
                return;
            }
            if (LapsedOf(player) is PlayerShop lapsed && Attend(lapsed, terminal))
            {
                lapsed.AddViewer(player);
                SendView(player, terminal, lapsed);
                return;
            }
            SendView(player, terminal, null);
        }

        /// <summary>The player's account's shop when it lapsed; else their lapsed shop from before accounts (which they empty and give up).</summary>
        PlayerShop? LapsedOf(Player player)
        {
            string account = AccountOf(player);
            if (account.Length > 0 && _byAccount.TryGetValue(account, out PlayerShop? shop) && shop.IsLapsed)
                return shop;
            return _characterOnly.TryGetValue(player.Identity.Instance, out shop) && shop.IsLapsed ? shop : null;
        }

        /// <summary>
        /// A lapsed shop's owner uses a free booth for it: this playfield's tick settles its writes from now on. Refused
        /// while a write of it is still pending on another playfield. Coming from elsewhere, it is read back from storage
        /// first: until now its writes were settled on another playfield, or on another zone instance (the old one during
        /// a swap, which this one read it from at its start), so nothing is offered or done here on a stale memory of it.
        /// False also when storage holds it open at a booth again, or not at all.
        /// </summary>
        bool Attend(PlayerShop shop, PlayerShopTerminal terminal)
        {
            ZoneEngine_New.Core.Playfield.Playfield playfield = terminal.Playfield!;
            int here = playfield.Identity.Instance;
            if (shop.AttendedPlayfield == here)
            {
                if (!ReferenceEquals(shop.AttendedTerminal, terminal))
                {
                    shop.PruneViewers(_ => true);
                    shop.AttendedTerminal = terminal;
                }
                return true;
            }
            if (shop.HasPendingWrites || shop.AwaitsStorage)
                return false;
            shop.PruneViewers(_ => true);
            shop.RecoverFromStorage = true;
            Recover(playfield, shop);
            if (!shop.IsLapsed || !_byId.TryGetValue(shop.ShopId, out PlayerShop? kept) || !ReferenceEquals(kept, shop))
                return false;
            if (shop.AttendedPlayfield != here)
            {
                // The read failed (the shop is locked): it is still attended here, where its owner sees it locked.
                Unplace(shop);
                shop.AttendedPlayfield = here;
                Attended(here)[shop.ShopId] = shop;
            }
            shop.AttendedTerminal = terminal;
            return true;
        }

        /// <summary>
        /// Every rented terminal's label on the player's playfield, after the client's hello; and, to an owner whose
        /// shop lapsed or whose paid rent runs out soon, a warning.
        /// </summary>
        public void SendNames(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            WarnOwner(player);
            SendLabels(player);
        }

        /// <summary>A chat warning to an owner whose shop lapsed, or whose paid rent runs out soon; at most hourly.</summary>
        void WarnOwner(Player player)
        {
            if (player.Session == null)
                return;
            PlayerShop? shop = ShopOf(player);
            if (shop != null)
                Warn(player, shop);
            // Beside their account's shop, a renter may still hold a shop from before accounts to empty.
            if (_characterOnly.TryGetValue(player.Identity.Instance, out PlayerShop? old) && !ReferenceEquals(old, shop))
                Warn(player, old);
        }

        void Warn(Player player, PlayerShop shop)
        {
            if (shop.Closing)
                return;
            long now = Now;
            if (_warned.TryGetValue(shop.ShopId, out long warned) && now - warned < 3600)
                return;
            string rent = _rules.RentCost.ToString("N0", CultureInfo.InvariantCulture);
            if (shop.IsCharacterOnly)
                RequirementFeedback.SendText(player, "Your shop \"" + shop.Name + "\" closed when shops became account-wide. Its items and credits "
                    + "are kept: take them back at any free booth in the player market and give it up. Your account may rent a shop of its own.");
            else if (shop.IsLapsed)
                RequirementFeedback.SendText(player, "Your shop \"" + shop.Name + "\" has closed: its rent of " + rent
                    + " credits was not paid. Its items and credits are kept; reopen it or take them back at any free booth in the player market.");
            else if (shop.PaidUntil - now <= (long)_rules.RentWarningHours * 3600 && _rules.RentCost > 0)
            {
                long hours = Math.Max(0, (shop.PaidUntil - now + 3599) / 3600);
                RequirementFeedback.SendText(player, "Your shop \"" + shop.Name + "\" closes in " + hours.ToString(CultureInfo.InvariantCulture)
                    + " hours unless you pay its rent of " + rent + " credits at its booth. Rent is not taken from the shop's sales.");
            }
            else
                return;
            _warned[shop.ShopId] = now;
        }


        void SendLabels(Player player)
        {
            if (!player.SpeaksExtendedMessages || player.Session == null || player.Playfield == null
                || !_byPlayfield.TryGetValue(player.Playfield.Identity.Instance, out ConcurrentDictionary<int, PlayerShop>? terminals))
                return;
            foreach (PlayerShop shop in terminals.Values)
            {
                if (!shop.Opening && !shop.IsLapsed)
                    player.Session.Send(NameMessage(player, shop.TerminalInstance, shop.Name, shop.OwnerName));
            }
        }

        /// <summary>A <see cref="PlayerShopActionMessage"/> from the client, on its playfield's tick.</summary>
        public void Handle(Player player, PlayerShopActionMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (!player.SpeaksExtendedMessages || player.Playfield == null
                || !PlayerShopTerminal.IsPlayerShopTerminalType(message.Terminal.Type)
                || !TryGetTerminal(player.Playfield, message.Terminal.Instance, out PlayerShopTerminal terminal))
                return;

            if (message.Action == PlayerShopAction.Close)
            {
                Find(terminal)?.RemoveViewer(player);
                LapsedOf(player)?.RemoveViewer(player);
                return;
            }

            if (message.Action == PlayerShopAction.History)
            {
                Reply(player, terminal, message.Action, SendHistory(player, terminal, message.Slot));
                return;
            }

            if (!CanAct(player, terminal))
            {
                Reply(player, terminal, message.Action, PlayerShopResult.CannotUse);
                return;
            }

            PlayerShop? shop = Find(terminal);
            // At a booth nobody rents, the owner of a lapsed shop acts on that shop (reclaims or reopens it).
            PlayerShop? lapsed = shop == null ? LapsedOf(player) : null;
            if (lapsed != null && !Attend(lapsed, terminal))
            {
                Reply(player, terminal, message.Action, message.Action == PlayerShopAction.Open
                    ? PlayerShopResult.Done
                    : Refuse(player, PlayerShopResult.Busy, "Your shop is still being changed; try again in a moment."));
                SendView(player, terminal, null);
                return;
            }
            PlayerShop? acted = shop ?? lapsed;
            acted?.Settle();
            int queuedBefore = acted?.WritesQueued ?? 0;
            PlayerShopResult result;
            try
            {
                result = message.Action switch
                {
                    PlayerShopAction.Open => PlayerShopResult.Done,
                    PlayerShopAction.Rent => Rent(player, terminal, shop, message.Price),
                    PlayerShopAction.Reopen => Reopen(player, terminal, shop, lapsed, message.Price),
                    PlayerShopAction.PayRent => lapsed != null ? NotLapsed(player) : PayRent(player, terminal, shop, message.Price),
                    PlayerShopAction.Rename => lapsed != null ? NotLapsed(player) : Rename(player, terminal, shop, message.Name),
                    PlayerShopAction.Abandon => Abandon(player, terminal, acted),
                    PlayerShopAction.Stock => lapsed != null ? NotLapsed(player) : Stock(player, terminal, shop, message.Slot, message.Price),
                    PlayerShopAction.SetPrice => lapsed != null
                        ? NotLapsed(player)
                        : SetPrice(player, terminal, shop, message.Slot, message.ItemInstance, message.Price),
                    PlayerShopAction.Unstock => Unstock(player, terminal, acted, message.Slot, message.ItemInstance),
                    PlayerShopAction.Buy => Buy(player, terminal, shop, message.Slot, message.ItemInstance, message.Price),
                    PlayerShopAction.Withdraw => Withdraw(player, terminal, acted, message.Price),
                    _ => PlayerShopResult.CannotUse
                };
            }
            catch (Exception exception)
            {
                // A failed plan or apply: TryCommit quarantined and closed the player when memory had changed.
                _logger.Error(exception, "Player shop action failed char=" + player.Identity.Instance + " action=" + message.Action);
                if (acted != null)
                {
                    Lock(acted, "an action threw while it was applied");
                    acted.RecoverFromStorage = true;
                }
                result = PlayerShopResult.Locked;
            }

            Reply(player, terminal, message.Action, result);
            PlayerShop? now = Find(terminal)
                ?? (LapsedOf(player) is PlayerShop own && ReferenceEquals(own.AttendedTerminal, terminal) ? own : null);
            if (now != null && message.Action != PlayerShopAction.Abandon)
                now.AddViewer(player);
            // Only an action that queued a write (or rented the booth) changed what the shop's viewers see. An open, a
            // refusal or a change to what already was answers its sender alone: a client flooding them costs one view
            // each and nothing to anyone else at the booth.
            bool changed = result == PlayerShopResult.Done
                && (acted != null ? acted.WritesQueued != queuedBefore : now != null);
            if (changed)
            {
                acted?.Touch();
                if (now != null)
                    Refresh(terminal, now);
                else
                    SendView(player, terminal, null);
            }
            else
                SendView(player, terminal, now);
        }

        static PlayerShopResult NotLapsed(Player player)
            => Refuse(player, PlayerShopResult.Lapsed, "Your shop has closed: reopen it here, or take its items and credits back.");

        PlayerShopResult Rent(Player player, PlayerShopTerminal terminal, PlayerShop? existing, int shownCost)
        {
            if (existing != null)
                return Refuse(player, PlayerShopResult.NotAvailable, "This shop terminal is already rented.");
            if (!PlayerMarkets.IsMarketCopy(terminal.Playfield!.Identity.Instance))
                return Refuse(player, PlayerShopResult.NotAvailable, "Shops are rented in the player market.");
            if (shownCost != _rules.RentCost)
                return Refuse(player, PlayerShopResult.Changed, "The rent has changed; look again.");
            int ownerId = player.Identity.Instance;
            string account = AccountOf(player);
            if (account.Length == 0)
                return Refuse(player, PlayerShopResult.CannotUse, "Your account could not be identified; log in again before renting a shop.");
            if (_byAccount.TryGetValue(account, out PlayerShop? owned))
                return owned.IsLapsed
                    ? Refuse(player, PlayerShopResult.AlreadyOwnShop, "Your account already has a shop that has closed; reopen it here instead.")
                    : Refuse(player, PlayerShopResult.AlreadyOwnShop, "Your account already has a shop (\"" + owned.Name
                        + "\"); an account can't have more than one shop at a time!");
            int cost = _rules.RentCost;
            if (Cash(player) < cost)
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have the credits to rent this shop.");

            int playfieldId = terminal.Playfield!.Identity.Instance;
            string name = DefaultName(player);
            long paidUntil = Now + PeriodSeconds;
            var shop = new PlayerShop(_ids.Allocate(), playfieldId, terminal.Identity.Instance, ownerId, player.Name ?? string.Empty, name, 0,
                paidUntil, account)
            {
                Opening = true
            };
            if (!Register(shop))
                return Refuse(player, PlayerShopResult.AlreadyOwnShop, "Your account already has a shop; an account can't have more than one shop at a time!");
            if (!Terminals(playfieldId).TryAdd(terminal.Identity.Instance, shop))
            {
                Unregister(shop);
                return Refuse(player, PlayerShopResult.NotAvailable, "This shop terminal is already rented.");
            }
            _byId[shop.ShopId] = shop;

            PlayerShopWriteToken token = shop.Track(player, () =>
            {
                shop.Opening = false;
                BroadcastName(terminal, shop.Name, shop.OwnerName);
            });
            bool committed = _inventory.TryCommit(player, [],
                () => Cash(player) >= cost && !player.IsDead,
                () =>
                {
                    if (cost > 0)
                        SetCash(player, Cash(player) - cost, terminal);
                },
                cost > 0 ? [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = Cash(player) - cost }] : null,
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Rent, shop.ShopId, ownerId, account)
                {
                    PlayfieldId = playfieldId, TerminalInstance = terminal.Identity.Instance, Name = name, PaidUntil = paidUntil
                },
                stored: token.MarkStored);
            if (!committed)
            {
                shop.Untrack(token);
                if (player.IsPersistenceQuarantined)
                {
                    // Cash may have changed in memory; the claim stays until the tick reads storage back (no shop row:
                    // the terminal is released).
                    Lock(shop, "the rent's apply failed");
                    shop.RecoverFromStorage = true;
                    return PlayerShopResult.Locked;
                }
                Terminals(playfieldId).TryRemove(new KeyValuePair<int, PlayerShop>(terminal.Identity.Instance, shop));
                Unregister(shop);
                _byId.TryRemove(new KeyValuePair<int, PlayerShop>(shop.ShopId, shop));
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have the credits to rent this shop.");
            }

            player.FlushDirtyStats();
            Audit("rent", player, shop, 0, cost);
            RequirementFeedback.SendText(player, "You are now renting this shop terminal!");
            return PlayerShopResult.Done;
        }

        /// <summary>
        /// The owner of a lapsed shop opens it again at this free booth, paying one rent period from their credits. Its
        /// items and balance come with it. Only once nothing of it is pending; the booth is claimed before the write.
        /// </summary>
        PlayerShopResult Reopen(Player player, PlayerShopTerminal terminal, PlayerShop? existing, PlayerShop? lapsed, int shownCost)
        {
            if (existing != null)
                return Refuse(player, PlayerShopResult.NotAvailable, "This shop terminal is already rented.");
            if (lapsed == null)
                return Refuse(player, PlayerShopResult.Lapsed, "You have no closed shop to reopen.");
            if (lapsed.IsCharacterOnly)
                return Refuse(player, PlayerShopResult.Lapsed, "This shop closed when shops became account-wide and cannot reopen; "
                    + "take its items and credits back here, then give it up. Your account may rent a shop of its own.");
            if (Usable(player, lapsed) is PlayerShopResult refused)
                return refused;
            if (lapsed.HasPendingWrites)
                return Refuse(player, PlayerShopResult.Busy, "Your shop is still being changed; try again in a moment.");
            int playfieldId = terminal.Playfield!.Identity.Instance;
            if (!PlayerMarkets.IsMarketCopy(playfieldId))
                return Refuse(player, PlayerShopResult.NotAvailable, "Shops are rented in the player market.");
            if (shownCost != _rules.RentCost)
                return Refuse(player, PlayerShopResult.Changed, "The rent has changed; look again.");
            int cost = _rules.RentCost;
            if (Cash(player) < cost)
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have the credits to reopen your shop.");

            int booth = terminal.Identity.Instance;
            PlayerShop shop = lapsed;
            if (!Terminals(playfieldId).TryAdd(booth, shop))
                return Refuse(player, PlayerShopResult.NotAvailable, "This shop terminal is already rented.");
            Unplace(shop);
            long oldPaid = shop.PaidUntil;
            long paidUntil = Now + PeriodSeconds;
            shop.PlayfieldId = playfieldId;
            shop.TerminalInstance = booth;
            shop.AttendedPlayfield = 0;
            shop.AttendedTerminal = null;
            shop.Opening = true;

            PlayerShopWriteToken token = shop.Track(player, () =>
            {
                shop.Opening = false;
                BroadcastName(terminal, shop.Name, shop.OwnerName);
            });
            bool committed = _inventory.TryCommit(player, [],
                () => Cash(player) >= cost && !player.IsDead,
                () =>
                {
                    shop.PaidUntil = paidUntil;
                    if (cost > 0)
                        SetCash(player, Cash(player) - cost, terminal);
                },
                cost > 0 ? [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = Cash(player) - cost }] : null,
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Reopen, shop.ShopId, shop.OwnerId, shop.Account)
                {
                    PlayfieldId = playfieldId, TerminalInstance = booth, PaidUntil = paidUntil
                },
                stored: token.MarkStored);
            if (!committed)
            {
                shop.Untrack(token);
                if (player.IsPersistenceQuarantined)
                {
                    // Whether it reopened is known only to storage: the tick reads it back and puts it where its row says.
                    Lock(shop, "the reopen's apply failed");
                    shop.RecoverFromStorage = true;
                    return PlayerShopResult.Locked;
                }
                Terminals(playfieldId).TryRemove(new KeyValuePair<int, PlayerShop>(booth, shop));
                shop.PlayfieldId = 0;
                shop.TerminalInstance = 0;
                shop.PaidUntil = oldPaid;
                shop.Opening = false;
                Attend(shop, terminal);
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have the credits to reopen your shop.");
            }

            player.FlushDirtyStats();
            _warned.TryRemove(shop.ShopId, out _);
            Audit("reopen", player, shop, 0, cost);
            RequirementFeedback.SendText(player, "Your shop is open again at this booth.");
            return PlayerShopResult.Done;
        }

        /// <summary>The owner pays one more rent period ahead from their credits, up to the most that may be paid ahead.</summary>
        PlayerShopResult PayRent(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int shownCost)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (shownCost != _rules.RentCost)
                return Refuse(player, PlayerShopResult.Changed, "The rent has changed; look again.");
            int period = PeriodSeconds;
            if (shop!.PaidUntil + period - Now > MaxPaidSeconds)
                return Refuse(player, PlayerShopResult.PaidAhead,
                    "Your shop's rent is paid as far ahead as it can be (" + _rules.MaxPrepaidPeriods.ToString(CultureInfo.InvariantCulture) + " periods).");
            int cost = _rules.RentCost;
            if (Cash(player) < cost)
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have the credits to pay the rent.");

            PlayerShopWriteToken token = shop.Track(player, () => { });
            bool committed = _inventory.TryCommit(player, [],
                () => Cash(player) >= cost && !shop.Lapsing && !shop.IsLapsed,
                () =>
                {
                    shop.PaidUntil += period;
                    if (cost > 0)
                        SetCash(player, Cash(player) - cost, terminal);
                },
                cost > 0 ? [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = Cash(player) - cost }] : null,
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.PayRent, shop.ShopId, shop.OwnerId, shop.Account) { PeriodSeconds = period },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.NotEnoughCredits, "You do not have the credits to pay the rent.");
            player.FlushDirtyStats();
            _warned.TryRemove(shop.ShopId, out _);
            Audit("pay rent", player, shop, 0, cost);
            return PlayerShopResult.Done;
        }

        PlayerShopResult Rename(Player player, PlayerShopTerminal terminal, PlayerShop? shop, string? requested)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            string name = (requested ?? string.Empty).Trim();
            if (!IsShowableName(name, _rules.MaxNameLength))
                return Refuse(player, PlayerShopResult.BadName,
                    "A shop name is 1 to " + _rules.MaxNameLength + " letters, digits, spaces or punctuation (no < or >).");
            if (!IsAllowedName(name))
                return Refuse(player, PlayerShopResult.BadName, "That shop name is not allowed.");
            if (string.Equals(name, shop!.Name, StringComparison.Ordinal))
                return PlayerShopResult.Done;
            // Each rename is a stored write and a label sent to everyone on the playfield: never a flood of them.
            long nowMs = Clock().ToUnixTimeMilliseconds();
            if (nowMs < shop.RenameAllowedAtMs)
                return Refuse(player, PlayerShopResult.Busy, "You can rename your shop again in a few seconds.");

            PlayerShopWriteToken token = shop.Track(player, () => { });
            bool committed = _inventory.TryCommit(player, [], () => true, () => shop.Name = name,
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Rename, shop.ShopId, shop.OwnerId, shop.Account) { Name = name },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.CannotUse, "The shop could not be renamed.");
            shop.RenameAllowedAtMs = nowMs + RenameIntervalSeconds * 1000L;
            BroadcastName(terminal, shop.Name, shop.OwnerName);
            Audit("rename", player, shop, 0, 0);
            return PlayerShopResult.Done;
        }

        PlayerShopResult Abandon(Player player, PlayerShopTerminal terminal, PlayerShop? shop)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (shop!.Count > 0 || shop.Balance != 0 || shop.PendingSales != 0 || shop.HasPendingWrites)
                return Refuse(player, PlayerShopResult.NotEmpty, "The shop must be empty of items and cash!");

            shop.Closing = true;
            bool hadBooth = !shop.IsLapsed;
            PlayerShopWriteToken token = shop.Track(player, () =>
            {
                Unplace(shop);
                Unregister(shop);
                _byId.TryRemove(new KeyValuePair<int, PlayerShop>(shop.ShopId, shop));
                if (hadBooth)
                    BroadcastName(terminal, string.Empty, string.Empty);
            });
            bool committed = _inventory.TryCommit(player, [], () => true, () => { },
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Abandon, shop.ShopId, shop.OwnerId, shop.Account),
                stored: token.MarkStored);
            if (!committed)
            {
                shop.Closing = player.IsPersistenceQuarantined;
                return NotCommitted(player, shop, token, PlayerShopResult.CannotUse, "The shop could not be given up.");
            }
            Audit("abandon", player, shop, 0, 0);
            RequirementFeedback.SendText(player, "You have given up your shop.");
            return PlayerShopResult.Done;
        }

        PlayerShopResult Stock(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int inventorySlot, int price)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (!IsPrice(price))
                return Refuse(player, PlayerShopResult.BadPrice, "A price is 1 to " + TradeRules.MaxCash.ToString("N0", CultureInfo.InvariantCulture) + " credits.");
            int slot = shop!.FirstFreeSlot(_rules.MaxItems);
            if (slot < 0)
                return Refuse(player, PlayerShopResult.ShopFull, "This is your shop (max " + _rules.MaxItems + " items)!");

            Container page = player.Inventory.Inventory;
            if (!page.Content.TryGetValue(inventorySlot, out Item? item) || !IsSellable(player, item))
                return Refuse(player, PlayerShopResult.ItemRefused, "Only tradeable items from your inventory can be sold in your shop, not bags, temporary items or mission keys.");

            var listing = new PlayerShopListing(item, slot, price) { Pending = true };
            var shopContainer = new Identity { Type = IdentityType.PlayerShopInventory, Instance = shop.ShopId };
            PlayerShopWriteToken token = shop.Track(player, () => listing.Pending = false);
            bool committed = _inventory.TryCommit(player,
                [new InventoryRowChange(item, shopContainer, slot, item.StackCount)],
                () => page.Content.TryGetValue(inventorySlot, out Item? current) && ReferenceEquals(current, item)
                    && IsSellable(player, item) && shop.IsSlotFree(slot),
                () =>
                {
                    page.Content.Remove(inventorySlot);
                    shop.AddListing(listing);
                    player.Session?.Send(new CharacterActionMessage
                    {
                        Identity = player.Identity,
                        Action = CharacterActionType.DeleteItem,
                        Target = new Identity { Type = IdentityType.Inventory, Instance = inventorySlot }
                    });
                },
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Stock, shop.ShopId, shop.OwnerId, shop.Account)
                {
                    ItemInstanceId = item.InstanceId, Price = price, MaxItems = _rules.MaxItems
                },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.ItemRefused, "That item can no longer be sold here.");

            ModuleHooks.ItemMoved(player, item, ModuleHooks.Place(ItemPlaceKind.Inventory), ModuleHooks.Place(ItemPlaceKind.Shop, terminal.Identity));
            Audit("stock", player, shop, item.InstanceId, price);
            return PlayerShopResult.Done;
        }

        PlayerShopResult SetPrice(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int slot, int itemInstance, int price)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (!IsPrice(price))
                return Refuse(player, PlayerShopResult.BadPrice, "A price is 1 to " + TradeRules.MaxCash.ToString("N0", CultureInfo.InvariantCulture) + " credits.");
            if (!shop!.TryGetListing(slot, itemInstance, out PlayerShopListing listing) || listing.Pending)
                return Refuse(player, PlayerShopResult.Changed, "That item is still being changed; try again in a moment.");
            if (IsShortLived(listing.Item))
                return Refuse(player, PlayerShopResult.ItemRefused, "That item can no longer be sold; take it back.");
            int old = listing.Price;
            if (old == price)
                return PlayerShopResult.Done;

            PlayerShopWriteToken token = shop.Track(player, () => listing.Pending = false);
            bool committed = _inventory.TryCommit(player, [],
                () => shop.TryGetListing(slot, itemInstance, out PlayerShopListing current) && ReferenceEquals(current, listing) && !listing.Pending,
                () =>
                {
                    listing.Price = price;
                    listing.Pending = true;
                },
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Price, shop.ShopId, shop.OwnerId, shop.Account)
                {
                    ItemInstanceId = itemInstance, Price = price, ExpectedPrice = old
                },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.Changed, "That item is still being changed; try again in a moment.");
            Audit("price", player, shop, itemInstance, price);
            return PlayerShopResult.Done;
        }

        PlayerShopResult Unstock(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int slot, int itemInstance)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (!shop!.TryGetListing(slot, itemInstance, out PlayerShopListing listing) || listing.Pending)
                return Refuse(player, PlayerShopResult.Changed, "That item is still being changed; try again in a moment.");
            Container page = player.Inventory.Inventory;
            int free = page.FindFreeSlot();
            if (free < 0)
                return Refuse(player, PlayerShopResult.NoRoom, "You have no room in your inventory.");
            Item item = listing.Item;
            if (TradeRules.IsUnique(item) && TradeRules.WouldDuplicateUnique(player, item.LowId, item.HighId))
                return Refuse(player, PlayerShopResult.UniqueHeld, "You already have one of those.");

            var shopContainer = new Identity { Type = IdentityType.PlayerShopInventory, Instance = shop.ShopId };
            PlayerShopWriteToken token = shop.Track(player, () => shop.ReleaseSlot(slot));
            bool committed = _inventory.TryCommit(player,
                [new InventoryRowChange(item, page.Identity, free, item.StackCount)],
                () => shop.TryGetListing(slot, itemInstance, out PlayerShopListing current) && ReferenceEquals(current, listing)
                    && !listing.Pending && !page.Content.ContainsKey(free),
                () =>
                {
                    shop.RemoveListingKeepingSlot(listing);
                    if (!page.Add(free, item))
                        throw new InvalidOperationException("Reserved inventory slot changed.");
                    SendGrant(player, item);
                },
                expectedSources: [item.ToRecord(shopContainer, slot, item.StackCount)],
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Unstock, shop.ShopId, shop.OwnerId, shop.Account) { ItemInstanceId = itemInstance },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.Changed, "That item is still being changed; try again in a moment.");
            ModuleHooks.ItemMoved(player, item, ModuleHooks.Place(ItemPlaceKind.Shop, terminal.Identity), ModuleHooks.Place(ItemPlaceKind.Inventory));
            Audit("unstock", player, shop, itemInstance, listing.Price);
            return PlayerShopResult.Done;
        }

        PlayerShopResult Buy(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int slot, int itemInstance, int shownPrice)
        {
            if (Usable(player, shop) is PlayerShopResult refused)
                return refused;
            // The lapse was stored just now, by the settle this action began with.
            if (shop!.IsLapsed)
                return Refuse(player, PlayerShopResult.Busy, "The shop is closing for unpaid rent.");
            if (Owns(player, shop))
                return Refuse(player, PlayerShopResult.NotOwner, "You cannot buy from your own account's shop; take the item back instead.");
            if (!shop.TryGetListing(slot, itemInstance, out PlayerShopListing listing) || listing.Pending || listing.Price != shownPrice)
                return Refuse(player, PlayerShopResult.Changed, "The shop was altered by the owner. Trade aborted.");
            // Stocked before such items were refused: only its owner may take it back.
            if (IsShortLived(listing.Item))
                return Refuse(player, PlayerShopResult.ItemRefused, "That item can no longer be sold.");
            int price = listing.Price;
            if (Cash(player) < price)
                return Refuse(player, PlayerShopResult.NotEnoughCredits, "You do not have enough credits.");
            if (shop.Balance + shop.PendingSales + price > TradeRules.MaxCash)
                return Refuse(player, PlayerShopResult.CreditLimit, "This shop cannot take any more credits until its owner withdraws some.");
            Container page = player.Inventory.Inventory;
            int free = page.FindFreeSlot();
            if (free < 0)
                return Refuse(player, PlayerShopResult.NoRoom, "You have no room in your inventory.");
            Item item = listing.Item;
            if (TradeRules.IsUnique(item) && TradeRules.WouldDuplicateUnique(player, item.LowId, item.HighId))
                return Refuse(player, PlayerShopResult.UniqueHeld, "You already have one of those.");

            var shopContainer = new Identity { Type = IdentityType.PlayerShopInventory, Instance = shop.ShopId };
            var sale = new PlayerShopSaleRecord(shop.ShopId, shop.OwnerId, player.Identity.Instance, BuyerName(player), item.LowId, item.HighId,
                item.Quality, item.StackCount, price, Now);
            PlayerShopWriteToken token = shop.Track(player, () =>
            {
                shop.PendingSales -= price;
                shop.Balance += price;
                shop.ReleaseSlot(slot);
                shop.AddSale(sale, _rules.SalesHistory);
                SaleStored(shop);
            });
            bool committed = _inventory.TryCommit(player,
                [new InventoryRowChange(item, page.Identity, free, item.StackCount)],
                () => shop.TryGetListing(slot, itemInstance, out PlayerShopListing current) && ReferenceEquals(current, listing)
                    && !listing.Pending && listing.Price == price && Cash(player) >= price && !page.Content.ContainsKey(free),
                () =>
                {
                    shop.RemoveListingKeepingSlot(listing);
                    shop.PendingSales += price;
                    if (!page.Add(free, item))
                        throw new InvalidOperationException("Reserved inventory slot changed.");
                    SetCash(player, Cash(player) - price, terminal);
                    SendGrant(player, item);
                },
                [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = Cash(player) - price }],
                [item.ToRecord(shopContainer, slot, item.StackCount)],
                new PlayerShopWrite(PlayerShopWriteKind.Sale, shop.ShopId, shop.OwnerId, shop.Account)
                {
                    ItemInstanceId = itemInstance, ExpectedPrice = price, MaxBalance = TradeRules.MaxCash, Sale = sale,
                    SalesKept = _rules.SalesHistory
                },
                token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.Changed, "The shop was altered by the owner. Trade aborted.");

            player.FlushDirtyStats();
            ModuleHooks.ItemMoved(player, item, ModuleHooks.Place(ItemPlaceKind.Shop, terminal.Identity), ModuleHooks.Place(ItemPlaceKind.Inventory));
            Audit("sale", player, shop, itemInstance, price);
            return PlayerShopResult.Done;
        }

        PlayerShopResult Withdraw(Player player, PlayerShopTerminal terminal, PlayerShop? shop, int requested)
        {
            if (OwnedUsable(player, shop) is PlayerShopResult refused)
                return refused;
            if (requested < 0)
                return Refuse(player, PlayerShopResult.BadPrice, "Withdraw a positive number of credits.");
            long amount = requested == 0 ? shop!.Balance : requested;
            if (amount <= 0 || amount > shop!.Balance)
                return Refuse(player, PlayerShopResult.NotEnoughCredits,
                    "The shop balance is " + shop!.Balance.ToString("N0", CultureInfo.InvariantCulture) + " credits.");
            if (Cash(player) + amount > TradeRules.MaxCash)
                return Refuse(player, PlayerShopResult.CreditLimit, "You cannot hold that many credits.");

            int take = (int)amount;
            PlayerShopWriteToken token = shop.Track(player, () => { });
            bool committed = _inventory.TryCommit(player, [],
                () => shop.Balance >= take && (long)Cash(player) + take <= TradeRules.MaxCash,
                () =>
                {
                    shop.Balance -= take;
                    SetCash(player, Cash(player) + take, terminal);
                },
                [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = Cash(player) + take }],
                playerShop: new PlayerShopWrite(PlayerShopWriteKind.Withdraw, shop.ShopId, shop.OwnerId, shop.Account) { Amount = take },
                stored: token.MarkStored);
            if (!committed)
                return NotCommitted(player, shop, token, PlayerShopResult.Changed, "The shop's balance changed; look again.");
            player.FlushDirtyStats();
            Audit("withdraw", player, shop, 0, take);
            return PlayerShopResult.Done;
        }

        /// <summary>Gates every action on a rented shop: it exists, is set up, is not being given up, and is not locked.</summary>
        PlayerShopResult? Usable(Player player, PlayerShop? shop)
        {
            if (shop == null || shop.Closing)
                return Refuse(player, PlayerShopResult.NotAvailable, "Nobody rents this shop terminal.");
            if (shop.Locked)
                return Refuse(player, PlayerShopResult.Locked,
                    "This shopping booth has been locked down and can not be used until it has been unlocked or reset. Please try another booth.");
            if (shop.Opening || shop.AwaitsStorage)
                return Refuse(player, PlayerShopResult.Busy, "The shop is still being set up; try again in a moment.");
            if (shop.Lapsing)
                return Refuse(player, PlayerShopResult.Busy, "The shop is closing for unpaid rent.");
            if (shop.PendingWriteCount >= MaxPendingWrites)
                return Refuse(player, PlayerShopResult.Busy, "The shop is busy; try again in a moment.");
            return null;
        }

        PlayerShopResult? OwnedUsable(Player player, PlayerShop? shop)
        {
            if (Usable(player, shop) is PlayerShopResult refused)
                return refused;
            if (!Owns(player, shop!))
                return Refuse(player, PlayerShopResult.NotOwner, "Only the shop's owner can do that.");
            return null;
        }

        /// <summary>
        /// A commit that did not go through. When the player was quarantined (its apply threw after memory changed), the
        /// shop's memory may no longer match storage: it locks until the next start reads it.
        /// </summary>
        PlayerShopResult NotCommitted(Player player, PlayerShop shop, PlayerShopWriteToken token, PlayerShopResult result, string text)
        {
            shop.Untrack(token);
            if (player.IsPersistenceQuarantined)
            {
                Lock(shop, "an action's apply failed for character " + player.Identity.Instance);
                return PlayerShopResult.Locked;
            }
            return Refuse(player, result, text);
        }

        /// <summary>
        /// Who may act at a terminal: in play on its playfield, within reach, meeting its use requirements, alive, with a
        /// loaded inventory that is not quarantined, and not holding a trade or shop window open.
        /// </summary>
        bool CanAct(Player player, PlayerShopTerminal terminal)
            => player.Session?.State == SessionState.InPlay && !player.IsDead && !player.IsPersistenceQuarantined
                && player.Inventory.IsHydrated && player.Identity.Instance > 0
                && terminal.CanBeginUse(player) && !_trades.TryGetSession(player, out _);

        /// <summary>
        /// An item the owner may put up for sale: a loose main-inventory item with a stored or storable instance, not
        /// NoDrop, not a bag (a container's contents would go with it), not locked for a move, trade or use, and not one
        /// that ceases to exist on its own (<see cref="IsShortLived"/>).
        /// </summary>
        static bool IsSellable(Player player, Item item)
            => item.InstanceId > 0 && item.StackCount > 0 && !item.Locked && !player.Inventory.IsLockedForTransfer(item)
                && !InventoryMoveService.IsBagItem(item) && !TradeRules.IsNoDrop(item) && !IsShortLived(item);

        /// <summary>
        /// A temporary item, or a mission key (retired with its mission, wherever its row is): a shop would go on selling
        /// what is gone, and storage refusing that sale disconnects the buyer.
        /// </summary>
        static bool IsShortLived(Item item)
            => item.ExpiresAtUtc != null || TradeRules.IsMissionKey(item);

        static bool IsPrice(int price) => price > 0 && price <= TradeRules.MaxCash;

        /// <summary>
        /// 1 to <paramref name="maxLength"/> printable ASCII characters, not only spaces, no angle brackets and no "~&amp;" client text reference: other
        /// players' clients show the name, and the client reads markup (&lt;font&gt;) in text it shows.
        /// </summary>
        internal static bool IsShowableName(string? name, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > maxLength
                || name.Contains("~&", StringComparison.Ordinal))
                return false;
            foreach (char c in name)
            {
                if (c is < ' ' or > '~' or '<' or '>')
                    return false;
            }
            return true;
        }

        /// <summary>Config/NameFilter.json, the same filter character and pet names pass (hot-reloaded on edit).</summary>
        bool IsAllowedName(string name) => AORebirth.Core.Text.NameFilter.For(_gameData.RootPath).IsAllowed(name);

        string DefaultName(Player player)
        {
            string name = (player.Name ?? "A") + "'s Shop";
            name = IsShowableName(name, int.MaxValue) ? name : "Player Shop";
            name = name.Length <= _rules.MaxNameLength ? name : name[.._rules.MaxNameLength].TrimEnd();
            return IsAllowedName(name) ? name : "Player Shop";
        }

        PlayerShop? Find(PlayerShopTerminal terminal)
            => terminal.Playfield != null && TryGetShop(terminal.Playfield.Identity.Instance, terminal.Identity.Instance, out PlayerShop shop)
                ? shop
                : null;

        static bool TryGetTerminal(ZoneEngine_New.Core.Playfield.Playfield playfield, int instance, out PlayerShopTerminal terminal)
        {
            terminal = null!;
            return playfield.GetService<DynelRegistry>() is DynelRegistry registry
                && registry.TryGet(new Identity { Type = PlayerShopTerminal.TerminalType, Instance = instance }, out Dynel? dynel)
                && (terminal = (dynel as PlayerShopTerminal)!) != null;
        }

        static int Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);

        static void SetCash(Player player, int cash, PlayerShopTerminal terminal)
        {
            using (StatChangeScope.Begin(StatChangeReason.Shop, ModuleHooks.SourceOf(terminal)))
                player.Stats.Set(CharacterStat.Cash, TradeRules.ClampCash(cash), StatDetail.Base, dirty: true);
        }

        /// <summary>The item appeared in the player's main inventory: the client places it in its first free slot.</summary>
        static void SendGrant(Player player, Item item)
            => player.Session?.Send(new AddTemplateMessage
            {
                Identity = player.Identity,
                HighId = item.HighId,
                LowId = item.LowId,
                Quality = item.Quality,
                Count = item.StackCount
            });

        static PlayerShopResult Refuse(Player player, PlayerShopResult result, string text)
        {
            RequirementFeedback.SendText(player, text);
            return result;
        }

        static void Reply(Player player, PlayerShopTerminal terminal, PlayerShopAction action, PlayerShopResult result)
            => player.Session?.Send(new PlayerShopResultMessage
            {
                Identity = player.Identity,
                Terminal = terminal.Identity,
                Action = action,
                Result = result
            });

        /// <summary>After a tick changed the shop: its viewers at its booth (or, lapsed, at the free booth it is attended at).</summary>
        void RefreshShop(ZoneEngine_New.Core.Playfield.Playfield playfield, PlayerShop shop)
        {
            if (shop.IsLapsed)
            {
                if (shop.AttendedTerminal is PlayerShopTerminal attended && ReferenceEquals(attended.Playfield, playfield))
                    Refresh(attended, shop);
            }
            else if (shop.PlayfieldId == playfield.Identity.Instance && TryGetTerminal(playfield, shop.TerminalInstance, out PlayerShopTerminal terminal))
                Refresh(terminal, shop);
        }

        /// <summary>Every viewer still at the terminal gets the shop as it stands now; the others stop getting it.</summary>
        void Refresh(PlayerShopTerminal terminal, PlayerShop shop)
        {
            shop.PruneViewers(viewer => viewer.Session == null || !ReferenceEquals(viewer.Playfield, terminal.Playfield)
                || !viewer.SpeaksExtendedMessages || terminal.GetEdgeDistanceTo(viewer) > ViewRange);
            foreach (Player viewer in shop.Viewers)
                SendView(viewer, terminal, shop);
        }

        void SendView(Player viewer, PlayerShopTerminal terminal, PlayerShop? shop)
        {
            if (viewer.Session == null)
                return;
            bool owner = shop != null && Owns(viewer, shop);
            if (shop != null && shop.IsLapsed && !owner)
                shop = null;
            PlayerShopState state = shop == null || shop.Closing ? PlayerShopState.ForRent
                : shop.Locked ? PlayerShopState.Locked
                : shop.IsLapsed ? PlayerShopState.Lapsed
                : owner ? PlayerShopState.Owner
                : PlayerShopState.Customer;
            var items = new List<PlayerShopViewItem>();
            if (shop != null && state is PlayerShopState.Owner or PlayerShopState.Customer or PlayerShopState.Lapsed && (owner || !shop.Opening))
            {
                foreach (PlayerShopListing listing in shop.Listings.Values)
                {
                    if (!owner && listing.Pending)
                        continue;
                    Item item = listing.Item;
                    items.Add(new PlayerShopViewItem(listing.Slot, item.InstanceId, item.LowId, item.HighId, item.Quality, item.StackCount,
                        listing.Price, owner && listing.Pending ? PlayerShopViewItem.PendingFlag : 0));
                }
            }
            bool shown = state is PlayerShopState.Owner or PlayerShopState.Customer or PlayerShopState.Locked or PlayerShopState.Lapsed;
            viewer.Session.Send(new PlayerShopViewMessage
            {
                Identity = viewer.Identity,
                Terminal = terminal.Identity,
                State = state,
                RentCost = _rules.RentCost,
                MaxItemCount = _rules.MaxItems,
                MaxNameLength = _rules.MaxNameLength,
                Balance = owner && shop != null ? (int)Math.Min(shop.Balance, int.MaxValue) : 0,
                OwnerId = shown ? shop!.OwnerId : 0,
                ShopName = shown ? shop!.Name : string.Empty,
                OwnerName = shown ? shop!.OwnerName : string.Empty,
                Items = items
            });
            if (owner && shown && state != PlayerShopState.Locked)
                SendRent(viewer, terminal, shop!);
        }

        void SendRent(Player viewer, PlayerShopTerminal terminal, PlayerShop shop)
            => viewer.Session?.Send(new PlayerShopRentMessage
            {
                Identity = viewer.Identity,
                Terminal = terminal.Identity,
                Rent = _rules.RentCost,
                PeriodSeconds = PeriodSeconds,
                PaidSeconds = shop.IsLapsed ? 0 : (int)Math.Clamp(shop.PaidUntil - Now, 0, int.MaxValue),
                MaxPaidSeconds = MaxPaidSeconds,
                Lapsed = shop.IsLapsed
            });

        /// <summary>A terminal's label changed: everyone on its playfield whose client reads it is told.</summary>
        void BroadcastName(PlayerShopTerminal terminal, string name, string ownerName)
        {
            if (terminal.Playfield?.GetService<DynelRegistry>() is not DynelRegistry registry)
                return;
            lock (_players)
            {
                _players.Clear();
                registry.CopyPlayers(_players);
                foreach (Player player in _players)
                {
                    if (player.SpeaksExtendedMessages)
                        player.Session?.Send(NameMessage(player, terminal.Identity.Instance, name, ownerName));
                }
                _players.Clear();
            }
        }

        static PlayerShopNameMessage NameMessage(Player player, int terminalInstance, string name, string ownerName) => new()
        {
            Identity = player.Identity,
            Terminal = new Identity { Type = PlayerShopTerminal.TerminalType, Instance = terminalInstance },
            ShopName = name,
            OwnerName = ownerName
        };

        // ------------------------------------------------------------------------------------------------ sales

        /// <summary>The buyer's name as a sale row keeps it (player_shop_sales.BuyerName holds 32).</summary>
        static string BuyerName(Player player)
        {
            string name = player.Name ?? string.Empty;
            return name.Length <= 32 ? name : name[..32];
        }

        /// <summary>
        /// The owner's history page: their shop's kept sales, newest first, from <paramref name="offset"/>, served from
        /// memory. Only the owner, at their open shop's booth or at the free booth their lapsed shop is shown at.
        /// </summary>
        PlayerShopResult SendHistory(Player player, PlayerShopTerminal terminal, int offset)
        {
            if (!CanAct(player, terminal))
                return PlayerShopResult.CannotUse;
            PlayerShop? shop = Find(terminal);
            if (shop == null && LapsedOf(player) is PlayerShop lapsed)
            {
                if (!Attend(lapsed, terminal))
                    return Refuse(player, PlayerShopResult.Busy, "Your shop is still being changed; try again in a moment.");
                shop = lapsed;
            }
            if (shop == null)
                return Refuse(player, PlayerShopResult.NotAvailable, "Nobody rents this shop terminal.");
            if (!Owns(player, shop))
                return Refuse(player, PlayerShopResult.NotOwner, "Only the shop's owner can see what it sold.");
            long tick = Environment.TickCount64;
            int id = player.Identity.Instance;
            if (_lastHistory.TryGetValue(id, out long last) && tick - last < HistoryIntervalMs)
                return PlayerShopResult.Busy;
            _lastHistory[id] = tick;

            IReadOnlyList<PlayerShopSaleRecord> sales = shop.Sales;
            int start = Math.Clamp(offset, 0, sales.Count);
            var page = new List<PlayerShopSale>(Math.Min(HistoryPageSize, sales.Count - start));
            for (int i = start; i < sales.Count && page.Count < HistoryPageSize; i++)
            {
                PlayerShopSaleRecord sale = sales[i];
                page.Add(new PlayerShopSale((int)Math.Clamp(sale.SoldAt, 0, int.MaxValue), sale.BuyerName, sale.LowId, sale.HighId, sale.Quality,
                    sale.StackCount, sale.Price));
            }
            player.Session?.Send(new PlayerShopHistoryMessage
            {
                Identity = player.Identity,
                Terminal = terminal.Identity,
                Offset = start,
                Total = sales.Count,
                Kept = _rules.SalesHistory,
                Sales = page
            });
            return PlayerShopResult.Done;
        }

        /// <summary>
        /// A sale of the shop stored: a character of its account on this instance is told; else World sends it to the
        /// instance the renting character is on (a character of the account elsewhere is told when it next registers).
        /// </summary>
        void SaleStored(PlayerShop shop)
        {
            if (FindOwnerOnline(shop) != null)
                Announce(shop, login: false);
            else if (_commands != null)
                _ = _commands.ToCharacterAsync(shop.OwnerId, SoldCommand, shop.ShopId.ToString(CultureInfo.InvariantCulture));
        }

        void OnSoldElsewhere(AORebirth.World.Contracts.V1.InstanceCommand command)
        {
            if (command.Arguments.Count == 1 && int.TryParse(command.Arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                && id > 0 && _byId.TryGetValue(id, out PlayerShop? shop))
                Announce(shop, login: false);
        }

        /// <summary>Login, reconnect or arrival from another instance: what their shop sold while nobody could tell them.</summary>
        internal void OnPlayerRegistered(Player player)
        {
            if (player.Identity.Instance > 0 && ShopOf(player) is PlayerShop shop)
                Announce(shop, login: true);
        }

        /// <summary>A character of the shop's account in play on this instance (for a shop from before accounts, its renter), or null.</summary>
        Player? FindOwnerOnline(PlayerShop shop)
        {
            if (shop.IsCharacterOnly)
                return FindOnline(shop.OwnerId);
            foreach (Player player in OnlinePlayers())
            {
                if (player.Session != null && string.Equals(player.Session.AccountName, shop.Account, StringComparison.OrdinalIgnoreCase)
                    && FindOnline(player.Identity.Instance) == player)
                    return player;
            }
            return null;
        }

        /// <summary>
        /// Claims the shop's unannounced sales off the tick and prints them on the tick of a character of its account here.
        /// One claim per shop at a time; one asked for meanwhile runs once after it (a burst of sales is one claim, or two).
        /// </summary>
        void Announce(PlayerShop shop, bool login)
        {
            if (FindOwnerOnline(shop) == null)
                return;
            while (!_claims.TryAdd(shop.ShopId, 1))
            {
                if (_claims.TryUpdate(shop.ShopId, 2, 1) || (_claims.TryGetValue(shop.ShopId, out int state) && state == 2))
                    return;
            }
            Background(() => Claim(shop, login));
        }

        void Claim(PlayerShop shop, bool login)
        {
            while (true)
            {
                try
                {
                    if (FindOwnerOnline(shop) is Player owner)
                    {
                        IReadOnlyList<PlayerShopSaleRecord> sales = _repository.ClaimUnnotifiedSales(shop.ShopId, _rules.SalesHistory);
                        if (sales.Count > 0)
                        {
                            string[] lines = Notice(shop, sales, login);
                            Dispatch(owner, () =>
                            {
                                foreach (string line in lines)
                                    RequirementFeedback.SendText(owner, line);
                            });
                        }
                    }
                }
                catch (Exception exception)
                {
                    // Unclaimed rows stay unannounced: the next sale or login tells them.
                    _logger.Error(exception, "Player shop sales could not be claimed shop=" + shop.ShopId);
                }
                if (_claims.TryRemove(new KeyValuePair<int, int>(shop.ShopId, 1)))
                    return;
                _claims[shop.ShopId] = 1;
                login = false;
            }
        }

        /// <summary>
        /// The chat lines telling an owner what sold, oldest first: each sale when there are few, else the total, the
        /// newest few and a pointer to the history at the booth.
        /// </summary>
        internal string[] Notice(PlayerShop shop, IReadOnlyList<PlayerShopSaleRecord> sales, bool login)
        {
            string prefix = login ? "While you were away, your shop" : "Your shop";
            if (shop.Name.Length > 0)
                prefix += " \"" + shop.Name + "\"";
            if (sales.Count == 1)
                return [prefix + " sold " + Describe(sales[0]) + "."];

            long total = sales.Sum(sale => (long)sale.Price);
            var lines = new List<string>(NoticeLines + 2)
            {
                prefix + " sold " + sales.Count.ToString(CultureInfo.InvariantCulture) + " items for "
                    + total.ToString("N0", CultureInfo.InvariantCulture) + " credits:"
            };
            int first = Math.Max(0, sales.Count - NoticeLines);
            for (int i = first; i < sales.Count; i++)
                lines.Add("- " + Describe(sales[i]));
            if (first > 0)
                lines.Add("...and " + first.ToString(CultureInfo.InvariantCulture) + " more. The shop's booth shows its sales history.");
            return lines.ToArray();
        }

        /// <summary>"3x Item Name (QL 100) to Buyer for 1,000 credits".</summary>
        string Describe(PlayerShopSaleRecord sale)
        {
            string name = ItemBuilder.NameAt(_templates, sale.LowId, sale.HighId, sale.Quality);
            if (string.IsNullOrWhiteSpace(name))
                name = "an item";
            string count = sale.StackCount > 1 ? sale.StackCount.ToString(CultureInfo.InvariantCulture) + "x " : string.Empty;
            string buyer = sale.BuyerName.Length > 0 ? sale.BuyerName : "someone";
            return count + name + " (QL " + sale.Quality.ToString(CultureInfo.InvariantCulture) + ") to " + buyer + " for "
                + sale.Price.ToString("N0", CultureInfo.InvariantCulture) + " credits";
        }

        void DispatchOnTick(Player player, Action action)
        {
            if (player.Playfield is not ZoneEngine_New.Core.Playfield.Playfield playfield)
                return;
            playfield.DispatchPlayerProjection(player, () =>
            {
                if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null || FindOnline(player.Identity.Instance) != player)
                    return;
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Player shop sale notice failed char=" + player.Identity.Instance);
                }
            });
        }

        // ------------------------------------------------------------------------------------------------ market search

        /// <summary>Open, set up, not locked and not closing or lapsing: its listings show in a market search.</summary>
        static bool Searchable(PlayerShop shop)
            => !shop.IsLapsed && !shop.Lapsing && !shop.Opening && !shop.Closing && !shop.Locked && !shop.AwaitsStorage;

        /// <summary>
        /// On the shop's own tick, when it changed: what a market search sees of it, a fresh array (searches on other
        /// playfields read the old one meanwhile). Listings whose last change is not stored yet are left out.
        /// </summary>
        void Publish(PlayerShop shop)
        {
            if (shop.PublishedVersion == shop.Version)
                return;
            shop.PublishedVersion = shop.Version;
            if (!Searchable(shop))
            {
                shop.Published = [];
                return;
            }
            var published = new List<PlayerMarketListing>(shop.Count);
            PlayerMarketWord[] shopWords = [.. PlayerMarketText.Split(shop.Name), .. PlayerMarketText.Split(shop.OwnerName)];
            foreach (PlayerShopListing listing in shop.Listings.Values)
            {
                if (listing.Pending)
                    continue;
                Item item = listing.Item;
                string name = string.Empty;
                int itemClass = 0;
                if (_templates.TryGet(item.LowId, out ItemTemplate template))
                {
                    name = ItemBuilder.NameAt(_templates, item.LowId, item.HighId, item.Quality);
                    itemClass = PlayerMarketTerminal.SearchClass(template.Stats.GetValueOrDefault(CharacterStat.ItemClass), name);
                }
                published.Add(new PlayerMarketListing(shop.ShopId, shop.Name, shop.OwnerName, item.LowId, item.HighId, item.Quality,
                    item.StackCount, listing.Price, name, itemClass, PlayerMarketText.Names(name, shop.Name, shop.OwnerName),
                    [.. PlayerMarketText.Split(name), .. shopWords]));
            }
            shop.Published = published.ToArray();
        }

        /// <summary>A Market Terminal was used: opens the market search on a client that reads it.</summary>
        public void OpenMarket(Player player, PlayerMarketTerminal terminal)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(terminal);
            if (!player.SpeaksExtendedMessages)
            {
                RequirementFeedback.SendText(player, "The market search needs the Lost Eden client.");
                return;
            }
            if (MarketRefusal(player, terminal) is PlayerMarketResult refused)
            {
                ReplyMarket(player, terminal, PlayerMarketAction.Search, refused);
                return;
            }
            player.Session?.Send(new PlayerMarketOpenMessage
            {
                Identity = player.Identity,
                Terminal = terminal.Identity,
                PageSize = PlayerMarketResultsMessage.MaxEntries,
                MaxTextLength = MaxSearchText
            });
        }

        /// <summary>
        /// A market search (<see cref="PlayerMarketSearchMessage"/>), on the player's tick: every open shop's items that pass
        /// the item class, QL and price filters and whose item, shop or owner name matches the text, fuzzily
        /// (<see cref="PlayerMarketText"/>): closest matches first, then by item name and cheapest, one page from the offset.
        /// </summary>
        public void Search(Player player, PlayerMarketSearchMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (!TryGetMarketTerminal(player, message.Terminal, out PlayerMarketTerminal terminal))
                return;
            if (MarketRefusal(player, terminal) is PlayerMarketResult refused)
            {
                ReplyMarket(player, terminal, PlayerMarketAction.Search, refused);
                return;
            }
            string text = (message.Text ?? string.Empty).Trim();
            if (text.Length > MaxSearchText || (text.Length > 0 && !IsShowableName(text, MaxSearchText)))
            {
                ReplyMarket(player, terminal, PlayerMarketAction.Search,
                    RefuseMarket(player, PlayerMarketResult.BadText, "Search for up to " + MaxSearchText + " letters, digits, spaces or punctuation."));
                return;
            }
            long tick = Environment.TickCount64;
            int id = player.Identity.Instance;
            if (_lastSearch.TryGetValue(id, out long last) && tick - last < SearchIntervalMs)
            {
                ReplyMarket(player, terminal, PlayerMarketAction.Search, RefuseMarket(player, PlayerMarketResult.CannotUse, "Not so fast; search again in a moment."));
                return;
            }
            _lastSearch[id] = tick;

            // Negative limits read as none; a highest of 0 is no upper limit.
            int itemClass = message.ItemClass < 0 ? PlayerMarketSearchMessage.AnyItemClass : message.ItemClass;
            int minQuality = Math.Max(0, message.MinQuality);
            int maxQuality = message.MaxQuality > 0 ? message.MaxQuality : int.MaxValue;
            int minPrice = Math.Max(0, message.MinPrice);
            int maxPrice = message.MaxPrice > 0 ? message.MaxPrice : int.MaxValue;
            string lowered = text.ToLowerInvariant();
            PlayerMarketWord[] query = PlayerMarketText.Split(text);
            var matches = new List<(PlayerMarketListing Listing, int Rank)>();
            foreach (ConcurrentDictionary<int, PlayerShop> terminals in _byPlayfield.Values)
            {
                foreach (PlayerShop shop in terminals.Values)
                {
                    foreach (PlayerMarketListing listing in shop.Published)
                    {
                        if ((itemClass != PlayerMarketSearchMessage.AnyItemClass && listing.ItemClass != itemClass)
                            || listing.Quality < minQuality || listing.Quality > maxQuality
                            || listing.Price < minPrice || listing.Price > maxPrice)
                            continue;
                        int rank = text.Length == 0 ? PlayerMarketText.Exact : PlayerMarketText.Rank(lowered, query, listing);
                        if (rank != PlayerMarketText.None)
                            matches.Add((listing, rank));
                    }
                }
            }
            // Closer matches first (the text as typed, then by the words' match cost), each by item name and cheapest.
            matches.Sort(static (x, y) =>
            {
                int byRank = x.Rank.CompareTo(y.Rank);
                if (byRank != 0)
                    return byRank;
                PlayerMarketListing a = x.Listing, b = y.Listing;
                int byName = string.Compare(a.ItemName, b.ItemName, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                    return byName;
                int byPrice = a.Price.CompareTo(b.Price);
                return byPrice != 0 ? byPrice : a.ShopId.CompareTo(b.ShopId);
            });
            int offset = Math.Clamp(message.Offset, 0, matches.Count);
            var entries = new List<PlayerMarketEntry>(Math.Min(PlayerMarketResultsMessage.MaxEntries, matches.Count - offset));
            for (int i = offset; i < matches.Count && entries.Count < PlayerMarketResultsMessage.MaxEntries; i++)
            {
                PlayerMarketListing match = matches[i].Listing;
                entries.Add(new PlayerMarketEntry(match.ShopId, match.ShopName, match.OwnerName, match.LowId, match.HighId, match.Quality,
                    match.Count, match.Price));
            }
            player.Session?.Send(new PlayerMarketResultsMessage
            {
                Identity = player.Identity,
                Terminal = terminal.Identity,
                Text = text,
                Offset = offset,
                Total = matches.Count,
                Entries = entries
            });
        }

        /// <summary>
        /// A travel to a shop (<see cref="PlayerMarketTravelMessage"/>), on the player's tick: they go to the market copy
        /// that holds it, landing at the market's entrance door, and walking out of that door brings them back in front
        /// of this terminal (the way back is the terminal's playfield and instance). From a terminal inside a market copy
        /// the way back stays the one they came into the market by (<see cref="PlayerMarkets.TravelWayBack"/>).
        /// The answer to a travel that went names the shop's terminal in that copy.
        /// </summary>
        public void Travel(Player player, PlayerMarketTravelMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (!TryGetMarketTerminal(player, message.Terminal, out PlayerMarketTerminal terminal))
                return;
            PlayerMarketResult result = TryTravel(player, terminal, message.ShopId);
            Identity shopTerminal = result == PlayerMarketResult.Done && _byId.TryGetValue(message.ShopId, out PlayerShop? shop)
                ? new Identity { Type = PlayerShopTerminal.TerminalType, Instance = shop.TerminalInstance }
                : default;
            ReplyMarket(player, terminal, PlayerMarketAction.Travel, result, shopTerminal);
        }

        PlayerMarketResult TryTravel(Player player, PlayerMarketTerminal terminal, int shopId)
        {
            if (MarketRefusal(player, terminal) is PlayerMarketResult refused)
                return refused;
            if (!_byId.TryGetValue(shopId, out PlayerShop? shop) || !Searchable(shop) || !PlayerMarkets.IsMarketCopy(shop.PlayfieldId))
                return RefuseMarket(player, PlayerMarketResult.ShopGone, "That shop is no longer open.");
            ZoneEngine_New.Core.Playfield.Playfield source = player.Playfield!;
            int copy = shop.PlayfieldId;
            if (copy == source.Identity.Instance)
                return PlayerMarketResult.Done;
            if (!PlayerMarkets.TryGetMarket(_gameData, out PlayerMarkets.Market market)
                || !PortalDoorLandingResolver.TryResolveDoorLanding(_gameData.GetPlayfieldGeometry(market.PlayfieldId), market.EntranceDoor,
                    PortalDoorLandingResolver.ProxyEntryDoorClearance, out AORebirth.Core.Vector.Vector3 landing,
                    out AORebirth.Core.Vector.Quaternion heading))
                return RefuseMarket(player, PlayerMarketResult.Unavailable, "The player market cannot be reached right now.");

            int entrance = market.EntranceDoor;
            (int returnPlayfield, int returnInstance) = PlayerMarkets.TravelWayBack(source.Identity.Instance, terminal.Identity.Instance,
                player.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance), player.Stats.GetOrZero(CharacterStat.ExternalDoorInstance));
            void WriteReturn()
            {
                player.Stats.Set(CharacterStat.ExternalPlayfieldInstance, returnPlayfield, StatDetail.Base, dirty: true);
                player.Stats.Set(CharacterStat.ExternalDoorInstance, returnInstance, StatDetail.Base, dirty: true);
            }

            source.GetService<WorldSimulationAccess>()?.Instance?.ForgetCharacterTriggers(player.Identity.Instance);
            bool queued = source.GetRequiredService<PlayfieldManager>().WithPlayfield(copy, player, arrival =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session)
                    return;
                WriteReturn();
                player.Rotation = heading;
                if (arrival is ACGPlayfield acg)
                    acg.World?.RegisterExitProxyDoor(entrance);
                _logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "Player market travel char={0} from={1} terminal={2:X8} to={3} shop={4} wayBack={5}/{6:X8}",
                    player.Identity.Instance, source.Identity.Instance, terminal.Identity.Instance, copy, shopId, returnPlayfield, returnInstance));
                session.TransferToPlayfield(arrival, landing, heading);
            }, new ZoneEngine_New.Core.World.RemoteArrival(landing, heading, AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport, entrance,
                Prepare: () =>
                {
                    WriteReturn();
                    return true;
                }));
            return queued ? PlayerMarketResult.Done : RefuseMarket(player, PlayerMarketResult.CannotUse, "You are already on your way somewhere.");
        }

        /// <summary>Why the player cannot use the Market Terminal now; null when they can.</summary>
        PlayerMarketResult? MarketRefusal(Player player, PlayerMarketTerminal terminal)
        {
            if (!player.SpeaksExtendedMessages || player.Session?.State != SessionState.InPlay || player.IsDead
                || player.IsPersistenceQuarantined || player.Playfield == null || !ReferenceEquals(player.Playfield, terminal.Playfield)
                || _trades.TryGetSession(player, out _))
                return RefuseMarket(player, PlayerMarketResult.CannotUse, "You cannot use the market terminal right now.");
            if (!terminal.CanBeginUse(player))
                return RefuseMarket(player, PlayerMarketResult.TooFar, "You are too far from the market terminal.");
            return null;
        }

        static bool TryGetMarketTerminal(Player player, Identity identity, out PlayerMarketTerminal terminal)
        {
            terminal = null!;
            return player.Playfield?.GetService<DynelRegistry>() is DynelRegistry registry
                && registry.TryGet(identity, out Dynel? dynel)
                && (terminal = (dynel as PlayerMarketTerminal)!) != null;
        }

        static PlayerMarketResult RefuseMarket(Player player, PlayerMarketResult result, string text)
        {
            RequirementFeedback.SendText(player, text);
            return result;
        }

        /// <summary><paramref name="shopTerminal"/>: for a travel that went, the shop's terminal in its market copy.</summary>
        static void ReplyMarket(Player player, PlayerMarketTerminal terminal, PlayerMarketAction action, PlayerMarketResult result,
            Identity shopTerminal = default)
            => player.Session?.Send(new PlayerMarketResultMessage
            {
                Identity = player.Identity,
                Terminal = terminal.Identity,
                Action = action,
                Result = result,
                ShopTerminal = shopTerminal
            });


        void AuditSystem(string action, PlayerShop shop, long credits)
            => _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Player shop {0} shop={1} owner={2} account={3} playfield={4} terminal={5} credits={6} balance={7} paidUntil={8}",
                action, shop.ShopId, shop.OwnerId, shop.Account, shop.PlayfieldId, shop.TerminalInstance, credits, shop.Balance, shop.PaidUntil));

        void Audit(string action, Player player, PlayerShop shop, int itemInstance, long credits)
            => _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Player shop {0} char={1} shop={2} owner={3} account={4} playfield={5} terminal={6} item={7} credits={8} balance={9}",
                action, player.Identity.Instance, shop.ShopId, shop.OwnerId, shop.Account, shop.PlayfieldId, shop.TerminalInstance, itemInstance,
                credits, shop.Balance));
    }
}
