namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Linq;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text;

    using AORebirth.Core.Textures;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using ActiveNano = LostEden.Protocol.GameData.SimpleCharInfo.ActiveNano;
    using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
    using TextureOverride = LostEden.Protocol.GameData.SimpleCharInfo.TextureOverride;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Teams;

    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using ModuleHooks = ZoneEngine_New.Core.Modules.ModuleHooks;
    using ModuleClock = ZoneEngine_New.Core.Modules.ModuleClock;
    using ModuleCooldowns = ZoneEngine_New.Core.Modules.ModuleCooldowns;
    using CooldownKind = AORebirth.Modules.Events.CooldownKind;
    using CooldownEndReason = AORebirth.Modules.Events.CooldownEndReason;
    using PlayerActionKind = AORebirth.Modules.Events.PlayerActionKind;
    using PlayerActionOutcome = AORebirth.Modules.Events.PlayerActionOutcome;
    using ActionRefusal = AORebirth.Modules.Events.ActionRefusal;
    using HealthResult = AORebirth.Modules.Events.HealthResult;
    using HealthSource = AORebirth.Modules.Events.HealthSource;

    /// <summary>
    /// Why delayed character actions are being interrupted.
    /// Jump and locomotion cancel most (equip, nano cast). LeavePlayfield cancels every timed action.
    /// </summary>
    public enum TimedActionInterrupt
    {
        Jump,
        LeavePlayfield,
        Movement,
    }

    /// <summary>What can break a crowd-control buff, each with its own chance stat on the nano.</summary>
    public enum BuffBreakCause
    {
        /// <summary>A weapon strike that connected (not a miss).</summary>
        Attack,

        /// <summary>A hostile nano hit that did damage.</summary>
        SpellAttack,

        /// <summary>A hostile nano buff (debuff) landing.</summary>
        Debuff,
    }

    public enum XpSource
    {
        Kill,
        Quest,

        /// <summary>Daily reward items (Daily Mission XP Reward): a share of the level bar, not capped by xp.caps.</summary>
        Daily,

        /// <summary>
        /// A door pick, a tradeskill or an item's flat XP hit (a garden save): capped like a quest, but gives nothing back
        /// from the death pool, so repeating it does not empty the pool.
        /// </summary>
        Other,

        /// <summary>
        /// The flat XP of a reward item a quest uses on the player. Below 200 the same as <see cref="Other"/>. From 200 it
        /// pays its whole worth in Shadow Knowledge, not capped: Penumbra Mission Reward 295122, "22018170 XP if you are
        /// above level 200, this xp will be converted to SK" (bug #928).
        /// </summary>
        QuestItem,
    }

    /// <summary>
    /// Character layer between Dynel and <see cref="Player"/> / <see cref="NpcCharacter"/> (shared fields).
    /// </summary>
    public abstract class Character : Dynel
    {
        internal const int MaxXpLevel = 220;

        /// <summary>The first shadowlevel: from here XP stops and kills pay Shadow Knowledge (SK, stat 573) instead.</summary>
        internal const int ShadowLevelStart = 200;

        /// <summary>
        /// PlayerOptions (576) bit the client's level bar reads at a shadowlevel (GUI.dll 0x1006716e, 0x1008038f): set, the
        /// bar is (SK - LastXP) / (NextXP - LastXP), the totals this server keeps (live: 14,935,041 / 18,002,049 at 220).
        /// Clear, the client takes LastXP as 0 and draws SK / NextXP, so a new shadowlevel starts with the bar already
        /// filled to where the last one ended (176,000 of 291,200 on reaching 202).
        /// </summary>
        internal const int CumulativeShadowKnowledgeOption = 0x1;

        /// <summary>NPCFamily of alien NPCs; only these grant alien XP.</summary>
        const int AlienNpcFamily = 220;

        /// <summary>Damage shares are split out of this so each killer's fraction survives integer math.</summary>
        const int AlienShareBasis = 10000;

        /// <summary>Gameplay.json xp.caps: per-grant XP caps in percent of the level bar.</summary>
        internal GameplayXpCaps XpCaps => Playfield?.GetService<GameplaySettings>()?.Xp.Caps ?? GameplayXpCaps.Default;

        protected Character(Identity identity)
            : base(identity)
        {
            Motor = new CharacterMotor(this);
            Motor.Jumped += OnJumped;
            Stats.StatChanged += OnStatChanged;
            // Requirement folds use Stats.Get. Unset is not 0, so a missing opponent count
            // reads as "in combat".
            Stats.Set(CharacterStat.NumberOfFightingOpponents, 0, StatDetail.Base);
            // Everyone's crit chance before gear and buffs. Runtime-only, so it is never stored; a monster template
            // that sets Critical Increase replaces it.
            Stats.Set(CharacterStat.CriticalIncrease, BaseCriticalIncrease, StatDetail.Base);
        }

        /// <summary>Critical Increase (crit chance, percent) every character starts with before gear and buffs.</summary>
        public const int BaseCriticalIncrease = 3;

        /// <summary>
        /// The body radius the client's range checks subtract: CharRadius * Scale / 100, Scale at least 1
        /// (Gamecode.dll 0x10044e56, recomputed on every appearance build and Scale change). NPCs get CharRadius from
        /// their MonsterData record. A character without one (players, an NPC whose MonsterData has no record) keeps
        /// the client's initial radius of 1.0, unscaled (the radius object starts at 1.0f, Gamecode.dll 0x10044912;
        /// live: the in-range indicator at Scale 90 matches 1.0, not 0.9).
        /// </summary>
        public override double GetCollisionRadius()
        {
            if (!Stats.TryGetValue(CharacterStat.CharRadius, out int charRadius) || StatCollection.IsUnset(charRadius))
                return DefaultCollisionRadius;

            int scale = Math.Max(1, Stats.GetOrZero(CharacterStat.Scale));
            return charRadius * (double)scale / 100.0;
        }

        /// <summary>LockSkill cooldowns by stat id. Only players persist them.</summary>
        public SkillLocks SkillLocks { get; } = new();

        /// <summary>
        /// Nano line cooldowns by nano strain (stat 75), from a cast nano's local cooldown (stat 254). Every nano of a
        /// locked strain is refused until the lock runs out. Only players persist them (characternanolinelocks).
        /// </summary>
        public SkillLocks NanoLineLocks { get; } = new();

        /// <summary>
        /// Locks <paramref name="nanoStrain"/> for <paramref name="durationSeconds"/>; zero or less clears it. A nano line
        /// cooldown is the nano's own: SkillLockModifier never scales it (only <see cref="LockSkill"/> does).
        /// </summary>
        public void LockNanoLine(int nanoStrain, int durationSeconds, DateTime nowUtc)
        {
            NanoLineLocks.Lock(nanoStrain, durationSeconds, nowUtc);
            if (this is Player player)
                Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
        }

        /// <summary>Locks <paramref name="statId"/>; returns the applied duration after SkillLockModifier.</summary>
        public int LockSkill(int statId, int durationSeconds, DateTime nowUtc)
        {
            int seconds = ScaleSkillLock(statId, durationSeconds);
            // Module API 1.6: a running lock cleared early ends here; one that runs out ends with its SpecialAvailable.
            DateTime clearedDueUtc = default;
            TimeSpan clearedLength = default;
            bool cleared = seconds <= 0 && this is Player
                && SkillLocks.TryGet(statId, out clearedDueUtc, out clearedLength) && clearedDueUtc > nowUtc;
            SkillLocks.Lock(statId, seconds, nowUtc);
            if (this is Player player)
            {
                Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
                // The client is told the scripted length and applies SkillLockModifier itself (ShowSkillLock).
                if (seconds > 0)
                    ModuleHooks.CooldownStarted(player, CooldownKind.SkillLock, statId, TimeSpan.FromSeconds(seconds),
                        ModuleCooldowns.SourceKind, ModuleCooldowns.SourceId, TimeSpan.FromSeconds(durationSeconds));
                else if (cleared)
                    ModuleHooks.CooldownEnded(player, CooldownKind.SkillLock, statId, clearedLength,
                        ModuleClock.At(clearedDueUtc), CooldownEndReason.Cleared, clientNotified: false);
            }
            return seconds;
        }

        /// <summary>
        /// SkillLockModifier is a percent of the lock duration. The client floors it at -50.
        /// Special-attack locks and the mission lift's Level lock stay at the scripted duration.
        /// </summary>
        int ScaleSkillLock(int statId, int durationSeconds)
        {
            if (durationSeconds <= 0 || IgnoresSkillLockModifier(statId))
                return durationSeconds;

            int modifier = Stats.GetOrZero(CharacterStat.SkillLockModifier);
            if (modifier < -50)
                modifier = -50;

            return (int)((durationSeconds * (100L + modifier) + 50) / 100);
        }

        static bool IgnoresSkillLockModifier(int statId)
        {
            switch ((CharacterStat)statId)
            {
                case CharacterStat.Brawl:
                case CharacterStat.Dimach:
                case CharacterStat.SneakAttack:
                case CharacterStat.Backstab:
                case CharacterStat.FastAttack:
                case CharacterStat.Burst:
                case CharacterStat.FlingShot:
                case CharacterStat.AimedShot:
                case CharacterStat.FullAuto:
                case CharacterStat.ShadowBreedTemplate:
                case CharacterStat.VisualFlags:
                case CharacterStat.Level:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Client text 1000/222040796.</summary>
        /// <summary>Special attacks waiting to tell the client their skill lock ran out, by stat id.</summary>
        readonly Dictionary<int, DateTime> _specialsAvailableAt = new();

        /// <summary>Sends SpecialAvailable for <paramref name="statId"/> once <paramref name="atUtc"/> passes.</summary>
        public void ScheduleSpecialAvailable(int statId, DateTime atUtc) => _specialsAvailableAt[statId] = atUtc;

        /// <summary>
        /// Special attacks requested and not yet fired, in request order, at most one per special. They have their own
        /// queue, apart from the weapon bars: each fires on a tick when it can (in reach, and for a gun special not
        /// moving), and is dropped when its fight ends or moves to another target.
        /// </summary>
        // Request: the receive time of the message that asked for it, for the module action event it resolves with.
        // Header: the request's N3 header byte, for the echo sent when it fires.
        readonly List<(CharacterStat Special, Identity Target, long Request, byte Header)> _queuedSpecials = new();

        /// <summary>Queues <paramref name="special"/> against <paramref name="target"/>, replacing an earlier request for it.</summary>
        public void QueueSpecial(CharacterStat special, Identity target, long requestTimestamp = 0, byte requestHeader = 0x01)
        {
            int replaced = _queuedSpecials.FindIndex(entry => entry.Special == special);
            if (replaced >= 0)
            {
                (CharacterStat _, Identity oldTarget, long oldRequest, byte _) = _queuedSpecials[replaced];
                _queuedSpecials.RemoveAt(replaced);
                if (this is Player player)
                    ModuleHooks.ActionResolved(player, PlayerActionKind.SpecialAttack, (int)special, PlayerActionOutcome.Cancelled,
                        target: oldTarget, detail: "replaced", requestTimestamp: oldRequest);
            }

            _queuedSpecials.Add((special, target, requestTimestamp, requestHeader));
        }

        public bool HasQueuedSpecial(CharacterStat special) => _queuedSpecials.Exists(entry => entry.Special == special);

        /// <summary>Drops every queued special, resolving each as Cancelled for the module action event.</summary>
        void DropQueuedSpecials(string detail)
        {
            if (_queuedSpecials.Count == 0)
                return;
            if (this is Player dropping)
                foreach ((CharacterStat special, Identity target, long request, byte _) in _queuedSpecials)
                    ModuleHooks.ActionResolved(dropping, PlayerActionKind.SpecialAttack, (int)special,
                        PlayerActionOutcome.Cancelled, target: target, detail: detail, requestTimestamp: request);
            _queuedSpecials.Clear();
        }

        /// <summary>Fires every queued special that can go now and drops those that never will.</summary>
        public void TickQueuedSpecials()
        {
            if (_queuedSpecials.Count == 0)
                return;
            if (IsDead || Playfield == null)
            {
                DropQueuedSpecials("attacker dead or gone");
                return;
            }

            foreach ((CharacterStat special, Identity target, long request, byte header) in _queuedSpecials.ToArray())
            {
                if (!_queuedSpecials.Contains((special, target, request, header)))
                    continue;

                Character? victim = Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel)
                    ? dynel as Character
                    : null;
                // TryFire raises the module Resolved for what it decides; a gone target is decided here.
                SpecialAttacks.FireResult result = victim == null || victim.IsDead
                    ? SpecialAttacks.FireResult.Dropped
                    : SpecialAttacks.TryFire(this, victim, special, request, header);
                if ((victim == null || victim.IsDead) && this is Player player)
                {
                    ModuleHooks.ActionResolved(player, PlayerActionKind.SpecialAttack, (int)special, PlayerActionOutcome.Failed,
                        ActionRefusal.Target, target: target, detail: "target gone", requestTimestamp: request);
                    // The client holds the special as its pending action until it hears the action end, and answers
                    // every attack start meanwhile with "Please wait until previous action has finished." (bug #691:
                    // the first of several mobs dies with a special queued). A dropped special closes out the way a
                    // refused attack start does (AttackMessageHandler): StartingAttackFailed 2, which the client takes
                    // without a chat line of its own.
                    player.Session?.Send(new CharacterActionMessage
                    {
                        Identity = Identity,
                        Action = CharacterActionType.StartingAttackFailed,
                        Target = Identity.None,
                        Parameter1 = 0,
                        Parameter2 = 2
                    });
                }
                if (result != SpecialAttacks.FireResult.Waiting)
                    _queuedSpecials.Remove((special, target, request, header));
                if (Playfield == null)
                    return;
            }
        }

        /// <summary>
        /// TimedEffect (53014) stat bonuses, e.g. a tutoring device's +50 Computer Literacy for two minutes. Memory
        /// only: they go with the character through zone changes and are gone after a logout.
        /// </summary>
        readonly List<TimedStatEffect> _timedEffects = new();

        sealed record TimedStatEffect(int SourceId, CharacterStat Stat, int Amount, DateTime ExpiresUtc);

        /// <summary>
        /// Adds <paramref name="amount"/> to <paramref name="stat"/> until <paramref name="expiresUtc"/>. The same
        /// source on the same stat replaces its earlier effect instead of stacking.
        /// </summary>
        public void AddTimedEffect(int sourceId, CharacterStat stat, int amount, DateTime expiresUtc)
        {
            _timedEffects.RemoveAll(effect => effect.SourceId == sourceId && effect.Stat == stat);
            _timedEffects.Add(new TimedStatEffect(sourceId, stat, amount, expiresUtc));
            MarkRebaseDirty();
        }

        /// <summary>Rebase bonus layer: every running TimedEffect.</summary>
        protected void ApplyTimedEffectBonuses()
            => ApplyTimedEffectBonuses(Stats);

        protected void ApplyTimedEffectBonuses(StatCollection stats)
        {
            foreach (TimedStatEffect effect in _timedEffects)
                stats.AddBonus(effect.Stat, effect.Amount, dirty: true);
        }

        void TickTimedEffects(DateTime nowUtc)
        {
            if (_timedEffects.Count > 0 && _timedEffects.RemoveAll(effect => effect.ExpiresUtc <= nowUtc) > 0)
                MarkRebaseDirty();
        }

        void TickSpecialsAvailable(DateTime nowUtc)
        {
            TickModuleLockEnds(nowUtc);
            if (_specialsAvailableAt.Count == 0)
                return;

            List<int>? ready = null;
            foreach (KeyValuePair<int, DateTime> pair in _specialsAvailableAt)
            {
                if (pair.Value <= nowUtc)
                    (ready ??= []).Add(pair.Key);
            }

            if (ready == null)
                return;

            foreach (int statId in ready)
            {
                _specialsAvailableAt.Remove(statId, out DateTime dueUtc);
                if (this is Player player)
                {
                    SpecialAttacks.SendAvailable(player, statId);
                    // A lock cleared early already raised its module Ended (LockSkill); TryGet is false then.
                    if (SkillLocks.TryGet(statId, out _, out TimeSpan length))
                        ModuleHooks.CooldownEnded(player, CooldownKind.SkillLock, statId, length, ModuleClock.At(dueUtc),
                            CooldownEndReason.Expired, clientNotified: player.Session != null);
                }
            }
        }

        /// <summary>
        /// Locks the client gets no "available" message for (the nano recharge, nano line locks), set on a player, by
        /// due time: module API 1.6 CooldownEnded is raised from the tick that finds them run out. Null until one is set.
        /// </summary>
        List<(CooldownKind Kind, int Id, DateTime DueUtc, TimeSpan Length)>? _moduleLockEnds;

        /// <summary>Remembers a silent lock just set on a player so its module CooldownEnded fires when it runs out.</summary>
        public void TrackModuleLockEnd(CooldownKind kind, int id, DateTime dueUtc, TimeSpan length)
        {
            if (this is not Player)
                return;
            _moduleLockEnds ??= [];
            _moduleLockEnds.RemoveAll(entry => entry.Kind == kind && entry.Id == id);
            _moduleLockEnds.Add((kind, id, dueUtc, length));
        }

        /// <summary>A tracked silent lock cleared early: its module CooldownEnded is Cleared, now.</summary>
        void ClearModuleLockEnd(CooldownKind kind, int id)
        {
            if (_moduleLockEnds == null)
                return;
            for (int i = _moduleLockEnds.Count - 1; i >= 0; i--)
            {
                (CooldownKind entryKind, int entryId, DateTime dueUtc, TimeSpan length) = _moduleLockEnds[i];
                if (entryKind != kind || entryId != id)
                    continue;
                _moduleLockEnds.RemoveAt(i);
                ModuleHooks.CooldownEnded(this, kind, id, length, ModuleClock.At(dueUtc), CooldownEndReason.Cleared, clientNotified: false);
            }
        }

        void TickModuleLockEnds(DateTime nowUtc)
        {
            if (_moduleLockEnds is not { Count: > 0 })
                return;
            for (int i = _moduleLockEnds.Count - 1; i >= 0; i--)
            {
                (CooldownKind kind, int id, DateTime dueUtc, TimeSpan length) = _moduleLockEnds[i];
                if (dueUtc > nowUtc)
                    continue;
                _moduleLockEnds.RemoveAt(i);
                ModuleHooks.CooldownEnded(this, kind, id, length, ModuleClock.At(dueUtc), CooldownEndReason.Expired, clientNotified: false);
            }
        }

        /// <summary>
        /// Counts skill-lock refusals told to this character, so a caller can tell its action was already answered
        /// with the lock line and needs no generic failure text on top.
        /// </summary>
        public int SkillLockNotices { get; private set; }

        public void SendSkillLocked(int statId, TimeSpan remaining)
        {
            SkillLockNotices++;
            if (this is not Player player || player.Session == null)
                return;

            int totalSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
            player.Session.Send(
                new ChatTextMessage
                {
                    Identity = Identity,
                    Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "Unable to perform action, {0} skill is locked, able in {1:00}:{2:00}:{3:00}",
                        (CharacterStat)statId,
                        totalSeconds / 3600,
                        totalSeconds / 60 % 60,
                        totalSeconds % 60)
                });
        }

        /// <summary>
        /// Subscribe for delayed actions. Honor <see cref="TimedActionInterrupt.LeavePlayfield"/>
        /// always; honor <see cref="TimedActionInterrupt.Jump"/> unless the action survives jump.
        /// </summary>
        public event Action<Character, TimedActionInterrupt>? TimedActionsInterrupted;

        public void InterruptTimedActions(TimedActionInterrupt reason)
        {
            if (reason != TimedActionInterrupt.Movement)
                Playfield?.GetRequiredService<InventoryMoveService>().CancelPending(Identity.Instance);
            if (reason == TimedActionInterrupt.LeavePlayfield)
            {
                Playfield?.GetService<ItemUseService>()?.CancelPending(Identity.Instance);
                DropQueuedSpecials("left playfield");
            }
            NanoRuntime.InterruptCast(this);
            TimedActionsInterrupted?.Invoke(this, reason);
        }

        void OnJumped()
            => InterruptTimedActions(TimedActionInterrupt.Jump);

        public CharacterMotor Motor { get; }

        public string? Name { get; set; }

        public Dictionary<WeaponSlot, CharacterWeapon> Weapons { get; } = new();

        readonly Dictionary<WeaponSlot, Action> _weaponAttackHandlers = new();
        readonly KillRewardResolver _killRewards = new();

        /// <summary>Teammates farther than this from the victim get no kill XP share. Server choice, not capture-backed.</summary>
        const double TeamShareRange = 100.0;

        /// <summary>MonsterScale sent for a character with no Scale stat: full size.</summary>
        const int DefaultMonsterScale = 100;

        /// <summary>Current auto-attack target; <see cref="Identity.None"/> when not fighting.</summary>
        public Identity FightingTarget { get; private set; } = Identity.None;

        /// <summary>Resolved character for <see cref="FightingTarget"/>, when they were on this playfield.</summary>
        Character? _opponent;

        /// <summary>Characters that currently have this character as <see cref="FightingTarget"/>.</summary>
        readonly HashSet<Character> _attackers = new();

        /// <summary>The pets this character has summoned.</summary>
        public Pets.OwnedPets OwnedPets { get; } = new();

        /// <summary>Characters currently fighting this one.</summary>
        internal IReadOnlyCollection<Character> Attackers => _attackers;

        bool _publishingOpponentCount;

        /// <summary>Raised once when the corpse swap completes (after <see cref="CorpseSwapDelayMilliseconds"/>).</summary>
        public event Action<Character>? Died;

        public const int CorpseSwapDelayMilliseconds = 2500;
        protected virtual int CorpseSpawnDelayMilliseconds => CorpseSwapDelayMilliseconds;

        const int DefaultNpcDeathAnimationKey = 0x1F7;
        const int DefaultPlayerDeathAnimationKey = 500;
        protected virtual int DeathAnimationKey => IsPlayer ? DefaultPlayerDeathAnimationKey : DefaultNpcDeathAnimationKey;
        protected virtual bool UsesPassiveRegen => true;

        bool _deathNotified;
        bool _corpseSwapPending;
        double _corpseSwapRemainingSeconds;
        double _healRegenElapsed;
        double _nanoRegenElapsed;

        public bool IsDead => _deathNotified;

        /// <summary>
        /// Its move to another playfield was accepted and it only waits to leave: nothing damages it any more. It ends with
        /// the move, whether the character left or the move failed.
        /// </summary>
        public virtual bool IsLeavingPlayfield => false;

        volatile bool _isPhasing;

        /// <summary>
        /// Between two phases of its playfield (<see cref="ZoneEngine_New.Core.Playfield.Phases.PhaseMove"/>): off the one,
        /// its arrival queued on the other. No tick owns it, so nothing may be done to it; work for it is queued behind the
        /// arrival. A pet has it with its owner.
        /// </summary>
        internal bool IsPhasing { get => _isPhasing; set => _isPhasing = value; }

        /// <summary>
        /// Dead, and its NCU entries' end effects are running (<see cref="OnDeath"/>): for those effects it still acts as an
        /// attacker. False at every other time.
        /// </summary>
        public bool RunningDeathEffects { get; private set; }

        /// <summary>
        /// Dead with none of a death's effects (no death action, corpse, XP loss or kill credit): a death that already
        /// happened (a character that left the world dead) and now waits only for its respawn.
        /// </summary>
        protected void MarkDeadAwaitingRespawn()
        {
            _deathNotified = true;
            SetFightingTarget(Identity.None);
        }

        /// <summary>
        /// Idempotent death entry: death action + clear fight state immediately;
        /// corpse spawn and <see cref="Died"/> after <see cref="CorpseSwapDelayMilliseconds"/>.
        /// </summary>
        public virtual void OnDeath(Character? killer = null)
        {
            if (_deathNotified)
                return;

            _deathNotified = true;
            InterruptTimedActions(TimedActionInterrupt.LeavePlayfield);
            Motor.DropFromFlight();

            // An NPC's pets go with it; a player's stay (they follow the player again once revived).
            if (OwnedPets.Count > 0 && this is not Player)
                Playfield?.GetService<Pets.PetService>()?.DismissAll(this, "owner died");
            SetFightingTarget(Identity.None);

            // The NCU entries' end effects are the dying character's last act: a self-kill's OnTerminate blast (Self
            // Termination 288457's AreaCastNano 288645) still catches those it could attack (CombatRules.CanAttack).
            RunningDeathEffects = true;
            try
            {
                NanoRuntime.ClearBuffsOnDeath(this);
            }
            finally
            {
                RunningDeathEffects = false;
            }

            Cell?.Announce(
                new CharacterActionMessage
                {
                    Identity = Identity,
                    Action = CharacterActionType.Death,
                    Target = Identity.None,
                    Parameter1 = 0,
                    Parameter2 = DeathAnimationKey
                });

            _corpseSwapPending = true;
            _corpseSwapRemainingSeconds = CorpseSpawnDelayMilliseconds / 1000.0;

            List<int>? credited = AwardKillRewards();
            if (IsPlayer && IsInvader(killer))
                IncrementStat(CharacterStat.KilledByInvaders);
            RaiseModuleDeathEvents(killer, credited);
        }

        /// <summary>An alien NPC (NPCFamily 220) itself; pets never count.</summary>
        static bool IsInvader(Character? killer)
            => killer is NpcCharacter { PetOwner: null } alien
                && alien.Stats.GetOrZero(CharacterStat.NPCFamily) == AlienNpcFamily;

        /// <summary>Adds one to a counter stat (saved and sent like any changed stat).</summary>
        void IncrementStat(CharacterStat stat)
        {
            int value = Stats.GetOrZero(stat);
            if (value < int.MaxValue)
                Stats.Set(stat, value + 1, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// External module death notifications. Without a loaded module the playfield has no
        /// <see cref="Modules.ZoneModuleEvents"/>, and with no subscriber no event is built.
        /// </summary>
        void RaiseModuleDeathEvents(Character? killer, List<int>? credited)
        {
            if (Playfield?.GetService<Modules.ZoneModuleEvents>() is not Modules.ZoneModuleEvents events)
                return;

            int playfieldId = Playfield!.Identity.Instance;
            if (IsPlayer)
            {
                if (events.PlayerDied.HasHandlers)
                    events.PlayerDied.Raise(new AORebirth.Modules.Events.PlayerDiedEvent
                    {
                        PlayfieldId = playfieldId,
                        PlayerInstance = Identity.Instance,
                        KillerInstance = killer?.Identity.Instance ?? 0,
                        KilledByPlayer = killer?.IsPlayer == true,
                        Timestamp = System.Diagnostics.Stopwatch.GetTimestamp()
                    });
                return;
            }

            if (this is NpcCharacter npc && events.NpcKilled.HasHandlers)
                events.NpcKilled.Raise(new AORebirth.Modules.Events.NpcKilledEvent
                {
                    PlayfieldId = playfieldId,
                    NpcInstance = Identity.Instance,
                    NpcHash = npc.MobTemplate?.Hash ?? string.Empty,
                    NpcName = Name ?? npc.MobTemplate?.Name ?? string.Empty,
                    NpcLevel = Stats.GetOrOne(CharacterStat.Level),
                    KillerInstance = killer?.Identity.Instance ?? 0,
                    CreditedPlayers = credited != null ? credited.ToArray() : Array.Empty<int>(),
                    Timestamp = System.Diagnostics.Stopwatch.GetTimestamp()
                });
        }

        /// <summary>
        /// A GM removal treated as a death by whatever spawned this character: <see cref="Died"/> fires, so hash spawn
        /// points schedule the respawn and content NPCs unbind, and the character leaves the world. Unlike a real death
        /// there is no death animation, corpse, loot, XP or kill credit. Players are never removed this way.
        /// </summary>
        public virtual void DespawnAsDeath()
        {
            if (_deathNotified || IsPlayer)
                return;

            _deathNotified = true;
            _corpseSwapPending = false;
            InterruptTimedActions(TimedActionInterrupt.LeavePlayfield);
            if (OwnedPets.Count > 0)
                Playfield?.GetService<Pets.PetService>()?.DismissAll(this, "owner despawned", charmTurnsOnOwner: false);
            SetFightingTarget(Identity.None);
            NanoRuntime.ClearBuffsOnDeath(this);
            ClearKillRewards();

            Died?.Invoke(this);
            RemoveFromWorldAfterDeath();
        }

        /// <summary>
        /// Clears death and restores health/nano so the character can live again.
        /// </summary>
        public virtual void Revive()
        {
            _deathNotified = false;
            _spoilsForfeited = false;
            _corpseSwapPending = false;
            _corpseSwapRemainingSeconds = 0;
            ClearNanoRecharge();

            int maxHealth = Stats.GetOrZero(CharacterStat.MaxHealth);
            _healthHeldBack = _healthLost;
            Stats.Set(CharacterStat.Health, maxHealth > 0 ? maxHealth : 1, StatDetail.Base, dirty: true);

            int maxNano = Stats.GetOrZero(CharacterStat.MaxNanoEnergy);
            if (maxNano > 0)
                Stats.Set(CharacterStat.CurrentNano, maxNano, StatDetail.Base, dirty: true);

            Stats.Set(CharacterStat.DeadTimer, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.State, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.CurrentState, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.ActionCategory, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.SocialStatus, 0, StatDetail.Base, dirty: true);

            FlushDirtyStats();
        }

        /// <summary>
        /// Adds XP and levels from <c>Xp.json</c> NextLevelXp. One grant is capped at
        /// Gameplay.json xp.caps percent (killXp or quest) of the current level bar, after the research share.
        /// XP levels a character up to 200. From 200 only an NPC kill on a Shadowlands playfield pays, and it pays Shadow
        /// Knowledge (<see cref="AwardShadowKnowledge"/>): <paramref name="shadowKnowledgePercent"/> of it, the kill's
        /// faction scale (<see cref="Factions.KillFaction.ShadowKnowledgePercent"/>), read from the standing
        /// <paramref name="shadowKnowledgeFaction"/> (0 for an unsided kill).
        /// </summary>
        public void AwardXp(int amount, XpSource source, int shadowKnowledgePercent = 100, int shadowKnowledgeFaction = 0)
        {
            if (amount <= 0 || !IsPlayer)
                return;

            IGameData? gameData = Playfield?.GetRequiredService<IGameData>();
            if (gameData == null)
                return;

            int level = Stats.GetOrOne(CharacterStat.Level);
            if (!gameData.TryGetXpLevel(level, out XpLevelEntry current))
                return;

            bool shadow = level >= ShadowLevelStart;
            if (shadow)
            {
                if (!CanEarnShadowKnowledge(source, shadowKnowledgePercent, shadowKnowledgeFaction))
                {
                    if (source == XpSource.Quest)
                        RecoupShadowKnowledge(gameData, current, amount);
                    return;
                }
                if (shadowKnowledgePercent < 100)
                    amount = (int)Math.Max(1, Math.Round((long)amount * shadowKnowledgePercent / 100.0, MidpointRounding.AwayFromZero));
            }

            using var reason = Modules.StatChangeScope.Default(source switch
            {
                XpSource.Kill => AORebirth.Modules.Events.StatChangeReason.Kill,
                XpSource.Daily => AORebirth.Modules.Events.StatChangeReason.Daily,
                _ => AORebirth.Modules.Events.StatChangeReason.Quest
            });

            if (source == XpSource.Kill)
            {
                amount = ApplyXpModifier(amount);
                if (amount <= 0)
                    return;
            }

            amount = ApplyXpRateModifier(amount);
            if (amount <= 0)
                return;

            int earned = amount;
            amount = ApplySideXpBonus(amount);
            int sideBonus = amount - earned;

            // Personal research takes its PersonalResearchLevel share of the whole grant, before the per-grant cap; what
            // the research goal does not use (none selected, or the excess past a finished tier) stays XP when enabled. Only the XP
            // that remains is capped.
            Player? suppressed = null;
            if (this is Player researcher)
            {
                long research = researcher.ResearchShareOf(amount);
                if (research > 0)
                    amount = (int)Math.Clamp(amount - research + researcher.ApplyResearchXp(research), 0, amount);
                else
                    researcher.TellResearchWithoutGoal();
                if (amount <= 0)
                    return;
                if (researcher.IsNormalXpSuppressed)
                    suppressed = researcher;
            }

            // 220 is the level cap: what research did not take is not XP, SK or death pool.
            if (level >= MaxXpLevel)
                return;

            if (shadow)
            {
                AwardShadowKnowledge(gameData, current, amount, earned, sideBonus, source, suppressed);
                return;
            }

            long grantCap = long.MaxValue;
            if (current.NextLevelXp > 0 && source != XpSource.Daily)
            {
                double capPercent = source == XpSource.Kill ? XpCaps.KillXp : XpCaps.Quest;
                grantCap = GameplayXpCaps.Of(capPercent, current.NextLevelXp);
                amount = (int)Math.Min(amount, grantCap);
            }

            // XP gain turned off: what research did not take goes into the death pool instead, to come back later.
            if (suppressed != null)
            {
                suppressed.AddToDeathXpPool(amount);
                return;
            }

            // A kill, quest or daily reward also gives back part of the XP lost on deaths since the last save (the death
            // pool), in proportion to its own XP before the side bonus, held to the same per-grant cap: a far higher mob's
            // uncapped XP must not empty the pool in one kill.
            int recouped = 0;
            if (Recoups(source) && this is Player recovering)
            {
                recouped = recovering.TakeDeathPoolRecovery((int)Math.Min(earned, grantCap));
                amount = (int)Math.Min(int.MaxValue, (long)amount + recouped);
            }

            int levelBefore = level;
            // Near 200 the XP total is close to int.MaxValue: a daily reward plus what it recoups must not wrap it.
            int xp = (int)Math.Min(int.MaxValue, (long)Stats.GetOrZero(CharacterStat.XP) + amount);
            // XP takes a character to 200 and no further: what it carries past 200's floor stays on the XP stat, as live
            // keeps it (2,061,256,842 on a fresh 200, capture 2026-11-29T05:49:38Z), and the levels after need SK.
            while (level < ShadowLevelStart
                && current.NextLevelXp > 0
                && xp >= current.FloorXp + current.NextLevelXp)
            {
                if (!gameData.TryGetXpLevel(level + 1, out XpLevelEntry next))
                    break;

                level = next.Level;
                current = next;
            }

            (int lastXp, int nextXp) = LevelBounds(gameData, current);
            Stats.Set(CharacterStat.XP, xp, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.Level, level, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.LastXP, lastXp, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.NextXP, nextXp, StatDetail.Base, dirty: true);

            // The pool the recoup line reports is still XP; reaching 200 then wipes what is left.
            int poolLeft = Math.Max(0, Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base));
            if (levelBefore < ShadowLevelStart && level >= ShadowLevelStart && this is Player crossed)
            {
                // Stored, not sent: the client already holds 0 (FullCharacter), and a Stat message would make it print
                // "You gained 0 points of Shadowknowledge." (it says that line itself from every SK change, Gamecode
                // stat handler 0x100a1de0).
                Stats.Set(CharacterStat.SK, 0, StatDetail.Base);
                crossed.WipeDeathPool();
            }

            if (level > levelBefore)
            {
                ApplyLevelUp(gameData, levelBefore, level, amount);
            }
            else
            {
                // Preserve each award's XP delta when several rewards arrive before the next tick.
                FlushDirtyStats();
            }

            // Live, after the UnsavedXP and XP stats (capture 2026-10-27T16:10:51Z): the side bonus, then what came back
            // from the death pool and what is left in it. The client says "You received N xp." itself from the XP stat.
            if (sideBonus > 0)
                ClientFeedback.SendFormatted(this, ClientFeedback.SideXpBonus, sideBonus);
            if (recouped > 0)
                ClientFeedback.SendFormatted(this, ClientFeedback.DeathXpRecouped, recouped, poolLeft);
        }

        /// <summary>Whether a grant gives back lost XP or SK from the death pool.</summary>
        static bool Recoups(XpSource source) => source is XpSource.Kill or XpSource.Quest or XpSource.Daily;

        /// <summary>
        /// Whether a grant at a shadowlevel pays anything: a daily XP reward and a quest's reward item always; otherwise only an NPC kill (not quests' own XP,
        /// missions, tradeskills or door picks), only on a Shadowlands playfield ("No Shadowknowledge is learned! You are not in the Shadowlands!"),
        /// and only with some standing with the player's own side's faction ("You need to increase your faction standing with %s
        /// to gain Shadow Knowledge.", as live sent it at level 200 with none, capture 2026-11-29T05:59:06Z).
        /// </summary>
        bool CanEarnShadowKnowledge(XpSource source, int percent, int factionStat)
        {
            // A daily XP reward pays its percent of the SK bar, and a quest's reward item its XP's worth, wherever used.
            if (source is XpSource.Daily or XpSource.QuestItem)
                return true;

            if (source != XpSource.Kill)
                return false;

            // Outside the Shadowlands a kill pays nothing, silently.
            if (Playfield is not { } playfield || PlayfieldEntryFlags.ExpansionPlayfield(playfield.MetaData) != 1)
                return false;

            if (percent > 0)
                return true;

            if (factionStat > 0)
                ClientFeedback.SendFormatted(this, ClientFeedback.ShadowKnowledgeNeedsFaction,
                    new ClientFeedback.TextReference(ClientFeedback.FactionNameCategoryId, factionStat));
            return false;
        }

        /// <summary>
        /// A quest at a shadowlevel pays no SK of its own, but gives back lost SK from the death pool in proportion to its
        /// XP, as a kill of that XP would, held to the quest cap (bug #1063). Nothing while XP gain is off, or at 220.
        /// </summary>
        void RecoupShadowKnowledge(IGameData gameData, XpLevelEntry current, int amount)
        {
            if (current.Level >= MaxXpLevel || this is not Player { IsNormalXpSuppressed: false })
                return;
            int earned = ApplyXpRateModifier(amount);
            if (earned <= 0)
                return;
            using var reason = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Quest);
            AwardShadowKnowledge(gameData, current, xp: 0, earned, sideBonusXp: 0, XpSource.Quest, suppressed: null);
        }

        /// <summary>
        /// The shadowlevel half of <see cref="AwardXp"/>: the grant's XP after the research share, divided by Gameplay.json
        /// xp.xpPerShadowKnowledge, is SK, capped at xp.caps percent of the level's SK bar. A kill, quest or daily reward also gives back from the
        /// death pool (lost SK) xp.defaultXpPoolRecoveryPercent of its own, at least 1, held to the same cap. SK levels
        /// the character from 200 to 220; XP no longer moves. Live sends UnsavedXP, then SK, then the recoup line (capture
        /// 2026-11-29T06:18:56Z: a grey kill at 200 gave no SK of its own, recouped 1 and left 516 in the pool).
        /// </summary>
        void AwardShadowKnowledge(IGameData gameData, XpLevelEntry current, int xp, int earnedXp, int sideBonusXp,
            XpSource source, Player? suppressed)
        {
            int divider = Math.Max(1, XpRules.XpPerShadowKnowledge);
            long knowledge = xp / divider;
            long capSk = long.MaxValue;
            if (current.NextLevelXp > 0 && source is not (XpSource.Daily or XpSource.QuestItem))
            {
                capSk = GameplayXpCaps.Of(source == XpSource.Kill ? XpCaps.KillXp : XpCaps.Quest, current.NextLevelXp);
                knowledge = Math.Min(knowledge, capSk);
            }

            // SK gain turned off: it goes into the pool of lost SK instead, to come back later.
            if (suppressed != null)
            {
                if (knowledge > 0)
                    suppressed.AddToDeathXpPool((int)Math.Min(knowledge, int.MaxValue));
                return;
            }

            int recouped = 0;
            if (Recoups(source) && this is Player recovering)
            {
                long killXp = capSk == long.MaxValue ? earnedXp : Math.Min(earnedXp, capSk * divider);
                recouped = recovering.TakeDeathPoolRecovery((int)Math.Min(killXp, int.MaxValue), divider);
            }

            if (knowledge <= 0 && recouped <= 0)
                return;

            int levelBefore = current.Level;
            int level = levelBefore;
            long gained = knowledge + recouped;
            int total = (int)Math.Min(int.MaxValue, Math.Max(0, Stats.GetOrZero(CharacterStat.SK)) + gained);
            (int lastSk, int nextSk) = LevelBounds(gameData, current);
            while (level < MaxXpLevel && nextSk > 0 && total >= nextSk)
            {
                if (!gameData.TryGetXpLevel(level + 1, out XpLevelEntry next))
                    break;

                level = next.Level;
                current = next;
                (lastSk, nextSk) = LevelBounds(gameData, current);
            }

            // Reaching 220 ends progress: SK stays at 220's start and the death pool, which could only come back as SK,
            // is wiped.
            if (level >= MaxXpLevel)
            {
                total = Math.Min(total, lastSk);
                if (this is Player capped)
                    capped.WipeDeathPool();
            }

            Stats.Set(CharacterStat.SK, total, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.Level, level, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.LastXP, lastSk, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.NextXP, nextSk, StatDetail.Base, dirty: true);

            if (level > levelBefore)
                ApplyLevelUp(gameData, levelBefore, level, (int)Math.Min(gained, int.MaxValue));
            else
                FlushDirtyStats();

            int sideBonus = sideBonusXp / divider;
            if (sideBonus > 0)
                ClientFeedback.SendFormatted(this, ClientFeedback.SideShadowKnowledgeBonus, sideBonus);
            if (recouped > 0)
                ClientFeedback.SendFormatted(this, ClientFeedback.DeathShadowKnowledgeRecouped, recouped,
                    Math.Max(0, Stats.GetOrZero(CharacterStat.DeathXpPool, StatDetail.Base)));
        }

        /// <summary>
        /// The LastXP / NextXP pair the client draws the level bar with. Below 200 they are XP totals: the level's floor
        /// and the next level's. From 200 they are SK totals: the SK the levels from 200 up to this one need, and that plus
        /// this level's NextLevelXp. Live: 0 and 80,000 at level 200, 14,935,041 and 18,002,049 at 220 (captures
        /// 2026-11-29). Next is 0 at the end of the table.
        /// </summary>
        internal static (int Last, int Next) LevelBounds(IGameData gameData, XpLevelEntry entry)
        {
            int floor = entry.FloorXp;
            if (entry.Level >= ShadowLevelStart)
                floor = gameData.TryGetXpLevel(ShadowLevelStart, out XpLevelEntry start) ? Math.Max(0, entry.FloorXp - start.FloorXp) : 0;
            return (floor, entry.NextLevelXp > 0 ? floor + entry.NextLevelXp : 0);
        }

        /// <summary>Gameplay.json xp, or its defaults off a playfield.</summary>
        private protected GameplayXp XpRules => Playfield?.GetService<GameplaySettings>()?.Xp ?? new GameplayXp();

        /// <summary>
        /// Daily reward XP (item Hit [XP, percent, 0, 0]): <paramref name="percent"/> of the current level's bar, awarded
        /// uncapped; what passes the next level carries into it. At a shadowlevel the bar is SK, so the reward is that
        /// percent of it in SK (granted as its XP worth, which AwardXp divides back by xp.xpPerShadowKnowledge).
        /// </summary>
        public void AwardLevelPercentXp(int percent)
        {
            if (percent <= 0 || Playfield?.GetService<IGameData>() is not IGameData gameData
                || !gameData.TryGetXpLevel(Stats.GetOrOne(CharacterStat.Level), out XpLevelEntry current)
                || current.NextLevelXp <= 0)
                return;

            long reward = (long)current.NextLevelXp * percent / 100;
            if (current.Level >= ShadowLevelStart)
                reward *= Math.Max(1, XpRules.XpPerShadowKnowledge);
            AwardXp((int)Math.Min(int.MaxValue, reward), XpSource.Daily);
        }

        /// <summary>
        /// GM/admin level set: snaps XP to the start of <paramref name="level"/> and syncs
        /// LastXP/NextXP, title level, and IP for the level delta.
        /// </summary>
        /// <returns>False if level is out of range or XP table data is missing.</returns>
        public bool TrySetLevel(int level)
        {
            if (!IsPlayer || level < 1 || level > MaxXpLevel)
                return false;

            IGameData? gameData = Playfield?.GetRequiredService<IGameData>();
            if (gameData == null || !gameData.TryGetXpLevel(level, out XpLevelEntry entry))
                return false;

            int levelBefore = Stats.GetOrOne(CharacterStat.Level);
            (int last, int next) = LevelBounds(gameData, entry);

            if (level >= ShadowLevelStart)
            {
                // A shadowlevel: XP stays at (at least) 200's floor and SK starts at the level's own floor.
                int shadowFloorXp = gameData.TryGetXpLevel(ShadowLevelStart, out XpLevelEntry start) ? start.FloorXp : entry.FloorXp;
                if (levelBefore < ShadowLevelStart || Stats.GetOrZero(CharacterStat.XP) < shadowFloorXp)
                    Stats.Set(CharacterStat.XP, shadowFloorXp, StatDetail.Base, dirty: true);
                Stats.Set(CharacterStat.SK, last, StatDetail.Base, dirty: true);
            }
            else
            {
                Stats.Set(CharacterStat.XP, entry.FloorXp, StatDetail.Base, dirty: true);
            }

            Stats.Set(CharacterStat.Level, level, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.LastXP, last, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.NextXP, next, StatDetail.Base, dirty: true);
            if (this is Player crossed
                && ((levelBefore >= ShadowLevelStart) != (level >= ShadowLevelStart) || level >= MaxXpLevel))
                crossed.WipeDeathPool();

            if (level > levelBefore)
            {
                ApplyLevelUp(gameData, levelBefore, level, lastGain: 0);
                return true;
            }

            if (level < levelBefore)
            {
                Stats.Set(CharacterStat.TitleLevel, TitleLevelFor(level), StatDetail.Base, dirty: true);

                ShiftLevelIpBonus(levelBefore, level);

                ApplyLevelVitals();
            }

            FlushDirtyStats();
            return true;
        }

        /// <summary>
        /// GM/admin alien level set: AlienXP snaps to the start of <paramref name="alienLevel"/> (0 progress)
        /// and AlienNextXP to the AlienXp.json step out of it; 0 at the top level.
        /// </summary>
        /// <returns>False if the level is outside 0..the last AlienXp.json row, or the table is missing.</returns>
        public bool TrySetAlienLevel(int alienLevel)
        {
            if (!IsPlayer || alienLevel < 0)
                return false;

            IGameData? gameData = Playfield?.GetRequiredService<IGameData>();
            if (gameData == null || gameData.AlienXpLevelCount == 0)
                return false;
            if (alienLevel > 0 && !gameData.TryGetAlienXpLevel(alienLevel, out _))
                return false;

            int next = gameData.TryGetAlienXpLevel(alienLevel + 1, out AlienXpLevelEntry step) && step.NextLevelXp > 0
                ? step.NextLevelXp
                : 0;

            int alienBefore = Stats.GetOrZero(CharacterStat.AlienLevel);
            Stats.Set(CharacterStat.AlienLevel, alienLevel, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.AlienXP, 0, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.AlienNextXP, next, StatDetail.Base, dirty: true);
            GrantResetPoints(alienBefore, alienLevel, alien: true);
            FlushDirtyStats();
            return true;
        }

        /// <summary>
        /// Adds the IP Reset Points (RP) of every milestone crossed on the way from <paramref name="before"/> up to
        /// <paramref name="after"/> (Gameplay.json ipResetPoints): title levels (<see cref="TitleLevelFor"/>), or alien
        /// levels for <paramref name="alien"/>. Going down grants and removes nothing.
        /// </summary>
        void GrantResetPoints(int before, int after, bool alien)
        {
            if (!IsPlayer || after <= before)
                return;

            GameplayResetPoints? table = Playfield?.GetService<GameplaySettings>()?.IpResetPoints;
            if (table == null)
                return;

            int points = GameplayResetPoints.Between(alien ? table.AlienLevels : table.TitleLevels, before, after);
            if (points <= 0)
                return;

            int current = Math.Max(0, Stats.GetOrZero(CharacterStat.RP, StatDetail.Base));
            Stats.Set(CharacterStat.RP, current + points, StatDetail.Base, dirty: true);
        }

        void ApplyLevelUp(IGameData gameData, int levelBefore, int levelAfter, int lastGain)
        {
            Stats.Set(CharacterStat.TitleLevel, TitleLevelFor(levelAfter), StatDetail.Base, dirty: true);

            ShiftLevelIpBonus(levelBefore, levelAfter);
            GrantResetPoints(TitleLevelFor(levelBefore), TitleLevelFor(levelAfter), alien: false);

            // Worn leveling armor takes the new level before the rebase, so the refilled health counts its bonus.
            if (this is Player wearer)
                Playfield?.GetService<InventoryMoveService>()?.RescaleLevelingArmor(wearer);

            ApplyLevelVitals();

            // Official live capture 2026-10-07 sends NewLevel before the XP stat update.
            if (this is Player player && player.Session != null)
            {
                for (int gained = levelBefore + 1; gained <= levelAfter; gained++)
                {
                    if (gained > ShadowLevelStart)
                        player.Session.Send(BuildShadowLevelMessage(gameData, gained, gained == levelAfter ? lastGain : 0));
                    else
                        player.Session.Send(BuildNewLevelMessage(gameData, gained, lastGain));
                }
            }

            // Alien XP held full by the old level's cap takes the alien levels the new level allows (after NewLevel, as
            // its stats flush).
            if (IsPlayer && levelAfter > levelBefore)
                SettleAlienXp(gameData, Stats.GetOrZero(CharacterStat.AlienXP));

            FlushDirtyStats();
        }

        internal void ApplyLevelVitals()
        {
            Rebase();
            int maxHealth = Stats.GetOrZero(CharacterStat.MaxHealth);
            _healthHeldBack = _healthLost;
            if (maxHealth > 0)
                Stats.Set(CharacterStat.Health, maxHealth, StatDetail.Base, dirty: true);

            int maxNano = Stats.GetOrZero(CharacterStat.MaxNanoEnergy);
            if (maxNano > 0)
                Stats.Set(CharacterStat.CurrentNano, maxNano, StatDetail.Base, dirty: true);
        }

        NewLevelMessage BuildNewLevelMessage(IGameData gameData, int level, int lastGain)
        {
            int lastSaveXp = 0;
            int nextLevelXp = 0;
            // The client writes this field straight into XPKillRange (275) (Gamecode NewLevelIIR_t 0x10075f55, SetStat
            // 0x113 from message +0x30), so it carries the new level's Xp.json range, the value SyncXpKillRange sets.
            int xpKillRange = Stats.GetOrZero(CharacterStat.XPKillRange, StatDetail.Base);
            // Reaching 200 is still a NewLevel; its LastXP/NextXP are already 200's SK bar (LevelBounds: 0 / 80,000).
            if (gameData.TryGetXpLevel(level, out XpLevelEntry current))
            {
                (lastSaveXp, nextLevelXp) = LevelBounds(gameData, current);
                if (current.XpKillRange > 0)
                    xpKillRange = current.XpKillRange;
            }

            return new NewLevelMessage
            {
                Identity = Identity,
                Unknown = 0,
                Level = level,
                AvailableIp = Math.Max(0, AvailableIp),
                CurrentXp = Stats.GetOrZero(CharacterStat.XP),
                LastLevelXp = lastSaveXp,
                NextLevelXp = nextLevelXp,
                IpResetPointsGained = 0,
                XpKillRange = xpKillRange,
                LastAwardedXp = lastGain
            };
        }

        /// <summary>
        /// A shadowlevel's level-up (201 to 220): ShadowLevel (N3 0x3C1E2803), not NewLevel. The client (Gamecode
        /// ShadowLevelIIR_t 0x100778c5) sets Level, IP, SK, LastXP, NextXP and XPKillRange from it in that order, says
        /// "You gained N points of Shadowknowledge." from SKGained (nothing for 0), raises the got_ip / got_perk hints,
        /// shows "Welcome to Shadowlevel %d." and, for Unknown1 above 0, the title line, as NewLevel's IpResetPointsGained.
        /// NOTE: not yet seen in a capture; the field meanings come from the client.
        /// </summary>
        ShadowLevelMessage BuildShadowLevelMessage(IGameData gameData, int level, int skGained)
        {
            int last = 0;
            int next = 0;
            int xpKillRange = Stats.GetOrZero(CharacterStat.XPKillRange, StatDetail.Base);
            if (gameData.TryGetXpLevel(level, out XpLevelEntry current))
            {
                (last, next) = LevelBounds(gameData, current);
                if (current.XpKillRange > 0)
                    xpKillRange = current.XpKillRange;
            }

            return new ShadowLevelMessage
            {
                Identity = Identity,
                Unknown = 0,
                Level = level,
                IP = Math.Max(0, AvailableIp),
                SK = Stats.GetOrZero(CharacterStat.SK),
                LastXP = last,
                NextXP = next,
                XPKillRange = xpKillRange,
                SKGained = Math.Max(0, skGained),
                Unknown1 = 0
            };
        }

        internal static int TitleLevelFor(int level)
        {
            if (level >= 205)
                return 7;
            if (level >= 190)
                return 6;
            if (level >= 150)
                return 5;
            if (level >= 100)
                return 4;
            if (level >= 50)
                return 3;
            if (level >= 15)
                return 2;
            return 1;
        }

        /// <summary>Lifetime IP earned at <paramref name="level"/> (legacy <c>StatIp</c> brackets).</summary>
        /// <summary>
        /// IP left to spend: the IP stat (extra IP from items as base, the IP the level grants as bonus) minus the
        /// IP already spent (<see cref="CharacterStat.UsedIP"/>).
        /// </summary>
        public int AvailableIp => Stats.GetOrZero(CharacterStat.IP) - Stats.GetOrZero(CharacterStat.UsedIP);

        /// <summary>Adds the IP the character's level grants to the IP bonus (bonuses are rebuilt on rebase).</summary>
        protected void ApplyLevelIpBonus()
            => Stats.AddBonus(CharacterStat.IP, TotalIpEarnedAtLevel(Stats.GetOrOne(CharacterStat.Level)));

        /// <summary>A level change moves the level's share of the IP bonus and resends the IP left to spend.</summary>
        void ShiftLevelIpBonus(int levelBefore, int levelAfter)
        {
            Stats.AddBonus(CharacterStat.IP, TotalIpEarnedAtLevel(levelAfter) - TotalIpEarnedAtLevel(levelBefore));
            Stats.MarkDirty(CharacterStat.IP);
        }

        internal static int TotalIpEarnedAtLevel(int level)
        {
            if (level < 1)
                return 0;

            int earned = 0;
            int remaining = level;
            if (remaining > 204)
            {
                earned += (remaining - 204) * 600000;
                remaining = 204;
            }

            if (remaining > 189)
            {
                earned += (remaining - 189) * 150000;
                remaining = 189;
            }

            if (remaining > 149)
            {
                earned += (remaining - 149) * 80000;
                remaining = 149;
            }

            if (remaining > 99)
            {
                earned += (remaining - 99) * 40000;
                remaining = 99;
            }

            if (remaining > 49)
            {
                earned += (remaining - 49) * 20000;
                remaining = 49;
            }

            if (remaining > 14)
            {
                earned += (remaining - 14) * 10000;
                remaining = 14;
            }

            return earned + 1500 + (remaining - 1) * 4000;
        }

        /// <summary>Returns the players present with kill credit, or null when there were none.</summary>
        List<int>? AwardKillRewards()
        {
            Playfield? playfield = Playfield;
            if (playfield == null)
                return null;

            List<int> present = CollectPresentQualifiers(playfield);
            if (present.Count == 0)
            {
                DieUncredited(playfield);
                return null;
            }

            AwardRegularXp(playfield, present);
            AwardAlienXp(playfield, present);
            AwardFaction(playfield, present);
            AwardPvpTitle(present);
            AdvanceKillQuests(playfield, present);
            return present;
        }

        /// <summary>
        /// Kill quests advance for everyone with kill credit and their living teammates anywhere on this playfield,
        /// regardless of level eligibility. A mission dungeon's reward chance still counts only the teammates within
        /// <see cref="TeamShareRange"/>, so waiting at the entrance does not raise it.
        /// </summary>
        void AdvanceKillQuests(Playfield playfield, IReadOnlyList<int> present)
        {
            if (this is not NpcCharacter npc || playfield.GetService<Quests.QuestService>() is not Quests.QuestService quests)
                return;

            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            var players = new List<Player>();
            var nearby = new List<Player>();
            var seen = new HashSet<int>();
            var seenNearby = new HashSet<int>();
            for (int i = 0; i < present.Count; i++)
            {
                if (!_killRewards.TryGetIdentity(present[i], out Identity identity)
                    || !registry.TryGet(identity, out Dynel? dynel) || dynel is not Character killer)
                    continue;

                foreach (Character member in CollectNearbyTeamMembers(playfield, registry, killer, anyDistance: true))
                {
                    if (member is not Player player)
                        continue;
                    if (seen.Add(player.Identity.Instance))
                        players.Add(player);
                    if ((ReferenceEquals(player, killer) || Distance3D(player) <= TeamShareRange)
                        && seenNearby.Add(player.Identity.Instance))
                        nearby.Add(player);
                }
            }

            if (players.Count > 0)
                quests.OnNpcKilled(npc, players, nearby);
            else
                DieUncredited(playfield);
        }

        /// <summary>A mission dungeon remembers the death of an NPC nobody gets credit for (<see cref="Quests.QuestService.OnNpcDiedUncredited"/>).</summary>
        void DieUncredited(Playfield playfield)
        {
            if (this is NpcCharacter npc)
                playfield.GetService<Quests.QuestService>()?.OnNpcDiedUncredited(npc);
        }

        /// <summary>
        /// Shadowlands faction (<see cref="Factions.KillFaction"/>) for a monster carrying any Gameplay.json factions.stats:
        /// every player with kill credit and their living teammates anywhere on this playfield each move by the full
        /// amount, whatever the monster's level is to them (no grey, team level-share or distance limit). None from pets,
        /// summoned adds or NoXp templates.
        /// </summary>
        void AwardFaction(Playfield playfield, IReadOnlyList<int> present)
        {
            if (IsPlayer || HasNoXpFeature || playfield.GetService<GameplaySettings>()?.Factions is not GameplayFactions rules
                || !Factions.KillFaction.IsSided(rules, this))
                return;

            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            AORebirth.Modules.Events.StatChangeSource victim = Modules.ModuleHooks.SourceOf(this);
            var seen = new HashSet<int>();
            for (int i = 0; i < present.Count; i++)
            {
                if (!_killRewards.TryGetIdentity(present[i], out Identity identity)
                    || !registry.TryGet(identity, out Dynel? dynel) || dynel is not Character killer)
                    continue;

                foreach (Character member in CollectNearbyTeamMembers(playfield, registry, killer, anyDistance: true))
                {
                    if (member is not Player player || !seen.Add(player.Identity.Instance))
                        continue;

                    using var kill = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Kill,
                        KillSource(victim, player, killer));
                    Factions.KillFaction.Apply(player, rules, this);
                }
            }
        }

        /// <summary>
        /// Living players on this playfield with any recorded damage. No contribution test here: XP pools a team's damage
        /// first (<see cref="KillRewardResolver.DivideByGroup"/>), so two teammates at 15% each still count as 30%.
        /// </summary>
        List<int> CollectPresentDamagers(DynelRegistry registry)
        {
            List<int> damagers = _killRewards.GetDamagerInstances();
            var present = new List<int>(damagers.Count);
            for (int i = 0; i < damagers.Count; i++)
            {
                if (!_killRewards.TryGetIdentity(damagers[i], out Identity identity)
                    || !registry.TryGet(identity, out Dynel? dynel) || dynel is not Character killer)
                    continue;
                if (!killer.IsPlayer || killer.IsDead || ReferenceEquals(killer, this))
                    continue;

                present.Add(damagers[i]);
            }

            return present;
        }

        /// <summary>
        /// XP award group: the player's team, or the player alone. Team keys sit above every player instance. One who is no
        /// longer here (another playfield, logged out) counts to the team they last hit for, so their damage stays with it:
        /// to a teammate who fought here when that team has broken up since.
        /// </summary>
        long AwardGroupOf(int instance, Playfield playfield, DynelRegistry registry)
        {
            if (registry.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, out Dynel? dynel) && dynel is Player player)
                return TeamKeyOf(player, playfield) is > 0 and long own ? own : instance;

            (long team, IReadOnlyList<int> members, _) = _killRewards.StandingOf(instance);
            if (team == 0)
                return instance;
            long group = team;
            foreach (int other in CollectPresentDamagers(registry))
            {
                if (!registry.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = other }, out Dynel? here) || here is not Player member)
                    continue;
                long current = TeamKeyOf(member, playfield);
                if (current == team)
                    return team;
                // Of a team that broke up: the first who fought here for it and has not joined another.
                if (group == team && current == 0 && (members.Contains(other) || _killRewards.StandingOf(other).Team == team))
                    group = other;
            }
            return group;
        }

        /// <summary>On every hit, so the roster is copied only when the team is another than at the last one.</summary>
        void RecordStanding(Player fighter)
        {
            int id = fighter.Identity.Instance;
            long team = TeamKeyOf(fighter, Playfield);
            (long last, IReadOnlyList<int> members, _) = _killRewards.StandingOf(id);
            if (team != last)
                members = team == 0 ? [] : Playfield?.GetService<TeamService>()?.GetTeam(fighter)?.MemberIds ?? [];
            _killRewards.RecordStanding(id, team, members, fighter.Stats.GetOrOne(CharacterStat.Level));
        }

        /// <summary>The player's team as an award group key; 0 without one.</summary>
        static long TeamKeyOf(Player player, Playfield? playfield)
            => playfield?.GetService<TeamService>() is { } teams && teams.TryGetTeamId(player, out int teamId, out _)
                ? (1L << 32) | (uint)teamId
                : 0;

        /// <summary>The other players who fought in the killer's award group, wherever they are now.</summary>
        List<int> GroupDamagers(Playfield playfield, DynelRegistry registry, Character killer)
        {
            long group = AwardGroupOf(killer.Identity.Instance, playfield, registry);
            List<int> damagers = _killRewards.GetDamagerInstances();
            damagers.RemoveAll(instance => instance == killer.Identity.Instance || AwardGroupOf(instance, playfield, registry) != group);
            return damagers;
        }

        /// <summary>
        /// The players with kill credit, chosen among those alive and on this playfield at the kill, so a damage qualifier
        /// who died or reclaimed first leaves the credit to the living players who fought (team request #92).
        /// </summary>
        List<int> CollectPresentQualifiers(Playfield playfield)
        {
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            return _killRewards.GetQualifyingPlayerInstances(instance =>
                _killRewards.TryGetIdentity(instance, out Identity identity)
                && registry.TryGet(identity, out Dynel? dynel)
                && dynel is Character { IsPlayer: true, IsDead: false } killer
                && !ReferenceEquals(killer, this));
        }

        /// <summary>
        /// Whether an NPC of <paramref name="npcFamily"/> (the raw stat) gives no regular kill XP: the Xp.json list when
        /// the zone has the catalog, else Gameplay.json's. An unset NPCFamily is not family 0.
        /// </summary>
        public static bool GivesNoKillXp(NoKillXpFamilyCatalog? catalog, GameplayXp xpRules, int npcFamily)
        {
            if (StatCollection.IsUnset(npcFamily))
                return false;
            return catalog != null ? catalog.GivesNoKillXp(npcFamily) : xpRules.GivesNoKillXp(npcFamily);
        }

        /// <summary>
        /// No regular or alien kill XP: an NPC whose template has the NoXp feature (MonsterCombatRules.json), or any pet
        /// (an NPC's summoned add, a player's summoned pet, a charmed NPC) while it is one, or a mission target that stands again.
        /// </summary>
        bool HasNoXpFeature => this is NpcCharacter npc
            && (npc.PetOwner != null || npc.IsReturnedObjective || (npc.MobTemplate is { } template && template.Has(Mobs.NpcFeature.NoXp)));

        /// <summary>
        /// A guard (the Guard feature, MonsterCombatRules.json): its kill gives no regular or alien XP, not even the grey
        /// 1 XP, so a city's guards are not an XP farm. Unlike NoXp, the kill still moves faction.
        /// </summary>
        bool IsGuardNpc => this is NpcCharacter npc && npc.HasFeature(Mobs.NpcFeature.Guard);

        void AwardRegularXp(Playfield playfield, IReadOnlyList<int> present)
        {
            if (IsPlayer || HasNoXpFeature || IsGuardNpc)
                return;

            // Guards and civilians (family 0) and the other Xp.json NoKillXpFamilies are worth nothing, grey XP included.
            // Read per kill, so a reload applies from the next kill. Only an NPCFamily the template actually carries
            // counts; an unset stat is not family 0.
            GameplayXp xpRules = playfield.GetService<GameplaySettings>()?.Xp ?? new GameplayXp();
            if (GivesNoKillXp(playfield.GetService<NoKillXpFamilyCatalog>(), xpRules, Stats.Get(CharacterStat.NPCFamily)))
                return;

            IGameData gameData = playfield.GetRequiredService<IGameData>();
            int victimLevel = Stats.GetOrOne(CharacterStat.Level);

            // The level's kill award plus the monster's own XP stat (its template's extra worth), shared the same way. The
            // stat can be negative and then takes worth away: the retail Alien Cocoon templates (BDXT, DIIL: -370487 at
            // level 150 against a 22762 award) are worth nothing, so a cocoon room is no XP farm (bug #476).
            long pool = gameData.TryGetXpLevel(victimLevel, out XpLevelEntry extract) ? Math.Max(0, extract.KillAward) : 0;
            pool += Stats.GetOrZero(CharacterStat.XP);
            // Aliens pay mostly alien XP: Gameplay.json xp.alienRegularXpModifier scales their regular XP pool.
            if (pool > 0 && Stats.GetOrZero(CharacterStat.NPCFamily) == AlienNpcFamily)
                pool = (long)Math.Round(pool * xpRules.AlienRegularXpModifier, MidpointRounding.AwayFromZero);
            if (pool <= 0)
                return;

            double percentAtGreyRange = xpRules.KillPercentAtGreyRange;
            GameplayFactions? factionRules = playfield.GetService<GameplaySettings>()?.Factions;
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            // One share per team (or solo player), split evenly between the team's nearby members, so every member gets
            // the same cut whatever they dealt and each player gets one grant per kill (the per-grant cap applies once).
            List<GroupShare> shares = _killRewards.DivideByGroup(
                (int)Math.Min(pool, int.MaxValue),
                CollectPresentDamagers(registry),
                instance => AwardGroupOf(instance, playfield, registry));
            var tooLow = new List<Character>();
            var told = new HashSet<int>();
            AORebirth.Modules.Events.StatChangeSource victim = Modules.ModuleHooks.SourceOf(this);
            for (int i = 0; i < shares.Count; i++)
            {
                GroupShare share = shares[i];
                if (share.Amount <= 0)
                    continue;
                if (!_killRewards.TryGetIdentity(share.LeadInstance, out Identity identity))
                    continue;
                if (!registry.TryGet(identity, out Dynel? dynel) || dynel is not Character killer)
                    continue;

                // A raid earns no regular XP, only alien XP (AwardAlienXp); its share of this kill goes unpaid.
                if (killer is Player raider && playfield.GetService<TeamService>()?.GetTeam(raider) is { IsRaid: true })
                    continue;

                tooLow.Clear();
                List<Character> recipients = CollectNearbyTeam(playfield, registry, killer, tooLow);
                for (int t = 0; t < tooLow.Count; t++)
                {
                    if (told.Add(tooLow[t].Identity.Instance))
                        ClientFeedback.Send(tooLow[t], ClientFeedback.TeammateTooHighForXp);
                }

                if (recipients.Count == 0)
                    continue;

                // NOTE: Gameplay.json xp.teamMemberPercent is a stand-in table, not live's team XP rule.
                int each = (int)Math.Min(share.Amount * xpRules.MemberPercent(recipients.Count) / 100, int.MaxValue);
                for (int r = 0; r < recipients.Count; r++)
                {
                    // A grey monster (more than its XPKillRange in the recipient's Xp.json row below them) is worth 1 XP,
                    // whatever the share.
                    using var kill = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Kill,
                        KillSource(victim, recipients[r], killer));

                    // At a shadowlevel the kill pays SK scaled by the recipient's standing with their own side's faction.
                    int skPercent = 100;
                    int skFaction = 0;
                    if (recipients[r].Stats.GetOrOne(CharacterStat.Level) >= ShadowLevelStart && factionRules != null)
                        skPercent = Factions.KillFaction.ShadowKnowledgePercent(factionRules, recipients[r], out skFaction);

                    int recipientLevel = recipients[r].Stats.GetOrOne(CharacterStat.Level);
                    int greyRange = GreyRangeOf(recipientLevel, gameData);
                    if (IsGrey(recipientLevel, greyRange, victimLevel))
                    {
                        recipients[r].AwardXp(1, XpSource.Kill, skPercent, skFaction);
                        continue;
                    }

                    int amount = each;
                    if (amount <= 0)
                        continue;

                    amount = ScaleForLevelDifference(amount, victimLevel, recipientLevel, greyRange, percentAtGreyRange);
                    recipients[r].AwardXp(amount, XpSource.Kill, skPercent, skFaction);
                }
            }
        }

        /// <summary>
        /// The kill's audit source for <paramref name="recipient"/> (module API 1.17): the victim, with
        /// <c>DetailId</c> the character the team's share was credited to when that is a teammate, 0 when it is them.
        /// </summary>
        static AORebirth.Modules.Events.StatChangeSource KillSource(AORebirth.Modules.Events.StatChangeSource victim,
            Character recipient, Character creditedTo)
            => ReferenceEquals(recipient, creditedTo) ? victim : victim with { DetailId = creditedTo.Identity.Instance };

        /// <summary>
        /// Relative kill XP, formula by Spinnerite: award × (1 + p × (victim level − recipient level) ÷ grey range), with
        /// p = <paramref name="percentAtGreyRange"/> percent (Gameplay.json xp.killPercentAtGreyRange). The grey range
        /// below the recipient is mirrored above them: a victim just before grey pays 1 − p, one a full range above pays
        /// 1 + p, and a higher one pays no more than that (it is still worth more through its own level's KillAward).
        /// No grey range (no Xp.json row) leaves the award unscaled. The add-XP modifier is applied afterwards in
        /// <see cref="AwardXp"/>. Never below 1.
        /// </summary>
        internal static int ScaleForLevelDifference(int amount, int victimLevel, int recipientLevel, int greyRange,
            double percentAtGreyRange)
        {
            if (greyRange <= 0)
                return Math.Max(1, amount);
            int difference = Math.Clamp(victimLevel - recipientLevel, -greyRange, greyRange);
            double factor = 1 + percentAtGreyRange / 100 * difference / greyRange;
            return Math.Max(1, (int)Math.Round(amount * factor, MidpointRounding.AwayFromZero));
        }

        /// <summary>
        /// The grey range of a recipient at <paramref name="level"/>: the level delta (XPKillRange) of their Xp.json row,
        /// 0 when there is none. The XP table decides, not the character's own XPKillRange stat.
        /// </summary>
        static int GreyRangeOf(int level, IGameData gameData)
            => gameData.TryGetXpLevel(level, out XpLevelEntry entry) ? entry.XpKillRange : 0;

        /// <summary>Grey: the victim is more than <paramref name="greyRange"/> levels below <paramref name="level"/>.</summary>
        static bool IsGrey(int level, int greyRange, int victimLevel) => greyRange > 0 && victimLevel < level - greyRange;

        /// <summary>
        /// Grey for <paramref name="recipient"/>: the victim is more than the level delta (XPKillRange) of the recipient's
        /// Xp.json row below them.
        /// </summary>
        internal static bool IsGreyFor(Character recipient, int victimLevel, IGameData gameData)
        {
            int level = recipient.Stats.GetOrOne(CharacterStat.Level);
            return IsGrey(level, GreyRangeOf(level, gameData), victimLevel);
        }

        /// <summary>
        /// Killer and living teammates on this playfield within <see cref="TeamShareRange"/> of the victim that
        /// can share XP. LevelEligibility.json gives the lowest level that shares with the highest one here;
        /// anyone below it goes to <paramref name="tooLow"/> instead. EXPLOIT guard: so does anyone when group members too
        /// high to share with them, here or not, did a good part of the kill. They could do the fighting and step away, and
        /// the member they helped was paid the whole kill.
        /// </summary>
        List<Character> CollectNearbyTeam(
            Playfield playfield,
            DynelRegistry registry,
            Character killer,
            List<Character>? tooLow = null)
        {
            List<Character> nearby = CollectNearbyTeamMembers(playfield, registry, killer);
            List<int> fought = GroupDamagers(playfield, registry, killer);
            if (nearby.Count < 2 && fought.Count == 0)
                return nearby;

            int highest = 0;
            for (int i = 0; i < nearby.Count; i++)
                highest = Math.Max(highest, nearby[i].Stats.GetOrOne(CharacterStat.Level));

            var eligible = new List<Character>(nearby.Count);
            for (int i = 0; i < nearby.Count; i++)
            {
                int level = nearby[i].Stats.GetOrOne(CharacterStat.Level);
                if (TeamLevelEligibility.Current.IsTooLowForMember(highest, level)
                    || _killRewards.IsMajorPart(fought.Where(other => TeamLevelEligibility.Current.IsTooLowForMember(_killRewards.StandingOf(other).Level, level))))
                    tooLow?.Add(nearby[i]);
                else
                    eligible.Add(nearby[i]);
            }

            return eligible;
        }

        /// <summary>
        /// Killer first, then living teammates on this playfield within <see cref="TeamShareRange"/> of the victim, or
        /// anywhere on it when <paramref name="anyDistance"/> is set.
        /// </summary>
        List<Character> CollectNearbyTeamMembers(Playfield playfield, DynelRegistry registry, Character killer, bool anyDistance = false)
        {
            var recipients = new List<Character> { killer };
            TeamSnapshot? team = killer is Player player ? playfield.GetService<TeamService>()?.GetTeam(player) : null;
            if (team == null)
                return recipients;

            for (int i = 0; i < team.MemberIds.Count; i++)
            {
                int memberId = team.MemberIds[i];
                if (memberId == killer.Identity.Instance)
                    continue;
                if (!registry.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = memberId }, out Dynel? dynel)
                    || dynel is not Player mate || mate.IsDead)
                    continue;
                if (!anyDistance && Distance3D(mate) > TeamShareRange)
                    continue;

                recipients.Add(mate);
            }

            return recipients;
        }

        /// <summary>
        /// Alien kills (NPCFamily 220). Each team's (or solo player's) damage share is a fraction of the solo AXP,
        /// computed per recipient level, then split evenly with the nearby team like regular XP.
        /// </summary>
        void AwardAlienXp(Playfield playfield, IReadOnlyList<int> present)
        {
            if (IsPlayer || HasNoXpFeature || IsGuardNpc || Stats.GetOrZero(CharacterStat.NPCFamily) != AlienNpcFamily)
                return;

            int monsterLevel = Stats.GetOrOne(CharacterStat.Level);
            GameplayXp xpRules = playfield.GetService<GameplaySettings>()?.Xp ?? new GameplayXp();
            IGameData gameData = playfield.GetRequiredService<IGameData>();
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            // PlayfieldRules.json AlienXpPercent: this playfield's worth of the solo alien XP, before the damage share and
            // the team split.
            double playfieldPercent = PlayfieldRuleCatalog.Of(playfield).AlienXpPercent;
            AORebirth.Modules.Events.StatChangeSource victim = Modules.ModuleHooks.SourceOf(this);
            List<GroupShare> shares = _killRewards.DivideByGroup(
                AlienShareBasis,
                CollectPresentDamagers(registry),
                instance => AwardGroupOf(instance, playfield, registry));
            for (int i = 0; i < shares.Count; i++)
            {
                GroupShare share = shares[i];
                if (share.Amount <= 0 || !_killRewards.TryGetIdentity(share.LeadInstance, out Identity identity))
                    continue;
                if (!registry.TryGet(identity, out Dynel? dynel) || dynel is not Character killer)
                    continue;

                List<Character> recipients = CollectNearbyTeam(playfield, registry, killer);
                for (int r = 0; r < recipients.Count; r++)
                {
                    Character recipient = recipients[r];
                    using var kill = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Kill,
                        KillSource(victim, recipient, killer));
                    // Grey aliens pay nothing. Any other pays the recipient's cut of the formula, but at least the
                    // configured minimum, solo or in a team.
                    if (IsGreyFor(recipient, monsterLevel, gameData))
                        continue;
                    long solo = (long)(SoloAlienXp(recipient.Stats.GetOrOne(CharacterStat.Level), monsterLevel) * playfieldPercent / 100);
                    // NOTE: Gameplay.json xp.teamMemberPercent is a stand-in table, not live's team XP rule.
                    long amount = (long)(solo * share.Amount / AlienShareBasis * xpRules.MemberPercent(recipients.Count) / 100);
                    amount = Math.Max(amount, xpRules.AlienMinimumXp);
                    if (amount > 0 && recipient.IsPlayer)
                    {
                        recipient.AwardAlienXp((int)Math.Min(amount, int.MaxValue));
                        // Every player paid alien XP for the kill counts it; pets earn neither.
                        recipient.IncrementStat(CharacterStat.InvadersKilled);
                    }
                }
            }
        }

        /// <summary>
        /// Gameplay.json xp.sideBonusPercent plus the side's land control bonus (LandControl.json: per controller the
        /// side holds, capped).
        /// </summary>
        internal double SideXpBonusPercent
            => (Playfield?.GetService<GameplaySettings>()?.Xp.SideBonusPercent ?? 0)
                + (Playfield?.GetService<LandControl.LandControlService>()?.SideXpBonusPercent(Stats.GetOrZero(CharacterStat.Side, StatDetail.Base)) ?? 0);

        /// <summary>
        /// Regular XP times Gameplay.json xp.globalModifier, and xp.shadowlandsModifier on a Shadowlands playfield.
        /// Before the side bonus and the per-grant cap; mission callers include this in their durable reward projection.
        /// </summary>
        internal int ApplyXpRateModifier(int amount)
        {
            if (amount <= 0)
                return 0;
            if (Playfield is not { } playfield || playfield.GetService<GameplaySettings>()?.Xp is not GameplayXp xpRules)
                return amount;

            bool shadowlands = PlayfieldEntryFlags.ExpansionPlayfield(playfield.MetaData) == 1;
            double scaled = Math.Round(amount * xpRules.RateMultiplier(shadowlands), MidpointRounding.AwayFromZero);
            return (int)Math.Clamp(scaled, 0, int.MaxValue);
        }

        /// <summary>Regular XP only; mission callers include this in their durable reward projection.</summary>
        internal int ApplySideXpBonus(int amount)
            => amount <= 0 ? 0 : (int)Math.Clamp(amount + amount * SideXpBonusPercent / 100, 0, int.MaxValue);

        /// <summary>Kill and alien XP scaled by the XPModifier percentage, before the per-grant cap.</summary>
        int ApplyXpModifier(int amount)
        {
            long scaled = (long)amount * (100 + Stats.GetOrZero(CharacterStat.XPModifier)) / 100;
            return (int)Math.Clamp(scaled, 0, int.MaxValue);
        }

        /// <summary>SoloAxp = (1300 + PL) * (1 + (ML - PL) * 2.1 / ML), floored at 0.</summary>
        internal static int SoloAlienXp(int playerLevel, int monsterLevel)
        {
            if (monsterLevel <= 0)
                return 0;

            double baseAxp = 1300 + playerLevel;
            double solo = baseAxp * (1 + ((monsterLevel - playerLevel) * 2.1 / monsterLevel));
            return solo <= 0 ? 0 : (int)solo;
        }

        /// <summary>
        /// Adds alien XP. AlienXP is progress inside the current alien level; AlienNextXP is the
        /// AlienXp.json step to the next level. One grant is capped at xp.caps.killXp percent of that step. Levels up through
        /// the table while the progress covers it.
        /// </summary>
        public void AwardAlienXp(int amount)
        {
            if (amount <= 0 || !IsPlayer)
                return;

            IGameData? gameData = Playfield?.GetRequiredService<IGameData>();
            if (gameData == null)
                return;

            amount = ApplyXpModifier(amount);
            if (amount <= 0)
                return;

            int alienLevel = Stats.GetOrZero(CharacterStat.AlienLevel);

            // Like kill XP, one grant is capped at xp.caps.killXp percent of the current alien level's bar.
            if (gameData.TryGetAlienXpLevel(alienLevel + 1, out AlienXpLevelEntry current) && current.NextLevelXp > 0)
            {
                amount = (int)Math.Min(amount, GameplayXpCaps.Of(XpCaps.KillXp, current.NextLevelXp));
            }

            using var reason = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Kill);
            SettleAlienXp(gameData, (long)Stats.GetOrZero(CharacterStat.AlienXP) + amount);
        }

        /// <summary>
        /// Daily reward alien XP (item Hit [AlienXP, percent, 0, 0], Alien Daily Mission XP Reward 288545):
        /// <paramref name="percent"/> of the current alien level's bar, like <see cref="AwardLevelPercentXp"/>: not scaled
        /// by the XP modifier nor capped by xp.caps; what passes the next alien level carries into it.
        /// </summary>
        public void AwardAlienLevelPercentXp(int percent)
        {
            if (percent <= 0 || !IsPlayer || Playfield?.GetService<IGameData>() is not IGameData gameData
                || !gameData.TryGetAlienXpLevel(Stats.GetOrZero(CharacterStat.AlienLevel) + 1, out AlienXpLevelEntry current)
                || current.NextLevelXp <= 0)
                return;

            long amount = (long)current.NextLevelXp * percent / 100;
            using var reason = Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Daily);
            SettleAlienXp(gameData, Stats.GetOrZero(CharacterStat.AlienXP) + amount);
        }

        /// <summary>
        /// Takes alien levels while <paramref name="progress"/> covers the next step and the character level allows it
        /// (AlienXp.json MinLevel), then stores what is left. A bar held full by the level cap is settled again on a level
        /// up, so the alien level comes at once (level 14 at 9000/9000 reaching 15 becomes AI 3 without another kill).
        /// </summary>
        void SettleAlienXp(IGameData gameData, long progress)
        {
            int alienLevel = Stats.GetOrZero(CharacterStat.AlienLevel);
            int alienBefore = alienLevel;
            // A level-up resettle passes the stored bar unchanged; only an actual grant counts as gaining alien XP.
            bool gained = progress > Stats.GetOrZero(CharacterStat.AlienXP);
            int next = 0;
            int level = Stats.GetOrOne(CharacterStat.Level);
            while (gameData.TryGetAlienXpLevel(alienLevel + 1, out AlienXpLevelEntry step) && step.NextLevelXp > 0)
            {
                next = step.NextLevelXp;
                if (progress < next)
                    break;

                // An alien level above what the character level allows (AlienXp.json MinLevel) is not reached: the bar
                // stays full and the rest of the grant is lost.
                if (step.MinLevel > level)
                {
                    // Said on every alien XP gain while capped: "...but your level must be: %d to obtain it." (bug #188).
                    if (gained)
                        ClientFeedback.SendFormatted(this, ClientFeedback.AlienLevelNeedsLevel, step.MinLevel);
                    progress = next;
                    break;
                }

                progress -= next;
                alienLevel++;
                next = 0;
            }

            // Past the last table row the bar stays full.
            if (next == 0)
                progress = 0;

            Stats.Set(CharacterStat.AlienLevel, alienLevel, StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.AlienXP, (int)Math.Min(progress, int.MaxValue), StatDetail.Base, dirty: true);
            Stats.Set(CharacterStat.AlienNextXP, next, StatDetail.Base, dirty: true);
            GrantResetPoints(alienBefore, alienLevel, alien: true);
            FlushDirtyStats();
        }

        void AwardPvpTitle(IReadOnlyList<int> present)
        {
            if (!IsPlayer)
                return;

            _killRewards.Divide(ComputePvpTitlePool(), present, AwardCredit.Shared);
        }

        static int ComputePvpTitlePool() => 0;

        public bool TryGetLootWinner(out Identity identity)
            => _killRewards.TryGetLootWinner(out identity);

        /// <summary>Every player with damage on this character, and those of their team who are on its playfield, by character id.</summary>
        internal void CollectFighters(ISet<int> into)
        {
            DynelRegistry? registry = Playfield?.GetService<DynelRegistry>();
            foreach (int instance in _killRewards.GetDamagerInstances())
            {
                into.Add(instance);
                AddPresent(_killRewards.StandingOf(instance).Members);
                if (Playfield?.GetService<TeamService>()?.GetTeamOf(instance) is { } team)
                    AddPresent(team.MemberIds);
            }

            void AddPresent(IEnumerable<int> members)
            {
                foreach (int member in members)
                    if (registry?.TryGet(new Identity { Type = IdentityType.SimpleChar, Instance = member }, out Dynel? _) == true)
                        into.Add(member);
            }
        }

        /// <summary>Players did enough of the damage for this death to leave spoils (<see cref="KillRewardResolver.PlayersEarnedSpoils"/>).</summary>
        public bool PlayersEarnedSpoils() => !_spoilsForfeited && _killRewards.PlayersEarnedSpoils();

        bool _spoilsForfeited;

        /// <summary>
        /// The world killed this character, not a player (a Unicorn Laser Fence an alien walked into): its corpse carries
        /// no rolled loot, cash or credits, whatever the damage record says. Otherwise a death with no recorded damage
        /// keeps its spoils and its corpse is open to anyone, which would let players herd aliens through a fence for
        /// free loot. Cleared by <see cref="Revive"/>.
        /// </summary>
        public void ForfeitSpoils() => _spoilsForfeited = true;

        protected void ClearKillRewards()
            => _killRewards.Clear();

        void CompleteCorpseSwap()
        {
            if (!_corpseSwapPending)
                return;

            _corpseSwapPending = false;

            // The corpse (and its loot) is best effort: a failure there must not leave a dead body in the world that
            // nobody can fight, loot or see die, with its spawn point never told to respawn it.
            try
            {
                SpawnDeathCorpse();
            }
            catch (Exception exception)
            {
                LogUtil.ErrorException(exception, false, "Corpse spawn failed for {0}; finishing the death without it", Identity);
                Metrics.WatchdogFeed.PublishTickFailure(Playfield?.Identity.Instance ?? 0, exception);
            }

            ClearKillRewards();
            Died?.Invoke(this);
            RemoveFromWorldAfterDeath();
        }

        /// <summary>
        /// Hash-spawn and content NPCs despawn from <see cref="Died"/> listeners.
        /// Command-spawned and other listener-less NPCs still have to leave the world here.
        /// Mission NPCs override this so the dead body can linger for the accepted visual window.
        /// </summary>
        protected virtual void RemoveFromWorldAfterDeath()
        {
        }

        public void SetFightingTarget(Identity identity)
        {
            if (FightingTarget != identity)
            {
                if (_opponent != null)
                {
                    Character previous = _opponent;
                    _opponent = null;
                    previous.RemoveAttacker(this);
                }

                FightingTarget = identity;

                if (identity.Instance != 0)
                {
                    Character? next = ResolveFightingOpponent(identity);
                    if (next != null && !ReferenceEquals(next, this))
                    {
                        _opponent = next;
                        next.AddAttacker(this);
                    }
                }
            }

            // Ending a fight leaves the weapon clocks where they are: a recharge runs out on its own (TickIdleRecharge),
            // so stopping and restarting an attack never skips one. A player who calls the attack off also loses what the
            // attack bars had charged (CallOffAttack).
        }

        /// <summary>True while a living character has this one as its fighting target.</summary>
        public bool IsBeingFought
        {
            get
            {
                foreach (Character attacker in _attackers)
                {
                    if (!attacker.IsDead && attacker.FightingTarget == Identity)
                        return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Drops this character's fight links. Attackers are told to stop, including ones
        /// that are not ticking, so the opponent count cannot outlive the fight.
        /// </summary>
        public void LeaveCombat()
        {
            SetFightingTarget(Identity.None);
            if (_attackers.Count == 0)
                return;

            Character[] attackers = new Character[_attackers.Count];
            _attackers.CopyTo(attackers);
            foreach (Character attacker in attackers)
            {
                if (attacker.FightingTarget == Identity)
                    attacker.SetFightingTarget(Identity.None);
                else
                    RemoveAttacker(attacker);
            }
        }

        Character? ResolveFightingOpponent(Identity identity)
        {
            Playfield? playfield = Playfield;
            if (playfield == null || identity.Instance == 0)
                return null;

            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(identity, out Dynel? dynel))
                return null;

            return dynel as Character;
        }

        void AddAttacker(Character attacker)
        {
            if (!_attackers.Add(attacker))
                return;

            PublishOpponentCount();
        }

        void RemoveAttacker(Character attacker)
        {
            if (!_attackers.Remove(attacker))
                return;

            PublishOpponentCount();
        }

        void PublishOpponentCount()
        {
            _publishingOpponentCount = true;
            try
            {
                int count = _attackers.Count;
                Stats.Set(CharacterStat.NumberOfFightingOpponents, 0, StatDetail.Bonus);
                Stats.Set(CharacterStat.NumberOfFightingOpponents, count, StatDetail.Base, dirty: true);
            }
            finally
            {
                _publishingOpponentCount = false;
            }
        }

        protected virtual void SpawnDeathCorpse()
            => Playfield?.GetRequiredService<SpawnService>().SpawnCorpse(this);

        bool _keepingSneakForSpecial;

        /// <summary>
        /// <see cref="StartFighting"/> for a special attack request: a sneaker stays in sneak when the target has not
        /// noticed them, so an Aimed Shot or Sneak Attack can still come from stealth.
        /// </summary>
        public void StartFightingForSpecial(Identity target)
        {
            _keepingSneakForSpecial = true;
            try
            {
                StartFighting(target, 0);
            }
            finally
            {
                _keepingSneakForSpecial = false;
            }
        }

        /// <summary>
        /// Engage auto-attack: SpecialAttackWeapon first so observers have specials, then Attack.
        /// </summary>
        public virtual void StartFighting(Identity target, byte action)
        {
            if (this is Player player && player.IsPersistenceQuarantined)
                return;
            if (Playfield != null
                && Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel)
                && dynel is Character resolved
                && !CombatRules.CanAttack(this, resolved))
                return;

            Motor.StandUp();
            // Starting a fight gives a sneaker away. Only a special that starts it (StartFightingForSpecial) on a target
            // that has not noticed them keeps stealth: the Aimed Shot or Sneak Attack then leaves sneak when it fires.
            if (!_keepingSneakForSpecial
                || (Playfield != null
                    && Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? opponent)
                    && opponent is Character aware && SpecialAttacks.CanSee(aware, this)))
                BreakSneak();

            // The weapon clocks carry on: a repeated or retargeted Attack must not restart a recharge (the client keeps
            // its bars too, Gamecode.dll FUN_1006810e). Only calling the attack off empties a charging bar (CallOffAttack).
            SetFightingTarget(target);
            Cell?.Announce(BuildSpecialAttackWeaponMessage());
            Cell?.Announce(
                new AttackMessage
                {
                    Identity = Identity,
                    Target = target,
                    Action = action
                });

            // Being attacked gives a sneaker away from the moment the fight starts, before the first swing.
            if (Playfield != null
                && Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? attacked)
                && attacked is Character defender)
                defender.BreakSneak();
        }

        public virtual SpecialAttackWeaponMessage BuildSpecialAttackWeaponMessage()
        {
            SpecialAttackInfo[] specials = BuildSpecialAttacks();
            var message = new SpecialAttackWeaponMessage
            {
                Identity = Identity,
                Specials = specials,
                CloseCombatInitiative = Stats.GetOrZero(CharacterStat.MeleeInit),
                DistanceWeaponInitiative = Stats.GetOrZero(CharacterStat.RangedInit),
                PhysicalProwessInitiative = Stats.GetOrZero(CharacterStat.PhysicalInit),
                NanoProwessInitiative = Stats.GetOrZero(CharacterStat.NanoCInit),
                AggDef = Stats.GetOrZero(CharacterStat.AggDef)
            };

            // TEMP: SAW dump while specials are being wired.
            LogSpecialAttackWeapon(message);
            return message;
        }

        SpecialAttackInfo[] BuildSpecialAttacks()
        {
            var specials = new List<SpecialAttackInfo>();
            bool maat = false;
            bool brawl = false;
            bool dimach = false;

            // TEMP: SAW weapon scan.
            LogSaw(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "SAW scan character={0} player={1} weapons={2}",
                    Identity.Instance,
                    IsPlayer,
                    Weapons.Count));

            // NPC template weapons: emit live-shaped low/high/tag entries first so AttackInfo
            // Unknown6 can match SpecialAttackInfo.Unknown3. The swing bound to the visible hand weapon shows as that weapon
            // and is not listed; the rest go highest wire slot first (retail ICC Shuttle Guard SAW: HVJP, VQHW, KLGZ,
            // PQEA for wire slots 4..1, capture 2026-10-22T19:18Z).
            var npcWeapons = new List<KeyValuePair<WeaponSlot, CharacterWeapon>>(Weapons);
            npcWeapons.Sort((a, b) => (b.Value?.WireSlot ?? -1).CompareTo(a.Value?.WireSlot ?? -1));
            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> pair in npcWeapons)
            {
                CharacterWeapon? armed = pair.Value;
                Item? item = armed?.Item;
                if (armed == null || item == null || armed.WireSlot < 0 || armed.SawTag == 0 || armed.VisualHand != null)
                    continue;

                string tagName = string.IsNullOrEmpty(armed.SawTagName)
                    ? "SIW1"
                    : armed.SawTagName;
                specials.Add(
                    new SpecialAttackInfo
                    {
                        Unknown1 = item.LowId,
                        Unknown2 = item.HighId > 0 ? item.HighId : item.LowId,
                        Unknown3 = armed.SawTag,
                        Unknown4 = tagName
                    });
                LogSaw(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "SAW npc-weapon slot={0} wire={1} low={2} high={3} tag={4}({5})",
                        pair.Key,
                        armed.WireSlot,
                        item.LowId,
                        item.HighId,
                        tagName,
                        armed.SawTag));
            }

            // NPC SAW lists only monster weapons.
            if (!IsPlayer)
                return specials.ToArray();

            // Retail SAW advertises this character's own items (capture 2026-10-01, Keeper with low skills):
            // MAAT 43712/144745 fist pair, DIIT 211399/211400 Keeper Dimach, BRAW 70292/70293 tier-1 Brawl.
            Profession profession = (Profession)Stats.GetOrZero(CharacterStat.Profession);
            (int maLowId, int maHighId, _) =
                MartialArtsFistResolver.Resolve(profession, Stats.GetOrOne(CharacterStat.MartialArts));
            (int brawlLowId, int brawlHighId, _) =
                MartialArtsFistResolver.ResolveBrawl(Stats.GetOrZero(CharacterStat.Brawl));
            (int dimachLowId, int dimachHighId, _) =
                MartialArtsFistResolver.ResolveDimach(profession, Stats.GetOrZero(CharacterStat.Dimach));

            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> pair in Weapons)
            {
                Item? item = pair.Value?.Item;
                if (item == null)
                {
                    LogSaw(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "SAW weapon slot={0} item=null",
                            pair.Key));
                    continue;
                }

                bool martialArtsItem = item.IsMaCombinedWeapon() || (pair.Value?.IsSyntheticFist == true);
                int can = item.GetStat(CharacterStat.Can);
                LogSaw(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "SAW weapon slot={0} name={1} low={2} high={3} ql={4} can=0x{5:X} specials={6} ma={7} synthetic={8}",
                        pair.Key,
                        item.Name,
                        item.LowId,
                        item.HighId,
                        item.Quality,
                        can,
                        FormatSpecialCanFlags((CanFlags)(uint)can),
                        martialArtsItem,
                        pair.Value?.IsSyntheticFist == true));

                if (!maat && martialArtsItem)
                {
                    specials.Add(
                        CreateSpecialAttack(
                            maLowId,
                            maHighId,
                            CharacterStat.MartialArts,
                            "MAAT"));
                    maat = true;
                }

                // Live order is MAAT, DIIT, BRAW (capture 2026-10-05T13:27:56Z, two combined-MA weapons: exactly those
                // three entries and no per-weapon ones).
                if (!dimach && (martialArtsItem || item.Can(CanFlags.Dimach)))
                {
                    specials.Add(
                        CreateSpecialAttack(
                            dimachLowId,
                            dimachHighId,
                            CharacterStat.Dimach,
                            "DIIT"));
                    dimach = true;
                }

                if (!brawl && (martialArtsItem || item.Can(CanFlags.Brawl)))
                {
                    specials.Add(
                        CreateSpecialAttack(
                            brawlLowId,
                            brawlHighId,
                            CharacterStat.Brawl,
                            "BRAW"));
                    brawl = true;
                }
            }

            // Capture 20260724-001643 / ZoneEngine AttackMessageHandler: players always advertise
            // MAAT/BRAW/DIIT on combat start. Synthetic fists often lack MartialArts>0 in catalog.
            if (IsPlayer)
            {
                if (!maat)
                {
                    specials.Add(
                        CreateSpecialAttack(
                            maLowId,
                            maHighId,
                            CharacterStat.MartialArts,
                            "MAAT"));
                }

                if (!dimach)
                {
                    specials.Add(
                        CreateSpecialAttack(
                            dimachLowId,
                            dimachHighId,
                            CharacterStat.Dimach,
                            "DIIT"));
                }

                if (!brawl)
                {
                    specials.Add(
                        CreateSpecialAttack(
                            brawlLowId,
                            brawlHighId,
                            CharacterStat.Brawl,
                            "BRAW"));
                }
            }

            return specials.ToArray();
        }

        void LogSpecialAttackWeapon(SpecialAttackWeaponMessage message)
        {
            SpecialAttackInfo[] specials = message.Specials ?? [];
            var names = new StringBuilder();
            for (int i = 0; i < specials.Length; i++)
            {
                if (i > 0)
                    names.Append(',');

                SpecialAttackInfo special = specials[i];
                names.Append(special.Unknown4);
                names.Append('(');
                names.Append(special.Unknown1);
                names.Append('/');
                names.Append(special.Unknown2);
                names.Append('/');
                names.Append(special.Unknown3);
                names.Append(')');
            }

            LogSaw(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "SAW send character={0} count={1} specials=[{2}] closeCombatInitiative={3} distanceWeaponInitiative={4} physicalProwessInitiative={5} nanoProwessInitiative={6} aggDef={7}",
                    Identity.Instance,
                    specials.Length,
                    names.ToString(),
                    message.CloseCombatInitiative,
                    message.DistanceWeaponInitiative,
                    message.PhysicalProwessInitiative,
                    message.NanoProwessInitiative,
                    message.AggDef));
        }

        static string FormatSpecialCanFlags(CanFlags flags)
        {
            var names = new List<string>(8);
            if ((flags & CanFlags.FlingShot) != 0)
                names.Add("FlingShot");
            if ((flags & CanFlags.Burst) != 0)
                names.Add("Burst");
            if ((flags & CanFlags.FullAuto) != 0)
                names.Add("FullAuto");
            if ((flags & CanFlags.AimedShot) != 0)
                names.Add("AimedShot");
            if ((flags & CanFlags.FastAttack) != 0)
                names.Add("FastAttack");
            if ((flags & CanFlags.Brawl) != 0)
                names.Add("Brawl");
            if ((flags & CanFlags.Dimach) != 0)
                names.Add("Dimach");
            if ((flags & CanFlags.SneakAttack) != 0)
                names.Add("SneakAttack");
            return names.Count == 0 ? "none" : string.Join("|", names);
        }

        void LogSaw(string message)
        {
            if (this is Player player)
                player.Logger.Info(message);
            else
                LogUtil.Debug(DebugInfoDetail.Engine, message);
        }

        static SpecialAttackInfo CreateSpecialAttack(int lowId, int highId, CharacterStat skill, string name)
        {
            return new SpecialAttackInfo
            {
                Unknown1 = lowId,
                Unknown2 = highId,
                Unknown3 = (int)skill,
                Unknown4 = name
            };
        }

        /// <summary>
        /// Spends one round for this swing and returns the rounds left for the AttackInfo ammo field; null when the
        /// weapon keeps no clip (the ammo field then comes from <see cref="AttackInfoRules.ResolveAmmoCount"/>).
        /// </summary>
        protected virtual int? ConsumeRound(CharacterWeapon weapon) => null;

        /// <summary>False when <paramref name="weapon"/> has no round to fire this swing (an empty or reloading clip).</summary>
        protected virtual bool HasRound(CharacterWeapon weapon) => true;

        /// <summary>Runs once a swing has been shown, hit or miss (a player's clip that ran dry reloads here).</summary>
        protected virtual void OnSwingShown(CharacterWeapon weapon)
        {
        }

        public void SetWeapon(WeaponSlot slot, CharacterWeapon weapon)
        {
            if (slot == WeaponSlot.None || weapon == null)
                return;

            if (Weapons.TryGetValue(slot, out CharacterWeapon? existing) && existing != null
                && _weaponAttackHandlers.TryGetValue(slot, out Action? existingHandler))
            {
                existing.Attacked -= existingHandler;
                _weaponAttackHandlers.Remove(slot);
            }

            weapon.Wielder = this;
            weapon.LogicalSlot = slot;
            CharacterWeapon armed = weapon;
            Action handler = () => ProcessWeaponSwing(armed);
            _weaponAttackHandlers[slot] = handler;
            Weapons[slot] = weapon;
            weapon.Attacked += handler;
            weapon.RefreshEffectiveSpeeds();
        }

        public void ClearWeapons()
        {
            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> pair in Weapons)
            {
                if (pair.Value == null)
                    continue;

                if (_weaponAttackHandlers.TryGetValue(pair.Key, out Action? handler))
                    pair.Value.Attacked -= handler;

                pair.Value.Wielder = null;
                pair.Value.Item = null;
            }

            _weaponAttackHandlers.Clear();
            Weapons.Clear();
        }

        /// <summary>
        /// Leaves sneak when the character is sneaking, and tells everyone near (StopSneaking). Something that gives a
        /// sneaker away calls it: starting a fight on a target that notices them, a swing, an aimed shot or sneak
        /// attack, or casting a nano.
        /// </summary>
        public void BreakSneak()
        {
            if (Motor.State != MovementState.Sneak)
                return;

            // The motor announces StopSneaking once the mode has left sneak.
            Motor.ApplyAction(MovementAction.LeaveSneak);
        }

        /// <summary>Seconds Concealment stays locked after a player leaves sneak, however it ended.</summary>
        public const int SneakExitLockSeconds = 10;

        /// <summary>
        /// The motor calls it whenever the mode leaves sneak, whatever took it out (a stop request, a walk/run toggle,
        /// a sit, a fight, flight, water). Everyone near is told (StopSneaking), and a player's Concealment locks for
        /// <see cref="SneakExitLockSeconds"/>: their client shows the lock on its sneak button (SpecialUsed) and
        /// StartSneak is refused until it runs out. When the sneaker's own move left sneak
        /// (<paramref name="clientSwitched"/>) its client has already switched, and retail sends it only SpecialUsed:
        /// a StopSneaking after a sit left the sneak effect on the seated character (bug #962).
        /// </summary>
        internal void OnLeftSneak(bool clientSwitched = false)
        {
            if (clientSwitched)
                Cell?.Announce(StopSneakingMessage(), exclude: this);
            else
                AnnounceStopSneaking();
            if (this is not Player player)
                return;

            int statId = (int)CharacterStat.Concealment;
            int locked = LockSkill(statId, SneakExitLockSeconds, DateTime.UtcNow);
            player.ShowSkillLock(statId, SneakExitLockSeconds, locked);
        }

        /// <summary>Tells everyone near, the sneaker's own client included, that sneak ended (StopSneaking).</summary>
        internal void AnnounceStopSneaking() => Cell?.Announce(StopSneakingMessage());

        CharacterActionMessage StopSneakingMessage() => new()
        {
            Identity = Identity,
            Action = CharacterActionType.StopSneaking,
            Target = Identity.None
        };

        public void ResetAllWeaponAttacks()
        {
            foreach (CharacterWeapon weapon in Weapons.Values)
                weapon?.ResetAttack();
        }

        public override void Tick(double deltaTime)
        {
            if (_corpseSwapPending)
            {
                _corpseSwapRemainingSeconds -= deltaTime;
                if (_corpseSwapRemainingSeconds <= 0.0)
                {
                    CompleteCorpseSwap();
                    // NPC death listeners despawn this dynel; skip further tick work.
                    if (Playfield == null)
                        return;
                }
            }

            int instance = Identity.Instance;
            TickStallWatch.Stage("char.motor", instance);
            TickFear();
            Motor.Tick(deltaTime);
            TickStallWatch.Stage("char.combat", instance);
            Character? fightTarget = FightingTarget.Instance != 0 ? TryResolveFightingTarget() : null;
            Motor.TickFightFacing(deltaTime, fightTarget, IsCastingNano);
            if (fightTarget != null)
                TickCombat(deltaTime);
            else
                TickIdleRecharge(deltaTime);
            TickQueuedSpecials();
            if (Playfield == null)
                return;
            TickStallWatch.Stage("char.regen", instance);
            if (!IsDead && UsesPassiveRegen)
                TickPassiveRegen(deltaTime);
            TickStallWatch.Stage("char.nanos", instance);
            NanoRuntime.Tick(this, DateTime.UtcNow);
            TickStallWatch.Stage("char.specials", instance);
            TickSpecialsAvailable(DateTime.UtcNow);
            TickStallWatch.Stage("char.effects", instance);
            TickTimedEffects(DateTime.UtcNow);
            SyncCharState();
            TickStallWatch.Stage("dynel.flush", instance);
            base.Tick(deltaTime);

            // After this tick's flush, so observers end the tick on the full values (the flush carries only the bases).
            SyncObserverVitals();
        }

        /// <summary>
        /// What the characters observing this one hold for its MaxHealth and MaxNanoEnergy: the full value the observer
        /// sync last announced, or the base a later flush sent them. -1 until either has happened.
        /// </summary>
        int _observerMaxHealth = -1;
        int _observerMaxNano = -1;

        /// <summary>
        /// The full Health the observer sync last announced while Health carried a bonus; -1 while observers hold the
        /// value the flush sent (with no bonus that is already the full value, and the sync leaves Health alone).
        /// </summary>
        int _observerHealth = -1;

        protected override void OnStatsFlushed(GameTuple<Stat, int>[] flushed)
        {
            foreach (GameTuple<Stat, int> stat in flushed)
            {
                switch ((CharacterStat)stat.Value1)
                {
                    case CharacterStat.MaxHealth: _observerMaxHealth = (int)stat.Value2; break;
                    case CharacterStat.MaxNanoEnergy: _observerMaxNano = (int)stat.Value2; break;
                    case CharacterStat.Health: _observerHealth = -1; break;
                }
            }
        }

        /// <summary>
        /// Keeps observers' health and nano bars for this character (target, team, raid windows, nameplate) current:
        /// whenever what they hold differs from the full value, with gear and buff bonuses, announces the full
        /// MaxHealth (1) and MaxNanoEnergy (221), and Health (27) when it carries a bonus, to everyone who has it
        /// spawned. Observers show a stat as last sent, while the dirty flush sends only the base (and only when the base
        /// changes; an NPC's max from its template is never dirty at all), so after a flush that carried one of these, or
        /// a buff, debuff or item change on it, observers would otherwise keep a base or stale value. Never sent to the
        /// character itself, whose client derives its own full values from the base. CurrentNano carries no bonus: the
        /// dirty flush already sends its full value.
        /// </summary>
        internal void SyncObserverVitals()
        {
            int maxHealth = Math.Max(0, Stats.GetOrZero(CharacterStat.MaxHealth));
            int maxNano = Math.Max(0, Stats.GetOrZero(CharacterStat.MaxNanoEnergy));
            bool healthHasBonus = Stats.GetOrZero(CharacterStat.Health, StatDetail.Bonus) != 0;
            int health = Math.Max(0, Stats.GetOrZero(CharacterStat.Health));
            bool sendMaxHealth = maxHealth != _observerMaxHealth;
            bool sendMaxNano = maxNano != _observerMaxNano;
            bool sendHealth = (healthHasBonus || _observerHealth >= 0) && health != _observerHealth;
            if (!(sendMaxHealth || sendMaxNano || sendHealth)
                || Playfield?.GetService<PlayfieldLocality>() is not { } locality)
                return;

            var stats = new GameTuple<Stat, int>[(sendMaxHealth ? 1 : 0) + (sendMaxNano ? 1 : 0) + (sendHealth ? 1 : 0)];
            int index = 0;
            if (sendMaxHealth)
                stats[index++] = new((Stat)CharacterStat.MaxHealth, maxHealth);
            if (sendHealth)
                stats[index++] = new((Stat)CharacterStat.Health, health);
            if (sendMaxNano)
                stats[index] = new((Stat)CharacterStat.MaxNanoEnergy, maxNano);

            locality.Announce(this, Network.StatMessages.For(Identity, stats));
            _observerMaxHealth = maxHealth;
            _observerMaxNano = maxNano;
            if (sendHealth)
                _observerHealth = healthHasBonus ? health : -1;
        }

        /// <summary>
        /// This character's CurrentNano (214) and full MaxNanoEnergy (221) for a client it has just been spawned on:
        /// the spawn carries no nano, and only later changes reach the client. Null when it has no nano pool.
        /// </summary>
        public StatMessage? BuildObserverNanoMessage()
        {
            int maxNano = Math.Max(0, Stats.GetOrZero(CharacterStat.MaxNanoEnergy));
            if (maxNano == 0)
                return null;

            int nano = Math.Max(0, Stats.GetOrZero(CharacterStat.CurrentNano));
            return new StatMessage
            {
                Identity = Identity,
                Stats =
                {
                    Network.StatMessages.Pair(CharacterStat.CurrentNano, nano),
                    Network.StatMessages.Pair(CharacterStat.MaxNanoEnergy, maxNano)
                }
            };
        }

        void TickPassiveRegen(double deltaTime)
        {
            if (deltaTime <= 0)
                return;

            int breed = Stats.GetOrZero(CharacterStat.Breed);
            bool sitting = Stats.GetOrZero(CharacterStat.CurrentMovementMode) == (int)MovementState.Sit;

            // A monster (not a pet) gets no natural health regen while it is attacking: its HealDelta is MaxHealth/120,
            // which at the 2 s floor of a high-Stamina mob outheals a team. Being attacked does not stop the regen. The
            // tick starts over when the monster stops attacking. One that holds its fight (NpcFeature.HoldsFight) gets none
            // until that fight is over, attacking or not.
            if (IsAttackingMonster || this is NpcCharacter { Brain.IsHoldingFight: true })
            {
                _healRegenElapsed = 0;
            }
            else
            {
                // Sitting: 1.5x the Body Development bonus and a one second shorter health tick.
                TickOneRegen(
                    ref _healRegenElapsed,
                    deltaTime,
                    PassiveRegenCalculator.ComputeHealthDelta(
                        breed,
                        Stats.GetOrZero(CharacterStat.BodyDevelopment),
                        Stats.GetOrZero(CharacterStat.HealDelta),
                        sitting),
                    IsRestingPet
                        ? PetRestHealIntervalSeconds
                        : MonsterHealIntervalSeconds is > 0 and var monsterInterval
                            ? monsterInterval
                            : PassiveRegenCalculator.ComputeHealthIntervalSeconds(
                                Stats.GetOrZero(CharacterStat.Stamina),
                                sitting),
                    CharacterStat.Health,
                    CharacterStat.MaxHealth);
            }

            // Sitting: 1.5x the Nano Pool bonus; the nano tick keeps its standing rate.
            TickOneRegen(
                ref _nanoRegenElapsed,
                deltaTime,
                PassiveRegenCalculator.ComputeNanoDelta(
                    breed,
                    Stats.GetOrZero(CharacterStat.NanoPool),
                    Stats.GetOrZero(CharacterStat.NanoDelta),
                    sitting),
                PassiveRegenCalculator.ComputeNanoIntervalSeconds(
                    Stats.GetOrZero(CharacterStat.Psychic)),
                CharacterStat.CurrentNano,
                CharacterStat.MaxNanoEnergy);
        }

        /// <summary>Seconds between health ticks for a pet that is not attacking.</summary>
        const double PetRestHealIntervalSeconds = 1;

        /// <summary>
        /// A monster's own seconds between health ticks: its template's HealInterval (1 on 15115 of the NpcTemplates.json
        /// templates, beside a HealDelta of MaxHealth/120). The players' Stamina interval (29 s under 30 Stamina) left a
        /// calmed or wounded monster healing a 120th of its health every half minute, so it never seemed to regenerate
        /// (bug #829). 0 for players and for an NPC whose template names none, which keep the Stamina interval.
        /// </summary>
        int MonsterHealIntervalSeconds
            => this is NpcCharacter { PetOwner: null } ? Math.Max(0, Stats.GetOrZero(CharacterStat.HealInterval)) : 0;

        /// <summary>
        /// Attacking something (a fighting target) or being attacked (on someone's attacker list). A pacified character
        /// (a Calm running in its NCU) has no fight of its own, whatever target it still remembers: it is in combat only
        /// while someone is fighting it.
        /// </summary>
        public bool IsInCombat => !IsDead && ((FightingTarget.Instance != 0 && !IsPacified) || _attackers.Count > 0);

        /// <summary>A pet heals every second while it has no fighting target, even if something is attacking it.</summary>
        bool IsRestingPet => this is NpcCharacter { PetOwner: not null } && FightingTarget.Instance == 0;

        /// <summary>
        /// A monster (an NPC that is no one's pet) with a fight of its own, chasing its target included. One that is only
        /// being attacked is not, nor is a calmed one, whatever target it still remembers (bug #539).
        /// </summary>
        bool IsAttackingMonster => this is NpcCharacter { PetOwner: null } && FightingTarget.Instance != 0 && !IsPacified;

        void TickOneRegen(
            ref double elapsed,
            double deltaTime,
            int delta,
            double interval,
            CharacterStat currentStat,
            CharacterStat maxStat)
        {
            if (delta <= 0 || interval <= 0)
            {
                elapsed = 0;
                return;
            }

            int current = Math.Max(0, Stats.GetOrZero(currentStat));
            int max = Math.Max(0, Stats.GetOrZero(maxStat));
            if (current >= max)
            {
                elapsed = 0;
                return;
            }

            elapsed += deltaTime;
            if (elapsed < interval)
                return;

            elapsed = 0;
            int next = Math.Min(current + delta, max);
            if (next == current)
                return;

            Stats.Set(currentStat, next, StatDetail.Base, dirty: true);
        }

        protected virtual void TickCombat(double deltaTime) => TickWeapons(deltaTime);

        /// <summary>
        /// Out of a fight only recharges run: a bar that swung finishes recharging, and an attack bar waits (it charges
        /// only against a target). A nano cast pauses it, as in a fight. So does a calm: a pacified character's weapon
        /// clocks stop where they were, or every recharge would finish under the calm and its weapons would swing back
        /// to back when the calm breaks (bug #512).
        /// </summary>
        void TickIdleRecharge(double deltaTime)
        {
            if (IsCastingNano || IsStunned || IsFeared || IsPacified)
                return;

            foreach (CharacterWeapon weapon in Weapons.Values)
            {
                if (weapon != null && weapon.State == WeaponState.Recharging)
                    weapon.Tick(deltaTime);
            }

            TickOwedRecharge(deltaTime);
        }

        /// <summary>Runs whenever recharging weapons do, for recharge no armed weapon carries (a player's emptied hand).</summary>
        protected virtual void TickOwedRecharge(double deltaTime)
        {
        }

        void TickWeapons(double deltaTime)
        {
            // A nano cast, a stun or fear pauses both the swing and the recharge; they resume where they were. So does a calm
            // that left the fighting target in place until the next think (a calm without NpcWipeHateList, bug #512).
            if (IsCastingNano || IsStunned || IsFeared || IsPacified)
                return;

            // Full bars waiting on range or LOS still Tick so they swing the moment they can.
            bool waiting = false;
            foreach (CharacterWeapon weapon in Weapons.Values)
            {
                if (weapon == null || !weapon.IsFullyCharged)
                    continue;
                if (weapon.Tick(deltaTime))
                    return;
                waiting = true;
            }

            // While a full bar waits, only a weapon that could land a hit now may charge. Out of range on every weapon,
            // the bars would otherwise all fill and land back to back as one walks in; a weapon in range (a gun while the
            // fist is out of reach) must still cycle. The client charges one bar at a time and holds recharges while one
            // charges (Gamecode.dll FUN_1003d4bd). Retail's server does the same for a monster's weapons: in a retail
            // Beast capture (2026-12-11, 258 swings) its five monster weapons swing strictly in turn, one attack phase
            // apart (1.05 s at full initiative, 1.28 s once drained to 1511), never two at once, and after the fifth the
            // next swing waits the attack phase plus the 1 s recharge; each weapon comes round every 5 attack phases + 1 s.
            CharacterWeapon? charging = null;
            foreach (CharacterWeapon weapon in Weapons.Values)
            {
                if (weapon != null
                    && weapon.State == WeaponState.Attacking
                    && !weapon.IsFullyCharged
                    && (!waiting || weapon.CanHitNow()))
                {
                    charging = weapon;
                    break;
                }
            }

            if (charging != null)
            {
                charging.Tick(deltaTime);
                return;
            }

            foreach (CharacterWeapon weapon in Weapons.Values)
            {
                if (weapon != null && weapon.State == WeaponState.Recharging)
                    weapon.Tick(deltaTime);
            }

            TickOwedRecharge(deltaTime);
        }

        void ProcessWeaponSwing(CharacterWeapon characterWeapon)
        {
            Character? target = TryResolveFightingTarget();
            if (target == null)
                return;

            // A target already on its way out takes nothing (ApplyDamage), so no hit is shown to it either. EXPLOIT guard:
            // one on its way out itself cannot be hurt, so it hits nobody.
            if (!CombatRules.CanAttack(this, target) || target.IsLeavingPlayfield || IsLeavingPlayfield)
                return;

            if (!Movement.Net.LagCompensation.Reaches(this, target, characterWeapon.GetAttackRange(), out _))
                return;

            Item? weapon = characterWeapon.Item;

            if (!HasRound(characterWeapon))
                return;

            DamageCalculator.DamageResult result = DamageCalculator.CalculateFromWeapon(
                this,
                target,
                characterWeapon.DamageItem,
                heldWeapon: characterWeapon.VisualHand);
            int attackInfoSlot = AttackInfoRules.ResolveWeaponSlot(
                characterWeapon,
                characterWeapon.LogicalSlot,
                weapon,
                IsPlayer);
            // A swing gives a sneaker away, hit or miss: the one swinging and the one swung at.
            BreakSneak();
            target.BreakSneak();
            // Every swing spends a round from a clip that tracks one, hit or miss.
            int? roundsLeft = ConsumeRound(characterWeapon);
            // An evading NPC is untouchable on its way home: every swing is a miss.
            if (!result.IsHit || target.IsEvading)
            {
                if (result.NoDamage)
                    return;

                Cell?.Announce(
                    new MissedAttackInfoMessage
                    {
                        Identity = Identity,
                        // Live player misses carry N3 Unknown 1 (capture 2026-10-05T13:34:41Z, slots 0/8/6).
                        Unknown = (byte)(IsPlayer ? 1 : 0),
                        Unknown1 = -1,
                        Unknown2 = attackInfoSlot,
                        Attacker = Identity,
                        Defender = target.Identity,
                        Unknown3 = 0
                    });
                Modules.ModuleHooks.CombatResolved(this, target, AutoAttackSource, 0,
                    target.IsEvading ? AORebirth.Modules.Events.CombatResult.Evaded : AORebirth.Modules.Events.CombatResult.Miss,
                    0, 0);
                Modules.ModuleHooks.HealthMissed(this, target, HealthSource.Weapon, WeaponSourceId(weapon),
                    target.IsEvading ? HealthResult.Evaded : HealthResult.Missed, attackInfoSlot);
                OnSwingShown(characterWeapon);
                return;
            }

            // A monster weapon without damage is no hit: nothing is shown, broken or spent, only its own OnHit runs.
            // Retail's Ankari (captures 2026-11-23 and 2026-11-25) land nano 254847 on the player and send no
            // AttackInfo and no miss for the swing (bug #746).
            if (result.NoDamage)
            {
                RunWeaponOnHit(target, characterWeapon);
                return;
            }

            // Break first so a broken pacify lets this strike's threat stick.
            target.RollBuffBreaks(BuffBreakCause.Attack, this);

            // The hit is announced before the damage lands: a killing hit runs the target's death (stop fight,
            // death action) inside ApplyDamage, and a client that already saw the death drops the AttackInfo,
            // so its damage line never showed.
            // The target's reflect takes its share off before the hit is shown. Reflect and damage shield are announced
            // ahead of the AttackInfo, as live does, and taken off this attacker once the hit has landed.
            int damageType = DamageCalculator.ResolveDamageType(this, characterWeapon.DamageTypeItem);
            // An attack shield charge (Keeper Ward) takes the whole hit: nothing is reflected, absorbed in layers or
            // dealt, and the hit procs nothing. Each side gets its feedback line (110/25272340 to the attacker,
            // 110/236786603 with the charges left to the shielded character).
            if (target.TryConsumeAttackShield(out int shieldsLeft))
            {
                ClientFeedback.Send(this, ClientFeedback.AttackBlockedByAttackShield);
                ClientFeedback.SendFormatted(target, ClientFeedback.AttackShieldBlocked, shieldsLeft);
                Modules.ModuleHooks.CombatResolved(this, target, AutoAttackSource, 0,
                    AORebirth.Modules.Events.CombatResult.Hit, 0, damageType);
                Modules.ModuleHooks.HealthMissed(this, target, HealthSource.Weapon, WeaponSourceId(weapon), HealthResult.Blocked,
                    attackInfoSlot, damageType);
                OnSwingShown(characterWeapon);
                return;
            }

            int damage = DamageReturn.Resolve(this, target, ScaleOutgoingDamage(target, result.Damage), damageType, shield: true,
                out DamageReturn.Returned returned);
            DamageReturn.Announce(this, target, returned);
            // The target's absorb layer and the PvP hit cap take theirs before the hit is shown: the shown number is
            // the damage taken.
            damage = target.TakeOffShields(this, damage, damageType, out int absorbed);
            damage = target.DivertToPets(this, damage, new Modules.HealthHit(HealthSource.Weapon, WeaponSourceId(weapon), 0, damageType, HealthResult.Hit));
            bool killingHit = damage >= Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
            Cell?.Announce(
                new AttackInfoMessage
                {
                    Identity = Identity,
                    Target = target.Identity,
                    Amount = damage,
                    AmmoCount = roundsLeft ?? AttackInfoRules.ResolveAmmoCount(characterWeapon, weapon, IsPlayer),
                    WeaponSlot = attackInfoSlot,
                    Unk1 = killingHit ? 4 : 0,
                    HitType = (LostEden.Protocol.GameData.HitType)(int)result.HitType,
                    WeaponInstance = AttackInfoRules.ResolveWeaponInstance(characterWeapon, weapon, IsPlayer)
                });
            // Weapon/unarmed auto-attacks stay AttackInfo-only. HealthDamage is for Hit/nano/status.

            Modules.ModuleHooks.CombatResolved(this, target, AutoAttackSource, 0,
                result.HitType == HitType.Critical ? AORebirth.Modules.Events.CombatResult.Critical : AORebirth.Modules.Events.CombatResult.Hit,
                damage, damageType);
            target.ApplyDamage(this, damage, result.HitType, returnedHit: false, new Modules.HealthHit(HealthSource.Weapon,
                WeaponSourceId(weapon), attackInfoSlot, damageType, ResultOf(result.HitType), absorbed, returned.TurnedAway));
            RunWeaponOnHit(target, characterWeapon);
            Nanos.ProcRules.OnWeaponHit(this, target, weapon, characterWeapon.VisualHand);
            DamageReturn.Apply(this, target, returned);
            OnSwingShown(characterWeapon);
        }

        /// <summary>The OnHit functions of the weapon behind a connecting swing.</summary>
        void RunWeaponOnHit(Character target, CharacterWeapon characterWeapon)
        {
            Item? weapon = characterWeapon.Item;
            if (weapon != null && !target.IsDead)
                ApplyOnHitProcs(target, weapon);
            // The weapon in a monster's hand procs on the swing shown as it, beside the monster weapon's own proc.
            if (characterWeapon.VisualHand is Item held && !target.IsDead && !IsDead)
                ApplyOnHitProcs(target, held);
        }

        /// <summary>A weapon as a health event names it (module API 1.26): its low item id, 0 unarmed.</summary>
        static int WeaponSourceId(Item? weapon) => weapon?.LowId ?? 0;

        internal static HealthResult ResultOf(HitType hitType) => hitType switch
        {
            HitType.Critical => HealthResult.Critical,
            HitType.Glancing => HealthResult.Glancing,
            _ => HealthResult.Hit
        };

        /// <summary>A pet's swing is reported as a pet's (module API 1.6).</summary>
        AORebirth.Modules.Events.CombatSource AutoAttackSource
            => this is NpcCharacter { PetOwner: not null }
                ? AORebirth.Modules.Events.CombatSource.Pet
                : AORebirth.Modules.Events.CombatSource.AutoAttack;

        /// <summary>
        /// Runs the weapon's OnHit functions after a connecting swing. Item 205012's
        /// OnHit is CastChance: a percent chance to land a nano on the recipient. A nano whose every function names the
        /// User or Wearer is the attacker's own, whatever the CastChance names (Glory, bug #773).
        /// </summary>
        internal void ApplyOnHitProcs(Character target, Item weapon)
        {
            if (!weapon.SpellList.ContainsKey(EventType.OnHit))
                return;

            Playfield? playfield = Playfield;
            if (playfield == null)
                return;

            IItemBuilder? items = playfield.GetService<IItemBuilder>();
            IInventoryRepository? inventory = playfield.GetService<IInventoryRepository>();
            if (items == null || inventory == null)
                return;

            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Begin(HealthSource.Proc, weapon.LowId);
            weapon.Definition.ExecuteSpells(
                EventType.OnHit,
                target,
                inventory,
                items,
                criteria: new SpellCriteria { WeaponProc = true },
                source: this);
        }

        /// <summary>
        /// Damage this character deals to <paramref name="target"/> after the PvP rules (Gameplay.json pvp.damagePercent:
        /// a player hitting a player, itself included). Applied before the hit is announced, so the shown number is the
        /// damage taken.
        /// </summary>
        public int ScaleOutgoingDamage(Character target, int damage)
            => Playfield?.GetService<Configuration.GameplaySettings>()?.Pvp.ScaleDamage(this, target, damage) ?? damage;

        /// <summary>
        /// Applies hit-point damage. A hit with a damage type goes through <see cref="TakeOffShields"/> first. Returns
        /// true when this hit killed the character.
        /// </summary>
        /// <param name="returnedHit">Reflect or shield damage sent back by <paramref name="attacker"/>.</param>
        public bool ApplyDamage(Character attacker, int damage, HitType hitType, bool returnedHit = false)
            => ApplyDamage(attacker, damage, hitType, returnedHit, Modules.HealthHit.Unknown(ResultOf(hitType)));

        /// <param name="hit">What it was, for the module event (module API 1.26).</param>
        internal bool ApplyDamage(Character attacker, int damage, HitType hitType, bool returnedHit, in Modules.HealthHit hit)
        {
            if (_deathNotified || IsEvading || IsLeavingPlayfield)
                return false;

            // Same-character hits are item and status effects. Cross-character damage is an attack.
            bool returnedToControlled = returnedHit && CombatRules.ReturnsMindControlledHit(attacker, this);
            if (!ReferenceEquals(attacker, this) && !returnedToControlled && !CombatRules.CanAttack(attacker, this))
                return false;

            // Reflect and the absorb layers took it all.
            if (damage <= 0)
            {
                Modules.ModuleHooks.HealthTaken(attacker, this, hit, removed: 0, over: 0, nanoShield: 0,
                    Math.Max(0, Stats.GetOrZero(CharacterStat.Health)), killed: false);
                return false;
            }

            // A hit struck under mind control belongs to whoever controls the striker: no credit for the player.
            Player? controlled = returnedToControlled ? (Player)this : CombatRules.MindControlledStriker(attacker, this);

            int nanoShield = AbsorbIntoNano(damage);
            damage -= nanoShield;
            if (damage <= 0)
            {
                Modules.ModuleHooks.HealthTaken(attacker, this, hit, removed: 0, over: 0, nanoShield,
                    Math.Max(0, Stats.GetOrZero(CharacterStat.Health)), killed: false);
                return false;
            }

            int previousHealth = Math.Max(0, Stats.GetOrZero(CharacterStat.Health));
            int newHealth = Math.Max(0, previousHealth - damage);
            int hpRemoved = previousHealth - newHealth;
            // A player's pet earns its owner the credit for the damage it does. Damage an NPC does to an NPC (a guard,
            // an NPC that hates this one) is recorded too: it earns nothing, but it is part of the total, so a player who
            // only tagged the NPC gets only the share they dealt.
            Character credited = attacker is NpcCharacter { PetOwner: Player petOwner } ? petOwner : attacker;
            if (hpRemoved > 0 && controlled == null && !ReferenceEquals(credited, this) && (credited.IsPlayer || !IsPlayer))
            {
                _killRewards.Record(credited.Identity, hpRemoved, credited.IsPlayer);
                if (credited is Player fighter && !IsPlayer)
                    RecordStanding(fighter);
            }

            // The kill below names the attacker; the Health hook must not die first without one.
            _applyingDamage = true;
            try
            {
                Stats.Set(CharacterStat.Health, newHealth, StatDetail.Base, dirty: true);
            }
            finally
            {
                _applyingDamage = false;
            }

            Modules.ModuleHooks.HealthTaken(attacker, this, hit, hpRemoved, damage - hpRemoved, nanoShield, newHealth,
                killed: newHealth == 0);
            if (hpRemoved > 0)
            {
                CountDamage(hit.DamageType, hpRemoved);
                OnDamaged(attacker, hpRemoved, hitType);
            }

            if (newHealth > 0)
                return false;

            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.None();
            OnDeath(controlled == null ? attacker : controlled.FindMindController());
            return true;
        }

        /// <summary>
        /// What of a hit of <paramref name="damageType"/> (90-97, the AC stat ids) reaches health. The absorb layer for
        /// that type takes it 1:1 until the layer runs out (273386: 1334 of each type) and the Absorb line is announced,
        /// then the PvP cap (Gameplay.json pvp.maxHitPercent) holds what is left to a share of max health. The layer
        /// takes the uncapped hit: capping first let a character with little max health sit a huge shield behind a tiny
        /// cap. Before the hit is shown, as live orders it (ReflectAttack, Absorb, then an AttackInfo of what got through).
        /// </summary>
        public int TakeOffShields(Character attacker, int damage, int damageType)
            => TakeOffShields(attacker, damage, damageType, out _);

        /// <param name="absorbed">What the absorb layer took.</param>
        internal int TakeOffShields(Character attacker, int damage, int damageType, out int absorbed)
        {
            absorbed = 0;
            if (damage <= 0)
                return 0;

            if (DamageCalculator.TryGetAbsorbStat(damageType, out CharacterStat layer))
            {
                absorbed = Math.Min(Math.Max(0, Stats.GetOrZero(layer, StatDetail.Base)), damage);
                if (absorbed > 0)
                {
                    SpendAbsorb(layer, absorbed);
                    Cell?.Announce(new AbsorbMessage { Identity = Identity, Amount = absorbed, DmgType = (Stat)damageType });
                    damage -= absorbed;
                }
            }

            if (damage <= 0)
                return 0;
            return Playfield?.GetService<Configuration.GameplaySettings>()?.Pvp.CapHit(attacker, this, damage) ?? damage;
        }

        /// <summary>
        /// Damage to Pet (stat 35: Sacrificial Bond 300505 25%, Sacrificial Shielding 267281 100%): that percent of what
        /// got past reflect and the absorb layers goes to this character's pets, split evenly, whatever their kind. The
        /// pets take it raised by the Damage To Pet Damage Multiplier (39) percent, straight off their health. Returns what
        /// is left for this character. Before the hit is shown: the shown number is what is left.
        /// <para>Every step rounds down, as live (ao-universe.com, Damage to Pet explained: 1126 on three pets, 25% / 75:
        /// 163 each and 847 left; 100% / 90: 713 each and 1 left). A pet with less health than its share takes what it has
        /// and keeps only that, less the multiplier, off its owner (a 20 health pet: 10).</para>
        /// EXPLOIT guard: a pet keeps damage off its owner only when it really lost health for it. One the attacker may
        /// not hurt, dead, elsewhere or held for a logged-out owner has no share.
        /// </summary>
        /// <param name="hit">What it was, for the pets' module events.</param>
        internal int DivertToPets(Character attacker, int damage, in Modules.HealthHit hit)
        {
            int percent = Math.Clamp(StatCollection.Normalize(Stats.GetOrZero(CharacterStat.DamageToPet)), 0, 100);
            // A hit ApplyDamage would refuse must not hurt the pets either; self-inflicted damage is no attack.
            if (percent == 0 || damage <= 0 || OwnedPets.Count == 0 || IsEvading || IsLeavingPlayfield
                || !CombatRules.CanAttack(attacker, this))
                return damage;

            // A copy: a pet that dies of it leaves OwnedPets.
            var pets = new List<NpcCharacter>(OwnedPets.Count);
            foreach (NpcCharacter pet in OwnedPets.All)
            {
                if (!pet.IsDead && !pet.IsEvading && pet.Pet is { IsAwaitingOwner: false } && ReferenceEquals(pet.Playfield, Playfield)
                    && pet.Stats.GetOrZero(CharacterStat.Health) > 0 && CombatRules.CanAttack(attacker, pet))
                    pets.Add(pet);
            }

            if (pets.Count == 0)
                return damage;

            int raised = 100 + Math.Max(0, StatCollection.Normalize(Stats.GetOrZero(CharacterStat.DamageToPetMultiplier)));
            long diverted = (long)damage * percent / 100;
            int keptOffPerPet = (int)(diverted / pets.Count);
            int share = (int)Math.Min(int.MaxValue, diverted * raised / 100 / pets.Count);
            if (keptOffPerPet <= 0)
                return damage;

            var petHit = new Modules.HealthHit(hit.Source, hit.SourceId, 0, hit.DamageType, HealthResult.Hit);
            int keptOff = 0;
            foreach (NpcCharacter pet in pets)
            {
                int before = pet.Stats.GetOrZero(CharacterStat.Health);
                int taken = Math.Min(share, before);
                if (taken <= 0)
                    continue;

                pet.TakingOwnersDamage = true;
                bool killed;
                try
                {
                    killed = pet.ApplyDamage(attacker, taken, HitType.Normal, returnedHit: false, petHit);
                }
                finally
                {
                    pet.TakingOwnersDamage = false;
                }

                int after = killed ? 0 : Math.Max(0, pet.Stats.GetOrZero(CharacterStat.Health));
                if (after >= before)
                    continue;

                keptOff += share > before ? (int)Math.Min(keptOffPerPet, before * 100L / raised) : keptOffPerPet;
                // HealthDamage carries the health left; no second line from the stat flush.
                pet.Stats.ClearDirty(CharacterStat.Health);
                pet.AnnounceHealthDamage(attacker, after, after - before, hit.DamageType);
            }

            return damage - keptOff;
        }

        /// <summary>
        /// Spends an attack shield charge on a weapon hit: Keeper Ward 210508 is ChangeVariable [AttackShield 516, 1], so
        /// the stat reads 1 while that NCU entry is up. The hit is absorbed whole and the entry that gave the charge
        /// leaves NCU (Ward 210512 lands a new one every 60 s). A shield no NCU entry grants is never spent, so it cannot
        /// absorb without end. False when there is no charge; <paramref name="left"/> is the charges still up after this one.
        /// </summary>
        public bool TryConsumeAttackShield(out int left)
        {
            left = 0;
            int charges = Stats.GetOrZero(CharacterStat.AttackShield);
            if (charges <= 0)
                return false;

            for (int i = 0; i < _buffs.Count; i++)
            {
                Buff buff = _buffs[i];
                if (!GrantsAttackShield(buff) || !Nanos.NanoRuntime.StripBuff(this, buff.Id))
                    continue;
                left = charges - 1;
                return true;
            }

            return false;
        }

        static bool GrantsAttackShield(Buff buff)
        {
            IReadOnlyList<ItemSpell> spells = buff.ModifierSpells;
            for (int i = 0; i < spells.Count; i++)
            {
                if (spells[i].Is(FunctionType.ChangeVariable)
                    && spells[i].TryReadInt(0, out int stat) && (CharacterStat)stat == CharacterStat.AttackShield
                    && spells[i].TryReadInt(1, out int charges) && charges > 0)
                    return true;
            }

            return false;
        }

        // The absorb pools (238-246) are never sent as stat updates: live does not, the client keeps its own count from
        // the nano's ChangeVariable and the Absorb lines. FullCharacter still carries the pool at spawn.

        /// <summary>
        /// Adds <paramref name="buff"/>'s absorb layers (<see cref="Buff.AbsorbGrants"/>) to the pools. A recast lands as a
        /// new buff after <see cref="RevokeAbsorbs"/> on the one it replaces, so it brings the pool back to the full grant.
        /// </summary>
        void GrantAbsorbs(Buff buff)
        {
            foreach ((CharacterStat stat, int amount) in buff.AbsorbGrants)
            {
                buff.SetAbsorbLeft(stat, amount);
                Stats.Set(stat, Math.Max(0, Stats.GetOrZero(stat, StatDetail.Base)) + amount, StatDetail.Base);
            }
        }

        /// <summary>Takes what is left of <paramref name="buff"/>'s absorb layers back out of the pools: unspent absorb leaves with its buff.</summary>
        void RevokeAbsorbs(Buff buff)
        {
            foreach ((CharacterStat stat, _) in buff.AbsorbGrants)
            {
                int left = buff.AbsorbLeft(stat);
                if (left <= 0)
                    continue;

                buff.SetAbsorbLeft(stat, 0);
                Stats.Set(stat, Math.Max(0, Stats.GetOrZero(stat, StatDetail.Base) - left), StatDetail.Base);
            }
        }

        /// <summary>Takes <paramref name="amount"/> out of the <paramref name="stat"/> pool, the oldest buff's grant first.</summary>
        void SpendAbsorb(CharacterStat stat, int amount)
        {
            int pool = Math.Max(0, Stats.GetOrZero(stat, StatDetail.Base));
            Stats.Set(stat, Math.Max(0, pool - amount), StatDetail.Base);
            for (int i = 0; i < _buffs.Count && amount > 0; i++)
            {
                int spent = _buffs[i].SpendAbsorb(stat, amount);
                if (spent <= 0)
                    continue;
                amount -= spent;
                Modules.ModuleHooks.AbsorbSpent(this, _buffs[i], spent);
            }
        }

        /// <summary>
        /// Holds each absorb pool to what the buffs in NCU grant. For a character back from the database: the pools are
        /// stored, the buffs' shares of them are not, so each restored buff is given the pool up to its grant, and a pool
        /// no buff accounts for (a stale value, a buff that ran out offline) is dropped.
        /// </summary>
        public void ReconcileAbsorbs()
        {
            for (CharacterStat stat = CharacterStat.AbsorbProjectileAC; stat <= CharacterStat.AbsorbNanoAC; stat++)
            {
                int pool = Math.Max(0, Stats.GetOrZero(stat, StatDetail.Base));
                int unclaimed = pool;
                for (int i = 0; i < _buffs.Count; i++)
                {
                    Buff buff = _buffs[i];
                    foreach ((CharacterStat granted, int amount) in buff.AbsorbGrants)
                    {
                        if (granted != stat)
                            continue;

                        int share = Math.Min(amount, unclaimed);
                        buff.SetAbsorbLeft(stat, share);
                        unclaimed -= share;
                    }
                }

                if (unclaimed > 0)
                    Stats.Set(stat, pool - unclaimed, StatDetail.Base);
            }
        }

        /// <summary>Nano spent per point of absorbed damage when no DamageToNanoMultiplier is set: 1 to 1.</summary>
        const int DefaultDamageToNanoMultiplierPercent = 100;

        /// <summary>
        /// Nano shields (Superior Nanobot Shelter 301610: DamageToNano 25, DamageToNanoMultiplier 110). DamageToNano (659)
        /// is the percent of a hit the shield takes instead of health; DamageToNanoMultiplier (661) is the nano spent per
        /// absorbed point, in percent. A 100 hit at 70 / 125 costs 30 health and 70 x 1.25 nano. The shield takes only as
        /// much as the current nano can pay for. Returns the damage absorbed (kept off health).
        /// </summary>
        int AbsorbIntoNano(int damage)
        {
            int percent = Math.Clamp(StatCollection.Normalize(Stats.GetOrZero(CharacterStat.DamageToNano)), 0, 100);
            if (percent == 0 || damage <= 0)
                return 0;

            int multiplier = StatCollection.Normalize(Stats.GetOrZero(CharacterStat.DamageToNanoMultiplier));
            if (multiplier <= 0)
                multiplier = DefaultDamageToNanoMultiplierPercent;

            int nano = Math.Max(0, Stats.GetOrZero(CharacterStat.CurrentNano));
            long wanted = (long)damage * percent / 100;
            long affordable = (long)nano * 100 / multiplier;
            int absorbed = (int)Math.Min(wanted, affordable);
            if (absorbed <= 0)
                return 0;

            int cost = (int)Math.Min(nano, ((long)absorbed * multiplier + 99) / 100);
            Stats.Set(CharacterStat.CurrentNano, nano - cost, StatDetail.Base, dirty: true);
            return absorbed;
        }

        /// <summary>
        /// Client combat/status text for FunctionType.Hit health changes (nano damage/heals).
        /// AOEmu field layout: TargetHealth, signed DamageAmount, DamageType=AC on damage else 0.
        /// </summary>
        public void AnnounceHealthDamage(
            Character? source,
            int targetHealthAfter,
            int signedAmount,
            int damageTypeStat)
        {
            if (signedAmount == 0)
                return;

            var message = new HealthDamageMessage
            {
                Identity = Identity,
                TargetHp = targetHealthAfter,
                Amount = signedAmount,
                Stat = (Stat)(signedAmount < 0 ? damageTypeStat : 0),
                Unk1 = 0,
                Target = source?.Identity ?? Identity,
                Unk2 = 0
            };

            if (Cell != null)
            {
                Cell.Announce(message);
                return;
            }

            if (this is Player targetPlayer)
                targetPlayer.Session?.Send(message);

            if (source is Player sourcePlayer && !ReferenceEquals(sourcePlayer, this))
                sourcePlayer.Session?.Send(message);
        }

        /// <summary>
        /// Plays an emote on this character for every client that can see it, this character's own included.
        /// Server-initiated path: NPC behaviour, scripted content, or commands.
        /// </summary>
        public void PlaySocialAction(SocialAction action)
            => AnnounceSocialAction(
                new SocialActionCmdMessage
                {
                    Identity = Identity,
                    Verification = SocialActionExecuteState,
                    Command = 0,
                    Action = action
                });

        /// <summary>
        /// Relays an emote this character's client requested, keeping the client's command ref so the sender
        /// recognises its own command. Returns false when the request is dropped: not this character, an
        /// out-of-range anim id, a reflection of the command just relayed, or inside the spam window.
        /// </summary>
        public bool TryRelaySocialAction(SocialActionCmdMessage request)
        {
            ArgumentNullException.ThrowIfNull(request);

            string? dropped = SocialActionDropReason(request, DateTime.UtcNow);
            LogUtil.Debug(
                DebugInfoDetail.Network,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "SocialActionCmd character={0} identity={1} state={2} ref={3} action={4}({5}) result={6}",
                    Identity.Instance,
                    request.Identity,
                    request.Verification,
                    request.Command,
                    request.Action,
                    (int)request.Action,
                    dropped ?? "relayed"));
            if (dropped != null)
                return false;

            DateTime nowUtc = DateTime.UtcNow;

            _lastSocialActionUtc = nowUtc;
            _lastSocialActionRef = request.Command;
            _hasRelayedSocialRef = true;
            AnnounceSocialAction(
                new SocialActionCmdMessage
                {
                    Identity = Identity,
                    Verification = SocialActionExecuteState,
                    Command = request.Command,
                    Action = request.Action
                });
            return true;
        }

        string? SocialActionDropReason(SocialActionCmdMessage request, DateTime nowUtc)
        {
            // A client sends back commands it executed, including other characters' emotes; those name the other
            // character and must never be replayed as this one's.
            if (request.Identity.Instance != Identity.Instance)
                return "other-identity";

            int animId = (int)request.Action;
            if (animId < MinSocialAnimId || animId > MaxSocialAnimId)
                return "anim-out-of-range";

            // The sender also reflects our echo of its own command, with the same ref.
            if (_hasRelayedSocialRef && request.Command == _lastSocialActionRef)
                return "reflected-echo";

            if ((nowUtc - _lastSocialActionUtc).TotalMilliseconds < SocialActionMinIntervalMilliseconds)
                return "spam-window";

            return null;
        }

        void AnnounceSocialAction(SocialActionCmdMessage message)
        {
            if (Cell != null)
            {
                Cell.Announce(message);
                return;
            }

            if (this is Player player)
                player.Session?.Send(message);
        }

        protected virtual void OnDamaged(Character attacker, int hpRemoved, HitType hitType)
        {
        }

        /// <summary>Health lost to a hit of <paramref name="damageType"/> (90-97; anything else is a hit without a type).</summary>
        protected virtual void CountDamage(int damageType, int hpRemoved)
        {
        }

        /// <summary>Leashing home: takes no damage, attacks miss and hostile nanos do not land.</summary>
        public virtual bool IsEvading => false;

        /// <summary>
        /// Never turns in a fight to face its target (<see cref="Movement.CharacterMotor.TickFightFacing"/>): an NPC
        /// whose hash lists <see cref="Mobs.NpcFeature.NoRotate"/>.
        /// </summary>
        public virtual bool KeepsHeading => false;

        internal Character? TryResolveFightingTarget()
        {
            if (FightingTarget.Instance == 0 || Playfield == null)
                return null;

            DynelRegistry registry = Playfield.GetRequiredService<DynelRegistry>();
            if (registry.TryGet(FightingTarget, out Dynel? dynel) && dynel is Character target && !target.IsDead)
                return target;

            Cell?.Announce(
                new StopFightMessage
                {
                    Identity = Identity,
                    Unknown1 = 1
                });
            SetFightingTarget(Identity.None);
            return null;
        }

        /// <summary>
        /// Retail's StopFight on a player Warped Mind lands on (capture 2026-12-05: Unknown 0, Unknown1 1, as every
        /// StopFight), sent whether or not it was fighting, and the fight target cleared.
        /// </summary>
        void StopFightForMindControl()
        {
            Cell?.Announce(
                new StopFightMessage
                {
                    Identity = Identity,
                    Unknown1 = 1
                });
            SetFightingTarget(Identity.None);
        }

        /// <summary>
        /// AttackCaster (53241): this character drops its fight and attacks <paramref name="opponent"/>. Retail (Hiisi
        /// Berserker's Aggressive Parasites 302838, capture 2026-12-13) sends StopFight (Unknown1 1) on the target, then
        /// its Attack on the caster, whether or not it was already fighting the caster. False when it may not attack them
        /// (StartFighting's own CombatRules check), and then it keeps its fight.
        /// </summary>
        internal bool ForceAttack(Character opponent)
        {
            ArgumentNullException.ThrowIfNull(opponent);
            if (IsDead || opponent.IsDead || ReferenceEquals(opponent, this) || !ReferenceEquals(opponent.Playfield, Playfield)
                || !CombatRules.CanAttack(this, opponent))
                return false;

            StopFightForMindControl();
            if (this is NpcCharacter { Brain: { } brain })
                brain.AddThreatFrom(opponent, Ai.NpcAiRules.ProximityHate);
            StartFighting(opponent.Identity, 0);
            return true;
        }

        bool _applyingVitalFromPercent;

        bool _applyingDamage;

        void OnStatChanged(CharacterStat stat, int previous, int next, bool isInitialSet)
        {
            // Hydration loads stats in no fixed order, so only live writes are capped.
            if (!isInitialSet && next > previous && TryCapVital(stat, next))
                return;

            Motor.OnStatChanged(stat, previous, next, isInitialSet);

            // Any live write that takes Health to 0 or below kills, e.g. an item function Set Health 0 on an NPC.
            // ApplyDamage handles its own kill so the attacker gets the credit.
            if (stat == CharacterStat.Health && !isInitialSet && !_applyingDamage && previous > 0 && next <= 0)
                OnDeath();

            if (stat == CharacterStat.NumberOfFightingOpponents)
            {
                if (!_publishingOpponentCount && next != _attackers.Count)
                    PublishOpponentCount();
                return;
            }

            if (!_applyingVitalFromPercent)
            {
                if (stat == CharacterStat.Health)
                    SyncVitalPercent(next, CharacterStat.MaxHealth, CharacterStat.PercentRemainingHealth);
                else if (stat == CharacterStat.CurrentNano)
                    SyncVitalPercent(next, CharacterStat.MaxNanoEnergy, CharacterStat.PercentRemainingNano);
            }

            if (stat != CharacterStat.AggDef && !CharacterWeapon.IsInitiativeStat(stat))
                return;

            foreach (CharacterWeapon weapon in Weapons.Values)
                weapon?.RefreshEffectiveSpeeds();
        }

        /// <summary>Rewrites a current vital raised above its full max down to the max; true when it did.</summary>
        bool TryCapVital(CharacterStat stat, int next)
        {
            CharacterStat maxStat = stat switch
            {
                CharacterStat.Health => CharacterStat.MaxHealth,
                CharacterStat.CurrentNano => CharacterStat.MaxNanoEnergy,
                _ => CharacterStat.Unset
            };
            if (maxStat == CharacterStat.Unset)
                return false;

            int max = Stats.GetOrZero(maxStat);
            if (max <= 0 || next <= max)
                return false;

            Stats.Set(stat, Stats.GetOrZero(stat, StatDetail.Base) - (next - max), StatDetail.Base, dirty: true);
            return true;
        }

        /// <summary>0–100 remaining fraction of <paramref name="maxStat"/> after a current-vital change.</summary>
        void SyncVitalPercent(int current, CharacterStat maxStat, CharacterStat percentStat)
        {
            int max = Stats.GetOrZero(maxStat);
            if (max <= 0)
                return;

            // Of the whole health, as the next login reads it back (RebaseVital).
            if (maxStat == CharacterStat.MaxHealth && _healthLost > 0)
            {
                current += current > 0 ? _healthHeldBack : 0;
                max += _healthLost;
            }

            // A living vital is never stored as 0%: 5 HP of 1,700 rounded down to 0, and that character logged back in
            // at 0 HP, alive on the server and dead on the client, with no respawn to clear it.
            int percent = (int)Math.Clamp((long)current * 100 / max, current > 0 ? 1 : 0, 100);
            Stats.Set(percentStat, percent, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// Stored percent when set; otherwise derive from current/max. Missing max → 100.
        /// </summary>
        protected int ResolveVitalPercent(CharacterStat percentStat, CharacterStat currentStat, CharacterStat maxStat)
        {
            int stored = Stats.Get(percentStat);
            // A stored 0% health (a logout while dead, before that was settled) loads at 0 HP; the login respawns that
            // player (Player.RespawnIfLoggedOutDead) rather than loading them alive at a token 1%.
            if (!StatCollection.IsUnset(stored))
                return Math.Clamp(stored, 0, 100);

            int max = Stats.GetOrZero(maxStat);
            if (max <= 0)
                return 100;

            return (int)Math.Clamp((long)Stats.GetOrZero(currentStat) * 100 / max, 0, 100);
        }

        /// <summary>
        /// Sets a vital's max and keeps the current value in step. With the old max known the current value scales by the
        /// exact new/old ratio and is left untouched when the max did not change: going through the whole-number percent
        /// stat dropped it to the nearest 1% of max on every rebase (17 HP at 1,700), which the client showed as
        /// "attacked with nanobots for 17 points of unknown damage" between heal ticks. The stored percent only seeds the
        /// first rebase (login), when there is no old max.
        /// </summary>
        /// <param name="lost">
        /// Health only: how much of the max gear holds back (Body Development below zero), which can be nearly all of it. The
        /// scaling above goes by the whole, and the gear holds back its part of what is left of that in points, which come back
        /// with the gear off, next to whatever was healed meanwhile. Scaled by the max that is left alone, a few points healed
        /// while it is small would be a full heal.
        /// </param>
        protected void RebaseVital(CharacterStat currentStat, CharacterStat maxStat, CharacterStat percentStat, int newMax, int lost = 0)
        {
            // The max this vital was last scaled against. The live max stat cannot serve: the bonus pass runs before the
            // rebase, so it already carries the new gear / buff bonus and the ratio would come out at about 1.
            int current = Stats.Get(currentStat);
            if (!_vitalMaxes.TryGetValue(maxStat, out int oldMax) || oldMax <= 0 || StatCollection.IsUnset(current))
            {
                int percent = ResolveVitalPercent(percentStat, currentStat, maxStat);
                Stats.Set(maxStat, newMax, StatDetail.Base, dirty: true);
                int shown = Stats.GetOrZero(maxStat);
                _vitalMaxes[maxStat] = shown + lost;
                ApplyVitalFromPercent(currentStat, shown + lost, percent, lost);
                if (currentStat == CharacterStat.Health)
                {
                    _healthLost = lost;
                    // Loaded onto the last point of a max this small, which is all of it: what was really left comes back
                    // with the max, or a hurt character could relog in gear that leaves 1 life and take it off healed.
                    if (percent is > 0 and < 100 && (long)_vitalMaxes[maxStat] * percent < 100)
                        _healthBeforeFloor = (percent, 100);
                }
                return;
            }

            int shownBefore = current;
            if (currentStat == CharacterStat.Health && current > 0)
                current += _healthHeldBack;
            Stats.Set(maxStat, newMax, StatDetail.Base, dirty: true);
            int shownMax = Stats.GetOrZero(maxStat);
            int max = shownMax + lost;
            _vitalMaxes[maxStat] = max;
            // Rounded down both ways, so swapping max-changing gear off and on can never gain a point; a full vital stays
            // full at the new max.
            long scaled = max == oldMax
                ? current
                : current >= oldMax
                    ? max
                    : (long)current * max / oldMax;
            // Still on the last point an earlier drop left it: scaled from what it had before, or that point would grow
            // back into more health than it lost.
            if (currentStat == CharacterStat.Health && _healthBeforeFloor is (int had, int of))
            {
                if (current == 1)
                    scaled = (long)had * max / of;
                else
                    _healthBeforeFloor = null;
            }
            int value = (int)Math.Clamp(scaled, 0, Math.Max(0, max));
            // A max changing never kills: 1 HP of a buffed max rounded down to 0 when the buff ended, a death with no hit.
            if (currentStat == CharacterStat.Health && current > 0)
            {
                if (value >= 1)
                    _healthBeforeFloor = null;
                else
                {
                    value = 1;
                    _healthBeforeFloor ??= (current, oldMax);
                }
            }
            if (currentStat == CharacterStat.Health)
            {
                // What shows keeps its share of the max that shows, never more than the whole there is; the rest is held back.
                // Filled up from the rest instead, damage taken with the gear on would be gone at the next buff.
                int shown = value;
                if (lost > 0 && value > 0)
                {
                    int shownMaxBefore = oldMax - _healthLost;
                    long share = shownMax == shownMaxBefore
                        ? shownBefore
                        : shownBefore >= shownMaxBefore
                            ? shownMax
                            : (long)shownBefore * shownMax / shownMaxBefore;
                    shown = (int)Math.Clamp(share, 1, Math.Min(value, shownMax));
                }
                _healthHeldBack = value - shown;
                _healthLost = lost;
                value = shown;
            }
            if (value == shownBefore)
                return;

            _applyingVitalFromPercent = true;
            try
            {
                Stats.Set(currentStat, value, StatDetail.Base, dirty: true);
            }
            finally
            {
                _applyingVitalFromPercent = false;
            }
        }

        /// <summary>Health and max health before a shrinking max left the character on its last point; null when none did.</summary>
        (int Health, int Max)? _healthBeforeFloor;

        /// <summary>What gear holds back of max health, as of the last rebase, and of the health there is, in points.</summary>
        int _healthLost, _healthHeldBack;

        /// <summary>Full max of each vital (MaxHealth, MaxNanoEnergy) as of its last rebase.</summary>
        readonly Dictionary<CharacterStat, int> _vitalMaxes = new();

        /// <summary>
        /// Sets current vital from an already-resolved 0–100 percent of <paramref name="newMax"/>, of which gear holds back
        /// <paramref name="lost"/> (health only).
        /// </summary>
        protected void ApplyVitalFromPercent(CharacterStat currentStat, int newMax, int percent, int lost = 0)
        {
            int clampedPercent = Math.Clamp(percent, 0, 100);
            int value = newMax <= 0 ? 0 : (int)((long)newMax * clampedPercent / 100);
            // Any percent above 0 is at least 1 point: 1% of a max under 100 rounded down to 0, and a living player
            // loaded at 0 HP (1% of 73).
            if (clampedPercent > 0 && newMax > 0 && value < 1)
                value = 1;
            if (value < 0)
                value = 0;
            else if (value > newMax)
                value = newMax;
            if (currentStat == CharacterStat.Health)
            {
                // Only the percent of the whole is stored: the same percent is taken to be left of what shows and of what is
                // held back.
                int shown = lost > 0 && value > 0 ? Math.Max(1, (int)((long)(newMax - lost) * clampedPercent / 100)) : value;
                _healthHeldBack = value - shown;
                value = shown;
            }

            _applyingVitalFromPercent = true;
            try
            {
                Stats.Set(currentStat, value, StatDetail.Base, dirty: true);
            }
            finally
            {
                _applyingVitalFromPercent = false;
            }
        }


        #region Nano casting and buffs

        readonly List<Buff> _buffs = [];
        DateTime _nanoRechargeUntilUtc = DateTime.MinValue;
        int _nextNanoInstance;
        int _lastLandedNanoId;
        int _lastLandedTargetInstance;
        DateTime _lastLandedAtUtc = DateTime.MinValue;

        // Each relayed emote fans out to every nearby client, so cap how often one client can trigger it.
        const int SocialActionMinIntervalMilliseconds = 250;
        DateTime _lastSocialActionUtc = DateTime.MinValue;
        int _lastSocialActionRef;
        bool _hasRelayedSocialRef;

        // SocialActionCmd_t: the client executes only CommandState 1 and accepts AbstractAnimID 1..71.
        const int SocialActionExecuteState = 1;
        const int MinSocialAnimId = 1;
        const int MaxSocialAnimId = 0x47;

        /// <summary>Active NCU entries, oldest first.</summary>
        public IReadOnlyList<Buff> Buffs => _buffs;

        /// <summary>
        /// Requirement leaves a stat value cannot answer, read from this character's NCU: HasRunningNano /
        /// HasNotRunningNano (Value = nano id) and HasRunningNanoLine / HasNotRunningNanoLine (Value = nano line,
        /// matched against the running buff's strain); its kind: IsNpc (an <see cref="NpcCharacter"/>, pets included,
        /// never a player; the area mezz 223444 and Slithering Chaos 304905 "IsNpc, Not" pick their recipients with it);
        /// and its fight: IsFighting is <see cref="IsInCombat"/>, attacking something or being attacked (Forget Me!
        /// 273383's area child). Their Value (2 in items.dat) carries nothing. Null leaves every other leaf to the stat
        /// comparison.
        /// </summary>
        public virtual bool? ResolveRequirement(ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);

            // AMS (22) is not a stored stat: it is the attack rating the wielded weapon gives (Force Opponent 252313
            // picks its DoT tier by "OnCaster AMS GreaterThan 466").
            if ((CharacterStat)requirement.StatNumber == CharacterStat.AMS)
                return ItemTemplate.EvaluateRequirement(DamageCalculator.ResolveAttackRating(this), requirement);

            int value = requirement.Value;
            return (Operator)requirement.Operator switch
            {
                Operator.HasRunningNano => _buffs.Any(buff => buff.Id == value),
                Operator.HasNotRunningNano => !_buffs.Any(buff => buff.Id == value),
                Operator.HasRunningNanoLine => _buffs.Any(buff => buff.NanoStrain == value),
                Operator.HasNotRunningNanoLine => !_buffs.Any(buff => buff.NanoStrain == value),
                Operator.IsNpc => this is NpcCharacter,
                Operator.IsFighting => IsInCombat,
                // Value = nano id among this character's uploaded nanos (a nano crystal's ToUse: HasNotFormula).
                Operator.HasFormula => UploadedNanoIds.Contains(value),
                Operator.HasNotFormula => !UploadedNanoIds.Contains(value),
                // Value = nano id: the NCU would hold it now, by the same rule its landing uses (Enhanced Coffee 157296).
                Operator.HasNcuFor => NanoRuntime.HasNcuFor(this, value),
                // Gamecode.dll FUN_100065d8 case 0x70: fails when the playfield forbids flying
                // ("FlyingMustMeAllowedOnThePlayfield"). Hoverboards (Phasefront 281569), Yalmahas, wings. The server also
                // refuses indoors and in the Shadowlands (PlayfieldEntryFlags.IsFlyingAllowed).
                Operator.FlyingAllowed => PlayfieldEntryFlags.IsFlyingAllowed(Playfield?.MetaData),
                // Gamecode.dll FUN_100588c4 (case 0x7c): the client refuses while dead or mid-teleport from its own
                // character state before it sends the use; the server needs the character alive on a playfield.
                Operator.MustBeAbleToTeleport => !IsDead && Playfield != null,
                // Only a player can be in a raid (Player answers it from its team).
                Operator.MustBeInRaid => false,
                _ => null
            };
        }

        /// <summary>NCU consumed by friendly buffs that use NCU; mirrored into CurrentNCU.</summary>
        public int UsedNcu { get; private set; }

        /// <summary>NCU capacity from MaxNCU. Always enforced for friendly buffs.</summary>
        public int MaxNcu => Stats.GetOrZero(CharacterStat.MaxNCU);

        /// <summary>Cast bar in flight, or null when idle.</summary>
        public PendingNanoCast? PendingCast { get; private set; }

        /// <summary>
        /// Repeats still due from a cancelled nano's OnCancel functions (its NCU entry, which would carry them, is gone).
        /// Null while there are none. Driven by <see cref="NanoRuntime"/>.
        /// </summary>
        internal List<CancelAftermath>? CancelAftermaths { get; set; }

        public bool IsCastingNano => PendingCast != null;

        /// <summary>
        /// CharState (434) as the client's state machine sets it (Gamecode.dll 0x1007c1c6): 0 CharIdle_t, 4 CharMove_t,
        /// 5 CharCastNano_t, 10 CharFight_t, 11 CharDie_t (7 CharTurn_t is not modelled). The client keeps one state
        /// and the latest transition wins; with no event order here, dead beats casting beats fighting beats moving.
        /// Runtime only, never sent: item criteria such as [CharState = 10] read it.
        /// </summary>
        /// <summary>
        /// The stats the client sets for itself on entering a playfield (Gamecode.dll FUN_1005975f), so requirements read
        /// the same values here: PlayfieldProxy (589) = playfield id, PlayfieldType (438) = dungeon | battle-station bits,
        /// ExpansionPlayfield (531) = 1 in the Shadowlands (<see cref="PlayfieldEntryFlags"/>). Runtime only (never
        /// stored) and not sent: the client keeps its own copy.
        /// </summary>
        protected override void OnEnteredPlayfield(ZoneEngine_New.Core.Playfield.Playfield playfield)
        {
            // The resource playfield: in a proxy instance of a shop the client knows the shop, not the instance id.
            int id = playfield.ResourceId;
            Stats.Set(CharacterStat.PlayfieldProxy, id, StatDetail.Base);
            Stats.Set(CharacterStat.PlayfieldType, PlayfieldEntryFlags.PlayfieldType(id, playfield.MetaData), StatDetail.Base);
            Stats.Set(CharacterStat.ExpansionPlayfield, PlayfieldEntryFlags.ExpansionPlayfield(playfield.MetaData), StatDetail.Base);
        }

        public void SyncCharState()
        {
            int state = IsDead ? 11
                : IsCastingNano ? 5
                : FightingTarget.Instance != 0 ? 10
                : Motor.IsMoving ? 4
                : 0;
            if (Stats.Get(CharacterStat.CharState, StatDetail.Base) != state)
                Stats.Set(CharacterStat.CharState, state, StatDetail.Base);
        }

        /// <summary>
        /// NCU a buff has to fit into. NPCs are uncapped: their equipment and support nanos use catalog
        /// NCU costs larger than their MaxNCU (Uklesh 205608 → 205606), and most NPCs have MaxNCU 0.
        /// </summary>
        public int BuffNcuCapacity => this is NpcCharacter ? int.MaxValue : MaxNcu;

        /// <summary>RestrictAction bit that roots: the character cannot move while a buff carries it.</summary>
        public const int RestrictMovementBit = 4;

        /// <summary>
        /// Held in place: a running root holds RestrictAction with the movement bit (56216), and a running stun holds
        /// the Stun function (53122, no arguments: Neural Stunner 28625, Chains of Iron 30060, Stunned 128221).
        /// </summary>
        public bool IsRooted
            => HasBuffFunction(
                FunctionType.RestrictAction,
                spell => spell.TryReadInt(0, out int restricted) && (restricted & RestrictMovementBit) != 0)
                || HasBuffFunction(FunctionType.Stun);

        /// <summary>
        /// A running buff holds the Stun function (53122: Neural Stunner 28625, 211405): held in place, weapon bars and
        /// queued specials paused where they are, and no nano casts. Items and perks still work. Refreshed when buffs
        /// change (<see cref="OnBuffsChanged"/>, at once) and on every rebase (<see cref="ApplyBuffBonuses"/>, which
        /// covers buffs restored on login and zoning), so a tick reads one field.
        /// </summary>
        public bool IsStunned { get; private set; }

        /// <summary>
        /// A running buff holds Fear (53121: Terrified 280868, the Alien Mine's Fear 287854): the character runs about at
        /// random (<see cref="FearDriver"/>) and neither attacks, casts nor uses anything until it ends. Refreshed with
        /// <see cref="IsStunned"/>.
        /// </summary>
        public bool IsFeared { get; private set; }

        FearDriver? _fear;

        /// <summary>An NPC's runs before its brain too: a fear just over must not wipe the path the brain then sets.</summary>
        private protected void TickFear()
        {
            if (IsFeared || _fear is { Running: true })
                (_fear ??= new FearDriver(this)).Tick(DateTime.UtcNow);
        }

        /// <summary>A running Fear (53121) or Mind Control (53232) has taken the character's controls.</summary>
        public bool IsAiControlled => IsFeared || IsMindControlled;

        /// <summary>
        /// A running buff holds Mind Control (53232: the Control Leech's Warped Mind 288048-288050): the character's fight
        /// stops as it lands (retail sends the player StopFight, capture 2026-12-05), and a player then fights the teammate
        /// <see cref="MindControlDriver"/> picks, and nobody else, while it runs.
        /// Refreshed with <see cref="IsStunned"/>.
        /// </summary>
        public bool IsMindControlled { get; private set; }

        /// <summary>RestrictAction bit that forbids fighting (e.g. 304935 Immortal).</summary>
        public const int RestrictFightingBit = 2;

        /// <summary>
        /// A running buff or a worn item holds RestrictAction with the fighting bit: this character cannot attack. Others
        /// can still attack it. Flight sets it (hoverboard 281569 and Sparrow Flight on OnUse, Yalmahas on OnWear, all
        /// RestrictAction [2]), as does 304935 Immortal. Refreshed on every rebase (<see cref="ApplyBuffBonuses"/>), which
        /// buff changes and equipping both trigger, so it lifts when the buff ends or the item comes off.
        /// </summary>
        public bool CombatRestricted { get; private set; }

        /// <summary>
        /// Rebuilt from running <see cref="FunctionType.ChangeActionRestriction"/> buffs on every rebase: a player's PvP
        /// flags, a mob's <see cref="ActionRestrictionFlags.CantBeAttacked"/>.
        /// </summary>
        public ActionRestrictionFlags ActionRestrictionFlags { get; internal set; }

        bool HasCombatRestriction
            => HasBuffFunction(FunctionType.RestrictAction, RestrictsFighting)
                || HasWornFunction(FunctionType.RestrictAction, RestrictsFighting);

        static bool RestrictsFighting(ItemSpell spell)
            => spell.TryReadInt(0, out int restricted) && (restricted & RestrictFightingBit) != 0;

        /// <summary>
        /// Percent chance, 0-100, to resist a hostile nano of <paramref name="strain"/>: every ResistNanoStrain
        /// [strain, percent] on a running buff or a worn item's OnWear, added up (70300: 10% Snare 145, 10% Root 146).
        /// </summary>
        public int NanoStrainResistPercent(int strain)
        {
            if (strain <= 0)
                return 0;

            int total = 0;
            for (int i = 0; i < _buffs.Count; i++)
                total += StrainResist(_buffs[i].ModifierSpells, strain);

            if (WornItems() is { } worn)
            {
                foreach (Item item in worn)
                {
                    if (item.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? spells))
                        total += StrainResist(spells, strain);
                }
            }

            total += ExtraStrainResistPercent(strain);
            return Math.Clamp(total, 0, 100);
        }

        /// <summary>Strain resistance from sources other than buffs and worn items (a player near a friendly control tower).</summary>
        protected virtual int ExtraStrainResistPercent(int strain) => 0;

        /// <summary>Rolls <see cref="NanoStrainResistPercent"/>: true when a hostile nano of <paramref name="strain"/> is resisted.</summary>
        public bool ResistsNanoStrain(int strain)
        {
            int percent = NanoStrainResistPercent(strain);
            return percent > 0 && Random.Shared.Next(100) < percent;
        }

        protected static int StrainResist(IReadOnlyList<ItemSpell> spells, int strain)
        {
            int total = 0;
            for (int s = 0; s < spells.Count; s++)
            {
                if (spells[s].Is(FunctionType.ResistNanoStrain)
                    && spells[s].TryReadInt(0, out int resisted) && resisted == strain
                    && spells[s].TryReadInt(1, out int percent))
                    total += percent;
            }

            return total;
        }

        /// <summary>Equipped items: a hydrated player's worn items or an NPC's equipment; null for anything else.</summary>
        IEnumerable<Item>? WornItems() => this switch
        {
            Player player when player.Inventory.IsHydrated => player.Inventory.WornItems(),
            NpcCharacter npc => npc.Equipment.Content.Values,
            _ => null
        };

        /// <summary>An equipped item's OnWear holds <paramref name="function"/> (matching <paramref name="match"/>).</summary>
        bool HasWornFunction(FunctionType function, Func<ItemSpell, bool> match)
        {
            IEnumerable<Item>? worn = WornItems();
            if (worn == null)
                return false;

            foreach (Item item in worn)
            {
                if (!item.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? spells))
                    continue;
                for (int s = 0; s < spells.Count; s++)
                {
                    if (spells[s].Is(function) && match(spells[s]))
                        return true;
                }
            }

            return false;
        }

        /// <summary>A running buff holds Pacify (e.g. 100429 Wandering Mind): no aggression, no hate.</summary>
        public bool IsPacified => HasBuffFunction(FunctionType.Pacify);

        /// <summary>
        /// The monster that cast the running Mind Control, while still on this playfield. Never a player: a nano restored at
        /// login names its own holder as its source, and a kill under control is no PvP kill.
        /// </summary>
        internal NpcCharacter? FindMindController()
        {
            for (int i = 0; i < _buffs.Count; i++)
            {
                IReadOnlyList<ItemSpell> spells = _buffs[i].ModifierSpells;
                for (int s = 0; s < spells.Count; s++)
                {
                    if (spells[s].Is(FunctionType.MindControl) && Playfield != null
                        && Playfield.GetRequiredService<DynelRegistry>().TryGet(_buffs[i].Source, out Dynel? dynel)
                        && dynel is NpcCharacter controller)
                        return controller;
                }
            }

            return null;
        }

        /// <summary>
        /// A running buff holds <paramref name="function"/> (matching <paramref name="match"/>) whose own criteria pass on
        /// this character. Alien Cocoon 280486 holds "Stun() if HasNotRunningNano 280467": the Focus of Ire holder wears
        /// the cocoon unstunned (team request #152).
        /// </summary>
        bool HasBuffFunction(FunctionType function, Func<ItemSpell, bool>? match = null)
        {
            for (int i = 0; i < _buffs.Count; i++)
            {
                IReadOnlyList<ItemSpell> spells = _buffs[i].ModifierSpells;
                for (int s = 0; s < spells.Count; s++)
                {
                    if (spells[s].Is(function) && (match == null || match(spells[s])) && BuffFunctionHolds(spells[s]))
                        return true;
                }
            }

            return false;
        }

        bool BuffFunctionHolds(ItemSpell spell)
            => spell.Requirements is not { Count: > 0 } requirements
                || ItemTemplate.MeetsRequirements(requirements, stat => Stats.Get(stat), ResolveRequirement);

        /// <summary>
        /// Rolls each running buff's break chance for <paramref name="cause"/> and strips the ones that
        /// break: a connecting weapon strike, a hostile nano hit, or a debuff landing (not <paramref name="except"/>).
        /// Breaking anything puts <paramref name="aggressor"/> straight on an NPC's hate list, unless
        /// <paramref name="addThreat"/> is false (an aura's debuff, which draws no aggro).
        /// </summary>
        public void RollBuffBreaks(BuffBreakCause cause, Character aggressor, Buff? except = null, bool addThreat = true)
        {
            if (_buffs.Count == 0)
                return;

            CharacterStat chanceStat = cause switch
            {
                BuffBreakCause.Attack => CharacterStat.ChanceOfUse,
                BuffBreakCause.SpellAttack => CharacterStat.ChanceOfBreakOnSpellAttack,
                _ => CharacterStat.ChanceOfBreakOnDebuff
            };

            List<int>? broken = null;
            for (int i = 0; i < _buffs.Count; i++)
            {
                Buff buff = _buffs[i];
                if (ReferenceEquals(buff, except) || !buff.Stats.TryGetValue(chanceStat, out int chance))
                    continue;

                chance = StatCollection.Normalize(chance);
                if (chance > 0 && Random.Shared.Next(100) < chance)
                    (broken ??= new List<int>()).Add(buff.Id);
            }

            if (broken == null)
                return;

            for (int i = 0; i < broken.Count; i++)
                NanoRuntime.TryStripNano(this, broken[i]);

            if (addThreat && this is NpcCharacter npc && !ReferenceEquals(aggressor, this) && !aggressor.IsDead)
                npc.Brain?.AddThreatFrom(aggressor, Ai.NpcAiRules.ProximityHate);
        }

        /// <summary>
        /// The player calls off its attack. EXPLOIT guard: the attack bars that were charging, full ones included, start
        /// over (bug #1026: a bar filled on a target out of range, then stopped, hit the next target the moment it was in
        /// range). A bar that is recharging after a swing still owes the rest, so stopping never skips a recharge. A fight
        /// that ended by itself (the target died) leaves the bars alone, even when the client's stop request comes after it.
        /// </summary>
        internal void CallOffAttack()
        {
            if (FightingTarget.Instance == 0)
                return;
            SetFightingTarget(Identity.None);
            ResetChargingAttacks();
        }

        public bool IsInNanoRecharge(DateTime nowUtc) => nowUtc < _nanoRechargeUntilUtc;

        public void BeginNanoCast(PendingNanoCast cast)
        {
            ArgumentNullException.ThrowIfNull(cast);
            PendingCast = cast;
            ResetChargingAttacks();
        }

        /// <summary>
        /// Starting a nano cast empties every attack bar that is charging, as live does: after the cast the weapons charge
        /// a full attack again instead of swinging at once (cast weaving). A bar that is recharging after a swing keeps
        /// its progress.
        /// </summary>
        void ResetChargingAttacks()
        {
            foreach (CharacterWeapon weapon in Weapons.Values)
            {
                if (weapon != null && weapon.State == WeaponState.Attacking)
                    weapon.ResetAttack();
            }
        }

        /// <summary>
        /// Drops a cast bar in flight. An interrupted cast never charges nano and never starts
        /// a recharge lockout, so spam-cancelling a cast buys nothing. Callers that need the
        /// client cast bar cleared should go through <see cref="NanoRuntime.InterruptCast"/>.
        /// </summary>
        public void CancelNanoCast() => PendingCast = null;

        /// <summary>
        /// Post-cast lockout before the next nano. Caster-wide rather than per-nano, a UTC
        /// deadline rather than a countdown, and never persisted: a relog clears it.
        /// It does not gate weapon attacks or specials.
        /// </summary>
        public void StartNanoRecharge(int centiseconds, DateTime nowUtc)
        {
            if (centiseconds <= 0)
                return;

            _nanoRechargeUntilUtc = nowUtc.AddMilliseconds(centiseconds * 10L);
            NanoRechargeLength = TimeSpan.FromMilliseconds(centiseconds * 10L);
        }

        /// <summary>When the running nano recharge ends (in the past when none runs).</summary>
        public DateTime NanoRechargeUntilUtc => _nanoRechargeUntilUtc;

        /// <summary>The length of the last nano recharge started.</summary>
        public TimeSpan NanoRechargeLength { get; private set; }

        public void ClearNanoRecharge()
        {
            // Module API 1.6: a recharge still running (revive) ends Cleared rather than Expired.
            if (_nanoRechargeUntilUtc > DateTime.UtcNow)
                ClearModuleLockEnd(CooldownKind.NanoRecharge, 0);
            _nanoRechargeUntilUtc = DateTime.MinValue;
        }

        /// <summary>
        /// Client often emits CastNano + CastNanoSpell (or duplicates) for one click. A second
        /// land of the same nano on the same target inside this window is treated as a no-op.
        /// </summary>
        public const int DuplicateNanoLandWindowMilliseconds = 500;

        public void RememberNanoLanded(int nanoId, Identity target, DateTime nowUtc)
        {
            _lastLandedNanoId = nanoId;
            _lastLandedTargetInstance = target.Instance == 0 ? Identity.Instance : target.Instance;
            _lastLandedAtUtc = nowUtc;
        }

        public bool IsDuplicateRecentNanoLand(int nanoId, Identity target, DateTime nowUtc)
        {
            if (_lastLandedNanoId != nanoId)
                return false;

            int targetInstance = target.Instance == 0 ? Identity.Instance : target.Instance;
            if (_lastLandedTargetInstance != targetInstance)
                return false;

            return (nowUtc - _lastLandedAtUtc).TotalMilliseconds < DuplicateNanoLandWindowMilliseconds;
        }

        /// <summary>
        /// Claims a nano land for this window. Returns false when the same nano/target already
        /// landed recently so duplicate Complete paths do not spend nano or hit the wire twice.
        /// </summary>
        public bool TryClaimNanoLand(int nanoId, Identity target, DateTime nowUtc)
        {
            if (IsDuplicateRecentNanoLand(nanoId, target, nowUtc))
                return false;

            RememberNanoLanded(nanoId, target, nowUtc);
            return true;
        }

        /// <summary>
        /// Runs the strain / stacking / NCU gate and lands <paramref name="spell"/> when it passes.
        /// <paramref name="replaced"/> lists the entries this buff pushed out (several when it covers more than one
        /// nano line), which the caller still has to announce as removed.
        /// </summary>
        public BuffApplyDecision TryApplyBuff(
            NanoSpell spell,
            Identity source,
            DateTime nowUtc,
            out Buff? applied,
            out IReadOnlyList<Buff> replaced)
        {
            ArgumentNullException.ThrowIfNull(spell);

            applied = null;
            BuffApplyDecision decision = BuffApplyRules.Evaluate(spell, _buffs, BuffNcuCapacity, out replaced);
            if (decision != BuffApplyDecision.Apply && decision != BuffApplyDecision.Replace)
                return decision;

            for (int i = 0; i < replaced.Count; i++)
            {
                _buffs.Remove(replaced[i]);
                RevokeAbsorbs(replaced[i]);
            }

            // A LastsUntilNpcDeath nano on a monster (not a pet) runs until the monster dies; death ends it with its OnTerminate.
            applied = Buff.Create(spell, source, ++_nextNanoInstance, nowUtc,
                untilRemoved: spell.LastsUntilNpcDeath && this is NpcCharacter { Pet: null });
            _buffs.Add(applied);
            GrantAbsorbs(applied);

            OnBuffsChanged();
            return decision;
        }

        /// <summary>
        /// Puts a persisted buff back in NCU at login. Skips strain and NCU checks: the set was
        /// already legal when it was stored, and an expired deadline is dropped by the caller.
        /// </summary>
        public Buff? TryRestoreBuff(NanoSpell spell, Identity source, int nanoInstance, DateTime expiresAtUtc)
        {
            ArgumentNullException.ThrowIfNull(spell);

            if (!spell.IsBuff || TryGetBuff(spell.Id, out _))
                return null;

            Buff buff = Buff.Restore(spell, source, nanoInstance, expiresAtUtc);
            _buffs.Add(buff);
            if (nanoInstance > _nextNanoInstance)
                _nextNanoInstance = nanoInstance;

            OnBuffsChanged();
            return buff;
        }

        /// <summary>
        /// Brings <paramref name="buff"/>'s end forward by <paramref name="amount"/> (ReduceNanoStrainDuration). The
        /// caller removes it instead when that would run it out.
        /// </summary>
        public void ShortenBuff(Buff buff, TimeSpan amount)
        {
            ArgumentNullException.ThrowIfNull(buff);
            if (!_buffs.Contains(buff))
                return;

            buff.Shorten(amount);
            OnBuffsChanged();
        }

        public bool TryGetBuff(int nanoId, out Buff? buff)
        {
            for (int i = 0; i < _buffs.Count; i++)
            {
                if (_buffs[i].Id != nanoId)
                    continue;

                buff = _buffs[i];
                return true;
            }

            buff = null;
            return false;
        }

        public BuffRemovalOutcome TryRemoveBuff(int nanoId, BuffRemovalReason reason, out Buff? removed)
        {
            removed = null;
            if (!TryGetBuff(nanoId, out Buff? buff) || buff == null)
                return BuffRemovalOutcome.NotFound;

            if (!buff.TryCancel(reason))
                return BuffRemovalOutcome.NotCancellable;

            _buffs.Remove(buff);
            RevokeAbsorbs(buff);
            removed = buff;
            OnBuffsChanged();
            return BuffRemovalOutcome.Removed;
        }

        /// <summary>
        /// Empties NCU. Used by death and playfield exit, which ignore
        /// <see cref="ItemTemplate.CanCancel"/>.
        /// </summary>
        public List<Buff> RemoveAllBuffs(BuffRemovalReason reason)
        {
            if (_buffs.Count == 0)
                return [];

            var removed = new List<Buff>(_buffs);
            _buffs.Clear();
            for (int i = 0; i < removed.Count; i++)
                RevokeAbsorbs(removed[i]);
            OnBuffsChanged();
            return removed;
        }

        /// <summary>Removes and returns every buff <paramref name="match"/> selects. Ignores <see cref="ItemTemplate.CanCancel"/>.</summary>
        public List<Buff> RemoveBuffs(Func<Buff, bool> match)
        {
            ArgumentNullException.ThrowIfNull(match);
            List<Buff>? removed = null;
            for (int i = _buffs.Count - 1; i >= 0; i--)
            {
                if (!match(_buffs[i]))
                    continue;

                removed ??= [];
                removed.Add(_buffs[i]);
                _buffs.RemoveAt(i);
                RevokeAbsorbs(removed[^1]);
            }

            if (removed == null)
                return [];

            OnBuffsChanged();
            return removed;
        }

        /// <summary>Removes and returns every buff whose deadline has passed.</summary>
        public List<Buff> DrainExpiredBuffs(DateTime nowUtc)
        {
            List<Buff>? expired = null;
            for (int i = _buffs.Count - 1; i >= 0; i--)
            {
                if (!_buffs[i].IsExpired(nowUtc))
                    continue;

                expired ??= [];
                expired.Add(_buffs[i]);
                _buffs.RemoveAt(i);
                RevokeAbsorbs(expired[^1]);
            }

            if (expired == null)
                return [];

            OnBuffsChanged();
            return expired;
        }

        /// <summary>Whether a calm was running at the last buff change; a calm landing is the change to true.</summary>
        bool _pacified;

        void OnBuffsChanged()
        {
            SyncUsedNcu();
            bool wasStunned = IsStunned;
            IsStunned = HasBuffFunction(FunctionType.Stun);
            // A stun or fear landing ends a cast in flight there and then. Left to run out, the bar's InterruptNanoCasting came
            // during the stun, and the client could stay in the cast animation after it.
            bool wasFeared = IsFeared;
            IsFeared = HasBuffFunction(FunctionType.Fear);
            if ((IsStunned && !wasStunned) || (IsFeared && !wasFeared))
                NanoRuntime.InterruptCast(this);
            // EXPLOIT guard: a use still counting its delay is lost, item unspent. Its reach was checked where the character
            // stood; left to run out after a short fear it would fire from wherever the fear carried it.
            if (IsFeared && !wasFeared)
                Playfield?.GetService<ItemUseService>()?.CancelPending(Identity.Instance);
            // Mind Control landing ends the fight there and then, as retail's StopFight does.
            bool wasMindControlled = IsMindControlled;
            IsMindControlled = HasBuffFunction(FunctionType.MindControl);
            if (IsMindControlled && !wasMindControlled)
                StopFightForMindControl();
            // A calm landing loses the attack that was charging, as a nano cast does: after the calm the weapons charge a
            // full attack again instead of releasing the held one with the next swing (bug #512).
            bool wasPacified = _pacified;
            _pacified = IsPacified;
            if (_pacified && !wasPacified)
                ResetChargingAttacks();
            // A root or stun holds the character the moment it lands, not when the queued rebase gets to it: the body
            // would otherwise keep running on the last held input while its client already stands still.
            if (IsRooted)
                StopInPlace();
            SyncClientFrozenMode();
            MarkRebaseDirty();
            SnapshotActiveNanosForPersistence();
            OnBuffSetChanged();
        }

        /// <summary>The set of running buffs changed (one landed, ended or was replaced); after the NCU bookkeeping.</summary>
        protected virtual void OnBuffSetChanged()
        {
        }

        void SyncUsedNcu()
        {
            int used = 0;
            for (int i = 0; i < _buffs.Count; i++)
            {
                if (_buffs[i].ConsumesNcu)
                    used += _buffs[i].NcuCost;
            }

            if (used == UsedNcu)
                return;

            UsedNcu = used;
            Stats.Set(CharacterStat.CurrentNCU, used, StatDetail.Base, dirty: true);
        }

        readonly object _activeNanoDirtyGate = new();
        List<ActiveNanoRecord>? _dirtyActiveNanos;

        public bool HasDirtyActiveNanos
        {
            get
            {
                lock (_activeNanoDirtyGate)
                    return _dirtyActiveNanos != null;
            }
        }

        /// <summary>
        /// Snapshots NCU for the write-behind flush, which runs off the tick thread and so must
        /// never walk the live buff list. Only players persist NCU.
        /// </summary>
        void SnapshotActiveNanosForPersistence() => SnapshotActiveNanosForPersistence(paused: false);

        /// <summary>Moving to another zone instance: buffs keep running, so NCU is saved with each buff's deadline.</summary>
        public void SnapshotActiveNanosForTransfer() => SnapshotActiveNanosForPersistence(paused: false);

        /// <summary>
        /// Logging out: NCU is saved with each buff's remaining lifetime instead of its deadline, so buffs do not run
        /// while the character is offline (<see cref="ActiveNanoRecord.ResolveExpiry"/>). Call before the final flush.
        /// </summary>
        public void SnapshotActiveNanosForLogout() => SnapshotActiveNanosForPersistence(paused: true);

        void SnapshotActiveNanosForPersistence(bool paused)
        {
            if (this is not Player player)
                return;

            DateTime nowUtc = DateTime.UtcNow;
            var snapshot = new List<ActiveNanoRecord>(_buffs.Count);
            for (int i = 0; i < _buffs.Count; i++)
            {
                Buff buff = _buffs[i];
                if (paused && buff.IsExpired(nowUtc))
                    continue;

                snapshot.Add(
                    new ActiveNanoRecord
                    {
                        NanoId = buff.Id,
                        Strain = buff.NanoStrain,
                        NanoInstance = buff.NanoInstance,
                        DurationCentiseconds = buff.DurationCentiseconds,
                        ExpiresAtUtcTicks = paused
                            ? ActiveNanoRecord.Paused(buff.ExpiresAtUtc - nowUtc)
                            : buff.ExpiresAtUtc.Ticks
                    });
            }

            lock (_activeNanoDirtyGate)
                _dirtyActiveNanos = snapshot;

            Playfield?.GetService<InventoryFlushService>()?.NotifyDirty(player);
        }

        /// <summary>Takes ownership of the pending NCU snapshot; null when nothing changed.</summary>
        public List<ActiveNanoRecord>? TakeDirtyActiveNanos()
        {
            lock (_activeNanoDirtyGate)
            {
                List<ActiveNanoRecord>? snapshot = _dirtyActiveNanos;
                _dirtyActiveNanos = null;
                return snapshot;
            }
        }

        /// <summary>
        /// Returns a failed snapshot for a later retry. A newer snapshot wins: it already
        /// describes the current NCU set.
        /// </summary>
        public void RestoreDirtyActiveNanos(List<ActiveNanoRecord>? snapshot)
        {
            if (snapshot == null)
                return;

            lock (_activeNanoDirtyGate)
                _dirtyActiveNanos ??= snapshot;
        }

        /// <summary>
        /// NCU entries for a spawn packet, so a client that just gained visibility sees the same
        /// buffs and remaining durations as one that watched them land.
        /// </summary>
        protected ActiveNano[] BuildActiveNanos()
        {
            if (_buffs.Count == 0)
                return [];

            DateTime nowUtc = DateTime.UtcNow;
            var nanos = new ActiveNano[_buffs.Count];
            for (int i = 0; i < _buffs.Count; i++)
            {
                Buff buff = _buffs[i];
                int remaining = buff.RemainingCentiseconds(nowUtc);
                nanos[i] = new ActiveNano
                {
                    Identity = new Identity
                    {
                        Type = IdentityType.NanoProgram,
                        Instance = buff.Id
                    },
                    NanoInstance = buff.NanoInstance,
                    Time1 = remaining,
                    Time2 = remaining
                };
            }

            return nanos;
        }

        /// <summary>
        /// Adds active buff bonuses. Runs at the end of a rebase, after the equipment pass has
        /// cleared bonuses, so buffs never need an inverse operation when they drop.
        /// </summary>
        protected void ApplyBuffBonuses()
        {
            ApplyBuffStatBonuses(Stats);

            CombatRestricted = HasCombatRestriction;
            IsStunned = HasBuffFunction(FunctionType.Stun);
            IsFeared = HasBuffFunction(FunctionType.Fear);
            IsMindControlled = HasBuffFunction(FunctionType.MindControl);
            ActionRestrictionFlags = CombatRules.CollectActionRestrictions(_buffs, Stats);

            // Every buff change rebases, so a root landing stops the character here.
            if (IsRooted)
                StopForRoot();
            SyncClientFrozenMode();
        }

        protected void ApplyBuffStatBonuses(StatCollection stats)
        {
            // VisualProfession shows the real profession unless a buff (e.g. False Profession) changes it.
            int profession = stats.GetOrZero(CharacterStat.Profession, StatDetail.Base);
            if (stats.Get(CharacterStat.VisualProfession, StatDetail.Base) != profession)
                stats.Set(CharacterStat.VisualProfession, profession, StatDetail.Base, dirty: true);

            // The resolver answers leaves a stat cannot: Sparrow Flight 82835's CanFly runs only under
            // "ExpansionPlayfield = 0, FlyingAllowed, And". Without it that leaf failed closed and the Reet never flew.
            for (int i = 0; i < _buffs.Count; i++)
                StatModifierSpells.Apply(_buffs[i].ModifierSpells, stats, resolve: ResolveRequirement);
        }

        /// <summary>
        /// Wipes movement flags, path and speed. An NPC settles its FollowTarget; a player that was
        /// moving is shown to observers as a full stop at the held position.
        /// </summary>
        void StopForRoot() => StopInPlace();

        /// <summary>
        /// Stops the character where it stands (root, a player's disconnect, a reconnect): no input flags, path or
        /// speed left, and observers see a full stop if it was moving.
        /// </summary>
        public void StopInPlace()
        {
            if (this is NpcCharacter npc)
                npc.Brain?.StopPathing();

            if (!Motor.StopForRoot() || !IsPlayer)
                return;

            Cell?.Announce(
                new CharDCMoveMessage
                {
                    Identity = Identity,
                    Unknown = 0x00,
                    MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)MovementAction.FullStop,
                    Heading = new MsgQuaternion { X = Rotation.xf, Y = Rotation.yf, Z = Rotation.zf, W = Rotation.wf },
                    Position = new MsgVector3 { X = Position.xf, Y = Position.yf, Z = Position.zf },
                    DeltaTime = 0,
                    Unknown2 = 0,
                    Unknown3 = 0
                },
                this);
        }

        /// <summary>Whether the player's own client was last told to hold still (<see cref="SyncClientFrozenMode"/>).</summary>
        bool _clientFrozen;

        /// <summary>
        /// Tells a player's own client to hold still while rooted or stunned, and to move again after. The client
        /// applies a server CharDCMove to its own character only when the N3 header byte after the identity is 1
        /// (n3InfoItemRemote_t::ToBePassedOn, N3.dll Construct; 0 is for observers) and then runs the action through
        /// its movement controller (Gamecode.dll 0x1006bb71 -> 0x1006c935): SwitchToFrozen (0x17) enters Frozen mode
        /// (vehicle halted, body stationary, movement input ignored), LeaveFrozen (0x26) returns to the mode it was in.
        /// Frozen mode accepts only turns, 0x10 and LeaveFrozen (Gamecode.dll 0x1006c6f4), so a FullStop (0x15) goes
        /// first: otherwise a player running when stunned keeps the run in their movement status and runs in place,
        /// turning at the moving rate, for the whole stun. The client's own stun function (0xcf82, run from the nano's
        /// lists: 0x1005a02c, then Features 4 off) also does FullStop then SwitchToFrozen, but the nano's
        /// SetNanoDuration arrives after this move, so its FullStop is refused too. The coordinates in a self-directed
        /// move are replaced by the client's own, so this never snaps it. Without this the client walked freely through
        /// every stun and only got pulled back by <see cref="Movement.CharacterMotor"/>'s root correction.
        /// </summary>
        void SyncClientFrozenMode()
        {
            if (this is not Player { Session: { } session })
                return;
            bool rooted = IsRooted;
            if (rooted == _clientFrozen)
                return;
            _clientFrozen = rooted;
            if (rooted)
            {
                // A root or stun ends sneak (bug #545). The client leaves Frozen for its walk/run gait, not sneak, so
                // without this the server kept the player sneaking (hidden) after the root while the client walked.
                BreakSneak();
            }

            // A client that sends commands is told with the body's own state (MovementLink) and never leaves its mode.
            if (this is Player { Movement.Decides: true })
                return;
            if (rooted)
                SendSelfMove(session, MovementAction.FullStop);
            SendSelfMove(session, rooted ? MovementAction.SwitchToFrozen : MovementAction.LeaveFrozen);
        }

        /// <summary>Sends a CharDCMove the player's own client applies to itself (N3 header byte 1).</summary>
        void SendSelfMove(Network.IZoneSession session, MovementAction action) =>
            session.Send(
                new CharDCMoveMessage
                {
                    Identity = Identity,
                    Unknown = 0x01,
                    MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
                    Heading = new MsgQuaternion { X = Rotation.xf, Y = Rotation.yf, Z = Rotation.zf, W = Rotation.wf },
                    Position = new MsgVector3 { X = Position.xf, Y = Position.yf, Z = Position.zf },
                    DeltaTime = 0,
                    Unknown2 = 0,
                    Unknown3 = 0
                });

        /// <summary>
        /// Requests a stat rebase at the next safe point in the tick. Batched so a burst of buff
        /// changes recomputes bonuses once. Playfield-less characters rebase inline.
        /// </summary>
        public void MarkRebaseDirty()
        {
            Playfield? playfield = Playfield;
            if (playfield == null)
            {
                RebaseStats();
                return;
            }

            playfield.QueueRebase(this);
        }

        #endregion

        public abstract void Rebase();

        /// <summary>
        /// After a stat rebase: this character's pets take its (possibly changed) run speed. Rebases are where
        /// buffs and equipment land, so that is the only time the owner's speed can change.
        /// </summary>
        protected void SyncPetRunSpeeds()
        {
            foreach (NpcCharacter pet in OwnedPets.All)
            {
                if (Pets.PetService.MatchOwnerRunSpeed(pet, this))
                    pet.FlushDirtyStats();
            }
        }

        /// <summary>
        /// Recomputes the bonus layer and anything derived from it, without touching weapons.
        /// Buff changes take this path: re-arming would reset swing timers mid-fight.
        /// </summary>
        public abstract void RebaseStats();

        public abstract void RebaseWeapons();

        /// <summary>
        /// A weapon's AttackDelay or RechargeDelay in seconds, as the item has it: Tentacle-Lazy1 really takes 29 s to
        /// attack and a Supernova 12 s. Anything over 5 s used to become 1 s (team request #232). Only an item without the
        /// stat gets <paramref name="fallbackSeconds"/>.
        /// </summary>
        protected static double NormalizeDelayCentisecondsToSeconds(int delayCentiseconds, double fallbackSeconds)
        {
            if (delayCentiseconds <= 0 || StatCollection.IsUnset(delayCentiseconds))
                return fallbackSeconds;
            return Math.Max(0.05, delayCentiseconds / 100.0);
        }

        protected void ArmFromItem(WeaponSlot slot, Item item, int wireSlot = -1, string? sawHash = null)
        {
            ArgumentNullException.ThrowIfNull(item);

            var weapon = new CharacterWeapon
            {
                Item = item,
                WireSlot = wireSlot
            };

            if (wireSlot >= 0 && TryPackSawHash(sawHash, out int tag, out string tagName))
            {
                weapon.SawTag = tag;
                weapon.SawTagName = tagName;
            }

            weapon.ConfigureBaseSpeeds(
                NormalizeDelayCentisecondsToSeconds(
                    item.GetStat(CharacterStat.AttackDelay),
                    CharacterWeapon.DefaultAttackSpeedSeconds),
                NormalizeDelayCentisecondsToSeconds(
                    item.GetStat(CharacterStat.RechargeDelay),
                    CharacterWeapon.DefaultRechargeSpeedSeconds));
            SetWeapon(slot, weapon);
        }

        /// <summary>Packs a 4-char SAW hash (e.g. SIW1) into the AttackInfo/SAW int + name.</summary>
        protected static bool TryPackSawHash(string? hash, out int tag, out string tagName)
        {
            tag = 0;
            tagName = string.Empty;
            if (string.IsNullOrWhiteSpace(hash))
                return false;

            tagName = hash.Trim().ToUpperInvariant();
            if (tagName.Length > 4)
                tagName = tagName.Substring(0, 4);
            else if (tagName.Length < 4)
                tagName = tagName.PadRight(4);

            byte[] bytes = Encoding.ASCII.GetBytes(tagName);
            tag = (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
            return tag != 0;
        }

        protected void ArmMartialArtsFist(IItemBuilder items, WeaponSlot slot)
        {
            ArgumentNullException.ThrowIfNull(items);

            Profession profession = (Profession)Stats.GetOrZero(CharacterStat.Profession);
            int maSkill = Stats.GetOrOne(CharacterStat.MartialArts);

            (int lowId, int highId, int quality) = MartialArtsFistResolver.Resolve(profession, maSkill);
            Item fist = items.Create(lowId, highId, quality, ItemSource.Other);
            ArmFromItem(slot, fist);
            if (Weapons.TryGetValue(slot, out CharacterWeapon? armed) && armed != null)
            {
                armed.IsSyntheticFist = true;
                armed.RefreshEffectiveSpeeds();
            }
        }

        /// <summary>
        /// Picks each armed MA fist again for the Martial Arts skill as it stands now. A buff landing or running out
        /// (Moonmist), a debuff or a trained skill moves the fist's QL and tier the moment the skill moves. The slot is
        /// not re-armed: its swing clock carries on and only the damage, crit and delays follow the new fist.
        /// </summary>
        protected void RefreshMartialArtsFists(IItemBuilder items)
        {
            ArgumentNullException.ThrowIfNull(items);

            RefreshMartialArtsFist(items, WeaponSlot.MainHand);
            RefreshMartialArtsFist(items, WeaponSlot.CombinedMA);
        }

        void RefreshMartialArtsFist(IItemBuilder items, WeaponSlot slot)
        {
            if (!Weapons.TryGetValue(slot, out CharacterWeapon? armed) || armed is not { IsSyntheticFist: true, Item: Item current })
                return;

            Profession profession = (Profession)Stats.GetOrZero(CharacterStat.Profession);
            (int lowId, int highId, int quality) = MartialArtsFistResolver.Resolve(profession, Stats.GetOrOne(CharacterStat.MartialArts));
            if (current.LowId == lowId && current.HighId == highId && current.Quality == quality)
                return;

            Item fist = items.Create(lowId, highId, quality, ItemSource.Other);
            armed.Item = fist;
            armed.ConfigureBaseSpeeds(
                NormalizeDelayCentisecondsToSeconds(fist.GetStat(CharacterStat.AttackDelay), CharacterWeapon.DefaultAttackSpeedSeconds),
                NormalizeDelayCentisecondsToSeconds(fist.GetStat(CharacterStat.RechargeDelay), CharacterWeapon.DefaultRechargeSpeedSeconds));
        }

        /// <summary>
        /// Shared end of RebaseWeapons after hand slots are considered.
        /// </summary>
        protected void FinishWeaponRebase(IItemBuilder items, bool armedMain, bool armedOff, bool maCombined)
        {
            ArgumentNullException.ThrowIfNull(items);

            if (!armedMain && !armedOff)
            {
                ArmMartialArtsFist(items, WeaponSlot.MainHand);
                ResetAllWeaponAttacks();
                return;
            }

            if (maCombined)
                ArmMartialArtsFist(items, WeaponSlot.CombinedMA);

            ResetAllWeaponAttacks();
        }

        #region Appearance

        /// <summary>VisualFlags bit that shows a worn helmet (HeadMesh); the client's helmet toggle clears it (live
        /// 0x3F -> 0x3B, capture 2026-10-06T19:22:51Z).</summary>
        const int ShowHelmetVisualFlag = 0x04;
        const int ShowSocialVisualFlag = 0x20;
        const int SocialOnlyVisualFlag = 0x40;

        // Shoulder pad toggles (client OptionPanel Root.xml: VisualFlags bits 0, 1, 3 and 4).
        const int ShowRightShoulderVisualFlag = 0x01;
        const int ShowLeftShoulderVisualFlag = 0x02;
        const int DoubleLeftShoulderVisualFlag = 0x08;
        const int DoubleRightShoulderVisualFlag = 0x10;

        /// <summary>Mesh positions of the right and left shoulder attractors.</summary>
        const int RightShoulderPosition = 3;
        const int LeftShoulderPosition = 4;

        /// <summary>
        /// True when worn pieces stack by the player's rules (<see cref="WornMeshSet"/>); otherwise the last mesh at a
        /// position and layer wins, as for an NPC's equipment.
        /// </summary>
        protected virtual bool StacksWornMeshes => false;

        readonly Dictionary<int, int> _spawnTextures = new();
        readonly Dictionary<int, int> _wearTextures = new();
        readonly List<Mesh> _spawnMeshes = new();
        /// <summary>Worn meshes in wire order; a player's attractor pieces stack, several to a position.</summary>
        readonly List<Mesh> _wearMeshes = new();
        readonly Dictionary<int, Mesh> _handMeshes = new();
        readonly List<AOTextures> _textures = new();
        readonly List<Mesh> _meshes = new();
        TextureOverride[]? _textureOverrides;
        bool _appearanceViewStale = true;

        /// <summary>
        /// Texture places on the wire: spawn/template places overlaid by worn cloth.
        /// </summary>
        public IReadOnlyList<AOTextures> Textures
        {
            get
            {
                RefreshAppearanceView();
                return _textures;
            }
        }

        /// <summary>
        /// Meshes on the wire: spawn/template meshes, worn cloth, then hand weapons.
        /// </summary>
        public IReadOnlyList<Mesh> Meshes
        {
            get
            {
                RefreshAppearanceView();
                return _meshes;
            }
        }

        /// <summary>True once the wire appearance changed and no announce has claimed it yet.</summary>
        public bool AppearanceDirty { get; private set; }

        public bool ConsumeAppearanceDirty()
        {
            bool dirty = AppearanceDirty;
            AppearanceDirty = false;
            return dirty;
        }

        /// <summary>
        /// Template or authored-content texture, used by characters whose look is declared rather
        /// than derived from worn items.
        /// </summary>
        public void SetSpawnTexture(int place, int textureId)
        {
            if (place < 0)
                return;

            _spawnTextures[place] = textureId;
            _appearanceViewStale = true;
        }

        /// <summary>Template-authored material texture overrides (SCFU extended textures).</summary>
        public void SetTextureOverrides(IReadOnlyList<TextureOverride>? overrides)
        {
            _textureOverrides = overrides == null || overrides.Count == 0 ? null : CloneTextureOverrides(overrides);
        }

        /// <summary>Template or authored-content mesh.</summary>
        public void AddSpawnMesh(Mesh mesh)
        {
            _spawnMeshes.Add(mesh);
            _appearanceViewStale = true;
        }

        /// <summary>Hand weapon mesh, owned by the weapon pass of a rebase.</summary>
        protected bool SetHandMesh(int position, int meshId, int overrideTextureId)
        {
            var mesh = new Mesh
            {
                Position = (byte)position,
                Id = (uint)meshId,
                OverrideTextureId = overrideTextureId,
                Layer = (byte)MeshLayer.Equipment
            };

            if (_handMeshes.TryGetValue(position, out Mesh existing)
                && existing.Id == mesh.Id
                && existing.OverrideTextureId == mesh.OverrideTextureId
                && existing.Layer == mesh.Layer)
            {
                return false;
            }

            _handMeshes[position] = mesh;
            InvalidateAppearance();
            return true;
        }

        protected bool ClearHandMesh(int position)
        {
            if (!_handMeshes.Remove(position))
                return false;

            InvalidateAppearance();
            return true;
        }

        /// <summary>
        /// Pages whose OnWear spells drive this character's look, applied in order so a later page
        /// overrides an earlier one.
        /// </summary>
        protected abstract IEnumerable<Container> AppearanceWearPages { get; }

        protected bool ShowSocialAppearance => (VisualFlagsOrZero() & ShowSocialVisualFlag) != 0;

        /// <summary>A worn helmet shows unless the player turned it off; characters without VisualFlags always show it.</summary>
        bool ShowHelmetAppearance
        {
            get
            {
                int flags = Stats.Get(CharacterStat.VisualFlags);
                return StatCollection.IsUnset(flags) || (flags & ShowHelmetVisualFlag) != 0;
            }
        }

        protected bool SocialOnlyAppearance =>
            ShowSocialAppearance && (VisualFlagsOrZero() & SocialOnlyVisualFlag) != 0;

        int VisualFlagsOrZero()
        {
            int flags = Stats.Get(CharacterStat.VisualFlags);
            return StatCollection.IsUnset(flags) || flags < 0 ? 0 : flags;
        }

        /// <summary>
        /// Recomputes worn textures and meshes from <see cref="AppearanceWearPages"/>. Hand
        /// positions are untouched: those follow weapon stats in <see cref="RebaseWeapons"/>, which
        /// a stats-only rebase does not run.
        /// </summary>
        protected void RebaseWearAppearance()
        {
            var textures = new Dictionary<int, int>();
            var worn = new WornMeshSet(StacksWornMeshes);

            bool robe = false;
            int pageIndex = 0;
            foreach (Container page in AppearanceWearPages)
            {
                if (page == null)
                    continue;

                List<KeyValuePair<int, Item>>? covering = null;
                foreach (KeyValuePair<int, Item> slot in page.EnumerateSlots())
                {
                    ApplyWearAppearance(pageIndex, slot.Key, slot.Value, textures, worn);
                    bool isRobe = WearsRobe(slot.Value);
                    robe |= isRobe;
                    if (isRobe || IsBackSuit(slot.Key, slot.Value))
                        (covering ??= []).Add(slot);
                }

                // A robe or a back slot body suit covers everything under it on its page: its textures win over pieces in
                // later slots (the back slot comes before the chest, arms and legs).
                if (covering != null)
                {
                    foreach (KeyValuePair<int, Item> slot in covering)
                        ApplyWearAppearance(pageIndex, slot.Key, slot.Value, textures, worn);
                }

                pageIndex++;
            }

            int utility = 0;
            foreach (Item item in AppearanceBackMeshItems)
                ApplyBackMesh(utility++, item, worn);

            List<Mesh> meshes = worn.Resolve(Stats.Get(CharacterStat.VisualFlags));
            ApplyBuffHeadMeshes(meshes);

            if (robe == _wearRobe && SameWearAppearance(textures, meshes))
                return;

            _wearRobe = robe;

            _wearTextures.Clear();
            foreach (KeyValuePair<int, int> texture in textures)
                _wearTextures[texture.Key] = texture.Value;

            _wearMeshes.Clear();
            _wearMeshes.AddRange(meshes);

            InvalidateAppearance();
        }

        void ApplyBuffHeadMeshes(List<Mesh> meshes)
        {
            // Live AppearanceUpdate (Borealis, 2026-11-03): a buff's HeadMesh occupies the helmet layer;
            // the character's base head remains underneath. Rebuilding restores current equipment when it ends.
            foreach (Buff buff in _buffs)
            {
                foreach (ItemSpell spell in buff.ModifierSpells)
                {
                    if (!spell.Is(FunctionType.HeadMesh)
                        || !ItemTemplate.MeetsRequirements(spell.Requirements, stat => Stats.Get(stat), ResolveRequirement)
                        || !spell.TryReadMesh(out int meshId, out int overrideTextureId) || meshId <= 0)
                        continue;

                    meshes.RemoveAll(mesh => mesh.Position == 0 && mesh.Layer == (byte)MeshLayer.Helmet);
                    int before = meshes.FindIndex(mesh => mesh.Position > 0
                        || (mesh.Position == 0 && mesh.Layer > (byte)MeshLayer.Helmet));
                    meshes.Insert(before < 0 ? meshes.Count : before, new Mesh
                    {
                        Position = 0,
                        Id = (uint)meshId,
                        OverrideTextureId = overrideTextureId,
                        Layer = (byte)MeshLayer.Helmet
                    });
                }
            }
        }

        /// <summary>True when the robe flag is shown for this character's worn look.</summary>
        bool _wearRobe;

        /// <summary>True while a worn robe gives the character the robe body shape.</summary>
        public bool WearsRobeShape => _wearRobe;

        /// <summary>A worn ChangeBodyMesh "robe" whose requirements pass (the robe body shape).</summary>
        bool WearsRobe(Item item)
        {
            foreach (ItemSpell spell in item.WearSpells)
            {
                if (spell.Is(FunctionType.ChangeBodyMesh)
                    && spell.Arguments.Count > 0
                    && string.Equals(spell.Arguments[0]?.ToString()?.TrimEnd('\0'), "robe", StringComparison.OrdinalIgnoreCase)
                    && spell.MeetsRequirements(Stats))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// A body suit worn in a player's back slot (armor or social): no mesh, only Texture spells for the places it covers
        /// (Santa Suit 301762, Standard Bureaucrat Suit 160707). It covers clothing as a robe does, but keeps the body shape.
        /// NPC equipment is keyed by free slot, so its slot numbers say nothing.
        /// </summary>
        bool IsBackSuit(int slot, Item item)
        {
            if (!StacksWornMeshes || !IsBodySlot(slot))
                return false;

            foreach (ItemSpell spell in item.WearSpells)
            {
                if (spell.Is(FunctionType.Texture) && spell.MeetsRequirements(Stats))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The wear slot whose mesh placement an item in <paramref name="slot"/> of its page takes; a player's pages
        /// are keyed by wear slot already.
        /// </summary>
        protected virtual int AppearanceWearSlot(int slot, Item item) => slot;

        void ApplyWearAppearance(
            int page,
            int slot,
            Item item,
            Dictionary<int, int> textures,
            WornMeshSet worn)
        {
            slot = AppearanceWearSlot(slot, item);
            int attractor = 0;
            foreach (ItemSpell spell in item.WearSpells)
            {
                if (!spell.MeetsRequirements(Stats))
                    continue;

                if (spell.Is(FunctionType.Texture))
                {
                    if (spell.TryReadTexture(out int place, out int textureId) && place >= 0 && textureId > 0)
                        textures[place] = textureId;

                    continue;
                }

                if (spell.Is(FunctionType.HeadMesh) && !ShowHelmetAppearance)
                    continue;

                if (!TryReadWearMesh(slot, item, spell, out Mesh mesh))
                    continue;

                WornMeshKind kind = spell.Is(FunctionType.AttractorMesh) ? WornMeshKind.Attractor
                    : spell.Is(FunctionType.HeadMesh) ? WornMeshKind.Helmet
                    : WornMeshKind.Piece;
                worn.Add(page, slot, attractor, mesh, kind);
                if (kind == WornMeshKind.Attractor)
                    attractor++;

                // A body item's Shouldermesh dresses both shoulders: live sends it at positions 3 and 4 (tank armor
                // 28735 family, capture 2026-10-06T18:44:27Z).
                if (spell.Is(FunctionType.Shouldermesh) && IsBodySlot(slot))
                    worn.Add(page, slot, 0, WithPosition(mesh, LeftShoulderPosition), kind);
                // A shoulder-slot Shouldermesh pad may also show on the other shoulder (its side's "double" toggle,
                // decided in Resolve). The client reads none of the pad bits; the server's mesh list is the look (bug
                // 1022: Frozen Shoulderpads 269896 is right-shoulder only and doubles onto the left). Shoulder-slot
                // BackMesh props (Wen-Wens, Floating Ghost Light 293162, parrots, torches) keep a single mesh, on the back.
                else if (StacksWornMeshes && spell.Is(FunctionType.Shouldermesh)
                         && ShoulderSlotPosition(slot) is int shoulder && mesh.Position == shoulder)
                {
                    int other = shoulder == RightShoulderPosition ? LeftShoulderPosition : RightShoulderPosition;
                    worn.Add(page, slot, attractor, WithPosition(mesh, other), kind, mirrorOf: shoulder);
                }
            }
        }

        static Mesh WithPosition(Mesh mesh, int position) => new()
        {
            Position = (byte)position,
            Id = mesh.Id,
            OverrideTextureId = mesh.OverrideTextureId,
            Layer = mesh.Layer
        };

        /// <summary>The mesh position of a shoulder wear slot (armor 20/22, social 52/54); null for any other slot.</summary>
        static int? ShoulderSlotPosition(int slot) => (slot >= SocialSlotBase ? slot - SocialSlotOffset : slot) switch
        {
            20 => RightShoulderPosition,
            22 => LeftShoulderPosition,
            _ => null
        };

        /// <summary>Social wear slots are the armor slots plus 32 (armor 17-31, social 49-63).</summary>
        const int SocialSlotOffset = 32;
        const int SocialSlotBase = 49;

        enum WornMeshKind
        {
            /// <summary>Body, back and shoulder pieces (Mesh, BackMesh, Shouldermesh).</summary>
            Piece,

            /// <summary>AttractorMesh props: eyewear, pads and other pieces hung on an attractor.</summary>
            Attractor,

            /// <summary>HeadMesh: a helmet in place of the head.</summary>
            Helmet
        }

        /// <summary>
        /// The worn meshes of one rebuild, and which of them stack. For a player:
        /// <list type="bullet">
        /// <item>AttractorMesh props stack: an armor and a social pair of glasses both show.</item>
        /// <item>Other pieces stack across slots, but the social item replaces the armor item in the same slot (a social
        /// back item's BackMesh over the armor back item's).</item>
        /// <item>One helmet: the social one wins. A shown helmet hides the head's attractor props.</item>
        /// <item>Shoulders follow the pad toggles: a shoulder-slot pad also shows on the other shoulder while its side's
        /// "double" toggle is on and nothing is worn in the other shoulder slot; a side's "visible" toggle off hides the
        /// item worn in that shoulder slot and any copy doubled onto that shoulder.</item>
        /// </list>
        /// Otherwise (an NPC) the last mesh at a position and layer wins.
        /// </summary>
        sealed class WornMeshSet(bool stacks)
        {
            // MirrorOf: the shoulder position a doubled pad comes from (0 for any other mesh). Source: the shoulder slot
            // the item is worn in, as its mesh position (0 for any other slot); both the item's meshes carry it.
            readonly List<(string Key, Mesh Mesh, WornMeshKind Kind, int MirrorOf, int Source)> _entries = new();

            public void Add(int page, int slot, int index, Mesh mesh, WornMeshKind kind, int mirrorOf = 0)
            {
                int source = stacks ? ShoulderSlotPosition(slot) ?? 0 : 0;
                bool mirror = mirrorOf != 0;
                string key;
                if (!stacks)
                    key = mesh.Position + ":" + mesh.Layer;
                else if (kind == WornMeshKind.Attractor)
                    key = "A:" + page + ":" + slot + ":" + mesh.Position + ":" + index + (mirror ? ":m" : string.Empty);
                else if (kind == WornMeshKind.Helmet)
                    key = "H:" + mesh.Position + ":" + mesh.Layer;
                else
                    key = "S:" + (slot >= SocialSlotBase ? slot - SocialSlotOffset : slot) + ":" + mesh.Position + ":"
                          + mesh.Layer + (mirror ? ":m" : string.Empty);

                int existing = _entries.FindIndex(entry => entry.Key == key);
                if (existing >= 0)
                    _entries[existing] = (key, mesh, kind, mirrorOf, source);
                else
                    _entries.Add((key, mesh, kind, mirrorOf, source));
            }

            /// <summary>A utility slot's BackMesh: stacks with every other back piece.</summary>
            public void AddUtility(int utility, Mesh mesh)
                => Add(page: -1, slot: -1 - utility, index: 0, mesh, WornMeshKind.Piece);

            public List<Mesh> Resolve(int visualFlags)
            {
                var meshes = new List<Mesh>(_entries.Count);
                if (!stacks)
                {
                    foreach ((string _, Mesh mesh, WornMeshKind _, int _, int _) in _entries)
                        meshes.Add(mesh);
                    return meshes;
                }

                bool helmet = _entries.Exists(entry => entry.Kind == WornMeshKind.Helmet);
                bool unset = StatCollection.IsUnset(visualFlags);
                bool showRight = unset || (visualFlags & ShowRightShoulderVisualFlag) != 0;
                bool showLeft = unset || (visualFlags & ShowLeftShoulderVisualFlag) != 0;
                // "Double right" lets a right-slot pad also show on the left; "double left" the same for a left-slot pad
                // on the right.
                bool doubleRight = unset || (visualFlags & DoubleRightShoulderVisualFlag) != 0;
                bool doubleLeft = unset || (visualFlags & DoubleLeftShoulderVisualFlag) != 0;

                // A shoulder slot with its own worn mesh keeps it: the other side's pad doubles only onto an empty one.
                bool rightWorn = _entries.Exists(entry => entry.MirrorOf == 0 && entry.Source == RightShoulderPosition);
                bool leftWorn = _entries.Exists(entry => entry.MirrorOf == 0 && entry.Source == LeftShoulderPosition);

                foreach ((string _, Mesh mesh, WornMeshKind kind, int mirrorOf, int source) in _entries)
                {
                    if (helmet && kind == WornMeshKind.Attractor && mesh.Position == 0)
                        continue;

                    if (mirrorOf != 0)
                    {
                        // A doubled copy sits on the other shoulder: that side's visible toggle decides it.
                        bool show = mirrorOf == RightShoulderPosition
                            ? doubleRight && !leftWorn && showLeft
                            : doubleLeft && !rightWorn && showRight;
                        if (!show)
                            continue;
                    }
                    // A side's visible toggle off hides the item in that shoulder slot.
                    else if ((source == RightShoulderPosition && !showRight)
                             || (source == LeftShoulderPosition && !showLeft))
                        continue;

                    meshes.Add(mesh);
                }

                return meshes;
            }
        }

        static bool IsBodySlot(int slot) => slot is 19 or 51;

        /// <summary>
        /// Armor page back slot (ArmorSlots.Back 3 + 16; 20 is the right shoulder). A utility item's BackMesh goes
        /// where a back item's mesh does: position 5.
        /// </summary>
        const int BackSlot = 19;

        /// <summary>Items outside <see cref="AppearanceWearPages"/> whose worn BackMesh still shows (a player's utility slots).</summary>
        protected virtual IEnumerable<Item> AppearanceBackMeshItems => [];

        void ApplyBackMesh(int utility, Item item, WornMeshSet worn)
        {
            foreach (ItemSpell spell in item.WearSpells)
            {
                if (spell.Is(FunctionType.BackMesh) && spell.MeetsRequirements(Stats)
                    && TryReadWearMesh(BackSlot, item, spell, out Mesh mesh))
                    worn.AddUtility(utility, mesh);
            }
        }

        /// <summary>The lowest Texture record id in the resource database (type 1010004); anything below is not a texture.</summary>
        const int LowestTextureRecordId = 5942;

        static bool TryReadWearMesh(int slot, Item item, ItemSpell spell, out Mesh mesh)
        {
            mesh = default;

            MeshLayer layer;
            if (spell.Is(FunctionType.AttractorMesh))
            {
                // Live SCFU stacks an attractor below the head instead of replacing it.
                layer = MeshLayer.Head;
            }
            else if (spell.Is(FunctionType.HeadMesh))
            {
                layer = MeshLayer.Helmet;
            }
            else if (spell.Is(FunctionType.Mesh)
                || spell.Is(FunctionType.BackMesh)
                || spell.Is(FunctionType.Shouldermesh))
            {
                // Body, back and shoulder pieces go on layer 0, listed ahead of the base mesh they cover (live
                // AppearanceUpdate, capture 2026-10-06T18:44:27Z).
                layer = MeshLayer.Head;
            }
            else
            {
                return false;
            }

            if (!spell.TryReadMesh(out int meshId, out int overrideTextureId) || meshId <= 0)
                return false;
            if (!TryResolveMeshPosition(slot, spell, out int position))
                return false;

            // A mesh spell's Texture argument is an override only when it names a texture record. Small values (the
            // ICC Peacekeeper Shoulderpad 286450 carries Texture 2) are not textures, and live sends override 0 for
            // them (retail ICC Shuttle Guard SCFU, capture 2026-10-22T19:17Z: shoulder mesh 286446, override 0).
            if (overrideTextureId > 0 && overrideTextureId < LowestTextureRecordId)
                overrideTextureId = 0;

            mesh = new Mesh
            {
                Position = (byte)position,
                Id = (uint)meshId,
                OverrideTextureId = overrideTextureId,
                Layer = (byte)layer
            };
            return true;
        }

        /// <summary>
        /// Wear page slot numbers are the client placements (armor 17-31, social 49-63), so the slot
        /// gives the mesh position directly. Hands are excluded; weapon stats own those.
        /// </summary>
        static bool TryResolveMeshPosition(int slot, ItemSpell spell, out int position)
        {
            // A hood or helmet sits on the head whichever slot carries it: Reverend Robe (monster wear) 161729 is worn
            // in the body slot 19 and its HeadMesh 161719 is the hood. Hands stay excluded.
            if (slot is not (6 or 8 or 56 or 58) && (spell.Is(FunctionType.HeadMesh) || spell.Is(FunctionType.AttractorMesh)))
            {
                position = 0;
                return true;
            }

            // A BackMesh cut per breed or sex is fitted to the body's back and sits on the back attractor whichever slot
            // carries it: Press Gear 158681 (right shoulder, backpack_*_pressgear), Father Time Hood 296502 and Social
            // Armor 001 285517 (head or back). A free prop worn on a shoulder (Floating Ghost Light 293162, torches,
            // Wen-Wens) hangs there too: retail spawns list 31 such meshes at 5 and none at a shoulder (bug 372). A free
            // prop in the head slot keeps the head attractor.
            if (slot is not (6 or 8 or 56 or 58) && spell.Is(FunctionType.BackMesh)
                && (ShoulderSlotPosition(slot) != null || IsBodyFitted(spell)))
            {
                position = BackPosition;
                return true;
            }

            switch (slot)
            {
                case 18:
                case 50:
                    position = 0;
                    return true;
                case 19:
                case 51:
                    // Body slot: the body mesh at 5; its Shouldermesh starts at 3 (and is mirrored to 4).
                    position = spell.Is(FunctionType.Shouldermesh) ? 3 : 5;
                    return true;
                case 20:
                case 52:
                    position = 3;
                    return true;
                case 22:
                case 54:
                    position = 4;
                    return true;
                case 6:
                case 8:
                case 56:
                case 58:
                    position = 0;
                    return false;
                default:
                    if (spell.Is(FunctionType.BackMesh))
                    {
                        position = BackPosition;
                        return true;
                    }

                    if (spell.Is(FunctionType.Shouldermesh))
                    {
                        position = 3;
                        return true;
                    }

                    position = 0;
                    return false;
            }
        }

        /// <summary>The back attractor's mesh position.</summary>
        const int BackPosition = 5;

        /// <summary>True when the spell's criteria read breed or sex: its mesh is one of a per-body-shape set.</summary>
        static bool IsBodyFitted(ItemSpell spell)
        {
            foreach (ItemRequirement requirement in spell.Requirements)
            {
                if ((CharacterStat)requirement.StatNumber is CharacterStat.Breed or CharacterStat.Sex
                    or CharacterStat.VisualBreed or CharacterStat.VisualSex)
                    return true;
            }

            return false;
        }

        bool SameWearAppearance(Dictionary<int, int> textures, List<Mesh> meshes)
        {
            if (textures.Count != _wearTextures.Count || meshes.Count != _wearMeshes.Count)
                return false;

            foreach (KeyValuePair<int, int> texture in textures)
            {
                if (!_wearTextures.TryGetValue(texture.Key, out int current) || current != texture.Value)
                    return false;
            }

            for (int i = 0; i < meshes.Count; i++)
            {
                Mesh current = _wearMeshes[i];
                Mesh next = meshes[i];
                if (current.Position != next.Position || current.Layer != next.Layer
                    || current.Id != next.Id || current.OverrideTextureId != next.OverrideTextureId)
                    return false;
            }

            return true;
        }

        void InvalidateAppearance()
        {
            _appearanceViewStale = true;
            AppearanceDirty = true;
        }

        void RefreshAppearanceView()
        {
            if (!_appearanceViewStale)
                return;

            _appearanceViewStale = false;

            _textures.Clear();
            if (_spawnTextures.Count > 0 || _wearTextures.Count > 0)
            {
                var places = new SortedSet<int>(_spawnTextures.Keys);
                foreach (int place in _wearTextures.Keys)
                    places.Add(place);

                foreach (int place in places)
                {
                    int textureId = _wearTextures.TryGetValue(place, out int worn)
                        ? worn
                        : _spawnTextures[place];
                    _textures.Add(new AOTextures(place, textureId));
                }
            }

            // Live order (AppearanceUpdate, capture 2026-10-06T18:44:27Z): by position; at each position the worn
            // meshes first, then the base meshes, which stay listed underneath on layer 0. On other layers (a helmet
            // over the head) the worn mesh still replaces the base one.
            _meshes.Clear();
            var positions = new SortedSet<int>(_spawnMeshes.Select(mesh => (int)mesh.Position));
            foreach (Mesh worn in _wearMeshes)
                positions.Add(worn.Position);

            foreach (int position in positions)
            {
                // Stable by layer, so stacked pieces keep their wear order.
                foreach (Mesh worn in _wearMeshes.Where(mesh => mesh.Position == position).OrderBy(mesh => mesh.Layer))
                    _meshes.Add(worn);

                foreach (Mesh mesh in _spawnMeshes)
                {
                    if (mesh.Position == position
                        && (mesh.Layer == 0
                            || !_wearMeshes.Exists(worn => worn.Position == mesh.Position && worn.Layer == mesh.Layer)))
                        _meshes.Add(mesh);
                }
            }

            foreach (KeyValuePair<int, Mesh> mesh in _handMeshes.OrderBy(entry => entry.Key))
                _meshes.Add(mesh.Value);
        }

        #endregion

        public List<int> UploadedNanoIds { get; } = new();

        readonly List<int> _dirtyUploadedNanoIds = [];
        readonly object _uploadedNanoDirtyGate = new();

        public bool HasDirtyUploadedNanos
        {
            get
            {
                lock (_uploadedNanoDirtyGate)
                    return _dirtyUploadedNanoIds.Count > 0;
            }
        }

        /// <summary>Adds <paramref name="nanoId"/> when missing. Returns false for invalid or duplicate ids.</summary>
        public bool TryAddUploadedNano(int nanoId)
        {
            if (nanoId <= 0 || UploadedNanoIds.Contains(nanoId))
                return false;

            UploadedNanoIds.Add(nanoId);
            return true;
        }

        public void MarkUploadedNanoDirty(int nanoId)
        {
            if (nanoId <= 0)
                return;

            lock (_uploadedNanoDirtyGate)
            {
                if (!_dirtyUploadedNanoIds.Contains(nanoId))
                    _dirtyUploadedNanoIds.Add(nanoId);
            }
        }

        public int[] DrainDirtyUploadedNanos()
        {
            lock (_uploadedNanoDirtyGate)
            {
                if (_dirtyUploadedNanoIds.Count == 0)
                    return [];

                int[] drained = _dirtyUploadedNanoIds.ToArray();
                _dirtyUploadedNanoIds.Clear();
                return drained;
            }
        }

        public void RestoreDirtyUploadedNanos(IReadOnlyList<int> nanoIds)
        {
            ArgumentNullException.ThrowIfNull(nanoIds);

            lock (_uploadedNanoDirtyGate)
            {
                for (int i = 0; i < nanoIds.Count; i++)
                {
                    int nanoId = nanoIds[i];
                    if (nanoId > 0 && !_dirtyUploadedNanoIds.Contains(nanoId))
                        _dirtyUploadedNanoIds.Add(nanoId);
                }
            }
        }

        /// <summary>
        /// Equipped-hand WeaponItemFullUpdate messages for observers (after SCFU).
        /// Default empty; <see cref="Player"/> and <see cref="NpcCharacter"/> override.
        /// </summary>
        public virtual List<WeaponItemFullUpdateMessage> BuildWeaponInstanceMessages()
            => new();

        /// <summary>
        /// The WeaponInstance id a wielded weapon is announced under. A weapon with its own WeaponInstance identity is
        /// announced under it, as retail does (zone-in capture 2026-10-23: WeaponItemFullUpdate C74A:25ED9085 with
        /// Energy 50, then FullCharacter's slot 6 naming the same identity), so the client puts the clip on the weapon its
        /// inventory holds and Reload / AttackInfo update it. Anything else gets an id allocated once per playfield and
        /// reused, so the owner's client never holds an id the server has moved past.
        /// </summary>
        int HandWeaponInstanceId(Item item)
        {
            if (item.Identity.Type == IdentityType.WeaponInstance && item.Identity.Instance > 0)
            {
                item.WeaponInstanceIdentity = item.Identity;
                return item.Identity.Instance;
            }

            if (Playfield == null)
                return item.InstanceId;

            int playfield = Playfield.PlaceId;
            if (item.WeaponInstanceIdentity is Identity known && item.WeaponInstancePlayfield == playfield)
                return known.Instance;

            int id = Playfield.AllocateWeaponInstanceId();
            item.WeaponInstanceIdentity = new Identity { Type = IdentityType.WeaponInstance, Instance = id };
            item.WeaponInstancePlayfield = playfield;
            return id;
        }

        /// <summary>
        /// Builds one WeaponInstance for an equipped hand-slot item, or null when it should not be announced.
        /// Only a visible weapon (non-zero weapon mesh on that hand) is sent.
        /// Fists and invisible NPC tag weapons are omitted — AttackInfo/SAW carry those hits.
        /// </summary>
        protected WeaponItemFullUpdateMessage? TryBuildWeaponItemFullUpdate(
            Item item,
            int equipmentSlot,
            CharacterWeapon? armed = null,
            bool visibleHand = false,
            Identity? carriedIdentity = null)
        {
            if (carriedIdentity != null)
            {
                // A carried (not wielded) weapon announced under its own identity: live sends one per carried weapon
                // before FullCharacter (capture 2026-10-06T21:00:38Z).
                if (!item.IsWieldableCombatWeapon())
                    return null;
            }
            else
            {
                if (!AttackInfoRules.HasVisibleWeaponMesh(item, equipmentSlot))
                    return null;
                if (visibleHand && !item.IsWieldableCombatWeapon())
                    return null;
                if (!visibleHand && !AttackInfoRules.ShouldAnnounceWeaponItemFullUpdate(item, armed))
                    return null;
            }

            int weaponInstanceId = carriedIdentity?.Instance ?? HandWeaponInstanceId(item);
            int playfieldId = Playfield != null ? Playfield.ClientPlayfieldId : 0;

            // Energy is the clip's rounds (retail: 24 on a part-spent gun). The client only tracks the clip of a weapon
            // that has the stat, and AttackInfo / Reload then keep it current (WeaponAmmo).
            uint energy = this is Player && WeaponAmmo.UsesAmmo(item) ? (uint)WeaponAmmo.Rounds(item) : 0;

            int flags = item.Flags > 0 ? item.Flags : 0x403;
            int multipleCount = item.StackCount > 0 ? item.StackCount : 1;
            var stats = new List<GameTuple<Stat, int>>
            {
                StatTuple(CharacterStat.Flags, flags),
                StatTuple(CharacterStat.StaticInstance, item.LowId),
                StatTuple(CharacterStat.ACGItemLevel, item.Quality),
                StatTuple(CharacterStat.ACGItemTemplateID, item.LowId),
                StatTuple(CharacterStat.ACGItemTemplateID2, item.HighId),
                StatTuple(CharacterStat.MultipleCount, multipleCount),
                StatTuple(CharacterStat.Energy, unchecked((int)energy))
            };

            int attackDelay = item.GetStat(CharacterStat.AttackDelay);
            if (attackDelay > 0)
                stats.Add(StatTuple(CharacterStat.AttackDelay, attackDelay));

            int rechargeDelay = item.GetStat(CharacterStat.RechargeDelay);
            if (rechargeDelay > 0)
                stats.Add(StatTuple(CharacterStat.RechargeDelay, rechargeDelay));

            int damageType = item.GetStat(CharacterStat.DamageType);
            if (damageType > 0)
                stats.Add(StatTuple(CharacterStat.DamageType, damageType));

            // A temporary weapon's time left: the client counts it down in the item's info (team request 221).
            if (item.ExpiresAtUtc is DateTime expires)
                stats.Add(StatTuple(CharacterStat.TimeExist, TemporaryItems.TimeLeftHundredths(expires, DateTime.UtcNow)));

            return new WeaponItemFullUpdateMessage
            {
                Identity = new Identity
                {
                    Type = IdentityType.WeaponInstance,
                    Instance = weaponInstanceId
                },
                Unknown = 0,
                Version = 0x0b,
                Owner = new Identity
                {
                    Type = IdentityType.SimpleChar,
                    Instance = Identity.Instance
                },
                Playfield = playfieldId,
                StateMachine = new Identity
                {
                    Type = (IdentityType)0x000F424F,
                    Instance = 0
                },
                // The two bytes after the state machine: the inventory id, then the slot.
                InventoryId = 0x01,
                CurrBodyLocation = (byte)(equipmentSlot & 0xff),
                Stats = stats.ToArray(),
                Blob = []
            };
        }

        static GameTuple<Stat, int> StatTuple(CharacterStat stat, int value) => new((Stat)stat, value);

        /// <summary>
        /// Builds an AppearanceUpdate from current textures, meshes, and visual flags.
        /// </summary>
        public AppearanceUpdateMessage BuildAppearanceUpdateMessage()
        {
            int visualFlags = Stats.Get(CharacterStat.VisualFlags);
            int headMesh = Stats.Get(CharacterStat.HeadMesh);
            bool isNpc = !IsPlayer;
            short wireVisualFlags = StatCollection.IsUnset(visualFlags)
                ? (isNpc ? (short)31 : (short)0)
                : (short)visualFlags;

            return new AppearanceUpdateMessage
            {
                Identity = Identity,
                Unknown = 0,
                Textures = BuildTextures(isNpc),
                Meshes = BuildMeshes(headMesh),
                VisualFlags = wireVisualFlags,
                // 1 while a worn robe (ChangeBodyMesh "robe", e.g. Medical Cloak 120628) shows: live AppearanceUpdate
                // 2026-10-06T19:14:30Z.
                Unknown1 = (byte)(_wearRobe ? 1 : 0)
            };
        }

        /// <summary>
        /// Builds the CharacterAction InfoRequest response for this character.
        /// </summary>
        public abstract InfoPacketMessage BuildInfoPacket();

        /// <summary>
        /// The InfoRequest response as <paramref name="viewer"/> sees it: a player's own info carries what only they see
        /// (their personal tower modifiers); everyone else gets <see cref="BuildInfoPacket()"/>.
        /// </summary>
        public virtual InfoPacketMessage BuildInfoPacketFor(Character viewer) => BuildInfoPacket();

        protected InfoPacketMessage BuildCharacterInfoPacket(byte n3Unknown, InfoPacketType type, string firstName, string lastName)
        {
            int level = Stats.GetOrOne(CharacterStat.Level);
            // Others see the visual profession (False Profession disguises); it follows Profession when not overridden.
            int visualProfession = ClampProfession(Stats.GetOrZero(CharacterStat.VisualProfession));
            if (visualProfession == 0)
                visualProfession = ClampProfession(Stats.GetOrZero(CharacterStat.Profession));
            int profession = visualProfession;
            int health = Math.Max(0, Stats.GetOrZero(CharacterStat.Health));
            int maxHealth = Math.Max(1, Stats.GetOrZero(CharacterStat.MaxHealth));
            if (health > maxHealth)
                health = maxHealth;

            return new InfoPacketMessage
            {
                Identity = Identity,
                Unknown = n3Unknown,
                Info = new InfoPacket
                {
                    Flags = (byte)type,
                    Unknown1 = 0x01,
                    Profession = ClampToByte(profession),
                    ProfessionLevel = ClampToByte(level),
                    TitleLevel = ClampToByte(Stats.GetOrOne(CharacterStat.TitleLevel)),
                    VisualProfession = ClampToByte(visualProfession),
                    // Retail GUI.dll divides this field by 100 before formatting "%.02f%%".
                    SideXpBonus = IsPlayer ? checked((ushort)Math.Round(SideXpBonusPercent * 100, MidpointRounding.AwayFromZero)) : (ushort)0,
                    Health = health,
                    MaxHealth = maxHealth,
                    Taunt = 0,
                    Clan = 0,
                    FirstName = firstName ?? string.Empty,
                    LastName = lastName ?? string.Empty,
                    TitleName = string.Empty,
                    Info = string.Empty,
                    InvadersKilled = Stats.GetOrZero(CharacterStat.InvadersKilled),
                    KilledByInvaders = Stats.GetOrZero(CharacterStat.KilledByInvaders),
                    AlienLevel = Stats.GetOrZero(CharacterStat.AlienLevel)
                }
            };
        }

        /// <summary>
        /// The Flags (stat 0) bits every retail NPC spawns with, whatever its template holds: Fragmented Soul, Workman
        /// Striker, Filth Flea, Infector, Redundant Scan and others in a retail capture all send CharacterFlags 0x10081201
        /// = Visible | TellCollision | Stationary | WantCollision | CanBeAttacked, while their templates hold 0.
        /// TellCollision and WantCollision make the client track the NPC's collisions; without them a client never
        /// registers an NPC walking into a door, so the door stays shut on screen. CanBeAttacked is added only for an
        /// attackable NPC (every captured one was a mob).
        /// </summary>
        const int RetailNpcCharacterFlags = (int)(AORebirth.Enums.ItemFlags.Visible
            | AORebirth.Enums.ItemFlags.TellCollision
            | AORebirth.Enums.ItemFlags.Stationary
            | AORebirth.Enums.ItemFlags.WantCollision);

        /// <summary>
        /// Flags (stat 0) bit the client reads as "never turn to face the fight target": its fight state holds the facing
        /// timer at 0 while the bit is set (Gamecode 1007be77, flag test 10003d5b). The Punching Bag's template Flags
        /// 0x100e1201 carry it; a NoRotate NPC (<see cref="KeepsHeading"/>) gets it so the client keeps its heading too.
        /// </summary>
        internal const int ClientNoTurnFlag = 0x00040000;

        /// <summary>The complete Flags stat sent to clients, including the NPC spawn defaults.</summary>
        protected internal int GetClientCharacterFlags()
        {
            int flags = Stats.Get(CharacterStat.Flags);
            if (this is NpcCharacter npc)
            {
                flags = (StatCollection.IsUnset(flags) ? 0 : flags) | RetailNpcCharacterFlags;
                if (npc.Attackable)
                    flags |= (int)AORebirth.Enums.ItemFlags.CanBeAttacked;
                if (npc.KeepsHeading)
                    flags |= ClientNoTurnFlag;
            }
            if (Stats.TryGetValue(CharacterStat.GmLevel, out int gmLevel) && gmLevel > 0)
            {
                flags &= ~(int)CharacterFlags.Unknown9;
                flags |= (int)CharacterFlags.HasBlueName;
            }
            return flags;
        }

        /// <summary>
        /// Builds a SimpleCharFullUpdate (SCFU) spawn packet from current character state.
        /// Structure follows ZoneEngine SimpleCharFullUpdate.ConstructMessage without capture/runtime special cases.
        /// </summary>
        public override SimpleCharFullUpdateMessage BuildSpawnMessage()
        {
            int visualFlags = Stats.Get(CharacterStat.VisualFlags);
            // Social cloth/mesh path not implemented yet.
            // bool socialOnly = (visualFlags & 0x40) != 0;
            // bool showSocial = (visualFlags & 0x20) != 0;

            int playfieldId = Playfield != null ? Playfield.ClientPlayfieldId : 0;

            // Predicted movement not implemented; use current transform.
            MsgVector3 coordinates = Position ?? new MsgVector3();
            MsgQuaternion heading = Rotation ?? new MsgQuaternion();

            string? name = Name;
            int characterFlags = GetClientCharacterFlags();

            int maxHealth = Stats.GetOrZero(CharacterStat.MaxHealth);
            int currentHealth = Stats.GetOrZero(CharacterStat.Health);
            int monsterData = Stats.Get(CharacterStat.MonsterData);
            // No Scale stat is full size (100). MonsterScale is at least 1 and fits the wire field: a shrink buff on a small
            // body (Super Cool Lizard 295697, Scale -90 on a base of 50) took it to -40, and the spawn validator refused
            // the player's login over it.
            int scale = Stats.TryGetValue(CharacterStat.Scale, out int heldScale) && !StatCollection.IsUnset(heldScale)
                ? Stats.Get(CharacterStat.Scale)
                : DefaultMonsterScale;
            int monsterScale = Math.Clamp(scale, 1, short.MaxValue);

            int petMasterInstance = Stats.Get(CharacterStat.PetMaster);
            int headMesh = Stats.Get(CharacterStat.HeadMesh);
            int runSpeedBase = Stats.GetOrZero(CharacterStat.RunSpeed, StatDetail.Base);
            int npcFamily = Stats.Get(CharacterStat.NPCFamily);
            int losHeight = Stats.GetOrZero(CharacterStat.LOSHeight);
            // Every non-player gets the NPC character info. NPCFamily 0 is a real family (Newland Militia Guard and
            // 78 other templates); sending those as a PC made the client never show them.
            bool isNpc = !IsPlayer;
            if (StatCollection.IsUnset(npcFamily))
                npcFamily = 0;

            // Unset VisualFlags truncates to 722 on the wire; live NPC SCFUs use 31.
            short wireVisualFlags = StatCollection.IsUnset(visualFlags)
                ? (isNpc ? (short)31 : (short)0)
                : (short)visualFlags;

            int race = Stats.Get(CharacterStat.Race, StatDetail.Base);
            int expansions = Stats.Get(CharacterStat.Expansion);

            var scfu = new SimpleCharFullUpdateMessage
            {
                Identity = Identity,
                Version = 58,
                PlayfieldId = playfieldId,
                Position = coordinates,
                Heading = heading,
                Appearance = new Appearance
                {
                    Side = (Side)Stats.GetOrZero(CharacterStat.Side, StatDetail.Base),
                    Fatness = (Fatness)Stats.GetOrZero(CharacterStat.Fatness, StatDetail.Base),
                    Breed = (Breed)Stats.GetOrZero(CharacterStat.Breed, StatDetail.Base),
                    Gender = (Gender)Stats.GetOrZero(CharacterStat.Sex, StatDetail.Base),
                    // Unset race defaults to 1 (not 0) for a valid Appearance.
                    Race = (uint)(StatCollection.IsUnset(race) ? 1 : race)
                },
                Name = name,
                CharacterFlags = (CharacterFlags)characterFlags,
                AccountFlags = (short)Stats.GetOrZero(CharacterStat.AccountFlags),
                Expansions = StatCollection.IsUnset(expansions)
                    ? (isNpc ? (short)3 : (short)0)
                    : (short)expansions,
                Level = (short)Stats.GetOrZero(CharacterStat.Level),
                MonsterScale = (short)monsterScale,
                VisualFlags = wireVisualFlags,
                // The byte after VisualFlags is the body shape (Gamecode.dll 0x1007813a reads it into SimpleChar+0x208,
                // as AppearanceUpdate's robe byte does in 0x1007199f): 1 while a worn robe shows.
                VisibleTitle = (byte)(_wearRobe ? 1 : 0),
                RunSpeedBase = (short)runSpeedBase,
                Flags2 = 0,
                ScfuUnk2 = 0,
                ActiveNanos = BuildActiveNanos(),
                Waypoints = WaypointList(Motor.CopyRemainingWaypoints()),
                TextureOverrides = CopyTextureOverrides(),
                Textures = BuildTextures(isNpc),
                Meshes = BuildMeshes(headMesh)
            };

            // Flags the content does not imply (ScfuWire.Finalize derives the rest from what the message holds).
            var additional = SimpleCharFullUpdateFlags.None;
            var suppressed = SimpleCharFullUpdateFlags.None;

            // A pet names its master in the SCFU owner field (Flags2 0x4, HasOwner): the client reads that instance
            // (Gamecode.dll 0x100797d5, into SimpleChar+0x318) and applies it as PetMaster (196) when non-zero
            // (0x10078b54..0x10078b70). Tab targeting counts an NPC whose PetMaster is the player, a teammate or a
            // raid member as friendly (N3Msg_GetCloseTarget 0x1001c49a); without it a teammate's pet tabs as hostile.
            if (!StatCollection.IsUnset(petMasterInstance) && petMasterInstance != 0)
            {
                scfu.Flags2 |= ScfuFlags2.HasOwner;
                scfu.Owner = new Identity(IdentityType.SimpleChar, petMasterInstance);
            }

            if (FightingTarget.Instance != 0)
            {
                scfu.FightingTarget = FightingTarget;
                // A fighting NPC also lists its SAW attack weapons, so a client that arrives mid-fight (and missed the
                // SAW sent when the fight started) shows it attacking (retail ICC Peacekeeper on Doley, capture
                // 2026-10-28T13:37:48Z: RMVI, THCQ).
                if (isNpc)
                    scfu.WeaponPairs = WeaponPairs(BuildSpecialAttacks());
            }

            if (isNpc)
            {
                // A land control tower sends its TowerType (stat 388) after the NPC info, then its build-effect byte
                // (Gamecode.dll 0x10078f4b: TowerType > 0 makes it a tower, N3Msg_IsTower).
                int towerType = Stats.GetOrZero(CharacterStat.TowerType);
                scfu.CharacterInfo = new SimpleCharInfo.NPCInfo
                {
                    Family = (short)npcFamily,
                    LosHeight = (short)losHeight,
                    Unknown2 = (short)Math.Clamp(towerType, 0, short.MaxValue)
                };
                if (towerType > 0 && this is NpcCharacter tower)
                    scfu.ScfuTowerUnk = tower.TowerBuildEffect;

                additional |= SimpleCharFullUpdateFlags.UnknownDataFlag;
                suppressed |= SimpleCharFullUpdateFlags.UnknownFlag2;
            }
            else
            {
                var pcInfo = new SimpleCharInfo.PlayerInfo
                {
                    CurrentNano = (uint)Stats.GetOrZero(CharacterStat.CurrentNano),
                    // Live zoning SCFU restores the subgroup identity before FullCharacter loads its roster.
                    Team = Stats.GetOrZero(CharacterStat.Team),
                    Swim = 5,
                    StrengthBase = ClampToShort(Stats.GetOrZero(CharacterStat.Strength, StatDetail.Base)),
                    AgilityBase = ClampToShort(Stats.GetOrZero(CharacterStat.Agility, StatDetail.Base)),
                    StaminaBase = ClampToShort(Stats.GetOrZero(CharacterStat.Stamina, StatDetail.Base)),
                    IntelligenceBase = ClampToShort(Stats.GetOrZero(CharacterStat.Intelligence, StatDetail.Base)),
                    SenseBase = ClampToShort(Stats.GetOrZero(CharacterStat.Sense, StatDetail.Base)),
                    PsychicBase = ClampToShort(Stats.GetOrZero(CharacterStat.Psychic, StatDetail.Base))
                };

                // Existing DAO character projection owns these strings. The codec writes
                // both only when HasVisibleName is set; missing names are legitimate empty strings.
                if (this is Player namedPlayer && scfu.CharacterFlags.HasFlag(CharacterFlags.HasVisibleName))
                {
                    pcInfo.FirstName = namedPlayer.FirstName ?? string.Empty;
                    pcInfo.LastName = namedPlayer.LastName ?? string.Empty;
                }
                if (this is Player orgPlayer && orgPlayer.Organization is { } organization)
                {
                    pcInfo.OrgId = organization.Id;
                    pcInfo.OrgName = organization.Name;
                }

                scfu.CharacterInfo = pcInfo;
            }

            // The full MaxHealth: past 65535 ScfuWire drops HasSmallHealth and the field goes out as an Int32. Scaling it
            // down to 65535 left observers at 65535 of the real MaxHealth the vitals sync sends next (a 200000 HP
            // Vanguard Watcher showed 33% until targeted).
            scfu.Health = Math.Max(0, maxHealth);
            int healthDamage = scfu.Health - Math.Clamp(currentHealth, 0, scfu.Health);

            if (Playfield?.GetService<IGameData>()
                    ?.TryGetPlayfieldCharacterAppearanceOverride(playfieldId, out uint appearanceMonsterData) == true)
            {
                scfu.MonsterData = appearanceMonsterData;
            }
            else if (!StatCollection.IsUnset(monsterData) && monsterData != 0)
            {
                scfu.MonsterData = (uint)monsterData;
            }
            else
            {
                scfu.MonsterData = 0;
            }

            scfu.MonsterScale = (short)monsterScale;
            scfu.UnkMovementStatus = Motor.BuildMovementStatus().ToBytes();

            if (!StatCollection.IsUnset(petMasterInstance) && petMasterInstance != 0)
            {
                additional = SimpleCharFullUpdateFlags.UnknownFlag6
                    | SimpleCharFullUpdateFlags.IsPet
                    | SimpleCharFullUpdateFlags.UnknownDataFlag;
            }

            if (!StatCollection.IsUnset(headMesh) && headMesh != 0)
            {
                scfu.HeadMesh = headMesh;
            }

            ScfuWire.Finalize(scfu, healthDamage, additional, suppressed);
            return scfu;
        }

        static List<MsgVector3>? WaypointList(MsgVector3[] points) => points.Length == 0 ? null : new List<MsgVector3>(points);

        /// <summary>
        /// The SAW attack weapons as the SCFU's weapon pair list carries them: three ints and the four-character code as
        /// the big-endian int its bytes make.
        /// </summary>
        static SimpleCharInfo.WeaponPair[] WeaponPairs(SpecialAttackInfo[] specials)
        {
            var pairs = new SimpleCharInfo.WeaponPair[specials.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                SpecialAttackInfo special = specials[i];
                pairs[i] = new SimpleCharInfo.WeaponPair
                {
                    Unknown1 = special.Unknown1,
                    Unknown2 = special.Unknown2,
                    Unknown3 = special.Unknown3,
                    Unknown4 = Quests.QuestJournal.FourCc(special.Unknown4)
                };
            }

            return pairs;
        }

        internal TextureOverride[]? CopyTextureOverrides()
            => _textureOverrides == null ? null : CloneTextureOverrides(_textureOverrides);

        static TextureOverride[] CloneTextureOverrides(IReadOnlyList<TextureOverride> overrides)
        {
            var copy = new TextureOverride[overrides.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                TextureOverride entry = overrides[i];
                copy[i] = new TextureOverride
                {
                    Name = entry.Name,
                    TextureId = entry.TextureId,
                    Unknown1 = entry.Unknown1,
                    Unknown2 = entry.Unknown2
                };
            }

            return copy;
        }

        /// <summary>Texture places as they appear on this character's own spawn packet.</summary>
        internal Texture[] BuildWireTextures() => BuildTextures(!IsPlayer);

        private Texture[] BuildTextures(bool isNpc)
        {
            // Live Beach Leet SCFU carries zero textures; five zero placeholders break the tail shape.
            if (Textures.Count == 0)
                return isNpc ? [] : CreateDefaultTextures();

            Texture[] textures = isNpc ? new Texture[Textures.Count] : CreateDefaultTextures();
            if (isNpc)
            {
                for (int i = 0; i < Textures.Count; i++)
                {
                    AOTextures entry = Textures[i];
                    textures[i] = new Texture
                    {
                        Place = entry.place,
                        Id = entry.Texture,
                        Unknown = 0
                    };
                }

                return textures;
            }

            foreach (AOTextures entry in Textures)
            {
                if (entry.place < 0 || entry.place >= textures.Length)
                    continue;

                textures[entry.place] = new Texture
                {
                    Place = entry.place,
                    Id = entry.Texture,
                    Unknown = 0
                };
            }

            return textures;
        }

        private Mesh[] BuildMeshes(int headMesh)
        {
            var meshes = new List<Mesh>(Meshes);

            // The head slot is only filled from the stat when nothing worn occupies it: a helmet
            // mesh must survive, and unequipping it brings the character's own head back.
            if (!StatCollection.IsUnset(headMesh) && headMesh != 0 && !HasHeadSlotMesh(meshes))
            {
                // Listed with the other position-0 meshes, after them (live AppearanceUpdate 2026-10-06T19:14:34Z).
                int after = meshes.FindLastIndex(mesh => mesh.Position == 0);
                meshes.Insert(
                    after + 1,
                    new Mesh
                    {
                        Position = 0,
                        Id = (uint)headMesh,
                        OverrideTextureId = 0,
                        Layer = (byte)MeshLayer.Equipment
                    });
            }

            return meshes.ToArray();
        }

        /// <summary>
        /// The head the character shows: a worn or template head-slot mesh, else the HeadMesh stat. 0 when none.
        /// </summary>
        internal int ResolveShownHeadMesh()
        {
            IReadOnlyList<Mesh> meshes = Meshes;
            for (int i = 0; i < meshes.Count; i++)
            {
                if (meshes[i].Position == 0 && meshes[i].Layer == (byte)MeshLayer.Equipment && meshes[i].Id != 0)
                    return unchecked((int)meshes[i].Id);
            }

            int headMesh = Stats.Get(CharacterStat.HeadMesh);
            return StatCollection.IsUnset(headMesh) ? 0 : headMesh;
        }

        static bool HasHeadSlotMesh(List<Mesh> meshes)
        {
            for (int i = 0; i < meshes.Count; i++)
            {
                if (meshes[i].Position == 0 && meshes[i].Layer == (byte)MeshLayer.Equipment)
                    return true;
            }

            return false;
        }

        protected static byte ClampToByte(int value)
        {
            if (value < 0)
                return 0;
            if (value > byte.MaxValue)
                return byte.MaxValue;
            return (byte)value;
        }

        protected static int ClampProfession(int value)
        {
            if (value < 0)
                return 0;
            if (value > (int)Profession.Shade)
                return (int)Profession.Shade;
            return value;
        }

        private static short ClampToShort(int value) =>
            (short)Math.Clamp(value, short.MinValue, short.MaxValue);

        private static Texture[] CreateDefaultTextures() =>
        [
            new Texture { Place = 0, Id = 0, Unknown = 0 },
            new Texture { Place = 1, Id = 0, Unknown = 0 },
            new Texture { Place = 2, Id = 0, Unknown = 0 },
            new Texture { Place = 3, Id = 0, Unknown = 0 },
            new Texture { Place = 4, Id = 0, Unknown = 0 }
        ];

    }
}
