namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Loot;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;

    /// <summary>
    /// Treasure chest dynel. Shares open/loot flow with <see cref="Corpse"/> via <see cref="LootableDynel"/>.
    /// A locked chest cannot be opened until a Break and Enter item unlocks it.
    /// </summary>
    public class Chest : LootableDynel, IBreakAndEnterTarget
    {
        public const int LootCapacity = 20;

        float _collisionRadius;

        public Chest(Identity identity, int lootCapacity = LootCapacity, int lockDifficulty = 0)
            : base(identity, IdentityType.Container, lootCapacity)
        {
            LockDifficulty = Math.Max(0, lockDifficulty);
            IsLocked = LockDifficulty > 0;
        }

        public bool IsLocked { get; private set; }

        /// <summary>
        /// The item table this chest's contents were rolled from (its dungeon's Chests.json block or static plan); null
        /// when it was filled another way. Read by the GM <c>.chest</c> command.
        /// </summary>
        public IReadOnlyList<Mobs.MobItemTableEntry>? RolledTable { get; init; }

        /// <summary>The quality <see cref="RolledTable"/> rolled at: the mission's, or the static dungeon's chest QL.</summary>
        public int RolledQuality { get; init; }

        /// <summary>Where <see cref="RolledTable"/> came from, for the GM view ("mission chest", the static dungeon's name).</summary>
        public string? RolledFrom { get; init; }

        public object LootGate { get; } = new();

        /// <summary>Players whose takes from this chest are applied in memory with their durable row change still queued.</summary>
        readonly HashSet<Player> _pendingTakers = new();

        /// <summary>
        /// Records a take or delete applied on the tick whose row relocation is queued with the player's flush
        /// (<see cref="Inventory.InventoryActionService.QueueSharedSourceRelocation"/>). Called under <see cref="LootGate"/>.
        /// </summary>
        public void RecordPendingTake(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            lock (LootGate)
                _pendingTakers.Add(player);
        }

        /// <summary>
        /// Writes every queued take before a new opener is shown the stored rows: a reload inside the coalesce window
        /// would otherwise offer an item a player already holds. A hard flush with nothing left to write returns at
        /// once, so this costs a transaction only when the chest is reopened within that window. A quarantined taker is
        /// skipped: storage is already the authority for them. A flush that cannot run keeps the chest closed for this
        /// attempt and the takers recorded, so the next open tries again.
        /// </summary>
        bool SettlePendingTakes()
        {
            Player[] takers;
            lock (LootGate)
            {
                if (_pendingTakers.Count == 0)
                    return true;
                takers = [.. _pendingTakers];
                _pendingTakers.Clear();
            }

            InventoryFlushService? flush = Playfield?.GetService<InventoryFlushService>();
            for (int i = 0; i < takers.Length; i++)
            {
                Player taker = takers[i];
                if (taker.IsPersistenceQuarantined)
                    continue;
                try
                {
                    if (flush == null)
                        throw new InvalidOperationException("No inventory flush service is available to settle chest takes.");
                    flush.HardFlush(taker, onOwnTick: ReferenceEquals(taker.Playfield, Playfield));
                }
                catch (Exception exception)
                {
                    lock (LootGate)
                        for (int remaining = i; remaining < takers.Length; remaining++)
                            _pendingTakers.Add(takers[remaining]);
                    Playfield?.GetService<Logging.IZoneLogger>()?.Warn(
                        "Chest " + Identity.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " stays closed: a queued take by character "
                        + taker.Identity.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " could not be stored before reopening. " + exception.Message);
                    return false;
                }
            }
            return true;
        }

        public float CollisionRadius
        {
            get => _collisionRadius;
            set
            {
                if (!float.IsFinite(value) || value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _collisionRadius = value;
            }
        }

        public override double GetCollisionRadius() => CollisionRadius;

        public ChestSpawnDefinition? SpawnDefinition { get; set; }

        public Func<Player, bool>? AccessValidator { get; set; }

        /// <summary>Reloads authoritative durable contents before each new open, never on a close toggle.</summary>
        public Func<Chest, bool>? RefreshLoot { get; set; }

        /// <summary>
        /// Called when the chest, opened and emptied, is despawned (<see cref="ZoneEngine_New.Core.Playfield.SpawnService"/>): a mission chest
        /// records it so a later build of its dungeon leaves the chest out.
        /// </summary>
        public Action<Chest>? DespawnedEmpty { get; set; }

        /// <summary>Generated mission chests bind the current RK policy; generic containers retain their own rules.</summary>
        public Func<Item, bool>? LootItemValidator { get; set; }

        /// <summary>
        /// Every take path (move, stack join, delete) asks this before an item leaves the chest: an item up for a Need or
        /// Greed roll stays put until the roll closes.
        /// </summary>
        public bool CanDistribute(Item item) => !IsHeldForRoll(item) && PassesLootPolicy(item);

        internal bool PassesLootPolicy(Item item) => LootItemValidator?.Invoke(item) != false;

        /// <summary>Instance ids up for an open Need or Greed roll (<see cref="LootRollService"/>).</summary>
        readonly HashSet<int> _heldForRoll = new();

        /// <summary>Instance ids already rolled for on this chest: a later opener's team does not roll them again.</summary>
        readonly HashSet<int> _rolled = new();

        /// <summary>
        /// Holds a stored item for a roll, keyed by instance id because a reopen rebuilds the chest's items from their rows.
        /// False when it has no row id or was rolled for already.
        /// </summary>
        internal bool TryHoldForRoll(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            lock (LootGate)
                return item.InstanceId > 0 && _rolled.Add(item.InstanceId) && _heldForRoll.Add(item.InstanceId);
        }

        internal void ReleaseRollHold(int instanceId)
        {
            lock (LootGate)
                _heldForRoll.Remove(instanceId);
        }

        internal bool IsHeldForRoll(Item item)
        {
            lock (LootGate)
                return _heldForRoll.Contains(item.InstanceId);
        }

        /// <summary>A Need or Greed team member opening the chest puts its items up for rolls.</summary>
        protected override void OnOpened(Player player)
            => Playfield?.GetService<LootRollService>()?.OnChestOpened(this, player);

        /// <summary>Stat 299 a lockable chest must carry for the client to allow a lock pick on it.</summary>
        public int LockDifficulty { get; }

        /// <summary>
        /// Flags (stat 0) bit the client reads as Locked, as on doors: the captured retail locked mission chest is
        /// 0x20001841 (mission-20261011-004128-b8e7bf2e, ordinal 480). Without it the client draws a locked chest as
        /// unlocked and the server's refusal of its use is silent. The 0x64 unlock result clears it on the clients.
        /// </summary>
        public const uint LockedFlag = 0x40;

        public override MessageBody BuildSpawnMessage()
        {
            ChestSpawnDefinition definition = SpawnDefinition
                ?? throw new InvalidOperationException("Chest appearance has not been configured.");
            definition.Validate();
            var stats = new GameTuple<Stat, int>[definition.Stats.Length];
            for (int i = 0; i < stats.Length; i++)
            {
                uint value = definition.Stats[i].Value;
                // The appearance is shared by every chest drawn from it; the Locked bit is this chest's own state.
                if (definition.Stats[i].StatId == (int)CharacterStat.Flags)
                    value = IsLocked ? value | LockedFlag : value & ~LockedFlag;
                stats[i] = new GameTuple<Stat, int>
                {
                    Value1 = (Stat)definition.Stats[i].StatId,
                    Value2 = unchecked((int)value)
                };
            }

            // Retail mission-20261011-004128-b8e7bf2e, ordinal 480: positioned common prefix,
            // empty optional blob, lockable marker/list and chest marker; contents are a separate packet.
            return new ChestFullUpdateMessage
            {
                Identity = Identity,
                Unknown = 0,
                Unknown1 = 11,
                OwnerType = 0,
                OwnerInstance = 0,
                Position = (LostEden.Protocol.GameData.Vector3)Position,
                Rotation = (LostEden.Protocol.GameData.Quaternion)Rotation,
                PlayfieldId = Playfield?.ClientPlayfieldId ?? 0,
                StateMachine = new Identity
                {
                    Type = (IdentityType)definition.StateMachineType,
                    Instance = definition.StateMachineInstance
                },
                Unknown5 = definition.HeaderStatBytes,
                Stats = stats,
                UnknownData = [],
                Unknown7 = 2,
                Unknown8 = definition.LockableValue,
                UnknownArray = [],
                Unknown9 = 3
            };
        }

        public override bool TryUse(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            // Settled outside the loot gate: a hard flush takes the taker's persistence gate, which the move path takes
            // before this gate. Everything that opens or takes from a chest runs on its playfield's tick thread.
            if (!IsOpen && !SettlePendingTakes())
                return false;
            bool opening;
            lock (LootGate)
            {
                if (!CanInteract(player))
                    return false;
                // Only the opener's own fight stops it: a teammate's fight or the opener's pets fighting do not.
                if (!IsOpen && player.IsInCombat)
                {
                    ClientFeedback.Send(player, ClientFeedback.ChestInFight);
                    return false;
                }
                if (!IsOpen && (!CanOpenLoot(player) || RefreshLoot?.Invoke(this) == false))
                    return false;
                opening = !IsOpen;
                if (!base.TryUse(player))
                    return false;
            }

            if (opening)
                RunOnOpen(player);
            return true;
        }

        /// <summary>The item template the chest is drawn as (its ACGItemTemplateID spawn stat), 0 when it has none.</summary>
        public int TemplateId
        {
            get
            {
                foreach (ChestSpawnStat stat in SpawnDefinition?.Stats ?? [])
                {
                    if (stat.StatId == (int)CharacterStat.ACGItemTemplateID)
                        return (int)stat.Value;
                }

                return 0;
            }
        }

        /// <summary>The name of the template the chest is drawn as ("Treasure chest", "Skeleton"); "Chest" when it has none.</summary>
        public string Name
            => TemplateId is > 0 and int templateId
                && Playfield?.GetService<IItemTemplateCatalog>() is { } catalog
                && catalog.TryGet(templateId, out ItemTemplate template) && !string.IsNullOrEmpty(template.Name)
                    ? template.Name
                    : "Chest";

        /// <summary>
        /// The chest template's OnOpen functions, on the opener as their own caster. A Shadow Rift (162451-162454,
        /// 162630-162632) is an empty container whose OnOpen casts its blessing (162809 Blessed by the Eagle, whose
        /// CastChance picks the opener's level tier): live, using one sent the empty container, CastNanoSpell 162809
        /// then 162815 from the player on the player, the buff, and the rift's Despawn (capture 2026-11-27T13:46:46Z).
        /// The rift goes as any opened empty chest does. Templates without OnOpen (the loot chests) do nothing here.
        /// Here, not live: the opener's living teammates on this playfield within <see cref="TeamOnOpenRange"/> of the
        /// chest get the same functions, each on themselves, so each gets the blessing tier of their own level.
        /// </summary>
        void RunOnOpen(Player player)
        {
            if (Playfield is not { } playfield || TemplateId <= 0
                || playfield.GetService<IItemTemplateCatalog>() is not { } catalog
                || !catalog.TryGet(TemplateId, out ItemTemplate template)
                || !template.SpellList.ContainsKey(EventType.OnOpen))
                return;

            var inventory = playfield.GetRequiredService<IInventoryRepository>();
            var items = playfield.GetRequiredService<IItemBuilder>();
            template.ExecuteSpells(EventType.OnOpen, player, inventory, items, source: player);

            if (playfield.GetService<TeamService>()?.GetTeam(player) is not { } team)
                return;
            var registry = playfield.GetRequiredService<DynelRegistry>();
            foreach (int memberId in team.MemberIds)
            {
                if (memberId == player.Identity.Instance
                    || !registry.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = memberId }, out Dynel? dynel)
                    || dynel is not Player mate || mate.IsDead || !ReferenceEquals(mate.Playfield, playfield)
                    || Distance3D(mate) > TeamOnOpenRange)
                    continue;
                template.ExecuteSpells(EventType.OnOpen, mate, inventory, items, source: mate);
            }
        }

        /// <summary>
        /// Teammates within this of the chest share its OnOpen (a Shadow Rift's blessing): the kill XP share range
        /// (Character.TeamShareRange). Server choice, not capture-backed.
        /// </summary>
        const double TeamOnOpenRange = 100.0;

        protected override bool CanOpenLoot(Player player) => !IsLocked && CanInteract(player);

        public bool CanTransferLoot(Player player)
            => OpenerIdentity == player.Identity && !IsLocked && CanInteract(player);

        public override void Tick(double deltaTime)
        {
            lock (LootGate)
                base.Tick(deltaTime);
        }

        bool CanInteract(Player player)
            => SpawnDefinition != null && Playfield != null && !player.IsDead && !player.IsPersistenceQuarantined
                && player.Session?.State == SessionState.InPlay && ReferenceEquals(player.Session.Player, player)
                && ReferenceEquals(player.Playfield, Playfield) && GetEdgeDistanceTo(player) <= OpenRange
                && Playfield.GetRequiredService<DynelRegistry>().TryGet(Identity, out Dynel? registered)
                && ReferenceEquals(registered, this) && AccessValidator?.Invoke(player) != false;

        /// <summary>
        /// A Break and Enter item used on the locked chest: it unlocks, and opens for the picker through the same open a
        /// Use takes (pending takes settled, combat and access checks, contents refreshed, Need or Greed rolls, OnOpen).
        /// The 0x64 action result only unlocks the stock client's chest; without the open the picker had to use it again.
        /// An open that the use checks refuse (the picker in a fight) leaves the chest unlocked for a later use.
        /// </summary>
        public BreakAndEnterResult TryBreakAndEnter(Player player, int pickRating)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!IsLocked || Playfield == null || player.IsDead || !ReferenceEquals(player.Playfield, Playfield)
                || GetEdgeDistanceTo(player) > OpenRange)
                return BreakAndEnterResult.Refused;

            if (pickRating < LockDifficulty)
            {
                BreakAndEnterActions.SendFailed(this, player);
                return BreakAndEnterResult.Failed;
            }

            IsLocked = false;
            Playfield.GetRequiredService<PlayfieldLocality>().Announce(this,
                BreakAndEnterActions.Result(Identity, player.Identity, BreakAndEnterActions.Unlocked), includeSelf: true);
            // Never while open: a Use on an open chest by its opener closes it. A locked chest is never open.
            if (!IsOpen)
                TryUse(player);
            return BreakAndEnterResult.Unlocked;
        }
    }
}
