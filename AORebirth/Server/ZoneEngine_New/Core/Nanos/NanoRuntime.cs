namespace ZoneEngine_New.Core.Nanos
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Threading;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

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
    using HitOrigin = ZoneEngine_New.Core.Modules.HitOrigin;

    /// <summary>
    /// Drives nano casts and NCU entries: gates a cast, runs the cast bar, lands or refuses the
    /// buff, starts the recharge lockout, and tells the clients involved.
    /// State lives on <see cref="Character"/>; this type owns the sequencing and the packets.
    /// </summary>
    public static class NanoRuntime
    {
        /// <summary>Advances the cast bar and expires NCU entries. Called from the character tick.</summary>
        public static void Tick(Character character, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(character);

            PendingNanoCast? cast = character.PendingCast;
            if (cast != null && cast.IsReady(nowUtc))
            {
                // Clear first: the execute-time gate must not see this cast as "already casting".
                character.CancelNanoCast();
                using (ModuleCooldowns.During(PlayerActionKind.NanoCast, cast.Spell.Id))
                    Complete(character, cast, nowUtc);
            }

            TickPeriodicEffects(character, nowUtc);
            TickCancelAftermaths(character, nowUtc);

            List<Buff> expired = character.DrainExpiredBuffs(nowUtc);
            for (int i = 0; i < expired.Count; i++)
                AnnounceBuffRemoved(character, expired[i]);
        }

        /// <summary>
        /// Repeated hits and child-nano casts due on this character's buffs. Ticks are collected first: a
        /// killing tick empties NCU, so no buff list is walked while effects run.
        /// </summary>
        static void TickPeriodicEffects(Character character, DateTime nowUtc)
        {
            IReadOnlyList<Buff> buffs = character.Buffs;
            if (buffs.Count == 0 || character.IsDead)
                return;

            List<(Buff Buff, ItemSpell Spell)>? due = null;
            var spells = new List<ItemSpell>();
            int raised = (character as NpcCharacter)?.DamageTaken?.TakeRaised() ?? 0;
            for (int i = 0; i < buffs.Count; i++)
            {
                spells.Clear();
                buffs[i].CollectDueTicks(nowUtc, spells);
                if (raised != 0)
                    buffs[i].CollectDamageChecks(raised, spells);
                for (int s = 0; s < spells.Count; s++)
                    (due ??= new()).Add((buffs[i], spells[s]));
            }

            if (due == null)
                return;

            Playfield? playfield = character.Playfield;
            if (playfield == null)
                return;

            IInventoryRepository inventory = playfield.GetRequiredService<IInventoryRepository>();
            IItemBuilder items = playfield.GetRequiredService<IItemBuilder>();
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            for (int i = 0; i < due.Count; i++)
            {
                if (character.IsDead)
                    return;

                (Buff buff, ItemSpell spell) = due[i];
                if (!character.TryGetBuff(buff.Id, out Buff? active) || !ReferenceEquals(buff, active))
                    continue;
                // Attributed to the caster while it is still here; otherwise the owner takes it.
                Character? source = registry.TryGet(buff.Source, out Dynel? dynel) && dynel is Character caster
                    ? caster
                    : null;
                if (character is not NpcCharacter npc)
                {
                    // A playfield nano's entry keeps acting as its owner's own nano (team request #185): its ticks' User and
                    // Self rows, and the nanos they cast, are the player's, not the tower's or boss's that used it.
                    if (buff.IsPlayfieldLanding && character is Player owner)
                        RunAsPlayfieldLanding(owner, () => buff.ExecutePeriodicSpell(character, source, spell, inventory, items));
                    else
                        buff.ExecutePeriodicSpell(character, source, spell, inventory, items);
                    continue;
                }

                npc.TakingTicks = true;
                try
                {
                    buff.ExecutePeriodicSpell(character, source, spell, inventory, items);
                }
                finally
                {
                    npc.TakingTicks = false;
                }
            }
        }

        /// <summary>
        /// The owner cancelled <paramref name="buff"/> from NCU: its OnCancel functions run now, on the owner (Zazen
        /// Stance 287559: "Cancelling the Zazen Stance exhausts your nanobots." and current nano set to 1). A function
        /// with a TickCount repeats from the owner, as a buff's OnUse hit repeats from its NCU entry: the first
        /// application now, the rest one TickInterval apart.
        /// </summary>
        static void ExecuteCancelSpells(Character owner, Buff buff, DateTime nowUtc)
        {
            if (owner.IsDead || owner.Playfield is not { } playfield
                || !buff.SpellList.TryGetValue(EventType.OnCancel, out List<ItemSpell>? spells) || spells.Count == 0)
                return;

            buff.ExecuteSpells(
                EventType.OnCancel,
                owner,
                playfield.GetRequiredService<IInventoryRepository>(),
                playfield.GetRequiredService<IItemBuilder>(),
                source: owner);

            for (int i = 0; i < spells.Count; i++)
            {
                ItemSpell spell = spells[i];
                if (spell.TickCount > 1 && spell.TickInterval > 0)
                {
                    (owner.CancelAftermaths ??= new()).Add(new CancelAftermath(
                        buff, spell, spell.TickCount - 1, nowUtc.AddMilliseconds(spell.TickInterval * 10.0)));
                }
            }
        }

        /// <summary>Repeats of cancelled nanos' OnCancel functions due by <paramref name="nowUtc"/>; see <see cref="ExecuteCancelSpells"/>.</summary>
        static void TickCancelAftermaths(Character character, DateTime nowUtc)
        {
            List<CancelAftermath>? aftermaths = character.CancelAftermaths;
            if (aftermaths == null)
                return;

            if (character.IsDead || character.Playfield is not { } playfield)
            {
                character.CancelAftermaths = null;
                return;
            }

            IInventoryRepository? inventory = null;
            IItemBuilder? items = null;
            // Walked by index and from a snapshot of the count: a repeat that cancels another nano adds to the list.
            int count = aftermaths.Count;
            for (int i = 0; i < count && !character.IsDead; i++)
            {
                CancelAftermath aftermath = aftermaths[i];
                while (aftermath.Remaining > 0 && aftermath.NextUtc <= nowUtc && !character.IsDead)
                {
                    inventory ??= playfield.GetRequiredService<IInventoryRepository>();
                    items ??= playfield.GetRequiredService<IItemBuilder>();
                    aftermath.Remaining--;
                    aftermath.NextUtc = aftermath.NextUtc.AddMilliseconds(aftermath.Spell.TickInterval * 10.0);
                    aftermath.Nano.ExecutePeriodicSpell(character, character, aftermath.Spell, inventory, items);
                }
            }

            if (character.IsDead)
            {
                character.CancelAftermaths = null;
                return;
            }

            aftermaths.RemoveAll(static aftermath => aftermath.Remaining <= 0);
            if (aftermaths.Count == 0 && ReferenceEquals(character.CancelAftermaths, aftermaths))
                character.CancelAftermaths = null;
        }

        /// <summary>
        /// Death empties NCU, except the <see cref="NanoSpell.SurvivesDeath"/> (DontRemoveOnDeath) entries, and drops a
        /// cast in flight, ignoring CanCancel. The dropped cast is interrupted on the clients: its cast record would
        /// otherwise stay open and refuse every later cast (bug #812).
        /// </summary>
        public static void ClearBuffsOnDeath(Character character)
        {
            ArgumentNullException.ThrowIfNull(character);

            PendingNanoCast? cast = character.PendingCast;
            character.CancelNanoCast();
            character.CancelAftermaths = null;
            if (cast != null)
            {
                AnnounceCastInterrupted(character, cast.Spell.Id);
                CastResolved(character, cast, PlayerActionOutcome.Interrupted, detail: "caster died");
            }
            List<Buff> removed = character.RemoveBuffs(static buff => !buff.SurvivesDeath);
            for (int i = 0; i < removed.Count; i++)
                AnnounceBuffRemoved(character, removed[i]);
        }

        /// <summary>
        /// A charm's end empties the released NPC's NCU: buffs its charmer and their friends ran on it while it served
        /// must not stay on a monster that turns back on them. Removed as stripped, so no buff end effect runs. A cast it
        /// had in flight is dropped and interrupted on the clients that saw it start.
        /// </summary>
        public static void ClearBuffsOnCharmEnd(Character character)
        {
            ArgumentNullException.ThrowIfNull(character);

            PendingNanoCast? cast = character.PendingCast;
            character.CancelNanoCast();
            if (cast != null)
                AnnounceCastInterrupted(character, cast.Spell.Id);
            List<Buff> removed = character.RemoveAllBuffs(BuffRemovalReason.Stripped);
            for (int i = 0; i < removed.Count; i++)
                AnnounceBuffRemoved(character, removed[i]);
        }

        /// <summary>
        /// Up-front gate for a client cast request. On success the cast bar starts and the world
        /// sees CastNanoSpell; the buff itself lands only when the bar finishes.
        /// </summary>
        /// <param name="noNanoCost">An NPC script cast that neither needs nor spends the caster's nano.</param>
        public static NanoCastRefusal TryStartCast(
            Character caster,
            int nanoId,
            Identity target,
            DateTime nowUtc,
            bool noNanoCost = false)
        {
            ArgumentNullException.ThrowIfNull(caster);

            if (nanoId <= 0)
            {
                LogCastRefused(caster, nanoId, target, NanoCastRefusal.NotUploaded, phase: "start", detail: "nanoId<=0");
                return NanoCastRefusal.NotUploaded;
            }

            //This is smelly! - Delmus
            // Same click often delivers two start packets; the second must not refresh/remove.
            // if (caster.IsDuplicateRecentNanoLand(nanoId, target, nowUtc))
            //     return NanoCastRefusal.None;

            if (!TryResolveSpell(caster, nanoId, out NanoSpell? spell) || spell == null)
            {
                LogCastRefused(
                    caster,
                    nanoId,
                    target,
                    NanoCastRefusal.NotUploaded,
                    phase: "start",
                    detail: "spell resolve failed");
                Refuse(caster, NanoCastRefusal.NotUploaded);
                CastAttempted(caster, nanoId, target, NanoCastRefusal.NotUploaded, null, nowUtc);
                return NanoCastRefusal.NotUploaded;
            }

            // A self-only nano lands on the caster whatever the client had targeted.
            if (spell.IsSelfOnly)
                target = caster.Identity;

            Character? recipient = ResolveTarget(caster, target);
            if (caster is Player aiming && recipient != null && ZoneEngine_New.Core.Playfield.Locality.LocalityVisibility.IsUnknownTo(aiming, recipient))
                recipient = null;
            int nanoCost = noNanoCost ? 0 : ResolveNanoCost(caster, spell);
            NanoCastAttempt attempt = BuildAttempt(caster, spell, recipient, nanoCost, nowUtc);
            NanoCastRefusal refusal = NanoCastRules.Evaluate(attempt);
            if (refusal == NanoCastRefusal.None && caster is Player)
                refusal = PlayerCastGate(caster, spell, recipient);
            // Start-only: do not begin a cast the target cannot hold. Land-time NCU is checked
            // again in TryApplyBuff; a mid-cast capacity change still finishes the cast.
            if (refusal == NanoCastRefusal.None && !TargetCanHoldBuff(spell, recipient))
                refusal = NanoCastRefusal.NotEnoughNcu;

            // A stronger nano of the same strain already on the target: refused before the cast, so nothing is spent
            // (a lower root on a better-rooted target used to cast, cost its nano and fail on landing).
            if (refusal == NanoCastRefusal.None && TargetRunsBetterNano(spell, recipient))
                refusal = NanoCastRefusal.BetterNanoRunning;

            if (refusal == NanoCastRefusal.None && spell.IsHostile && !IsHostileNanoTarget(caster, recipient))
                refusal = NanoCastRefusal.InvalidTarget;

            if (refusal == NanoCastRefusal.None && !spell.IsHostile)
                refusal = FriendlyNanoTargetRefusal(caster, recipient);

            if (refusal == NanoCastRefusal.None && (IsNoCombat(caster) || IsNoCombat(recipient)))
                refusal = NanoCastRefusal.InvalidTarget;

            // A nano whose SpawnItem can only make a Unique its receiver (caster or target) already holds is refused before
            // anything is spent.
            Player? uniqueHolder = null;
            string heldUnique = string.Empty;
            if (refusal == NanoCastRefusal.None && caster is Player uniqueCaster && caster.Playfield is { } castPlayfield
                && Inventory.UniqueSpawnCheck.TryFindHeldUniqueOnly(spell, uniqueCaster, recipient!,
                    castPlayfield.GetRequiredService<GameData.IGameData>(),
                    castPlayfield.GetRequiredService<Inventory.IItemTemplateCatalog>(), out uniqueHolder, out heldUnique))
                refusal = NanoCastRefusal.UniqueItemHeld;

            if (refusal != NanoCastRefusal.None)
            {
                LogCastRefused(caster, nanoId, target, refusal, phase: "start", attempt: attempt, spell: spell);
                if (uniqueHolder != null && !ReferenceEquals(uniqueHolder, caster))
                    ClientFeedback.Send(caster, ClientFeedback.TargetHasUniqueItem);
                else if (uniqueHolder != null)
                    ClientFeedback.SendFormatted(caster, ClientFeedback.AlreadyHaveUniqueItem, heldUnique);
                else
                    Refuse(caster, refusal);
                CastAttempted(caster, nanoId, target, refusal, spell, nowUtc);
                return refusal;
            }

            int attackTime = NanoDelayCalculator.AttackTimeCentiseconds(
                spell.AttackDelayCentiseconds,
                spell.AttackDelayCapCentiseconds,
                caster.Stats.GetOrZero(CharacterStat.AggDef),
                caster.Stats.GetOrZero(CharacterStat.NanoCInit));

            // A hostile cast at a player, or a friendly one at a PvP-enabled player, flags the caster for PvP.
            if (caster is Player castingPlayer)
            {
                if (spell.IsHostile)
                    PvpAttackerFlag.OnHostileAction(castingPlayer, recipient!);
                else
                    PvpAttackerFlag.OnFriendlyAction(castingPlayer, recipient!);
            }

            // Casting a nano gives a sneaking caster away, as an aimed shot or a sneak attack does.
            caster.BreakSneak();

            Identity resolvedTarget = recipient!.Identity;
            var cast = new PendingNanoCast(spell, resolvedTarget, nanoCost, attackTime, nowUtc)
            {
                RequestTimestamp = ModuleHooks.RequestNow
            };
            caster.BeginNanoCast(cast);

            // The nano cost is paid as the cast starts; an interrupted or refused cast does not refund it.
            SpendNano(caster, nanoCost);
            AnnounceCastStarted(caster, spell.Id, resolvedTarget);
            CastAttempted(caster, spell.Id, resolvedTarget, NanoCastRefusal.None, spell, nowUtc);

            // Instant nanos have no cast bar; land them in the same tick.
            if (cast.IsReady(nowUtc))
            {
                caster.CancelNanoCast();
                using (ModuleCooldowns.During(PlayerActionKind.NanoCast, spell.Id))
                    Complete(caster, cast, nowUtc);
            }

            return NanoCastRefusal.None;
        }

        /// <summary>
        /// One cast bar on an NPC that lands on every living player on its playfield (an NPC script's CastNano Target
        /// Playfield), pets excluded. The bar runs the longest cast time among <paramref name="nanoIds"/>, and the NPC
        /// pays that nano's cost and recharge once. When the bar finishes each player gets one of the nanos, picked
        /// evenly per player, judged for that player as a cast on them is: ToUse criteria, target legality, resists
        /// and nanoline stacking. The nano's attack range does not apply (NPC casts are not range gated).
        /// </summary>
        /// <param name="noNanoCost">The cast neither needs nor spends the NPC's nano.</param>
        public static NanoCastRefusal TryStartPlayfieldCast(
            NpcCharacter caster,
            IReadOnlyList<int> nanoIds,
            DateTime nowUtc,
            bool noNanoCost = false)
        {
            ArgumentNullException.ThrowIfNull(caster);
            ArgumentNullException.ThrowIfNull(nanoIds);

            var spells = new List<NanoSpell>(nanoIds.Count);
            NanoSpell? bar = null;
            int barTime = -1;
            for (int i = 0; i < nanoIds.Count; i++)
            {
                if (nanoIds[i] <= 0 || !TryResolveSpell(caster, nanoIds[i], out NanoSpell? spell) || spell == null)
                {
                    LogCastRefused(caster, nanoIds[i], caster.Identity, NanoCastRefusal.NotUploaded, phase: "start",
                        detail: "playfield cast: spell resolve failed");
                    continue;
                }

                spells.Add(spell);
                int time = AttackTime(caster, spell);
                if (time > barTime)
                {
                    bar = spell;
                    barTime = time;
                }
            }

            if (bar == null)
                return NanoCastRefusal.NotUploaded;

            int nanoCost = noNanoCost ? 0 : ResolveNanoCost(caster, bar);
            NanoCastAttempt attempt = SpreadAttempt(caster, bar, nanoCost, nowUtc);
            NanoCastRefusal refusal = NanoCastRules.Evaluate(attempt);
            if (refusal == NanoCastRefusal.None && IsNoCombat(caster))
                refusal = NanoCastRefusal.InvalidTarget;
            if (refusal != NanoCastRefusal.None)
            {
                LogCastRefused(caster, bar.Id, caster.Identity, refusal, phase: "start", attempt: attempt, spell: bar);
                return refusal;
            }

            caster.BreakSneak();

            // The bar is the NPC's own: no single recipient, so it names the NPC as a self-centred area does.
            var cast = new PendingNanoCast(bar, caster.Identity, nanoCost, barTime, nowUtc)
            {
                RequestTimestamp = ModuleHooks.RequestNow,
                Spread = spells
            };
            caster.BeginNanoCast(cast);
            SpendNano(caster, nanoCost);
            AnnounceCastStarted(caster, bar.Id, caster.Identity);

            if (cast.IsReady(nowUtc))
            {
                caster.CancelNanoCast();
                using (ModuleCooldowns.During(PlayerActionKind.NanoCast, bar.Id))
                    Complete(caster, cast, nowUtc);
            }

            return NanoCastRefusal.None;
        }

        static int AttackTime(Character caster, NanoSpell spell)
            => NanoDelayCalculator.AttackTimeCentiseconds(
                spell.AttackDelayCentiseconds,
                spell.AttackDelayCapCentiseconds,
                caster.Stats.GetOrZero(CharacterStat.AggDef),
                caster.Stats.GetOrZero(CharacterStat.NanoCInit));

        /// <summary>
        /// The caster-side gate of a playfield-wide cast. Requirements are left to each player's landing, where the
        /// nano's ToUse criteria are read against that player.
        /// </summary>
        static NanoCastAttempt SpreadAttempt(Character caster, NanoSpell bar, int nanoCost, DateTime nowUtc)
            => BuildAttempt(caster, bar, caster, nanoCost, nowUtc) with { RequirementsMet = true };

        /// <summary>
        /// A playfield-wide cast's bar finished: the NPC's recharge starts once, then every living player on the
        /// playfield gets a nano of <paramref name="spread"/>, each player rolled separately.
        /// </summary>
        static void CompleteSpread(Character caster, PendingNanoCast cast, IReadOnlyList<NanoSpell> spread, DateTime nowUtc)
        {
            NanoSpell bar = cast.Spell;
            NanoCastAttempt attempt = SpreadAttempt(caster, bar, nanoCost: 0, nowUtc);
            NanoCastRefusal refusal = NanoCastRules.Evaluate(attempt);
            Playfield? playfield = caster.Playfield;
            if (refusal == NanoCastRefusal.None && playfield == null)
                refusal = NanoCastRefusal.InvalidTarget;
            if (refusal != NanoCastRefusal.None)
            {
                LogCastRefused(caster, bar.Id, cast.Target, refusal, phase: "complete", attempt: attempt, spell: bar);
                AnnounceCastInterrupted(caster, bar.Id);
                CastFailed(caster, cast, refusal, nowUtc);
                return;
            }

            AnnounceCastFinished(caster, bar.Id, landed: true);

            int recharge = (bar.Flags & (int)NanoFlags.NoTimerNotify) != 0
                ? 0
                : NanoDelayCalculator.RechargeTimeCentiseconds(bar.RechargeDelayCentiseconds);
            caster.StartNanoRecharge(recharge, nowUtc);

            // Which spread nanos landed at least once, for the line locks below; the compiler caps the list length.
            Span<bool> landedAny = stackalloc bool[spread.Count];
            int landedPlayers = 0;
            foreach (Player player in playfield!.GetRequiredService<DynelRegistry>().PlayerEntities())
            {
                // A landing's effects (a reflect, a proc) may kill or move the caster part-way through.
                if (caster.IsDead || !ReferenceEquals(caster.Playfield, playfield))
                    break;
                if (player.IsDead || !ReferenceEquals(player.Playfield, playfield))
                    continue;

                int pick = spread.Count == 1 ? 0 : Random.Shared.Next(spread.Count);
                if (!LandSpread(caster, player, spread[pick], nowUtc))
                    continue;
                landedAny[pick] = true;
                landedPlayers++;
            }

            // A landed nano with a line cooldown locks its strain for the caster, once per nano however many it reached.
            for (int i = 0; i < spread.Count; i++)
            {
                NanoSpell spell = spread[i];
                if (landedAny[i] && spell.NanoLineLockCentiseconds > 0 && spell.NanoStrain > 0)
                    caster.LockNanoLine(spell.NanoStrain, (int)Math.Ceiling(spell.NanoLineLockCentiseconds / 100.0), nowUtc);
            }

            CastResolved(caster, cast, PlayerActionOutcome.Executed);
            LogUtil.Debug(
                DebugInfoDetail.Engine,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Nano playfield cast caster={0} bar={1} nanos={2} landedOn={3} recharge={4}cs",
                    caster.Identity.Instance,
                    bar.Id,
                    spread.Count,
                    landedPlayers,
                    recharge));
        }

        /// <summary>
        /// One player's share of a playfield-wide cast: the checks a cast on that player faces (ToUse criteria against
        /// them, target legality, a stronger nano of the line already running, resists), then the landing as an
        /// item-function nano lands on a recipient. True when the nano took.
        /// </summary>
        static bool LandSpread(Character caster, Player recipient, NanoSpell spell, DateTime nowUtc)
        {
            if (!BuildAttempt(caster, spell, recipient, nanoCost: 0, nowUtc).RequirementsMet)
                return false;
            if (spell.IsHostile
                    ? !IsHostileNanoTarget(caster, recipient)
                    : FriendlyNanoTargetRefusal(caster, recipient) != NanoCastRefusal.None)
                return false;
            if (TargetRunsBetterNano(spell, recipient))
                return false;
            if (spell.IsHostile && RollCastResist(caster, recipient, spell) != null)
                return false;

            AnnounceImmediateLand(caster, recipient, spell);

            if (!spell.IsBuff)
            {
                ExecuteOnUseEffects(caster, recipient, spell, skipPassiveModifiers: false);
                return true;
            }

            BuffApplyDecision decision = recipient.TryApplyBuff(
                spell,
                caster.Identity,
                nowUtc,
                out Buff? applied,
                out IReadOnlyList<Buff> replaced);
            if (applied == null)
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano playfield cast apply refused caster={0} nano={1} target={2} decision={3}",
                        caster.Identity.Instance,
                        spell.Id,
                        recipient.Identity.Instance,
                        decision));
                return false;
            }

            applied.RememberCaster(caster);
            AnnounceReplaced(recipient, replaced, spell);
            SendNanoDuration(caster, recipient, applied);
            ExecuteOnUseEffects(caster, recipient, spell, skipPassiveModifiers: true);
            if (spell.IsHostile)
                OnDebuffLanded(caster, recipient, applied);
            return true;
        }

        /// <summary>Reads a nano template. False when the id is not a template.</summary>
        public static bool TryGetSpell(Character caster, int nanoId, out NanoSpell? spell)
        {
            ArgumentNullException.ThrowIfNull(caster);
            spell = null;
            return nanoId > 0 && TryResolveSpell(caster, nanoId, out spell) && spell != null;
        }

        /// <summary>
        /// The <see cref="TryStartCast"/> gates without refusing, logging or starting anything:
        /// caster state, requirements, nano cost, target NCU and hostile-target legality.
        /// </summary>
        public static bool CanStartCast(Character caster, NanoSpell spell, Character recipient, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(caster);
            ArgumentNullException.ThrowIfNull(spell);
            ArgumentNullException.ThrowIfNull(recipient);

            if (IsNoCombat(caster) || IsNoCombat(recipient))
                return false;

            // A self-only nano would land on the caster instead.
            if (spell.IsSelfOnly && !ReferenceEquals(caster, recipient))
                return false;

            NanoCastAttempt attempt = BuildAttempt(caster, spell, recipient, ResolveNanoCost(caster, spell), nowUtc);
            if (NanoCastRules.Evaluate(attempt) != NanoCastRefusal.None)
                return false;
            if (!TargetCanHoldBuff(spell, recipient))
                return false;
            return spell.IsHostile
                ? IsHostileNanoTarget(caster, recipient)
                : FriendlyNanoTargetRefusal(caster, recipient) == NanoCastRefusal.None;
        }

        /// <summary><see cref="CanStartCast"/> with the gates only a player's cast has (standing still, range, sight).</summary>
        internal static bool CanPlayerStartCast(Player caster, NanoSpell spell, Character recipient, DateTime nowUtc)
            => CanStartCast(caster, spell, recipient, nowUtc)
                && PlayerCastGate(caster, spell, recipient) == NanoCastRefusal.None
                && !TargetRunsBetterNano(spell, recipient);

        /// <summary>
        /// Spell removal of one nano id. Absent ids are a successful no-op.
        /// Uncancellable and hostile buffs are removed.
        /// </summary>
        public static bool TryStripNano(Character owner, int nanoId)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (nanoId <= 0)
                return false;

            if (owner.TryRemoveBuff(nanoId, BuffRemovalReason.Stripped, out Buff? removed)
                == BuffRemovalOutcome.Removed
                && removed != null)
                AnnounceBuffRemoved(owner, removed);

            return true;
        }

        /// <summary>
        /// Spell removal of every buff that holds the nano line <paramref name="strain"/>: its own strain or one of its
        /// StackingLine2-6. False Profession: Enforcer 32041 ends with RemoveNanoStrain 1055, which the Enforcer HP buffs
        /// ("Mongo's" Troll 95698 ... Kraken 273322, strain 151) hold as StackingLine3. Strain 0 is refused so a
        /// strainless buff is not wiped by an empty argument.
        /// </summary>
        public static bool TryStripStrain(Character owner, int strain)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (strain <= 0)
                return false;

            var matching = new List<int>();
            foreach (Buff buff in owner.Buffs)
            {
                if (buff.HoldsStackingLine(strain))
                    matching.Add(buff.Id);
            }

            for (int i = 0; i < matching.Count; i++)
            {
                if (owner.TryRemoveBuff(matching[i], BuffRemovalReason.Stripped, out Buff? removed)
                    == BuffRemovalOutcome.Removed
                    && removed != null)
                    AnnounceBuffRemoved(owner, removed);
            }

            return true;
        }

        /// <summary>
        /// RemoveNanoEffects ("Remove Psionic nanos &lt;= 65 NCU 3 times": Machine/ 273194, NCU Crash 263261, NCU Overload
        /// 245485): up to <paramref name="count"/> of <paramref name="owner"/>'s NCU entries in nano school
        /// <paramref name="school"/> that cost <paramref name="maxNcu"/> or less, most recently cast first (the highest
        /// <see cref="Buff.NanoInstance"/>, which a recast renews and a relog keeps). Costlier entries are skipped and do
        /// not count; hostile and no-NCU entries take no NCU and stay. Each one goes as a strip does (OnTerminate runs).
        /// </summary>
        public static bool StripNanoSchool(Character owner, int school, int maxNcu, int count)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (school <= 0 || maxNcu < 0 || count <= 0)
                return false;

            var matching = new List<Buff>();
            foreach (Buff buff in owner.Buffs)
            {
                if (buff.ConsumesNcu && buff.NanoSchool == school && buff.NcuCost <= maxNcu)
                    matching.Add(buff);
            }

            matching.Sort(static (a, b) => b.NanoInstance.CompareTo(a.NanoInstance));
            int strip = Math.Min(count, matching.Count);
            for (int i = 0; i < strip; i++)
            {
                // An earlier strip's OnTerminate can recast a nano; only the entry picked here goes.
                Buff picked = matching[i];
                if (owner.TryGetBuff(picked.Id, out Buff? current) && ReferenceEquals(current, picked))
                    StripBuff(owner, picked.Id);
            }

            return true;
        }

        /// <summary>
        /// ReduceNanoStrainDuration: every NCU entry of <paramref name="strain"/> on <paramref name="owner"/> ends
        /// <paramref name="seconds"/> sooner. One that this runs out leaves NCU as a strip does (its OnTerminate runs);
        /// the rest keep running, and the client is told the time they have left.
        /// </summary>
        public static bool ReduceStrainDuration(Character owner, int strain, int seconds)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (strain <= 0 || seconds <= 0)
                return false;

            DateTime nowUtc = DateTime.UtcNow;
            var amount = TimeSpan.FromSeconds(seconds);
            var matching = new List<Buff>();
            foreach (Buff buff in owner.Buffs)
            {
                if (buff.NanoStrain == strain)
                    matching.Add(buff);
            }

            for (int i = 0; i < matching.Count; i++)
            {
                Buff buff = matching[i];
                if (buff.ExpiresAtUtc - amount <= nowUtc)
                {
                    if (owner.TryRemoveBuff(buff.Id, BuffRemovalReason.Stripped, out Buff? removed)
                        == BuffRemovalOutcome.Removed
                        && removed != null)
                        AnnounceBuffRemoved(owner, removed);
                    continue;
                }

                owner.ShortenBuff(buff, amount);
                SendRemainingDuration(owner, buff, nowUtc);
            }

            return true;
        }

        /// <summary>
        /// A zone transfer ends every <see cref="NanoSpell.RemovesOnZone"/> NCU entry and re-checks every other entry's
        /// PlayShiftRequirements (action 136) against <paramref name="owner"/> where it now stands: one it no longer
        /// meets is removed as a strip removes it (274416 [Level > 200]). Returns how many went.
        /// </summary>
        public static int StripPlayshiftFailures(Character owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            var failing = new List<int>();
            foreach (Buff buff in owner.Buffs)
            {
                if (buff.RemovesOnZone
                    || !buff.MeetsActionRequirements(stat => owner.Stats.Get(stat), ActionType.PlayShiftRequirements,
                        owner.ResolveRequirement))
                    failing.Add(buff.Id);
            }

            int removed = 0;
            foreach (int nanoId in failing)
            {
                if (StripBuff(owner, nanoId))
                    removed++;
            }

            return removed;
        }

        /// <summary>
        /// Removes one NCU entry whatever its CanCancel says, as a strip does: its OnTerminate runs and observers see
        /// it go. False when <paramref name="owner"/> does not have it.
        /// </summary>
        public static bool StripBuff(Character owner, int nanoId)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (owner.TryRemoveBuff(nanoId, BuffRemovalReason.Stripped, out Buff? removed) != BuffRemovalOutcome.Removed
                || removed == null)
                return false;

            AnnounceBuffRemoved(owner, removed);
            return true;
        }

        /// <summary>
        /// Removes every NCU entry another character put on <paramref name="owner"/>: debuffs, DoTs and
        /// buffs cast by others. What the owner or its own items cast on it (source = owner) stays, as do
        /// entries with no recorded source.
        /// </summary>
        public static int StripForeignBuffs(Character owner)
        {
            ArgumentNullException.ThrowIfNull(owner);

            Identity self = owner.Identity;
            List<Buff> removed = owner.RemoveBuffs(
                buff => buff.Source.Instance != 0 && buff.Source != self);
            for (int i = 0; i < removed.Count; i++)
                AnnounceBuffRemoved(owner, removed[i]);
            return removed.Count;
        }

        /// <summary>Spell removal of every NCU entry, including uncancellable buffs.</summary>
        public static bool StripAllBuffs(Character owner)
        {
            ArgumentNullException.ThrowIfNull(owner);

            List<Buff> removed = owner.RemoveAllBuffs(BuffRemovalReason.Stripped);
            for (int i = 0; i < removed.Count; i++)
                AnnounceBuffRemoved(owner, removed[i]);
            return true;
        }

        /// <summary>
        /// Owner-driven NCU removal. Refuses buffs that are absent, hostile, or flagged
        /// uncancellable instead of silently dropping the request.
        /// </summary>
        public static BuffRemovalOutcome TryCancelBuff(Character owner, int nanoId)
        {
            ArgumentNullException.ThrowIfNull(owner);

            BuffRemovalOutcome outcome = owner.TryRemoveBuff(
                nanoId,
                BuffRemovalReason.Cancelled,
                out Buff? removed);

            switch (outcome)
            {
                case BuffRemovalOutcome.Removed when removed != null:
                    AnnounceBuffRemoved(owner, removed);
                    ExecuteCancelSpells(owner, removed, DateTime.UtcNow);
                    break;

                case BuffRemovalOutcome.NotCancellable:
                    Refuse(owner, "That nano program cannot be cancelled.");
                    break;
            }

            return outcome;
        }

        /// <summary>
        /// Drops a cast bar in flight and tells nearby clients. Successful cast completion
        /// clears via <see cref="Character.CancelNanoCast"/> without this packet.
        /// </summary>
        public static bool InterruptCast(Character character)
        {
            ArgumentNullException.ThrowIfNull(character);

            PendingNanoCast? cast = character.PendingCast;
            if (cast == null)
                return false;

            int nanoId = cast.Spell.Id;
            character.CancelNanoCast();
            AnnounceCastInterrupted(character, nanoId);
            CastResolved(character, cast, PlayerActionOutcome.Interrupted);
            return true;
        }

        /// <summary>
        /// Lands a nano immediately: no cast bar, recharge, nano spend, or upload check.
        /// Buffs occupy NCU; instant nanos just run their OnUse effects. <paramref name="areaSpread"/> (an area nano
        /// catching everything in range): a hostile nano also lands on targets the source could not attack directly,
        /// except pets owned by the source or its team/raid. <paramref name="announceLand"/> false (a GM's .give buff, which
        /// is no cast): the nano is applied with no CastNanoSpell / FinishNanoCasting pair, so no client opens a cast record.
        /// </summary>
        public static bool TryApplyImmediate(
            Character source,
            Character target,
            int nanoId,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc,
            bool gmApply = false,
            bool areaSpread = false,
            bool fromProc = false,
            bool announceLand = true)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(inventory);

            if (nanoId <= 0 || target.IsDead)
                return false;

            ItemTemplate template = items.CreateTemplate(nanoId, nanoId, quality: 1);
            if (template.Id != nanoId)
                return false;

            return LandImmediate(source, target, NanoSpell.From(template), inventory, items, nowUtc, gmApply, areaSpread,
                fromProc, announceLand);
        }

        /// <summary>
        /// Puts a nano back on <paramref name="owner"/> that ends at <paramref name="endUtc"/>, or at its own duration when
        /// that is sooner, with no cast shown. Observers are told the time left.
        /// </summary>
        public static bool TryApplyUntil(Character owner, int nanoId, DateTime endUtc, IItemBuilder items, IInventoryRepository inventory, DateTime nowUtc)
        {
            if (endUtc <= nowUtc || !TryApplyImmediate(owner, owner, nanoId, items, inventory, nowUtc, announceLand: false)
                || !owner.TryGetBuff(nanoId, out Buff? buff) || buff == null)
                return false;

            TimeSpan excess = buff.ExpiresAtUtc - endUtc;
            if (excess > TimeSpan.Zero)
            {
                owner.ShortenBuff(buff, excess);
                SendRemainingDuration(owner, buff, nowUtc);
            }

            return true;
        }

        /// <summary>
        /// The player a playfield nano (CastOnPf) is landing on, while it lands. Retail runs that landing, and every
        /// function in it, as the recipient's own action (capture 2026-12-06T13:10:38Z, DB1: Ancient Judgement of The Xan
        /// 269663 and its CastNano child 270012 reach each player as CastNanoSpell Identity = Target = Caster = that
        /// player, Unknown1 = 1, then SetNanoDuration, and no FinishNanoCasting). <see cref="AnnounceImmediateLand"/>
        /// presents the landing, and each nano its functions land on the same player, that way (team request #130).
        /// </summary>
        static readonly AsyncLocal<Player?> PlayfieldLandingRecipient = new();

        /// <summary>
        /// The hostile landing whose OnUse effects are running: its caster, its recipient and the strain that recipient
        /// has already rolled its resist against.
        /// </summary>
        static readonly AsyncLocal<RolledLanding?> RolledLandingNow = new();

        sealed record RolledLanding(Character Caster, Character Recipient, int Strain);

        /// <summary>
        /// The CastNano child of a landing, on the same character and of the same strain, is that landing's own effect: a
        /// trader's drain is a launcher (85845) whose child (301418, 301931) is the drain itself. The recipient's one
        /// resist roll was the landing's. A second roll let the cast report success, give the trader its bonus and drain
        /// nothing (bug #640).
        /// </summary>
        static bool IsPartOfRolledLanding(Character caster, Character recipient, NanoSpell child)
            => RolledLandingNow.Value is RolledLanding rolled
                && ReferenceEquals(rolled.Caster, caster)
                && ReferenceEquals(rolled.Recipient, recipient)
                && rolled.Strain == child.NanoStrain;

        /// <summary>
        /// True while a playfield nano is landing on <paramref name="character"/>. Retail's landing is the player's own
        /// cast (caster = target = player), so the child's User / Wearer / Self functions, and nanos they land on that
        /// player, act on it and read their criteria there: Notum Disconnect 280468's CastNano Corrupted NCU 280469 and
        /// CastOnPf One With The Spirits 280755 ("NPCFamily EqualTo 0") are the player's, not the Xan Spirit's that
        /// used the parent (team request #152).
        /// </summary>
        internal static bool IsPlayfieldLandingOn(Character character)
            => character is Player player && ReferenceEquals(player, PlayfieldLandingRecipient.Value);

        /// <summary>
        /// Lands a playfield nano's child on <paramref name="player"/> as <see cref="TryApplyImmediate"/> does, presented
        /// to the player and its observers as the player's own cast. Legality, resists, aggro and the buff's source stay
        /// with <paramref name="source"/>: a hostile child from a character that could attack the player lands as its
        /// attack (<paramref name="attack"/>); otherwise it lands as a playfield effect, an attack by no one.
        /// </summary>
        public static bool TryApplyPlayfieldLanding(
            Character source,
            Player player,
            int nanoId,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc,
            bool attack)
        {
            ArgumentNullException.ThrowIfNull(player);

            return RunAsPlayfieldLanding(player,
                () => TryApplyImmediate(source, player, nanoId, items, inventory, nowUtc, gmApply: !attack));
        }

        /// <summary>Runs <paramref name="action"/> as part of a playfield nano landing on <paramref name="player"/>.</summary>
        static bool RunAsPlayfieldLanding(Player player, Func<bool> action)
        {
            Player? outer = PlayfieldLandingRecipient.Value;
            PlayfieldLandingRecipient.Value = player;
            try
            {
                return action();
            }
            finally
            {
                PlayfieldLandingRecipient.Value = outer;
            }
        }

        /// <summary>
        /// Lands <paramref name="spell"/> at once. <paramref name="gmApply"/> (a GM's .give nano): combat legality does
        /// not apply, so a hostile-flagged nano such as PvP Enabled (202732) lands on any living character, and the
        /// target does not treat the GM as an attacker. NCU and strain rules still apply. <paramref name="fromProc"/>: a
        /// weapon-hit proc, which its holder does not choose, so a friendly one does not mark them as helping its recipient.
        /// </summary>
        static bool LandImmediate(
            Character source,
            Character target,
            NanoSpell spell,
            IInventoryRepository inventory,
            IItemBuilder items,
            DateTime nowUtc,
            bool gmApply = false,
            bool areaSpread = false,
            bool fromProc = false,
            bool announceLand = true)
        {
            bool ownPet = false;
            if (!gmApply)
            {
                if (IsNoCombat(source) || IsNoCombat(target))
                    return false;

                // An area spread never lands on its source; anything else it reaches must be one the source could attack.
                // A hostile-flagged child landed on the source's own pet is the exception: Engineer Reconstruction 229119
                // (MustBeCastersPet) casts its pet HoT 229110, flags 0x9C002, on the pet (bugs #406, #468).
                ownPet = !areaSpread && IsOwnPet(source, target);
                if (spell.IsHostile && !ownPet && (areaSpread
                        ? !NanoCastFunctions.IsCaughtByHostileArea(source, target)
                        : !IsHostileNanoTarget(source, target)))
                    return false;

                if (spell.IsHostile && !ownPet && target.IsEvading)
                {
                    NanoMissed(source, target, spell, HealthResult.Evaded);
                    return false;
                }

                // A proc or a nano's child resists by strain like a cast does, once for the whole landing. Each character
                // an area catches, and each proc, rolls its own.
                if (spell.IsHostile && !ownPet
                    && (fromProc || areaSpread || !IsPartOfRolledLanding(source, target, spell))
                    && target.ResistsNanoStrain(spell.NanoStrain))
                {
                    NanoMissed(source, target, spell, HealthResult.Resisted);
                    return false;
                }

                // Team buffs, auras and other nanos a player's nano lands: helping a PvP-enabled player flags them.
                if (!spell.IsHostile && !fromProc && source is Player helper)
                    PvpAttackerFlag.OnFriendlyAction(helper, target);
            }

            if (announceLand)
                AnnounceImmediateLand(source, target, spell);

            if (!spell.IsBuff)
            {
                ExecuteOnUseEffects(source, target, spell, skipPassiveModifiers: false, inventory, items);
                return true;
            }

            BuffApplyDecision decision = target.TryApplyBuff(
                spell,
                source.Identity,
                nowUtc,
                out Buff? applied,
                out IReadOnlyList<Buff> replaced);

            if (applied == null)
            {
                if (source is Player)
                    Refuse(source, decision);
                return false;
            }

            applied.RememberCaster(source);
            applied.IsPlayfieldLanding = IsPlayfieldLandingOn(target);
            AnnounceReplaced(target, replaced, spell);

            // A GM's .give nano reads as one the GM executed, even a hostile-flagged one such as PvP Enabled.
            if (gmApply)
                TellRecipientExecuted(source, target, spell, asExecuted: true);
            SendNanoDuration(source, target, applied);
            ExecuteOnUseEffects(source, target, spell, skipPassiveModifiers: true, inventory, items);
            // A pet given its owner's hostile-flagged buff does not turn on its owner.
            if (spell.IsHostile && !gmApply && !ownPet)
                OnDebuffLanded(source, target, applied);
            return true;
        }

        static bool IsOwnPet(Character source, Character target)
            => target is NpcCharacter { PetOwner: Character owner } && ReferenceEquals(owner, source);

        /// <summary>
        /// "X executes Y within your NCU..." to another player a buff landed on, "X forces your NCU to run Y..." for a
        /// hostile nano (bugs #625 and #318). The caster keeps its own "Nano program executed successfully."; a self
        /// cast gets no second line. <paramref name="asExecuted"/> gives the executes line whatever the nano (a GM's give).
        /// </summary>
        static void TellRecipientExecuted(Character caster, Character recipient, NanoSpell spell, bool asExecuted = false)
        {
            if (recipient is not Player other || ReferenceEquals(other, caster))
                return;
            int line = spell.IsHostile && !asExecuted ? ClientFeedback.ForcesYourNcuToRun : ClientFeedback.ExecutesWithinYourNcu;
            ClientFeedback.SendFormatted(other, line, caster.Name ?? string.Empty, spell.Name);
        }

        static void Complete(Character caster, PendingNanoCast cast, DateTime nowUtc)
        {
            if (cast.Spread != null)
            {
                CompleteSpread(caster, cast, cast.Spread, nowUtc);
                return;
            }

            NanoSpell spell = cast.Spell;
            Character? recipient = ResolveTarget(caster, cast.Target);

            // Everything the up-front gate checked can have changed while the bar ran. The nano cost was
            // already paid at the start, so it is not checked again, and neither are the nano's own requirements:
            // they were met when the bar started, and a debuff that lands meanwhile (an init or skill drain) does not
            // undo a cast in progress on live (bug #204). Dead or stunned caster, a gone or dead target still refuse.
            NanoCastAttempt attempt = BuildAttempt(caster, spell, recipient, nanoCost: 0, nowUtc) with { RequirementsMet = true };
            NanoCastRefusal refusal = NanoCastRules.Evaluate(attempt);
            // Cast bar already went out via CastNanoSpell; refusal must clear it.
            if (refusal != NanoCastRefusal.None)
            {
                LogCastRefused(
                    caster,
                    spell.Id,
                    cast.Target,
                    refusal,
                    phase: "complete",
                    attempt: attempt,
                    spell: spell);
                AnnounceCastInterrupted(caster, spell.Id);
                Refuse(caster, refusal);
                CastFailed(caster, cast, refusal, nowUtc);
                return;
            }

            if ((spell.IsHostile && !IsHostileNanoTarget(caster, recipient)) || IsNoCombat(recipient))
            {
                AnnounceCastInterrupted(caster, spell.Id);
                Refuse(caster, NanoCastRefusal.InvalidTarget);
                CastFailed(caster, cast, NanoCastRefusal.InvalidTarget, nowUtc);
                return;
            }

            NanoCastRefusal friendlyRefusal = spell.IsHostile
                ? NanoCastRefusal.None
                : FriendlyNanoTargetRefusal(caster, recipient);
            if (friendlyRefusal != NanoCastRefusal.None)
            {
                AnnounceCastInterrupted(caster, spell.Id);
                Refuse(caster, friendlyRefusal);
                CastFailed(caster, cast, friendlyRefusal, nowUtc);
                return;
            }

            // Duplicate instant-cast packets can both reach Complete before the land window closes. The duplicate was
            // announced (CastNanoSpell opened a cast record on the caster's client), so it is answered: a record with
            // no finish or interrupt blocks every later cast on that client (bug #812).
            if (!caster.TryClaimNanoLand(spell.Id, cast.Target, nowUtc))
            {
                AnnounceCastInterrupted(caster, spell.Id);
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano cast duplicate land suppressed caster={0} nano={1} target={2}",
                        caster.Identity.Instance,
                        spell.Id,
                        cast.Target.Instance));
                CastResolved(caster, cast, PlayerActionOutcome.Failed, ActionRefusal.Other, detail: "duplicate land");
                return;
            }

            // A hostile nano cast on oneself is an area centred on the caster (Active Distributed Entanglement 85222):
            // there is no target to resist it, so the caster's own resists are never rolled. Each character the area
            // catches rolls its own strain resist and nano defense (NanoCastFunctions.AreaCastNano).
            bool rollsRecipient = spell.IsHostile && !ReferenceEquals(caster, recipient);

            // A finished hostile cast pulls the NPC whether it lands, is resisted or is refused; a resetting NPC ignores it.
            if (spell.IsHostile)
                AddHostileThreat(caster, recipient!);

            // The resist rolls come before FinishNanoCasting: its Parameter1 is the client's "landed" flag.
            string? resisted = rollsRecipient ? RollCastResist(caster, recipient!, spell) : null;
            bool landed = resisted == null;

            AnnounceCastFinished(caster, spell.Id, landed);

            // NoTimerNotify nanos finish with no lockout. Everyone else waits the raw template delay, landed or not.
            int recharge = (spell.Flags & (int)NanoFlags.NoTimerNotify) != 0
                ? 0
                : NanoDelayCalculator.RechargeTimeCentiseconds(spell.RechargeDelayCentiseconds);
            caster.StartNanoRecharge(recharge, nowUtc);
            // Module API 1.6: the client is told nothing of the recharge, so its end is found by the tick.
            if (recharge > 0 && caster is Player)
            {
                ModuleHooks.CooldownStarted(caster, CooldownKind.NanoRecharge, 0, caster.NanoRechargeLength,
                    PlayerActionKind.NanoCast, spell.Id);
                caster.TrackModuleLockEnd(CooldownKind.NanoRecharge, 0, caster.NanoRechargeUntilUtc, caster.NanoRechargeLength);
            }

            // Resisted: the cast is spent and costs only the recharge. The client pushes the nano's own lock and its
            // school locks only for a landed cast (Gamecode 0x1005060e), so the server does not lock the line either.
            if (!landed)
            {
                ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.TargetResisted);
                // The player who resisted hears whose nano it countered, the "forces your NCU to run" line's other end.
                ClientFeedback.SendFormatted(recipient!, ClientFeedback.CounteredAttemptToRun, caster.Name ?? string.Empty, spell.Name);
                CastResolved(caster, cast, PlayerActionOutcome.Resisted, detail: resisted);
                return;
            }

            // A landed nano with a line cooldown (stat 643, or the longer local cooldown 254) locks its strain for the
            // caster. Persisted with an absolute expiry, so it keeps running while the player is logged out, and
            // FullCharacter shows the client what is left after a zone change or login.
            if (spell.NanoLineLockCentiseconds > 0 && spell.NanoStrain > 0)
            {
                int lineSeconds = (int)Math.Ceiling(spell.NanoLineLockCentiseconds / 100.0);
                caster.LockNanoLine(spell.NanoStrain, lineSeconds, nowUtc);
                // The client reads the line cooldown from the nano itself; it is sent no length.
                if (caster is Player)
                {
                    TimeSpan lineLength = TimeSpan.FromSeconds(lineSeconds);
                    ModuleHooks.CooldownStarted(caster, CooldownKind.NanoLine, spell.NanoStrain, lineLength,
                        PlayerActionKind.NanoCast, spell.Id);
                    caster.TrackModuleLockEnd(CooldownKind.NanoLine, spell.NanoStrain, nowUtc + lineLength, lineLength);
                }
            }

            if (!spell.IsBuff)
            {
                ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.NanoExecutedSuccessfully);
                TellRecipientExecuted(caster, recipient!, spell);
                ExecuteOnUseEffects(caster, recipient!, spell, skipPassiveModifiers: false);
                (caster as NpcCharacter)?.Scripts?.OnCastLanded(spell.Id, recipient!);
                CastResolved(caster, cast, PlayerActionOutcome.Executed);
                return;
            }

            BuffApplyDecision decision = recipient!.TryApplyBuff(
                spell,
                caster.Identity,
                nowUtc,
                out Buff? applied,
                out IReadOnlyList<Buff> replaced);

            // Cast already finished and spent nano. Apply refusal (e.g. NCU) does not interrupt it.
            if (applied == null)
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano apply refused caster={0} nano={1} target={2} decision={3} ncu={4}/{5} strain={6} stacking={7} ncuCost={8}",
                        caster.Identity.Instance,
                        spell.Id,
                        recipient.Identity.Instance,
                        decision,
                        recipient.UsedNcu,
                        recipient.MaxNcu,
                        spell.NanoStrain,
                        spell.StackingOrder,
                        spell.NcuCost));
                Refuse(caster, decision);
                // The cast finished and was spent; only the buff did not take (NCU, a better nano running).
                CastResolved(caster, cast, PlayerActionOutcome.Failed, ActionRefusal.Target, detail: "buff not applied");
                return;
            }

            applied.RememberCaster(caster);
            // Player casts use SetNanoDuration for NCU display (legacy never Buff-adds on land).
            // Buff remove is only for a different nano leaving a shared nano line.
            AnnounceReplaced(recipient, replaced, spell);

            ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.NanoExecutedSuccessfully);
            TellRecipientExecuted(caster, recipient, spell);
            SendNanoDuration(caster, recipient, applied);
            ExecuteOnUseEffects(caster, recipient, spell, skipPassiveModifiers: true);
            if (spell.IsHostile)
                OnDebuffLanded(caster, recipient, applied, addThreat: false);
            // An NPC script's CastNano may act on the landing (a summon's warp comes after its buff is on).
            (caster as NpcCharacter)?.Scripts?.OnCastLanded(spell.Id, recipient);
            CastResolved(caster, cast, PlayerActionOutcome.Executed);
            LogUtil.Debug(
                DebugInfoDetail.Engine,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Nano landed caster={0} nano={1} target={2} ncu={3}/{4} duration={5}cs recharge={6}cs",
                    caster.Identity.Instance,
                    spell.Id,
                    recipient.Identity.Instance,
                    recipient.UsedNcu,
                    recipient.MaxNcu,
                    applied.DurationCentiseconds,
                    recharge));
        }

        // ---- module API 1.6: action events (players only) ----

        /// <summary>A player's cast request decided: Started (refusal None) or Refused.</summary>
        static void CastAttempted(Character caster, int nanoId, Identity target, NanoCastRefusal refusal, NanoSpell? spell,
            DateTime nowUtc)
        {
            if (caster is not Player player)
                return;
            if (refusal == NanoCastRefusal.None)
            {
                ModuleHooks.ActionAttempted(player, PlayerActionKind.NanoCast, nanoId, PlayerActionOutcome.Started, target: target);
                return;
            }

            ModuleHooks.ActionAttempted(player, PlayerActionKind.NanoCast, nanoId, PlayerActionOutcome.Refused,
                ModuleRefusal(refusal), target: target, cooldown: LockOf(refusal, spell),
                readyIn: ReadyIn(caster, refusal, spell, nowUtc), detail: NanoCastRules.Describe(refusal));
        }

        /// <summary>
        /// Rolls the target's resists against a finished hostile cast: an evading NPC, the target's Resist Nano for the
        /// strain, then nano defense (DamageCalculator.ResolveNanoLand). Returns the resist reason, or null when it lands.
        /// </summary>
        static string? RollCastResist(Character caster, Character recipient, NanoSpell spell)
        {
            // An evading NPC is untouchable on its way home.
            if (recipient.IsEvading)
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano resisted by evading target caster={0} nano={1} target={2}",
                        caster.Identity.Instance,
                        spell.Id,
                        recipient.Identity.Instance));
                ModuleHooks.CombatResolved(caster, recipient, CombatSource.Nano, spell.Id, CombatResult.Evaded, 0, 0);
                NanoMissed(caster, recipient, spell, HealthResult.Evaded);
                return "target evading";
            }

            // The target's Resist Nano for this strain (e.g. 10% Snare) won the roll.
            if (recipient.ResistsNanoStrain(spell.NanoStrain))
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano resisted by strain caster={0} nano={1} target={2} strain={3} chance={4}%",
                        caster.Identity.Instance,
                        spell.Id,
                        recipient.Identity.Instance,
                        spell.NanoStrain,
                        recipient.NanoStrainResistPercent(spell.NanoStrain)));
                ModuleHooks.CombatResolved(caster, recipient, CombatSource.Nano, spell.Id, CombatResult.Resisted, 0, 0);
                NanoMissed(caster, recipient, spell, HealthResult.Resisted);
                return "strain resist";
            }

            // The target's nano defense (Nano Resist + Add All Def.) beat the nano's attack skills + Add All Off.
            // The curve may need tuning.
            if (!DamageCalculator.ResolveNanoLand(caster, recipient, spell, out int attackRating, out int defenseRating, out int landChance))
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Nano resisted caster={0} nano={1} target={2} attack={3} defense={4} landChance={5}%",
                        caster.Identity.Instance,
                        spell.Id,
                        recipient.Identity.Instance,
                        attackRating,
                        defenseRating,
                        landChance));
                ModuleHooks.CombatResolved(caster, recipient, CombatSource.Nano, spell.Id, CombatResult.Resisted, 0, 0);
                NanoMissed(caster, recipient, spell, HealthResult.Resisted);
                return "nano defense";
            }

            return null;
        }

        /// <summary>A hostile nano that did not land, for the health event (module API 1.26).</summary>
        internal static void NanoMissed(Character caster, Character recipient, NanoSpell spell, HealthResult result)
        {
            HitOrigin origin = HitOrigin.Of(HealthSource.Nano, spell.Id);
            ModuleHooks.HealthMissed(caster, recipient, origin.Source, origin.Id, result);
        }

        /// <summary>A started cast ended: <paramref name="outcome"/> with the request it came from.</summary>
        static void CastResolved(Character caster, PendingNanoCast cast, PlayerActionOutcome outcome,
            ActionRefusal refusal = ActionRefusal.None, CooldownKey? cooldown = null, TimeSpan readyIn = default, string detail = "")
        {
            if (caster is Player player)
                ModuleHooks.ActionResolved(player, PlayerActionKind.NanoCast, cast.Spell.Id, outcome, refusal, target: cast.Target,
                    cooldown: cooldown, readyIn: readyIn, detail: detail, requestTimestamp: cast.RequestTimestamp);
        }

        /// <summary>A started cast refused when its bar finished (the gate checked again).</summary>
        static void CastFailed(Character caster, PendingNanoCast cast, NanoCastRefusal refusal, DateTime nowUtc)
        {
            if (caster is Player)
                CastResolved(caster, cast, PlayerActionOutcome.Failed, ModuleRefusal(refusal), LockOf(refusal, cast.Spell),
                    ReadyIn(caster, refusal, cast.Spell, nowUtc), NanoCastRules.Describe(refusal));
        }

        static ActionRefusal ModuleRefusal(NanoCastRefusal refusal) => refusal switch
        {
            NanoCastRefusal.Recharging or NanoCastRefusal.NanoLineLocked => ActionRefusal.Cooldown,
            NanoCastRefusal.AlreadyCasting => ActionRefusal.Busy,
            NanoCastRefusal.NotUploaded or NanoCastRefusal.RequirementsNotMet or NanoCastRefusal.UniqueItemHeld
                or NanoCastRefusal.CantReplaceOther => ActionRefusal.Requirements,
            NanoCastRefusal.NotEnoughNano => ActionRefusal.Resources,
            NanoCastRefusal.NotEnoughNcu or NanoCastRefusal.InvalidTarget or NanoCastRefusal.TargetDead
                or NanoCastRefusal.BetterNanoRunning or NanoCastRefusal.FriendlyOnNpc or NanoCastRefusal.FriendlyOnEnemy
                or NanoCastRefusal.TargetInVehicle => ActionRefusal.Target,
            NanoCastRefusal.OutOfRange => ActionRefusal.Range,
            NanoCastRefusal.NoLineOfSight => ActionRefusal.LineOfSight,
            NanoCastRefusal.CasterDead or NanoCastRefusal.CasterStunned or NanoCastRefusal.CasterFeared
                or NanoCastRefusal.CasterInVehicle
                or NanoCastRefusal.MustStandStill or NanoCastRefusal.Swimming or NanoCastRefusal.Crawling
                or NanoCastRefusal.Falling or NanoCastRefusal.MustStandUp => ActionRefusal.State,
            _ => ActionRefusal.Other
        };

        static CooldownKey? LockOf(NanoCastRefusal refusal, NanoSpell? spell) => refusal switch
        {
            NanoCastRefusal.Recharging => new CooldownKey(CooldownKind.NanoRecharge, 0),
            NanoCastRefusal.NanoLineLocked when spell != null => new CooldownKey(CooldownKind.NanoLine, spell.NanoStrain),
            _ => null
        };

        static TimeSpan ReadyIn(Character caster, NanoCastRefusal refusal, NanoSpell? spell, DateTime nowUtc) => refusal switch
        {
            NanoCastRefusal.Recharging => caster.NanoRechargeUntilUtc - nowUtc,
            NanoCastRefusal.NanoLineLocked when spell != null => caster.NanoLineLocks.Remaining(spell.NanoStrain, nowUtc),
            _ => TimeSpan.Zero
        };

        static NanoCastAttempt BuildAttempt(
            Character caster,
            NanoSpell spell,
            Character? recipient,
            int nanoCost,
            DateTime nowUtc)
            => new()
            {
                CasterIsDead = caster.IsDead,
                CasterIsStunned = caster.IsStunned,
                CasterIsFeared = caster.IsFeared,
                CasterIsCasting = caster.IsCastingNano,
                CasterIsRecharging = caster.IsInNanoRecharge(nowUtc),
                NanoLineLocked = spell.NanoStrain > 0 && caster.NanoLineLocks.IsLocked(spell.NanoStrain, nowUtc),
                // NPC casts are not upload gated; an NPC's list only holds its equipped crystals.
                IsUploaded = !caster.IsPlayer || caster.UploadedNanoIds.Contains(spell.Id),
                // OnTarget leaves the target's stats cannot answer (a running nano line, a perk, a worn item) read the
                // target itself, as item use does: Gallant Slave 230372 needs the charm (line 202) on the target.
                RequirementsMet = spell.MeetsActionRequirements(
                    stat => caster.Stats.Get(stat),
                    ActionType.ToUse,
                    resolve: ItemTemplate.WithActionTarget(CasterResolver(caster, spell), caster, recipient),
                    getTargetStat: recipient == null ? null : stat => recipient.Stats.Get(stat),
                    resolveTarget: recipient == null
                        ? null
                        : ItemTemplate.WithActionTarget(recipient.ResolveRequirement, caster, recipient)),
                TargetExists = recipient != null,
                TargetIsDead = recipient?.IsDead == true,
                CurrentNano = caster.Stats.GetOrZero(CharacterStat.CurrentNano),
                NanoCost = nanoCost
            };

        /// <summary>
        /// The caster's answer to the unselected (and OnUser / OnCaster) leaves a stat cannot settle. A player answers
        /// its perks, worn items and NCU. An NPC answers its own template hash (<see cref="Operator.NpcTemplateHash"/>:
        /// the Kyr'Ozch Technician's tower buffs 287515/287524/287525/287526 carry "104 KYTE" unselected, team request
        /// 120), allied combat and the NCU leaves through <see cref="NpcCharacter.ResolveRequirement"/>; for a nano it
        /// has uploaded, <see cref="UploadedNpcNanoRequirement"/> passes the caster profession check first.
        /// </summary>
        static Func<ItemRequirement, bool?> CasterResolver(Character caster, NanoSpell spell)
        {
            if (caster is Player player)
                return player.ResolvePerkRequirement;
            if (!caster.UploadedNanoIds.Contains(spell.Id))
                return caster.ResolveRequirement;
            return requirement => UploadedNpcNanoRequirement(requirement) ?? caster.ResolveRequirement(requirement);
        }

        /// <summary>
        /// An NPC's cast of a nano it has uploaded (a crystal in its template's equipment) passes the nano's caster
        /// profession check: stock NPCs run other professions' nanos they cast themselves (The Reck 2026-11-26:
        /// Nano-Technician Arachnobots on Engineer and Enforcer buffs, team request 39). Only the caster's own
        /// "Profession / VisualProfession EqualTo" leaves pass; target checks and every other requirement stay.
        /// </summary>
        static bool? UploadedNpcNanoRequirement(ItemRequirement requirement)
            => (Operator)requirement.Operator == Operator.EqualTo
                && (CharacterStat)requirement.StatNumber is CharacterStat.Profession or CharacterStat.VisualProfession
                    ? true
                    : null;

        /// <summary>
        /// Start-time NCU preview. Instant, hostile, and NoRemoveNoNCUFriendly nanos skip it.
        /// Land still re-checks via <see cref="BuffApplyRules"/>; failure there finishes the
        /// cast without applying.
        /// </summary>
        /// <summary>
        /// A debuff landing can break crowd control already on the target, and a player's debuff
        /// always puts the player on an NPC's hate list, so debuffing an idle mob pulls it.
        /// A pacified NPC still ignores that threat. <paramref name="addThreat"/> is false when the
        /// finished cast already added it. A debuff an aura pulses onto the NPCs around its owner
        /// (<see cref="NanoCastFunctions.IsAuraPulse"/>) draws no aggro; damage it deals still does.
        /// </summary>
        static void OnDebuffLanded(Character caster, Character recipient, Buff applied, bool addThreat = true)
        {
            // A hostile-flagged nano an NPC lands on itself (its Anger items' self casts) is not an enemy debuff: it must
            // not break the calm or root someone else put on it.
            if (ReferenceEquals(caster, recipient))
                return;

            bool auraPulse = NanoCastFunctions.IsAuraPulse;
            recipient.RollBuffBreaks(BuffBreakCause.Debuff, caster, except: applied, addThreat: !auraPulse);
            if (addThreat && !auraPulse)
                AddHostileThreat(caster, recipient);
        }

        /// <summary>
        /// A player's hostile nano puts the player on the NPC's hate list (ignored while resetting or pacified). A
        /// player's pet's does the same for the pet, and for its owner (NpcBrain.AddThreatFrom).
        /// </summary>
        static void AddHostileThreat(Character caster, Character recipient)
        {
            if (caster is Player player && recipient is NpcCharacter)
                player.EndZoneInGrace();
            if (recipient is NpcCharacter npc && !ReferenceEquals(caster, recipient)
                && (caster.IsPlayer || caster is NpcCharacter { PetOwner: Player }))
            {
                npc.Brain?.AddThreatFrom(caster, Ai.NpcAiRules.ProximityHate);
                if (!npc.TakingTicks)
                    npc.Brain?.NoteAttackBy(caster);
            }
        }

        /// <summary>Tells the client each buff a landing pushed out; a recast of the same nano is not a removal.</summary>
        static void AnnounceReplaced(Character owner, IReadOnlyList<Buff> replaced, NanoSpell landed)
        {
            for (int i = 0; i < replaced.Count; i++)
            {
                if (replaced[i].Id != landed.Id)
                    AnnounceBuffRemoved(owner, replaced[i]);
            }
        }

        /// <summary>
        /// The HasNcuFor requirement: <paramref name="recipient"/>'s NCU has room for nano <paramref name="nanoId"/>
        /// now (a recast or a weaker nano of its line it would replace frees its own NCU). An id that is no nano fails.
        /// </summary>
        public static bool HasNcuFor(Character recipient, int nanoId)
        {
            ArgumentNullException.ThrowIfNull(recipient);
            return TryGetSpell(recipient, nanoId, out NanoSpell? spell) && TargetCanHoldBuff(spell!, recipient);
        }

        static bool TargetCanHoldBuff(NanoSpell spell, Character? recipient)
        {
            if (recipient == null || !spell.IsBuff || !spell.ConsumesNcu)
                return true;

            // Same cap the landing uses, so a cast is never refused for NCU the buff would not need.
            BuffApplyDecision decision = BuffApplyRules.Evaluate(
                spell,
                recipient.Buffs,
                recipient.BuffNcuCapacity,
                out _);
            return decision != BuffApplyDecision.RefusedNotEnoughNcu;
        }

        /// <summary>The landing's stacking rule, asked up front: a stronger nano of the strain already runs on the target.</summary>
        static bool TargetRunsBetterNano(NanoSpell spell, Character? recipient)
        {
            if (recipient == null || !spell.IsBuff || spell.StackingLines.Count == 0)
                return false;

            return BuffApplyRules.Evaluate(spell, recipient.Buffs, recipient.BuffNcuCapacity, out _)
                == BuffApplyDecision.RefusedStrainStronger;
        }

        static bool TryResolveSpell(Character caster, int nanoId, out NanoSpell? spell)
        {
            spell = null;
            Playfield? playfield = caster.Playfield;
            if (playfield == null)
                return false;

            ItemTemplate template = playfield
                .GetRequiredService<IItemBuilder>()
                .CreateTemplate(nanoId, nanoId, quality: 1);
            if (template.Id != nanoId)
                return false;

            spell = NanoSpell.From(template);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="caster"/> meets the nano's own use requirements and its full nano pool covers the cost:
        /// what no wait or target changes.
        /// </summary>
        internal static bool CanCastAtFullNano(Character caster, int nanoId, out bool hostile)
        {
            hostile = false;
            if (!TryGetSpell(caster, nanoId, out NanoSpell? spell) || spell == null)
                return false;

            hostile = spell.IsHostile;
            int cost = ResolveNanoCost(caster, spell);
            return cost <= caster.Stats.GetOrZero(CharacterStat.MaxNanoEnergy)
                && BuildAttempt(caster, spell, recipient: null, cost, DateTime.UtcNow).RequirementsMet;
        }

        static int ResolveNanoCost(Character caster, NanoSpell spell)
            => NanoCostCalculator.Compute(
                spell.NanoPointCost,
                caster.Stats.GetOrZero(CharacterStat.NPCostModifier),
                (Breed)caster.Stats.GetOrZero(CharacterStat.Breed));

        static void SpendNano(Character caster, int cost)
        {
            if (cost <= 0)
                return;

            int remaining = Math.Max(0, caster.Stats.GetOrZero(CharacterStat.CurrentNano) - cost);
            caster.Stats.Set(CharacterStat.CurrentNano, remaining, StatDetail.Base, dirty: true);
        }

        /// <summary>A NoCombat NPC (not attackable): it neither casts nanos nor has nanos cast on it.</summary>
        static bool IsNoCombat(Character? character) => character is NpcCharacter { Attackable: false };

        /// <summary>
        /// Hostile nanos may land on the caster. Other targets still have to be legal to attack.
        /// </summary>
        static bool IsHostileNanoTarget(Character caster, Character? target)
            => target != null && (ReferenceEquals(caster, target) || CombatRules.CanAttack(caster, target));

        /// <summary>Side (stat 33) of monsters.</summary>
        const int MonsterSide = 3;

        /// <summary>The client's nano range ceiling in metres (Gamecode.dll 1008636b).</summary>
        const int MaxNanoRange = 40;

        /// <summary>
        /// The client's own gates on a player starting a nano (Gamecode.dll 1004f9c4), in its order, so a modified client
        /// cannot skip them: not in a vehicle, standing still, not swimming, crawling or falling, standing up, a target not
        /// in a vehicle, a CannotRefresh nano only when its strain is not already running on the caster (1004f96d), the
        /// target in range (1008636b) and in line of sight (10058c2f). A cast on oneself skips range and line of sight.
        /// </summary>
        static NanoCastRefusal PlayerCastGate(Character caster, NanoSpell spell, Character? recipient)
        {
            if (caster.Stats.GetOrZero(CharacterStat.MechData) != 0)
                return NanoCastRefusal.CasterInVehicle;
            if (caster.Motor.HoldsCast)
                return NanoCastRefusal.MustStandStill;

            switch ((MovementState)caster.Stats.GetOrZero(CharacterStat.CurrentMovementMode))
            {
                case MovementState.Swim:
                    return NanoCastRefusal.Swimming;
                case MovementState.Crawl:
                    return NanoCastRefusal.Crawling;
            }

            if (caster.Motor.IsFalling)
                return NanoCastRefusal.Falling;

            switch ((MovementState)caster.Stats.GetOrZero(CharacterStat.CurrentMovementMode))
            {
                case MovementState.Sit:
                case MovementState.RootedCanSit:
                case MovementState.Sleep:
                case MovementState.Lounge:
                    return NanoCastRefusal.MustStandUp;
            }

            if (recipient == null || ReferenceEquals(recipient, caster))
                return recipient == null ? NanoCastRefusal.None : CantReplaceRefusal(caster, spell);
            if (recipient.Stats.GetOrZero(CharacterStat.MechData) != 0)
                return NanoCastRefusal.TargetInVehicle;

            NanoCastRefusal replace = CantReplaceRefusal(caster, spell);
            if (replace != NanoCastRefusal.None)
                return replace;

            if (!Movement.Net.LagCompensation.Reaches(caster, recipient, NanoRange(caster, spell), out bool tooFar, wholeMeters: true))
                return tooFar ? NanoCastRefusal.OutOfRange : NanoCastRefusal.NoLineOfSight;
            return NanoCastRefusal.None;
        }

        /// <summary>A CannotRefresh nano cannot go up while its strain already runs on the caster (client 1004f96d).</summary>
        static NanoCastRefusal CantReplaceRefusal(Character caster, NanoSpell spell)
        {
            if (((NanoFlags)spell.Flags & NanoFlags.CannotRefresh) == 0 || spell.NanoStrain <= 0)
                return NanoCastRefusal.None;
            foreach (Buff running in caster.Buffs)
            {
                if (running.NanoStrain == spell.NanoStrain)
                    return NanoCastRefusal.CantReplaceOther;
            }

            return NanoCastRefusal.None;
        }

        /// <summary>
        /// Client 1008636b: the nano's AttackRange (stat 287) raised by the caster's NanoRange percent (stat 381),
        /// truncated, at most <see cref="MaxNanoRange"/>.
        /// </summary>
        internal static int NanoRange(Character caster, NanoSpell spell)
        {
            int baseRange = spell.Stats.TryGetValue(CharacterStat.AttackRange, out int value)
                ? StatCollection.Normalize(value)
                : 0;
            double range = baseRange + baseRange * caster.Stats.GetOrZero(CharacterStat.NanoRange) / 100.0;
            return Math.Min((int)range, MaxNanoRange);
        }

        /// <summary>
        /// The client's friendly-nano target checks, in its order. Self and the caster's own pets (N3Msg_IsMyPetID's
        /// list) always pass; null (target gone) is left to the other gates.
        /// <list type="number">
        ///   <item>Gamecode.dll 1004f9c4: a player may not run a friendly nano on any other NPC
        ///     ("Feedback_MolecularStructurePreventsUse"). An NPC caster is exempt.</item>
        ///   <item>1004eb0f: nor on a monster-side target unless the caster is monster-side too
        ///     ("Feedback_YouAreNotAllowedToExecuteFriendlyOnEnemy").</item>
        /// </list>
        /// </summary>
        internal static NanoCastRefusal FriendlyNanoTargetRefusal(Character caster, Character? target)
        {
            if (target == null || ReferenceEquals(caster, target)
                || (target is NpcCharacter pet && ReferenceEquals(pet.PetOwner, caster)))
                return NanoCastRefusal.None;
            // Mind Control makes a player heal the monster that controls it (retail: Complete Healing above all).
            if (caster is Player { IsMindControlled: true } controlled && controlled.MindControl.MayHeal(target))
                return NanoCastRefusal.None;
            if (target is NpcCharacter && caster is Player)
                return NanoCastRefusal.FriendlyOnNpc;
            if (target.Stats.GetOrZero(CharacterStat.Side) == MonsterSide
                && caster.Stats.GetOrZero(CharacterStat.Side) != MonsterSide)
                return NanoCastRefusal.FriendlyOnEnemy;
            return NanoCastRefusal.None;
        }

        /// <summary>Self, or a character in the same playfield. Null means the target is gone.</summary>
        static Character? ResolveTarget(Character caster, Identity target)
        {
            if (target.Instance == 0 || target.Instance == caster.Identity.Instance)
                return caster;

            Playfield? playfield = caster.Playfield;
            if (playfield == null)
                return null;

            return playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel)
                && dynel is Character character
                ? character
                : null;
        }

        internal static void Refuse(Character caster, NanoCastRefusal refusal)
        {
            switch (refusal)
            {
                case NanoCastRefusal.CasterDead:
                    ClientFeedback.Send(caster, "Feedback_TargetIsAlreadyDead");
                    return;
                case NanoCastRefusal.RequirementsNotMet:
                    ClientFeedback.Send(caster, ClientFeedback.CheckItemRequirements);
                    return;
                case NanoCastRefusal.AlreadyCasting:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_WaitForCurrentNanoprogram");
                    return;
                case NanoCastRefusal.Recharging:
                    ClientFeedback.Send(caster, "Feedback_NanobotsAreRecharging");
                    return;
                case NanoCastRefusal.NotEnoughNano:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.NotEnoughNanoToExecute);
                    return;
                case NanoCastRefusal.NotEnoughNcu:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.TargetNotEnoughNcu);
                    return;
                case NanoCastRefusal.InvalidTarget:
                    ClientFeedback.Send(caster, "Feedback_UnableToExecuteOnThisTarget");
                    return;
                case NanoCastRefusal.TargetDead:
                    ClientFeedback.Send(caster, "Feedback_TargetIsAlreadyDead");
                    return;
                case NanoCastRefusal.CasterInVehicle:
                    ClientFeedback.Send(caster, "Feedback_NotInVehicle");
                    return;
                case NanoCastRefusal.MustStandStill:
                    ClientFeedback.Send(caster, "Feedback_UnableToExecuteProgramsMustStandStill");
                    return;
                case NanoCastRefusal.Swimming:
                    ClientFeedback.Send(caster, "Feedback_YouCantExecuteNanoprogramsWhileSwimming");
                    return;
                case NanoCastRefusal.Crawling:
                    ClientFeedback.Send(caster, "Feedback_YouCantExecuteNanoprogramsWhileCrawling");
                    return;
                case NanoCastRefusal.Falling:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_YouCantExecuteNanoprogramsWhileFalling");
                    return;
                case NanoCastRefusal.MustStandUp:
                    ClientFeedback.Send(caster, "Feedback_YouMustBeStandingUpToExecuteNanoprogram");
                    return;
                case NanoCastRefusal.TargetInVehicle:
                    ClientFeedback.Send(caster, "Feedback_YouCantUseOnVehicles");
                    return;
                case NanoCastRefusal.CantReplaceOther:
                    ClientFeedback.Send(caster, "Feedback_NCUErrorNanoprogramCantReplaceOther");
                    return;
                case NanoCastRefusal.OutOfRange:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_TargetOutOfRangeForNanoprogram");
                    return;
                case NanoCastRefusal.NoLineOfSight:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_TargetNotInLineOfSight");
                    return;
                case NanoCastRefusal.FriendlyOnNpc:
                    ClientFeedback.Send(caster, "Feedback_MolecularStructurePreventsUse");
                    return;
                case NanoCastRefusal.FriendlyOnEnemy:
                    ClientFeedback.Send(caster, "Feedback_YouAreNotAllowedToExecuteFriendlyOnEnemy");
                    return;
                case NanoCastRefusal.BetterNanoRunning:
                    // "NCU error: Better nano program already running." then "Unable to execute nano program. You can't
                    // execute this nano on the target." (110/101968183, 110/184471956).
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_NCUErrorBetterProgramRunning");
                    ClientFeedback.Send(caster, "Feedback_UnableToExecuteOnThisTarget");
                    return;
                default:
                    Refuse(caster, NanoCastRules.Describe(refusal));
                    return;
            }
        }

        static void Refuse(Character caster, BuffApplyDecision decision)
        {
            switch (decision)
            {
                case BuffApplyDecision.RefusedNotEnoughNcu:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, ClientFeedback.TargetNotEnoughNcu);
                    return;
                case BuffApplyDecision.RefusedStrainStronger:
                    ClientFeedback.SendOnChannel(caster, ClientFeedback.NanoChannel, "Feedback_NCUErrorBetterProgramRunning");
                    return;
                default:
                    Refuse(caster, "That nano program had no effect.");
                    return;
            }
        }

        static void AnnounceCastStarted(Character caster, int nanoId, Identity target)
            => Announce(
                caster,
                new CastNanoSpellMessage
                {
                    Identity = caster.Identity,
                    // NPC casts leave Caster empty; player casts name themselves.
                    Caster = caster.IsPlayer ? caster.Identity : Identity.None,
                    Target = target,
                    NanoId = nanoId,
                    Unknown = 0,
                    Unknown1 = 0
                });

        /// <summary>
        /// The effect of a nano an item or perk function lands with no cast (CastNano / AreaCastNano...): live sends
        /// CastNanoSpell addressed to the recipient, Target = recipient, Unknown1 = 1, Caster = the user, then
        /// SetNanoDuration for a buff (captures 2026-10-02T03:54:58Z Impale on a mob, 15:12:44Z Dance of Fools on
        /// self). FinishNanoCasting(1, nano) follows (live 2026-10-02T15:28:59Z), addressed to the same recipient:
        /// client case 0x1d (Gamecode.dll 0x1004f322) closes the pending cast entry CastNanoSpell opened on that
        /// character and records the success result.
        /// <para>
        /// A player another character's nano lands on (a weapon or nano proc, a team buff, an aura) gets neither. The
        /// finish turns a cast record on the client's own character into a nano recharge (Gamecode 0x100503ee, bug
        /// #655), and the CastNanoSpell alone leaves that record open: the client's cast bar reads it
        /// (N3Msg_GetFormulaProgress, 0x1004f387) and stays up for good. Live never addresses a player a CastNanoSpell
        /// naming them for someone else's nano; the buff arrives as its SetNanoDuration and NCU line.
        /// </para>
        /// <para>
        /// A playfield nano (CastOnPf) landing on a player, and every nano its functions land on that player, is the one
        /// exception: live sends the player CastNanoSpell naming them as caster and target, Unknown1 = 1, and no
        /// FinishNanoCasting (<see cref="PlayfieldLandingRecipient"/>). The client plays the nano's effect, and with no
        /// finish takes on neither the nano's lock nor its school locks; its own casts carry on (capture
        /// 2026-12-06T13:10:38Z: the next perk ran 0.8 s later). That holds only for a nano with
        /// <see cref="NanoSpell.NoTimerNotify"/>, as every nano in that capture has (Flags 638976). Without it the client's
        /// record waits for a finish that never comes: no nano casts and every item move, loot included, answers "Please
        /// wait" until the player changes playfield (team request #172: DB2's red artifact, 274102's child Xan Blessing of
        /// the Enemy 274101, Flags 114688). Such a landing is shown nothing; it arrives as its SetNanoDuration and NCU
        /// line, as any other nano another character lands on a player does.
        /// </para>
        /// </summary>
        static void AnnounceImmediateLand(Character source, Character target, NanoSpell spell)
        {
            int nanoId = spell.Id;
            if (target is Player recipient && ReferenceEquals(recipient, PlayfieldLandingRecipient.Value))
            {
                if (!spell.NoTimerNotify)
                    return;
                Announce(
                    recipient,
                    new CastNanoSpellMessage
                    {
                        Identity = recipient.Identity,
                        NanoId = nanoId,
                        Target = recipient.Identity,
                        Unknown = 0,
                        Unknown1 = 1,
                        Caster = recipient.Identity
                    });
                return;
            }

            if (target is Player && !ReferenceEquals(source, target))
                return;

            Announce(
                target,
                new CastNanoSpellMessage
                {
                    Identity = target.Identity,
                    NanoId = nanoId,
                    Target = target.Identity,
                    Unknown = 0,
                    Unknown1 = 1,
                    Caster = source.Identity
                });
            AnnounceCastFinished(target, nanoId, landed: true);
        }

        /// <summary>
        /// FinishNanoCasting(landed, nano). Parameter1 is the client's "landed" flag (cast record +0x20, stored by
        /// Gamecode 0x1004f542): the client starts the recharge either way, but pushes the nano's own lock (stat 254)
        /// and its school locks only when it is 1 (0x1005060e).
        /// </summary>
        static void AnnounceCastFinished(Character caster, int nanoId, bool landed)
            => Announce(
                caster,
                new CharacterActionMessage
                {
                    Identity = caster.Identity,
                    Unknown = 0x00,
                    Action = CharacterActionType.FinishNanoCasting,
                    Unknown1 = 0,
                    Target = Identity.None,
                    // Live: 1 landed, 3 resisted/countered (captures 20260721-052115 and 20260721-033006, cultist 205379
                    // and defender 205389; docs/evidence/PF1931_TEMPLE_NANO_GAMEPLAY_COMPLETION_20260730.md). With 0 the
                    // client took the finish as neither and showed nothing for a resist (bug #323).
                    Parameter1 = landed ? 1 : 3,
                    Parameter2 = nanoId,
                    Unknown2 = string.Empty
                });

        // Live IN InterruptNanoCasting: Parameter1=nanoId, Parameter2=reason (observed 7 / 4).
        // FinishNanoCasting uses Parameter1=landed (1/0), Parameter2=nanoId — do not reuse that layout here.
        const int DefaultInterruptReason = 7;

        static void AnnounceCastInterrupted(Character caster, int nanoId, int reason = DefaultInterruptReason)
        {
            var message = new CharacterActionMessage
            {
                Identity = caster.Identity,
                Unknown = 0x00,
                Action = CharacterActionType.InterruptNanoCasting,
                Unknown1 = 0,
                Target = Identity.None,
                Parameter1 = nanoId,
                Parameter2 = reason,
                Unknown2 = string.Empty
            };

            // Cast bar lives on the caster client; always deliver there first.
            SessionOf(caster)?.Send(message);

            Cell? cell = caster.Cell;
            if (cell != null)
                cell.Announce(message, exclude: caster);
        }

        static void ExecuteOnUseEffects(
            Character caster,
            Character recipient,
            NanoSpell spell,
            bool skipPassiveModifiers,
            IInventoryRepository? inventory = null,
            IItemBuilder? items = null)
        {
            if (inventory == null || items == null)
            {
                Playfield? playfield = recipient.Playfield ?? caster.Playfield;
                if (playfield == null)
                    return;

                inventory ??= playfield.GetRequiredService<IInventoryRepository>();
                items ??= playfield.GetRequiredService<IItemBuilder>();
            }

            RolledLanding? outer = RolledLandingNow.Value;
            RolledLandingNow.Value = spell.IsHostile && !ReferenceEquals(caster, recipient)
                ? new RolledLanding(caster, recipient, spell.NanoStrain)
                : null;
            try
            {
                spell.ExecuteOnUseSpells(
                    recipient,
                    inventory,
                    items,
                    skipPassiveModifiers,
                    source: caster);
            }
            finally
            {
                RolledLandingNow.Value = outer;
            }
        }

        static void ExecuteBuffEnd(Character owner, Buff buff)
        {
            Playfield? playfield = owner.Playfield;
            // A charm lasts as long as its nano: when the nano runs out or is stripped, the NPC is its own again
            // before the nano's OnTerminate runs on it (so its Hit lands on the NPC, not on a pet), and it settles
            // after that Hit has had its say. A charm ended any other way already let go of the NPC.
            Pets.PetService? pets = playfield?.GetService<Pets.PetService>();
            NpcCharacter? released = null;
            if (pets != null && owner is NpcCharacter { Pet.Charm.NanoId: int charmNano } charmed && charmNano == buff.Id)
            {
                pets.EndCharm(charmed, "charm ended", settle: false);
                released = charmed;
            }

            if (playfield != null)
            {
                IInventoryRepository inventory = playfield.GetRequiredService<IInventoryRepository>();
                IItemBuilder items = playfield.GetRequiredService<IItemBuilder>();
                // Attributed to the caster while it is still here, as each tick is.
                Character? source = playfield.GetRequiredService<DynelRegistry>().TryGet(buff.Source, out Dynel? dynel)
                    && dynel is Character caster
                    ? caster
                    : null;
                buff.ExecuteTerminateSpells(owner, inventory, items, source);
            }

            if (released != null)
                pets!.SettleAfterCharm(released, turnOnOwner: true);

            if (owner is not Player)
                owner.MarkRebaseDirty();

            // NpcScripts: a program may react to one of its nanos running out.
            (owner as NpcCharacter)?.Scripts?.Raise(NpcScripts.NpcScriptTrigger.NanoEnded, buff.Id);
        }

        static void AnnounceBuffRemoved(Character owner, Buff buff)
        {
            AnnounceBuffCleared(owner, buff);

            // End effects run after the clear: an OnTerminate that recasts the same nano (Minor Regeneration of
            // Health and Nano 291081) lands a fresh copy the client must not then see removed.
            ExecuteBuffEnd(owner, buff);
        }

        /// <summary>
        /// Ends every NCU entry of <paramref name="owner"/> whose nano is in <paramref name="nanoIds"/>, as a strip
        /// does but without its OnTerminate: what a playfield ended does not carry on from its end functions (Effect of
        /// Adonis Abyss 274322 and its watch 274323 recast each other when they end). Returns how many went.
        /// </summary>
        public static int EndWithoutTerminate(Character owner, IReadOnlySet<int> nanoIds)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(nanoIds);
            if (nanoIds.Count == 0 || owner.Buffs.Count == 0)
                return 0;

            List<Buff> removed = owner.RemoveBuffs(buff => nanoIds.Contains(buff.Id));
            for (int i = 0; i < removed.Count; i++)
            {
                AnnounceBuffCleared(owner, removed[i]);
                if (owner is not Player)
                    owner.MarkRebaseDirty();
            }

            return removed.Count;
        }

        static void AnnounceBuffCleared(Character owner, Buff buff)
        {
            var message = new BuffMessage
            {
                Identity = owner.Identity,
                Unknown1 = 0,
                Buff = new Identity
                {
                    Type = IdentityType.NanoProgram,
                    Instance = buff.Id
                }
            };

            SessionOf(owner)?.Send(message);
            // Owner already has the direct copy. Everyone else who can see them needs the clear.
            AnnounceBuff(owner, message);
        }

        /// <summary>
        /// A buff message about <paramref name="owner"/> to the others who see it. A pet stays on its master's client however
        /// far off it is, past the cells around it, so a pet's goes to everyone it is shown to: the root that ended on a pet
        /// left behind never ended for its master, who then saw it stuck until it was spawned again (bug #1209).
        /// </summary>
        static void AnnounceBuff(Character owner, MessageBody message, Character? alsoExclude = null)
        {
            if (owner is NpcCharacter { Pet: not null } && owner.Playfield?.GetService<PlayfieldLocality>() is { } locality)
            {
                locality.ForEachObserver(owner, observer =>
                {
                    if (!ReferenceEquals(observer, alsoExclude))
                        observer.Session?.Send(message);
                });
                return;
            }

            owner.Cell?.Announce(message, exclude: owner, alsoExclude: alsoExclude);
        }

        /// <summary>
        /// Duration is the buff landing. Caster and owner get a direct copy for NCU.
        /// The owner's cell gets the same packet so other players see the buff.
        /// </summary>
        /// <summary>
        /// NCU put back with no cast after the spawn packet went out (a pet re-summoned on another zone instance gets
        /// its buffs only once it stands there): everyone who sees <paramref name="owner"/> gets each entry's
        /// SetNanoDuration with the time it has left, the line a landing buff arrives as. Without it the clients keep
        /// the empty NCU list of the spawn packet while the buffs run.
        /// </summary>
        public static void AnnounceRunningBuffs(Character owner, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(owner);
            foreach (Buff buff in owner.Buffs)
            {
                if (buff.RemainingCentiseconds(nowUtc) > 0)
                    SendRemainingDuration(owner, buff, nowUtc);
            }
        }

        /// <summary>
        /// A running NCU entry's time changed: the owner and everyone who sees it get SetNanoDuration with what is
        /// left, from now, as a spawn packet's NCU list would carry it.
        /// </summary>
        static void SendRemainingDuration(Character owner, Buff buff, DateTime nowUtc)
        {
            var message = new CharacterActionMessage
            {
                Identity = owner.Identity,
                Unknown = 0x00,
                Action = CharacterActionType.SetNanoDuration,
                Unknown1 = 0,
                Target = new Identity
                {
                    Type = IdentityType.NanoProgram,
                    Instance = buff.Id
                },
                Parameter1 = buff.Source.Instance,
                Parameter2 = buff.RemainingCentiseconds(nowUtc),
                Unknown2 = string.Empty
            };

            SessionOf(owner)?.Send(message);
            AnnounceBuff(owner, message);
        }

        static void SendNanoDuration(Character caster, Character owner, Buff buff)
        {
            var message = new CharacterActionMessage
            {
                Identity = owner.Identity,
                Unknown = 0x00,
                Action = CharacterActionType.SetNanoDuration,
                Unknown1 = 0,
                Target = new Identity
                {
                    Type = IdentityType.NanoProgram,
                    Instance = buff.Id
                },
                Parameter1 = caster.Identity.Instance,
                Parameter2 = buff.DurationCentiseconds,
                Unknown2 = string.Empty
            };

            SessionOf(caster)?.Send(message);
            if (!ReferenceEquals(caster, owner))
                SessionOf(owner)?.Send(message);

            AnnounceBuff(owner, message, ReferenceEquals(caster, owner) ? null : caster);
        }

        static void LogCastRefused(
            Character caster,
            int nanoId,
            Identity target,
            NanoCastRefusal refusal,
            string phase,
            NanoCastAttempt? attempt = null,
            NanoSpell? spell = null,
            string? detail = null)
        {
            string attemptText = attempt is NanoCastAttempt a
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    " dead={0} casting={1} recharging={2} uploaded={3} reqs={4} targetOk={5} targetDead={6} nano={7}/{8}",
                    a.CasterIsDead,
                    a.CasterIsCasting,
                    a.CasterIsRecharging,
                    a.IsUploaded,
                    a.RequirementsMet,
                    a.TargetExists,
                    a.TargetIsDead,
                    a.CurrentNano,
                    a.NanoCost)
                : string.Empty;

            string spellText = spell != null
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    " templateId={0} name={1} actions={2} isBuff={3}",
                    spell.Id,
                    spell.Name ?? string.Empty,
                    spell.Actions.Count,
                    spell.IsBuff)
                : string.Empty;

            string uploadedText = string.Format(
                CultureInfo.InvariantCulture,
                " uploadedCount={0} hasNano={1}",
                caster.UploadedNanoIds.Count,
                caster.UploadedNanoIds.Contains(nanoId));

            string reqDetail = string.Empty;
            if (refusal == NanoCastRefusal.RequirementsNotMet && spell != null)
                reqDetail = DescribeFailedRequirements(caster, spell, ResolveTarget(caster, target));

            LogUtil.Debug(
                DebugInfoDetail.Engine,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Nano cast refused phase={0} caster={1} nano={2} target={3}:{4} reason={5}{6}{7}{8}{9}{10}",
                    phase,
                    caster.Identity.Instance,
                    nanoId,
                    target.Type,
                    target.Instance,
                    refusal,
                    attemptText,
                    spellText,
                    uploadedText,
                    reqDetail,
                    detail != null ? " detail=" + detail : string.Empty));
        }

        /// <summary>Failing leaves, each read from the subject its selector picked (OnTarget: the target).</summary>
        static string DescribeFailedRequirements(Character caster, NanoSpell spell, Character? recipient)
        {
            ItemAction? action = null;
            foreach (ItemAction candidate in spell.Actions)
            {
                if (candidate.ActionType == (int)ActionType.ToUse)
                {
                    action = candidate;
                    break;
                }
            }

            if (action == null)
                return " failedReqs=(no ToUse action)";

            var parts = new List<string>();
            Character subject = caster;
            foreach (ItemRequirement requirement in action.Requirements)
            {
                if (ItemTemplate.IsRequirementLinkOperator(requirement))
                    continue;
                if (ItemTemplate.IsSubjectSelector(requirement))
                {
                    subject = (Operator)requirement.Operator is Operator.OnTarget or Operator.OnFightingTarget
                        ? recipient ?? caster
                        : caster;
                    continue;
                }

                Character reader = subject;
                int have = reader.Stats.Get((CharacterStat)requirement.StatNumber);
                if (ItemTemplate.EvaluateLeaf(requirement, stat => reader.Stats.Get(stat)))
                    continue;

                parts.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "stat={0}({1}) have={2} op={3} need={4} child={5}{6}",
                        (CharacterStat)requirement.StatNumber,
                        requirement.StatNumber,
                        have,
                        requirement.Operator,
                        requirement.Value,
                        requirement.ChildOperator,
                        ReferenceEquals(reader, caster) ? string.Empty : " onTarget"));
            }

            return parts.Count == 0
                ? " failedReqs=(expression/link fold)"
                : " failedReqs=[" + string.Join("; ", parts) + "]";
        }

        static void Refuse(Character caster, string text)
        {
            if (text.Length == 0)
                return;

            SessionOf(caster)?.Send(
                new ChatTextMessage
                {
                    Identity = caster.Identity,
                    Text = text,
                    Unknown1 = 0,
                    Unknown2 = 0
                });
        }

        static IZoneSession? SessionOf(Character character)
            => character is Player player ? player.Session : null;

        static void Announce(Character character, MessageBody body)
        {
            Cell? cell = character.Cell;
            if (cell != null)
            {
                cell.Announce(body);
                return;
            }

            SessionOf(character)?.Send(body);
        }
    }
}
