namespace ZoneEngine_New.Core.PlayerShops
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// One rented player shop, in memory. Only its playfield's tick reads or changes it; a lane writer only marks a
    /// <see cref="PlayerShopWriteToken"/> stored, which the tick then applies (<see cref="PlayerShopService.Tick"/>).
    /// </summary>
    /// <remarks>
    /// Every change is applied here on the tick and stored afterwards in the acting character's lane. A listing whose last
    /// change is not stored yet is <see cref="PlayerShopListing.Pending"/>: nobody may buy, reprice or take it back until
    /// its write is stored. That orders every write of an item across lanes: the owner's stock is stored before any
    /// buyer's sale of it can be queued, and a sale before anything else can touch it. <see cref="Balance"/> counts only
    /// stored sales (and is lowered at once by a withdrawal), so it never exceeds what the database holds.
    /// </remarks>
    public sealed class PlayerShop
    {
        readonly SortedDictionary<int, PlayerShopListing> _listings = new();
        readonly List<PlayerShopWriteToken> _pending = new();
        readonly List<Player> _viewers = new();

        /// <summary>Its most recent stored sales, newest first; only stored sales are ever added.</summary>
        readonly List<PlayerShopSaleRecord> _sales = new();

        /// <summary>
        /// Slots a sale or take-back emptied whose write is not stored yet: the sold item's row still holds the slot in
        /// storage until then, so the slot is not stocked again (another lane's write could land first) and still counts
        /// toward the shop's limit.
        /// </summary>
        readonly HashSet<int> _reserved = new();

        public PlayerShop(int shopId, int playfieldId, int terminalInstance, int ownerId, string ownerName, string name, long balance,
            long paidUntil = 0, string account = "")
        {
            if (shopId <= 0)
                throw new ArgumentOutOfRangeException(nameof(shopId));
            if (ownerId <= 0)
                throw new ArgumentOutOfRangeException(nameof(ownerId));
            if (balance < 0)
                throw new ArgumentOutOfRangeException(nameof(balance));
            ShopId = shopId;
            PlayfieldId = playfieldId;
            TerminalInstance = terminalInstance;
            OwnerId = ownerId;
            OwnerName = ownerName ?? string.Empty;
            Name = name ?? string.Empty;
            Balance = balance;
            PaidUntil = paidUntil;
            Account = account ?? string.Empty;
        }

        public int ShopId { get; }

        /// <summary>The market copy its booth stands in; 0 while it is lapsed.</summary>
        public int PlayfieldId { get; internal set; }

        /// <summary>Its booth; 0 while it is lapsed.</summary>
        public int TerminalInstance { get; internal set; }

        /// <summary>When the rent paid runs out (Unix seconds, whole).</summary>
        public long PaidUntil { get; internal set; }

        /// <summary>Its rent went unpaid: it holds no booth, and its owner may reclaim or reopen it at any free booth.</summary>
        public bool IsLapsed => PlayfieldId == 0;

        /// <summary>Its lapse is being stored: nothing can be done at it, and its booth is not free yet.</summary>
        public bool Lapsing { get; internal set; }

        /// <summary>A lapsed shop: the playfield whose tick settles its writes (where its owner last used a booth for it).</summary>
        internal int AttendedPlayfield { get; set; }

        /// <summary>A lapsed shop: the free booth its owner last used for it, where its viewers are refreshed.</summary>
        internal PlayerShopTerminal? AttendedTerminal { get; set; }

        /// <summary>Moves on with every change a market search could see; the tick republishes when it differs.</summary>
        internal int Version { get; private set; }

        internal int PublishedVersion { get; set; } = -1;

        /// <summary>What a market search sees of it: replaced whole on its tick, read from any thread.</summary>
        internal PlayerMarketListing[] Published { get; set; } = [];

        internal void Touch() => Version++;

        /// <summary>The character that rented it: its label's name, and for a character-only shop the one who runs it.</summary>
        public int OwnerId { get; }

        public string OwnerName { get; }

        /// <summary>
        /// The login account (its username) the shop belongs to: every character of the account runs it, and the account
        /// has one shop. Empty for a shop rented by a character before shops were account-wide: that shop holds no booth
        /// and only its renting character empties and gives it up.
        /// </summary>
        public string Account { get; }

        /// <summary>A shop from before accounts: run by <see cref="OwnerId"/> alone, and only emptied and given up.</summary>
        public bool IsCharacterOnly => Account.Length == 0;

        public string Name { get; internal set; }

        /// <summary>Credits the owner may withdraw: stored sales, less withdrawals already taken.</summary>
        public long Balance { get; internal set; }

        /// <summary>Credits of sales applied but not stored yet; they reach <see cref="Balance"/> once stored.</summary>
        public long PendingSales { get; internal set; }

        /// <summary>The rent is not stored yet: only the owner sees the shop, and nothing can be done at it.</summary>
        public bool Opening { get; internal set; }

        /// <summary>The owner gave it up and that is being stored: nothing can be done at it.</summary>
        public bool Closing { get; internal set; }

        /// <summary>
        /// A write of this shop could not be stored: it stays shut until it is read back from storage
        /// (<see cref="RecoverFromStorage"/>) or, when its rows cannot be read back consistently, until the next start.
        /// </summary>
        public bool Locked { get; internal set; }

        /// <summary>
        /// The shop's memory can no longer be trusted (a write's character was quarantined, so whether the write stored
        /// is known only to storage): once no write is pending, the tick reads the shop back from storage and unlocks it.
        /// Without this a buyer who arranged their own quarantine shut another player's shop until a restart.
        /// </summary>
        public bool RecoverFromStorage { get; internal set; }

        int _readingBack;

        /// <summary>
        /// Not usable yet: it waits to be read back, or is being read back. While a market copy is rebuilt in place its old
        /// and new playfield both tick its shops; one of them reads a shop, and neither uses it until all of it is there.
        /// </summary>
        internal bool AwaitsStorage => RecoverFromStorage || System.Threading.Volatile.Read(ref _readingBack) != 0;

        /// <summary>Claims the read-back for the calling tick; false while another has it, or when none is due.</summary>
        internal bool TryBeginReadBack()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _readingBack, 1, 0) != 0)
                return false;
            // The other playfield may have finished it since the caller looked.
            if (RecoverFromStorage && !HasPendingWrites)
                return true;
            EndReadBack();
            return false;
        }

        internal void EndReadBack() => System.Threading.Volatile.Write(ref _readingBack, 0);

        public IReadOnlyDictionary<int, PlayerShopListing> Listings => _listings;

        public int Count => _listings.Count;

        /// <summary>Writes applied in memory that are not yet known to be stored.</summary>
        public bool HasPendingWrites => _pending.Count > 0;

        /// <summary>How many writes are applied in memory and not yet known to be stored.</summary>
        public int PendingWriteCount => _pending.Count;

        internal IReadOnlyList<Player> Viewers => _viewers;

        /// <summary>Its most recent stored sales, newest first (its owner's sales history).</summary>
        public IReadOnlyList<PlayerShopSaleRecord> Sales => _sales;

        /// <summary>
        /// A stored sale joins the history in order of when it sold (two lanes may store out of order), and the oldest
        /// beyond <paramref name="kept"/> go, as storage prunes them.
        /// </summary>
        internal void AddSale(PlayerShopSaleRecord sale, int kept)
        {
            int at = 0;
            while (at < _sales.Count && _sales[at].SoldAt > sale.SoldAt)
                at++;
            _sales.Insert(at, sale);
            if (_sales.Count > kept)
                _sales.RemoveRange(kept, _sales.Count - kept);
        }

        internal bool TryGetListing(int slot, int itemInstance, out PlayerShopListing listing)
            => _listings.TryGetValue(slot, out listing!) && listing.Item.InstanceId == itemInstance;

        /// <summary>The first slot from 0 up that holds nothing and is not reserved, below <paramref name="maxItems"/>; -1 when full.</summary>
        internal int FirstFreeSlot(int maxItems)
        {
            for (int slot = 0; slot < maxItems; slot++)
            {
                if (IsSlotFree(slot))
                    return slot;
            }
            return -1;
        }

        internal bool IsSlotFree(int slot) => !_listings.ContainsKey(slot) && !_reserved.Contains(slot);

        /// <summary>Removes the listing and holds its slot until <see cref="ReleaseSlot"/> (its write is stored).</summary>
        internal void RemoveListingKeepingSlot(PlayerShopListing listing)
        {
            RemoveListing(listing);
            _reserved.Add(listing.Slot);
        }

        internal void ReleaseSlot(int slot) => _reserved.Remove(slot);

        internal void AddListing(PlayerShopListing listing)
        {
            if (!_listings.TryAdd(listing.Slot, listing))
                throw new InvalidOperationException("Player shop slot is already taken.");
        }

        internal void RemoveListing(PlayerShopListing listing)
        {
            if (!_listings.TryGetValue(listing.Slot, out PlayerShopListing? current) || !ReferenceEquals(current, listing))
                throw new InvalidOperationException("Player shop listing changed before it was removed.");
            _listings.Remove(listing.Slot);
        }

        internal PlayerShopWriteToken Track(Player? actor, Action onStored)
        {
            var token = new PlayerShopWriteToken(actor, onStored);
            _pending.Add(token);
            WritesQueued++;
            return token;
        }

        /// <summary>Writes ever tracked: an action that moved it changed the shop, one that did not changed nothing.</summary>
        internal int WritesQueued { get; private set; }

        /// <summary>When the owner may rename it again (Unix milliseconds); 0 before its first rename.</summary>
        internal long RenameAllowedAtMs { get; set; }

        internal void Untrack(PlayerShopWriteToken token) => _pending.Remove(token);

        /// <summary>
        /// On the tick: applies every write a lane has stored since. A write still outstanding whose character was
        /// quarantined will never be known to be stored (it may or may not have committed): the shop locks, and once
        /// that character's lane has run dry the write is dropped here and the shop is marked to be read back from
        /// storage (<see cref="RecoverFromStorage"/>), which the tick does once nothing else is pending. True when
        /// anything changed.
        /// </summary>
        internal bool Settle()
        {
            bool changed = false;
            for (int i = 0; i < _pending.Count; i++)
            {
                PlayerShopWriteToken token = _pending[i];
                if (token.IsStored)
                {
                    _pending.RemoveAt(i--);
                    token.OnStored();
                    changed = true;
                }
                else if (token.IsFailed)
                {
                    // A rent write storage refused or that may not have stored: only storage knows now.
                    _pending.RemoveAt(i--);
                    Locked = true;
                    RecoverFromStorage = true;
                    changed = true;
                }
                else if (token.Actor is { IsPersistenceQuarantined: true })
                {
                    if (!Locked)
                    {
                        Locked = true;
                        changed = true;
                    }
                    if (LaneClosed(token.Actor!))
                    {
                        _pending.RemoveAt(i--);
                        RecoverFromStorage = true;
                        changed = true;
                    }
                }
            }
            if (changed)
                Touch();
            return changed;
        }

        /// <summary>A quarantined character's lane with nothing queued and no driver: nothing of it will store any more.</summary>
        static bool LaneClosed(Player actor) => !actor.Lane.HasQueuedWork && actor.Lane.Driver.CurrentCount == 1;

        /// <summary>
        /// Replaces memory with what storage holds: no listings or sales (the caller adds the stored ones), no reserved slots, no
        /// pending writes, the stored balance and name, and the shop open and unlocked.
        /// </summary>
        internal void ResetFromStorage(string name, long balance, long paidUntil)
        {
            if (balance < 0)
                throw new ArgumentOutOfRangeException(nameof(balance));
            _listings.Clear();
            _reserved.Clear();
            _pending.Clear();
            _sales.Clear();
            Name = name ?? string.Empty;
            Balance = balance;
            PaidUntil = paidUntil;
            PendingSales = 0;
            Lapsing = false;
            Opening = false;
            Closing = false;
            Locked = false;
            RecoverFromStorage = false;
            Touch();
        }

        internal void AddViewer(Player player)
        {
            if (!_viewers.Contains(player))
                _viewers.Add(player);
        }

        internal void RemoveViewer(Player player) => _viewers.Remove(player);

        internal void PruneViewers(Predicate<Player> gone) => _viewers.RemoveAll(gone);
    }

    /// <summary>One item for sale: the item itself (its instance id unchanged), its shop slot and asking price.</summary>
    public sealed class PlayerShopListing
    {
        public PlayerShopListing(Item item, int slot, int price)
        {
            Item = item ?? throw new ArgumentNullException(nameof(item));
            Slot = slot;
            Price = price;
        }

        public Item Item { get; }

        public int Slot { get; }

        public int Price { get; internal set; }

        /// <summary>Its last change (stocked, repriced) is not stored yet: it cannot be bought, repriced or taken back.</summary>
        public bool Pending { get; internal set; }
    }

    /// <summary>
    /// A shop write queued in a character's lane. The lane writer sets <see cref="IsStored"/> after the transaction
    /// commits; nothing else crosses threads. <see cref="OnStored"/> runs later on the shop's tick.
    /// </summary>
    public sealed class PlayerShopWriteToken
    {
        int _stored;

        internal PlayerShopWriteToken(Player? actor, Action onStored)
        {
            Actor = actor;
            OnStored = onStored ?? throw new ArgumentNullException(nameof(onStored));
        }

        /// <summary>The character whose lane stores it; null for the server's own rent write.</summary>
        public Player? Actor { get; }

        internal Action OnStored { get; }

        public bool IsStored => Volatile.Read(ref _stored) == 1;

        /// <summary>A rent write that storage refused, or that failed and may or may not have stored.</summary>
        public bool IsFailed => Volatile.Read(ref _stored) == 2;

        /// <summary>Called on the lane writer once the transaction has committed.</summary>
        internal void MarkStored() => Volatile.Write(ref _stored, 1);

        /// <summary>Called on the rent writer when its write threw.</summary>
        internal void MarkFailed() => Volatile.Write(ref _stored, 2);
    }
}
