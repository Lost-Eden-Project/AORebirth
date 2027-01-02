namespace ZoneEngine_New.Core.Helpers
{
    using System;
    using System.Globalization;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Nanos;

    using ModuleHooks = ZoneEngine_New.Core.Modules.ModuleHooks;
    using ModuleCooldowns = ZoneEngine_New.Core.Modules.ModuleCooldowns;
    using CooldownKind = AORebirth.Modules.Events.CooldownKind;
    using CooldownKey = AORebirth.Modules.Events.CooldownKey;
    using PlayerActionKind = AORebirth.Modules.Events.PlayerActionKind;
    using PlayerActionOutcome = AORebirth.Modules.Events.PlayerActionOutcome;
    using ActionRefusal = AORebirth.Modules.Events.ActionRefusal;
    using CombatSource = AORebirth.Modules.Events.CombatSource;
    using CombatResult = AORebirth.Modules.Events.CombatResult;
    using HealthResult = AORebirth.Modules.Events.HealthResult;
    using HealthSource = AORebirth.Modules.Events.HealthSource;
    using HealthHit = ZoneEngine_New.Core.Modules.HealthHit;
    using HitOrigin = ZoneEngine_New.Core.Modules.HitOrigin;

    /// <summary>
    /// Weapon special attacks requested by CharSecSpecAttack: Brawl, Fast Attack, Burst, Fling Shot, Aimed Shot,
    /// Full Auto, Sneak Attack, Backstab and Dimach.
    /// Rules from AOWiki "Special Attack" and AO-Universe "Attack Rating, Weapon Damage and Special Attacks".
    /// </summary>
    public static class SpecialAttacks
    {
        /// <summary>Brawl locks for a flat 15 seconds.</summary>
        const int FlatRechargeSeconds = 15;

        /// <summary>Full Auto: 5 bullets plus one per 100 skill, at most the clip.</summary>
        const int FullAutoBaseBullets = 5;

        /// <summary>Full Auto total damage: halved past 10000, again past 11500, 13000 and 14500; at most 15000.</summary>
        static readonly int[] FullAutoDamageSteps = [10000, 11500, 13000, 14500];

        const int FullAutoMaxDamage = 15000;

        /// <summary>Aimed Shot, Sneak Attack and Backstab deal at most 13000.</summary>
        const int StealthStrikeMaxDamage = 13000;

        /// <summary>Burst fires up to three shots, each rolled on its own.</summary>
        const int BurstShots = 3;

        /// <summary>Backstab (stat 489) needs this much Sneak Attack, any profession.</summary>
        const int BackstabMinSneakAttack = 100;

        /// <summary>What a queued special did on one try.</summary>
        public enum FireResult
        {
            /// <summary>It ran (hit or missed) and locked its skill.</summary>
            Fired,

            /// <summary>Not yet: out of reach or line of sight, or a gun special while its attacker moves.</summary>
            Waiting,

            /// <summary>It never will: refused, its fight ended or moved to another target.</summary>
            Dropped,
        }

        /// <summary>
        /// A special attack request: it starts the fight with <paramref name="target"/> and goes into the attacker's
        /// special queue (<see cref="Character.TickQueuedSpecials"/>), where it fires when it can. Live waits with gun
        /// specials (Aimed Shot, Fling Shot, Burst, Full Auto) until the shooter stops moving, and a queued special that
        /// has not fired when the attack stops never fires. A locked or unusable special is refused here.
        /// </summary>
        /// <param name="requestHeader">The request's N3 header byte, sent back in its echo when it fires.</param>
        public static bool Queue(Character attacker, Character target, CharacterStat special, byte requestHeader = 0x01)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);

            if (!TryGetCanFlag(special, out _))
                return false;

            TimeSpan remaining = attacker.SkillLocks.Remaining((int)special, DateTime.UtcNow);
            if (remaining > TimeSpan.Zero)
            {
                attacker.SendSkillLocked((int)special, remaining);
                return Refused(attacker, target, special, ActionRefusal.Cooldown, "skill locked",
                    new CooldownKey(CooldownKind.SkillLock, (int)special), remaining);
            }

            // Every special attack, player or NPC, needs a target its attacker may engage.
            // A mind-controlled player's own specials are refused, as retail refuses them.
            // Nobody already on their way to another playfield hits or is hit.
            if (attacker is Player { IsMindControlled: true } || !CombatRules.CanAttack(attacker, target)
                || attacker.IsLeavingPlayfield || target.IsLeavingPlayfield)
                return Refused(attacker, target, special, ActionRefusal.Target, "cannot attack target");

            // A player's special that could not go off now is refused with live's reason, and starts no fight.
            if (attacker is Player && Blocker(attacker, target, special) is int blocked)
            {
                ClientFeedback.Send(attacker, blocked);
                return Refused(attacker, target, special,
                    blocked == ClientFeedback.SpecialOutOfRange ? ActionRefusal.Range
                    : blocked == ClientFeedback.SpecialNoLineOfSight ? ActionRefusal.LineOfSight
                    : blocked == ClientFeedback.ActionNotAvailable ? ActionRefusal.Requirements
                    : ActionRefusal.Target, "blocked");
            }

            if (attacker.FightingTarget.Instance == 0)
                attacker.StartFightingForSpecial(target.Identity);

            attacker.SetFightingTarget(target.Identity);
            // Module API 1.6: it waits in the special queue; TickQueuedSpecials / TryFire resolve it.
            if (attacker is Player player)
                ModuleHooks.ActionAttempted(player, PlayerActionKind.SpecialAttack, (int)special, PlayerActionOutcome.Queued,
                    target: target.Identity);
            attacker.QueueSpecial(special, target.Identity, ModuleHooks.RequestNow, requestHeader);
            return true;
        }

        /// <summary>
        /// Why the special cannot go off at <paramref name="target"/> right now, as a feedback message; null when it
        /// can. Live prints only one reason: range, then line of sight, then the target noticing a stealth strike.
        /// </summary>
        static int? Blocker(Character attacker, Character target, CharacterStat special)
        {
            if (TryGetCanFlag(special, out CanFlags canFlag))
            {
                // No wielded weapon can perform it (Brawl with a weapon that lacks CanBrawl): refused now, as the
                // client does, instead of queued and dropped without a word at fire time (bug #80).
                if (!TryPickWeapon(attacker, canFlag, out CharacterWeapon weapon, out _))
                    return ClientFeedback.ActionNotAvailable;
                if (special == CharacterStat.Backstab && !HasBackstabSkill(attacker))
                    return ClientFeedback.ActionNotAvailable;
                if (!Movement.Net.LagCompensation.Reaches(attacker, target, weapon.GetAttackRange(), out bool tooFar))
                    return tooFar ? ClientFeedback.SpecialOutOfRange : ClientFeedback.SpecialNoLineOfSight;
            }
            else if (!attacker.HasLineOfSightTo(target))
                return ClientFeedback.SpecialNoLineOfSight;
            return StealthStrikeBlocker(attacker, target, special);
        }

        /// <summary>
        /// Why a stealth strike cannot go off, as a feedback message; null when it can. Aimed Shot and Sneak Attack
        /// fail when an NPC target would notice them (against a player target, PvP, they need no stealth). Backstab
        /// needs no stealth: it needs a target fighting someone other than the attacker, and the attacker behind it,
        /// each with its own message. The server judges "behind"; the client never works it out itself.
        /// </summary>
        static int? StealthStrikeBlocker(Character attacker, Character target, CharacterStat special)
        {
            switch (special)
            {
                case CharacterStat.AimedShot or CharacterStat.SneakAttack
                    when target is not Player && (!IsSneaking(attacker) || CanSee(target, attacker)):
                    return ClientFeedback.SpecialTargetAware;
                case CharacterStat.Backstab:
                    Identity fighting = target.FightingTarget;
                    if (fighting.Instance == 0 || fighting == attacker.Identity)
                        return ClientFeedback.SpecialTargetMustFightOther;
                    if (!IsBehind(attacker, target))
                        return ClientFeedback.SpecialMustBeBehind;
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>Gun specials hold while their shooter moves.</summary>
        static bool WaitsForStandingStill(CharacterStat special)
            => special is CharacterStat.AimedShot or CharacterStat.FlingShot or CharacterStat.Burst or CharacterStat.FullAuto;

        /// <summary>
        /// One try at a queued special from <paramref name="attacker"/> against <paramref name="target"/>.
        /// </summary>
        /// <param name="requestTimestamp">The receive time of the request that queued it, for the module Resolved.</param>
        /// <param name="requestHeader">The request's N3 header byte, sent back in its echo.</param>
        public static FireResult TryFire(Character attacker, Character target, CharacterStat special, long requestTimestamp = -1,
            byte requestHeader = 0x01)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);

            if (!TryGetCanFlag(special, out CanFlags canFlag))
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Other, "not a special");

            DateTime now = DateTime.UtcNow;
            TimeSpan locked = attacker.SkillLocks.Remaining((int)special, now);
            if (locked > TimeSpan.Zero)
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Cooldown, "skill locked",
                    new CooldownKey(CooldownKind.SkillLock, (int)special), locked);

            // Stopping the attack, or attacking something else, takes the queued specials with it.
            if (attacker.FightingTarget != target.Identity)
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.None, "fight ended or moved",
                    outcome: PlayerActionOutcome.Cancelled);
            if (attacker is Player { IsMindControlled: true } || !CombatRules.CanAttack(attacker, target))
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Target, "cannot attack target");

            // A stun or fear pauses specials as it pauses the weapon bars; they fire once it ends.
            // So does a move to another playfield under way, on either side: it fires only if the move fails.
            if (attacker.IsLeavingPlayfield || target.IsLeavingPlayfield)
                return FireResult.Waiting;
            if (attacker.IsStunned || attacker.IsFeared || (WaitsForStandingStill(special) && attacker.Motor.HoldsFire))
                return FireResult.Waiting;

            // Sneak Attack lost (a nano buff ran out) after the client was given Backstab: refused, as at queue time.
            if (special == CharacterStat.Backstab && !HasBackstabSkill(attacker))
            {
                ClientFeedback.Send(attacker, ClientFeedback.ActionNotAvailable);
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Requirements, "sneak attack too low");
            }

            if (StealthStrikeBlocker(attacker, target, special) is int stealthBlocked)
            {
                ClientFeedback.Send(attacker, stealthBlocked);
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Target,
                    stealthBlocked == ClientFeedback.SpecialTargetAware ? "target aware"
                    : stealthBlocked == ClientFeedback.SpecialMustBeBehind ? "not behind target"
                    : "target not fighting someone else");
            }

            bool backstab = special == CharacterStat.Backstab;

            if (!TryPickWeapon(attacker, canFlag, out CharacterWeapon weapon, out int slot))
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Requirements, "no weapon for it");

            // A reloading gun fires no special (the client holds them too); an empty one with no ammo never will.
            if (attacker is Player shooter && !WeaponAmmo.CanFire(shooter, weapon))
                return weapon.IsReloading
                    ? FireResult.Waiting
                    : Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Resources, "no ammo");

            // Same reach rules as an auto-attack swing; out of reach it stays queued and does not lock.
            if (!Movement.Net.LagCompensation.Reaches(attacker, target, weapon.GetAttackRange(), out _))
                return FireResult.Waiting;

            // Brawl and Dimach strike with a skill-tier item instead of the hand weapon's damage.
            Item? specialItem = special switch
            {
                CharacterStat.Brawl => BrawlItem(attacker),
                CharacterStat.Dimach => DimachItem(attacker),
                _ => null
            };
            if (special == CharacterStat.Dimach && specialItem == null)
                return Dropped(attacker, target, special, requestTimestamp, ActionRefusal.Requirements, "no dimach item");

            // It fires: only now is the request echoed. The client holds one echoed special at a time until its
            // SpecialAttackInfo (or the fight's end) and takes the overhead name and animation from the held one, so an
            // echo for a special that never fires showed the next special's hit under its name (bug #281).
            if (attacker is Player requester)
                requester.Session?.Send(new CharSecSpecAttackMessage
                {
                    Identity = requester.Identity,
                    Unknown = requestHeader,
                    Target = target.Identity,
                    Stat = (Stat)special
                });

            // Firing any special gives the attacker away. A special that opens the fight keeps stealth until here
            // (StartFightingForSpecial), so one that kills outright gets no swing to break it.
            attacker.BreakSneak();
            // Being attacked gives a sneaker away.
            target.BreakSneak();

            // Retail order (Full Auto capture 2026-10-22): SpecialUsed first, then the hit's own messages (FullAuto
            // rounds feedback, SpecialAttackInfo), then the target's health.
            int seconds = RechargeSeconds(attacker, special, specialItem ?? weapon.DamageItem);
            using (ModuleCooldowns.During(PlayerActionKind.SpecialAttack, (int)special))
                attacker.LockSkill((int)special, seconds, now);
            attacker.ScheduleSpecialAvailable((int)special, now.AddSeconds(seconds));
            if (attacker is Player player)
                player.Session?.Send(Action(player, CharacterActionType.SpecialUsed, (int)special, seconds));

            bool landed = Resolve(attacker, target, special, weapon, slot, backstab, specialItem);
            if (attacker is Player user)
                ModuleHooks.ActionResolved(user, PlayerActionKind.SpecialAttack, (int)special,
                    landed ? PlayerActionOutcome.Executed : PlayerActionOutcome.Missed, target: target.Identity,
                    requestTimestamp: requestTimestamp);
            return FireResult.Fired;
        }

        /// <summary>Module API 1.6: a player's special attack request refused before it was queued.</summary>
        static bool Refused(Character attacker, Character target, CharacterStat special, ActionRefusal refusal, string detail,
            CooldownKey? cooldown = null, TimeSpan readyIn = default)
        {
            if (attacker is Player player)
                ModuleHooks.ActionAttempted(player, PlayerActionKind.SpecialAttack, (int)special, PlayerActionOutcome.Refused,
                    refusal, target: target.Identity, cooldown: cooldown, readyIn: readyIn, detail: detail);
            return false;
        }

        /// <summary>Module API 1.6: a queued special that will never fire: Failed (refused at fire time) or Cancelled.</summary>
        static FireResult Dropped(Character attacker, Character target, CharacterStat special, long requestTimestamp,
            ActionRefusal refusal, string detail, CooldownKey? cooldown = null, TimeSpan readyIn = default,
            PlayerActionOutcome outcome = PlayerActionOutcome.Failed)
        {
            if (attacker is Player player)
                ModuleHooks.ActionResolved(player, PlayerActionKind.SpecialAttack, (int)special, outcome, refusal,
                    target: target.Identity, cooldown: cooldown, readyIn: readyIn, detail: detail, requestTimestamp: requestTimestamp);
            return FireResult.Dropped;
        }

        /// <summary>Tells the client the special's skill lock has run out (CharacterAction 0xA4, Parameter2 = stat).</summary>
        public static void SendAvailable(Player player, int statId)
            => player.Session?.Send(Action(player, CharacterActionType.SpecialAvailable, 0, statId));

        /// <summary>Rolls and applies the special. True when it landed (a heal/drain Dimach always does), false on a miss.</summary>
        static bool Resolve(
            Character attacker, Character target, CharacterStat special, CharacterWeapon weapon, int slot, bool backstab,
            Item? specialItem)
        {
            Item? item = weapon.DamageItem;
            DamageCalculator.DamageResult result;
            int bullets;
            if (special == CharacterStat.Dimach && specialItem != null && HealsOrDrains(specialItem))
            {
                // Keeper heal / Shade drain: the item's own functions are the whole effect.
                RunItemFunctions(attacker, specialItem, special);
                return true;
            }

            // A player's gun fires from its clip (WeaponAmmo); anything else from a full magazine.
            Player? shooter = attacker as Player;
            int clip = shooter != null && WeaponAmmo.UsesAmmo(item)
                ? WeaponAmmo.Rounds(item!)
                : Math.Max(0, item?.GetStat(CharacterStat.MaxEnergy) ?? 0);
            int roundsFired = 1;

            if (special == CharacterStat.Dimach)
            {
                // Dimach never misses; attack rating still scales its damage.
                result = DamageCalculator.CalculateFromWeapon(attacker, target, specialItem, special, alwaysHits: true);
                bullets = -1;
                roundsFired = 0;
            }
            else if (special == CharacterStat.FullAuto)
            {
                // Full Auto empties the magazine (retail's ammo field reads 0 after it).
                result = RollFullAuto(attacker, target, item, clip, out bullets);
                SendFullAutoRounds(attacker, bullets);
                roundsFired = clip;
            }
            else if (special == CharacterStat.Burst)
            {
                result = RollBurst(attacker, target, item, clip, out bullets);
                roundsFired = bullets;
            }
            else if (special == CharacterStat.Brawl)
            {
                result = DamageCalculator.CalculateFromWeapon(attacker, target, specialItem ?? item, special);
                bullets = -1;
                roundsFired = 0;
            }
            else if (special is CharacterStat.AimedShot or CharacterStat.SneakAttack or CharacterStat.Backstab)
            {
                result = RollStealthStrike(attacker, target, item, special, backstab);
                bullets = AttackInfoRules.UsesMeleeAmmo(item) ? -1 : 1;
            }
            else
            {
                result = DamageCalculator.CalculateFromWeapon(attacker, target, item, special);
                bullets = AttackInfoRules.UsesMeleeAmmo(item) ? -1 : 1;
            }

            // The rounds go whether the special lands or not; the ammo field then shows what is left (retail Burst: 12
            // before, 9 after, capture 2026-10-23).
            int? roundsLeft = shooter != null ? WeaponAmmo.Spend(weapon, roundsFired) : null;

            // A special for no damage is no hit (bug #746).
            bool hits = result.IsHit && result.Damage > 0;
            if (!hits || target.IsEvading)
            {
                attacker.Cell?.Announce(new MissedAttackInfoMessage
                {
                    Identity = attacker.Identity,
                    Unknown1 = -1,
                    Unknown2 = slot,
                    Attacker = attacker.Identity,
                    Defender = target.Identity,
                    Unknown3 = (int)special
                });
                ModuleHooks.CombatResolved(attacker, target, CombatSource.Special, (int)special,
                    hits ? CombatResult.Evaded : CombatResult.Miss, 0, 0);
                ModuleHooks.HealthMissed(attacker, target, HealthSource.Special, (int)special,
                    hits ? HealthResult.Evaded : HealthResult.Missed);
                if (shooter != null)
                    WeaponAmmo.ReloadIfEmptied(shooter, weapon);
                return false;
            }

            int healthBefore = target.Stats.GetOrZero(CharacterStat.Health);
            target.RollBuffBreaks(BuffBreakCause.Attack, attacker);
            // The special hits as the item it was rolled from; the target's reflect for that type applies.
            Item? damageItem = special == CharacterStat.Dimach ? specialItem
                : special == CharacterStat.Brawl ? specialItem ?? item
                : item;
            int damageType = DamageCalculator.ResolveDamageType(attacker, damageItem);
            int damage = DamageReturn.Resolve(attacker, target, attacker.ScaleOutgoingDamage(target, result.Damage), damageType,
                shield: true, out DamageReturn.Returned returned);
            DamageReturn.Announce(attacker, target, returned);
            // The shown number is the damage taken: what the target's absorb layer and the PvP hit cap leave.
            damage = target.TakeOffShields(attacker, damage, damageType, out int absorbed);
            damage = target.DivertToPets(attacker, damage, new HealthHit(HealthSource.Special, (int)special, 0, damageType, HealthResult.Hit));
            target.ApplyDamage(attacker, damage, result.HitType, returnedHit: false, new HealthHit(HealthSource.Special, (int)special,
                0, damageType, Character.ResultOf(result.HitType), absorbed, returned.TurnedAway));
            if (damage == 0 || target.Stats.GetOrZero(CharacterStat.Health) < healthBefore)
                AnnounceSpecialHit(attacker, target, special, slot, roundsLeft ?? bullets, damage);
            ModuleHooks.CombatResolved(attacker, target, CombatSource.Special, (int)special,
                result.HitType == HitType.Critical ? CombatResult.Critical : CombatResult.Hit, damage, damageType);

            // A special is a weapon hit too: offensive and defensive procs roll on it.
            Nanos.ProcRules.OnWeaponHit(attacker, target, specialItem ?? weapon.Item);
            DamageReturn.Apply(attacker, target, returned);
            if (shooter != null)
                WeaponAmmo.ReloadIfEmptied(shooter, weapon);

            // A landed Brawl or Dimach also runs its item's OnUse on the struck target (Brawl Item: 20% stun 211405 on
            // the fighting target).
            if (specialItem != null && special is CharacterStat.Brawl or CharacterStat.Dimach)
                RunItemFunctions(attacker, specialItem, special, target);
            return true;
        }

        /// <summary>
        /// The Full Auto bullets feedback (retail capture 2026-10-22: header byte 1, then the count twice). The
        /// client (Gamecode.dll FullAutoIIR_t apply, 0x100a0208) formats its text 110 with the first number and
        /// ignores the second: the "You hit with N bullets" line, so the count is the bullets that can hit. Sent to
        /// the shooter only, before the SpecialAttackInfo.
        /// </summary>
        static void SendFullAutoRounds(Character attacker, int rounds)
        {
            if (attacker is not Player player || rounds <= 0)
                return;

            player.Session?.Send(new FullAutoMessage
            {
                Identity = player.Identity,
                Unknown = 1,
                Unknown1 = rounds,
                Unknown2 = rounds
            });
        }

        /// <param name="bullets">The ammo field: a player's gun sends the rounds left in its clip.</param>
        static void AnnounceSpecialHit(Character attacker, Character target, CharacterStat special, int slot, int bullets,
            int damage)
        {
            // Client reader Gamecode.dll FUN_100a1c4f: slot, damage, ammo, target, stat, then a state value the
            // client applies to the target (FUN_1005b1b8); 4 as on a killing AttackInfo.
            // Retail Full Auto (capture 2026-10-22) sends 0 in the ammo field, the emptied magazine, and reports the
            // bullets through the FullAuto message instead.
            if (special == CharacterStat.FullAuto)
                bullets = 0;
            attacker.Cell?.Announce(new SpecialAttackInfoMessage
            {
                Identity = attacker.Identity,
                Unknown = 0,
                // Retail Brawl (capture 2026-10-01): slot 0, ammo -1; the Brawl Item is not a hand weapon.
                EquipSlot = (LostEden.Protocol.GameData.EquipSlot)(special == CharacterStat.Brawl ? 0 : slot),
                Amount = damage,
                AmmoCount = bullets,
                Target = target.Identity,
                Stat = (Stat)special,
                Unk1 = target.IsDead ? 4 : 0
            });
        }

        /// <summary>
        /// Every bullet rolls its own hit, damage and crit; the hits are summed and the total softened past 10000.
        /// A miss only when every bullet misses. <paramref name="shots"/> is the bullets that can hit: 5 plus one
        /// per 100 skill, at most the rounds in the clip.
        /// </summary>
        static DamageCalculator.DamageResult RollFullAuto(
            Character attacker, Character target, Item? weapon, int clip, out int shots)
        {
            clip = Math.Max(1, clip);
            int skill = Math.Max(0, attacker.Stats.GetOrZero(CharacterStat.FullAuto));
            shots = Math.Min(FullAutoBaseBullets + skill / 100, clip);

            int total = 0;
            bool anyHit = false;
            HitType hitType = HitType.Normal;
            for (int i = 0; i < shots; i++)
            {
                DamageCalculator.DamageResult shot = DamageCalculator.CalculateFromWeapon(attacker, target, weapon, CharacterStat.FullAuto);
                if (!shot.IsHit)
                    continue;

                anyHit = true;
                total += shot.Damage;
                if (shot.HitType == HitType.Critical)
                    hitType = HitType.Critical;
            }

            return new DamageCalculator.DamageResult(anyHit, SoftCapFullAuto(total), hitType);
        }

        /// <summary>
        /// Aimed Shot and Sneak Attack always hit; Backstab hits as Sneak Attack does but rolls to hit first, with Sneak
        /// Attack as its attack rating. All three ignore armour and start from the weapon's max damage (max + crit bonus
        /// on a crit), times a random multiplier rolled from the skill (StealthMultiplierTable; Sneak Attack for
        /// Backstab), capped at 13000.
        /// </summary>
        static DamageCalculator.DamageResult RollStealthStrike(
            Character attacker, Character target, Item? weapon, CharacterStat special, bool backstab)
        {
            CharacterStat strike = backstab ? CharacterStat.SneakAttack : special;
            int specialSkill = Math.Max(0, attacker.Stats.GetOrZero(strike));
            DamageCalculator.DamageResult roll = DamageCalculator.CalculateFromWeapon(
                attacker, target, weapon, strike, alwaysHits: !backstab,
                attackSkillOverride: backstab ? specialSkill : null);
            if (!roll.IsHit || roll.Damage <= 0)
                return roll;

            string? gameDataRoot = attacker.Playfield?.GetService<IGameData>()?.RootPath;
            int multiplier = gameDataRoot != null ? StealthMultiplierTable.Roll(gameDataRoot, specialSkill) : 1;
            int damage = (int)Math.Min(StealthStrikeMaxDamage, (long)roll.Damage * multiplier);
            return new DamageCalculator.DamageResult(true, Math.Max(1, damage), roll.HitType);
        }

        /// <summary>
        /// Burst: up to three shots (limited by the clip), each rolled on its own for hit and damage, landing together.
        /// Burst never crits (DamageCalculator). <paramref name="bullets"/> is the rounds used.
        /// </summary>
        static DamageCalculator.DamageResult RollBurst(
            Character attacker, Character target, Item? weapon, int clip, out int bullets)
        {
            bullets = clip > 0 ? Math.Min(BurstShots, clip) : BurstShots;

            int total = 0;
            bool anyHit = false;
            for (int i = 0; i < bullets; i++)
            {
                DamageCalculator.DamageResult shot = DamageCalculator.CalculateFromWeapon(attacker, target, weapon, CharacterStat.Burst);
                if (!shot.IsHit)
                    continue;

                anyHit = true;
                total += shot.Damage;
            }

            return new DamageCalculator.DamageResult(anyHit, total, HitType.Normal);
        }

        /// <summary>
        /// The Brawl Item for the attacker's Brawl skill: each 1000 skill is a QL 1-500 template pair
        /// (ItemBehavior.json BrawlWeapons). Its damage and attack skill drive Brawl.
        /// </summary>
        static Item? BrawlItem(Character attacker)
        {
            IItemBuilder? items = attacker.Playfield?.GetService<IItemBuilder>();
            if (items == null)
                return null;

            try
            {
                (int lowId, int highId, int quality) =
                    MartialArtsFistResolver.ResolveBrawl(attacker.Stats.GetOrZero(CharacterStat.Brawl));
                return items.Create(lowId, highId, quality, ItemSource.Other);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The Dimach Item for the attacker's profession and Dimach skill (ItemBehavior.json DimachWeapons):
        /// Martial Artist and everyone else deal damage, Shade drains, Keeper heals itself.
        /// </summary>
        static Item? DimachItem(Character attacker)
        {
            IItemBuilder? items = attacker.Playfield?.GetService<IItemBuilder>();
            if (items == null)
                return null;

            try
            {
                (int lowId, int highId, int quality) = MartialArtsFistResolver.ResolveDimach(
                    (Profession)attacker.Stats.GetOrZero(CharacterStat.Profession),
                    attacker.Stats.GetOrZero(CharacterStat.Dimach));
                return items.Create(lowId, highId, quality, ItemSource.Other);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>A Dimach Item whose OnUse heals (Hit) or drains (DrainHit) instead of rolling weapon damage.</summary>
        static bool HealsOrDrains(Item item)
            => item.SpellList.TryGetValue(EventType.OnUse, out System.Collections.Generic.List<ItemSpell>? spells)
                && spells.Exists(spell => spell.Is(FunctionType.Hit) || spell.Is(FunctionType.DrainHit));

        /// <summary>
        /// Runs the item's OnUse functions with the attacker as user. Target functions land on
        /// <paramref name="eventTarget"/> (the attacker when null); Fightingtarget is the attacker's fight target.
        /// </summary>
        static void RunItemFunctions(Character attacker, Item item, CharacterStat special, Character? eventTarget = null)
        {
            var playfield = attacker.Playfield;
            IInventoryRepository? inventory = playfield?.GetService<IInventoryRepository>();
            IItemBuilder? items = playfield?.GetService<IItemBuilder>();
            if (inventory == null || items == null)
                return;

            using HitOrigin.Scope origin = HitOrigin.Begin(HealthSource.Special, (int)special);
            item.Definition.ExecuteOnUseSpells(eventTarget ?? attacker, inventory, items, source: attacker);
        }

        /// <summary>
        /// Enough Sneak Attack for Backstab. With a Sneak Attack weapon worn the client then offers it, once the server
        /// has sent CharacterAction 0xB5 (Player.UnlockBackstabIfEligible).
        /// </summary>
        public static bool HasBackstabSkill(Character attacker)
            => attacker.Stats.GetOrZero(CharacterStat.SneakAttack) >= BackstabMinSneakAttack;

        /// <summary>True when <paramref name="attacker"/> is in the half-space behind <paramref name="target"/>'s facing.</summary>
        internal static bool IsBehind(Character attacker, Character target)
        {
            var forward = (AORebirth.Core.Vector.Vector3)target.Rotation.RotateVector3(AORebirth.Core.Vector.Vector3.AxisZ);
            double toAttackerX = attacker.Position.x - target.Position.x;
            double toAttackerZ = attacker.Position.z - target.Position.z;
            return (forward.x * toAttackerX) + (forward.z * toAttackerZ) < 0;
        }

        static int SoftCapFullAuto(int damage)
            => Math.Min(DamageCalculator.SoftenPast(damage, FullAutoDamageSteps), FullAutoMaxDamage);

        /// <summary>
        /// Skill lock after a special, in whole seconds (AOWiki "Special Attack", AO-Universe). Attack and Recharge are the
        /// weapon's AttackDelay / RechargeDelay; Burst and Full Auto delays are the weapon's BurstRecharge /
        /// FullAutoRecharge. All of those are centiseconds.
        /// </summary>
        static int RechargeSeconds(Character attacker, CharacterStat special, Item? weapon)
        {
            double attackSeconds = Centiseconds(weapon, CharacterStat.AttackDelay);
            double rechargeSeconds = Centiseconds(weapon, CharacterStat.RechargeDelay);
            int skill = Math.Max(0, attacker.Stats.GetOrZero(special));

            switch (special)
            {
                // (Attack x 16) - skill / 100, minimum 6 seconds + Attack.
                case CharacterStat.FlingShot:
                case CharacterStat.FastAttack:
                    return AtLeast((attackSeconds * 16) - (skill / 100.0), 6 + attackSeconds);

                // (Recharge x 20) + Burst Delay - skill / 25, minimum 8 seconds + Attack.
                case CharacterStat.Burst:
                    return AtLeast(
                        (rechargeSeconds * 20) + Centiseconds(weapon, CharacterStat.BurstRecharge) - (skill / 25.0),
                        8 + attackSeconds);

                // (Recharge x 40) + Full Auto Delay - skill / 25, minimum 10 seconds + Attack.
                case CharacterStat.FullAuto:
                    return AtLeast(
                        (rechargeSeconds * 40) + Centiseconds(weapon, CharacterStat.FullAutoRecharge) - (skill / 25.0),
                        10 + attackSeconds);

                // (Recharge x 40) - 3 x skill / 100, minimum 10 seconds + Attack.
                case CharacterStat.AimedShot:
                    return AtLeast((rechargeSeconds * 40) - (3 * skill / 100.0), 10 + attackSeconds);

                // 40 - skill / 150, minimum 10 seconds + Attack.
                case CharacterStat.SneakAttack:
                    return AtLeast(40 - (skill / 150.0), 10 + attackSeconds);

                // Half of Sneak Attack's, from the same skill: (40 - Sneak Attack / 150) / 2, minimum half of its minimum.
                case CharacterStat.Backstab:
                    int sneakAttack = Math.Max(0, attacker.Stats.GetOrZero(CharacterStat.SneakAttack));
                    return AtLeast((40 - (sneakAttack / 150.0)) / 2, (10 + attackSeconds) / 2);

                // Dimach: the Dimach Item's own RechargeDelay (30 min Martial Artist, 8 min others, 5 min Keeper/Shade).
                case CharacterStat.Dimach:
                    return Math.Max(1, (int)rechargeSeconds);

                // Brawl: a fixed 15 seconds.
                default:
                    return FlatRechargeSeconds;
            }
        }

        static double Centiseconds(Item? weapon, CharacterStat stat)
            => Math.Max(0, weapon?.GetStat(stat) ?? 0) / 100.0;

        static int AtLeast(double seconds, double minimum)
            => (int)Math.Max(seconds, minimum);

        /// <summary>Right hand if its template has the special's Can bit, else the left hand.</summary>
        static bool TryPickWeapon(Character attacker, CanFlags canFlag, out CharacterWeapon weapon, out int slot)
        {
            if (attacker.Weapons.TryGetValue(WeaponSlot.MainHand, out CharacterWeapon? right) && right?.Item?.Can(canFlag) == true)
            {
                weapon = right;
                slot = (int)WeaponSlots.Righthand;
                return true;
            }

            if (attacker.Weapons.TryGetValue(WeaponSlot.OffHand, out CharacterWeapon? left) && left?.Item?.Can(canFlag) == true)
            {
                weapon = left;
                slot = (int)WeaponSlots.LeftHand;
                return true;
            }

            weapon = null!;
            slot = 0;
            return false;
        }

        static bool TryGetCanFlag(CharacterStat special, out CanFlags flag)
        {
            switch (special)
            {
                case CharacterStat.Brawl: flag = CanFlags.Brawl; return true;
                case CharacterStat.FastAttack: flag = CanFlags.FastAttack; return true;
                case CharacterStat.Burst: flag = CanFlags.Burst; return true;
                case CharacterStat.FlingShot: flag = CanFlags.FlingShot; return true;
                case CharacterStat.AimedShot: flag = CanFlags.AimedShot; return true;
                case CharacterStat.FullAuto: flag = CanFlags.FullAuto; return true;
                case CharacterStat.SneakAttack: flag = CanFlags.SneakAttack; return true;
                // Backstab comes with a Sneak Attack weapon (the client adds it beside Sneak Attack once given 0xB5).
                case CharacterStat.Backstab: flag = CanFlags.SneakAttack; return true;
                case CharacterStat.Dimach: flag = CanFlags.Dimach; return true;
                default: flag = 0; return false;
            }
        }

        static bool IsSneaking(Character character) => character.Motor.State == MovementState.Sneak;

        /// <summary>
        /// Whether <paramref name="observer"/> notices <paramref name="sneaker"/>: hidden when the sneaker's Concealment
        /// beats the observer's Perception, the rule that also keeps a sneaker off other players' clients
        /// (LocalityVisibility). An observer without Perception falls back to its level: hidden when Concealment beats
        /// 5x the level (up to level 200) or 7x (up to 240); above 240 always seen.
        /// </summary>
        internal static bool CanSee(Character observer, Character sneaker)
        {
            int concealment = sneaker.Stats.GetOrZero(CharacterStat.Concealment);
            int perception = observer.Stats.GetOrZero(CharacterStat.Perception);
            if (perception > 0)
                return concealment <= perception;

            int level = observer.Stats.GetOrOne(CharacterStat.Level);
            if (level <= 200 && concealment > 5 * level)
                return false;
            if (level <= 240 && concealment > 7 * level)
                return false;
            return true;
        }


        static CharacterActionMessage Action(Player player, CharacterActionType action, int parameter1, int parameter2)
            => new()
            {
                Identity = player.Identity,
                Action = action,
                Target = Identity.None,
                Parameter1 = parameter1,
                Parameter2 = parameter2
            };
    }
}
