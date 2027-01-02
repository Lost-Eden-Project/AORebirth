namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Text;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using CombatResult = AORebirth.Modules.Events.CombatResult;
    using CombatSource = AORebirth.Modules.Events.CombatSource;
    using HealthResult = AORebirth.Modules.Events.HealthResult;
    using HealthSource = AORebirth.Modules.Events.HealthSource;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>OnUse FunctionType implementations that ZoneEngine_New can run today.</summary>
    internal static class ItemUseFunctions
    {
        public static bool TryExecute(
            int templateId,
            Character target,
            Character? source,
            ItemSpell spell,
            IInventoryRepository inventoryRepository,
            IItemBuilder items,
            SpellCriteria? criteria = null,
            bool isTick = false,
            int templateDamageType = 0,
            ItemTemplate? sourceTemplate = null)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(spell);
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            ArgumentNullException.ThrowIfNull(items);

            // Add Damage applies to a direct hit as it lands, never to a timed nano's later ticks.
            bool addDamage = !isTick;
            switch ((FunctionType)spell.FunctionType)
            {
                case FunctionType.OpenBank:
                    return target is Player bankPlayer
                        && OpenBank(bankPlayer, inventoryRepository, items, criteria?.UsedObject ?? criteria?.TriggerContext?.Owner as StaticDynel);
                case FunctionType.Hit:
                    return Hit(target, source, spell, addDamage, Origin(templateId, sourceTemplate),
                        questReward: criteria?.QuestReward == true);
                // SpecialHit (perk attacks such as Pulverize [Health, -72, -145, 0]) carries Hit's arguments; with
                // no damage type of its own it hits as the template's DamageType (Pulverize 436 = MeleeAC, which
                // live HealthDamage reports as type 91).
                case FunctionType.SpecialHit:
                    return Hit(target, source, spell, addDamage, (CombatSource.Perk, templateId), templateDamageType);
                case FunctionType.AreaHit:
                    return AreaHit(target, source, spell, addDamage, Origin(templateId, sourceTemplate));
                case FunctionType.KnockBack:
                    return Movement.Knockback.Execute(target, source, spell);
                case FunctionType.DrainHit:
                    return DrainHit(target, source, spell, addDamage, Origin(templateId, sourceTemplate));
                case FunctionType.Set:
                    return Set(target, spell);
                case FunctionType.SetFlag:
                    return SetFlag(target, spell);
                case FunctionType.ClearFlag:
                    return ClearFlag(target, spell);
                case FunctionType.SystemText:
                case FunctionType.Text:
                    // The text goes to whoever the function names: a perk attack's Wearer text ("You successfully
                    // perform ...") belongs to the attacker, not the target it hit.
                    return ResolveApplyOn(target, source, spell) is not Player textPlayer || SystemText(textPlayer, spell);
                case FunctionType.Announcement:
                    return Announce(target, source, spell);
                case FunctionType.SaveChar:
                    // Insurance terminal (ICC Cell Structure Scanner 300813 and the like): fee, save point, XP saved.
                    return (source as Player ?? target as Player) is Player saver && saver.InsuranceSave(new AORebirth.Modules.Events.StatChangeSource
                    {
                        TemplateId = templateId, Name = sourceTemplate?.Name ?? string.Empty
                    });
                case FunctionType.SaveHere:
                    // Free save on the spot (Redeemed Tree of Life 227385 OnTargetInVicinity): no fee.
                    return (target as Player ?? source as Player) is Player herePlayer && herePlayer.SaveHere();
                case FunctionType.LockSkill:
                    return LockSkill(target, source, spell);
                case FunctionType.TimedEffect:
                    return TimedEffect(templateId, target, source, spell);
                case FunctionType.LockPerk:
                    return LockPerk(target, source, spell);
                case FunctionType.ResetAllPerks:
                    // Perk Reset Item 281017 (Perk-Reset Service Provider): every perk but research goes back.
                    if (target is not Player resetPlayer)
                        return false;
                    resetPlayer.ResetAllPerks();
                    return true;
                case FunctionType.UploadNano:
                    return target is Player uploadPlayer && UploadNano(uploadPlayer, spell);
                case FunctionType.CastNano:
                case FunctionType.AreaCastNano:
                case FunctionType.TeamCastNano:
                case FunctionType.PlayfieldNano:
                case FunctionType.CastOnPets:
                    return NanoCastFunctions.TryExecute(target, source, spell, items, inventoryRepository, sourceTemplate);
                // A door the door editor disabled (TeleportRoutes.json "Disabled") takes nobody anywhere when used.
                case FunctionType.Teleport:
                    return target is Player teleportPlayer && !UsesDisabledStatel(teleportPlayer, criteria)
                        && TeleportBy(source, teleportPlayer, spell);
                case FunctionType.LineTeleport:
                    return target is Player linePlayer && !UsesDisabledStatel(linePlayer, criteria) && LineTeleport(linePlayer, spell);
                case FunctionType.TeleportProxy:
                    return target is Player proxyDoorPlayer && !UsesDisabledStatel(proxyDoorPlayer, criteria)
                        && TeleportProxy(proxyDoorPlayer, spell, criteria);
                case FunctionType.TeleportProxy2:
                    return target is Player proxyPlayer && !UsesDisabledStatel(proxyPlayer, criteria) && TeleportProxy2(proxyPlayer, spell);
                // Engineer Summon Player 154914 / Summon Team Members 154913 (no arguments, applied to the caster): judged
                // only now, as the nano lands, never when the cast starts.
                case FunctionType.SummonPlayer:
                    return target is Player summoner && Teams.SummonService.SummonSelected(summoner);
                case FunctionType.SummonTeamMates:
                    return target is Player teamSummoner && Teams.SummonService.SummonTeam(teamSummoner);
                case FunctionType.SpawnMonster2:
                    return SpawnMonster2(target, spell);
                // SpawnMonster2's fields plus Unk151, the heading (The Nameless One's Waking Nightmare 302796 brings
                // Phobettor IMOL at (107, 50, 163) facing 180).
                case FunctionType.SpawnMonsterRot:
                    return SpawnMonster2(target, spell, headingArgument: SpawnMonsterRotHeadingArgument);
                // Client CastBuff: ends the named nano on the target (Altar of Purification 302691).
                case FunctionType.CastNano2:
                    return RemoveNano(target, spell);
                case FunctionType.AttackCaster:
                    return source != null && target.ForceAttack(source);
                case FunctionType.SummonPet:
                    return SummonPet(target, spell, sourceTemplate);
                case FunctionType.DestroyItem:
                    return DestroySubject(target, criteria);
                case FunctionType.ToggleFlag:
                    return ToggleFlag(target, spell);
                case FunctionType.CastNanoIfPossible:
                case FunctionType.NpcCastNanoIfPossible:
                case FunctionType.CastNanoIfPossibleOnFightTarget:
                case FunctionType.NpcCastNanoIfPossibleOnFightTarget:
                    return NanoCastFunctions.TryExecute(target, source, spell, items, inventoryRepository, sourceTemplate);
                case FunctionType.CastChance:
                    return CastChance(target, source, spell, items, inventoryRepository, criteria);
                case FunctionType.AddOffProc:
                case FunctionType.AddDefProc:
                    // Registrations, not effects: ProcRules reads them from the buff, worn item or weapon on each
                    // weapon hit. Landing the buff (or a weapon's OnHit) must not fire them.
                    return true;
                case FunctionType.RemoveNano:
                    return RemoveNano(target, spell);
                case FunctionType.RemoveNanoStrain:
                    return RemoveNanoStrain(target, spell);
                case FunctionType.RemoveNanoEffects:
                    return RemoveNanoEffects(target, spell);
                case FunctionType.ReduceNanoStrainDuration:
                    return ReduceNanoStrainDuration(target, spell);
                case FunctionType.CharmNpc:
                    return CharmNpc(templateId, target, source, sourceTemplate);
                case FunctionType.RemoveBuffs:
                    return NanoRuntime.StripAllBuffs(target);
                case FunctionType.SpawnItem:
                    return SpawnItem(target, spell, criteria);
                // [quest hash, 6, 0]: the user gets the Quests.json step that SpawnQuest hash names (Sacrificed Corpses
                // 281455 [622I, 6, 0]).
                case FunctionType.SpawnQuest:
                    return (source as Player ?? target as Player) is Player questUser
                        && spell.TryReadString(0, out string spawnQuest) && !string.IsNullOrWhiteSpace(spawnQuest)
                        && questUser.Playfield?.GetService<Quests.QuestService>()?.TryGiveSpawnQuest(questUser, spawnQuest) == true;
                // [quest hash]: the user's active quest that hash completes, as its objective would (Energy Extraction Syringe
                // 281350, Jamming Device 281354). Only a carried item's own rows. A use never fails for want of the quest.
                case FunctionType.SolveQuest:
                    if ((source as Player ?? target as Player) is not Player solver || criteria?.Subject?.Definition.Id != templateId
                        || !spell.TryReadString(0, out string solveQuest) || string.IsNullOrWhiteSpace(solveQuest)
                        || solver.Playfield?.GetService<Quests.QuestService>() is not { } solving)
                        return false;
                    solving.SolveQuest(solver, solveQuest);
                    return true;
                case FunctionType.NpcSocialAnim:
                    return NpcSocialAnim(target, spell);
                case FunctionType.NpcSayRobotSpeech:
                    return NpcSay(target, spell);
                case FunctionType.NpcWipeHateList:
                    return NpcWipeHateList(target);
                case FunctionType.TauntNpc:
                    return TauntNpc(target, source, spell, sourceTemplate);
                case FunctionType.AreaTrigger:
                case FunctionType.RemoteAreaTrigger:
                {
                    Player? invoker = source as Player ?? target as Player;
                    var context = criteria?.TriggerContext ?? new AreaTriggerContext(
                        source ?? target, source ?? target, invoker, target, invoker?.Session)
                        { ExecutionTarget = target };
                    return context.Owner.Playfield?.GetService<AreaTriggerService>()?.TryExecute(spell, context) == true;
                }
                // The Grid's Exit to Controller (pf 152, OnEnter on the character stepping in): the window of the places
                // its organization's Grid can take it.
                // Notum Wars: a tower item plants its tower where the user stands; an Emergency Defense Shield Neutralizer
                // takes down the defense shield of the site the user stands in (LandControlService).
                case FunctionType.LandControlCreate:
                    return (source as Player ?? target as Player) is { } planter && criteria?.Subject is Item towerItem
                        && planter.Playfield?.GetService<LandControl.LandControlService>() is { } landControl
                        && landControl.Plant(planter, towerItem, criteria.SubjectSlot);
                case FunctionType.DisableDefenseShield:
                    return (source as Player ?? target as Player) is { } disabler && criteria?.Subject is Item disablerItem
                        && disabler.Playfield?.GetService<LandControl.LandControlService>() is { } shields
                        && shields.DisableShield(disabler, disablerItem);
                // A Shadowlands garden's Grid beam (OnTargetInVicinity): the same window, with the Shadowlands tower fields.
                case FunctionType.OrganizationGrid:
                case FunctionType.ShadowlandsGrid:
                    return target is Player gridPlayer && gridPlayer.Playfield?.GetService<Cities.CityService>() is { } cities
                        && cities.OpenGridDestinations(gridPlayer, shadowlands: spell.Is(FunctionType.ShadowlandsGrid));
                case FunctionType.NpcStopMoving:
                    return NpcStopMoving(target);
                case FunctionType.NpcTeleportToSpawnPoint:
                    return NpcTeleportToSpawnPoint(target);
                case FunctionType.NpcFightSelected:
                    return NpcFightSelected(target, source);
                default:
                    LogUtil.Debug(
                        DebugInfoDetail.Network,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Unhandled OnUse FunctionType={0} template={1} character={2}",
                            spell.FunctionType,
                            templateId,
                            target.Identity.Instance));
                    return false;
            }
        }

        static bool OpenBank(Player player, IInventoryRepository inventoryRepository, IItemBuilder items, StaticDynel? terminal)
        {
            if (player.Session == null)
                return false;

            int characterId = player.Identity.Instance;
            player.Inventory.EnsureBankHydrated(characterId, inventoryRepository, items);
            BankAccess.Open(player, terminal);
            player.Session.Send(player.Inventory.BuildBankMessage(player.Identity));
            return true;
        }

        /// <summary>What a hit came from, for module combat events: a nano's own id, or the item's template id.</summary>
        static (CombatSource Source, int Id) Origin(int templateId, ItemTemplate? sourceTemplate)
            => (sourceTemplate is NanoSpell ? CombatSource.Nano : CombatSource.Item, templateId);

        /// <summary>The same for a health event (module API 1.26): the perk, proc, special or tick it runs in goes first.</summary>
        static Modules.HitOrigin HealthOrigin((CombatSource Source, int Id) origin)
            => Modules.HitOrigin.Of(origin.Source switch
            {
                CombatSource.Nano => HealthSource.Nano,
                CombatSource.Item => HealthSource.Item,
                CombatSource.Perk => HealthSource.Perk,
                _ => HealthSource.Other
            }, origin.Id);

        static bool Hit(Character target, Character? source, ItemSpell spell, bool addDamage,
            (CombatSource Source, int Id) origin, int defaultAcStat = 0, bool questReward = false)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int minHit))
                return false;

            // Hit args: Stat, Min, Max [, AC]. Collapsed Stat, Amount, ACType when Amount<0 and third>0.
            int maxHit = minHit;
            int acStat = 0;
            if (spell.TryReadInt(2, out int third))
            {
                maxHit = third;
                if (spell.ArgumentCount == 3 && minHit < 0 && third > 0)
                {
                    acStat = third;
                    maxHit = minHit;
                }
                else if (spell.ArgumentCount >= 4)
                {
                    if (spell.TryReadInt(3, out int fourth))
                        acStat = fourth;

                    if (minHit < 0 && maxHit > 0)
                        maxHit = minHit;
                }
            }

            if (acStat == 0)
                acStat = defaultAcStat;

            var stat = (CharacterStat)statId;

            // A hostile Health hit that names no damage type deals the caster's active one: its armed weapon's type or
            // its damage type override (Nano Feast 253119 [Health, -550, -690, 0]).
            if (acStat == 0 && stat == CharacterStat.Health && minHit < 0
                && source != null && !ReferenceEquals(source, target))
                acStat = Helpers.DamageCalculator.ResolveActiveDamageType(source);

            // Daily Mission XP Reward [XP, 100, 0, 0] (levels 1-100) down to [XP, 5, 0, 0] (215+): a percentage of the
            // current level's bar, awarded as XP so it levels.
            if (stat == CharacterStat.XP && spell.ArgumentCount >= 3 && third == 0 && minHit > 0)
            {
                using (Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Daily,
                    new AORebirth.Modules.Events.StatChangeSource { DetailId = origin.Id }))
                    target.AwardLevelPercentXp(minHit);
                return true;
            }

            // Alien Daily Mission XP Reward 288545 [AlienXP, 10, 0, 0]: the same, of the current alien level's bar.
            if (stat == CharacterStat.AlienXP && spell.ArgumentCount >= 3 && third == 0 && minHit > 0)
            {
                using (Modules.StatChangeScope.Default(AORebirth.Modules.Events.StatChangeReason.Daily,
                    new AORebirth.Modules.Events.StatChangeSource { DetailId = origin.Id }))
                    target.AwardAlienLevelPercentXp(minHit);
                return true;
            }

            // Max 0 with a nonzero Min is a percentage of the stat's maximum: Complete Healing [27,100,0,0] heals fully,
            // Minor Regeneration of Health and Nano [27,5,0,91] / [214,5,0,91] restores 5%, Wall Hacks! [27,-30,0,91]
            // takes 30%. The damage type still names the hit; caster Add Damage does not apply to a percentage.
            if (spell.ArgumentCount >= 3 && third == 0 && minHit != 0
                && TryPercentOfMax(target, stat, minHit, out int percentDelta))
            {
                if (stat == CharacterStat.Health)
                    return ApplyHealthDelta(target, source, percentDelta, acStat, addDamage: false, direct: addDamage, origin: origin);
                return ApplyNanoDelta(target, source, percentDelta);
            }

            if (minHit > maxHit)
            {
                int swap = minHit;
                minHit = maxHit;
                maxHit = swap;
            }

            if (stat == CharacterStat.Health)
                return ApplyHealthRange(target, source, minHit, maxHit, acStat, addDamage, origin);

            int delta = Roll(minHit, maxHit);

            if (stat == CharacterStat.CurrentNano || stat == CharacterStat.NanoPool)
                return ApplyNanoDelta(target, source, delta);

            // A flat XP hit is an XP grant (caps, level-ups, the 220 cap); level progress is never written raw.
            if (target.IsPlayer && IsLevelProgressStat(stat))
            {
                if (stat == CharacterStat.XP && delta > 0)
                    target.AwardXp(delta, questReward ? XpSource.QuestItem : XpSource.Other);
                return stat == CharacterStat.XP && delta > 0;
            }

            target.Stats.Set(stat, target.Stats.GetOrZero(stat, StatDetail.Base) + delta, StatDetail.Base, dirty: true);
            return true;
        }

        /// <summary>
        /// DrainHit args: Stat, Min, Max, AC, Percent (Shade Dimach 213269-213274: Health, Melee AC, 70-80).
        /// Damages <paramref name="target"/> like a hostile Hit, then heals the source by Percent of the
        /// damage actually dealt. Health, or nano (Trader Accumulator proc 210941: [214, -20, -20, 0, 50] takes 20 nano
        /// and gives the trader half of it).
        /// </summary>
        static bool DrainHit(Character target, Character? source, ItemSpell spell, bool addDamage,
            (CombatSource Source, int Id) origin)
        {
            if (!spell.TryReadInt(0, out int statId)
                || (CharacterStat)statId is not (CharacterStat.Health or CharacterStat.CurrentNano)
                || !spell.TryReadInt(1, out int minHit) || !spell.TryReadInt(2, out int maxHit))
                return false;
            spell.TryReadInt(3, out int acStat);
            spell.TryReadInt(4, out int percent);
            if (minHit > maxHit)
                (minHit, maxHit) = (maxHit, minHit);
            if (maxHit >= 0 || source == null || ReferenceEquals(source, target) || target.IsDead)
                return false;

            if ((CharacterStat)statId == CharacterStat.CurrentNano)
            {
                // Only what the target actually had is taken, and only a share of that comes back (capped at the
                // source's max nano), so the drain never makes nano.
                int nanoBefore = Math.Max(0, target.Stats.GetOrZero(CharacterStat.CurrentNano));
                ApplyNanoDelta(target, source, Random.Shared.Next(minHit, maxHit + 1));
                int taken = nanoBefore - Math.Max(0, target.Stats.GetOrZero(CharacterStat.CurrentNano));
                int returned = (int)((long)taken * Math.Clamp(percent, 0, 100) / 100);
                if (returned > 0 && !source.IsDead)
                    ApplyNanoDelta(source, source, returned, selfLine: false);
                return true;
            }

            int before = Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
            ApplyHealthRange(target, source, minHit, maxHit, acStat, addDamage, origin);
            int dealt = before - Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
            int drained = (int)((long)dealt * Math.Clamp(percent, 0, 100) / 100);
            // The drain returns a share of the damage dealt; healing efficiency and reactivity do not change it.
            if (drained > 0 && !source.IsDead)
                ApplyHealthDelta(source, source, drained, 0, healModifiers: false, origin: origin);
            return true;
        }

        /// <summary>
        /// AreaHit args: Stat, Min, Max, AC, Radius (item 129650: Health -40..-141 Chemical, 3 m).
        /// Damages <paramref name="center"/> (the function's ApplyOn character) and everything the
        /// user may attack within Radius metres of it, each with its own roll. Only hostile Health hits.
        /// </summary>
        static bool AreaHit(Character center, Character? source, ItemSpell spell, bool addDamage,
            (CombatSource Source, int Id) origin)
        {
            if (!spell.TryReadInt(0, out int statId) || (CharacterStat)statId != CharacterStat.Health
                || !spell.TryReadInt(1, out int minHit) || !spell.TryReadInt(2, out int maxHit)
                || !spell.TryReadInt(4, out int radius) || radius < 0)
                return false;
            spell.TryReadInt(3, out int acStat);
            if (minHit > maxHit)
                (minHit, maxHit) = (maxHit, minHit);
            if (maxHit >= 0)
                return false;

            Character caster = source ?? center;
            Playfield? playfield = center.Playfield;
            DynelRegistry? registry = playfield?.GetService<DynelRegistry>();
            if (registry == null)
                return false;

            foreach (Dynel dynel in registry.Dynels())
            {
                if (dynel is not Character candidate || candidate.IsDead || ReferenceEquals(candidate, caster)
                    || !ReferenceEquals(candidate.Playfield, playfield)
                    || center.Distance3D(candidate) > radius
                    || !Nanos.NanoCastFunctions.IsCaughtByHostileArea(caster, candidate)
                    // The blast reaches only what its centre can see: a wall or a closed door shelters the candidate.
                    || !center.HasLineOfSightTo(candidate))
                    continue;

                // Each target's own armour cuts its own roll.
                ApplyHealthRange(candidate, caster, minHit, maxHit, acStat, addDamage, origin);
            }

            return true;
        }

        /// <summary>
        /// Weapon OnHit proc (item 205012): nano id, then chance percent. A roll of 1–100
        /// lands the nano when it is less than or equal to the chance. ApplyOn selects
        /// the recipient; <see cref="ItemTarget.Target"/> is the character who was hit.
        /// </summary>
        static bool CastChance(
            Character target,
            Character? source,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            SpellCriteria? criteria)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;
            if (!spell.TryReadInt(1, out int chance))
                return false;
            if (chance <= 0)
                return true;

            if (chance > SpellCriteria.RollMaxInclusive)
                chance = SpellCriteria.RollMaxInclusive;

            criteria ??= new SpellCriteria();
            int roll = criteria.Resolve(CharacterStat.Rnd, static _ => 0);
            if (roll > chance)
                return true;

            Character caster = source ?? target;
            Character recipient = ResolveApplyOn(target, source, spell);
            if (criteria.WeaponProc && !ReferenceEquals(recipient, caster))
            {
                // A weapon proc whose nano names only the User / Wearer is the attacker's buff (Glory, bug #773).
                ItemTemplate template = items.CreateTemplate(nanoId, nanoId, quality: 1);
                if (template.Id == nanoId && NanoSpell.From(template).ActsOnlyOnRunner)
                    recipient = caster;
            }

            if (!criteria.WeaponProc)
                return NanoRuntime.TryApplyImmediate(caster, recipient, nanoId, items, inventory, DateTime.UtcNow);

            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Begin(HealthSource.Proc, nanoId);
            return NanoRuntime.TryApplyImmediate(caster, recipient, nanoId, items, inventory, DateTime.UtcNow, fromProc: true);
        }

        /// <summary>
        /// Character a function's ApplyOn names: User / Wearer / Self is whoever used the item or cast
        /// the nano (<see cref="ResolveUser"/>), Target is the event target.
        /// </summary>
        internal static Character ResolveApplyOn(Character eventTarget, Character? source, ItemSpell spell)
        {
            switch ((ItemTarget)spell.Target)
            {
                case ItemTarget.User:
                case ItemTarget.Wearer:
                case ItemTarget.Self:
                    return ResolveUser(eventTarget, source);
                case ItemTarget.Fightingtarget:
                    Character? fighting = source?.TryResolveFightingTarget();
                    return fighting ?? eventTarget;
                default:
                    return eventTarget;
            }
        }

        /// <summary>
        /// Who used the item or cast the nano: <paramref name="source"/>, or the event target without one. A playfield
        /// nano landing on a player is that player's own cast (<see cref="NanoRuntime.IsPlayfieldLandingOn"/>), whoever
        /// used the item that cast it.
        /// </summary>
        internal static Character ResolveUser(Character eventTarget, Character? source)
            => source == null || NanoRuntime.IsPlayfieldLandingOn(eventTarget) ? eventTarget : source;

        static int Roll(int min, int max) => min >= max ? min : Random.Shared.Next(min, max + 1);

        /// <summary>
        /// A Hit on Health rolled from its Min-Max range (nano, perk, proc or item: Hit, SpecialHit, DrainHit, AreaHit).
        /// A damage range (both ends below 0) rolls as a weapon hit does: from someone else, a direct hit's ends gain the
        /// caster's Direct Nano Damage Efficiency and then its Add Damage; then the target's AC for the hit's damage type
        /// takes AC/10 off the maximum, never below the minimum (retail: Volcanic Eruption hits high-AC MSOA mobs for the
        /// same number every time, its minimum). A hit with min = max, as most ticks are, is not changed by armour.
        /// Any other range (a heal) rolls as it stands.
        /// </summary>
        static bool ApplyHealthRange(Character target, Character? source, int minHit, int maxHit, int acStat, bool addDamage,
            (CombatSource Source, int Id) origin)
        {
            if (minHit > maxHit)
                (minHit, maxHit) = (maxHit, minHit);
            if (maxHit >= 0)
                return ApplyHealthDelta(target, source, Roll(minHit, maxHit), acStat, addDamage, direct: addDamage, origin: origin);

            Character caster = source ?? target;
            int low = -maxHit;
            int high = -minHit;
            if (!ReferenceEquals(caster, target) && addDamage)
            {
                low = ScaleByPercent(low, caster, CharacterStat.NanoDamageMultiplier);
                high = ScaleByPercent(high, caster, CharacterStat.NanoDamageMultiplier);
                // Add Damage can be negative (retail); the hit still does at least 1, as a weapon hit does.
                if (Helpers.DamageCalculator.TryGetAddDamageStat(acStat, out CharacterStat addDamageStat))
                {
                    int bonus = StatCollection.Normalize(caster.Stats.GetOrZero(addDamageStat));
                    low += bonus;
                    high += bonus;
                }
            }

            low = Math.Max(1, low);
            int armor = Helpers.DamageCalculator.ArmorClassAgainst(target, acStat);
            high = Math.Max(low, (int)(high - (armor / 10.0)));

            // The modifiers are in the roll: the delta goes on as a plain hit.
            return ApplyHealthDelta(target, source, -Roll(low, high), acStat, addDamage: false, direct: false, origin: origin);
        }

        /// <summary>
        /// A Hit on Health. <paramref name="direct"/> is a landing hit rather than a timed tick; <paramref name="addDamage"/>
        /// lets the caster's Add Damage in (not for a percentage hit). Nano or item alike: direct damage on someone else gains
        /// the caster's Direct Nano Damage Efficiency (536) percent before Add Damage, a direct heal the caster's Healing
        /// Efficiency (535) percent, and every heal, ticks included, the recipient's Heal Reactivity (689) percent.
        /// <paramref name="healModifiers"/> false (a drain's own heal) leaves a heal as it is.
        /// </summary>
        static bool ApplyHealthDelta(Character target, Character? source, int delta, int acStat, bool addDamage = false,
            bool direct = false, bool healModifiers = true, (CombatSource Source, int Id) origin = default)
        {
            Character caster = source ?? target;

            if (delta < 0)
            {
                // ApplyDamage would refuse it: no reflect back at the caster, no shields spent, no pet hurt for it.
                if (target.IsLeavingPlayfield)
                    return true;

                // A hostile nano hit from someone else can break crowd control before its threat lands.
                if (!ReferenceEquals(caster, target))
                {
                    // ApplyDamage would refuse it (a mind-controlled teammate's damage nano still ticking once the control
                    // is over): it must not spend shields or break buffs either.
                    if (caster is Player && target is Player && !CombatRules.CanAttack(caster, target))
                        return true;

                    // A hostile nano hit (a nuke or a damage tick) gives a sneaking target away.
                    target.BreakSneak();
                    target.RollBuffBreaks(BuffBreakCause.SpellAttack, caster);

                    if (direct)
                        delta = -ScaleByPercent(-delta, caster, CharacterStat.NanoDamageMultiplier);

                    // Direct hits (nukes, DrainHit, AreaHit) gain the caster's Add Damage for their damage type. It can be
                    // negative (retail); the hit still does at least 1, as a weapon hit does.
                    if (addDamage && Helpers.DamageCalculator.TryGetAddDamageStat(acStat, out CharacterStat addDamageStat))
                        delta = Math.Min(-1, delta - StatCollection.Normalize(caster.Stats.GetOrZero(addDamageStat)));
                }

                // The target's reflect for the hit's damage type (its AC stat id) applies to nano damage too; a damage
                // shield answers weapon hits only.
                int damage = DamageReturn.Resolve(caster, target, caster.ScaleOutgoingDamage(target, -delta), acStat, shield: false,
                    out DamageReturn.Returned returned);
                DamageReturn.Announce(caster, target, returned);
                damage = target.TakeOffShields(caster, damage, acStat, out int absorbed);
                Modules.HitOrigin from = HealthOrigin(origin);
                damage = target.DivertToPets(caster, damage, new Modules.HealthHit(from.Source, from.Id, 0, acStat, HealthResult.Hit));
                // An evading NPC takes nothing (ApplyDamage drops it).
                Modules.ModuleHooks.CombatResolved(caster, target, origin.Source, origin.Id,
                    target.IsEvading ? CombatResult.Evaded : CombatResult.Hit, target.IsEvading ? 0 : damage, acStat);
                int before = Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
                if (target.IsEvading)
                    Modules.ModuleHooks.HealthMissed(caster, target, from.Source, from.Id, HealthResult.Evaded, damageType: acStat);
                target.ApplyDamage(caster, damage, HitType.Normal, returnedHit: false, new Modules.HealthHit(from.Source, from.Id, 0,
                    acStat, HealthResult.Hit, absorbed, returned.TurnedAway));

                int after = Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
                int actual = before - after;
                // HealthDamage carries post-hit HP; clear dirty Health so Tick's Stat flush
                // does not also print a second "unknown damage" line.
                target.Stats.ClearDirty(CharacterStat.Health);
                if (actual > 0)
                    target.AnnounceHealthDamage(caster, after, -actual, acStat);

                DamageReturn.Apply(caster, target, returned);
                return true;
            }

            if (healModifiers)
            {
                if (direct)
                    delta = ScaleByPercent(delta, caster, CharacterStat.HealMultiplier);
                delta = ScaleByPercent(delta, target, CharacterStat.HealReactivity);
            }

            int maxHealth = Math.Max(1, target.Stats.GetOrZero(CharacterStat.MaxHealth));
            int current = Math.Max(0, target.Stats.GetOrZero(CharacterStat.Health));
            int applied = Math.Min(delta, Math.Max(0, maxHealth - current));
            if (applied <= 0)
            {
                if (delta > 0)
                    Modules.ModuleHooks.HealthGiven(caster, target, HealthOrigin(origin), 0, delta);
                return true;
            }

            int healed = current + applied;
            target.Stats.Set(CharacterStat.Health, healed, StatDetail.Base, dirty: true);
            target.Stats.ClearDirty(CharacterStat.Health);
            target.AnnounceHealthDamage(caster, healed, applied, damageTypeStat: 0);
            Modules.ModuleHooks.HealthGiven(caster, target, HealthOrigin(origin), applied, delta - applied);
            GiveFeedback.HealthGiven(caster, target, applied);
            Ai.HealThreat.Apply(caster, target, applied);
            return true;
        }

        /// <summary><paramref name="amount"/> raised (or lowered) by <paramref name="owner"/>'s percent stat; never below 0.</summary>
        static int ScaleByPercent(int amount, Character owner, CharacterStat percentStat)
        {
            int percent = StatCollection.Normalize(owner.Stats.GetOrZero(percentStat));
            return percent == 0 ? amount : (int)Math.Max(0, (long)amount * (100 + percent) / 100);
        }

        /// <summary>
        /// <paramref name="percent"/> of the target's MaxHealth (Health) or MaxNanoEnergy (CurrentNano / NanoPool),
        /// at least 1 point either way. False for any other stat, which keeps the flat Hit roll.
        /// </summary>
        static bool TryPercentOfMax(Character target, CharacterStat stat, int percent, out int delta)
        {
            delta = 0;
            CharacterStat maxStat;
            if (stat == CharacterStat.Health)
                maxStat = CharacterStat.MaxHealth;
            else if (stat is CharacterStat.CurrentNano or CharacterStat.NanoPool)
                maxStat = CharacterStat.MaxNanoEnergy;
            else
                return false;

            long max = Math.Max(0, target.Stats.GetOrZero(maxStat));
            long amount = Math.Max(1, max * Math.Abs(percent) / 100);
            delta = (int)Math.Min(int.MaxValue, amount) * Math.Sign(percent);
            return true;
        }

        /// <summary>
        /// CurrentNano changed by <paramref name="delta"/>, held to 0..MaxNanoEnergy. Nano another character
        /// (<paramref name="source"/>) gives is reported to both of them; nano a player's own item or nano gives them
        /// prints their "You increased your nanopool" line unless <paramref name="selfLine"/> is false (a drain's return).
        /// </summary>
        static bool ApplyNanoDelta(Character target, Character? source, int delta, bool selfLine = true)
        {
            int maxNano = Math.Max(0, target.Stats.GetOrZero(CharacterStat.MaxNanoEnergy));
            int current = Math.Max(0, target.Stats.GetOrZero(CharacterStat.CurrentNano));
            int next = delta >= 0
                ? current + Math.Min(delta, Math.Max(0, maxNano - current))
                : Math.Max(0, current + delta);

            if (next == current)
                return true;

            target.Stats.Set(CharacterStat.CurrentNano, next, StatDetail.Base, dirty: true);
            if (next > current)
            {
                if (source == null || ReferenceEquals(source, target))
                {
                    if (selfLine)
                        GiveFeedback.NanoGainedSelf(target, next - current);
                }
                else
                    GiveFeedback.NanoGiven(source, target, next - current);
            }
            return true;
        }

        /// <summary>
        /// TimedEffect [stat, amount, duration in centiseconds]: the stat gains the amount until the duration runs out
        /// (Computer Literacy Tutoring Device 55686: [161, 50, 12000] = +50 Computer Literacy for 2 minutes). Not
        /// saved: a logout ends it.
        /// </summary>
        static bool TimedEffect(int templateId, Character target, Character? source, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int amount)
                || !spell.TryReadInt(2, out int durationCentiseconds) || durationCentiseconds <= 0 || amount == 0)
                return false;

            var stat = (CharacterStat)statId;
            if (stat is CharacterStat.Health or CharacterStat.Cash)
                return false;

            ResolveApplyOn(target, source, spell).AddTimedEffect(
                templateId, stat, amount, DateTime.UtcNow.AddMilliseconds(durationCentiseconds * 10.0));
            return true;
        }

        /// <summary>LockSkill args: Stat, Value (seconds). The leading Action word is not stored in items.dat.</summary>
        internal static bool TryReadSkillLock(ItemSpell spell, out int statId, out int durationSeconds)
        {
            durationSeconds = 0;
            return spell.TryReadInt(0, out statId) && spell.TryReadInt(1, out durationSeconds);
        }

        static bool LockSkill(Character target, Character? source, ItemSpell spell)
        {
            if (!TryReadSkillLock(spell, out int statId, out int durationSeconds))
                return false;

            Character locked = ResolveApplyOn(target, source, spell);
            int seconds = locked.LockSkill(statId, durationSeconds, DateTime.UtcNow);

            // Health and Nano Stim LockSkill [123, 40] shows as SpecialUsed, then SpecialAvailable when it runs out.
            // The client scales the duration by SkillLockModifier itself: it is told the scripted one.
            if (locked is Player player)
                player.ShowSkillLock(statId, durationSeconds, seconds);

            return true;
        }

        /// <summary>
        /// LockPerk [3, perk id, seconds]: the perk's actions stay unusable (IsPerkUnlocked fails) until the lock
        /// expires, e.g. Heal [3, 401, 240] on use and [3, 401, 20] on failure. Only players hold perks.
        /// </summary>
        internal static bool TryReadPerkLock(ItemSpell spell, out int perkId, out int durationSeconds)
        {
            durationSeconds = 0;
            return spell.TryReadInt(1, out perkId) && spell.TryReadInt(2, out durationSeconds);
        }

        static bool LockPerk(Character target, Character? source, ItemSpell spell)
        {
            if (!TryReadPerkLock(spell, out int perkId, out int durationSeconds))
                return false;

            if (ResolveApplyOn(target, source, spell) is Player player)
                player.LockPerk(perkId, durationSeconds, DateTime.UtcNow);
            return true;
        }

        static bool Set(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int value))
                return false;

            // Level and its progress move only through XP grants and the GM level set, which hold the 220 cap.
            if (target.IsPlayer && IsLevelProgressStat((CharacterStat)statId))
                return false;

            target.Stats.Set((CharacterStat)statId, value, StatDetail.Base, dirty: true);
            // Here and not on the stat's change: Track<Type>Damage is written 1 every time, and each write counts.
            (target as NpcCharacter)?.DamageTaken?.Restart(target.Stats, (CharacterStat)statId);
            return true;
        }

        /// <summary>Level, XP, SK and the level bar: player values only XP grants and the GM level set may change.</summary>
        static bool IsLevelProgressStat(CharacterStat stat)
            => stat is CharacterStat.Level or CharacterStat.XP or CharacterStat.SK
                or CharacterStat.LastXP or CharacterStat.NextXP;

        static bool SetFlag(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int bitIndex))
                return false;

            if (bitIndex < 0 || bitIndex > 31)
                return false;

            var stat = (CharacterStat)statId;
            int current = target.Stats.GetOrZero(stat, StatDetail.Base);
            target.Stats.Set(stat, current | (1 << bitIndex), StatDetail.Base, dirty: true);
            return true;
        }

        static bool ClearFlag(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int bitIndex))
                return false;

            if (bitIndex < 0 || bitIndex > 31)
                return false;

            var stat = (CharacterStat)statId;
            int current = target.Stats.GetOrZero(stat, StatDetail.Base);
            target.Stats.Set(stat, current & ~(1 << bitIndex), StatDetail.Base, dirty: true);
            return true;
        }

        static bool ToggleFlag(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int statId) || !spell.TryReadInt(1, out int bitIndex))
                return false;

            if (bitIndex < 0 || bitIndex > 31)
                return false;

            var stat = (CharacterStat)statId;
            int current = target.Stats.GetOrZero(stat, StatDetail.Base);
            target.Stats.Set(stat, current ^ (1 << bitIndex), StatDetail.Base, dirty: true);
            return true;
        }

        static bool RemoveNano(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int nanoId))
                return false;

            return NanoRuntime.TryStripNano(target, nanoId);
        }

        static bool RemoveNanoStrain(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int strain))
                return false;

            return NanoRuntime.TryStripStrain(target, strain);
        }

        /// <summary>
        /// Catalog shape: NCU limit, nano school, count. Machine/ 273194's [65, 4, 3] removes the three most recently cast
        /// Psionic nanos of 65 NCU or less from the target (<see cref="NanoRuntime.StripNanoSchool"/>).
        /// </summary>
        static bool RemoveNanoEffects(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int maxNcu) || !spell.TryReadInt(1, out int school)
                || !spell.TryReadInt(2, out int count))
                return false;

            return NanoRuntime.StripNanoSchool(target, school, maxNcu, count);
        }

        /// <summary>
        /// Catalog shape: strain, seconds. The target's NCU entries of that strain end that much sooner; one this runs
        /// out leaves NCU. Free Movement 204104 takes root (146) down by 15 s, snare (145) by 150 s and 147 by 30 s; a
        /// charm's OnTerminate (231008: strain 225, 2000000) clears its line outright.
        /// </summary>
        static bool ReduceNanoStrainDuration(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int strain) || !spell.TryReadInt(1, out int seconds))
                return false;

            return NanoRuntime.ReduceStrainDuration(target, strain, seconds);
        }

        /// <summary>
        /// No arguments: the target NPC serves the caster as a pet while the charm nano (<paramref name="templateId"/>,
        /// already in the target's NCU when its OnUse runs) lasts. Its pet type is the mindcontrolled place the nano's
        /// TestNumPets lets it fill (<see cref="Pets.PetTypes.CharmType"/>: 99192 7000, 99209 7001). The PetType stat
        /// the nano's ChangeVariable sets (12 / 11) is the client's pet kind and stays as the data has it. Over-equip
        /// judges the caster against the nano's ToUse rows, as for a summoned pet.
        /// </summary>
        static bool CharmNpc(int templateId, Character target, Character? source, ItemTemplate? sourceTemplate)
        {
            if (target is not NpcCharacter npc || source is not Player owner || npc.Playfield == null)
                return false;

            IReadOnlyList<ItemRequirement> requirements =
                sourceTemplate?.Actions.Find(action => action.ActionType == (int)ActionType.ToUse)?.Requirements ?? [];
            return npc.Playfield.GetRequiredService<Pets.PetService>()
                .Charm(owner, npc, templateId, Pets.PetTypes.CharmType(requirements), requirements);
        }

        /// <summary>
        /// Catalog shape: hash, max QL, min QL (aodb HighItemIdMinQl), then TimeExist, Flags and Rel (below). One row grants
        /// one item from the QL window min..max (<see cref="HashItemMinter.MintSpawnItem"/>; the max scales with the casting
        /// item's QL): a category gives any of its families the window allows, a leaf family its highest QL at or below the
        /// max. A random-loot row (Flags bit 2) of an item with a QL range gives from loot.containerQualityBelowPercent under
        /// its QL up to it instead (<see cref="SpawnQualityVariance"/>). A player gets it in inventory; an NPC carries it and its corpse drops it alongside the item table loot.
        /// </summary>
        /// <summary>SpawnItem Flags: the item goes to the user's inventory rather than the world.</summary>
        const int SpawnItemIntoInventory = 1;

        /// <summary>
        /// SpawnItem Flags: the row is a random loot roll (Soul Capsule 236635, Personal Safe 156696/156695, Collector chests
        /// 286438: 3). Without it the row gives a fixed item at the QL it asks (Unpolluted Crystal 235298/235299, Nano Input
        /// Hoods 248813, 248757, 248763: 1).
        /// </summary>
        const int SpawnItemRandomLoot = 2;

        /// <summary>SpawnItem Flags: RelX/Y/Z is a playfield position, not an offset from the user.</summary>
        const int SpawnItemAbsolutePosition = 4;

        /// <summary>SpawnMonster2 Flags: RelX/Y/Z is a playfield position.</summary>
        const int SpawnMonsterAtWorldPosition = 1;

        /// <summary>
        /// SpawnMonsterRot's Unk151, after Hash, level, TimeExist, Flags, RelX/Y/Z and Unk1-3: the spawn's heading in degrees.
        /// </summary>
        const int SpawnMonsterRotHeadingArgument = 10;

        internal static bool SpawnItem(Character target, ItemSpell spell, SpellCriteria? criteria)
        {
            if (!spell.TryReadString(0, out string hash) || hash.Length == 0)
                return false;
            if (!spell.TryReadInt(1, out int quality) || quality <= 0)
                return false;
            // The third argument is the window's lowest QL (0 or 1 on most rows). It was once read as a mode, and any other
            // value refused the whole row, so a row asking min QL 2 or more gave nothing.
            int minQuality = spell.TryReadInt(2, out int lowest) ? lowest : 1;

            // Arguments: hash, max QL, min QL, TimeExist (seconds), Flags, RelX/Y/Z. Flags bit 1 puts the item in the
            // inventory (nano 160979, Bronze Chest of the Collector 286438: 1 and 3); without it the item is placed in the
            // world for TimeExist (Bonfire Kit 223773 and Portable Market Interface 257958: 0, at the user plus Rel;
            // Laser Tagging Device 259782: 8). Bit 4 makes Rel an absolute position (Unicorn Scriptstarter 257352).
            // An items.dat without these arguments keeps the inventory behaviour. The same holds for an NPC user: The
            // Beast's Pandemonium 4 (245412) ends with Energy Vortex EEVR at Flags 0, so it lands on the floor beside it;
            // the inventory case is carried loot its corpse drops.
            bool hasFlags = spell.TryReadInt(4, out int spawnFlags);
            bool intoWorld = hasFlags && (spawnFlags & SpawnItemIntoInventory) == 0;
            bool randomLoot = hasFlags && (spawnFlags & SpawnItemRandomLoot) != 0;

            // A SpawnAll hash makes one item per child branch; any other hash makes one.
            var minted = new List<Item>();
            if (target is NpcCharacter npc)
            {
                if (npc.Playfield == null)
                    return false;

                HashItemMinter npcMinter = npc.Playfield.GetRequiredService<HashItemMinter>();
                npcMinter.MintSpawnItem(
                    hash, minQuality, quality, intoWorld ? ItemSource.Other : ItemSource.Loot, minted,
                    SpawnQualityVariance(npc.Playfield.GetService<Configuration.GameplaySettings>(), npcMinter, randomLoot, criteria));
                bool carriedAny = false;
                foreach (Item carried in minted)
                {
                    if (intoWorld)
                    {
                        SpawnItemIntoWorld(npc, carried, spell, spawnFlags);
                        carriedAny = true;
                    }
                    else
                    {
                        carriedAny |= npc.TryCarryLoot(carried);
                    }
                }

                return carriedAny;
            }

            if (target is not Player player || player.Playfield == null || player.Session == null)
                return false;

            HashItemMinter minter = player.Playfield.GetRequiredService<HashItemMinter>();
            int variance = SpawnQualityVariance(player.Playfield.GetService<Configuration.GameplaySettings>(), minter, randomLoot, criteria);
            minter.MintSpawnItem(hash, minQuality, quality, ItemSource.Other, minted, variance);
            if (minted.Count == 0)
                return false;

            bool grantedAny = false;
            foreach (Item item in minted)
                grantedAny |= GrantSpawnedItem(player, item, spell, intoWorld, spawnFlags);

            return grantedAny;
        }

        /// <summary>
        /// How far below its QL a SpawnItem row may roll (percent), or -1 for the row's own min..max window. A random-loot
        /// row (<see cref="SpawnItemRandomLoot"/>) of an item with a QL range (Soul Capsule 236635/238946, Personal Safe
        /// 156696/156695: its QL follows the item's) gives from loot.containerQualityBelowPercent under the row's QL up to
        /// it, never above; a one-id item (the Collector chests, constant QL 300) gives any child its window allows. Team
        /// request #154. A fixed row keeps its window, so it gives exactly the QL it asks: the Unpolluted Crystal gives a
        /// Purified Crystal at its own QL, a Nano Input Hood itself at its QL + 1 (bug #1070).
        /// </summary>
        static int SpawnQualityVariance(Configuration.GameplaySettings? gameplay, HashItemMinter minter, bool randomLoot, SpellCriteria? criteria)
        {
            if (!randomLoot || criteria?.Subject is not Item subject || !minter.SpansQualities(subject.LowId, subject.HighId))
                return -1;

            return gameplay?.Loot.ContainerQualityBelowPercent ?? new Configuration.GameplayLoot().ContainerQualityBelowPercent;
        }

        /// <summary>One SpawnItem result for a player: into the world, onto a stack, or into an inventory slot.</summary>
        static bool GrantSpawnedItem(Player player, Item item, ItemSpell spell, bool intoWorld, int spawnFlags)
        {
            // Other outcomes were possible (the use was not refused up front), but this roll is a Unique already held.
            if (Trade.TradeRules.IsUnique(item) && Trade.TradeRules.WouldDuplicateUnique(player, item.LowId, item.HighId))
            {
                ClientFeedback.SendFormatted(player, ClientFeedback.AlreadyHaveUniqueItem, item.Name);
                return true;
            }

            if (intoWorld)
            {
                SpawnItemIntoWorld(player, item, spell, spawnFlags);
                return true;
            }

            if (AutoConsumedItems.TryConsume(player, item))
                return true;
            // TimeExist (seconds) makes it temporary: the Inner Sanctum Pass from 207107 lasts 60 (bug #1036). It then
            // stacks only with items on the same clock (InventoryStacking.SameStack), so it never joins a lasting stack.
            if (spell.TryReadInt(3, out int timeExist) && timeExist > 0)
                item.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(timeExist);
            if (InventoryStacking.TryGrantOntoStack(player, item, player.Playfield!.GetService<InventoryFlushService>()))
                return true;
            if (!player.Inventory.TryPlace(item, out Container page, out int slot))
                return false;

            player.Inventory.MarkDirty(item, page, slot);
            player.Playfield!.GetService<InventoryFlushService>()?.NotifyDirty(player);
            Modules.ModuleHooks.ItemMoved(player, item, Modules.ModuleHooks.Place(AORebirth.Modules.Events.ItemPlaceKind.None),
                Modules.ModuleHooks.Place(AORebirth.Modules.Events.ItemPlaceKind.Inventory));
            if (ReferenceEquals(page, player.Inventory.Overflow))
            {
                // A full inventory: it waits in overflow, which keeps only its newest items.
                // The window sent by Trim brings a temporary item's own update with it.
                if (!TemporaryItems.IsAnnounced(item))
                    OverflowGrants.Send(player, item);
                OverflowGrants.Trim(player, 1, "item given by a function");
                return true;
            }

            if (TemporaryItems.TrySendGranted(player, item))
                return true;
            player.Session!.Send(
                new AddTemplateMessage
                {
                    Identity = player.Identity,
                    HighId = item.HighId,
                    LowId = item.LowId,
                    Quality = item.Quality,
                    Count = item.StackCount
                });
            return true;
        }

        /// <summary>A world SpawnItem: placed at the user plus Rel (or at Rel when absolute) for TimeExist seconds.</summary>
        static void SpawnItemIntoWorld(Character user, Item item, ItemSpell spell, int spawnFlags)
        {
            spell.TryReadInt(3, out int timeExist);
            spell.TryReadInt(5, out int relX);
            spell.TryReadInt(6, out int relY);
            spell.TryReadInt(7, out int relZ);
            AORebirth.Core.Vector.Vector3 at = user.Position;
            var position = (spawnFlags & SpawnItemAbsolutePosition) != 0
                ? new AORebirth.Core.Vector.Vector3(relX, relY, relZ)
                : new AORebirth.Core.Vector.Vector3(at.x + relX, at.y + relY, at.z + relZ);
            user.Playfield!.GetRequiredService<SpawnService>().SpawnDroppedItem(
                item,
                position,
                user.Rotation,
                user.Identity,
                timeExist > 0 ? TimeSpan.FromSeconds(timeExist) : WorldItemTransfers.DroppedItemLifetime);
        }

        /// <summary>
        /// Catalog shape is one animation id. <see cref="CharacterActionType.NpcSocialAnim"/>
        /// carries that id in <c>Target.Instance</c>.
        /// </summary>
        static bool NpcSocialAnim(Character target, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int animId) || animId <= 0)
                return false;

            var message = new CharacterActionMessage
            {
                Identity = target.Identity,
                Unknown = 0,
                Action = CharacterActionType.NpcSocialAnim,
                Target = new Identity { Type = IdentityType.None, Instance = animId }
            };

            if (target.Cell != null)
                target.Cell.Announce(message);
            else if (target is Player player)
                player.Session?.Send(message);

            return true;
        }

        /// <summary>
        /// NpcSayRobotSpeech (Text, Value): the text is said to the NPC the function lands on, and its NPC scripts hear
        /// the Value as <see cref="NpcScripts.NpcScriptTrigger.NpcSay"/>. Alappaa's Bane of Ice 269992 says
        /// "{stock_pet_attack_accept}", Value 1, to the Pulsating Ice Obelisk; its script decides what that does (live:
        /// the obelisk dies). Nothing is sent to clients: live shows no chat from the obelisk. False on anyone but an NPC.
        /// </summary>
        static bool NpcSay(Character target, ItemSpell spell)
        {
            if (target is not NpcCharacter npc || npc.IsDead)
                return false;

            if (!spell.TryReadInt(1, out int value))
                value = 0;
            npc.Scripts?.Raise(NpcScripts.NpcScriptTrigger.NpcSay, value);
            return true;
        }

        static bool NpcWipeHateList(Character target)
        {
            if (target is not NpcCharacter npc || npc.Brain == null)
                return false;

            npc.Brain.StopFighting();
            npc.Brain.ClearHate();
            return true;
        }

        /// <summary>
        /// TauntNpc args: Amount. The NPC hates whoever taunted it by that much, on the same scale as damage taken
        /// (Mongo Slam! 100194: 2000 to 4000 by the caster's skill). Threat comes from the same sources as damage
        /// threat (NpcCharacter.OnDamaged): a player or a player's pet. True means the taunt was
        /// delivered; a pacified or evading NPC still keeps no hate. Negative amounts (detaunts) are not implemented.
        /// The taunt is a hostile nano hitting the NPC, so it first rolls the NPC's calm and other crowd control for a
        /// break as a nano attack does (ChanceOfBreakOnSpellAttack), not as a debuff landing (bug #776: Mongo never broke
        /// a calm). Empowered Sleep 224133 and Contemplation 155577 never break on a debuff (0) but always on a nano
        /// attack (100), and players expect Mongo to break them.
        /// The taunt inside a debuff an aura pulses (Null Space Disruptor 154725's child 154711: 315) is not delivered:
        /// debuff auras draw no aggro. An aura that only taunts (Mongo Rampage! 204199) still does.
        /// </summary>
        static bool TauntNpc(Character target, Character? source, ItemSpell spell, ItemTemplate? carrier)
        {
            if (NanoCastFunctions.IsAuraPulse && carrier is NanoSpell { IsHostile: true, IsBuff: true })
                return true;
            if (target is not NpcCharacter npc || npc.Brain == null || source == null || ReferenceEquals(source, npc))
                return false;
            if (!source.IsPlayer && source is not NpcCharacter { PetOwner: Player })
                return false;
            // A taunt is an attack: an NPC its source may not attack (an Alien Napalm, a gas-shielded or Immortal one)
            // takes no hate from it, whatever item or nano carried it (an Aggression Enhancer used on it directly).
            if (!CombatRules.CanAttack(source, npc))
                return false;
            if (!spell.TryReadInt(0, out int amount) || amount <= 0)
                return false;

            npc.RollBuffBreaks(BuffBreakCause.SpellAttack, source);

            // A taunt is a loud pull (Gameplay.json socialAggro.tauntRadiusPercent), called from where the NPC stands now.
            npc.Brain.AddThreatFrom(source, amount, ZoneEngine_New.Core.Configuration.SocialCall.Taunt);
            return true;
        }

        static bool NpcStopMoving(Character target)
        {
            if (target is not NpcCharacter npc)
                return false;

            if (npc.Brain != null)
                npc.Brain.StopPathing();
            else
                npc.Motor.ClearPath();
            return true;
        }

        static bool NpcTeleportToSpawnPoint(Character target)
        {
            if (target is not NpcCharacter npc || npc.Brain is not NpcBrain brain || brain.Home is not Vector3 home)
                return false;

            brain.StopPathing();
            npc.Motor.Warp(home);
            return true;
        }

        static bool NpcFightSelected(Character target, Character? source)
        {
            NpcCharacter? npc = target as NpcCharacter ?? source as NpcCharacter;
            if (npc?.Brain == null)
                return false;

            Character? opponent = ReferenceEquals(npc, target) ? source : target;
            if (opponent == null || ReferenceEquals(opponent, npc) || opponent.IsDead)
                return false;
            if (!ReferenceEquals(opponent.Playfield, npc.Playfield))
                return false;

            npc.Brain.AddThreatFrom(opponent, NpcAiRules.ProximityHate);
            npc.StartFighting(opponent.Identity, 0);
            return true;
        }


        /// <summary>
        /// Announcement [text, 0, 0, 0, 1] (53244): the text goes to every player online, as retail's world bosses use it
        /// (Father Time's Immortal 306203 when it lands and when it ends; team request #194). Only an NPC may: a player or
        /// a player's pet that gets hold of such an item or nano says nothing.
        /// </summary>
        static bool Announce(Character target, Character? source, ItemSpell spell)
        {
            if (ResolveUser(target, source) is not NpcCharacter { Pet: null } speaker || speaker.PetOwner != null
                || !spell.TryReadString(0, out string text) || string.IsNullOrWhiteSpace(text)
                || speaker.Playfield?.GetService<ZoneEngine_New.Core.World.ServerAnnouncements>() is not { } announcements)
                return false;

            announcements.Announce(text);
            return true;
        }

        static bool SystemText(Player player, ItemSpell spell)
        {
            if (player.Session == null || !spell.TryReadString(0, out string text) || text.Length == 0)
                return false;

            if (spell.Is(FunctionType.SystemText))
            {
                text = FormatSystemText(player, spell, text);
                // Live: FormatFeedback 110/707 with the text as its one argument.
                ClientFeedback.SendFormatted(player, ClientFeedback.PlainText, text);
                return true;
            }

            player.Session.Send(
                new ChatTextMessage
                {
                    Identity = player.Identity,
                    Text = text,
                    Unknown1 = 0,
                    Unknown2 = 0
                });
            return true;
        }

        static string FormatSystemText(Player player, ItemSpell spell, string text)
        {
            // RDB SystemText carries Text, four stat arguments, then ToClient. Older items.dat
            // exports discarded those arguments; leave their text unchanged rather than guess a stat.
            if (spell.ArgumentCount < 5 || !text.Contains('%'))
                return text;

            var formatted = new StringBuilder(text.Length);
            int argument = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '%')
                {
                    formatted.Append(text[i]);
                    continue;
                }

                if (++i == text.Length)
                    return text;
                if (text[i] == '%')
                {
                    formatted.Append('%');
                    continue;
                }

                // Only the integer stat substitution evidenced in the RDB is handled here.
                // Unknown formats retain the original text instead of consuming unrelated arguments.
                if (text[i] != 'd' || argument > 4
                    || !spell.TryReadInt(argument++, out int statId) || statId < 0)
                    return text;

                formatted.Append(player.Stats.GetOrZero((CharacterStat)statId).ToString(CultureInfo.InvariantCulture));
            }

            return formatted.ToString();
        }

        /// <summary>
        /// Absolute OnUse teleport. Positional args are RelX, RelY, RelZ, destination playfield.
        /// A destination playfield of 0 is a soft in-place teleport on the current playfield
        /// (e.g. 258912 Entrance to Hangar), like LineTeleport's intrazone lift.
        /// Naming the playfield a proxy instance copies stays in that instance.
        /// Leaving the playfield is one-way: it clears any stored proxy return door. A move within the playfield keeps
        /// it, so an interior's exit still leads back out after an in-room teleport (Bio MARE's Emergency Exit).
        /// </summary>
        /// <summary>How far above a vetoed landing's safe position the floor under it is looked for.</summary>
        const double SafeLandingLift = 1.0;

        /// <summary>
        /// A Teleport from <paramref name="source"/>'s nano or item. An NPC that throws a player out of its own reach
        /// waits for them before it resets (MonsterCombatRules.json DisplacedGraceSeconds).
        /// </summary>
        static bool TeleportBy(Character? source, Player player, ItemSpell spell)
        {
            Ai.NpcBrain? thrower = (source as NpcCharacter)?.Brain;
            // Judged where the player stands now: only one it could hit is waited for.
            double grace = thrower?.DisplacedGraceFor(player) ?? 0;
            if (!Teleport(player, spell))
                return false;

            thrower?.MarkDisplaced(player, grace);
            return true;
        }

        static bool Teleport(Player player, ItemSpell spell)
        {
            if (player.Session == null || player.Playfield == null)
                return false;

            if (!spell.TryReadInt(0, out int x)
                || !spell.TryReadInt(1, out int y)
                || !spell.TryReadInt(2, out int z)
                || !spell.TryReadInt(3, out int playfieldId))
                return false;

            return TeleportTo(player, playfieldId, new Vector3(x, y, z));
        }

        /// <summary>
        /// The Teleport function's move, shared with Knubot's <c>{teleport}</c>: playfield 0 or the current one is a soft
        /// in-place move, any other is a one-way zone change to a playfield GameData knows.
        /// </summary>
        internal static bool TeleportTo(Player player, int playfieldId, Vector3 position)
        {
            if (player.Session == null || player.Playfield == null)
                return false;

            double x = position.x, y = position.y, z = position.z;
            Playfield source = player.Playfield;
            bool samePlayfield = IsCurrentPlayfield(source, playfieldId);
            if (!samePlayfield)
            {
                if (playfieldId < 0)
                    return false;

                IGameData gameData = source.GetRequiredService<IGameData>();
                if (!GameDataPaths.PlayfieldExists(gameData.RootPath, playfieldId))
                    return false;
            }

            if (!samePlayfield)
                ClearProxyReturn(player);
            source.GetService<WorldSimulationAccess>()?.Instance?.ForgetCharacterTriggers(player.Identity.Instance);

            if (samePlayfield)
            {
                Vector3 local = source.SnapFeetToFloor(new Vector3(x, y, z));
                // The Exit Device's (1, 0, 1) is in no room: the client vetoes it to the middle of room 0.
                // GetSafePos stands at the room's tile floor height; a room whose mesh floor is above its tiles (a city
                // raid ship's start room, 2026-12-12: the player landed in the floor) puts the feet on the mesh.
                if (source is AcgDungeonPlayfield dungeon && dungeon.TryVetoLanding(local, out Vector3 safe))
                    local = source.TrySnapFeetToFloor(new Vector3(safe.x, safe.y + SafeLandingLift, safe.z), out Vector3 floor)
                        ? floor
                        : safe;

                FinishSamePlayfieldMove(player, source, local, heading: null, source.PlaceId);
                return true;
            }

            // An unloaded destination builds in the background; the move completes on this player's tick.
            return source.GetRequiredService<PlayfieldManager>().WithPlayfield(playfieldId, player, destination =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session)
                    return;
                session.TransferToPlayfield(destination, destination.SnapFeetToFloor(new Vector3(x, y, z)));
            }, new ZoneEngine_New.Core.World.RemoteArrival(new Vector3(x, y, z), Kind: AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport));
        }

        /// <summary>
        /// LineTeleport names a Destinations.dat line: <c>{Playfield3, packed, destPlayfield}</c>.
        /// A destination playfield of 0, or the current one, stays on the character's current playfield (inside a proxy
        /// instance, on its interior's lines) and keeps the stored proxy return door. Leaving the playfield is one-way.
        /// </summary>
        static bool LineTeleport(Player player, ItemSpell spell)
        {
            if (player.Session == null || player.Playfield == null)
                return false;

            if (!PortalDoorLandingResolver.TryParseLineDestination(spell.Arguments, out PortalDestination destination))
                return false;

            Playfield source = player.Playfield;
            bool samePlayfield = IsCurrentPlayfield(source, destination.PlayfieldId);
            int playfieldId = samePlayfield ? source.ResourceId : destination.PlayfieldId;
            if (playfieldId <= 0)
                return false;

            IGameData gameData = source.GetRequiredService<IGameData>();
            if (!samePlayfield)
            {
                if (!GameDataPaths.PlayfieldExists(gameData.RootPath, playfieldId))
                    return false;
            }

            if (!PortalDoorLandingResolver.TryResolveLineLanding(
                    DestinationsCatalog.Instance,
                    playfieldId,
                    destination.DestinationIndex,
                    out Vector3 landing,
                    out Quaternion heading))
                return false;

            if (!samePlayfield)
                ClearProxyReturn(player);
            // Drops the pad overlap. A lift to another height has the landing's pads working at once; anything else holds
            // triggers off briefly, and afterwards adopts the landing's overlaps, so a return beam beside the landing only
            // fires once walked off.
            PlayfieldWorldSimulation? world = source.GetService<WorldSimulationAccess>()?.Instance;
            if (samePlayfield && player.Motor.HoldsLateMovesFor(landing))
                world?.LandCharacter(player.Identity.Instance, landing);
            else
                world?.ForgetCharacterTriggers(player.Identity.Instance);

            if (destination.PlayfieldId == 0)
            {
                FinishIntrazoneLineTeleport(player, source, landing, destination.DestinationKey);
                return true;
            }

            if (samePlayfield)
            {
                FinishSamePlayfieldMove(player, source, landing, heading, destination.DestinationKey);
                return true;
            }

            player.Rotation = heading;
            return source.GetRequiredService<PlayfieldManager>().WithPlayfield(playfieldId, player, destPlayfield =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session)
                    return;
                session.TransferToPlayfield(destPlayfield, landing, heading);
            }, new ZoneEngine_New.Core.World.RemoteArrival(landing, heading, AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport));
        }

        /// <summary>0, the playfield's own identity, or (in a proxy instance) the interior it copies.</summary>
        static bool IsCurrentPlayfield(Playfield source, int playfieldId)
            => playfieldId == 0 || playfieldId == source.Identity.Instance || playfieldId == source.ResourceId;

        static void ClearProxyReturn(Player player)
        {
            player.Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
            player.Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// A teleport that names the playfield the character is already on. It stays a soft in-place move: the
        /// zone-change N3Teleport (ChangePlayfield set) would make the client unload and reload the zone.
        /// </summary>
        static void FinishSamePlayfieldMove(Player player, Playfield source, Vector3 landing, Quaternion? heading, int destinationKey)
        {
            if (heading != null)
                player.Motor.Warp(landing, heading);
            else
                player.Motor.Warp(landing);

            player.Session!.SendIntrazoneTeleport(landing, player.Rotation, destinationKey);
            AnnounceArrival(player, source, landing);
        }

        /// <summary>
        /// Same-playfield lift (LineTeleport or Teleport with destination playfield 0). The client snaps in place
        /// from a soft N3Teleport and keeps its heading; no zone transfer and no redirect.
        /// </summary>
        static void FinishIntrazoneLineTeleport(Player player, Playfield source, Vector3 landing, int destinationKey)
        {
            player.Motor.Warp(landing);
            player.Session!.SendIntrazoneTeleport(landing, player.Rotation, destinationKey);
            AnnounceArrival(player, source, landing);
        }

        /// <summary>Other clients only see the N3Teleport's effect through a normal move.</summary>
        internal static void AnnounceArrival(Player player, Playfield source, Vector3 landing)
        {
            PlayfieldLocality? locality = source.GetService<PlayfieldLocality>();
            if (locality == null)
                return;

            locality.Announce(
                player,
                new CharDCMoveMessage
                {
                    Identity = player.Identity,
                    Unknown = 0x00,
                    MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)MovementAction.FullStop,
                    Heading = new MsgQuaternion
                    {
                        X = player.Rotation.xf,
                        Y = player.Rotation.yf,
                        Z = player.Rotation.zf,
                        W = player.Rotation.wf
                    },
                    Position = new MsgVector3
                    {
                        X = landing.xf,
                        Y = landing.yf,
                        Z = landing.zf
                    },
                    DeltaTime = 0,
                    Unknown2 = 0,
                    Unknown3 = 0
                },
                includeSelf: false);
        }

        /// <summary>
        /// The placed statel being used (a door, a terminal) carries a TeleportRoutes.json "Disabled" row on the
        /// character's playfield: its teleport functions do nothing.
        /// </summary>
        static bool UsesDisabledStatel(Player player, SpellCriteria? criteria)
            => criteria?.UsedObject is { } used
               && player.Playfield is { } playfield
               && playfield.GetService<IGameData>() is { } gameData
               && gameData.IsTeleportRouteDisabled(playfield.ResourceId, (int)used.Identity.Type,
                   unchecked((uint)used.Identity.Instance));

        /// <summary>
        /// Walk-in proxy. Args are <c>{PlayfieldDoor, destPlayfield, doorIndex, sourceDoor, ...}</c>.
        /// A source door of 0 uses <see cref="SpellCriteria.SourceDoorInstance"/>. The destination
        /// door becomes the way back, unless that door already has its own vicinity teleport.
        /// Jobe Platform's return rings instead name a destination line and land on its midpoint.
        /// </summary>
        static bool TeleportProxy(Player player, ItemSpell spell, SpellCriteria? criteria)
        {
            if (player.Session == null || player.Playfield == null)
                return false;

            if (!PortalDoorLandingResolver.TryParseProxyDestination(
                    spell.Arguments,
                    PortalDoorLandingResolver.ProxyEntryDoorClearance,
                    recordsReturn: true,
                    out PortalDestination destination))
                return false;

            Playfield source = player.Playfield;
            IGameData gameData = source.GetRequiredService<IGameData>();
            int sourceDoor = criteria?.SourceDoorInstance ?? 0;
            if (spell.TryReadInt(3, out int namedDoor) && namedDoor != 0)
                sourceDoor = namedDoor;
            // A door used by hand is its own source door when its arguments name none.
            if (sourceDoor == 0 && criteria?.UsedObject is { } usedDoor && usedDoor.Identity.Type == IdentityType.Door)
                sourceDoor = usedDoor.Identity.Instance;

            // A teleports landing on the source door lands on its coordinates instead (one way, as a routed pad does).
            if (sourceDoor != 0
                && gameData.TryGetTeleportLanding(source.PlaceId, (int)IdentityType.Door, unchecked((uint)sourceDoor),
                    out int landingPlayfield, out Vector3 routedLanding, out bool landingSaves)
                && landingPlayfield > 0
                && landingPlayfield != source.PlaceId)
            {
                if (!TeleportTo(player, landingPlayfield, routedLanding))
                    return false;
                if (landingSaves)
                    player.StoreSavePoint(landingPlayfield, routedLanding);
                return true;
            }

            int destPlayfield = destination.PlayfieldId;
            int destDoor = destination.DoorInstance;
            bool landsOnLine = destination.Kind == PortalLandingKind.DestinationMidpoint;
            if (sourceDoor != 0
                && gameData.TryGetTeleportRoute(
                    source.PlaceId,
                    (int)IdentityType.Door,
                    unchecked((uint)sourceDoor),
                    out int routedPlayfield,
                    out int routedType,
                    out uint routedInstance))
            {
                // A route replaces the raw door. Door 0 on Jobe Platform is a teleporting ring,
                // which is where every unrouted proxy was landing.
                if (routedType != (int)IdentityType.Door
                    || routedPlayfield <= 0
                    || routedPlayfield > 0xFFFF
                    || (routedInstance & 0xFF000000u) != 0xC0000000u
                    || (routedInstance & 0xFFFFu) != (uint)routedPlayfield)
                    return false;

                destPlayfield = routedPlayfield;
                destDoor = unchecked((int)routedInstance);
                landsOnLine = false;
            }

            if (destPlayfield == source.PlaceId)
                return false;

            // A playfield with copies behind the door (PlayfieldRules.json: the Sector 7 ship) opens the team's copy
            // instead of the door's shared instance; refused before the way back is written.
            if (!TryResolveTeamCopy(player, source, destPlayfield, out int teamCopy, out bool toTeamPlayfield)
                || teamCopy == source.PlaceId)
                return false;

            // The player market opens the character's copy of it: their own shop's, else one with a booth to rent.
            int marketCopy = 0;
            ZoneEngine_New.Core.PlayerShops.PlayerShopService? shops = source.GetService<ZoneEngine_New.Core.PlayerShops.PlayerShopService>();
            bool toMarket = !toTeamPlayfield && !landsOnLine && shops != null
                && ZoneEngine_New.Core.PlayerShops.PlayerMarkets.IsMarket(gameData, destPlayfield);
            if (toMarket && (!shops!.TryChooseMarketCopy(player, out marketCopy) || marketCopy == source.PlaceId))
                return false;

            Vector3 landing;
            Quaternion heading;
            if (landsOnLine)
            {
                if (!PortalDoorLandingResolver.TryResolveMidpointLanding(
                        DestinationsCatalog.Instance,
                        destPlayfield,
                        destination.DestinationIndex,
                        out landing,
                        out heading))
                    return false;
                ClearProxyReturn(player);
            }
            else
            {
                if (!PortalDoorLandingResolver.TryResolveDoorLanding(
                        gameData.GetPlayfieldGeometry(destPlayfield),
                        destDoor,
                        destination.DoorClearance,
                        out landing,
                        out heading))
                    return false;
                player.Stats.Set(CharacterStat.ExternalPlayfieldInstance, source.PlaceId, StatDetail.Base, dirty: true);
                player.Stats.Set(CharacterStat.ExternalDoorInstance, sourceDoor, StatDetail.Base, dirty: true);
            }

            player.Rotation = heading;

            // An interior or backyard behind a walk-in door is a per-door instance (live's proxy playfields); the
            // landing above was resolved on the interior's own geometry, which the instance shares.
            int targetPlayfield = toTeamPlayfield
                ? teamCopy
                : toMarket
                    ? marketCopy
                : landsOnLine
                    ? destPlayfield
                    : ProxyPlayfieldIds.ResolveTarget(gameData, source.ResourceId, sourceDoor, destPlayfield);

            source.GetService<WorldSimulationAccess>()?.Instance?.ForgetCharacterTriggers(player.Identity.Instance);
            return source.GetRequiredService<PlayfieldManager>().WithPlayfield(targetPlayfield, player, arrival =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session)
                    return;
                if (!landsOnLine && arrival is ACGPlayfield acg)
                    acg.World?.RegisterExitProxyDoor(destDoor);
                session.TransferToPlayfield(arrival, landing, heading);
            }, new ZoneEngine_New.Core.World.RemoteArrival(landing, heading, AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport, landsOnLine ? 0 : destDoor));
        }

        /// <summary>
        /// One-way proxy teleport used by Grid enter terminals and similar OnUse machines. A full
        /// argument list names a Destinations.dat line and lands on its midpoint; otherwise the
        /// destination is packed as PlayfieldDoor (playfield + door index) and the landing dynel
        /// may be a Door or a Terminal with that packed instance.
        /// </summary>
        static bool TeleportProxy2(Player player, ItemSpell spell)
        {
            if (player.Session == null || player.Playfield == null)
                return false;

            if (!PortalDoorLandingResolver.TryParseProxyDestination(
                    spell.Arguments,
                    PortalDoorLandingResolver.Proxy2EntryDoorClearance,
                    recordsReturn: false,
                    out PortalDestination destination))
                return false;

            Playfield source = player.Playfield;
            if (destination.PlayfieldId == source.PlaceId)
                return false;

            // A playfield with copies (PlayfieldRules.json) takes the team to its own copy and nobody in no team.
            if (!TryResolveTeamCopy(player, source, destination.PlayfieldId, out int targetPlayfield)
                || targetPlayfield == source.PlaceId)
                return false;

            Vector3 landing;
            Quaternion heading;
            if (destination.Kind == PortalLandingKind.DestinationMidpoint)
            {
                if (!PortalDoorLandingResolver.TryResolveMidpointLanding(
                        DestinationsCatalog.Instance,
                        destination.PlayfieldId,
                        destination.DestinationIndex,
                        out landing,
                        out heading))
                    return false;
            }
            else if (!PortalDoorLandingResolver.TryResolveProxyLanding(
                    source.GetRequiredService<IGameData>().GetPlayfieldGeometry(destination.PlayfieldId),
                    destination.DoorInstance,
                    destination.DoorClearance,
                    out landing,
                    out heading))
                return false;

            // TeleportProxy2 is one-way: clear any stale return door so exit proxies cannot pull
            // the character back to an unrelated entry.
            player.Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
            player.Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);
            player.Rotation = heading;

            return source.GetRequiredService<PlayfieldManager>().WithPlayfield(targetPlayfield, player, destPlayfield =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session)
                    return;
                session.TransferToPlayfield(destPlayfield, landing, heading);
            }, new ZoneEngine_New.Core.World.RemoteArrival(landing, heading, AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport));
        }

        /// <summary>
        /// Where a one-way terminal or a door into <paramref name="destinationPlayfield"/> takes <paramref name="player"/>:
        /// the playfield itself (<paramref name="isTeamPlayfield"/> false), or, when PlayfieldRules.json gives it Copies,
        /// the copy of whoever the rule names (<see cref="TeamPlayfieldCopies.HolderFor"/>): the player's team, raid team or
        /// the character, and no one else's. False when the rule asks a team and the player is in none, or every copy it may
        /// have is taken.
        /// </summary>
        internal static bool TryResolveTeamCopy(Player player, Playfield source, int destinationPlayfield, out int target)
            => TryResolveTeamCopy(player, source, destinationPlayfield, out target, out _);

        internal static bool TryResolveTeamCopy(Player player, Playfield source, int destinationPlayfield, out int target,
            out bool isTeamPlayfield)
        {
            target = destinationPlayfield;
            isTeamPlayfield = false;
            if (source.GetService<PlayfieldRuleCatalog>() is not { } rules
                || !rules.TryGet(destinationPlayfield, out PlayfieldRule listed) || listed.Copies is not { } rule)
                return true;

            isTeamPlayfield = true;
            int holder = TeamPlayfieldCopies.HolderFor(player, source.GetService<ZoneEngine_New.Core.Teams.TeamService>(), rule.Per);
            if (holder == 0)
            {
                LogUtil.Debug(DebugInfoDetail.Network, string.Format(CultureInfo.InvariantCulture,
                    "Team playfield {0} refused character={1}: not in a team", destinationPlayfield, player.Identity.Instance));
                return false;
            }

            PlayfieldManager playfields = source.GetRequiredService<PlayfieldManager>();
            if (!RaidLockGuard.MayEnter(player, source, playfields, destinationPlayfield, holder, listed, DateTime.UtcNow, out int raidCopy))
                return false;
            if (raidCopy != 0)
            {
                target = raidCopy;
                return true;
            }

            if (!TeamPlayfieldCopies.TryEnter(holder, destinationPlayfield, rule.Max, id => playfields.TryGet(id, out _),
                    DateTime.UtcNow, out target))
            {
                LogUtil.Debug(DebugInfoDetail.Network, string.Format(CultureInfo.InvariantCulture,
                    "Team playfield {0} refused character={1} holder={2}: all {3} copies are taken", destinationPlayfield,
                    player.Identity.Instance, holder, rule.Max));
                target = destinationPlayfield;
                return false;
            }

            return true;
        }

        /// <summary>
        /// SummonPet (mob hash, level, duration seconds; -1 or 0: until dismissed): the character the function runs
        /// on gets the pet (the summoner: shell items and pet nanos target Self).
        /// </summary>
        static bool SummonPet(Character target, ItemSpell spell, ItemTemplate? sourceTemplate)
        {
            if (target.Playfield == null || target.IsDead)
                return false;
            if (!spell.TryReadString(0, out string hash) || hash.Length == 0)
                return false;
            if (!spell.TryReadInt(1, out int level))
                level = 0;
            if (!spell.TryReadInt(2, out int duration))
                duration = -1;

            // The summoning nano's / item's ToUse rows decide later whether the pet is over-equipped.
            IReadOnlyList<ItemRequirement> summonRequirements =
                sourceTemplate?.Actions.Find(action => action.ActionType == (int)ActionType.ToUse)?.Requirements ?? [];
            return target.Playfield.GetRequiredService<Pets.PetService>()
                .Summon(target, hash, level, duration, summonRequirements, together: SummonedTogether(spell, sourceTemplate)) != null;
        }

        /// <summary>
        /// The pets one cast summons side by side: the SummonPet functions beside <paramref name="spell"/> in its event that
        /// run on every cast (Decision by Committee 258659 has four). Functions with criteria are alternatives (Calling of
        /// Belamorte 125746) and still replace one another.
        /// </summary>
        internal static IReadOnlyCollection<string> SummonedTogether(ItemSpell spell, ItemTemplate? sourceTemplate)
        {
            if (sourceTemplate == null || spell.Requirements.Count > 0)
                return [];
            foreach (List<ItemSpell> spells in sourceTemplate.SpellList.Values)
            {
                if (!spells.Contains(spell))
                    continue;
                var hashes = new List<string>();
                foreach (ItemSpell other in spells)
                {
                    if (other.Is(FunctionType.SummonPet) && other.Requirements.Count == 0
                        && other.TryReadString(0, out string hash) && hash.Length > 0)
                        hashes.Add(hash.Trim());
                }

                return hashes;
            }

            return [];
        }

        /// <summary>
        /// Catalog shape from nano 205606: SpawnMonster2("KHAL", 73, 3600): hash, level, lifetime in seconds. One-shot
        /// spawns do not hash-respawn. Each spawned NPC leaves the world when its lifetime runs out (0 or less: it stays):
        /// Upper Scheol's vicinity trap CLIG spawns Granite Spiders GASD for 600 s and re-arms every 600 s, so spiders
        /// nobody killed piled up at the crack until the lifetime was kept (bug #796). The items.dat form goes on: Flags,
        /// RelX, RelY, RelZ. Flags 1 makes Rel a world position: the Sector 7 Strange Device 287902 spawns its Prison Leet
        /// POLT at (17, 1, 13), the Alien Distress Beacon its four 1KSD at the ship's corners (live capture 2026-12-05,
        /// team request #93). Without it they come at the user, as the spider trap's (Flags 0, Rel 0) do.
        /// <para>
        /// SpawnMonsterRot (53192) carries the same fields, then Unk1-3 and Unk151 (<paramref name="headingArgument"/>): the
        /// spawn's heading in degrees on world axes (0, 90, 180, 270 in stock data). Without it the spawn faces as the user
        /// does.
        /// </para>
        /// </summary>
        internal static bool SpawnMonster2(Character target, ItemSpell spell, int headingArgument = -1)
        {
            Playfield? playfield = target.Playfield;
            if (playfield == null)
                return false;

            if (!spell.TryReadString(0, out string hash) || hash.Length == 0)
                return false;
            if (!spell.TryReadInt(1, out int level) || level <= 0)
                return false;
            if (!spell.TryReadInt(2, out int lifetimeSeconds))
                lifetimeSeconds = 0;

            IGameData gameData = playfield.GetRequiredService<IGameData>();
            if (!gameData.CanResolveMobHash(hash))
                return false;

            Vector3 at = target.Position;
            if (spell.TryReadInt(3, out int flags) && (flags & SpawnMonsterAtWorldPosition) != 0
                && spell.TryReadInt(4, out int relX) && spell.TryReadInt(5, out int relY) && spell.TryReadInt(6, out int relZ))
                at = new Vector3(relX, relY, relZ);

            Quaternion heading = target.Rotation;
            if (headingArgument >= 0 && spell.TryReadInt(headingArgument, out int degrees))
            {
                double half = degrees * Math.PI / 360.0;
                heading = new Quaternion(0, Math.Sin(half), 0, Math.Cos(half));
            }

            try
            {
                IReadOnlyList<NpcCharacter> spawned = playfield.GetRequiredService<SpawnService>().SpawnBranches(
                    hash,
                    at,
                    heading,
                    level,
                    SpawnSource.ItemSpawn);
                for (int i = 0; i < spawned.Count; i++)
                {
                    spawned[i].SpawnedOn = target.Identity;
                    if (target is NpcCharacter { IsDead: true } dead)
                        spawned[i].StandsInFor(dead);
                }

                if (lifetimeSeconds > 0)
                {
                    long despawnAt = Environment.TickCount64 + (lifetimeSeconds * 1000L);
                    for (int i = 0; i < spawned.Count; i++)
                        spawned[i].DespawnAtMs = despawnAt;
                }

                return spawned.Count > 0;
            }
            catch (Exception exception) when (exception is KeyNotFoundException
                or InvalidOperationException
                or ArgumentException)
            {
                LogUtil.Debug(
                    DebugInfoDetail.Engine,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "SpawnMonster2 failed hash={0} level={1} character={2}: {3}",
                        hash,
                        level,
                        target.Identity.Instance,
                        exception.Message));
                return false;
            }
        }

        /// <summary>
        /// Removes the item this event was aimed at: the item used on a target, or the item
        /// whose own OnUse is running. Criteria on the function decide when it fires.
        /// </summary>
        static bool DestroySubject(Character target, SpellCriteria? criteria)
        {
            if (target is not Player player || criteria?.Subject == null)
                return false;

            return criteria.Subject.DestroyOne(player, criteria.SubjectSlot);
        }

        static bool UploadNano(Player player, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;

            // A nano already in the list is not uploaded again, and the crystal is not spent.
            if (!player.TryAddUploadedNano(nanoId))
            {
                AlreadyUploaded(player);
                return false;
            }

            player.MarkUploadedNanoDirty(nanoId);
            player.Playfield?.GetRequiredService<InventoryFlushService>().NotifyDirty(player);

            if (player.Session == null)
                return true;

            player.Session.Send(
                new CharacterActionMessage
                {
                    Identity = player.Identity,
                    Unknown = 0,
                    Action = CharacterActionType.UploadNano,
                    Unknown1 = 0,
                    Target = player.Identity,
                    Parameter1 = (int)IdentityType.NanoProgram,
                    Parameter2 = nanoId,
                    Unknown2 = string.Empty
                });
            return true;
        }

        static void AlreadyUploaded(Player player)
        {
            if (player.Session == null)
                return;

            player.Session.Send(
                new ChatTextMessage
                {
                    Identity = player.Identity,
                    Text = "You already know that nano program.",
                    Unknown1 = 0,
                    Unknown2 = 0
                });
        }

    }
}
