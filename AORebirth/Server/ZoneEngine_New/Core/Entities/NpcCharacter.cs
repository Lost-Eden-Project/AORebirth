namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Frozen;
    using System.Collections.Generic;
    using System.Globalization;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Trade;

    /// <summary>
    /// Monster / NPC character. Holds template-backed spawn data not shared with players.
    /// </summary>
    public class NpcCharacter : Character, IUsableDynel
    {
        public const int EquipmentCapacity = 999;

        readonly IItemBuilder _items;
        readonly Dictionary<int, string> _equipmentSawHashes = new();
        readonly HashSet<int> _combatWeaponSlots = new();
        List<Item>? _carriedLoot;

        public NpcCharacter(Identity identity, IItemBuilder items)
            : base(identity)
        {
            ArgumentNullException.ThrowIfNull(items);
            _items = items;
            Equipment = new Container(IdentityType.WeaponPage, offset: 0, capacity: EquipmentCapacity, instanceId: identity.Instance);
        }

        /// <summary>Source mob template when this NPC was spawned from GameData mob templates.</summary>
        public MobTemplate? MobTemplate { get; set; }

        /// <summary>Features this one NPC carries beyond its template's (a dungeon population's "Features"); null: none.</summary>
        HashSet<Mobs.NpcFeature>? _addedFeatures;

        /// <summary>Gives this NPC alone a feature its template does not list.</summary>
        public void AddFeature(Mobs.NpcFeature feature) => (_addedFeatures ??= new()).Add(feature);

        /// <summary>The features given to this NPC alone (<see cref="AddFeature"/>); null when none were.</summary>
        public IReadOnlyCollection<Mobs.NpcFeature>? AddedFeatures => _addedFeatures;

        /// <summary>The feature from its template (MonsterCombatRules.json) or given to this NPC alone (<see cref="AddFeature"/>).</summary>
        public bool HasFeature(Mobs.NpcFeature feature)
            => MobTemplate?.Has(feature) == true || _addedFeatures?.Contains(feature) == true;

        /// <summary>Granted only by an accepted runtime combat adapter, never by a template or name.</summary>
        public virtual bool AcceptsPlayerCombatNanos => false;
        /// <summary>Interpolated worn items and expanded monster weapons. Capacity 50.</summary>
        public Container Equipment { get; }

        /// <summary>
        /// False for NoCombat NPCs: vendors and other non-combat NPCs. A NoCombat NPC cannot be attacked, attack, cast or
        /// be cast on.
        /// </summary>
        public bool Attackable { get; set; } = true;

        /// <summary>
        /// The NPC never paths, wanders or chases, and fights from where it stands: its MonsterData Features (stat 224,
        /// copied on at spawn) lack <see cref="GameData.MonsterBodyFeatures.CanMove"/>, or its hash's rules list
        /// <see cref="Mobs.NpcFeature.NoMove"/> (MonsterCombatRules.json) for a body that could move. Unknown Features
        /// count as mobile.
        /// </summary>
        public bool IsImmobile
            => MobTemplate?.Has(Mobs.NpcFeature.NoMove) == true
                || Stats.TryGetValue(CharacterStat.Features, out int features) && !StatCollection.IsUnset(features)
                && GameData.MonsterBodyFeatures.IsImmobile(features);

        /// <summary>
        /// Its MonsterData Features (stat 224, copied on at spawn) carry
        /// <see cref="GameData.MonsterBodyFeatures.CantBeAttacked"/>: an effect body such as Alien Napalm. Nobody may
        /// attack it, but unlike a NoCombat NPC it keeps its brain and still casts its own nanos (the napalm's burn).
        /// </summary>
        public bool BodyCantBeAttacked
            => Stats.TryGetValue(CharacterStat.Features, out int features) && !StatCollection.IsUnset(features)
                && GameData.MonsterBodyFeatures.IsUnattackable(features);

        /// <summary>
        /// A jammed turret or a freed spirit (<see cref="GameData.MonsterBodyFeatures.Disabled"/> in its Features): it
        /// never fights again. Its next spawn takes its body's own Features and fights as usual.
        /// </summary>
        public bool IsDisabled
            => Stats.TryGetValue(CharacterStat.Features, out int features) && !StatCollection.IsUnset(features)
                && GameData.MonsterBodyFeatures.IsDisabled(features);

        /// <inheritdoc/>
        public override bool KeepsHeading => MobTemplate?.Has(Mobs.NpcFeature.NoRotate) == true;

        /// <summary>
        /// Shop backing this NPC when its equipment includes a vending machine item. The machine is
        /// not registered as a world dynel: it exists only as the pane behind this character.
        /// </summary>
        public VendingMachine? Shop { get; private set; }

        public NpcBrain? Brain { get; private set; }

        /// <summary>The NpcScripts program this NPC runs; null for the (vast) majority that run none.</summary>
        public NpcScripts.NpcScriptRunner? Scripts { get; private set; }

        /// <summary>
        /// Vector3 script parameters this NPC alone has, by name, in place of its binding's Args. Set before its script is
        /// attached (SpawnMob's configure).
        /// </summary>
        public IReadOnlyDictionary<string, AORebirth.Core.Vector.Vector3>? ScriptVectors { get; set; }

        /// <summary>Adds a program: the first becomes <see cref="Scripts"/>, later ones (feature overlays) chain after it.</summary>
        public void AttachScript(NpcScripts.NpcScriptRunner runner)
        {
            ArgumentNullException.ThrowIfNull(runner);
            if (Scripts == null)
                Scripts = runner;
            else
                Scripts.Append(runner);
        }

        /// <summary>The scripted NPC whose SpawnNpc made this one; null for every other NPC.</summary>
        public NpcCharacter? ScriptOwner { get; set; }

        /// <summary>
        /// The NPC whose equipment (DelayedSpawnNpc) brought this one into the world, as a boss's heal towers; null for
        /// every other NPC. A death spawn's spawner is already dead.
        /// </summary>
        public NpcCharacter? ItemSpawner { get; set; }

        /// <summary>
        /// The character an item or nano function (SpawnMonster2) put this NPC on: the player inside Technician Rik-Rak's
        /// cage (bug #1128). <see cref="Identity.None"/> for every other NPC.
        /// </summary>
        public Identity SpawnedOn { get; set; } = Identity.None;

        /// <summary>
        /// The NPC whose script Signal op last reached this one (a boss waking its towers); null until one does. An
        /// Aggro OwnerTarget op falls back to it when this NPC has no <see cref="ScriptOwner"/> or <see cref="ItemSpawner"/>.
        /// </summary>
        public NpcCharacter? SignalSender { get; set; }

        /// <summary>
        /// SpawnNpc generations behind this NPC: 0 for a placed or hash-spawned NPC, 1 for its adds, and so on. A death
        /// spawn starts again at 0: it stands in for the NPC that died, as a placed one would.
        /// </summary>
        public int ScriptSpawnDepth { get; set; }

        /// <summary>
        /// Death spawns (DelayedSpawnNpc OnTerminate) behind this NPC: 0 for a placed NPC, 1 for what its death brings,
        /// and so on. Adds and on-spawn spawns carry their spawner's count, so a chain of bosses each spawning the next
        /// still ends at <see cref="SpawnService.MaxDeathSpawnDepth"/>.
        /// </summary>
        public int DeathSpawnDepth { get; set; }

        /// <summary>
        /// Set when this NPC's equipment spawns are placed in a room's frame (SpawnNpc RoomItemSpawns, and every NPC those
        /// spawns bring in after it); null for every other NPC. See <see cref="ZoneEngine_New.Core.Playfield.RoomItemSpawns"/>.
        /// </summary>
        public ZoneEngine_New.Core.Playfield.RoomItemSpawns? RoomItemSpawns { get; set; }

        /// <summary>Where this NPC was spawned: the point its <see cref="RoomItemSpawns"/> offsets are measured from.</summary>
        public AORebirth.Core.Vector.Vector3 ItemSpawnOrigin { get; set; }

        /// <summary>Milliseconds this NPC outlives its <see cref="ScriptOwner"/>'s death, reset or despawn; -1 when independent of it.</summary>
        public int OwnerDespawnDelayMs { get; set; } = -1;

        /// <summary>
        /// The spawning runner, tag and owner epoch when that program has AddDied handlers; its kill (never a despawn)
        /// reaches the runner once. Null for every other NPC.
        /// </summary>
        public NpcScripts.NpcScriptAddLink? ScriptLink { get; set; }

        /// <summary>Tick clock (<see cref="Environment.TickCount64"/>) at which this NPC leaves the world as a despawn; 0 for never.</summary>
        public long DespawnAtMs { get; set; }

        /// <summary>The pet state when this NPC is someone's summoned pet; null for ordinary NPCs.</summary>
        public Pets.PetController? Pet { get; private set; }

        /// <summary>The character that summoned this pet; null for ordinary NPCs.</summary>
        public Character? PetOwner => Pet?.Owner;

        /// <summary>
        /// Allied combat (MustAlliedCombat / MustNotAlliedCombat) read on this NPC: a player's pet shares its owner's
        /// allies (the owner, the owner's pets, the owner's team and their pets); any other NPC is its own only ally.
        /// Health and Nano Recharger 291082 aims MustNotAlliedCombat at its target, which may be the user's pet.
        /// Every other leaf goes to <see cref="Character.ResolveRequirement"/>.
        /// </summary>
        public override bool? ResolveRequirement(ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            return (Operator)requirement.Operator switch
            {
                Operator.NpcTemplateHash => HasNpcHash(requirement.Value),
                Operator.MustNotAlliedCombat => !IsAlliedInCombat(),
                Operator.MustAlliedCombat => IsAlliedInCombat(),
                _ => base.ResolveRequirement(requirement)
            };
        }

        /// <summary>
        /// <see cref="Operator.NpcTemplateHash"/>: the NPC's template hash, its four characters packed big-endian in
        /// the value. Bane of Ice 269992 is used only on 1347635525 = 0x50534945 = "PSIE", the Pulsating Ice Obelisk
        /// (ToUse and its NpcSayRobotSpeech criterion); the Kyr'Ozch Technician's tower buffs (287515) read it from
        /// their own caster. Only an NPC answers it; every other character fails it.
        /// </summary>
        internal const int NpcHashOperator = (int)Operator.NpcTemplateHash;

        /// <summary>True when the spawn hash or the resolved template's hash is <paramref name="packedHash"/>.</summary>
        internal bool HasNpcHash(int packedHash)
        {
            Span<char> hash = stackalloc char[4];
            for (int i = 0; i < 4; i++)
                hash[i] = (char)((packedHash >> (24 - (8 * i))) & 0xFF);
            return MemoryExtensions.Equals(SpawnHash, hash, StringComparison.Ordinal)
                || MemoryExtensions.Equals(MobTemplate?.Hash, hash, StringComparison.Ordinal);
        }

        bool IsAlliedInCombat() => PetOwner is Player owner ? owner.IsAlliedInCombat() : IsInCombat;

        /// <summary>Makes this NPC a pet. Called before it is first sent, so observers get it as one.</summary>
        internal void BindPet(Pets.PetController controller)
        {
            ArgumentNullException.ThrowIfNull(controller);
            Pet = controller;
            Stats.Set(CharacterStat.Flags,
                GetClientCharacterFlags() | (int)CharacterFlags.Pet,
                StatDetail.Base, dirty: true);
        }

        internal void UnbindPet()
        {
            Pet = null;
            Stats.Set(CharacterStat.Flags,
                GetClientCharacterFlags() & ~(int)CharacterFlags.Pet,
                StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// The hash this NPC was spawned from (a family/META hash from Spawns.json or a command). The resolved
        /// <see cref="MobTemplate"/> carries the child leaf hash instead. Quests name NPCs by this one.
        /// </summary>
        public string? SpawnHash { get; set; }

        /// <summary>
        /// Lives on the server only: never spawned on, or announced to, any client (GMs' included). A raid director, the
        /// invisible host whose NPC script runs an alien city raid, is one. Set before the NPC is registered.
        /// </summary>
        public bool ServerOnly { get; set; }

        /// <summary>The hash spawn point's key (hash, position, stack ordinal), or null when no spawn point owns it.</summary>
        public string? SpawnPointKey { get; set; }

        /// <summary>
        /// The key of the spawn point whose NPC's death brought this one, handed on down a chain (Uklesh the Frozen, Khalum,
        /// Aztur the Immortal); null for every other NPC.
        /// </summary>
        public string? DeathSpawnPointKey { get; set; }

        /// <summary>It came in with <paramref name="dead"/>'s death, in its stead.</summary>
        internal void StandsInFor(NpcCharacter dead) => DeathSpawnPointKey = dead.SpawnPointKey ?? dead.DeathSpawnPointKey;

        /// <summary>
        /// What was killed, by spawn point, and when it is due again, where the playfield may split into phases: whoever
        /// loots it counts as having killed it.
        /// </summary>
        internal (string Point, DateTime DueUtc)? Kill { get; set; }

        /// <summary>When it spawned, on the module clock (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>).</summary>
        public long SpawnedAt { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp();

        public bool IsAiBusy => Brain?.IsBusy == true;

        /// <summary>
        /// Holds an item SpawnItem gave this NPC until its corpse loots it alongside the item table roll. False once
        /// the NPC already carries a full corpse's worth.
        /// </summary>
        public bool TryCarryLoot(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            _carriedLoot ??= new List<Item>();
            if (_carriedLoot.Count >= Corpse.LootCapacity)
                return false;

            _carriedLoot.Add(item);
            return true;
        }

        /// <summary>The carried items, handed to the corpse once; later calls return null.</summary>
        public IReadOnlyList<Item>? TakeCarriedLoot()
        {
            List<Item>? carried = _carriedLoot;
            _carriedLoot = null;
            return carried;
        }

        /// <summary>
        /// Binds a shop to this NPC and flags the character so the client draws the vendor cart.
        /// </summary>
        public void AttachShop(VendingMachine machine)
        {
            ArgumentNullException.ThrowIfNull(machine);

            Shop = machine;
            machine.OwnerNpc = this;
            SetCharacterFlag(CharacterFlags.HasItemsForSale, true);
        }

        public void AttachBrain(NpcBrain brain)
        {
            ArgumentNullException.ThrowIfNull(brain);
            Brain = brain;
        }

        /// <summary>Using a vendor NPC opens its shop; other NPCs have no use action yet.</summary>
        public bool TryUse(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);

            if (Scripts is { } scripts && !IsDead && player.Playfield == Playfield && GetEdgeDistanceTo(player) <= LootableDynel.OpenRange)
            {
                // A script that answers the use gives a sneaking user away, though the use itself opens nothing.
                if (scripts.Subscribes(NpcScripts.NpcScriptTrigger.Used))
                    player.BreakSneak();
                scripts.Raise(NpcScripts.NpcScriptTrigger.Used);
            }

            VendingMachine? shop = Shop;
            if (shop == null || IsDead || Playfield == null || player.Playfield == null)
                return false;

            if (player.Playfield.Identity.Instance != Playfield.Identity.Instance)
                return false;

            if (GetEdgeDistanceTo(player) > LootableDynel.OpenRange)
                return false;

            return Playfield.GetRequiredService<TradeService>().TryOpenShop(player, shop);
        }

        /// <summary>
        /// Shops close the moment the vendor dies, not when the corpse swap lands: the flag has to be
        /// gone before <see cref="Character.OnDeath"/> snapshots stats onto the corpse, and shoppers
        /// must not be able to keep trading with a dead vendor during the swap delay.
        /// </summary>
        public override void OnDeath(Character? killer = null)
        {
            if (IsDead)
                return;

            ReleaseForDeath("vendor died");
            Brain?.ScriptReleaseMovement();
            Scripts?.Raise(NpcScripts.NpcScriptTrigger.Death);

            // A scripted add's kill tells the program that spawned it (AddDied); despawns never pass here.
            if (ScriptLink is { } link)
            {
                ScriptLink = null;
                link.Runner.OnAddKilled(link);
            }

            // Stock monster spawns on its equipment (DelayedSpawnNpc OnTerminate: a cocoon's hatchling), from where it fell.
            if (!IsReturnedObjective)
                Playfield?.GetService<SpawnService>()?.ScheduleEquipmentSpawns(this, EventType.OnTerminate, killer);

            // Its equipment's death casts (The Great Ice Golem's Chill of the Ice Golem on the players around it) go off
            // while it still stands; a pet's death, like its rewards, gives nobody anything.
            if (Pet == null
                && Playfield?.GetService<IItemBuilder>() is { } deathItems
                && Playfield.GetService<Data.IInventoryRepository>() is { } deathInventory)
                WearCastNano.ApplyDeath(this, deathItems, deathInventory);

            base.OnDeath(killer);
        }

        /// <summary>
        /// EXPLOIT guard: a mission's target put back after a death that finished no mission. Its kill finishes the mission
        /// and is worth nothing else: XP, faction, loot and kill quests were given the first time.
        /// </summary>
        public bool IsReturnedObjective { get; private set; }

        internal void MarkReturnedObjective()
        {
            IsReturnedObjective = true;
            ForfeitSpoils();
        }

        /// <summary>It was despawned as if dead (its script's Despawn, a GM): nobody killed it.</summary>
        internal bool LeftAlive { get; private set; }

        /// <summary>
        /// GM <c>.despawn</c>: the same NPC cleanup as a death, then <see cref="Character.DespawnAsDeath"/>. The NPC always
        /// leaves the world, including kinds that keep their dead body around for a while.
        /// </summary>
        public override void DespawnAsDeath()
        {
            if (IsDead)
                return;

            LeftAlive = true;
            ReleaseForDeath("vendor despawned");
            ScriptLink = null;
            base.DespawnAsDeath();
            if (Playfield != null)
                Playfield.GetRequiredService<SpawnService>().DespawnNpc(this);
        }

        /// <summary>What an NPC lets go of when it dies or is despawned as dead: its brain, pet bookkeeping, pets and shop.</summary>
        void ReleaseForDeath(string shopCloseReason)
        {
            // A charmed NPC dies as itself, not as a pet: the charm ends first, so its body and rewards are its own.
            if (Pet is { IsCharmed: true })
                Playfield?.GetService<Pets.PetService>()?.EndCharm(this, "died", turnOnOwner: false, staysInWorld: false);

            Brain?.OnOwnerDied();

            // A pet's death gives nobody a reward and leaves no body to loot.
            if (Pet != null)
            {
                ClearKillRewards();
                Playfield?.GetService<Pets.PetService>()?.OnPetDied(this);
            }
            else if (!LeftAlive)
            {
                Playfield?.GetService<HashSpawnSystem>()?.NoteKill(this);
                // Before anyone can touch the body: its loot is for characters who now have the raid's lock.
                RaidLockGuard.OnKilled(this);
            }

            // An NPC's pets fall with it.
            if (OwnedPets.Count > 0)
                Playfield?.GetService<Pets.PetService>()?.DismissAll(this, "owner died");

            VendingMachine? shop = Shop;
            if (shop != null)
            {
                SetCharacterFlag(CharacterFlags.HasItemsForSale, false);
                Playfield?.GetRequiredService<TradeService>().CloseMachine(shop, shopCloseReason);
            }
        }

        /// <summary>Pets leave no corpse.</summary>
        protected override void SpawnDeathCorpse()
        {
            if (Pet == null)
                base.SpawnDeathCorpse();
        }

        protected override void RemoveFromWorldAfterDeath()
        {
            if (Playfield == null)
                return;

            Playfield.GetRequiredService<SpawnService>().DespawnNpc(this);
        }

        /// <summary>
        /// Extra spawn packets a client needs when this NPC enters visibility. A vendor's shop pane
        /// is bound by a VendingMachineFullUpdate carrying this character as its NpcIdentity.
        /// </summary>
        public override IEnumerable<MessageBody> BuildSpawnCompanionMessages()
        {
            VendingMachine? shop = Shop;
            if (shop != null && !IsDead)
                yield return shop.BuildSpawnMessage();

            if (BuildKnubotStatMessage() is { } knubot)
                yield return knubot;
        }

        /// <summary>
        /// HasKnubotData for an NPC with a Knubot script: without it the client's use action on the NPC
        /// is a trade, with it the client opens the KnuBot chat.
        /// </summary>
        protected StatMessage? BuildKnubotStatMessage()
        {
            if (IsDead || Playfield?.GetService<Knubot.KnubotCatalog>() is not { } knubot || !knubot.TryResolve(this, out _))
                return null;

            return BuildKnubotDataMessage(1);
        }

        /// <summary>HasKnubotData with an explicit value: 0 takes the Knubot chat away from a client that was told 1.</summary>
        internal StatMessage BuildKnubotDataMessage(uint value) => new()
        {
            Identity = Identity,
            Stats = { new((Stat)CharacterStat.HasKnubotData, value) }
        };

        void SetCharacterFlag(CharacterFlags flag, bool set)
        {
            int flags = Stats.GetOrZero(CharacterStat.Flags);
            int updated = set ? flags | (int)flag : flags & ~(int)flag;
            if (updated == flags)
                return;

            Stats.Set(CharacterStat.Flags, updated, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// Announces a WeaponInstance after SCFU for the visual right-hand weapon when it has a
        /// non-zero WeaponMesh. Monster weapons are never announced; SAW and AttackInfo carry them.
        /// </summary>
        public override List<WeaponItemFullUpdateMessage> BuildWeaponInstanceMessages()
        {
            var messages = new List<WeaponItemFullUpdateMessage>();
            if (VisualRightHand == null)
                return messages;

            WeaponItemFullUpdateMessage? visible = TryBuildWeaponItemFullUpdate(
                VisualRightHand,
                (int)WeaponSlots.Righthand,
                visibleHand: true);
            if (visible != null)
                messages.Add(visible);
            return messages;
        }

        public override InfoPacketMessage BuildInfoPacket()
        {
            int[]? factions = SidedFactions();
            if (factions == null)
                return BuildCharacterInfoPacket(1, InfoPacketType.Monster, string.Empty, string.Empty);

            // Retail's sided-mob packet (0x70): level and title level 1, the twelve faction values after the info text.
            InfoPacketMessage message = BuildCharacterInfoPacket(1, InfoPacketType.SidedMonster, string.Empty, string.Empty);
            message.Info.ProfessionLevel = 1;
            message.Info.TitleLevel = 1;
            message.Info.Factions = factions;
            return message;
        }

        /// <summary>
        /// This monster's twelve faction stats in the info packet's order (ClanSentinels to ClanRedeemed); null when it
        /// carries none of them, an unsided monster.
        /// </summary>
        int[]? SidedFactions()
        {
            int[]? factions = null;
            for (int i = 0; i < 12; i++)
            {
                int value = Stats.GetOrZero(CharacterStat.ClanSentinels + i);
                if (value == 0 || StatCollection.IsUnset(value))
                    continue;
                factions ??= new int[12];
                factions[i] = value;
            }

            return factions;
        }

        /// <summary>
        /// SimpleCharFullUpdate's byte after the NPC's TowerType (Gamecode.dll 0x10078f4b): non-zero makes the client play
        /// the tower's build effect. Only a land control tower that was just planted sends 1.
        /// </summary>
        internal virtual byte TowerBuildEffect => 0;

        public override void Tick(double deltaTime)
        {
            // A scripted add past its time leaves as a GM despawn would; one compare for everyone else.
            if (DespawnAtMs != 0 && !IsDead && Environment.TickCount64 >= DespawnAtMs)
            {
                DespawnAtMs = 0;
                DespawnAsDeath();
                return;
            }

            // Before the brain, so a walk the program asks for this tick is seen by this tick's think. A waiting
            // runner is one compare; a dead NPC still runs its Death handler until the corpse swap takes it.
            if (Scripts != null)
            {
                TickStallWatch.Stage("npc.script", Identity.Instance);
                Scripts.Tick(Environment.TickCount64);
            }

            TickFear();
            if (!IsDead)
                Brain?.Tick(deltaTime);

            TickStallWatch.Stage("npc.base", Identity.Instance);
            base.Tick(deltaTime);
        }

        /// <summary>
        /// Repeating effects already on this NPC are running (NanoRuntime.TickPeriodicEffects): what they do is no fresh
        /// attack by whoever cast them.
        /// </summary>
        internal bool TakingTicks { get; set; }

        /// <summary>
        /// This pet is taking its share of a hit on its owner (<see cref="Character.DivertToPets"/>): nobody attacked the
        /// pet, so it does not turn on the attacker. A pet told to follow stays with an owner under an hours-long buff.
        /// </summary>
        internal bool TakingOwnersDamage { get; set; }

        protected override void OnDamaged(Character attacker, int hpRemoved, HitType hitType)
        {
            // A player's pet draws threat like its owner does, so a mob turns on the pet that hits it, and its owner
            // takes a share (NpcBrain.AddThreatFrom). Another NPC's hit counts the same way: the victim fights back and
            // calls its kind for help (Gameplay.json socialAggro.npcVsNpcDefaultRadius) as it would against a player.
            if (!TakingOwnersDamage && (attacker.IsPlayer || attacker is NpcCharacter) && !ReferenceEquals(attacker, this))
            {
                Brain?.AddThreatFrom(attacker, hpRemoved, fromDamage: true);
                if (!TakingTicks)
                    Brain?.NoteAttackBy(attacker);
            }

            // The percent is only computed when the program listens for health thresholds.
            if (Scripts is { } scripts && scripts.Subscribes(NpcScripts.NpcScriptTrigger.HealthBelow))
            {
                int max = Stats.GetOrZero(CharacterStat.MaxHealth);
                if (max > 0)
                    scripts.Raise(NpcScripts.NpcScriptTrigger.HealthBelow, (int)Math.Clamp(Stats.GetOrZero(CharacterStat.Health) * 100L / max, 0, 100));
            }
        }

        /// <summary>Health lost to each damage type (stats Percent&lt;Type&gt;Damage). Null until a hit with a type lands.</summary>
        internal DamageByType? DamageTaken { get; private set; }

        protected override void CountDamage(int damageType, int hpRemoved)
            => (DamageTaken ??= new DamageByType()).Add(Stats, damageType, hpRemoved);

        public override bool IsEvading => Brain?.IsEvading == true;

        /// <summary>
        /// Fight ended without a kill. Restores HP, clears fight state, and drops kill credit.
        /// </summary>
        public void OnReset()
        {
            // An NPC that resets sends its pets away.
            if (OwnedPets.Count > 0)
                Playfield?.GetService<Pets.PetService>()?.DismissAll(this, "owner reset");

            ClearKillRewards();
            DamageTaken?.Clear(Stats);
            int maxHealth = Stats.GetOrZero(CharacterStat.MaxHealth);
            if (maxHealth > 0)
                Stats.Set(CharacterStat.Health, maxHealth, StatDetail.Base, dirty: true);
            SetFightingTarget(Identity.None);
            // Path settle is announced by NpcBrain.StopPathing before OnReset.
            Motor.ClearPath();

            if (Scripts is { } scripts)
            {
                scripts.Raise(NpcScripts.NpcScriptTrigger.CombatEnd);
                scripts.Raise(NpcScripts.NpcScriptTrigger.Reset);
            }
        }

        /// <summary>
        /// Mints template equipment at this NPC's level and expands EquipMonsterWeapon hashes.
        /// Call after stats are applied and before <see cref="Rebase"/>.
        /// </summary>
        public void FillEquipment(IGameData gameData, IZoneLogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(gameData);

            MobTemplate? template = MobTemplate;
            if (template == null)
                return;

            _equipmentSawHashes.Clear();
            _combatWeaponSlots.Clear();
            int quality = Stats.GetOrOne(CharacterStat.Level);
            List<List<int>> pairs = template.Equipment;
            TickStallWatch.Stage("equip.bossmod", Identity.Instance);
            HashSet<int> leftOut = PickAlternatives(pairs, quality);
            for (int i = 0; i < pairs.Count; i++)
            {
                List<int> pair = pairs[i];
                if (pair == null || pair.Count < 1 || pair[0] <= 0)
                    continue;

                // Only the one boss modifier and the one hand weapon picked for this spawn are equipped.
                if (leftOut.Contains(i))
                    continue;

                int lowId = pair[0];
                int highId = pair.Count >= 2 && pair[1] > 0 ? pair[1] : lowId;
                TickStallWatch.Stage("equip.create", lowId);
                Item item = _items.CreateWithNewInstance(lowId, highId, quality, ItemSource.Other);
                TickStallWatch.Stage("equip.add", lowId);
                if (!TryAddEquipment(item, logger))
                    return;

                TickStallWatch.Stage("equip.weapon", lowId);
                TryExpandMonsterWeapon(gameData, item, quality, logger);
                ApplyComboName(gameData, item);
            }
        }

        /// <summary>A ComboNameGen item (the boss "Name Giver") renames the NPC from ComboNames.json by its Clan stat.</summary>
        void ApplyComboName(IGameData gameData, Item item)
        {
            if (!HasFunction(item, FunctionType.ComboNameGen))
                return;
            if (gameData.ComboNames.TryGenerate(Stats.GetOrZero(CharacterStat.Clan), Random.Shared, out string name))
                Name = name;
        }

        static bool HasFunction(Item item, FunctionType function)
        {
            foreach (KeyValuePair<EventType, List<ItemSpell>> pair in item.SpellList)
            {
                List<ItemSpell>? spells = pair.Value;
                if (spells == null)
                    continue;

                for (int i = 0; i < spells.Count; i++)
                {
                    if (spells[i].Is(function))
                        return true;
                }
            }

            return false;
        }

        /// <summary>Equipment items named "Boss Modifier Item (…)" are alternatives: each spawn keeps one at random.</summary>
        const string BossModifierPrefix = "Boss Modifier Item";

        /// <summary>
        /// The template equipment entries this spawn leaves out. Two sets of entries are alternatives, and each spawn
        /// keeps one of each at random: the boss modifiers, and the hand weapons (weapon-class items with a melee or
        /// ranged attack). Stock's cyborgs list about 100 rifles and each one carries one of them (captures 2026-11-26/27,
        /// bug #461, team request 146); a template with one hand weapon keeps it. Fists, kicks and other monster
        /// weapons (NPC-class), armour, nano crystals and hand props are never alternatives. Read from the item
        /// templates, so no instance is created for an entry left out.
        /// </summary>
        HashSet<int> PickAlternatives(List<List<int>> pairs, int quality)
        {
            var leftOut = new HashSet<int>();
            List<int>? modifiers = null;
            List<int>? handWeapons = null;
            for (int i = 0; i < pairs.Count; i++)
            {
                List<int> pair = pairs[i];
                if (pair == null || pair.Count < 1 || pair[0] <= 0)
                    continue;

                int lowId = pair[0];
                int highId = pair.Count >= 2 && pair[1] > 0 ? pair[1] : lowId;
                ItemTemplate template = _items.CreateTemplate(lowId, highId, quality);
                if (template.Name != null && template.Name.StartsWith(BossModifierPrefix, StringComparison.OrdinalIgnoreCase))
                    (modifiers ??= new List<int>()).Add(i);
                else if (IsHandWeapon(template))
                    (handWeapons ??= new List<int>()).Add(i);
            }

            KeepOne(modifiers, leftOut);
            KeepOne(handWeapons, leftOut);
            return leftOut;
        }

        static void KeepOne(List<int>? alternatives, HashSet<int> leftOut)
        {
            if (alternatives is not { Count: > 1 })
                return;

            int kept = alternatives[Random.Shared.Next(alternatives.Count)];
            foreach (int index in alternatives)
            {
                if (index != kept)
                    leftOut.Add(index);
            }
        }

        /// <summary>A weapon the NPC holds in its hand: a weapon-class item with a melee or ranged attack.</summary>
        internal static bool IsHandWeapon(ItemTemplate template)
            => template.Stats.TryGetValue(CharacterStat.ItemClass, out int itemClass)
                && (ItemClass)itemClass == ItemClass.Weapon
                && (template.GetWeaponFlags() & (WeaponFlags.Melee | WeaponFlags.Ranged)) != 0;

        void TryExpandMonsterWeapon(IGameData gameData, Item item, int quality, IZoneLogger? logger)
        {
            if ((ItemClass)item.GetStat(CharacterStat.ItemClass) != ItemClass.Npc)
                return;
            if (!TryFindEquipMonsterWeaponHash(item, out string weaponHash))
                return;
            if (!gameData.TryGetMonsterWeapon(weaponHash, out int[] ids))
            {
                logger?.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Monster weapon hash '{0}' not found for NPC id={1}",
                        weaponHash,
                        Identity.Instance));
                return;
            }

            int lowId = ids[0];
            int highId = ids.Length >= 2 && ids[1] > 0 ? ids[1] : lowId;
            if (lowId <= 0)
                return;

            TryAddEquipment(
                _items.CreateWithNewInstance(lowId, highId, quality, ItemSource.Other),
                logger,
                combatWeapon: true,
                sawHash: weaponHash);
        }

        /// <summary>
        /// Adds a server-assigned combat weapon for NPCs that have no monster weapon equipper
        /// (generated mission actors). Call <see cref="RebaseWeapons"/> afterwards.
        /// </summary>
        internal bool EquipCombatWeapon(Item weapon, IZoneLogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(weapon);
            return TryAddEquipment(weapon, logger, combatWeapon: true);
        }

        bool TryAddEquipment(Item item, IZoneLogger? logger, bool combatWeapon = false, string? sawHash = null)
        {
            int slot = Equipment.FindFreeSlot();
            if (slot < 0)
            {
                logger?.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "NPC equipment full id={0} capacity={1}",
                        Identity.Instance,
                        Equipment.Capacity));
                return false;
            }

            if (!Equipment.Add(slot, item))
                return false;

            if (combatWeapon)
                _combatWeaponSlots.Add(slot);
            if (!string.IsNullOrEmpty(sawHash))
                _equipmentSawHashes[slot] = sawHash;

            UploadNanoCrystal(item);
            return true;
        }

        /// <summary>
        /// Equipped nano crystals count as uploaded: every UploadNano function on the item whose criteria this NPC meets
        /// adds its nano to this NPC's list. The crystal stays in equipment. The alien crystals come as a set of level
        /// tiers (250094 below level 30 ... 250112 above 248), and only the wearer's own tiers are for it (bug #282);
        /// the lower ones are kept aside for <see cref="KeepOutgrownNanos"/>.
        /// </summary>
        void UploadNanoCrystal(Item item)
        {
            foreach (KeyValuePair<EventType, List<ItemSpell>> pair in item.SpellList)
            {
                List<ItemSpell>? spells = pair.Value;
                if (spells == null)
                    continue;

                for (int i = 0; i < spells.Count; i++)
                {
                    if (!spells[i].Is(FunctionType.UploadNano) || !spells[i].TryReadInt(0, out int nanoId))
                        continue;

                    if (spells[i].MeetsRequirements(Stats))
                        TryAddUploadedNano(nanoId);
                    else if (TryReadOutgrownLevel(spells[i], Stats.GetOrZero(CharacterStat.Level), out int below))
                        (_outgrownNanos ??= []).Add((nanoId, below));
                }
            }
        }

        /// <summary>Nanos of crystals for lower levels than this NPC's, with the level each stops below; null for none.</summary>
        List<(int NanoId, int BelowLevel)>? _outgrownNanos;

        /// <summary>The criteria hold a "level below N" this level has reached.</summary>
        static bool TryReadOutgrownLevel(ItemSpell spell, int level, out int below)
        {
            below = 0;
            for (int i = 0; i < spell.Requirements.Count; i++)
            {
                ItemRequirement requirement = spell.Requirements[i];
                if (requirement.StatNumber == (int)CharacterStat.Level && requirement.Operator == (int)Operator.LessThan
                    && requirement.Value <= level)
                    below = requirement.Value;
            }

            return below > 0;
        }

        /// <summary>
        /// An NPC whose skills or nano pool are too small for every nano of its own level tier keeps the highest tier it
        /// has outgrown and can cast, attack and friendly nanos apart: a level 60 officer still attacks with its level
        /// 20-60 nano, and one whose pool never holds the 10,000 nano of its own heal still heals. Called once, when its
        /// equipment is on and its maxima are final. Free for an NPC that has outgrown no crystal.
        /// </summary>
        internal void KeepOutgrownNanos()
        {
            List<(int NanoId, int BelowLevel)>? outgrown = _outgrownNanos;
            _outgrownNanos = null;
            if (outgrown == null)
                return;

            bool attacks = false;
            bool helps = false;
            for (int i = 0; i < UploadedNanoIds.Count; i++)
            {
                if (!Nanos.NanoRuntime.CanCastAtFullNano(this, UploadedNanoIds[i], out bool hostile))
                    continue;
                attacks |= hostile;
                helps |= !hostile;
            }

            outgrown.Sort(static (a, b) => b.BelowLevel.CompareTo(a.BelowLevel));
            int attackTier = 0;
            int helpTier = 0;
            for (int i = 0; i < outgrown.Count; i++)
            {
                (int nanoId, int below) = outgrown[i];
                if (!Nanos.NanoRuntime.CanCastAtFullNano(this, nanoId, out bool hostile) || (hostile ? attacks : helps))
                    continue;

                ref int tier = ref hostile ? ref attackTier : ref helpTier;
                if (tier == 0)
                    tier = below;
                if (tier == below)
                    TryAddUploadedNano(nanoId);
            }
        }

        internal static bool TryFindEquipMonsterWeaponHash(Item item, out string hash)
        {
            hash = string.Empty;
            foreach (KeyValuePair<EventType, List<ItemSpell>> pair in item.SpellList)
            {
                List<ItemSpell>? spells = pair.Value;
                if (spells == null)
                    continue;

                for (int i = 0; i < spells.Count; i++)
                {
                    ItemSpell spell = spells[i];
                    if (!spell.Is(FunctionType.EquipMonsterWeapon))
                        continue;
                    if (TryReadAoHash(spell, out hash))
                        return true;
                }
            }

            return false;
        }

        static bool TryReadAoHash(ItemSpell spell, out string hash)
        {
            hash = string.Empty;
            for (int i = 0; i < spell.ArgumentCount; i++)
            {
                if (spell.TryReadString(i, out string text) && text.Length > 0)
                {
                    hash = text;
                    return true;
                }

                if (!spell.TryReadInt(i, out int packed))
                    continue;
                if (!TryDecodeAoHash(packed, out hash))
                    continue;
                return true;
            }

            return false;
        }

        static bool TryDecodeAoHash(int packed, out string hash)
        {
            char a = (char)((packed >> 24) & 0xFF);
            char b = (char)((packed >> 16) & 0xFF);
            char c = (char)((packed >> 8) & 0xFF);
            char d = (char)(packed & 0xFF);
            if (!IsHashChar(a) || !IsHashChar(b) || !IsHashChar(c) || !IsHashChar(d))
            {
                hash = string.Empty;
                return false;
            }

            hash = string.Concat(a, b, c, d);
            return true;
        }

        static bool IsHashChar(char value)
            => (value >= 'A' && value <= 'Z')
                || (value >= 'a' && value <= 'z')
                || (value >= '0' && value <= '9');

        public override void Rebase()
        {
            RebaseStats();
            RebaseWeapons();
        }

        /// <summary>
        /// The stats a worn item may add to an NPC: the reflect, max-reflected and damage-shield stat of every damage
        /// type (90-97), as <see cref="Helpers.DamageCalculator.TryGetReflectStats"/> and
        /// <see cref="Helpers.DamageCalculator.TryGetShieldStat"/> read them.
        /// </summary>
        internal static bool IsDamageReturnStat(CharacterStat stat) => DamageReturnStats.Contains(stat);

        static readonly FrozenSet<CharacterStat> DamageReturnStats = CollectDamageReturnStats();

        static FrozenSet<CharacterStat> CollectDamageReturnStats()
        {
            var stats = new HashSet<CharacterStat>();
            for (int damageType = 90; damageType <= 97; damageType++)
            {
                if (Helpers.DamageCalculator.TryGetReflectStats(damageType, out CharacterStat reflect, out CharacterStat maxReflected))
                {
                    stats.Add(reflect);
                    stats.Add(maxReflected);
                }

                if (Helpers.DamageCalculator.TryGetShieldStat(damageType, out CharacterStat shield))
                    stats.Add(shield);
            }

            return stats.ToFrozenSet();
        }

        /// <summary>
        /// NPC stats come from the mob template, buffs, and "lootgiver" items; ordinary equipment never modifies them
        /// (the template's stats already carry its armour and skills), except for the damage-return stats
        /// (<see cref="IsDamageReturnStat"/>): a template never carries those, because they are not visible on a
        /// character and so were never exported, so an equipped item's OnWear reflect, max-reflected and damage-shield
        /// rows are the only source. The Monster Invulnerability Items 159828 (99% reflect, 1000 shield) and 262846
        /// (200% reflect) on town and quest NPCs work through this; so does any other item carrying those stats.
        /// <see cref="Helpers.DamageReturn"/> clamps reflect to 100%, so 262846's 200 means no damage taken, and with
        /// the Max Reflected stats left at 0 no damage goes back to the attacker unless the item sets them too (the
        /// shield rows are not capped by them). ToWear is not evaluated for NPC equipment, here or when it is
        /// equipped: 262846's "NpcFamily &gt; 0" keeps the item off players and is what every NPC is.
        /// </summary>
        public override void RebaseStats()
        {
            Stats.ClearBonuses(dirty: true);
            foreach (KeyValuePair<int, Item> slot in Equipment.EnumerateSlots())
            {
                if (slot.Value.Definition?.Name?.Contains("lootgiver", StringComparison.OrdinalIgnoreCase) == true)
                    WearBonusApplier.ApplyItem(slot.Value, includeWield: false, Stats);
                else
                    WearBonusApplier.ApplyItem(slot.Value, includeWield: false, Stats, statFilter: IsDamageReturnStat);
            }

            ApplyBuffBonuses();
            // TimedEffect (53014) bonuses on an NPC: a trimmer used on a robot pet (Divert Energy to Offense 88378).
            ApplyTimedEffectBonuses();
            // A charmed NPC keeps pace with its owner through a bonus; the charm ending drops it with the next rebase.
            AppliedCharmRunSpeedBonus = Pets.PetService.CharmRunSpeedBonus(this);
            if (AppliedCharmRunSpeedBonus != 0)
                Stats.AddBonus(CharacterStat.RunSpeed, AppliedCharmRunSpeedBonus);
            RebaseWearAppearance();
            SyncPetRunSpeeds();

            // A buff that moves the maxima keeps the share of health and nano left, as on a player: an idle NPC another
            // NPC buffs stays full instead of waiting out its slow natural regen.
            RebaseNpcVital(CharacterStat.Health, CharacterStat.MaxHealth, CharacterStat.PercentRemainingHealth);
            RebaseNpcVital(CharacterStat.CurrentNano, CharacterStat.MaxNanoEnergy, CharacterStat.PercentRemainingNano);
        }

        /// <summary>
        /// The template sets the max's base; only the bonus moves it. An NPC without that max (or without the current
        /// vital) is left alone, so a stat-less NPC does not gain a 0 max or 0 health.
        /// </summary>
        void RebaseNpcVital(CharacterStat currentStat, CharacterStat maxStat, CharacterStat percentStat)
        {
            int baseMax = Stats.GetOrZero(maxStat, StatDetail.Base);
            if (baseMax <= 0 || StatCollection.IsUnset(Stats.Get(currentStat)))
                return;

            RebaseVital(currentStat, maxStat, percentStat, baseMax);
        }

        /// <summary>The run speed bonus the last rebase gave this NPC to keep up with its charmer (0 when not charmed).</summary>
        internal int AppliedCharmRunSpeedBonus { get; private set; }

        /// <summary>
        /// NPCs keep one inventory rather than player wear pages, so everything they carry feeds
        /// their look.
        /// </summary>
        protected override IEnumerable<Container> AppearanceWearPages => [Equipment];

        /// <summary>Armor page wear slots start after the 16 weapon page slots (ArmorSlots.Head 2 is wear slot 18).</summary>
        const int ArmorWearSlotBase = 16;

        /// <summary>
        /// NPC equipment slots are free-slot order, so an armor piece places its meshes by its own DefaultPos armor
        /// slot (ICC Peacekeeper Helmet 286563: 2, head; Shoulderpad 286450: 4, right shoulder).
        /// </summary>
        protected override int AppearanceWearSlot(int slot, Item item)
        {
            if ((ItemClass)item.GetStat(CharacterStat.ItemClass) != ItemClass.Armor)
                return slot;

            int armorSlot = StatCollection.Normalize(item.GetStat(CharacterStat.DefaultPos));
            return armorSlot is > 0 and < ArmorWearSlotBase ? ArmorWearSlotBase + armorSlot : slot;
        }

        /// <summary>
        /// First melee/ranged equipment item; later ones are ignored. Drawn in the right hand and shown as
        /// the swinging weapon; the monster weapon still rolls the damage.
        /// </summary>
        public Item? VisualRightHand { get; private set; }

        /// <summary>
        /// Rounds left in the visible ranged hand weapon's clip; -1 until the first shot fills it from the weapon's
        /// MaxEnergy. Kept across weapon rebases so a re-arm does not reload it.
        /// </summary>
        int _handClipRounds = -1;

        /// <summary>
        /// The swing bound to a ranged hand weapon spends a round: AttackInfo carries the rounds left after the shot
        /// (24 from a 25-round Ofab Shark Mk 5). An empty clip keeps firing at 0 and never reloads. Retail ICC Shuttle
        /// Guards, capture 2026-10-22T19:35Z pf 4582: 22, 21, ... 12 and 4, 3, 2, 1, 0, 0, 0.
        /// </summary>
        protected override int? ConsumeRound(CharacterWeapon weapon)
        {
            if (weapon.VisualHand is not Item hand || Helpers.AttackInfoRules.UsesMeleeAmmo(hand))
                return null;

            if (_handClipRounds < 0)
                _handClipRounds = Math.Max(0, StatCollection.Normalize(hand.GetStat(CharacterStat.MaxEnergy)));
            if (_handClipRounds > 0)
                _handClipRounds--;
            return _handClipRounds;
        }

        /// <summary>
        /// Visual weapons fill the hands; monster weapons (equipper-expanded or assigned through
        /// <see cref="EquipCombatWeapon"/>) are the only attack cycles. No monster weapon means
        /// no auto-attack.
        /// </summary>
        public override void RebaseWeapons()
        {
            ClearWeapons();
            AssignVisualHands();
            ArmMonsterWeapons();
            ResetAllWeaponAttacks();
        }

        void AssignVisualHands()
        {
            VisualRightHand = null;
            ClearHandMesh(RightHandMeshPosition);
            ClearHandMesh(LeftHandMeshPosition);

            Item? prop = null;
            foreach (KeyValuePair<int, Item> slot in Equipment.EnumerateSlots())
            {
                if (_combatWeaponSlots.Contains(slot.Key))
                    continue;
                if (!IsVisualWeapon(slot.Value))
                {
                    prop ??= IsHandProp(slot.Value) ? slot.Value : null;
                    continue;
                }

                VisualRightHand = slot.Value;
                int meshId = StatCollection.Normalize(slot.Value.GetStat(CharacterStat.WeaponMesh));
                if (meshId > 0)
                    SetHandMesh(RightHandMeshPosition, meshId, overrideTextureId: 0);
                return;
            }

            // No real weapon to show: a hand-held prop with a weapon mesh but no attack (Carlo Pinnetti's The Briefcase,
            // no InitiativeType or AttackRange) is drawn in the hand. It is only a mesh: the monster weapons keep
            // their own swing and range.
            if (prop != null)
                SetHandMesh(RightHandMeshPosition, StatCollection.Normalize(prop.GetStat(CharacterStat.WeaponMesh)), overrideTextureId: 0);
        }

        /// <summary>A weapon-class item that only draws a mesh in the hand.</summary>
        static bool IsHandProp(Item item)
            => (ItemClass)item.GetStat(CharacterStat.ItemClass) == ItemClass.Weapon
                && StatCollection.Normalize(item.GetStat(CharacterStat.WeaponMesh)) > 0;

        /// <summary>
        /// Arms each monster weapon on its own wire slot (0, 1, 2, ...). With a visible hand weapon only the first one
        /// is bound to it: that swing shows as the hand weapon (slot 6, no tag, the hand weapon's range). Every other
        /// monster weapon keeps its own slot, SAW tag and range. Retail ICC Shuttle Guard (capture 2026-10-22T19:18Z,
        /// pf 4582: Ofab Shark Mk 5 in hand plus BKDD, PQEA, KLGZ, VQHW, HVJP) sends hand hits as slot 6 / ammo 0 /
        /// instance 0 and the martial arts hits as slots 1..4 with their tags, and lists only those four in its SAW.
        /// </summary>
        void ArmMonsterWeapons()
        {
            int armed = 0;
            foreach (KeyValuePair<int, Item> slot in Equipment.EnumerateSlots())
            {
                if (armed >= MaxNpcCombatWeapons)
                    return;
                if (!_combatWeaponSlots.Contains(slot.Key))
                    continue;

                _equipmentSawHashes.TryGetValue(slot.Key, out string? sawHash);
                WeaponSlot logical = (WeaponSlot)((int)WeaponSlot.Npc0 + armed);
                ArmFromItem(logical, slot.Value, wireSlot: armed, sawHash: sawHash);
                CharacterWeapon weapon = Weapons[logical];
                bool boundToHand = armed == 0 && VisualRightHand != null;
                weapon.VisualHand = boundToHand ? VisualRightHand : null;
                weapon.RangeSource = boundToHand ? VisualRightHand : slot.Value;
                weapon.RefreshEffectiveSpeeds();
                armed++;
            }
        }

        static bool IsVisualWeapon(Item item)
            => (item.GetWeaponFlags() & (WeaponFlags.Melee | WeaponFlags.Ranged)) != 0;

        const int RightHandMeshPosition = 1;
        const int LeftHandMeshPosition = 2;
        /// <summary>Monster weapons armed per NPC; <see cref="WeaponSlot.Npc0"/>..<see cref="WeaponSlot.Npc15"/>.</summary>
        const int MaxNpcCombatWeapons = 16;
    }
}
