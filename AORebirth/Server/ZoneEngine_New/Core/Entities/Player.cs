namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Linq;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Threading;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using EquipSlot = ZoneEngine_New.Core.Inventory.EquipSlot;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;
    using Perk = LostEden.Protocol.Messages.N3Messages.FullCharacterMessage.Perk;
    using LockEntry = LostEden.Protocol.Messages.N3Messages.FullCharacterMessage.LockEntry;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Teams;
    using ZoneEngine_New.Core.Playfield.Locality;
    using Utility;

    using Vector3 = AORebirth.Core.Vector.Vector3;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using ModuleHooks = ZoneEngine_New.Core.Modules.ModuleHooks;
    using ModuleClock = ZoneEngine_New.Core.Modules.ModuleClock;
    using ModuleCooldowns = ZoneEngine_New.Core.Modules.ModuleCooldowns;
    using CooldownKind = AORebirth.Modules.Events.CooldownKind;
    using CooldownKey = AORebirth.Modules.Events.CooldownKey;
    using CooldownEndReason = AORebirth.Modules.Events.CooldownEndReason;
    using PlayerActionKind = AORebirth.Modules.Events.PlayerActionKind;
    using PlayerActionOutcome = AORebirth.Modules.Events.PlayerActionOutcome;
    using ActionRefusal = AORebirth.Modules.Events.ActionRefusal;

    /// <summary>
    /// Online player character. Session is attached at login via SpawnService.
    /// </summary>
    public class Player : Character
    {
        readonly IItemBuilder _items;
        private IDisposable? _onlineOwnership;
        private volatile bool _persistenceQuarantined;

        /// <summary>
        /// Serializes memory bookkeeping of the persisted aggregate: what the tick changes and what a storage write
        /// snapshots or finalizes. Never held across database work; a lane driver takes it only briefly (see
        /// <see cref="Inventory.PersistenceLane"/>).
        /// </summary>
        public object PersistenceGate { get; } = new();

        public bool IsPersistenceQuarantined => _persistenceQuarantined;

        /// <summary>
        /// This character's ordered storage work (queued commits the tick already shows, shared trade commits, a retried
        /// dirty flush), run off the tick by <see cref="InventoryFlushService"/> ahead of the dirty inventory and of every
        /// hard flush.
        /// </summary>
        internal Inventory.PersistenceLane Lane { get; }

        /// <summary>True while a queued commit has not been stored: base stats must not be checkpointed over it.</summary>
        internal bool HasPendingCommits => Lane.HasQueuedWork;

        public CharacterSaveState SaveState { get; } = new();

        /// <summary>Quests from characterquests; loaded by <see cref="Quests.QuestService"/> on first use.</summary>
        public Quests.QuestLog? QuestLog { get; set; }

        /// <summary>Skill trickle and training costs used by rebase and the trainer.</summary>
        public SkillCatalog SkillCatalog { get; init; } = SkillCatalog.Default;

        /// <summary>An indeterminate commit must be reloaded from storage, never overwritten from memory.</summary>
        public void QuarantinePersistence()
        {
            lock (PersistenceGate)
                _persistenceQuarantined = true;
        }

        public void AttachOnlineOwnership(IDisposable ownership)
        {
            ArgumentNullException.ThrowIfNull(ownership);
            if (Interlocked.CompareExchange(ref _onlineOwnership, ownership, null) != null)
                throw new InvalidOperationException("Player already has online ownership.");
        }

        /// <summary>
        /// Lets go of the World lease. A quarantined player leaves without its latest changes stored, and World is
        /// told so (a swap reports it as logged out unsaved, not saved).
        /// </summary>
        public void ReleaseOnlineOwnership()
        {
            IDisposable? ownership = Interlocked.Exchange(ref _onlineOwnership, null);
            if (ownership == null)
                return;
            if (_persistenceQuarantined && ownership is World.IUnsavedRelease unsaved)
                unsaved.MarkUnsaved();
            ownership.Dispose();
        }

        // Temporary hardcoded hospital until real respawn tables exist.
        public const int RespawnGracePeriodMilliseconds = 3000;

        // Live DeathRespawn action parameters (CharacterAction 0xAB).
        const int DeathRespawnActionParameter1 = 1000020;
        const int DeathRespawnActionParameter2 = 295830;

        bool _respawnPending;

        /// <summary>
        /// Set when this player lands on a playfield by transfer and its client is about to reconnect for the zone
        /// change; the reconnect clears it. Such a client keeps its team window, so the roster is not sent again.
        /// </summary>
        internal bool ZoneReconnectPending { get; set; }

        /// <summary>
        /// The client said it is in play (CharInPlay) since the server last put this session in play. Until then its
        /// moves are not applied: while it loads a zone it reports where it was, not where it landed, and such a stale
        /// position swept the character over a zone border (Lost Eden 2026-10-25).
        /// </summary>
        internal bool ClientInPlay { get; set; }

        /// <summary>When the server last put this player's session in play.</summary>
        internal DateTime InPlaySinceUtc { get; private set; }

        /// <summary>When this player's client last asked for its overflow window (/overflow); throttles the request.</summary>
        internal DateTime LastOverflowOpenUtc { get; set; }

        /// <summary>A client that never sends CharInPlay has its moves applied after this long anyway.</summary>
        const double ClientInPlayFallbackSeconds = 10.0;

        /// <summary>The session is in play from the server's side; the client has yet to say so.</summary>
        /// <param name="nowUtc">Now.</param>
        /// <param name="protect">False for a client that comes back to a character still in a fight: no new protection.</param>
        internal void MarkServerInPlay(DateTime nowUtc, bool protect = true)
        {
            _zoneInGraceEnded = !protect;
            ClientInPlay = false;
            InPlaySinceUtc = nowUtc;
            BankAccess.Close(this);
        }

        internal bool AcceptsClientMoves(DateTime nowUtc)
            => ClientInPlay || (nowUtc - InPlaySinceUtc).TotalSeconds >= ClientInPlayFallbackSeconds;

        /// <summary>When the client last said it is in play (CharInPlay).</summary>
        DateTime _clientInPlaySinceUtc;

        /// <summary>CharInPlay: the client has finished loading the zone.</summary>
        internal void MarkClientInPlay(DateTime nowUtc)
        {
            if (ClientInPlay)
                return;
            ClientInPlay = true;
            _clientInPlaySinceUtc = nowUtc;
            Motor.EndLoading(nowUtc);
        }

        bool _zoneInGraceEnded;

        /// <summary>
        /// EXPLOIT guard: the player attacked something themselves or sent a pet at it. A client that never said it had
        /// loaded fought for ten seconds with nothing able to hit back. A pet defending itself is not the player's doing
        /// and leaves a player still loading protected.
        /// </summary>
        internal void EndZoneInGrace()
        {
            _zoneInGraceEnded = true;
            Phase.EndProtection();
        }

        ZoneEngine_New.Core.Playfield.Phases.PlayerPhase? _phase;

        /// <summary>This player and the phases of split playfields: held input, protection after a move, and where they were.</summary>
        internal ZoneEngine_New.Core.Playfield.Phases.PlayerPhase Phase
            => _phase ?? System.Threading.Interlocked.CompareExchange(ref _phase,
                new ZoneEngine_New.Core.Playfield.Phases.PlayerPhase(this), null) ?? _phase!;

        /// <summary>What this player's lines and gestures may make the server tell the players around them.</summary>
        internal RateLimit SpeechLimit { get; } = new(20, 4);

        internal RateLimit GestureLimit { get; } = new(20, 4);

        /// <summary>CharInPlay goes to everyone near once per zoning, and a client in place has no reason to repeat it.</summary>
        internal RateLimit InPlayLimit { get; } = new(3, 0.2);

        /// <summary>
        /// Still zoning in: awaiting the zone reconnect, the client's CharInPlay (up to the fallback), or within
        /// Gameplay.json zoneInGraceSeconds of it. NPCs neither aggro on nor attack the player meanwhile. A player who
        /// attacks (<see cref="EndZoneInGrace"/>) has given it up.
        /// </summary>
        public bool InZoneInGrace(DateTime nowUtc)
        {
            if (ZoneReconnectPending || Phase.IsProtected(nowUtc))
                return true;
            if (_zoneInGraceEnded)
                return false;
            double grace = Playfield?.GetService<GameplaySettings>()?.ZoneInGraceSeconds ?? 0;
            return ClientInPlay
                ? (nowUtc - _clientInPlaySinceUtc).TotalSeconds < grace
                : (nowUtc - InPlaySinceUtc).TotalSeconds < ClientInPlayFallbackSeconds + grace;
        }

        /// <summary>An in-zone respawn has despawned this player for observers; the respawn itself runs next tick.</summary>
        bool _respawnObserversCleared;
        double _respawnRemainingSeconds;
        DateTime _diedAtUtc;

        public Player(Identity identity, IZoneLogger logger, IItemBuilder items)
            : base(identity)
        {
            ArgumentNullException.ThrowIfNull(items);
            Logger = logger;
            _items = items;
            Lane = new Inventory.PersistenceLane(identity.Instance, this);
            Inventory = new PlayerInventory();
            Stats.WireValueOverride = WireValueOf;
            // Requirement folds use Stats.Get; keep this at 0 so Unset never fails NotBitAnd checks.
            Stats.Set(CharacterStat.SelectedTargetType, 0, StatDetail.Base);
            Stats.BaseChanged += (stat, before, after) =>
            {
                if (!CharacterSaveState.IsCheckpointOnly(stat) && !StatCollection.IsRuntimeOnly(stat))
                    SaveState.MarkDirty();
                if (Modules.ModuleHooks.IsAuditedStat(stat))
                    Modules.ModuleHooks.PlayerStatChanged(this, stat, before, after);
            };
            Stats.StatChanged += OnShadowBreedStatChanged;
        }

        /// <summary>Between death and respawn the live position is not a valid place to resume.</summary>
        public bool IsRespawnPending => _respawnPending;

        public override bool IsPlayer => true;

        public string FirstName { get; set; } = string.Empty;

        public string LastName { get; set; } = string.Empty;

        public IZoneSession? Session { get; set; }

        Movement.Net.MovementLink? _movement;

        /// <summary>
        /// The movement netcode of this player's connection; null for a client that does not speak it, and for the time
        /// between two connections or two playfields: the character then moves as a stock client's.
        /// </summary>
        internal Movement.Net.MovementLink? Movement
        {
            get => _movement is { } link && ReferenceEquals(link.Session, Session)
                && ReferenceEquals(link.Playfield, Playfield?.Movement) ? link : null;
            set => _movement = value;
        }

        /// <summary>The same connection goes on in another phase of the playfield (<see cref="ZoneEngine_New.Core.Playfield.Phases.PhaseMove"/>).</summary>
        internal void ContinueMovementOn(Playfield playfield)
        {
            if (_movement is { } link && ReferenceEquals(link.Session, Session))
                link.MoveTo(playfield.Movement);
        }

        /// <summary>The placement the player's last movement state named, so that no later one can be mistaken for it.</summary>
        internal byte LastMovementPlacement { get; set; }

        /// <summary>A client says hello once per connection, and again when a respawn rebuilds its character.</summary>
        internal RateLimit MovementStartLimit { get; } = new(5, 0.2);

        /// <summary>How long after a hit from another player, on one, or a hostile action at one a player counts as fighting.</summary>
        const double PlayerFightSeconds = 10.0;

        DateTime _playerFightUtc;

        /// <summary>This player, or its pet, just did something hostile to another player or was the target of it.</summary>
        internal void NotePlayerFight() => _playerFightUtc = DateTime.UtcNow;

        protected override void OnDamaged(Character attacker, int hpRemoved, HitType hitType)
        {
            base.OnDamaged(attacker, hpRemoved, hitType);
            Player? striker = attacker is NpcCharacter { PetOwner: Player owner } ? owner : attacker as Player;
            if (striker == null || ReferenceEquals(striker, this))
                return;
            NotePlayerFight();
            striker.NotePlayerFight();
        }

        /// <summary>When this player last fought another, as <see cref="NotePlayerFight"/> knows it.</summary>
        internal DateTime LastPlayerFightUtc => _playerFightUtc;

        /// <summary>This player attacks another player, or one of them or its pet did something to the other a moment ago.</summary>
        internal bool IsFightingPlayer(DateTime nowUtc)
            => (nowUtc - _playerFightUtc).TotalSeconds < PlayerFightSeconds
                || (FightingTarget.Instance != 0 && TryResolveFightingTarget() is Player);

        public PlayerConnectionPhase ConnectionPhase { get; set; } = PlayerConnectionPhase.Online;

        /// <summary>UTC deadline while <see cref="PlayerConnectionPhase.LinkDead"/>; null when Online.</summary>
        public DateTime? LinkDeadUntilUtc { get; set; }

        public PlayerInventory Inventory { get; }

        /// <summary>Perk definitions (perk id to perk item) used to build <see cref="PerkTemplates"/>.</summary>
        public PerkCatalog PerkCatalog { get; init; } = PerkCatalog.Default;

        /// <summary>Perk action templates, tiers and skill rates (PerkActions.json) used by <see cref="TryUsePerkAction"/>.</summary>
        public PerkActionCatalog PerkActionCatalog { get; init; } = PerkActionCatalog.Default;

        /// <summary>Trained perk ids: the persistent perk state (charactersperks).</summary>
        public TrainedPerks TrainedPerks { get; } = new();

        /// <summary>LockPerk cooldowns keyed by perk id (characterperklocks).</summary>
        public SkillLocks PerkLocks { get; } = new();

        /// <summary>LockPerk: the perk's actions are unusable for <paramref name="durationSeconds"/>; zero or less clears it.</summary>
        public void LockPerk(int perkId, int durationSeconds, DateTime nowUtc)
        {
            // Module API 1.6: a running lock cleared early ends here (Cleared); one that runs out ends with PerkAvailable.
            DateTime clearedDueUtc = default;
            TimeSpan clearedLength = default;
            bool cleared = durationSeconds <= 0
                && PerkLocks.TryGet(perkId, out clearedDueUtc, out clearedLength) && clearedDueUtc > nowUtc;
            PerkLocks.Lock(perkId, durationSeconds, nowUtc);
            Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(this);
            if (durationSeconds > 0)
            {
                AnnouncePerkLock(perkId, durationSeconds, nowUtc);
                // The client is told only while in play (AnnouncePerkLock).
                ModuleHooks.CooldownStarted(this, CooldownKind.PerkLock, perkId, TimeSpan.FromSeconds(durationSeconds),
                    ModuleCooldowns.SourceKind, ModuleCooldowns.SourceId,
                    _announcedPerkLocks.ContainsKey(perkId) ? TimeSpan.FromSeconds(durationSeconds) : null);
            }
            else
            {
                bool notified = _announcedPerkLocks.Remove(perkId) && Session?.State == SessionState.InPlay;
                if (notified)
                    AnnouncePerkAvailable(perkId);
                if (cleared)
                    ModuleHooks.CooldownEnded(this, CooldownKind.PerkLock, perkId, clearedLength, ModuleClock.At(clearedDueUtc),
                        CooldownEndReason.Cleared, notified);
            }
        }

        /// <summary>Perk locks shown on the client, by expiry; each gets PerkAvailable when it runs out.</summary>
        readonly Dictionary<int, DateTime> _announcedPerkLocks = new();

        /// <summary>
        /// Shows the lock on the client: PerkUnavailable (CharacterAction 0xCF, Parameter1 = perk id,
        /// Parameter2 = seconds; live capture 2026-10-02T03:54:58Z). Client case 0x59 (Gamecode.dll 0x1005393d)
        /// starts its own timer for the perk and greys the perk's action button until it runs out.
        /// </summary>
        void AnnouncePerkLock(int perkId, int seconds, DateTime nowUtc)
        {
            if (Session?.State != SessionState.InPlay)
                return;

            _announcedPerkLocks[perkId] = nowUtc.AddSeconds(seconds);

            Session.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.PerkUnavailable,
                Target = Identity.None,
                Parameter1 = perkId,
                Parameter2 = seconds
            });
        }

        /// <summary>
        /// The lock ran out: PerkAvailable (CharacterAction 0xCE, Parameter1 0, Parameter2 = perk id; live capture
        /// sends it when a 65 s Dance of Fools lock ends) re-enables the perk's action buttons.
        /// </summary>
        void AnnouncePerkAvailable(int perkId)
        {
            if (Session?.State != SessionState.InPlay)
                return;

            Session.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.PerkAvailable,
                Target = Identity.None,
                Parameter1 = 0,
                Parameter2 = perkId
            });
        }

        void TickPerkLocks()
        {
            if (_announcedPerkLocks.Count == 0)
                return;

            DateTime nowUtc = DateTime.UtcNow;
            List<int>? expired = null;
            foreach ((int perkId, DateTime expiresUtc) in _announcedPerkLocks)
            {
                if (expiresUtc <= nowUtc && !PerkLocks.IsLocked(perkId, nowUtc))
                    (expired ??= []).Add(perkId);
            }

            if (expired == null)
                return;

            foreach (int perkId in expired)
            {
                _announcedPerkLocks.Remove(perkId, out DateTime dueUtc);
                AnnouncePerkAvailable(perkId);
                if (PerkLocks.TryGet(perkId, out _, out TimeSpan length))
                    ModuleHooks.CooldownEnded(this, CooldownKind.PerkLock, perkId, length, ModuleClock.At(dueUtc),
                        CooldownEndReason.Expired, clientNotified: Session?.State == SessionState.InPlay);
            }
        }

        /// <summary>
        /// Requirement leaves a stat value cannot answer, resolved against this player: HasPerk / HasNotPerk
        /// (trained perks), IsPerkLocked / IsPerkUnlocked (LockPerk cooldowns), pet and allied-combat state, worn and
        /// wielded items (HasWornItem / HasWieldedItem and their negations; social clothing never counts), then
        /// the NCU leaves of <see cref="Character.ResolveRequirement"/> (Hecatomb needs Performed Gore 234025 running).
        /// Null leaves every other leaf to the stat comparison.
        /// </summary>
        public override bool? ResolveRequirement(ItemRequirement requirement) => ResolvePerkRequirement(requirement);

        /// <inheritdoc cref="ResolveRequirement"/>
        public bool? ResolvePerkRequirement(ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            int id = requirement.Value;
            return (Operator)requirement.Operator switch
            {
                Operator.HasPerk => TrainedPerks.Contains(id),
                Operator.HasNotPerk => !TrainedPerks.Contains(id),
                Operator.IsPerkLocked => PerkLocks.IsLocked(id, DateTime.UtcNow),
                Operator.IsPerkUnlocked => !PerkLocks.IsLocked(id, DateTime.UtcNow),
                Operator.IsPetOverEquipped => OwnedPets.All.Any(pet => pet.Pet?.IsOverEquipped == true),
                // Value is the item id. Social clothing is never equipped for these (PlayerInventory.IsEquipped).
                Operator.HasWornItem => Inventory.IsEquipped(id, wieldedOnly: false),
                Operator.HasNotWornItem => !Inventory.IsEquipped(id, wieldedOnly: false),
                Operator.HasWieldedItem => Inventory.IsEquipped(id, wieldedOnly: true),
                Operator.HasNotWieldedItem => !Inventory.IsEquipped(id, wieldedOnly: true),
                Operator.MustNotAlliedCombat => !IsAlliedInCombat(),
                Operator.MustAlliedCombat => IsAlliedInCombat(),
                // The Pyramid of Home vortexes and gateways: the team this player is in is a raid.
                Operator.MustBeInRaid => Playfield?.GetService<Teams.TeamService>()?.IsInRaid(this) == true,
                // The client asks for one free slot when the value is under 2, else for that many.
                Operator.NeedFreeInventorySlots => Inventory.HasFreeInventorySlots(Math.Max(id, 1)),
                // The client passes ObtainedItem without looking (Gamecode.dll FUN_100065d8 case 0x6c), so an effect
                // never depends on it here either: a perk trained with Bazzit's Alien Library keeps working when the
                // library is gone. Training checks it (ResolveTrainRequirement).
                Operator.ObtainedItem => true,
                // Notum Wars: the client always passes IsTowerCreateAllowed (Gamecode.dll 0x10129914 returns 0); the plant
                // tells its own refusal. CanDisableDefenseShield: in another organization's site below 75% gas.
                Operator.IsTowerCreateAllowed => Playfield?.GetService<LandControl.LandControlService>()?.IsTowerCreateAllowed(this) == true,
                Operator.CanDisableDefenseShield => Playfield?.GetService<LandControl.LandControlService>()?.CanDisableDefenseShield(this) == true,
                HoldsQuestOperator => HoldsQuest(id),
                _ => base.ResolveRequirement(requirement)
            };
        }

        /// <summary>
        /// items.dat operator 117: the user holds the quest whose four-character hash the value packs, high byte first.
        /// The Sector 7 Empty Power Core Slot 287981 gives C1QG only while neither C1QG (1127305543) nor Z604 is held, and
        /// the Alien Gene Bank 288066 refuses while IVYZ is (live capture 2026-12-05, team request #93).
        /// </summary>
        const Operator HoldsQuestOperator = (Operator)117;

        /// <summary>The Quests.json quest <paramref name="packedHash"/> names is active in this player's journal.</summary>
        bool HoldsQuest(int packedHash)
        {
            uint value = unchecked((uint)packedHash);
            string hash = new([(char)(value >> 24), (char)((value >> 16) & 0xff), (char)((value >> 8) & 0xff), (char)(value & 0xff)]);
            return Playfield?.GetService<Quests.QuestService>()?.GetLog(this) is { } log
                && log.TryFind(hash, out Quests.PlayerQuest held) && held.IsActive;
        }

        /// <summary>
        /// The ObtainedItem leaves (value = item id) of a perk's ToWear action, checked only after every other
        /// requirement passed: the item must be owned now, carried, in a carried bag, equipped, in the bank or in a bag
        /// kept in the bank (Alien Technology Expertise 3, 256082, needs Bazzit's Alien Library 256081). Only the
        /// server decides it; the client always lets the train through. Ownership can cost database reads, so it is
        /// the last check and its answer is cached (<see cref="OwnsItem"/>).
        /// </summary>
        bool MeetsObtainedItems(ItemTemplate perk)
        {
            foreach (ItemAction action in perk.Actions)
            {
                if (action.ActionType != (int)ActionType.ToWear)
                    continue;
                foreach (ItemRequirement requirement in action.Requirements)
                {
                    if ((Operator)requirement.Operator == Operator.ObtainedItem && !OwnsItem(requirement.Value))
                        return false;
                }
            }

            return true;
        }

        /// <summary>How long an <see cref="OwnsItem"/> answer stands when nothing in the inventory changed meanwhile.</summary>
        static readonly TimeSpan OwnedItemCacheLifetime = TimeSpan.FromSeconds(30);

        Dictionary<int, (bool Owned, DateTime AtUtc)>? _ownedItemCache;

        /// <summary>Forgets cached <see cref="OwnsItem"/> answers; every inventory commit and move calls this.</summary>
        public void InvalidateOwnedItemCache() => _ownedItemCache?.Clear();

        /// <summary>
        /// An item of template <paramref name="itemId"/> (low or high id) is carried, equipped, in a carried bag, in the
        /// bank or in a bag kept in the bank. The bank is loaded here as OpenBank would load it when it has not been
        /// opened this session; banked bags never opened are read from their stored rows in one query. The answer is
        /// kept for <see cref="OwnedItemCacheLifetime"/> or until the inventory changes, so repeated train requests
        /// cost nothing.
        /// </summary>
        bool OwnsItem(int itemId)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (_ownedItemCache != null && _ownedItemCache.TryGetValue(itemId, out (bool Owned, DateTime AtUtc) cached)
                && nowUtc - cached.AtUtc < OwnedItemCacheLifetime)
                return cached.Owned;

            bool owned = FindOwnedItem(itemId);
            (_ownedItemCache ??= new Dictionary<int, (bool, DateTime)>())[itemId] = (owned, nowUtc);
            return owned;
        }

        bool FindOwnedItem(int itemId)
        {
            foreach (Item item in Inventory.EnumerateHeldItems())
            {
                if (IsTemplate(item, itemId))
                    return true;
            }

            if (Playfield?.GetService<IInventoryRepository>() is not IInventoryRepository repository)
                return false;
            if (!Inventory.Bank.IsHydrated)
                Inventory.EnsureBankHydrated(Identity.Instance, repository, _items);
            if (!Inventory.Bank.IsHydrated)
                return false;

            List<int>? unopenedBags = null;
            foreach (Item item in Inventory.Bank.Content.Values)
            {
                if (IsTemplate(item, itemId))
                    return true;
                if (!InventoryMoveService.IsBagItem(item))
                    continue;

                if (Inventory.TryGetBackpackPage(item.Identity, out Container bag) && bag.IsHydrated)
                {
                    foreach (Item content in bag.Content.Values)
                    {
                        if (IsTemplate(content, itemId))
                            return true;
                    }

                    continue;
                }

                int containerInstance = item.Identity.Instance > 0 ? item.Identity.Instance : item.InstanceId;
                if (containerInstance > 0)
                    (unopenedBags ??= new List<int>()).Add(containerInstance);
            }

            if (unopenedBags == null)
                return false;
            foreach (ItemInstanceRecord row in repository.GetContainerItems(unopenedBags))
            {
                if (row.LowId == itemId || row.HighId == itemId)
                    return true;
            }

            return false;
        }

        static bool IsTemplate(Item item, int itemId) => item.LowId == itemId || item.HighId == itemId;

        /// <summary>
        /// Moves this player to <paramref name="landing"/> on its current playfield, as a LineTeleport lift does: the motor
        /// is warped (path and speed dropped), the client snaps in place from an intrazone N3Teleport without unloading
        /// the zone, and observers see a full stop at the landing. Every /follow the jump breaks ends first.
        /// </summary>
        public void TeleportWithinPlayfield(Vector3 landing)
        {
            ArgumentNullException.ThrowIfNull(landing);
            if (Playfield is not Playfield playfield)
                return;

            EndFollowsBrokenByTeleport(playfield);
            Motor.Warp(landing);
            Session?.SendIntrazoneTeleport(landing, Rotation, playfield.ClientPlayfieldId);
            playfield.GetRequiredService<PlayfieldLocality>().Announce(this, new CharDCMoveMessage
            {
                Identity = Identity,
                Unknown = 0x00,
                MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)ZoneEngine_New.Core.Movement.MovementAction.FullStop,
                Heading = new LostEden.Protocol.GameData.Quaternion
                {
                    X = Rotation.xf, Y = Rotation.yf, Z = Rotation.zf, W = Rotation.wf
                },
                Position = new LostEden.Protocol.GameData.Vector3 { X = landing.xf, Y = landing.yf, Z = landing.zf },
                DeltaTime = 0,
                Unknown2 = 0,
                Unknown3 = 0
            });
        }

        /// <summary>
        /// A /follow is walked by every client that sees the follower, straight at the target's position. After an
        /// in-zone jump (a mission lift onto another floor) that position is somewhere the follower cannot walk to, so the
        /// follower would run off toward it. This player's own follow and every follow of this player end here: the
        /// server's copy stops, and the FollowStop goes out the way the follow ack does, to every client that sees the
        /// follower, the follower included.
        /// </summary>
        void EndFollowsBrokenByTeleport(Playfield playfield)
        {
            PlayfieldLocality locality = playfield.GetRequiredService<PlayfieldLocality>();
            if (Motor.FollowTarget != null)
                StopFollowForEveryone(this, locality);

            foreach (Player follower in playfield.GetRequiredService<DynelRegistry>().PlayerEntities())
            {
                if (ReferenceEquals(follower.Motor.FollowTarget, this))
                    StopFollowForEveryone(follower, locality);
            }
        }

        internal static void StopFollowForEveryone(Player follower, PlayfieldLocality locality)
        {
            follower.Motor.EndFollow();
            var at = new LostEden.Protocol.GameData.Vector3
            {
                X = follower.Position.xf, Y = follower.Position.yf, Z = follower.Position.zf
            };
            locality.Announce(
                follower,
                new FollowTargetMessage
                {
                    Identity = follower.Identity,
                    Unknown = 0,
                    // A stop, as live sends one: a target follow with no target (move type 21), the position in the ints
                    // after it.
                    Unknown1 = 21,
                    Info = new FollowTargetMessage.TargetInfo
                    {
                        Target = default,
                        Unknown1 = 0,
                        Unknown2 = BitConverter.SingleToInt32Bits(at.X),
                        Unknown3 = BitConverter.SingleToInt32Bits(at.Y),
                        Unknown4 = BitConverter.SingleToInt32Bits(at.Z)
                    }
                },
                includeSelf: true);
        }

        /// <summary>
        /// Shows a skill lock on the client as live does: SpecialUsed (CharacterAction 0xAA, Parameter1 = stat,
        /// Parameter2 = seconds; capture 2026-10-02T15:43:13Z), then SpecialAvailable when it runs out
        /// (capture 2026-10-02T16:41:09Z).
        /// </summary>
        public void ShowSkillLock(int statId, int seconds) => ShowSkillLock(statId, seconds, seconds);

        /// <summary>
        /// <see cref="ShowSkillLock(int, int)"/> for a lock scaled by SkillLockModifier: the client applies the modifier to
        /// SpecialUsed itself (382 = -30 turned a 40 s Health and Nano Stim lock sent as 28 s into ~19 s), so it is sent
        /// the unscaled <paramref name="clientSeconds"/>; SpecialAvailable follows the server's <paramref name="lockedSeconds"/>.
        /// </summary>
        public void ShowSkillLock(int statId, int clientSeconds, int lockedSeconds)
        {
            if (lockedSeconds <= 0 || Session == null)
                return;

            Session.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.SpecialUsed,
                Target = Identity.None,
                Parameter1 = statId,
                Parameter2 = clientSeconds
            });
            ScheduleSpecialAvailable(statId, DateTime.UtcNow.AddSeconds(lockedSeconds));
        }

        /// <summary>
        /// Refuses a special whose skill is still locked as retail does: SpecialUnavailable (CharacterAction 0x84,
        /// Parameter1 = stat, Parameter2 = seconds left rounded up). Retail answers StartSneak this way while Concealment
        /// is locked (5, 1, 6, 5, 2, 1 against the time left), with no chat line (retail capture 2026-12-09, bug #962).
        /// </summary>
        public void ShowSkillUnavailable(int statId, TimeSpan remaining)
        {
            if (remaining <= TimeSpan.Zero || Session == null)
                return;

            Session.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.SpecialUnavailable,
                Target = Identity.None,
                Parameter1 = statId,
                Parameter2 = (int)Math.Ceiling(remaining.TotalSeconds)
            });
        }

        /// <summary>The character this player's client last had a /follow acknowledged for.</summary>
        Identity _followAckTarget = Identity.None;

        DateTime _followAckedUtc = DateTime.MinValue;

        /// <summary>
        /// A pass-on FollowTarget comes back from the client after it executes the server's ack. A request for the
        /// target just acknowledged inside this window is that reflection, not a new /follow.
        /// </summary>
        const double FollowReflectionWindowSeconds = 1.0;

        /// <summary>
        /// Records a /follow acknowledgement. False when <paramref name="target"/> was acknowledged a moment ago, so the
        /// request is the client reflecting the ack and must not be answered again.
        /// </summary>
        public bool TryBeginFollowAck(Identity target, DateTime nowUtc)
        {
            if (target == _followAckTarget && (nowUtc - _followAckedUtc).TotalSeconds < FollowReflectionWindowSeconds)
                return false;

            _followAckTarget = target;
            _followAckedUtc = nowUtc;
            return true;
        }

        /// <summary>
        /// Allied combat (MustAlliedCombat / MustNotAlliedCombat): this player, its pets, its teammates on this
        /// playfield and their pets: true when any of them is attacking something or being attacked.
        /// </summary>
        public bool IsAlliedInCombat()
        {
            if (InCombatWithPets(this))
                return true;

            Playfield? playfield = Playfield;
            TeamSnapshot? team = playfield?.GetService<TeamService>()?.GetTeam(this);
            if (playfield == null || team == null)
                return false;

            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            foreach (int memberId in team.MemberIds)
            {
                if (memberId == Identity.Instance)
                    continue;
                if (registry.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = memberId }, out Dynel? dynel)
                    && dynel is Player mate && InCombatWithPets(mate))
                    return true;
            }

            return false;
        }

        /// <summary>In combat, or a pet of theirs is.</summary>
        internal bool IsOrPetInCombat => InCombatWithPets(this);

        static bool InCombatWithPets(Character character)
        {
            if (character.IsInCombat)
                return true;

            foreach (NpcCharacter pet in character.OwnedPets.All)
            {
                if (pet.IsInCombat)
                    return true;
            }

            return false;
        }

        ItemTemplate[] _perkTemplates = [];
        PerkAction[] _perkActions = [];

        /// <summary>
        /// One Perk Actions grant from a perk item's OnWear AddAction (53182) function:
        /// [slot = 10000 + perk id, 4-char hash, flag, action template id].
        /// </summary>
        public readonly record struct PerkAction(int ActionTemplateId, int Slot, int Hash);

        /// <summary>Perk actions granted by <see cref="PerkTemplates"/>. Rebuilt with the templates.</summary>
        public IReadOnlyList<PerkAction> PerkActions => _perkActions;

        /// <summary>
        /// Item templates of <see cref="TrainedPerks"/>. Rebuilt only on train, untrain and login;
        /// <see cref="RebaseStats"/> reapplies their stats from here.
        /// </summary>
        public IReadOnlyList<ItemTemplate> PerkTemplates => _perkTemplates;

        /// <summary>
        /// Login: the stored perks become the trained set and their templates are built. HACK: the GrantedToAll perks
        /// (Global Advantage, Global Research we do not support and might never support) are owned too, unsaved, so
        /// the Research Attunement Devices can be equipped (<see cref="PerkCatalog.GrantedToAll"/>).
        /// </summary>
        public void LoadTrainedPerks(IEnumerable<int> perkIds)
        {
            ArgumentNullException.ThrowIfNull(perkIds);
            TrainedPerks.Restore(perkIds);
            TrainedPerks.Grant(PerkCatalog.GrantedToAll);
            RebasePerkTemplates();
            _perksLoaded = true;
        }

        /// <summary>Set once login has built the perk templates; stat writes before that are hydration.</summary>
        bool _perksLoaded;

        /// <summary>Regular perk points spent: trained perks that are neither alien nor research.</summary>
        public int UsedPerkPoints => TrainedPerks.Snapshot().Count(PerkCatalog.CostsPerkPoint);

        public int UsedAlienPerkPoints => TrainedPerks.Snapshot().Count(PerkCatalog.CostsAlienPerkPoint);

        public int AvailablePerkPoints
            => PerkCatalog.EarnedPerkPoints(Stats.GetOrZero(CharacterStat.Level)) - UsedPerkPoints;

        public int AvailableAlienPerkPoints
            => PerkCatalog.EarnedAlienPerkPoints(Stats.GetOrZero(CharacterStat.AlienLevel)) - UsedAlienPerkPoints;

        /// <summary>Expansion bit for Shadowlands; regular perks need it (Gamecode.dll 0x100536d7).</summary>
        const int ShadowlandsExpansionBit = 0x02;

        /// <summary>Expansion bit for Alien Invasion; alien perks need it.</summary>
        const int AlienInvasionExpansionBit = 0x08;

        /// <summary>
        /// Trains <paramref name="perkId"/> under the client's own rules (Gamecode.dll 0x100536d7): a known,
        /// untrained Perk or Alien category perk whose previous tier is trained, whose expansion is owned, with a free
        /// perk point (alien perks: alien perk point; research: none) and whose perk item ToWear requirements
        /// pass. Refreshes the perk templates and actions and rebases stats.
        /// </summary>
        public bool TryTrainPerk(int perkId, Action? confirm = null)
        {
            if (!PerkCatalog.TryGetItemId(perkId, out int itemId) || TrainedPerks.Contains(perkId))
                return false;

            if (!PerkCatalog.IsTrainable(perkId))
                return false;
            if (PerkCatalog.TryGetPreviousId(perkId, out int previousId) && !TrainedPerks.Contains(previousId))
                return false;

            int expansion = Stats.GetOrZero(CharacterStat.Expansion);
            if (PerkCatalog.CostsPerkPoint(perkId)
                && ((expansion & ShadowlandsExpansionBit) == 0 || AvailablePerkPoints <= 0))
                return false;
            if (PerkCatalog.CostsAlienPerkPoint(perkId)
                && ((expansion & AlienInvasionExpansionBit) == 0 || AvailableAlienPerkPoints <= 0))
                return false;

            try
            {
                // Stats and perks first (ObtainedItem passes here); the ownership check, which may read the bank, last.
                ItemTemplate perk = _items.CreateTemplate(itemId, itemId, quality: 1);
                if (!perk.MeetsActionRequirements(stat => Stats.Get(stat), ActionType.ToWear, ResolvePerkRequirement)
                    || !MeetsObtainedItems(perk))
                    return false;
            }
            catch (Exception exception)
            {
                Logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Perk {0} item {1} has no item template; it cannot be trained.", perkId, itemId));
                return false;
            }

            if (!TrainedPerks.Add(perkId))
                return false;

            OnTrainedPerksChanged(confirm);
            return true;
        }

        /// <summary>
        /// One perk untrain (reset) per two hours: the client's perk reset timer is hard coded to 7200 seconds
        /// (GUI.dll 0x10060d7e).
        /// </summary>
        public const int PerkResetCooldownSeconds = 7200;

        /// <summary>
        /// Untrains <paramref name="perkId"/> when it is the highest trained tier of its line and no untrain happened
        /// in the last <see cref="PerkResetCooldownSeconds"/>. The cooldown is a lock on LastPerkResetTime in
        /// <see cref="Character.SkillLocks"/> (persisted with the other locks, never scaled). The stat itself carries
        /// the reset's Unix time for the client's timer. Refreshes the perk templates and actions and rebases.
        /// </summary>
        public bool TryUntrainPerk(int perkId, Action? confirm = null)
        {
            // Research is earned with research XP and permanent: it is never reset like a perk.
            if (!TrainedPerks.Contains(perkId) || PerkCatalog.IsResearch(perkId))
                return false;
            foreach (int trained in TrainedPerks.Snapshot())
            {
                if (PerkCatalog.TryGetPreviousId(trained, out int previousId) && previousId == perkId)
                    return false;
            }

            DateTime nowUtc = DateTime.UtcNow;
            TimeSpan wait = SkillLocks.Remaining((int)CharacterStat.LastPerkResetTime, nowUtc);
            if (wait > TimeSpan.Zero)
            {
                RequirementFeedback.SendText(this, string.Format(CultureInfo.InvariantCulture,
                    "You can reset another perk in {0:00}:{1:00}:{2:00}.", (int)wait.TotalHours, wait.Minutes, wait.Seconds));
                return false;
            }

            if (!TrainedPerks.Remove(perkId))
                return false;

            SkillLocks.Lock((int)CharacterStat.LastPerkResetTime, PerkResetCooldownSeconds, nowUtc);
            SyncLastPerkResetTime();
            OnTrainedPerksChanged(confirm);
            FlushDirtyStats();
            return true;
        }

        /// <summary>
        /// Full perk reset (ResetAllPerks, the Perk Reset Item 281017 the Perk-Reset Service Provider uses): untrains
        /// every regular and alien perk at once. Research stays, and the single-untrain cooldown neither blocks it nor
        /// starts; the provider's own 48 hour quest limits it. The client clears its perk map on ClearAllPerks
        /// (capture 20260716-Reset-perks Action=201; Gamecode.dll 0x1005349a keeps only its research entries).
        /// </summary>
        public void ResetAllPerks()
        {
            bool removed = false;
            foreach (int perkId in TrainedPerks.Snapshot())
            {
                if (!PerkCatalog.IsResearch(perkId) && TrainedPerks.Remove(perkId))
                    removed = true;
            }

            if (!removed)
                return;

            OnTrainedPerksChanged(() => Session?.Send(new CharacterActionMessage
            {
                Identity = Identity, Action = CharacterActionType.ClearAllPerks
            }));
            FlushDirtyStats();
        }

        /// <summary>
        /// GM setup: the trained perks become exactly <paramref name="perkIds"/> (regular, alien and finished research),
        /// with no perk point, requirement or reset rules, and research in progress and the research goal are dropped.
        /// Refreshes the perk templates and actions and rebases.
        /// </summary>
        public void ReplacePerksAndResearch(IEnumerable<int> perkIds)
        {
            ArgumentNullException.ThrowIfNull(perkIds);
            TrainedPerks.Replace(perkIds);
            Research.Clear();
            if (Stats.Get(CharacterStat.PersonalResearchGoal, StatDetail.Base) != 0)
                Stats.Set(CharacterStat.PersonalResearchGoal, 0, StatDetail.Base);
            OnTrainedPerksChanged(null);
        }

        // GUI DisableXPGain reads stat 349 bit 0x10; research remains active.
        internal bool IsNormalXpSuppressed
            => (Stats.GetOrZero(CharacterStat.AutoAttackFlags, StatDetail.Base) & 0x10) != 0;

        public void SetXpGainOptions(int flags)
        {
            // The client's word is stored whole; the unset sentinel would make the character unable to zone or reconnect.
            if (StatCollection.IsUnset(flags))
                return;
            // The client preserves other AutoAttackFlags bits and updates the same stat locally.
            Stats.Set(CharacterStat.AutoAttackFlags, flags, StatDetail.Base, dirty: true);
            FlushDirtyStats();
        }

        /// <summary><see cref="CharacterStat.PrivacyFlags"/> bit: other players' Inspect is refused (a GM inspects anyway).</summary>
        public const int RefuseInspectPrivacyFlag = 0x1;

        /// <summary>Every <see cref="CharacterStat.PrivacyFlags"/> bit the server knows; the rest are dropped.</summary>
        public const int KnownPrivacyFlags = RefuseInspectPrivacyFlag;

        /// <summary>This player refuses Inspect from other players (<see cref="RefuseInspectPrivacyFlag"/>).</summary>
        public bool RefusesInspect
            => (Stats.GetOrZero(CharacterStat.PrivacyFlags, StatDetail.Base) & RefuseInspectPrivacyFlag) != 0;

        /// <summary>
        /// The Lost Eden client's privacy settings (SetStat <see cref="CharacterStat.PrivacyFlags"/>, the whole word):
        /// unknown bits are dropped and the rest saved with the character. Returns the stored word.
        /// </summary>
        public int SetPrivacyFlags(int flags)
        {
            int stored = flags & KnownPrivacyFlags;
            Stats.Set(CharacterStat.PrivacyFlags, stored, StatDetail.Base);
            return stored;
        }

        /// <summary>Personal research tiers (Research.json).</summary>
        public ResearchCatalog ResearchCatalog { get; init; } = ResearchCatalog.Default;

        /// <summary>Personal research tiers in progress and the research XP each still needs (characterresearch).</summary>
        public ResearchProgress Research { get; } = new();

        /// <summary>/pet rename names per pet type; a summoned pet of that type takes its name (characterpetnames).</summary>
        public PetNames PetNames { get; } = new();

        /// <summary>The raids this character is locked to (characterraidlocks).</summary>
        public RaidLocks RaidLocks { get; } = new();

        /// <summary>The names this player gave their own bags (characterbagnames).</summary>
        public BagNames BagNames { get; } = new();

        /// <summary>
        /// The organization this player shows (id and name), from org_members; null when it belongs to none. Set at login
        /// and afterwards only on the player's tick by <see cref="ZoneEngine_New.Core.Organizations.OrganizationService"/>.
        /// </summary>
        public ZoneEngine_New.Core.Organizations.PlayerOrganization? Organization { get; set; }

        /// <summary>Login: the stored progress, minus any tier already trained (a crash between the two writes).</summary>
        public void LoadResearch(IEnumerable<ResearchProgressRecord> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            Research.Restore(rows);
            Research.DropFinished(TrainedPerks);
        }

        /// <summary>
        /// The client's research slider (SetStat PersonalResearchLevel 263): the share of earned XP that goes to personal
        /// research, 0-100. The client applies it locally first; a value out of range is clamped and sent back.
        /// </summary>
        public void SetPersonalResearchShare(int percent)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            if (Stats.Get(CharacterStat.PersonalResearchLevel, StatDetail.Base) != clamped)
                Stats.Set(CharacterStat.PersonalResearchLevel, clamped, StatDetail.Base);
            if (clamped != percent)
                SendOwnStat(CharacterStat.PersonalResearchLevel, clamped);
        }

        /// <summary>
        /// The client's research choice (SetStat PersonalResearchGoal 265): the research id to train, or 0 for none. The
        /// tier must be one this character may research now (<see cref="CanResearch"/>); otherwise the stored goal stands
        /// and goes back to the client. An accepted goal is answered with its PerkUpdate, which gives the client the tier's
        /// progress entry.
        /// </summary>
        public bool TrySelectPersonalResearch(int researchId)
        {
            if (researchId != 0 && !CanResearch(researchId))
            {
                SendOwnStat(CharacterStat.PersonalResearchGoal, Math.Max(0, Stats.GetOrZero(CharacterStat.PersonalResearchGoal)));
                return false;
            }

            if (Stats.Get(CharacterStat.PersonalResearchGoal, StatDetail.Base) != researchId)
                Stats.Set(CharacterStat.PersonalResearchGoal, researchId, StatDetail.Base);
            if (researchId != 0 && ResearchCatalog.TryGet(researchId, out ResearchTier tier))
                SendPerkUpdate(researchId, researchId, ResearchXpLeft(tier));
            return true;
        }

        /// <summary>
        /// A personal research tier this character may train now: a known tier for its profession, not yet finished,
        /// whose previous tier is finished and whose minimum level is reached. Rechecked whenever research XP lands, so a
        /// goal that stopped qualifying earns nothing.
        /// </summary>
        public bool CanResearch(int researchId)
            => ResearchCatalog.TryGet(researchId, out ResearchTier tier)
                && tier.AllowsProfession(Stats.GetOrZero(CharacterStat.Profession))
                && !TrainedPerks.Contains(researchId)
                && (tier.PreviousId == 0 || TrainedPerks.Contains(tier.PreviousId))
                && Stats.GetOrOne(CharacterStat.Level) >= tier.MinLevel;

        /// <summary>
        /// The research share of an XP grant: PersonalResearchLevel percent of <paramref name="amount"/>, rounded down,
        /// when a research goal is selected and may still be trained; otherwise nothing.
        /// </summary>
        internal long ResearchShareOf(long amount)
        {
            if (amount <= 0 || !CanResearch(Stats.GetOrZero(CharacterStat.PersonalResearchGoal)))
                return 0;

            int percent = Math.Clamp(Stats.GetOrZero(CharacterStat.PersonalResearchLevel), 0, 100);
            long share = amount * percent / 100;
            // Gameplay.json xp.caps.research: one grant's research share is capped at a percent of the XP the selected
            // tier needs in all.
            if (share > 0 && ResearchCatalog.TryGet(Stats.GetOrZero(CharacterStat.PersonalResearchGoal), out ResearchTier tier))
                share = Math.Min(share, GameplayXpCaps.Of(XpCaps.Research, tier.Xp));
            return share;
        }

        /// <summary>
        /// "You have assigned XP to research, but do not currently have a research goal." on the research group, for an XP
        /// grant while the research slider is above 0 and no goal may be trained (team request #122).
        /// </summary>
        internal void TellResearchWithoutGoal()
        {
            if (Stats.GetOrZero(CharacterStat.PersonalResearchLevel) > 0
                && !CanResearch(Stats.GetOrZero(CharacterStat.PersonalResearchGoal)))
                ClientFeedback.SendOnChannel(this, ClientFeedback.ResearchAllocatedChannel, ClientFeedback.ResearchWithoutGoal);
        }

        /// <summary>
        /// Without changing anything: the research XP a grant of <paramref name="amount"/> would put into the selected goal,
        /// its <see cref="ResearchShareOf"/> share capped at what the tier still needs. Planned rewards (missions, quests)
        /// take this off their XP and hand it to <see cref="ApplyResearchXp"/> once committed.
        /// </summary>
        internal long PlanResearchXp(long amount)
        {
            long share = ResearchShareOf(amount);
            int goal = Stats.GetOrZero(CharacterStat.PersonalResearchGoal);
            if (share <= 0 || !ResearchCatalog.TryGet(goal, out ResearchTier tier))
                return 0;

            return Math.Min(share, ResearchXpLeft(tier));
        }

        /// <summary>
        /// The research XP <paramref name="tier"/> still needs: what is stored once it was started, never more than the whole
        /// tier. A tier made cheaper after that (9 and 10 went from 740m and 900m to 150m and 200m, request 205) asks no more
        /// of who was part way through it than of who starts it now.
        /// </summary>
        int ResearchXpLeft(in ResearchTier tier)
            => Research.TryGetRemaining(tier.Id, out int stored) ? Math.Min(stored, tier.Xp) : tier.Xp;

        /// <summary>
        /// Puts <paramref name="amount"/> research XP into the selected goal and returns what it did not use: everything
        /// when there is no trainable goal, the excess past a finished tier otherwise. A finished tier becomes a trained
        /// perk (permanent; its item's bonuses apply) and the goal moves to the next tier when that one may be trained.
        /// The client hears every change as a PerkUpdate (research id, new goal, XP still needed); at 0 it shows the
        /// tier as researched.
        /// </summary>
        internal long ApplyResearchXp(long amount)
        {
            int goal = Stats.GetOrZero(CharacterStat.PersonalResearchGoal);
            if (amount <= 0 || !CanResearch(goal) || !ResearchCatalog.TryGet(goal, out ResearchTier tier))
                return Math.Max(0, amount);

            int remaining = ResearchXpLeft(tier);
            // Live: the allocation line, then the PerkUpdate (capture 2026-10-13 22:48:10).
            ClientFeedback.SendFormattedWithUnknown1(this, ClientFeedback.ResearchAllocatedChannel,
                ClientFeedback.XpAllocatedToResearch, (int)Math.Min(amount, remaining));
            if (amount < remaining)
            {
                remaining -= (int)amount;
                Research.Set(goal, remaining);
                SendPerkUpdate(goal, goal, remaining);
                Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(this);
                return 0;
            }

            long excess = amount - remaining;
            if (!TrainedPerks.Add(goal))
                return amount;

            Research.Set(goal, 0);
            int next = tier.NextId != 0 && CanResearch(tier.NextId) ? tier.NextId : 0;
            Stats.Set(CharacterStat.PersonalResearchGoal, next, StatDetail.Base);
            SendPerkUpdate(goal, next, 0);
            OnTrainedPerksChanged(null);
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Research finished character={0} research={1} ({2} tier {3}) next={4}",
                Identity.Instance, goal, tier.LineName, tier.Tier, next));
            return excess;
        }

        /// <summary>
        /// PerkUpdate (PerkUpdateIIR, Gamecode.dll 0x10063c68): research id, the new PersonalResearchGoal, the research
        /// XP still needed. The client adds the tier to its research list, sets the goal stat and, at 0, marks it
        /// researched ("got_tech").
        /// </summary>
        void SendPerkUpdate(int researchId, int goal, int remaining)
        {
            if (Session?.State != SessionState.InPlay)
                return;

            Session.Send(new PerkUpdateMessage
            {
                Identity = Identity,
                PerkId = researchId,
                Goal = goal,
                Remaining = Math.Max(0, remaining)
            });
        }

        /// <summary>
        /// HACK (<see cref="PerkCatalog.GrantedToAll"/>): tells the client every GrantedToAll research is completed.
        /// The client never checks a global research perk (flag 0x80) against the FullCharacter perk map: HasPerk looks
        /// it up in a per-side global research table and passes only at 0 XP remaining (Gamecode.dll 0x100051d8,
        /// 0x1002be1a). ResearchUpdate fills that table (ResearchUpdateIIR read 0x1003a746 / write 0x1003a832): a byte,
        /// then per research its id and the XP remaining for side 0, 1 and 2, ended by id 0. Every side gets 0, so a
        /// side change keeps it. We do not support Global Research and might never support it.
        /// </summary>
        public void SendGrantedGlobalResearch()
        {
            if (Session == null || PerkCatalog.GrantedToAll.Count == 0)
                return;

            Session.Send(new ResearchUpdateMessage
            {
                Identity = Identity,
                Unknown1 = 1,
                ResearchLines = PerkCatalog.GrantedToAll
                    .Select(researchId => new ResearchLine { ResearchId = researchId })
                    .ToArray()
            });
        }

        /// <summary>One of this player's own stats, to its client only.</summary>
        internal void SendOwnStat(CharacterStat stat, int value)
            => Session?.Send(new StatMessage
            {
                Identity = Identity,
                Stats = { Network.StatMessages.Pair(stat, value) }
            });

        /// <summary>
        /// LastPerkResetTime (577) for the client's perk reset timer (GUI.dll 0x10060d7e), which shows
        /// 7200 - (clientServerTime - this) and nothing for 0. The client's server time is the last GameTime's server
        /// time plus the seconds since it arrived (GameTime_t::Update / RunFunction), so the reset is given in that
        /// clock, from the reset cooldown lock. Runtime only: it means something only against this session's GameTime.
        /// </summary>
        internal void SyncLastPerkResetTime()
        {
            int value = 0;
            DateTime nowUtc = DateTime.UtcNow;
            TimeSpan remaining = SkillLocks.Remaining((int)CharacterStat.LastPerkResetTime, nowUtc);
            if (remaining > TimeSpan.Zero
                && Session is Network.IGameTimeSession { GameTimeSynchronizedAtUtc: DateTime syncedUtc } clock)
            {
                DateTime resetUtc = nowUtc - (TimeSpan.FromSeconds(PerkResetCooldownSeconds) - remaining);
                value = clock.GameTimeServerSeconds + (int)Math.Floor((resetUtc - syncedUtc).TotalSeconds);
            }

            if (Stats.Get(CharacterStat.LastPerkResetTime, StatDetail.Base) != value)
                Stats.Set(CharacterStat.LastPerkResetTime, value, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// What the client is sent where it is not the stored value. IP is what is left to spend; the client never sees the
        /// level bonus or UsedIP split. The mission bit stats are always sent, 0 when none is set, and carry the bits of
        /// finished research as live's do (Apotheosis 10: stat 65 bit 16, which alien armor asks for; bug 1382): the client's
        /// SetFlag does nothing on a stat it was not sent, and a value without the bit takes it away again.
        /// </summary>
        int? WireValueOf(CharacterStat stat)
        {
            if (stat == CharacterStat.IP)
                return Math.Max(0, AvailableIp);
            return Quests.MissionBits.IsMissionBitStat((int)stat)
                ? Stats.GetOrZero(stat, StatDetail.Base) | _researchMissionBits.GetValueOrDefault(stat)
                : null;
        }

        /// <summary>The mission bits finished research sets while worn, per stat (<see cref="RebasePerkTemplates"/>).</summary>
        readonly Dictionary<CharacterStat, int> _researchMissionBits = new();

        /// <summary>Adds the bits <paramref name="research"/>, a finished research's item, sets in the mission bit stats.</summary>
        void NoteResearchMissionBits(ItemTemplate research)
        {
            if (!research.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear))
                return;
            foreach (ItemSpell spell in wear)
            {
                // One with a condition of its own comes and goes, so it stays the client's to work out.
                if (spell.Is(FunctionType.SetFlag) && spell.Requirements is not { Count: > 0 }
                    && spell.TryReadInt(0, out int stat) && spell.TryReadInt(1, out int bit) && bit is >= 0 and <= 31
                    && Quests.MissionBits.IsMissionBitStat(stat))
                    _researchMissionBits[(CharacterStat)stat] = _researchMissionBits.GetValueOrDefault((CharacterStat)stat) | (1 << bit);
            }
        }

        /// <summary><paramref name="confirm"/> (the client's train/untrain echo) goes out before the perk action changes.</summary>
        void OnTrainedPerksChanged(Action? confirm)
        {
            PerkAction[] before = _perkActions;
            RebasePerkTemplates();
            confirm?.Invoke();
            AnnouncePerkActionChanges(before, _perkActions);
            RebaseStats();
            Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(this);
        }

        /// <summary>Rebuilds <see cref="PerkTemplates"/> and <see cref="PerkActions"/> from <see cref="TrainedPerks"/>.</summary>
        public void RebasePerkTemplates()
        {
            int[] perkIds = TrainedPerks.Snapshot();
            var templates = new List<ItemTemplate>(perkIds.Length);
            _researchMissionBits.Clear();
            foreach (int perkId in perkIds)
            {
                if (!PerkCatalog.TryGetItemId(perkId, out int itemId))
                {
                    Logger.Warn(string.Format(CultureInfo.InvariantCulture,
                        "Trained perk {0} on character {1} is not in Perks.json; it grants nothing.", perkId, Identity.Instance));
                    continue;
                }

                try
                {
                    ItemTemplate template = _items.CreateTemplate(itemId, itemId, quality: 1);
                    templates.Add(template);
                    if (PerkCatalog.IsResearch(perkId))
                        NoteResearchMissionBits(template);
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                        "Perk {0} item {1} has no item template; it grants nothing.", perkId, itemId));
                }
            }

            // The Shadowbreed is worn like a perk: ShadowBreedTemplate (579) names the current phase's item, set by
            // uploading "The Lighter Side" / "The Darker Side". Its OnWear grants the Shadowbreed perk action and the
            // ShadowBreed (532) stat.
            int shadowBreedItemId = Stats.GetOrZero(CharacterStat.ShadowBreedTemplate, StatDetail.Base);
            _wornShadowBreedItemId = shadowBreedItemId;
            if (shadowBreedItemId > 0)
            {
                try
                {
                    templates.Add(_items.CreateTemplate(shadowBreedItemId, shadowBreedItemId, quality: 1));
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                        "Shadowbreed item {0} on character {1} has no item template; it grants nothing.",
                        shadowBreedItemId, Identity.Instance));
                }
            }

            _perkTemplates = templates.ToArray();
            RebasePerkActions();
            RebasePerkPulses();
        }

        /// <summary>The ShadowBreedTemplate item <see cref="PerkTemplates"/> was last built with (0 for none).</summary>
        int _wornShadowBreedItemId;

        /// <summary>
        /// A new Shadowbreed phase is worn at once. Changing sides loses the Shadowbreed: it belongs to the side whose
        /// item granted it. Hydration (before the login perk build) is not a change: that build wears what is stored.
        /// A character's first Shadowbreed is the stat's first write, so that is not skipped.
        /// </summary>
        void OnShadowBreedStatChanged(CharacterStat stat, int previous, int next, bool isInitialSet)
        {
            if (!_perksLoaded)
                return;

            if (stat == CharacterStat.ShadowBreedTemplate)
            {
                if (Stats.GetOrZero(CharacterStat.ShadowBreedTemplate, StatDetail.Base) != _wornShadowBreedItemId)
                    OnTrainedPerksChanged(null);
            }
            else if (stat == CharacterStat.Side && !isInitialSet && previous != next
                && Stats.GetOrZero(CharacterStat.ShadowBreedTemplate, StatDetail.Base) != 0)
            {
                Stats.Set(CharacterStat.ShadowBreedTemplate, 0, StatDetail.Base, dirty: true);
            }
        }

        /// <summary>
        /// Rebuilds <see cref="PerkActions"/> from the perk templates' OnWear AddAction functions and from the AddAction
        /// functions of running nanos (Keeper Wrath/Fury grant Righteous Wrath/Fury only while they run, bug #211).
        /// </summary>
        void RebasePerkActions()
        {
            var actions = new List<PerkAction>();
            foreach (ItemTemplate perk in _perkTemplates)
            {
                if (perk.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear))
                    CollectPerkActions(wear, actions);
            }

            foreach (Nanos.Buff buff in Buffs)
            {
                foreach (List<ItemSpell> spells in buff.SpellList.Values)
                    CollectPerkActions(spells, actions);
            }

            _perkActions = actions.ToArray();
        }

        static void CollectPerkActions(List<ItemSpell> spells, List<PerkAction> actions)
        {
            foreach (ItemSpell spell in spells)
            {
                if (!spell.Is(FunctionType.AddAction)
                    || !spell.TryReadInt(0, out int slot)
                    || !spell.TryReadInt(3, out int actionTemplateId)
                    || !TryReadPerkActionHash(spell, out int hash))
                    continue;

                PerkAction action = new PerkAction(actionTemplateId, slot, hash);
                if (!actions.Contains(action))
                    actions.Add(action);
            }
        }

        /// <summary>A nano that grants an action came or went: the client's perk action list follows it.</summary>
        protected override void OnBuffSetChanged()
        {
            PerkAction[] before = _perkActions;
            RebasePerkActions();
            AnnouncePerkActionChanges(before, _perkActions);
        }

        /// <summary>
        /// Login / zone / FullCharacter: every held perk action, running perk lock and running skill lock goes to the
        /// client. The client keeps its cooldown timers only for the playfield it built them in, so a lock started before
        /// a zone change is shown again with its remaining seconds.
        /// </summary>
        public void SendPerkActions()
        {
            AnnouncePerkActionChanges([], _perkActions);

            DateTime nowUtc = DateTime.UtcNow;
            foreach ((int perkId, TimeSpan remaining) in PerkLocks.Active(nowUtc))
                AnnouncePerkLock(perkId, (int)Math.Ceiling(remaining.TotalSeconds), nowUtc);

            // The client gets running skill locks in FullCharacter (BuildSkillLockEntries); here the server's own
            // SpecialAvailable for each is scheduled again, which a login has no record of.
            foreach ((int statId, TimeSpan remaining) in SkillLocks.Active(nowUtc))
            {
                if (IsClientSkillLock(statId))
                    ScheduleSpecialAvailable(statId, nowUtc + remaining);
            }

            // The rebuilt client character has lost its Backstab flag.
            _backstabUnlockSent = false;
            UnlockBackstabIfEligible(requireInPlay: false);
        }

        /// <summary>
        /// When the playfield tick next looks for temporary items whose time is up (Inventory.TemporaryItems). Runtime only.
        /// </summary>
        internal DateTime NextTemporaryItemCheckUtc { get; set; }

        /// <summary>
        /// The client said hello (ClientHelloMessage) after this character's FullCharacter: it reads the server's own
        /// messages (loot rolls, loot order, bag names). Never set for the stock client, which is never sent them.
        /// </summary>
        public bool SpeaksExtendedMessages { get; private set; }

        /// <summary>The connection whose hello was answered last; a new connection (a relog, a zone change) says hello again.</summary>
        IZoneSession? _helloSession;

        /// <summary>This connection's hello was already answered: a repeat sends nothing again.</summary>
        internal bool HasHelloFrom(IZoneSession session) => ReferenceEquals(_helloSession, session);

        /// <summary>The client's hello: from now on it gets the server's own messages, starting with its bag names.</summary>
        internal void OnClientHello(IZoneSession? session = null)
        {
            SpeaksExtendedMessages = true;
            _helloSession = session ?? Session;
            SendBagNames();
        }

        /// <summary>Every bag name this player keeps (BagNameMessage), to a client that said hello.</summary>
        void SendBagNames()
        {
            if (Session == null || !SpeaksExtendedMessages)
                return;
            foreach ((int bagInstanceId, string name) in BagNames.Snapshot())
                Session.Send(new BagNameMessage
                {
                    Identity = Identity,
                    Bag = new Identity { Type = IdentityType.Container, Instance = bagInstanceId },
                    Name = name
                });
        }

        /// <summary>Whether this client character has been given Backstab (CharacterAction 0xB5) since it was built.</summary>
        bool _backstabUnlockSent;

        /// <summary>
        /// CharacterAction 0xB5 with parameter 2 not 0 sets the client character's Backstab flag (Gamecode.dll 1005ea24
        /// → 10068976); from then on a worn Sneak Attack weapon also offers Backstab (stat 489, 1009e84b / 1009c5c8).
        /// Nothing on the client clears the flag until the character is rebuilt at login or zoning, so it is sent once,
        /// when Sneak Attack first reaches what Backstab needs. Losing the skill later leaves the button and the server
        /// refuses it (SpecialAttacks).
        /// </summary>
        void UnlockBackstabIfEligible(bool requireInPlay = true)
        {
            if (_backstabUnlockSent || !SpecialAttacks.HasBackstabSkill(this))
                return;
            if (Session == null || (requireInPlay && Session.State != SessionState.InPlay))
                return;

            _backstabUnlockSent = true;
            Logger.Info("Backstab unlocked (CharacterAction 0xB5) char=" + Identity.Instance
                + " sneakAttack=" + Stats.GetOrZero(CharacterStat.SneakAttack));
            Session.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = BackstabAvailableAction,
                Target = Identity.None,
                Parameter1 = 1,
                Parameter2 = 1
            });
        }

        /// <summary>CharacterAction 0xB5: Backstab available. LostEden.Protocol has no name for it.</summary>
        const CharacterActionType BackstabAvailableAction = (CharacterActionType)0xB5;

        /// <summary>
        /// Skill locks the client shows as a cooldown. LastPerkResetTime has its own stat timer and the /stuck Stability
        /// lock is never shown.
        /// </summary>
        static bool IsClientSkillLock(int statId)
            => statId is not ((int)CharacterStat.LastPerkResetTime or (int)CharacterStat.Stability);

        /// <summary>
        /// FullCharacter's skill lock list (the first LockEntry array): per running lock 1, Identity (0, stat id),
        /// the seconds it was locked for, the seconds left. Live after a Dimach and a zone change: 1, (0, 144), 1800, 1798
        /// (capture 2026-10-14T00:26:23Z); retail sends no SpecialUsed for it again.
        /// </summary>
        LockEntry[] BuildSkillLockEntries()
        {
            var entries = new List<LockEntry>();
            foreach ((int statId, int duration, int remaining) in SkillLocks.ActiveWithDuration(DateTime.UtcNow))
            {
                if (!IsClientSkillLock(statId))
                    continue;

                entries.Add(new LockEntry
                {
                    Unknown1 = 1,
                    Locked = new Identity { Type = (IdentityType)0, Instance = statId },
                    Duration = duration,
                    Remaining = remaining
                });
            }

            return [.. entries];
        }

        /// <summary>
        /// FullCharacter's nano line lock list (the third LockEntry array): per running lock 1, Identity (1,
        /// nano strain), the seconds it was locked for, the seconds left. Live after a Lesser Healing Touch and a zone
        /// change: 1, (1, 951), 8, 5 (capture 2026-10-17T01:38:54Z). The client only times the lines it cast itself, so
        /// this is how a lock survives zoning and login on its side.
        /// </summary>
        LockEntry[] BuildNanoLineLockEntries()
        {
            var entries = new List<LockEntry>();
            foreach ((int strain, int duration, int remaining) in NanoLineLocks.ActiveWithDuration(DateTime.UtcNow))
            {
                entries.Add(new LockEntry
                {
                    Unknown1 = 1,
                    Locked = new Identity { Type = (IdentityType)1, Instance = strain },
                    Duration = duration,
                    Remaining = remaining
                });
            }

            return [.. entries];
        }

        /// <summary>
        /// RemovePerkAction for actions no longer held, AddPerkAction for new ones. Client case 0x43
        /// (Gamecode.dll 0x10043026) keys the button on Parameter1 (slot), builds its identity from
        /// Parameter2 (hash) and stores Target.Instance (action template); Target.Type is not read.
        /// </summary>
        void AnnouncePerkActionChanges(PerkAction[] before, PerkAction[] after)
        {
            IZoneSession? session = Session;
            if (session?.State != SessionState.InPlay)
                return;

            foreach (PerkAction action in before)
            {
                if (Array.IndexOf(after, action) < 0)
                    session.Send(BuildPerkActionMessage(CharacterActionType.RemovePerkAction, action));
            }

            foreach (PerkAction action in after)
            {
                if (Array.IndexOf(before, action) < 0)
                    session.Send(BuildPerkActionMessage(CharacterActionType.AddPerkAction, action));
            }
        }

        CharacterActionMessage BuildPerkActionMessage(CharacterActionType type, PerkAction action)
            => new()
            {
                Identity = Identity,
                Action = type,
                Target = new Identity { Instance = action.ActionTemplateId },
                Parameter1 = action.Slot,
                Parameter2 = action.Hash
            };

        /// <summary>
        /// FullCharacter perk map (Gamecode.dll 0x10053ac9 / 0x10052b7d): per trained perk the key id (SkillId), then
        /// the version marker 0xFFFFFF00, the perk id and a value the client keeps only for research perks.
        /// </summary>
        public Perk[] BuildPerkMap()
        {
            // Research tiers in progress ride along with the research XP they still need: the client keeps that value
            // only for research (0x10052b7d) and treats a research entry as researched only at 0.
            var entries = TrainedPerks.Snapshot()
                .Select(perkId => new Perk { SkillId = perkId, Marker = Perk.VersionZero, PerkId = perkId })
                .ToList();
            foreach ((int researchId, int remaining) in Research.Snapshot())
            {
                if (remaining > 0 && !TrainedPerks.Contains(researchId))
                    entries.Add(new Perk
                    {
                        SkillId = researchId,
                        Marker = Perk.VersionZero,
                        PerkId = researchId,
                        Value = remaining
                    });
            }

            return entries.ToArray();
        }

        /// <summary>
        /// A perk action use waiting out its AttackDelay: the resolved template (low/high pair at Quality) and
        /// who it lands on.
        /// </summary>
        public sealed record PerkActionUse(int Hash, ItemTemplate Template, int LowId, int HighId, int Quality, Character Target);

        /// <summary>
        /// UsePerk start: the perk action <paramref name="hash"/> only when a trained perk grants it. A tiered
        /// action picks its tier and QL from the action's Attack skills; its cooldown, ToUse requirements, target
        /// and AttackRange must pass. The use runs after the template's AttackDelay (ItemUseService).
        /// </summary>
        public bool TryPreparePerkAction(int hash, out PerkActionUse? use)
        {
            use = null;
            if (Session == null || Playfield == null || IsDead)
                return RefusePerkAction(hash, ActionRefusal.State, "dead or not in play");
            if (IsMindControlled)
                return RefusePerkAction(hash, ActionRefusal.State, "mind controlled");
            if (IsFeared)
                return RefusePerkAction(hash, ActionRefusal.State, "feared");

            int index = Array.FindIndex(_perkActions, action => action.Hash == hash);
            if (index < 0)
                return RefusePerkAction(hash, ActionRefusal.Requirements, "perk action not held");

            ItemTemplate template;
            int lowId, highId, quality;
            try
            {
                (template, lowId, highId, quality) = ResolvePerkActionTemplate(_perkActions[index]);
            }
            catch (Exception exception)
            {
                Logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Perk action {0:X8} has no usable template.", hash));
                return RefusePerkAction(hash, ActionRefusal.Other, "no usable template");
            }

            // ApplyOnFightingTarget actions need the character being fought; ApplyOnHostile ones any attackable character,
            // without having to be fighting it (UseTargetRules). Otherwise Target / Fightingtarget functions (Pulverize's
            // hit) land on who the player is fighting, else the selected character; User / Wearer functions (LockPerk,
            // feedback) resolve to this player as source.
            Character target = this;
            CanFlags can = UseTargetRules.CanOf(template);
            if (UseTargetRules.IsHostileTargeted(can))
            {
                if (!UseTargetRules.TryResolve(this, can, out target, out UseTargetRules.Failure targetFailure))
                {
                    UseTargetRules.SendFailure(this, targetFailure, TryResolveFightingTarget());
                    return RefusePerkAction(hash, ItemUseService.TargetRefusal(targetFailure), "target rules");
                }
            }
            else if (template.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells)
                && spells.Exists(spell => spell.Target is (int)ItemTarget.Target or (int)ItemTarget.Fightingtarget))
            {
                bool friendly = (can & CanFlags.ApplyOnFriendly) != 0;
                bool preferSelected = friendly
                    || template.Actions.Exists(action => action.ActionType == (int)ActionType.ToUse
                        && action.Requirements.Exists(requirement => (Operator)requirement.Operator == Operator.OnTarget));
                // A friendly action (Lay on Hands 215791) is used on whoever is selected, the player included.
                Character? resolved = ResolvePerkActionTarget(preferSelected, allowSelf: friendly);
                if (resolved == null)
                {
                    RequirementFeedback.SendText(this, "You need a target to use this.");
                    return RefusePerkAction(hash, ActionRefusal.Target, "no target");
                }

                // ...and only on a friendly one, as a friendly nano: never on a monster or an enemy.
                if (friendly && (can & CanFlags.ApplyOnHostile) == 0)
                {
                    Nanos.NanoCastRefusal friendlyRefusal = Nanos.NanoRuntime.FriendlyNanoTargetRefusal(this, resolved);
                    if (friendlyRefusal != Nanos.NanoCastRefusal.None)
                    {
                        Nanos.NanoRuntime.Refuse(this, friendlyRefusal);
                        return RefusePerkAction(hash, ActionRefusal.Target, "not a friendly target", resolved.Identity);
                    }
                }

                target = resolved;
            }

            var candidate = new PerkActionUse(hash, template, lowId, highId, quality, target);
            SyncCharState();
            string? failure = RevalidatePerkAction(candidate, starting: true);
            if (failure != null)
            {
                if (failure == OutOfRangeFailure)
                    RequirementFeedback.SendText(this, "Your target is out of range.");
                else if (failure == NoLineOfSightFailure)
                    RequirementFeedback.SendText(this, "Your target is not in line of sight.");
                else if (failure == NotAttackableFailure)
                    ClientFeedback.Send(this, CombatRules.IsPvpAttackBlocked(this, target)
                        ? "Feedback_PvpNotAllowedInThisDistrict"
                        : "Feedback_StartingAttackFailed");
                else if (failure == UseRequirementsFailure)
                    RequirementFeedback.SendIfUnmet(this, template, ActionType.ToUse,
                        stat => PerkActionStat(stat, target), ResolvePerkRequirement,
                        stat => target.Stats.Get(stat), resolveTarget: target.ResolveRequirement);
                if (failure == PerkLockedFailure && TryFindPerkActionLock(template, out int lockedPerk))
                    return RefusePerkAction(hash, ActionRefusal.Cooldown, failure, target.Identity,
                        new CooldownKey(CooldownKind.PerkLock, lockedPerk), PerkLocks.Remaining(lockedPerk, DateTime.UtcNow));
                return RefusePerkAction(hash, PerkFailureRefusal(failure), failure, target.Identity);
            }

            // A hostile perk action aimed at a player, or a friendly one on a PvP-enabled player, flags this player for PvP.
            if (!ReferenceEquals(target, this))
            {
                if (IsHostilePerkAction(template) || UseTargetRules.IsHostileTargeted(UseTargetRules.CanOf(template)))
                    PvpAttackerFlag.OnHostileAction(this, target);
                else
                    PvpAttackerFlag.OnFriendlyAction(this, target);
            }

            use = candidate;
            return true;
        }

        /// <summary>
        /// A stat as a perk action's ToUse criteria read it. TargetFacing is not stored: it is 1 while this player stands
        /// behind the action's target (Stab: [TargetFacing EqualTo 1]), 2 while in front of it (Groin Kick and Headbutt:
        /// [TargetFacing EqualTo 2]), and 0 on oneself.
        /// </summary>
        int PerkActionStat(CharacterStat stat, Character target)
            => stat == CharacterStat.TargetFacing
                ? (ReferenceEquals(target, this) ? 0 : SpecialAttacks.IsBehind(this, target) ? 1 : 2)
                : Stats.Get(stat);

        const string OutOfRangeFailure = "target out of range";

        const string NoLineOfSightFailure = "target not in line of sight";

        const string NotAttackableFailure = "target not attackable";

        const string UseRequirementsFailure = "use requirements failed";

        const string PerkLockedFailure = "perk locked";

        /// <summary>Module API 1.6: a perk action request refused before it was queued.</summary>
        bool RefusePerkAction(int hash, ActionRefusal refusal, string detail, Identity target = default,
            CooldownKey? cooldown = null, TimeSpan readyIn = default)
        {
            ModuleHooks.ActionAttempted(this, PlayerActionKind.Perk, hash, PlayerActionOutcome.Refused, refusal,
                target: target, cooldown: cooldown, readyIn: readyIn, detail: detail);
            return false;
        }

        /// <summary>The module refusal (API 1.6) for a <see cref="RevalidatePerkAction"/> failure.</summary>
        internal static ActionRefusal PerkFailureRefusal(string failure) => failure switch
        {
            OutOfRangeFailure => ActionRefusal.Range,
            NoLineOfSightFailure => ActionRefusal.LineOfSight,
            NotAttackableFailure or "target gone" or UseTargetRules.LostFightingTarget => ActionRefusal.Target,
            UseRequirementsFailure or "perk action no longer held" => ActionRefusal.Requirements,
            PerkLockedFailure => ActionRefusal.Cooldown,
            _ => ActionRefusal.Other
        };

        /// <summary>
        /// Gates checked when a perk action is asked for and again when its AttackDelay ends: still held, not locked, and
        /// a living, attackable target (the fighting target when the action needs one). ToUse requirements, AttackRange
        /// and line of sight only when <paramref name="starting"/>: met then, the action fires. Null when still valid.
        /// </summary>
        public string? RevalidatePerkAction(PerkActionUse use, bool starting)
        {
            ArgumentNullException.ThrowIfNull(use);
            if (Array.FindIndex(_perkActions, action => action.Hash == use.Hash) < 0)
                return "perk action no longer held";
            if (IsPerkActionLocked(use.Template))
                return PerkLockedFailure;
            if (starting && !use.Template.MeetsActionRequirements(stat => PerkActionStat(stat, use.Target),
                ActionType.ToUse, ItemTemplate.WithActionTarget(ResolvePerkRequirement, this, use.Target),
                stat => use.Target.Stats.Get(stat), ItemTemplate.WithActionTarget(use.Target.ResolveRequirement, this, use.Target)))
                return UseRequirementsFailure;
            if (!ReferenceEquals(use.Target, this))
            {
                if (use.Target.IsDead || !ReferenceEquals(use.Target.Playfield, Playfield))
                    return "target gone";
                CanFlags can = UseTargetRules.CanOf(use.Template);
                if ((IsHostilePerkAction(use.Template) || UseTargetRules.IsHostileTargeted(can))
                    && !CombatRules.CanAttack(this, use.Target))
                    return NotAttackableFailure;
                if (UseTargetRules.NeedsFightingTarget(can) && !ReferenceEquals(TryResolveFightingTarget(), use.Target))
                    return UseTargetRules.LostFightingTarget;
                if (starting && !ZoneEngine_New.Core.Movement.Net.LagCompensation.Reaches(this, use.Target, PerkActionRange(use.Template), out bool tooFar))
                    return tooFar ? OutOfRangeFailure : NoLineOfSightFailure;
            }

            return null;
        }

        /// <summary>
        /// A perk action that did not land (<see cref="PerkActionLands"/>), as live answers it straight away (capture
        /// 2026-10-02T13:02:33Z): "Target evaded your &lt;action&gt;!" (FormatFeedback 110/79653355 with the "evaded"
        /// reference and the action name), "Target resisted." (Feedback 110/205237300), then the template's OnFailure
        /// functions (Perforate / Pulverize LockPerk, sent as PerkUnavailable).
        /// </summary>
        public void FailPerkAction(PerkActionUse use, IInventoryRepository inventoryRepository)
        {
            ArgumentNullException.ThrowIfNull(use);
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            ClientFeedback.SendFormatted(this, ClientFeedback.TargetVerbYourAction,
                new ClientFeedback.TextReference(ClientFeedback.CategoryId, ClientFeedback.Evaded), use.Template.Name ?? string.Empty);
            ClientFeedback.Send(this, ClientFeedback.TargetResisted);
            Modules.ModuleHooks.CombatResolved(this, use.Target, AORebirth.Modules.Events.CombatSource.Perk, use.Hash,
                AORebirth.Modules.Events.CombatResult.Evaded, 0, 0);
            Modules.ModuleHooks.HealthMissed(this, use.Target, AORebirth.Modules.Events.HealthSource.Perk, use.LowId,
                AORebirth.Modules.Events.HealthResult.Evaded);
            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Begin(AORebirth.Modules.Events.HealthSource.Perk, use.LowId);
            use.Template.ExecuteSpells(EventType.OnFailure, use.Target, inventoryRepository, _items, source: this);
        }

        /// <summary>
        /// Performs a perk action that landed: its OnUse functions run with this player as the source and always hit;
        /// then it is announced as live does after the hit and feedback: TemplateAction PerkAction (low/high, QL,
        /// performer, target).
        /// </summary>
        public bool ExecutePerkAction(PerkActionUse use, IInventoryRepository inventoryRepository)
        {
            ArgumentNullException.ThrowIfNull(use);
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            using (Modules.HitOrigin.Begin(AORebirth.Modules.Events.HealthSource.Perk, use.LowId))
            {
                if (!use.Template.ExecuteOnUseSpells(use.Target, inventoryRepository, _items, source: this))
                    return false;
            }

            Character shown = ReferenceEquals(use.Target, this) ? TryResolveFightingTarget() ?? this : use.Target;
            var performed = new TemplateActionMessage
            {
                Identity = Identity,
                ItemLowId = use.LowId,
                ItemHighId = use.HighId,
                Quality = use.Quality,
                Count = 1,
                Action = TemplateActionType.PerkAction,
                Placement = Identity,
                Unknown3 = (int)shown.Identity.Type,
                Unknown4 = shown.Identity.Instance
            };
            Playfield?.GetRequiredService<PlayfieldLocality>().Announce(this, performed, includeSelf: true);
            return true;
        }

        /// <summary>
        /// Whether a perk action aimed at another character lands: the hostile-nano contest
        /// (<see cref="DamageCalculator.ResolveNanoLand"/>) without the nano-only 4% and target bar, this player's attack
        /// rating (the action's Attack skills weighted against this player, plus Add All Offense) against the target's
        /// defense rating (the action's Defend skills weighted against the target, plus Add All Defense) on the weapon
        /// hit curve. Pulverize: 2H Blunt 100% +
        /// AAO vs skill 155 at 85% + AAD. Self-only actions and actions without Attack or Defend skills always succeed.
        /// Decided when the action is used: live answers a miss at once, with no QueuePerk. A hard AR >= DR threshold
        /// had every Shade perk resisted by any mob whose check was higher (bugs #302, #385, #390).
        /// </summary>
        public bool PerkActionLands(PerkActionUse use)
        {
            if (ReferenceEquals(use.Target, this) || use.Template.Attack.Count == 0 || use.Template.Defend.Count == 0)
                return true;

            bool lands = DamageCalculator.ResolveNanoLand(this, use.Target, use.Template,
                out int attackRating, out int defenseRating, out int landChance, nanoLandBonus: false);
            if (!lands)
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Perk action resisted player={0} action={1} target={2} attack={3} defense={4} landChance={5}%",
                        Identity.Instance,
                        use.Template.Id,
                        use.Target.Identity.Instance,
                        attackRating,
                        defenseRating,
                        landChance));
            return lands;
        }

        /// <summary>Template AttackRange in meters; a missing or zero range means touch range.</summary>
        static double PerkActionRange(ItemTemplate template)
        {
            double range = template.Stats.TryGetValue(CharacterStat.AttackRange, out int value)
                ? StatCollection.Normalize(value)
                : 0;
            return range > 0 ? range : 1;
        }

        /// <summary>
        /// Explicit friendly/target criteria use selection; other actions prefer the fighting target. With
        /// <paramref name="allowSelf"/>, selecting yourself targets yourself.
        /// </summary>
        Character? ResolvePerkActionTarget(bool preferSelected = false, bool allowSelf = false)
        {
            Character? fighting = TryResolveFightingTarget();
            if (!preferSelected && fighting != null)
                return fighting;

            if (allowSelf && Target == Identity)
                return this;

            if (Target.Instance == 0 || Target == Identity || Playfield == null
                || !Playfield.GetRequiredService<DynelRegistry>().TryGet(Target, out Dynel? dynel)
                || dynel is not Character selected || selected.IsDead
                || ZoneEngine_New.Core.Playfield.Locality.LocalityVisibility.IsUnknownTo(this, selected))
                return preferSelected ? null : fighting;

            return selected;
        }

        /// <summary>
        /// An attack: an OnUse damage function (Hit, SpecialHit, DrainHit, AreaHit with a negative amount) aimed at
        /// the target. Such a perk action, like any attack, needs a target the player may engage (CombatRules).
        /// </summary>
        static bool IsHostilePerkAction(ItemTemplate template)
        {
            if (!template.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells))
                return false;

            foreach (ItemSpell spell in spells)
            {
                if (spell.Target is not ((int)ItemTarget.Target or (int)ItemTarget.Fightingtarget))
                    continue;
                if (!spell.Is(FunctionType.Hit) && !spell.Is(FunctionType.SpecialHit)
                    && !spell.Is(FunctionType.DrainHit) && !spell.Is(FunctionType.AreaHit))
                    continue;
                if (spell.TryReadInt(1, out int amount) && amount < 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True while a perk the action would lock (its OnUse LockPerk) is still locked, so a use cannot
        /// bypass the cooldown even when the action's ToUse criteria omit IsPerkUnlocked.
        /// </summary>
        bool IsPerkActionLocked(ItemTemplate template) => TryFindPerkActionLock(template, out _);

        /// <summary><see cref="IsPerkActionLocked"/>, naming the locked perk (for the module refusal).</summary>
        bool TryFindPerkActionLock(ItemTemplate template, out int lockedPerkId)
        {
            lockedPerkId = 0;
            if (!template.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells))
                return false;

            DateTime nowUtc = DateTime.UtcNow;
            foreach (ItemSpell spell in spells)
            {
                if (spell.Is(FunctionType.LockPerk)
                    && ItemUseFunctions.TryReadPerkLock(spell, out int perkId, out _)
                    && PerkLocks.IsLocked(perkId, nowUtc))
                {
                    lockedPerkId = perkId;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The granted template, or for a tiered action (PerkActions.json) the tier pair interpolated at the QL
        /// the player's weighted Attack skill reaches.
        /// </summary>
        (ItemTemplate Template, int LowId, int HighId, int Quality) ResolvePerkActionTemplate(PerkAction action)
        {
            if (!PerkActionCatalog.TryGet(action.Hash, out PerkActionDefinition definition) || definition.Tiers.Length == 0)
            {
                int id = action.ActionTemplateId;
                return (_items.CreateTemplate(id, id, quality: 1), id, id, 1);
            }

            IReadOnlyDictionary<CharacterStat, int> skills = definition.Skills
                ?? _items.CreateTemplate(definition.Tiers[0].LowId, definition.Tiers[0].LowId, definition.Tiers[0].LowQl).Attack;
            (PerkActionTier tier, int quality) = definition.Resolve(WeightedSkill(skills));
            return (_items.CreateTemplate(tier.LowId, tier.HighId, quality), tier.LowId, tier.HighId, quality);
        }

        /// <summary>
        /// Attack skill map (stat to percent) weighted against this player's skills. AMS (22) is the full attack rating
        /// of the wielded weapon (<see cref="DamageCalculator.ResolveAttackRating(Character)"/>), Add All Off. included.
        /// </summary>
        int WeightedSkill(IReadOnlyDictionary<CharacterStat, int> attack)
        {
            long total = 0;
            foreach ((CharacterStat stat, int percent) in attack)
            {
                int skill = stat == CharacterStat.AMS ? DamageCalculator.ResolveAttackRating(this) : Stats.GetOrZero(stat);
                total += (long)skill * percent;
            }
            return (int)Math.Clamp(total / 100, 0, int.MaxValue);
        }

        /// <summary>The 4-char hash argument as stored (int) or as text packed big-endian ("CNRE" = 0x434E5245).</summary>
        static bool TryReadPerkActionHash(ItemSpell spell, out int hash)
        {
            if (spell.TryReadInt(1, out hash))
                return true;
            if (!spell.TryReadString(1, out string text) || text.Length != 4)
                return false;

            hash = (text[0] << 24) | (text[1] << 16) | (text[2] << 8) | text[3];
            return true;
        }

        /// <summary>Applies the OnWear stat functions of every perk template as bonuses.</summary>
        void RebasePerks()
            => RebasePerks(Stats);

        /// <summary>
        /// Applies each trained perk whose ToWear requirements pass. The client counts a perk only while they do (a
        /// character below a perk's level keeps it trained but gets none of its bonuses), so the server matches it.
        /// </summary>
        void RebasePerks(StatCollection stats)
        {
            foreach (ItemTemplate perk in _perkTemplates)
            {
                if (!perk.MeetsActionRequirements(stat => stats.Get(stat), ActionType.ToWear, ResolvePerkRequirement))
                    continue;
                if (perk.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear))
                    StatModifierSpells.Apply(wear, stats, resolve: ResolvePerkRequirement);
            }
        }


        /// <summary>
        /// A perk's pulsing OnWear cast: Duration -1 with an Interval in centiseconds, e.g. Bureaucrat Directorship 223630
        /// TeamCastNano every 180 s and Commanding Presence 210931 every 60 s. Each tier's function requires HasPerk of its
        /// tier and not the next, so only the highest trained tier fires.
        /// </summary>
        readonly record struct PerkPulse(int PerkItemId, int SpellIndex, ItemTemplate Perk, ItemSpell Spell, TimeSpan Interval);

        const double CentisecondsPerMillisecond = 0.1;

        PerkPulse[] _perkPulses = [];
        DateTime[] _perkPulseDueUtc = [];
        DateTime _nextPerkPulseUtc = DateTime.MaxValue;

        /// <summary>
        /// Rebuilds the pulse list from <see cref="_perkTemplates"/> (one entry per perk item, though each trained tier
        /// lists it again). A pulse that was already scheduled keeps its time; a new one fires on the next tick.
        /// </summary>
        void RebasePerkPulses()
        {
            var previous = new Dictionary<(int, int), DateTime>();
            for (int i = 0; i < _perkPulses.Length; i++)
                previous[(_perkPulses[i].PerkItemId, _perkPulses[i].SpellIndex)] = _perkPulseDueUtc[i];

            var pulses = new List<PerkPulse>();
            var seen = new HashSet<int>();
            foreach (ItemTemplate perk in _perkTemplates)
            {
                if (!seen.Add(perk.Id) || !perk.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear))
                    continue;
                for (int i = 0; i < wear.Count; i++)
                {
                    ItemSpell spell = wear[i];
                    if (spell.TickCount < 0 && spell.TickInterval > 0
                        && (WearCastNano.IsCastFunction(spell) || IsPulseHit(spell)))
                        pulses.Add(new PerkPulse(perk.Id, i, perk, spell,
                            TimeSpan.FromMilliseconds(spell.TickInterval / CentisecondsPerMillisecond)));
                }
            }

            _perkPulses = pulses.ToArray();
            _perkPulseDueUtc = new DateTime[_perkPulses.Length];
            for (int i = 0; i < _perkPulses.Length; i++)
                _perkPulseDueUtc[i] = previous.TryGetValue((_perkPulses[i].PerkItemId, _perkPulses[i].SpellIndex), out DateTime due)
                    ? due : DateTime.MinValue;
            _nextPerkPulseUtc = _perkPulseDueUtc.Length == 0 ? DateTime.MaxValue : _perkPulseDueUtc.Min();
        }

        /// <summary>An OnWear Hit or SpecialHit with Duration -1 and an Interval: a stat the perk pulses on its wearer.</summary>
        static bool IsPulseHit(ItemSpell spell)
            => spell.Is(FunctionType.Hit) || spell.Is(FunctionType.SpecialHit);

        /// <summary>Fires each due perk pulse whose perk and function requirements pass, then schedules its next one.</summary>
        void TickPerkPulses()
        {
            if (_perkPulses.Length == 0 || IsDead || Playfield == null)
                return;
            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc < _nextPerkPulseUtc)
                return;
            IInventoryRepository? inventory = Playfield.GetService<IInventoryRepository>();
            if (inventory == null)
                return;

            DateTime next = DateTime.MaxValue;
            for (int i = 0; i < _perkPulses.Length; i++)
            {
                if (_perkPulseDueUtc[i] <= nowUtc)
                {
                    PerkPulse pulse = _perkPulses[i];
                    _perkPulseDueUtc[i] = nowUtc + pulse.Interval;
                    if (pulse.Perk.MeetsActionRequirements(stat => Stats.Get(stat), ActionType.ToWear, ResolvePerkRequirement)
                        && ItemTemplate.MeetsRequirements(pulse.Spell.Requirements, stat => Stats.Get(stat), ResolvePerkRequirement))
                    {
                        using (ZoneEngine_New.Core.Metrics.TickStallWatch.Enter("perk.pulse", pulse.PerkItemId))
                        {
                            if (IsPulseHit(pulse.Spell))
                                // A pulsing Hit on the wearer (Notum Siphon 223600: CurrentNano every 10 s, bug #259).
                                ItemUseFunctions.TryExecute(pulse.PerkItemId, this, this, pulse.Spell, inventory, _items,
                                    isTick: true, sourceTemplate: pulse.Perk);
                            else
                                Nanos.NanoCastFunctions.TryExecute(this, this, pulse.Spell, _items, inventory);
                        }
                    }
                }

                if (_perkPulseDueUtc[i] < next)
                    next = _perkPulseDueUtc[i];
            }

            _nextPerkPulseUtc = next;
        }

        /// <summary>
        /// Bit on <see cref="CharacterStat.SelectedTargetType"/> when the look-at target is an
        /// <see cref="NpcCharacter"/>. Item ToUse rows such as Health and Nano Stim require
        /// <c>NotBitAnd</c> this flag.
        /// </summary>
        const int SelectedTargetTypeNpcFlag = 16;

        /// <summary>Current look-at / selection target from the client.</summary>
        public Identity Target { get; private set; } = Identity.None;

        /// <summary>
        /// Updates look-at selection and mirrors NPC vs non-NPC onto SelectedTargetType bit 16.
        /// </summary>
        public void SetTarget(Identity target)
        {
            Target = target;
            StopAwaitingSight();

            int flags = Stats.GetOrZero(CharacterStat.SelectedTargetType) & ~SelectedTargetTypeNpcFlag;
            if (target.Instance != 0
                && Playfield != null
                && Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel)
                && dynel is NpcCharacter)
                flags |= SelectedTargetTypeNpcFlag;

            Stats.Set(CharacterStat.SelectedTargetType, flags, StatDetail.Base);
        }

        /// <summary>The selected NPC a quest step wants to be seen, selected while out of sight; null nearly always.</summary>
        internal NpcCharacter? AwaitedSight { get; private set; }

        /// <summary>When <see cref="AwaitedSight"/> is looked for again (<see cref="Quests.QuestService.RecheckAwaitedNpc"/>).</summary>
        internal DateTime NextSightCheckUtc { get; private set; }

        internal void AwaitSightOf(NpcCharacter npc, DateTime nextCheckUtc)
        {
            AwaitedSight = npc;
            NextSightCheckUtc = nextCheckUtc;
        }

        internal void StopAwaitingSight() => AwaitedSight = null;

        internal IZoneLogger Logger { get; set; }

        MindControlDriver? _mindControl;

        /// <summary>What this player does while mind controlled.</summary>
        public MindControlDriver MindControl => _mindControl ??= new MindControlDriver(this);

        /// <summary>
        /// rubi-ka.org bug #708: a teleport out of a fight had succeeded, a hit later in the same tick still killed the
        /// player, and the dead character was moved to the Grid and from there to reclaim.
        /// </summary>
        public override bool IsLeavingPlayfield => IsPhasing || Session is { IsMoveAccepted: true };

        public override void OnDeath(Character? killer = null)
        {
            if (IsDead)
                return;

            base.OnDeath(killer);
            ApplyDeathXpLoss(killer);
            _respawnObserversCleared = false;
            _respawnPending = true;
            _respawnRemainingSeconds = RespawnGracePeriodMilliseconds / 1000.0;
            _diedAtUtc = DateTime.UtcNow;
        }

        public override void Revive()
        {
            _respawnPending = false;
            base.Revive();
        }

        /// <summary>
        /// Official client requests respawn with <see cref="CharacterActionType.Die"/> after death.
        /// Grace still applies; a request before 3s waits, a request after 3s runs immediately.
        /// </summary>
        internal void RequestRespawn()
        {
            if (!_respawnPending && !IsDead)
                return;

            if (!IsRespawnGraceElapsed())
                return;

            _respawnPending = false;
            TryRespawn();
        }

        public override void Tick(double deltaTime)
        {
            base.Tick(deltaTime);
            ZoneEngine_New.Core.Metrics.TickStallWatch.Stage("player.tick", Identity.Instance);
            if (_linkDeadStopPending)
            {
                _linkDeadStopPending = false;
                StopInPlace();
            }

            MindControl.Tick(DateTime.UtcNow);
            TickPerkLocks();
            TickPerkPulses();
            TickSelfTermination();
            SuppressionGas.Update(this, DateTime.UtcNow);
            if (AwaitedSight != null)
                Playfield?.GetService<Quests.QuestService>()?.RecheckAwaitedNpc(this);
            if (QuestLog?.Quests.Values.Any(quest => quest.IsRewardPending
                || quest.IsActive && quest.NpcObjectiveCommitPending) == true)
                Playfield?.GetService<Quests.QuestService>()?.RetryPendingRewards(this);
            if (!_respawnPending)
                return;

            _respawnRemainingSeconds -= deltaTime;
            if (!IsRespawnGraceElapsed())
                return;

            _respawnPending = false;
            TryRespawn();
        }

        /// <summary>PvP grace on entering suppression gas that allows PvP, disgrace on leaving it.</summary>
        public ZoneEngine_New.Core.Playfield.SuppressionGasPeriod SuppressionGas { get; } = new();

        /// <summary>How long /terminate waits before the character dies.</summary>
        public static readonly TimeSpan SelfTerminationDelay = TimeSpan.FromMinutes(1);

        DateTime? _selfTerminateAtUtc;
        Playfield? _selfTerminatePlayfield;

        public bool IsSelfTerminating => _selfTerminateAtUtc != null;

        /// <summary>GmLevel above 0, as <see cref="Characters.CharacterHydrationValidator"/> judges it.</summary>
        public bool IsGm => Stats.GetOrZero(CharacterStat.GmLevel) > 0;

        AORebirth.Core.Security.StaffAccess _access = AORebirth.Core.Security.StaffAccess.None;

        /// <summary>
        /// The account's GM roles resolved against Config/GmRoles.json: what GM commands and actions it may use. Set at
        /// hydration and replaced whole when a role is granted or revoked; immutable, so readers see one or the other.
        /// </summary>
        public AORebirth.Core.Security.StaffAccess Access
        {
            get => System.Threading.Volatile.Read(ref _access);
            set => System.Threading.Volatile.Write(ref _access, value ?? AORebirth.Core.Security.StaffAccess.None);
        }

        string? _staffUnlockedLogin;

        /// <summary>The login (<see cref="IZoneSession.LoginKey"/>) that entered the account's GM PIN; null when none did.</summary>
        internal string? StaffUnlockedLogin
        {
            get => System.Threading.Volatile.Read(ref _staffUnlockedLogin);
            set => System.Threading.Volatile.Write(ref _staffUnlockedLogin, value);
        }

        /// <summary>Whether the login playing the character now entered the account's GM PIN.</summary>
        internal bool IsStaffUnlocked => StaffUnlockedLogin is { Length: > 0 } key && Session is { } session
            && string.Equals(key, session.LoginKey, StringComparison.Ordinal);

        /// <summary>Whether GM roles must give this character nothing now: a PIN is needed and this login has not entered it.</summary>
        internal bool StaffRolesLocked => AORebirth.Core.Security.StaffPin.Required && !IsStaffUnlocked;

        /// <summary>
        /// EXPLOIT guard: a login taking over a character still in play got the GM roles the login before it had unlocked,
        /// with nothing but the password. Another login starts locked, before anything is sent to it.
        /// </summary>
        void LockStaffRolesForNewLogin()
        {
            if (IsStaffUnlocked)
                return;
            StaffUnlockedLogin = null;
            if (!StaffRolesLocked || Access.Roles.Count == 0 || Access.Catalog is not { } catalog)
                return;
            Access = catalog.Resolve(Access.Held, locked: true);
            Stats.Set(CharacterStat.GmLevel, Access.GmLevel, StatDetail.Base, dirty: true);
        }

        /// <summary>Shows or hides a character hidden with <c>.visibility off</c> after its roles were locked or unlocked.</summary>
        internal void ReconcileHidden()
        {
            if (IsHiddenCharacter(Identity.Instance) && Playfield is ZoneEngine_New.Core.Playfield.Playfield playfield)
                playfield.GetRequiredService<PlayfieldLocality>().ReconcileVisibility(this);
        }

        /// <summary>Staff who entered with locked roles: seen again if they were hidden, and told how to unlock.</summary>
        internal void SendStaffLockNotice()
        {
            if (!Access.Locked)
                return;
            ReconcileHidden();
            if (Session is { } session)
                ZoneEngine_New.Core.Commands.GmCommandFeedback.Send(session, this,
                    "Your GM roles are locked. Type .pin and your PIN; in a tell or a chat channel it unlocks chat too. "
                    + "If you have no PIN yet, the one you type becomes yours.");
        }

        /// <summary>Characters (by id) hidden with <c>.visibility off</c>; kept per character until the engine restarts.</summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> HiddenCharacters = new();

        /// <summary>
        /// <c>.visibility off</c>: this character is not spawned on players' clients at all (GMs still see it), like a
        /// sneaker they cannot perceive. It survives zoning and relogging, not an engine restart.
        /// </summary>
        /// <summary>Whether character <paramref name="characterId"/> is hidden with <c>.visibility off</c>.</summary>
        public static bool IsHiddenCharacter(int characterId) => HiddenCharacters.ContainsKey(characterId);

        public bool HiddenFromPlayers
        {
            // EXPLOIT guard: not while the GM roles that hid it are locked, or a stolen password alone played a character
            // no player sees and no NPC attacks.
            get => HiddenCharacters.ContainsKey(Identity.Instance) && !Access.Locked;
            set
            {
                if (value)
                    HiddenCharacters[Identity.Instance] = 0;
                else
                    HiddenCharacters.TryRemove(Identity.Instance, out _);
            }
        }

        /// <summary>
        /// /terminate: the character dies <see cref="SelfTerminationDelay"/> from now unless it zones, logs off or dies
        /// first. False when it is dead or already counting down.
        /// </summary>
        public bool BeginSelfTermination(DateTime nowUtc)
        {
            if (IsDead || _selfTerminateAtUtc != null || Playfield == null)
                return false;

            _selfTerminateAtUtc = nowUtc + SelfTerminationDelay;
            _selfTerminatePlayfield = Playfield;
            return true;
        }

        public void CancelSelfTermination()
        {
            _selfTerminateAtUtc = null;
            _selfTerminatePlayfield = null;
        }

        void TickSelfTermination()
        {
            if (_selfTerminateAtUtc is not DateTime at)
                return;

            // Leaving the playfield (zoning, logging off), dropping link-dead or dying some other way ends the countdown.
            if (IsDead || ConnectionPhase == PlayerConnectionPhase.LinkDead
                || !ReferenceEquals(Playfield, _selfTerminatePlayfield))
            {
                CancelSelfTermination();
                return;
            }

            if (DateTime.UtcNow < at)
                return;

            CancelSelfTermination();
            // Retail (capture 2026-10-20T18:12:17Z): DeathReason 1 ("You died of self termination!"), then Death 504.
            Session?.Send(new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.DeathReason,
                Target = Identity.None,
                Parameter1 = 0,
                Parameter2 = SelfTerminationDeathReason
            });
            _selfTerminationDeath = true;
            try
            {
                // A live Health write to 0 kills (Character.OnStatChanged).
                Stats.Set(CharacterStat.Health, 0, StatDetail.Base, dirty: true);
            }
            finally
            {
                _selfTerminationDeath = false;
            }
        }

        const int SelfTerminationDeathReason = 1;
        const int SelfTerminationDeathAnimationKey = 504;
        bool _selfTerminationDeath;

        protected override int DeathAnimationKey
            => _selfTerminationDeath ? SelfTerminationDeathAnimationKey : base.DeathAnimationKey;

        bool IsRespawnGraceElapsed()
            => _respawnRemainingSeconds <= 0.0
                || (DateTime.UtcNow - _diedAtUtc).TotalSeconds >= RespawnGracePeriodMilliseconds / 1000.0;

        /// <summary>
        /// Set when the normal respawn could not be resolved: the character comes back at the stuck location (Gameplay.json
        /// stuckLocation) instead. Kept until the revive lands, across any wait for that playfield to build.
        /// </summary>
        bool _respawnAtStuckLocation;

        void TryRespawn()
        {
            try
            {
                Respawn();
                SaveState.MarkDirty();
            }
            catch (Exception exception) when (!_respawnAtStuckLocation)
            {
                // A respawn that cannot be resolved (a save point whose playfield is gone, no respawn configured) must
                // not leave the character dead: forget the save point and send them to the stuck location.
                Logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Player respawn failed character={0} savePointPf={1}; respawning at the stuck location.",
                    Identity.Instance, Stats.GetOrZero(CharacterStat.ResurrectDest, StatDetail.Base)));
                Stats.Set(CharacterStat.ResurrectDest, 0, StatDetail.Base);
                _respawnAtStuckLocation = true;
                TryRespawn();
            }
            catch (Exception exception)
            {
                _respawnAtStuckLocation = false;
                Logger.Error(exception, "Player respawn at the stuck location failed character=" + Identity.Instance + ".");
            }
        }

        /// <summary>
        /// A character leaving the world dead (or before its respawn ran: a logout, a client crash that times out) is
        /// saved as the respawn would have left it: alive at full health, at its respawn destination. Saved dead it came
        /// back at the corpse with 0 HP, alive on the server, dead on the client, and its respawn request was ignored.
        /// Returns where to store the character, or null to keep it where it stands (alive, no respawn resolved).
        /// </summary>
        internal (int Playfield, Vector3 Landing)? SettleDeathForLogout()
        {
            if (!IsDead && !_respawnPending)
                return null;

            (int Playfield, Vector3 Landing)? destination = null;
            if (Playfield is Playfield playfield)
            {
                try
                {
                    destination = ResolveRespawn(playfield);
                }
                catch (Exception exception) when (!_respawnAtStuckLocation)
                {
                    Logger.Error(exception, "Logout respawn failed character=" + Identity.Instance + "; using the stuck location.");
                    Stats.Set(CharacterStat.ResurrectDest, 0, StatDetail.Base);
                    _respawnAtStuckLocation = true;
                    try
                    {
                        destination = ResolveRespawn(playfield);
                    }
                    catch (Exception stuckException)
                    {
                        Logger.Error(stuckException, "Logout respawn at the stuck location failed character=" + Identity.Instance + ".");
                    }
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, "Logout respawn at the stuck location failed character=" + Identity.Instance + ".");
                }
            }

            _respawnObserversCleared = false;
            _respawnAtStuckLocation = false;
            Revive();
            if (destination != null)
            {
                // As a respawn elsewhere: not a proxy entry, so an exit there does not lead back through the old entrance.
                Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
                Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);
            }

            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Death settled on logout character={0} respawnPf={1}",
                Identity.Instance, destination?.Playfield ?? 0));
            return destination;
        }

        /// <summary>
        /// A character that left the world dead (saved at 0 HP before its death was settled) entered at 0 HP. It is
        /// respawned the way a death is settled in game, on its next tick: full health at its respawn destination, not
        /// left alive at 0 HP or a token 1% where it fell. Call once the character is in play.
        /// </summary>
        internal void RespawnIfLoggedOutDead()
        {
            if (IsDead || _respawnPending || Playfield == null || Stats.GetOrZero(CharacterStat.Health) > 0)
                return;

            MarkDeadAwaitingRespawn();
            _respawnObserversCleared = false;
            _respawnPending = true;
            _respawnRemainingSeconds = 0;
            Logger.Info("Logged out dead; respawning at login character=" + Identity.Instance.ToString(CultureInfo.InvariantCulture) + ".");
        }

        /// <summary>
        /// Where a death brings this character back: the stuck location after a failed resolution, else the last save
        /// point, else the new-character start (Arete Landing), else Respawn.json. Throws when none is configured.
        /// </summary>
        (int Playfield, Vector3 Landing) ResolveRespawn(Playfield playfield)
        {
            if (_respawnAtStuckLocation)
            {
                if (playfield.GetService<GameplaySettings>()?.StuckLocation is not GameplayLocation stuck || !stuck.IsValid)
                    throw new InvalidOperationException("No stuck location is configured.");
                return (stuck.Playfield, new Vector3(stuck.X, stuck.Y, stuck.Z));
            }

            return ResolveSavePointDestination(playfield);
        }

        /// <summary>
        /// The character's save point (an insurance terminal's SaveChar), else the new-character start (Arete Landing),
        /// else Respawn.json. Throws when none is configured.
        /// </summary>
        internal (int Playfield, Vector3 Landing) ResolveSavePointDestination(Playfield playfield)
        {
            ArgumentNullException.ThrowIfNull(playfield);
            if (TryGetSavePoint(out int savedPlayfield, out Vector3 saved))
                return (savedPlayfield, saved);

            RespawnContentCatalog respawn = playfield.GetRequiredService<IGameData>().RespawnContent;
            if (respawn.StartPlayfieldId > 0 && respawn.StartPosition is { Length: 3 } start)
                return (respawn.StartPlayfieldId, new Vector3(start[0], start[1], start[2]));

            if (respawn.PlayfieldId <= 0 || respawn.Position is not { Length: 3 })
                throw new InvalidOperationException("No respawn destination is configured.");
            return (respawn.PlayfieldId, new Vector3(respawn.Position[0], respawn.Position[1], respawn.Position[2]));
        }

        /// <summary>
        /// Remembers where this character stands as its save point (an insurance terminal's SaveChar): death brings it
        /// back here (live 2026-10-07: saved at the Arete Cell Structure Scanner, killed, N3Teleport to the same spot).
        /// Kept in server-only stats (never sent, so not marked for the wire; the base change marks the character for
        /// saving): ResurrectDest = playfield, SavePointX / SavePointY / SavePointZ in centimetres.
        /// </summary>
        public void StoreSavePoint()
        {
            if (Playfield == null)
                return;

            StoreSavePoint(Playfield.PlaceId, Position);
        }

        /// <summary>Remembers <paramref name="position"/> on <paramref name="playfieldId"/> as the save point.</summary>
        public void StoreSavePoint(int playfieldId, Vector3 position)
        {
            if (playfieldId <= 0)
                return;

            Stats.Set(CharacterStat.ResurrectDest, playfieldId, StatDetail.Base);
            Stats.Set(CharacterStat.SavePointX, ToCentimetres(position.x), StatDetail.Base);
            Stats.Set(CharacterStat.SavePointY, ToCentimetres(position.y), StatDetail.Base);
            Stats.Set(CharacterStat.SavePointZ, ToCentimetres(position.z), StatDetail.Base);
            SaveState.MarkDirty();
            Logger.Info(string.Format(CultureInfo.InvariantCulture, "Save point character={0} pf={1} at ({2},{3},{4})",
                Identity.Instance, playfieldId, position.xf, position.yf, position.zf));
        }

        /// <summary>
        /// A coordinate as whole centimetres for an int stat: rounded, not truncated, so a save point is never off by a
        /// full centimetre, and clamped so a corrupt position cannot overflow the stat.
        /// </summary>
        static int ToCentimetres(double metres)
            => double.IsFinite(metres) ? (int)Math.Clamp(Math.Round(metres * 100), int.MinValue, int.MaxValue) : 0;

        /// <summary>
        /// An insurance terminal's save (SaveChar), as live did it (2026-10-07, Arete Cell Structure Scanner, level 4):
        /// Cash down by level x 100 and "400 credits were deducted from your account.", then the save point, then
        /// "Character stored. 1235 XP saved." where the number is the XP earned since the last save (or since the start
        /// of the level, which saves itself). A character that cannot pay is not saved.
        /// </summary>
        /// <param name="terminal">The save terminal, for the fee's module audit source (module API 1.17).</param>
        public bool InsuranceSave(AORebirth.Modules.Events.StatChangeSource terminal = default)
        {
            IGameData? gameData = Playfield?.GetService<IGameData>();
            if (gameData == null)
                return false;

            int level = Stats.GetOrOne(CharacterStat.Level);
            int fee = level * 100;
            int cash = Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);
            if (cash < fee)
            {
                ClientFeedback.SendFormatted(this, ClientFeedback.PlainText,
                    string.Format(CultureInfo.InvariantCulture, "Saving costs {0} credits.", fee));
                return false;
            }

            using (Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.Fee, terminal))
                Stats.Set(CharacterStat.Cash, cash - fee, StatDetail.Base, dirty: true);
            FlushDirtyStats();
            ClientFeedback.SendFormatted(this, ClientFeedback.CreditsDeducted, fee);

            StoreSavePoint();

            // At a shadowlevel the save stores SK: "Character stored. %d Shadowknowledge saved."
            int xp = Stats.GetOrZero(ProgressStat, StatDetail.Base);
            int saved = Math.Max(0, xp - SavedXpWatermark(gameData));
            Stats.Set(CharacterStat.SavedXP, xp, StatDetail.Base, dirty: true);
            FlushDirtyStats();
            SaveState.MarkDirty();
            ClientFeedback.SendFormatted(this,
                IsShadowLevel ? ClientFeedback.CharacterStoredShadowKnowledge : ClientFeedback.CharacterStored, saved);
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Insurance save character={0} level={1} fee={2} xp={3} saved={4} deathPool={5}",
                Identity.Instance, level, fee, xp, saved, Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base)));
            return true;
        }

        /// <summary>
        /// A free save where the character stands (SaveHere), as the Redeemed Tree of Life 227385 does: "This ancient
        /// tree will work as a Cell Structure Scanner", so the save point and the XP a death cannot take are both stored,
        /// but nothing is charged. The template's own SystemText row says "Character saved".
        /// </summary>
        public bool SaveHere()
        {
            if (Playfield == null)
                return false;

            StoreSavePoint();
            int xp = Stats.GetOrZero(ProgressStat, StatDetail.Base);
            Stats.Set(CharacterStat.SavedXP, xp, StatDetail.Base, dirty: true);
            FlushDirtyStats();
            SaveState.MarkDirty();
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Free save character={0} xp={1}", Identity.Instance, xp));
            return true;
        }

        /// <summary>
        /// The XP a death cannot take: the last insurance save, or the start of the current level if later. A save above
        /// the current XP cannot be real (a save stores the XP of the moment, and a death never goes below it), so it counts
        /// as no save: one such stale value (2076225398 on a level 21 character) made every death free. At a shadowlevel
        /// it is SK (the save, or the SK the level starts at); an XP save from before 200 is above the SK and counts as none.
        /// </summary>
        int SavedXpWatermark(IGameData gameData)
        {
            int floor = gameData.TryGetXpLevel(Stats.GetOrOne(CharacterStat.Level), out XpLevelEntry entry)
                ? LevelBounds(gameData, entry).Last
                : 0;
            int saved = Stats.GetOrZero(CharacterStat.SavedXP, StatDetail.Base);
            int xp = Stats.GetOrZero(ProgressStat, StatDetail.Base);
            return StatCollection.IsUnset(saved) || saved > xp ? floor : Math.Max(floor, saved);
        }

        /// <summary>
        /// A death takes the XP earned since the last save (never below the level's start; nothing below Gameplay.json
        /// xp.deathXpLossGraceLevel). At a shadowlevel it takes SK the same way (live keeps a pool of lost SK: 517 on a
        /// level 200, capture 2026-11-29T06:17:19Z). The loss goes into the death pool, which later kills give back
        /// (<see cref="TakeDeathPoolRecovery"/>).
        /// </summary>
        void ApplyDeathXpLoss(Character? killer)
        {
            IGameData? gameData = Playfield?.GetService<IGameData>();
            int level = Stats.GetOrOne(CharacterStat.Level);
            if (gameData == null || level < XpRules.DeathXpLossGraceLevel)
                return;

            CharacterStat progress = ProgressStat;
            int xp = Stats.GetOrZero(progress, StatDetail.Base);
            int keep = Math.Min(xp, SavedXpWatermark(gameData));
            int lost = xp - keep;
            if (lost <= 0)
                return;

            using (Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.Death, Modules.ModuleHooks.SourceOf(killer)))
                Stats.Set(progress, keep, StatDetail.Base, dirty: true);
            int pool = AddToDeathXpPool(lost);
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Death {6} loss character={0} level={1} xp={2}->{3} lost={4} pool={5}",
                Identity.Instance, level, xp, keep, lost, pool, progress == CharacterStat.SK ? "SK" : "XP"));
        }

        /// <summary>
        /// Adds <paramref name="xp"/> to the death pool (XP lost on a death, or earned with XP gain turned off) and tells
        /// the client: "This XP was added to the pool of unsaved experience points … Your current pool … is N." (live
        /// capture 2026-10-27T16:10:11Z, after the UnsavedXP stat). Returns the new pool.
        /// </summary>
        internal int AddToDeathXpPool(int xp)
        {
            int pool = Math.Max(0, Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base));
            if (xp <= 0)
                return pool;

            int grown = (int)Math.Min(int.MaxValue, (long)pool + xp);
            SetDeathXpPool(grown);
            FlushDirtyStats();
            SaveState.MarkDirty();
            ClientFeedback.SendFormatted(this,
                IsShadowLevel ? ClientFeedback.DeathShadowKnowledgeAddedToPool : ClientFeedback.DeathXpAddedToPool, grown);
            return grown;
        }

        /// <summary>At level 200 or above: progress is Shadow Knowledge, and the death pool and saves count SK.</summary>
        bool IsShadowLevel => Stats.GetOrOne(CharacterStat.Level) >= ShadowLevelStart;

        /// <summary>The stat a death takes from and a save stores: SK at a shadowlevel, XP below.</summary>
        CharacterStat ProgressStat => IsShadowLevel ? CharacterStat.SK : CharacterStat.XP;

        /// <summary>
        /// Crossing 200 wipes the death pool: lost XP does not come back as SK (live), and lost SK set back below 200
        /// does not come back as XP.
        /// </summary>
        internal void WipeDeathPool()
        {
            if (Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base) == 0
                && Stats.GetOrZero(CharacterStat.UnsavedXP, StatDetail.Base) == 0)
                return;

            SetDeathXpPool(0);
            SaveState.MarkDirty();
        }

        /// <summary>
        /// The XP one kill, quest or daily reward gives back from the death pool, taken out of it: Gameplay.json xp.defaultXpPoolRecoveryPercent
        /// plus Regain XP Percentage (stat 593) of the grant's own XP <paramref name="killXp"/>, at least 1, at most what
        /// is left. Live gives back half with no bonus (capture 2026-10-27T16:10:51Z: a 662 XP kill recouped 331, the pool
        /// going 691 to 360). Regain XP Percentage comes from Insurance Claim (+50 to +150), Insurance Agent (+280 to +650),
        /// Explorer (+10 to +40) and similar; it adds percentage points to the default. 0 when the sum is 0.
        /// </summary>
        /// At a shadowlevel the pool is lost SK: <paramref name="divider"/> (xp.xpPerShadowKnowledge) turns the kill's XP
        /// share into SK, still at least 1 (live: a grey kill at 200 recouped 1, capture 2026-11-29T06:18:56Z).
        internal int TakeDeathPoolRecovery(int killXp, int divider = 1)
        {
            int pool = Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base);
            long percent = (long)XpRules.DefaultXpPoolRecoveryPercent + Math.Max(0, Stats.GetOrZero(CharacterStat.RegainXPPercentage));
            if (pool <= 0 || percent <= 0 || killXp <= 0)
                return 0;

            int recovered = (int)Math.Min(pool, Math.Max(1L, (long)killXp * percent / 100 / Math.Max(1, divider)));
            SetDeathXpPool(pool - recovered);
            return recovered;
        }

        /// <summary>
        /// The death pool. The client is shown it as UnsavedXP (live sends the stat before the XP stat on every change),
        /// the server keeps its own copy in DeathXpPool.
        /// </summary>
        void SetDeathXpPool(int pool)
        {
            Stats.Set(CharacterStat.DeathXpPool, pool, StatDetail.Base);
            Stats.Set(CharacterStat.UnsavedXP, pool, StatDetail.Base, dirty: true);
        }

        /// <summary>The stored save point, if any (see <see cref="StoreSavePoint"/>).</summary>
        bool TryGetSavePoint(out int playfieldId, out Vector3 position)
        {
            playfieldId = Stats.GetOrZero(CharacterStat.ResurrectDest, StatDetail.Base);
            position = new Vector3(
                Stats.GetOrZero(CharacterStat.SavePointX, StatDetail.Base) / 100.0,
                Stats.GetOrZero(CharacterStat.SavePointY, StatDetail.Base) / 100.0,
                Stats.GetOrZero(CharacterStat.SavePointZ, StatDetail.Base) / 100.0);
            // Unset reads as the client's 1234567890 sentinel or 0; a real playfield id is small.
            return playfieldId > 0 && playfieldId < 1_000_000;
        }

        void Respawn()
        {
            Playfield? playfield = Playfield;
            if (playfield == null)
            { Revive(); return; }

            (int respawnPlayfield, Vector3 landing) = ResolveRespawn(playfield);
            // Of a playfield in phases the one this player belongs in; their own when it is the one they died in.
            int respawnPhase = playfield.GetRequiredService<PlayfieldManager>().Phases?.Route(respawnPlayfield, Identity.Instance, this) ?? respawnPlayfield;

            // Never build the respawn playfield on this tick: stay dead while it builds in the background, and
            // respawn once it is ready.
            PlayfieldManager manager = playfield.GetRequiredService<PlayfieldManager>();
            if (playfield.PlaceId != respawnPlayfield && !manager.TryGet(respawnPhase, out _))
            {
                bool queued = manager.WithPlayfield(respawnPlayfield, this, _ =>
                {
                    if (IsDead && Playfield != null)
                        TryRespawn();
                }, new ZoneEngine_New.Core.World.RemoteArrival(landing, Kind: AORebirth.World.Contracts.V1.ArrivalKind.ArrivalRespawn,
                    Prepare: () =>
                    {
                        // The respawn point runs on another zone instance: revive here, then move there alive.
                        if (!IsDead || Playfield == null) return false;
                        _respawnObserversCleared = false;
                        _respawnAtStuckLocation = false;
                        Revive();
                        AnnounceDeathCleared();
                        Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
                        Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);
                        return true;
                    }));

                // Another move is already waiting on a build: try again next tick rather than drop the respawn.
                if (!queued)
                {
                    _respawnPending = true;
                    _respawnRemainingSeconds = 0;
                }

                return;
            }

            // In-zone respawn: observers in range keep the dead copy unless it is despawned, and they only show the
            // fresh spawn when it comes on a later tick than the despawn. Despawn now, respawn next tick.
            if (playfield.PlaceId == respawnPlayfield && !_respawnObserversCleared)
            {
                playfield.GetRequiredService<PlayfieldLocality>().DespawnForObservers(this);
                _respawnObserversCleared = true;
                _respawnPending = true;
                _respawnRemainingSeconds = 0;
                return;
            }

            _respawnObserversCleared = false;
            _respawnAtStuckLocation = false;
            Revive();

            Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Player respawn character={0} to ({1},{2},{3}) pf={4}",
                    Identity.Instance,
                    landing.xf,
                    landing.yf,
                    landing.zf,
                    respawnPlayfield));

            if (playfield.PlaceId == respawnPlayfield)
            {
                playfield.GetRequiredService<SpawnService>().CompleteSamePlayfieldDeathRespawn(this, landing);
                return;
            }

            AnnounceDeathCleared();

            // Respawning elsewhere is not a proxy entry: an exit there must not send this character back through the
            // entrance they took before dying.
            Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);

            PlayfieldAdmission destinationAdmission = manager.AcquirePlayfield(respawnPhase, Identity.Instance);
            Playfield destination = destinationAdmission.Playfield;
            if (Session != null)
            {
                using (destinationAdmission)
                {
                    // A move already on its way (a zone crossing as the character died) carries them; the respawn stands down.
                    if (!Session.IsTransferring)
                        Session.TransferToPlayfield(destination, landing);
                }

                return;
            }

            // No client (link-dead): leave on this tick, arrive on the destination's own tick. The destination's
            // admission is held until the arrival has run, so it cannot retire with the character in transit.
            Vector3 origin = new Vector3(Position.x, Position.y, Position.z);
            Quaternion originHeading = new Quaternion(Rotation.x, Rotation.y, Rotation.z, Rotation.w);
            playfield.GetRequiredService<SpawnService>().SaveBeforeTransfer(this);
            playfield.LeaveTransferredPlayer(this);
            bool arrivalQueued;
            try
            {
                arrivalQueued = destination.Dispatch(() =>
                {
                    using (destinationAdmission)
                        ArriveAfterSessionlessRespawn(playfield, destination, landing, origin, originHeading);
                });
            }
            catch
            {
                destinationAdmission.Dispose();
                throw;
            }

            if (!arrivalQueued)
            {
                destinationAdmission.Dispose();
                ReturnAfterSessionlessRespawn(playfield, origin, originHeading);
            }
        }

        /// <summary>Destination tick: the link-dead character arrives where it respawned, or goes back where it died.</summary>
        void ArriveAfterSessionlessRespawn(Playfield source, Playfield destination, Vector3 landing, Vector3 origin, Quaternion originHeading)
        {
            if (Playfield != null)
                return;

            if (!destination.IsDisposed && destination.IsAuthoritativePlayer(this))
            {
                try
                {
                    destination.ArriveTransferredPlayer(this, landing);
                    return;
                }
                catch (Exception exception)
                {
                    destination.RemovePartialTransferArrival(this);
                    destination.ReportTransferFailure(this, exception);
                }
            }

            if (!source.Dispatch(() => ReturnAfterSessionlessRespawn(source, origin, originHeading)))
                source.ReportTransferFailure(this, new InvalidOperationException("Respawn source no longer accepts the returning character."));
        }

        /// <summary>Source tick: puts a link-dead character whose respawn could not arrive back where it died, alive.</summary>
        void ReturnAfterSessionlessRespawn(Playfield source, Vector3 origin, Quaternion originHeading)
        {
            lock (PersistenceGate)
            {
                if (Playfield != null || !source.CanRestoreTransfer(this))
                    return;

                source.RestoreTransfer(this, origin, originHeading);
            }
        }

        void AnnounceDeathCleared() => SendDeathRespawnAction();

        internal void SendDeathRespawnAction()
        {
            IZoneSession? session = Session;
            if (session == null)
                return;

            session.Send(
                new CharacterActionMessage
                {
                    Identity = Identity,
                    Unknown = 0x00,
                    Action = CharacterActionType.DeathRespawn,
                    Unknown1 = 0,
                    Target = Identity.None,
                    Parameter1 = DeathRespawnActionParameter1,
                    Parameter2 = DeathRespawnActionParameter2,
                    Unknown2 = string.Empty
                });
        }

        bool _inFullRebase;

        /// <summary>Bonus rebuilds allowed for worn OE levels to settle. Each item can rise at most four levels.</summary>
        const int MaxOverEquipPasses = 8;

        public override void Rebase()
        {
            _inFullRebase = true;
            try
            {
                RebaseStats();
                RebaseWeapons();
            }
            finally
            {
                _inFullRebase = false;
            }

            AnnounceAppearanceIfChanged();
        }

        public override void RebaseStats()
        {
            int previousShape = Stats.GetOrZero(CharacterStat.MonsterData);
            int previousScale = Stats.GetOrZero(CharacterStat.Scale);
            // Bonuses first: skill trickle, max health and max nano read the full (base + bonus)
            // ability values, so equipment and buffs have to be in place before those are
            // recomputed. Worn appearance follows the bonus pass because its spells carry stat
            // requirements.
            // The client judges each worn item's OE level on the current skills, which already carry the other OE
            // items' penalties, and re-judges whenever they change (Gamecode.dll FUN_1004d003 / FUN_10081e10). Starting
            // from every item at full strength, the bonus layers are rebuilt until no item's level changes. Penalties
            // shrink bonuses, so levels normally only rise; the pass cap ends the rare oscillation a penalised negative
            // modifier could cause.
            if (Inventory.IsHydrated)
                Inventory.ResetOverEquip();
            ApplyBonusLayers();
            for (int pass = 0; pass < MaxOverEquipPasses && Inventory.IsHydrated && Inventory.ApplyOverEquip(Stats); pass++)
                ApplyBonusLayers();
            RebaseWearAppearance();
            RebaseMaxHealth();
            RebaseMaxNano();

            AnnounceShapeAndScaleIfChanged(previousShape, previousScale);

            if (!_inFullRebase)
                AnnounceAppearanceIfChanged();

            SyncPetRunSpeeds();
            if (OwnedPets.Count > 0)
                Playfield?.GetService<Pets.PetService>()?.RefreshOverEquip(this);

            SyncXpKillRange();
            SyncLastPerkResetTime();
            UnlockBackstabIfEligible();

            // A buff or debuff that moves Martial Arts across a weapon's combined-attack requirement changes the stance;
            // only then are the weapons re-armed, so ordinary buffs keep their swing timers. Otherwise the MA fist still
            // follows the Martial Arts skill in place (Moonmist's +level MA raises its QL for the buff's 40 s).
            if (!_inFullRebase && Inventory.IsHydrated && QualifiesForCombinedMartialArts() != _combinedMartialArts)
                RebaseWeapons();
            else if (!_inFullRebase)
                RefreshMartialArtsFists(_items);
        }

        /// <summary>
        /// A rebase that moved MonsterData or Scale tells the players around (and the character). The client undoes a
        /// worn item's TempChange (a Yalmaha's Scale 20) only where that TempChange ran: a watcher that saw the
        /// rider spawn already mounted got Scale 20 in the SimpleCharFullUpdate and has nothing to undo, so it keeps the
        /// rider at 20 % unless the restored value comes as a stat (bug #996). The unequip TemplateAction Remove goes
        /// out before the rebase, so a client that did run the TempChange has restored it before this arrives.
        /// </summary>
        void AnnounceShapeAndScaleIfChanged(int previousShape, int previousScale)
        {
            if (Session?.State != SessionState.InPlay)
                return;

            int currentShape = Stats.GetOrZero(CharacterStat.MonsterData);
            int currentScale = Stats.GetOrZero(CharacterStat.Scale);
            if (currentShape == previousShape && currentScale == previousScale)
                return;

            var message = new StatMessage { Identity = Identity };
            if (currentShape != previousShape)
                message.Stats.Add(Network.StatMessages.Pair(CharacterStat.MonsterData, currentShape));
            if (currentScale != previousScale)
                message.Stats.Add(Network.StatMessages.Pair(CharacterStat.Scale, currentScale));
            Playfield?.GetRequiredService<PlayfieldLocality>().Announce(this, message, includeSelf: true);
        }

        /// <summary>
        /// XPKillRange (275) follows the level's Xp.json row. The client needs it to color targets; without it every
        /// target shows gray.
        /// </summary>
        void SyncXpKillRange()
        {
            IGameData? gameData = Playfield?.GetService<IGameData>();
            if (gameData == null
                || !gameData.TryGetXpLevel(Stats.GetOrOne(CharacterStat.Level), out XpLevelEntry entry)
                || entry.XpKillRange <= 0
                || Stats.Get(CharacterStat.XPKillRange, StatDetail.Base) == entry.XpKillRange)
                return;

            Stats.Set(CharacterStat.XPKillRange, entry.XpKillRange, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// Combined martial arts needs every wielded weapon to allow it (its MartialArts stat, "MA for combined attack")
        /// and the character's Martial Arts skill to meet each of those requirements.
        /// </summary>
        bool QualifiesForCombinedMartialArts()
        {
            Item? right = Inventory.Equipment.Content.GetValueOrDefault((int)WeaponSlots.Righthand);
            Item? left = Inventory.Equipment.Content.GetValueOrDefault((int)WeaponSlots.LeftHand);
            bool armedMain = right?.IsWieldableCombatWeapon() == true;
            bool armedOff = left?.IsWieldableCombatWeapon() == true;
            return (armedMain || armedOff)
                && (!armedMain || MeetsCombinedMartialArts(right!))
                && (!armedOff || MeetsCombinedMartialArts(left!));
        }

        bool MeetsCombinedMartialArts(Item weapon)
            => weapon.IsMaCombinedWeapon()
               && Stats.Get(CharacterStat.MartialArts) >= weapon.GetStat(CharacterStat.MartialArts);

        /// <summary>
        /// Armor carries the worn look, Social replaces it per slot once the client asks for social
        /// clothes, and social-only drops the armor layer entirely.
        /// </summary>
        /// <summary>Utility slot items, whose worn BackMesh shows on the back (the Light Bar, 252157).</summary>
        protected override IEnumerable<Item> AppearanceBackMeshItems
        {
            get
            {
                if (!Inventory.IsHydrated)
                    yield break;

                foreach (WeaponSlots slot in (WeaponSlots[])[WeaponSlots.Util1, WeaponSlots.Util2, WeaponSlots.Util3])
                {
                    if (Inventory.Equipment.Content.TryGetValue((int)slot, out Item? item))
                        yield return item;
                }
            }
        }

        /// <summary>A player's armor and social pieces stack by the client's rules (glasses on glasses, pads per shoulder).</summary>
        protected override bool StacksWornMeshes => true;

        /// <summary>A gun spends a round per swing, hit or miss (<see cref="WeaponAmmo"/>).</summary>
        protected override int? ConsumeRound(CharacterWeapon weapon) => WeaponAmmo.Spend(weapon, 1);

        /// <summary>An empty or reloading clip does not fire; an empty one with ammo to hand starts a reload.</summary>
        protected override bool HasRound(CharacterWeapon weapon) => WeaponAmmo.CanFire(this, weapon);

        /// <summary>A clip the shot emptied reloads after its AttackInfo, as retail orders them.</summary>
        protected override void OnSwingShown(CharacterWeapon weapon) => WeaponAmmo.ReloadIfEmptied(this, weapon);

        protected override IEnumerable<Container> AppearanceWearPages
        {
            get
            {
                if (!Inventory.IsHydrated)
                    yield break;

                if (!SocialOnlyAppearance)
                    yield return Inventory.Armor;

                if (ShowSocialAppearance)
                    yield return Inventory.Social;
            }
        }

        /// <summary>
        /// Client pad/social toggle from CharacterAction ChangeVisualFlag. The social bits choose
        /// the wear pages, so the look is rebuilt before the flags go back out on the wire.
        /// </summary>
        public bool TryApplyVisualFlags(int visualFlags)
        {
            if (visualFlags < 0 || visualFlags > short.MaxValue)
                return false;

            if (Stats.Get(CharacterStat.VisualFlags) == visualFlags)
                return true;

            Stats.Set(CharacterStat.VisualFlags, visualFlags, StatDetail.Base, dirty: true);
            RebaseWearAppearance();
            // Live answers a toggle with the VisualFlags stat, then AppearanceUpdate (capture 2026-10-06T19:22:51Z).
            FlushDirtyStats();
            AnnounceAppearance();
            return true;
        }

        void AnnounceAppearanceIfChanged()
        {
            if (_appearanceDeferred)
                return;
            if (ConsumeAppearanceDirty())
                SendAppearanceUpdate();
        }

        bool _appearanceDeferred;

        /// <summary>
        /// Full rebase that holds back a changed look; <see cref="AnnounceDeferredAppearance"/> sends it. An equipment
        /// move uses it so AppearanceUpdate follows the move's ContainerAddItem, as live sends them.
        /// </summary>
        public void RebaseDeferringAppearance()
        {
            _appearanceDeferred = true;
            try
            {
                Rebase();
            }
            finally
            {
                _appearanceDeferred = false;
            }
        }

        /// <summary>Sends the look held back by <see cref="RebaseDeferringAppearance"/>, if it changed.</summary>
        public void AnnounceDeferredAppearance() => AnnounceAppearanceIfChanged();

        void AnnounceAppearance()
        {
            ConsumeAppearanceDirty();
            SendAppearanceUpdate();
        }

        void SendAppearanceUpdate()
        {
            if (Session?.State != SessionState.InPlay)
                return;

            AppearanceUpdateMessage appearance = BuildAppearanceUpdateMessage();
            Playfield?.GetRequiredService<PlayfieldLocality>().Announce(this, appearance, includeSelf: true);
        }

        void RebaseMaxHealth()
        {
            if (!MaxHealthCalculator.TryCompute(Stats, out int maxHealth, out int lost))
                return;

            // Regen, heals and revive cap at the full max; scaling against the base alone would
            // drop a full character below it on every rebase and restart regen.
            RebaseVital(CharacterStat.Health, CharacterStat.MaxHealth, CharacterStat.PercentRemainingHealth, maxHealth, lost);
        }

        void RebaseMaxNano()
        {
            if (!MaxNanoCalculator.TryCompute(Stats, out int maxNano))
                return;

            RebaseVital(CharacterStat.CurrentNano, CharacterStat.MaxNanoEnergy, CharacterStat.PercentRemainingNano, maxNano);
        }

        void RebaseEquipBonuses()
        {
            if (!Inventory.IsHydrated)
            {
                Stats.ClearBonuses(dirty: true);
                return;
            }

            Inventory.ApplyWearBonuses(Stats);
        }

        /// <summary>Settles the passive spell conditions of each bonus rebuild on its final stats.</summary>
        readonly SpellConditionSettler _spellConditions = new();

        /// <summary>
        /// Every bonus layer from scratch: equipment (clears the layer first), perks, buffs, timed effects, city advantages,
        /// level IP, trickle. Spell conditions are answered on the stats the layers end on (<see cref="SpellConditionSettler"/>).
        /// </summary>
        void ApplyBonusLayers() => _spellConditions.Rebuild(Stats, _applyBonusLayerPass ??= ApplyBonusLayerPass);

        Action? _applyBonusLayerPass;

        void ApplyBonusLayerPass()
        {
            RebaseEquipBonuses();
            RebasePerks();
            ApplyBuffBonuses();
            ApplyTimedEffectBonuses();
            ApplyCityAdvantageBonuses(Stats);
            ApplyLandControlBonuses(Stats);
            ApplyLevelIpBonus();
            SkillCatalog.ApplyTrickle(Stats);
        }

        /// <summary>
        /// The active advantages of the player's organization's city district (<see cref="Cities.CityService"/>): advantage
        /// items whose OnUse modifiers (ScalingModify, scaled by the player's level) are a bonus layer. Replaced whole; memory
        /// only, set again on every login and organization change.
        /// </summary>
        IReadOnlyList<ItemTemplate> _cityAdvantages = [];

        /// <summary>The city advantages in effect, for diagnostics and tests.</summary>
        internal IReadOnlyList<ItemTemplate> CityAdvantages => _cityAdvantages;

        /// <summary>Replaces the city advantage layer; a set equal to the current one changes nothing.</summary>
        internal void SetCityAdvantages(IReadOnlyList<ItemTemplate> advantages)
        {
            ArgumentNullException.ThrowIfNull(advantages);
            if (advantages.Count == _cityAdvantages.Count
                && advantages.Select(a => (a.Id, a.Quality)).SequenceEqual(_cityAdvantages.Select(a => (a.Id, a.Quality))))
                return;
            _cityAdvantages = advantages.ToArray();
            MarkRebaseDirty();
        }

        void ApplyCityAdvantageBonuses(StatCollection stats)
        {
            foreach (ItemTemplate advantage in _cityAdvantages)
                if (advantage.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells))
                    StatModifierSpells.Apply(spells, stats);
        }

        /// <summary>
        /// Land control's layers (<see cref="LandControl.LandControlService"/>): the PersonalModifier of every tower the
        /// player planted that stands, the OnFriendlyInVicinity of friendly towers near them, and their organization's
        /// active contracts (OnUse ScalingModify). Each replaced whole; memory only, set again on login and every change.
        /// </summary>
        IReadOnlyList<ItemTemplate> _landControlPersonal = [], _landControlVicinity = [], _landControlContracts = [];

        /// <summary>The land control layers in effect, for diagnostics and tests.</summary>
        internal IReadOnlyList<ItemTemplate> LandControlPersonal => _landControlPersonal;

        internal IReadOnlyList<ItemTemplate> LandControlVicinity => _landControlVicinity;

        internal IReadOnlyList<ItemTemplate> LandControlContracts => _landControlContracts;

        internal void SetLandControlPersonal(IReadOnlyList<ItemTemplate> templates) => SetLayer(ref _landControlPersonal, templates);

        internal void SetLandControlVicinity(IReadOnlyList<ItemTemplate> templates) => SetLayer(ref _landControlVicinity, templates);

        /// <summary>
        /// The OnEnemyInVicinity of hostile towers near the player (a Depredating Pulse Turret's ChangeVariable MaxNCU 0),
        /// and what hostile pulse turrets near them deny (<see cref="LandControl.TowerPulse"/>).
        /// </summary>
        IReadOnlyList<ItemTemplate> _landControlHostile = [];

        internal IReadOnlyList<ItemTemplate> LandControlHostile => _landControlHostile;

        internal void SetLandControlHostile(IReadOnlyList<ItemTemplate> templates) => SetLayer(ref _landControlHostile, templates);

        /// <summary>What hostile pulse turrets near the player deny it now: flight, stealth, treatment kits.</summary>
        internal LandControl.TowerPulse TowerPulses { get; set; }

        internal void SetLandControlContracts(IReadOnlyList<ItemTemplate> templates) => SetLayer(ref _landControlContracts, templates);

        /// <summary>Replaces a template layer; a set equal to the current one changes nothing.</summary>
        void SetLayer(ref IReadOnlyList<ItemTemplate> layer, IReadOnlyList<ItemTemplate> templates)
        {
            ArgumentNullException.ThrowIfNull(templates);
            if (templates.Count == layer.Count
                && templates.Select(t => (t.Id, t.Quality)).SequenceEqual(layer.Select(t => (t.Id, t.Quality))))
                return;
            layer = templates.ToArray();
            MarkRebaseDirty();
        }

        void ApplyLandControlBonuses(StatCollection stats)
        {
            ApplyLayer(_landControlPersonal, EventType.PersonalModifier, stats);
            ApplyLayer(_landControlVicinity, EventType.OnFriendlyInVicinity, stats);
            ApplyLayer(_landControlHostile, EventType.OnEnemyInVicinity, stats);
            ApplyLayer(_landControlContracts, EventType.OnUse, stats);
        }

        static void ApplyLayer(IReadOnlyList<ItemTemplate> templates, EventType eventType, StatCollection stats)
        {
            foreach (ItemTemplate template in templates)
                if (template.SpellList.TryGetValue(eventType, out List<ItemSpell>? spells))
                    StatModifierSpells.Apply(spells, stats);
        }

        /// <summary>The nano strain resistance friendly towers near the player give (a control tower's ResistNanoStrain).</summary>
        protected override int ExtraStrainResistPercent(int strain)
        {
            int total = 0;
            foreach (ItemTemplate template in _landControlVicinity)
                if (template.SpellList.TryGetValue(EventType.OnFriendlyInVicinity, out List<ItemSpell>? spells))
                    total += StrainResist(spells, strain);
            return total;
        }

        /// <summary>Prospective level-up bonus layers, without changing worn items or the live actor.</summary>
        internal StatCollection ProjectLevelUpStats(IReadOnlyDictionary<CharacterStat, int> values)
        {
            var projected = new StatCollection();
            foreach (var entry in Stats.GetEntries())
                projected.Set(entry.Stat, entry.Base);
            foreach (var pair in values)
                projected.Set(pair.Key, pair.Value);

            Container[] pages = Inventory.IsHydrated
                ? [Inventory.Equipment, Inventory.Armor, Inventory.Implant] : [];
            var overEquip = new Dictionary<Item, int>();
            var conditions = new SpellConditionSettler();
            conditions.Rebuild(projected, ApplyLayers);
            bool anyOverEquip = false;
            foreach (Container page in pages)
                foreach (var slot in page.EnumerateSlots())
                {
                    int level = OverEquip.ComputeLevel(slot.Value, page.Identity.Type, slot.Key, projected);
                    overEquip[slot.Value] = level;
                    anyOverEquip |= level > 0;
                }
            if (anyOverEquip)
                conditions.Rebuild(projected, ApplyLayers);

            if (MaxHealthCalculator.TryCompute(projected, out int health))
                projected.Set(CharacterStat.MaxHealth, health);
            if (MaxNanoCalculator.TryCompute(projected, out int nano))
                projected.Set(CharacterStat.MaxNanoEnergy, nano);
            return projected;

            void ApplyLayers()
            {
                projected.ClearBonuses();
                foreach (Container page in pages)
                    foreach (var slot in page.EnumerateSlots())
                        if (slot.Value.Definition != null)
                            WearBonusApplier.ApplyItem(slot.Value, page == Inventory.Equipment, projected,
                                overEquip.TryGetValue(slot.Value, out int level) ? level : 0);
                RebasePerks(projected);
                ApplyBuffStatBonuses(projected);
                ApplyTimedEffectBonuses(projected);
                ApplyCityAdvantageBonuses(projected);
                projected.AddBonus(CharacterStat.IP, TotalIpEarnedAtLevel(projected.GetOrOne(CharacterStat.Level)));
                SkillCatalog.ApplyTrickle(projected);
            }
        }

        /// <summary>True while a combined-MA weapon is in either hand: the MA fist swings beside the weapons.</summary>
        bool _combinedMartialArts;

        /// <summary>
        /// CharacterAction ChangeAnimationAndStance (0xA7). The client's CharacterAction handler (Gamecode.dll
        /// 0x1005d3ff, case 0xA7) sets character flag 0x800 when the parameter is non-zero and clears it on 0. With
        /// weapons in hand, the client only mounts SAW's MAAT fist (key 100) at slot 0 when that flag is set
        /// (0x1006af29), and AttackInfo slot 0 / Unknown6 100 animates only a mounted weapon (0x1006a55f). Both
        /// parameters carry the value; the case reads the second.
        /// </summary>
        CharacterActionMessage BuildCombinedMartialArtsStance()
        {
            int on = _combinedMartialArts ? 1 : 0;
            return new CharacterActionMessage
            {
                Identity = Identity,
                Action = CharacterActionType.ChangeAnimationAndStance,
                Target = Identity.None,
                Parameter1 = on,
                Parameter2 = on
            };
        }

        /// <summary>Stance state a client needs right after this player's spawn and weapon instances.</summary>
        public IEnumerable<MessageBody> BuildCombatStanceMessages()
        {
            if (_combinedMartialArts)
                yield return BuildCombinedMartialArtsStance();
        }

        public override IEnumerable<MessageBody> BuildSpawnCompanionMessages()
        {
            foreach (MessageBody message in base.BuildSpawnCompanionMessages())
                yield return message;
            foreach (MessageBody message in BuildCombatStanceMessages())
                yield return message;
        }

        public override List<WeaponItemFullUpdateMessage> BuildWeaponInstanceMessages()
        {
            var messages = new List<WeaponItemFullUpdateMessage>();
            if (!Inventory.IsHydrated)
                return messages;

            TryAddEquippedHandWifu(messages, (int)WeaponSlots.Righthand);
            TryAddEquippedHandWifu(messages, (int)WeaponSlots.LeftHand);
            return messages;
        }

        /// <summary>
        /// Called after a Weapons / Armor / Implant / Social slot changes.
        /// A visible hand weapon announces its WeaponInstance; the item now worn there counts for Equip quests.
        /// </summary>
        public void OnEquipmentChanged(EquipSlot slot)
        {
            // Equip quests (Install the implant). Social clothing is cosmetic and does not count.
            if (slot.Page != IdentityType.SocialPage && Inventory.TryGetItem(slot.Page, slot.Placement, out Item worn))
                Playfield?.GetService<Quests.QuestService>()?.OnItemEquipped(this, worn);

            if (slot.Page != IdentityType.WeaponPage)
                return;

            if (slot.Placement is not ((int)WeaponSlots.Righthand or (int)WeaponSlots.LeftHand))
                return;

            WeaponItemFullUpdateMessage? wifu = TryBuildEquippedHandWifu(slot.Placement);
            if (wifu == null)
                return;

            Playfield?.GetRequiredService<PlayfieldLocality>().Announce(this, wifu, includeSelf: false);

            // This client already holds the weapon under its own identity (its inventory registered it), and a second
            // object under that identity mid-session crashed the client (the social-hand case), so it gets the weapon
            // under a fresh instance id as before.
            if (Session != null && Playfield != null
                && Inventory.Equipment.Content.GetValueOrDefault(slot.Placement) is Item item)
            {
                var fresh = new Identity { Type = IdentityType.WeaponInstance, Instance = Playfield.AllocateWeaponInstanceId() };
                WeaponItemFullUpdateMessage? own = TryBuildWeaponItemFullUpdate(item, slot.Placement, carriedIdentity: fresh);
                if (own != null)
                {
                    Session.Send(own);
                    item.OwnerClientIdentity = own.Identity;
                }
            }
        }

        WeaponItemFullUpdateMessage? TryBuildEquippedHandWifu(int equipmentSlot)
        {
            if (!Inventory.IsHydrated)
                return null;

            Item? item = Inventory.Equipment.Content.GetValueOrDefault(equipmentSlot);
            if (item == null)
                return null;

            return TryBuildWeaponItemFullUpdate(item, equipmentSlot);
        }

        void TryAddEquippedHandWifu(List<WeaponItemFullUpdateMessage> messages, int equipmentSlot)
        {
            WeaponItemFullUpdateMessage? message = TryBuildEquippedHandWifu(equipmentSlot);
            if (message != null)
                messages.Add(message);
        }

        /// <summary>Recharge owed by weapon slots that hold no weapon now, for whatever is armed there next.</summary>
        readonly Dictionary<WeaponSlot, double> _owedRecharge = new();

        /// <summary>
        /// Recharge owed by weapons that are not armed now, by item instance: a weapon put on in a hand that owes nothing
        /// still owes its own last swing. A gun put away in a reload owes that too (<see cref="ReloadLeft"/>): in the hand
        /// its recharge waits for the reload to end, so the two may not run out together off it.
        /// </summary>
        readonly Dictionary<int, double> _owedByWeapon = new();

        /// <summary>What each slot was armed with; null for fists, which are minted anew on every rebase.</summary>
        Dictionary<WeaponSlot, Item?> CollectOwedRecharge()
        {
            var armed = new Dictionary<WeaponSlot, Item?>();
            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> entry in Weapons)
            {
                if (entry.Value == null)
                    continue;
                armed[entry.Key] = entry.Value.IsSyntheticFist ? null : entry.Value.Item;
                _owedRecharge[entry.Key] = entry.Value.RechargeRemaining;
                if (WeaponInstanceOf(entry.Value) is int instance && entry.Value.RechargeRemaining > 0.0)
                    _owedByWeapon[instance] = Math.Max(_owedByWeapon.GetValueOrDefault(instance),
                        entry.Value.RechargeRemaining + ReloadLeft(entry.Value));
            }

            return armed;
        }

        static double ReloadLeft(CharacterWeapon weapon)
            => weapon.IsReloading ? (weapon.Item!.ReloadingUntilUtc - DateTime.UtcNow).TotalSeconds : 0.0;

        static int? WeaponInstanceOf(CharacterWeapon weapon)
            => !weapon.IsSyntheticFist && weapon.Item is { InstanceId: > 0 } item ? item.InstanceId : null;

        /// <summary>
        /// A swing's recharge outlives the weapon that made it. Re-arming (any worn item changing, not only a weapon) used
        /// to clear it, so a script that swapped after every swing never waited one out. A slot keeps what it owed. A
        /// weapon that is new to its slot also takes over what a now empty slot owed, or a weapon could swing from one
        /// hand and go on in the other, or trade places with the fists. The weapon owes it too
        /// (<see cref="_owedByWeapon"/>), or two weapons trading hands would leave it behind. Only the recharge carries over: the
        /// attack starts anew, as it always has.
        /// </summary>
        void RestoreOwedRecharge(Dictionary<WeaponSlot, Item?> before)
        {
            bool IsSame(WeaponSlot slot)
                => before.TryGetValue(slot, out Item? was) && Weapons.TryGetValue(slot, out CharacterWeapon? now)
                    && ReferenceEquals(was, now.IsSyntheticFist ? null : now.Item);

            double displaced = 0.0;
            foreach (KeyValuePair<WeaponSlot, double> owed in _owedRecharge)
            {
                // A slot that still holds a weapon passes its recharge on to that one alone.
                if (!Weapons.ContainsKey(owed.Key))
                    displaced = Math.Max(displaced, owed.Value);
            }

            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> entry in Weapons)
            {
                double own = _owedRecharge.GetValueOrDefault(entry.Key);
                double weapons = WeaponInstanceOf(entry.Value) is int instance
                    ? _owedByWeapon.GetValueOrDefault(instance) - ReloadLeft(entry.Value) : 0.0;
                entry.Value.OweRecharge(Math.Max(weapons, IsSame(entry.Key) ? own : Math.Max(own, displaced)));
            }

            // An armed weapon's own clock carries its recharge from here.
            foreach (CharacterWeapon armed in Weapons.Values)
                if (WeaponInstanceOf(armed) is int instance)
                    _owedByWeapon.Remove(instance);

            foreach (WeaponSlot slot in Weapons.Keys)
                _owedRecharge.Remove(slot);
        }

        protected override void TickOwedRecharge(double deltaTime)
        {
            RunDown(_owedRecharge, deltaTime);
            RunDown(_owedByWeapon, deltaTime);
        }

        static void RunDown<TKey>(Dictionary<TKey, double> owed, double deltaTime) where TKey : notnull
        {
            if (owed.Count == 0)
                return;

            foreach (TKey key in owed.Keys.ToArray())
            {
                double left = owed[key] - deltaTime;
                if (left > 0.0)
                    owed[key] = left;
                else
                    owed.Remove(key);
            }
        }

        public override void RebaseWeapons()
        {
            Dictionary<WeaponSlot, Item?> before = CollectOwedRecharge();
            ClearWeapons();

            if (!Inventory.IsHydrated)
            {
                ArmMartialArtsFist(_items, WeaponSlot.MainHand);
                ResetAllWeaponAttacks();
                RestoreOwedRecharge(before);
                RebaseEquippedWeaponStats(martialArts: true);
                return;
            }

            Item? right = Inventory.Equipment.Content.GetValueOrDefault((int)WeaponSlots.Righthand);
            Item? left = Inventory.Equipment.Content.GetValueOrDefault((int)WeaponSlots.LeftHand);

            bool armedMain = false;
            bool armedOff = false;
            if (right?.IsWieldableCombatWeapon() == true)
            {
                ArmFromItem(WeaponSlot.MainHand, right);
                armedMain = true;
            }

            if (left?.IsWieldableCombatWeapon() == true)
            {
                ArmFromItem(WeaponSlot.OffHand, left);
                armedOff = true;
            }

            // Combined MA only when every wielded weapon allows it and the MA skill meets each one's requirement: one
            // MA-combined weapon next to a normal one does not.
            bool maCombined = QualifiesForCombinedMartialArts();
            FinishWeaponRebase(_items, armedMain, armedOff, maCombined);
            RestoreOwedRecharge(before);
            RebaseEquippedWeaponStats(martialArts: maCombined || (!armedMain && !armedOff));
            if (maCombined != _combinedMartialArts)
            {
                _combinedMartialArts = maCombined;
                if (Session?.State == SessionState.InPlay)
                    Cell?.Announce(BuildCombinedMartialArtsStance());
            }

            SyncHandWeaponMeshes();

            if (!_inFullRebase)
                AnnounceAppearanceIfChanged();
        }

        /// <summary>
        /// The client's own derivation (Gamecode.dll 0x1006a3f7) on every weapon page change: EquippedWeapons =
        /// weapon page slot 0 held | right hand and left hand weapon type flags; EquippedRHWeapon = slot 0 held |
        /// right hand flags. Item criteria such as Pulverize's [EquippedRHWeapon BitAnd 256] read them. Runtime
        /// only, never persisted and not sent: the client keeps its own copy.
        /// The 0x1 bit is martial arts: set with no weapon in either hand or with combined martial arts weapons, for
        /// criteria such as [EquippedWeapons BitAnd 1].
        /// </summary>
        void RebaseEquippedWeaponStats(bool martialArts)
        {
            int equipped = martialArts ? 1 : 0;
            int rightHand = equipped;
            if (Inventory.IsHydrated)
            {
                IReadOnlyDictionary<int, Item> weapons = Inventory.Equipment.Content;
                int slotZero = equipped | (weapons.ContainsKey(0) ? 1 : 0);
                int right = weapons.GetValueOrDefault((int)WeaponSlots.Righthand)?.Definition.GetWeaponTypeFlags() ?? 0;
                int left = weapons.GetValueOrDefault((int)WeaponSlots.LeftHand)?.Definition.GetWeaponTypeFlags() ?? 0;
                equipped = slotZero | right | left;
                rightHand = slotZero | right;
            }

            Stats.Set(CharacterStat.EquippedWeapons, equipped, StatDetail.Base);
            Stats.Set(CharacterStat.EquippedRHWeapon, rightHand, StatDetail.Base);
        }

        bool SyncHandWeaponMeshes()
        {
            bool changed = SyncOneHandWeaponMesh(
                (int)WeaponSlots.Righthand,
                meshPosition: 1,
                CharacterStat.WeaponMeshRight,
                CharacterStat.OverrideTextureWeaponRight);
            changed |= SyncOneHandWeaponMesh(
                (int)WeaponSlots.LeftHand,
                meshPosition: 2,
                CharacterStat.WeaponMeshLeft,
                CharacterStat.OverrideTextureWeaponLeft);
            return changed;
        }

        bool SyncOneHandWeaponMesh(
            int equipmentSlot,
            byte meshPosition,
            CharacterStat meshStat,
            CharacterStat overrideTextureStat)
        {
            Item? item = Inventory.Equipment.Content.GetValueOrDefault(equipmentSlot);
            int meshId = 0;
            int overrideTexture = 0;

            if (item != null)
            {
                meshId = NormalizeVisualValue(item.GetStat(meshStat));
                if (meshId <= 0)
                    meshId = NormalizeVisualValue(item.GetStat(CharacterStat.WeaponMesh));
                overrideTexture = NormalizeVisualValue(item.GetStat(overrideTextureStat));
            }

            if (meshId <= 0)
            {
                if (!ClearHandMesh(meshPosition))
                    return false;

                Stats.Set(meshStat, 0, StatDetail.Base, dirty: true);
                return true;
            }

            if (!SetHandMesh(meshPosition, meshId, overrideTexture))
                return false;

            Stats.Set(meshStat, meshId, StatDetail.Base, dirty: true);
            return true;
        }

        /// <summary>Temporary items this client was sent since it entered the world (<see cref="TemporaryItems"/>). Playfield tick only.</summary>
        internal HashSet<Identity> AnnouncedTemporaryItems { get; } = [];

        /// <summary>A carried combat weapon announced under its own identity, in the slot and inventory the two bytes name.</summary>
        internal WeaponItemFullUpdateMessage BuildCarriedWeaponItemFullUpdate(Item item, byte inventoryId, byte slot)
        {
            WeaponItemFullUpdateMessage message = TryBuildWeaponItemFullUpdate(item, slot, carriedIdentity: item.Identity)
                ?? throw new InvalidOperationException("Not a wieldable combat weapon: " + item.LowId);
            message.InventoryId = inventoryId;
            return message;
        }

        /// <summary>
        /// WeaponItemFullUpdate for a weapon going into a social hand, sent at equip time under a fresh weapon-instance id.
        /// The client mounts a social weapon only on a weapon object it holds; the item's own identity cannot be reused
        /// mid-session (the inventory already registered it, and the duplicate crashed the client), so the Equip action
        /// names this instance instead. Null when the weapon is not a wieldable combat weapon.
        /// </summary>
        public WeaponItemFullUpdateMessage? BuildSocialWeaponItemFullUpdate(Item item, int socialSlot)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (Playfield == null)
                return null;
            var instance = new Identity { Type = IdentityType.WeaponInstance, Instance = Playfield.AllocateWeaponInstanceId() };
            WeaponItemFullUpdateMessage? message = TryBuildWeaponItemFullUpdate(item, socialSlot, carriedIdentity: instance);
            if (message != null)
                item.OwnerClientIdentity = message.Identity;
            return message;
        }

        static int NormalizeVisualValue(int value)
        {
            value = StatCollection.Normalize(value);
            return value <= 0 ? 0 : value;
        }

        public void EnterLinkDead(TimeSpan timeout)
        {
            ConnectionPhase = PlayerConnectionPhase.LinkDead;
            LinkDeadUntilUtc = DateTime.UtcNow + timeout;
            Session = null;
            _linkDeadStopPending = true;
        }

        /// <summary>
        /// Set when the transport drops (on its thread); the next tick, on the playfield thread, stops the character
        /// in place. The released keys of a crashed client never arrive, so its last movement input would otherwise
        /// carry on (and come back as a run animation on reconnect).
        /// </summary>
        volatile bool _linkDeadStopPending;

        public bool HasLinkDeadExpired(DateTime now)
            => ConnectionPhase == PlayerConnectionPhase.LinkDead
                && LinkDeadUntilUtc is DateTime deadline
                && now >= deadline;

        public void EnterOnline(IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(session);

            lock (session)
            {
                // Bind first: a transport closed during hydration must not alter the player.
                session.BindPlayer(this);
                ConnectionPhase = PlayerConnectionPhase.Online;
                LinkDeadUntilUtc = null;
                Session = session;
            }

            LockStaffRolesForNewLogin();

            // EXPLOIT guard: what the old connection's commands did to the travel allowance ends with it. A client that
            // came back without saying hello was measured from where it once arrived, and could name that place again.
            _movement?.End();
            _movement = null;

            // A reconnect to a character still in the world carries on; its time already runs.
            _playedSinceMs ??= Environment.TickCount64;
        }

        /// <summary>When the time not yet in <see cref="CharacterStat.PlayedSeconds"/> began (tick count); null before the first spawn.</summary>
        long? _playedSinceMs;

        /// <summary>Seconds this character has been in the world over all its sessions, up to now (/played).</summary>
        internal int PlayedSeconds(long nowMs)
            => (int)Math.Min(int.MaxValue,
                Math.Max(0, Stats.GetOrZero(CharacterStat.PlayedSeconds, StatDetail.Base)) + UnstoredPlayedSeconds(nowMs));

        long UnstoredPlayedSeconds(long nowMs) => _playedSinceMs is long since ? Math.Max(0, nowMs - since) / 1000 : 0;

        /// <summary>
        /// Moves the time played since the last call into the stored stat, once at least <paramref name="minimumSeconds"/>
        /// have passed. The start moves on by exactly the whole seconds stored, so none is counted twice or dropped.
        /// </summary>
        internal void StorePlayedTime(long nowMs, int minimumSeconds = 1)
        {
            long seconds = UnstoredPlayedSeconds(nowMs);
            if (seconds < Math.Max(1, minimumSeconds))
                return;
            Stats.Set(CharacterStat.PlayedSeconds, PlayedSeconds(nowMs), StatDetail.Base);
            _playedSinceMs += seconds * 1000;
        }

        internal static readonly CharacterStat[] FullCharacterStats1 =
        [
            CharacterStat.State,
            CharacterStat.UnarmedTemplateInstance,
            CharacterStat.InvadersKilled,
            CharacterStat.KilledByInvaders,
            CharacterStat.AccountFlags,
            CharacterStat.VP,
            CharacterStat.UnsavedXP,
            CharacterStat.NanoFocusLevel,
            CharacterStat.Specialization,
            CharacterStat.ShadowBreedTemplate,
            CharacterStat.ShadowBreed,
            CharacterStat.LastPerkResetTime,
            CharacterStat.SocialStatus,
            CharacterStat.PlayerOptions,
            // CharacterStat.TempSaveTeamID,
            // CharacterStat.SavePointY,
            // CharacterStat.SavePointX,
            // CharacterStat.SavePointZ,
            CharacterStat.VisualFlags,
            CharacterStat.PVPDuelKills,
            CharacterStat.PVPDuelDeaths,
            CharacterStat.PVPProfessionDuelKills,
            CharacterStat.PVPProfessionDuelDeaths,
            CharacterStat.PVPRankedSoloKills,
            CharacterStat.PVPRankedSoloDeaths,
            CharacterStat.PVPRankedTeamKills,
            CharacterStat.PVPRankedTeamDeaths,
            CharacterStat.PVPSoloScore,
            CharacterStat.PVPTeamScore,
            CharacterStat.PVPDuelScore,
            CharacterStat.Commendations,
            CharacterStat.DailyMissionResets,
            CharacterStat.UnreadMailCount,
            CharacterStat.LastMailCheckTime,
            CharacterStat.SavedXP,
            CharacterStat.Flags,
            //CharacterStat.Features,
            CharacterStat.ApartmentsAllowed,
            CharacterStat.ApartmentsOwned,
            CharacterStat.Scale,
            CharacterStat.VisualProfession,
            CharacterStat.NanoAC,
            CharacterStat.CurrentNano,
            CharacterStat.MaxNanoEnergy,
            CharacterStat.LastConcretePlayfieldInstance,
            CharacterStat.MapOptions,
            CharacterStat.MapsA,
            CharacterStat.MapsB,
            CharacterStat.MapsC,
            CharacterStat.MapsD,
            CharacterStat.MissionBits1,
            CharacterStat.MissionBits2,
            CharacterStat.MissionBits3,
            CharacterStat.MissionBits4,
            CharacterStat.MissionBits5,
            CharacterStat.MissionBits6,
            CharacterStat.MissionBits7,
            CharacterStat.MissionBits8,
            CharacterStat.MissionBits9,
            CharacterStat.MissionBits10,
            CharacterStat.MissionBits11,
            CharacterStat.MissionBits12,
            CharacterStat.MissionBits13,
            CharacterStat.MissionBits14,
            CharacterStat.MissionBits15,
            CharacterStat.MissionBits16,
            CharacterStat.MissionBits17,
            CharacterStat.MissionBits18,
            CharacterStat.AutoAttackFlags,
            CharacterStat.PersonalResearchLevel,
            CharacterStat.GlobalResearchLevel,
            CharacterStat.PersonalResearchGoal,
            CharacterStat.GlobalResearchGoal,
            CharacterStat.BattlestationSide,
            CharacterStat.BattlestationRep,
            CharacterStat.Members,
        ];

        internal static readonly CharacterStat[] FullCharacterStats2 =
        [
            // CharacterStat.VeteranPoints,
            // CharacterStat.MonthsPaid,
            CharacterStat.PaidPoints,
            CharacterStat.XPKillRange,
            CharacterStat.InPlay,
            CharacterStat.Health,
            CharacterStat.MaxHealth,
            CharacterStat.Psychic,
            CharacterStat.Sense,
            CharacterStat.Intelligence,
            CharacterStat.Stamina,
            CharacterStat.Agility,
            CharacterStat.Strength,
            CharacterStat.Attitude,
            CharacterStat.AlignmentClanTokens,
            CharacterStat.Cash,
            CharacterStat.Profession,
            CharacterStat.AggDef,
            CharacterStat.Icon,
            CharacterStat.Mesh,
            CharacterStat.RunSpeed,
            CharacterStat.DeadTimer,
            CharacterStat.Team,
            CharacterStat.Breed,
            CharacterStat.Sex,
            CharacterStat.LastSaveXP,
            CharacterStat.NextXP,
            CharacterStat.LastXP,
            CharacterStat.Level,
            CharacterStat.XP,
            CharacterStat.IP,
            CharacterStat.Mass,
            CharacterStat.CurrentMass,
            CharacterStat.ItemType,
            CharacterStat.PreviousHealth,
            CharacterStat.CurrentState,
            CharacterStat.Age,
            CharacterStat.Side,
            CharacterStat.WaitState,
            CharacterStat.VehicleWater,
            CharacterStat.MultiMelee,
            CharacterStat.MultiRanged,
            CharacterStat.RangedEnergy,
            CharacterStat.RadiationAC,
            CharacterStat.SensoryImprovement,
            CharacterStat.BowSpecialAttack,
            CharacterStat.Burst,
            CharacterStat.FullAuto,
            CharacterStat.MapNavigation,
            CharacterStat.VehicleAir,
            CharacterStat.VehicleGround,
            CharacterStat.BreakingEntry,
            CharacterStat.Concealment,
            CharacterStat.Chemistry,
            CharacterStat.Psychology,
            CharacterStat.ComputerLiteracy,
            CharacterStat.NanoProgramming,
            CharacterStat.Pharmaceuticals,
            CharacterStat.WeaponSmithing,
            CharacterStat.QuantumFT,
            CharacterStat.AttackSpeed,
            CharacterStat.EvadeClsC,
            CharacterStat.DodgeRanged,
            CharacterStat.DuckExp,
            CharacterStat.BodyDevelopment,
            CharacterStat.AimedShot,
            CharacterStat.FlingShot,
            CharacterStat.NanoCInit,
            CharacterStat.FastAttack,
            CharacterStat.SneakAttack,
            CharacterStat.Parry,
            CharacterStat.Dimach,
            CharacterStat.Riposte,
            CharacterStat.Brawl,
            CharacterStat.Tutoring,
            CharacterStat.Swimming,
            CharacterStat.Adventuring,
            CharacterStat.Perception,
            CharacterStat.TrapDisarm,
            CharacterStat.NanoPool,
            CharacterStat.SpaceTime,
            CharacterStat.MaterialCreation,
            CharacterStat.PsychologicalModification,
            CharacterStat.BiologicalMetamorphosis,
            CharacterStat.MaterialMetamorphosis,
            CharacterStat.ElectricalEngineering,
            CharacterStat.MechanicalEngineering,
            CharacterStat.Treatment,
            CharacterStat.FirstAid,
            CharacterStat.PhysicalInit,
            CharacterStat.RangedInit,
            CharacterStat.MeleeInit,
            CharacterStat.AssaultRifle,
            CharacterStat.Shotgun,
            CharacterStat.MGSMG,
            CharacterStat.Rifle,
            CharacterStat.Pistol,
            CharacterStat.Bow,
            CharacterStat.HeavyWeapons,
            CharacterStat.Grenade,
            CharacterStat.SharpObject,
            CharacterStat._2hBlunt,
            CharacterStat.Piercing,
            CharacterStat.Skill2hEdged,
            CharacterStat.MeleeEnergy,
            CharacterStat._1hEdged,
            CharacterStat._1hBlunt,
            CharacterStat.MartialArts,
            // The skill window's Critical Increase: the base every character has (Character.BaseCriticalIncrease).
            CharacterStat.CriticalIncrease,
            CharacterStat.MetaType,
            CharacterStat.TitleLevel,
            CharacterStat.GmLevel,
            CharacterStat.FireAC,
            CharacterStat.PoisonAC,
            CharacterStat.ColdAC,
            CharacterStat.ChemicalAC,
            CharacterStat.EnergyAC,
            CharacterStat.MeleeAC,
            CharacterStat.ProjectileAC,
            CharacterStat.RP,
            // Carries the used free Full IP Reset bit so the skill window's Reset All count survives a relog.
            CharacterStat.SpecialCondition,
            CharacterStat.SK,
            CharacterStat.Expansion,
            CharacterStat.ClanRedeemed,
            CharacterStat.ClanConserver,
            CharacterStat.ClanDevoted,
            CharacterStat.OTUnredeemed,
            CharacterStat.OTOperator,
            CharacterStat.OTFollowers,
            CharacterStat.GOS,
            CharacterStat.ClanVanguards,
            CharacterStat.OTTrans,
            CharacterStat.ClanGaia,
            CharacterStat.OTMed,
            CharacterStat.ClanSentinels,
            CharacterStat.OTArmedForces,
            CharacterStat.SocialStatus,
            CharacterStat.PlayerID,
            CharacterStat.KilledByInvaders,
            CharacterStat.InvadersKilled,
            CharacterStat.AlienLevel,
            CharacterStat.AlienNextXP,
            CharacterStat.AlienXP,
        ];

        internal static readonly CharacterStat[] FullCharacterStats3 =
        [
            CharacterStat.InsurancePercentage,
            CharacterStat.ProfessionLevel,
            CharacterStat.PrevMovementMode,
            CharacterStat.CurrentMovementMode,
            CharacterStat.Fatness,
            CharacterStat.Race,
            CharacterStat.TeamSide,
            CharacterStat.BeltSlots,
        ];

        internal static readonly CharacterStat[] FullCharacterStats4 =
        [
            CharacterStat.AbsorbProjectileAC,
            CharacterStat.AbsorbMeleeAC,
            CharacterStat.AbsorbEnergyAC,
            CharacterStat.AbsorbChemicalAC,
            CharacterStat.AbsorbRadiationAC,
            CharacterStat.AbsorbColdAC,
            CharacterStat.AbsorbNanoAC,
            CharacterStat.AbsorbFireAC,
            CharacterStat.AbsorbPoisonAC,
            CharacterStat.TemporarySkillReduction,
            CharacterStat.InsuranceTime,
            CharacterStat.MaxNCU,
            // CurrentNano goes only in the 32-bit Stats1 block: a 16-bit copy here cannot carry a nano pool above
            // 32767 (gear such as Blackmane's Stat Buffer adds 2,000,000) and aborted the spawn.
            CharacterStat.MapFlags,
            CharacterStat.ChangeSideCount,
        ];

        /// <summary>FullCharacter spawn sheet groups (Sets 1–4), single source of truth.</summary>
        internal static IReadOnlyList<CharacterStat[]> FullCharacterStatSets { get; } =
        [
            FullCharacterStats1,
            FullCharacterStats2,
            FullCharacterStats3,
            FullCharacterStats4,
        ];

        /// <summary>Chat labels for <see cref="FullCharacterStatSets"/>, same order.</summary>
        internal static IReadOnlyList<string> FullCharacterStatSetNames { get; } =
        [
            "Account / Flags",
            "Skills / Core",
            "Appearance",
            "Absorb / NCU",
        ];

        /// <summary>The info as another character sees it: no personal tower modifiers.</summary>
        public override InfoPacketMessage BuildInfoPacket() => BuildInfoPacket(ownView: false);

        /// <summary>A player's own info lists their personal tower modifiers; anyone else's view of them does not.</summary>
        public override InfoPacketMessage BuildInfoPacketFor(Character viewer) => BuildInfoPacket(ownView: ReferenceEquals(viewer, this));

        InfoPacketMessage BuildInfoPacket(bool ownView)
        {
            // Player inspect is Character (0x40). N3 Unknown=0 — Unknown=1 is the
            // monster path and stuck the official client on "Please wait".
            // Do not copy Name into FirstName — official 0x40 uses the DB first/last
            // strings (often empty). Unique name already arrives in SCFU.Name.
            // An organization member's info carries the org block: its rank name (retail captures 0x43 / 0x47: "Veteran",
            // "Applicant"), then the member's city (0 without one). Without it the info window shows no rank.
            // A planter's own info also lists the towers whose personal modifiers they carry (only an org member owns
            // towers); another player inspecting them does not see that list.
            Organizations.PlayerOrganization? organization = Organization;
            AcgItem[] towers = organization == null || !ownView ? []
                : Playfield?.GetService<LandControl.LandControlService>()?.PersonalTowerItems(Identity.Instance) ?? [];
            InfoPacketMessage message = BuildCharacterInfoPacket(
                0,
                organization == null ? InfoPacketType.Character
                    : towers.Length > 0 ? InfoPacketType.CharacterOrgTower : InfoPacketType.CharacterOrg,
                FirstName,
                LastName);
            InfoPacket info = message.Info;
            if (organization != null)
            {
                info.ClanLevel = organization.RankName ?? string.Empty;
                info.ClanCity = 0;
            }

            if (towers.Length > 0)
                info.Items = [.. towers];
            Logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "InfoPacket player={0} name={1} first='{2}' last='{3}' level={4} prof={5} hp={6}/{7}",
                    Identity.Instance,
                    Name ?? string.Empty,
                    info.FirstName,
                    info.LastName,
                    info.ProfessionLevel,
                    (int)info.Profession,
                    info.Health,
                    info.MaxHealth));
            return message;
        }

        /// <summary>
        /// Builds a FullCharacter login packet from current player state.
        /// Structure follows ZoneEngine FullCharacterMessageHandler.Filler without capture/runtime special cases.
        /// </summary>
        public FullCharacterMessage BuildFullCharacterMessage()
        {
            StatCollection stats = Stats;

            var message = new FullCharacterMessage
            {
                Identity = Identity,
                Version = 26,
                InventorySlots = [.. Inventory.BuildInventorySlots()],
                UploadedNanoIds = [.. UploadedNanoIds],
                Unknown2 = [],
                Unknown3 = 1,
                SkillLocks = BuildSkillLockEntries(),
                Unknown5 = 1,
                Unknown6 = [],
                Unknown7 = 1,
                NanoLineLocks = BuildNanoLineLockEntries()
            };

            message.Stats1 = BuildFullCharacterIntStats(stats, FullCharacterStats1);
            message.Stats2 = BuildFullCharacterIntStats(stats, FullCharacterStats2);
            message.Stats3 = BuildFullCharacterByteStats(stats, FullCharacterStats3);
            message.Stats4 = BuildFullCharacterShortStats(stats, FullCharacterStats4);

            message.AbsorbStats = [];
            // The client rebuilds its team and raid windows from this on every playfield it enters.
            message.Teams = [];
            Playfield?.GetService<Teams.TeamService>()?.FillFullCharacterTeam(this, message);
            message.UnknownIdentities = [];
            // The planter's personal tower modifiers: the client adds their effects itself (retail capture 2026-12-10).
            message.Spells = Playfield?.GetService<LandControl.LandControlService>()?.FullCharacterPersonalModifiers(this) ?? [];
            message.Perks = BuildPerkMap();

            LogFullCharacterInventory(message);
            return message;
        }

        /// <summary>
        /// Stats a new character does not store: never having been set means 0, and the client is sent 0 rather
        /// than nothing.
        /// </summary>
        static readonly HashSet<CharacterStat> ZeroWhenUnsetStats =
        [
            CharacterStat.XP,
            CharacterStat.LastSaveXP,
            CharacterStat.UnsavedXP,
            CharacterStat.SavedXP,
            // Live sends SK 0 on a level 200 that has none yet (capture 2026-11-29T05:49:38Z).
            CharacterStat.SK,
            CharacterStat.Specialization,
            CharacterStat.VP,
            CharacterStat.Commendations,
            CharacterStat.DailyMissionResets,
            CharacterStat.PVPDuelKills,
            CharacterStat.PVPDuelDeaths,
            CharacterStat.PVPProfessionDuelKills,
            CharacterStat.PVPProfessionDuelDeaths,
            CharacterStat.PVPRankedSoloKills,
            CharacterStat.PVPRankedSoloDeaths,
            CharacterStat.PVPRankedTeamKills,
            CharacterStat.PVPRankedTeamDeaths,
            CharacterStat.PVPSoloScore,
            CharacterStat.PVPTeamScore,
            CharacterStat.PVPDuelScore,
            // The client shows no perk reset timer for 0; left out, its default reads as a reset far in the future.
            CharacterStat.LastPerkResetTime,
        ];

        static GameTuple<int, int>[] BuildFullCharacterIntStats(StatCollection stats, CharacterStat[] ids)
        {
            // These are counted (stat id, value) arrays. Absent optional stats are omitted;
            // an explicit stored zero remains distinct from an absent value. Stats in ZeroWhenUnsetStats are
            // always sent, as 0 when unset.
            ids = ids.Where(id => stats.TryGetValue(id, out _) || ZeroWhenUnsetStats.Contains(id)
                                  || stats.WireValueOverride?.Invoke(id) != null).ToArray();
            var tuples = new GameTuple<int, int>[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                CharacterStat id = ids[i];
                tuples[i] = new GameTuple<int, int>
                {
                    Value1 = (int)id,
                    Value2 = stats.WireValueOverride?.Invoke(id) is int overridden
                        ? overridden
                        : ZeroWhenUnsetStats.Contains(id)
                            ? stats.GetOrZero(id)
                            : RequireWireStat(stats, id)
                };
            }

            return tuples;
        }

        static GameTuple<byte, byte>[] BuildFullCharacterByteStats(StatCollection stats, CharacterStat[] ids)
        {
            ids = ids.Where(id => stats.TryGetValue(id, out _)).ToArray();
            var tuples = new GameTuple<byte, byte>[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                CharacterStat id = ids[i];
                tuples[i] = new GameTuple<byte, byte>
                {
                    Value1 = (byte)id,
                    Value2 = checked((byte)RequireWireStat(stats, id))
                };
            }

            return tuples;
        }

        /// <summary>
        /// The 16-bit block. A base value outside the short range (a bad stored value) is clamped and logged rather
        /// than aborting the spawn: an overflow here locked the character out of every login.
        /// </summary>
        GameTuple<byte, short>[] BuildFullCharacterShortStats(StatCollection stats, CharacterStat[] ids)
        {
            ids = ids.Where(id => stats.TryGetValue(id, out _)).ToArray();
            var tuples = new GameTuple<byte, short>[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                CharacterStat id = ids[i];
                int value = RequireWireStat(stats, id);
                if (value is < short.MinValue or > short.MaxValue)
                {
                    Logger.Warn(string.Format(CultureInfo.InvariantCulture,
                        "FullCharacter character={0} stat={1} base={2} does not fit 16 bits; clamped",
                        Identity.Instance, id, value));
                    value = Math.Clamp(value, short.MinValue, short.MaxValue);
                }

                tuples[i] = new GameTuple<byte, short>
                {
                    Value1 = (byte)id,
                    Value2 = (short)value
                };
            }

            return tuples;
        }

        static int RequireWireStat(StatCollection stats, CharacterStat id)
        {
            // FullCharacter carries base only; the client derives full from gear/buffs.
            int value = stats.Get(id, StatDetail.Base);
            if (StatCollection.IsUnset(value))
                throw new InvalidOperationException("Unset FullCharacter stat: " + id);
            return value;
        }

        /// <summary>
        /// One line per inventory slot on every FullCharacter build (login, zone, reconnect): 30,000 lines per half hour
        /// of production log, so it is a Zoning-detail debug dump now.
        /// </summary>
        void LogFullCharacterInventory(FullCharacterMessage message)
        {
            if (!LogUtil.HasDetail(DebugInfoDetail.Zoning))
                return;

            InventorySlot[] slots = message.InventorySlots ?? [];
            Logger.Debug(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "FullCharacter inventory character={0} count={1}",
                    Identity.Instance,
                    slots.Length));

            for (int i = 0; i < slots.Length; i++)
            {
                InventorySlot slot = slots[i];
                Logger.Debug(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "FullCharacter item[{0}] placement={1} identity={2}:{3} low={4} high={5} ql={6} count={7} flags={8}",
                        i,
                        slot.Placement,
                        slot.Identity.Type,
                        slot.Identity.Instance,
                        slot.ItemLowId,
                        slot.ItemHighId,
                        slot.Quality,
                        slot.Count,
                        slot.Flags));
            }
        }

    }
}
