namespace ZoneEngine_New.Core.Helpers
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// Bits from <see cref="FunctionType.ChangeActionRestriction"/>.
    /// 214879 sets <see cref="PvPEnabled"/>; 202732 sets <see cref="PvPEnabled_Tower"/>; 242890 Immortal sets
    /// <see cref="CantBeAttacked"/>.
    /// </summary>
    [Flags]
    public enum ActionRestrictionFlags
    {
        None = 0,

        PvPEnabled = 1,

        PvPEnabled_Tower = 67108864,

        /// <summary>
        /// Nobody may attack the holder. 242890 Immortal ("You cannot attack this target."), cast by the "No Attack 10
        /// Minutes" item (242892) the Nascense named mobs wear (Craig-Or, Barad-Or, Sun-Len, Orad-Or). The client refuses
        /// its own attack on such a target with Feedback_CantbeAttacked (Gamecode.dll 0x100699ed, stat 224 bit
        /// 0x20000000); pets, nanos and specials are judged here.
        /// </summary>
        CantBeAttacked = 0x20000000,
    }

    /// <summary>Whether one character may engage another.</summary>
    public static class CombatRules
    {
        const ActionRestrictionFlags PlayerAttackable =
            ActionRestrictionFlags.PvPEnabled | ActionRestrictionFlags.PvPEnabled_Tower;

        public static bool CanAttack(Character attacker, Character target)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);

            // A dying character's own end effects (a self-kill's OnTerminate blast) still attack; nothing else of a dead one does.
            if ((attacker.IsDead && !attacker.RunningDeathEffects) || target.IsDead || ReferenceEquals(attacker, target))
                return false;

            // Mind Control (Warped Mind) turns a player on the one teammate the server picked (MindControlDriver), whatever
            // the team, gas and PvP rules below say, and on nobody else. Its pets follow through their owner. Control
            // landing on a pet itself changes nothing: retail's keeps hitting the monster (capture 2026-12-05).
            if (attacker is Player { IsMindControlled: true } controlled)
                return !controlled.MindControl.OwnOrderRunning
                    && controlled.MindControl.Target.Instance != 0 && controlled.MindControl.Target == target.Identity
                    && !controlled.CombatRestricted
                    && (target.ActionRestrictionFlags & ActionRestrictionFlags.CantBeAttacked) == 0;

            // Notum Wars towers have their own rules: the site's gas, side, organization, level range and defense shield
            // (LandControlService). A tower shoots only those who may attack it, and towers never fight towers.
            if (target is LandControl.TowerNpc tower)
                return attacker is not LandControl.TowerNpc
                    && tower.Service?.CanAttackTower(attacker, tower) == LandControl.TowerAttackRefusal.None;
            if (attacker is LandControl.TowerNpc shooter)
                return shooter.Service?.CanTowerAttack(shooter, target) == true;

            if (IsShieldedByGas(target) || IsInRestrictedGas(attacker))
                return false;

            // An Immortal buff shields its holder from everyone: players, their pets, NPCs.
            if ((target.ActionRestrictionFlags & ActionRestrictionFlags.CantBeAttacked) != 0)
                return false;

            // So does a body the client will not let anyone attack (Alien Napalm): no pet, nano, taunt or special either.
            if (target is NpcCharacter { BodyCantBeAttacked: true })
                return false;

            // A NoCombat NPC does not attack, and neither does anyone whose fighting a buff restricts.
            if (attacker is NpcCharacter { Attackable: false } || attacker.CombatRestricted)
                return false;

            // A pet and its owner (and the owner's other pets) are one side.
            Character attackerSide = attacker is NpcCharacter { PetOwner: Character attackerOwner } ? attackerOwner : attacker;
            Character targetSide = target is NpcCharacter { PetOwner: Character targetOwner } ? targetOwner : target;
            if (ReferenceEquals(attackerSide, targetSide))
                return false;

            // An escort (NpcFeature.NoPlayerCombat) and the players' side leave each other alone; other NPCs fight it.
            if ((targetSide is Player && SparesPlayers(attackerSide)) || (attackerSide is Player && SparesPlayers(targetSide)))
                return false;

            // A player's pet only fights players (or their pets) its owner could fight.
            if (attackerSide is Player && !ReferenceEquals(attackerSide, attacker))
                return CanAttack(attackerSide, targetSide) || (targetSide is not Player && CanAttackNonPlayer(target));

            // A player's pet is attacked under the same rules as its owner (PvP flags for players, mobs always).
            if (targetSide is Player && !ReferenceEquals(targetSide, target))
                return CanAttack(attacker, targetSide);

            if (target is Player player)
            {
                // EXPLOIT guard: for a few seconds after a move to another phase of the playfield neither side of a fight
                // between players may start it: nobody saw the other come.
                if (attacker is Player meeting && (meeting.Phase.IsSettling(DateTime.UtcNow) || player.Phase.IsSettling(DateTime.UtcNow)))
                    return false;

                // A GM hidden with .visibility off is ignored by NPCs.
                if (!attacker.IsPlayer && player.HiddenFromPlayers)
                    return false;

                // Nor do they attack a player still zoning in.
                if (!attacker.IsPlayer && player.InZoneInGrace(DateTime.UtcNow))
                    return false;

                // Mobs can still hit players. Only another player needs the gas or the PvP flags, and the level range.
                if (!attacker.IsPlayer)
                    return true;

                // Team and raid members never hit each other, whatever the gas or PvP flags. A raid is one team; pets
                // reach here through their owners above.
                if (attacker is Player attackingPlayer && AreTeammates(attackingPlayer, player))
                    return false;

                return IsPlayerVulnerable(attacker, player) && PvpLevelRange.Allows(attacker, player);
            }

            return target is not NpcCharacter npc || npc.Attackable;
        }

        /// <summary>
        /// EXPLOIT guard: whether an area effect of <paramref name="source"/>'s, which is aimed at nobody, may reach
        /// <paramref name="candidate"/>. Between players only one who could attack the source back: an area hurt a flagged
        /// player while its caster could not be attacked. Flagging the caster instead would let anyone flagged (or
        /// sneaking) step into an area meant for monsters and make its caster attackable. A pet counts as its owner. Nobody
        /// hidden from the caster either; a sneaking player's pet is not hidden with its owner.
        /// </summary>
        public static bool IsAreaFairGame(Character source, Character candidate)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(candidate);
            Player? caster = source as Player ?? (source as NpcCharacter)?.PetOwner as Player;
            Player? other = candidate as Player ?? (candidate as NpcCharacter)?.PetOwner as Player;
            if (caster == null || other == null || ReferenceEquals(caster, other))
                return true;
            // Under mind control the server picked the target; CanAttack lets it reach nobody else.
            if (caster.IsMindControlled)
                return true;
            // The flag a cast just gave its caster counts at once: the flags above are read from buffs at the end of the tick.
            return (IsPlayerVulnerable(other, caster)
                    || (CollectActionRestrictions(caster.Buffs, caster.Stats) & PlayerAttackable) != 0)
                && !ZoneEngine_New.Core.Playfield.Locality.LocalityVisibility.IsUnknownTo(caster, candidate);
        }

        /// <summary>
        /// The mind-controlled player behind a hit of <paramref name="attacker"/> (itself or its pet's owner) on
        /// <paramref name="target"/>; null for any other hit. Such a hit earns no kill credit, and a death from it is the
        /// controller's kill, never a PvP one.
        /// </summary>
        public static Player? MindControlledStriker(Character attacker, Character target)
        {
            Character side = attacker is NpcCharacter { PetOwner: Player owner } ? owner : attacker;
            return side is Player { IsMindControlled: true } player && !ReferenceEquals(player, target)
                && player.MindControl.Target.Instance != 0 && player.MindControl.Target == target.Identity
                ? player : null;
        }

        /// <summary>
        /// <paramref name="attacker"/> gives back part of a mind-controlled <paramref name="target"/>'s own hit on it (reflect,
        /// damage shield): retail shows it (capture 2026-12-05), though a teammate may not attack them.
        /// </summary>
        public static bool ReturnsMindControlledHit(Character attacker, Character target)
            => !attacker.IsDead && target is Player { IsMindControlled: true } player && player.MindControl.Target.Instance != 0
                && (target.ActionRestrictionFlags & ActionRestrictionFlags.CantBeAttacked) == 0
                && player.MindControl.Target == attacker.Identity;

        /// <summary>An NPC players and their pets never fight, nor it them (<see cref="Mobs.NpcFeature.NoPlayerCombat"/>).</summary>
        static bool SparesPlayers(Character character)
            => character is NpcCharacter npc && npc.HasFeature(Mobs.NpcFeature.NoPlayerCombat);

        static bool CanAttackNonPlayer(Character target) => target is not NpcCharacter npc || npc.Attackable;

        /// <summary>Same team or raid (<see cref="Teams.TeamService.AreTeammates"/>); false off a playfield.</summary>
        static bool AreTeammates(Player first, Player second)
            => (first.Playfield ?? second.Playfield)?.GetService<Teams.TeamService>()?.AreTeammates(first, second) == true;

        /// <summary>A player other players may attack: a running buff sets PvPEnabled or PvPEnabled_Tower.</summary>
        public static bool IsPvpEnabled(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            return (player.ActionRestrictionFlags & PlayerAttackable) != 0;
        }

        /// <summary>
        /// A blue-named NPC (Flags stat bit <see cref="LostEden.Protocol.GameData.CharacterFlags.HasBlueName"/>):
        /// the friendly, non-combat NPCs (receptionists, recruiters, vendors, quest givers). They are not attackable,
        /// unless their hash lists <see cref="Mobs.NpcFeature.Combat"/> (MonsterCombatRules.json).
        /// </summary>
        public static bool IsBlueNameNpc(int flags)
            => !Entities.StatCollection.IsUnset(flags)
               && (flags & (int)LostEden.Protocol.GameData.CharacterFlags.HasBlueName) != 0;

        /// <summary>
        /// True when the only reason <see cref="CanAttack"/> fails is that the target player is not PvP-flagged.
        /// </summary>
        public static bool IsPvpAttackBlocked(Character attacker, Character target)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(target);

            if (!attacker.IsPlayer || attacker.IsDead || target.IsDead || ReferenceEquals(attacker, target))
                return false;
            if (IsShieldedByGas(target) || IsInRestrictedGas(attacker))
                return false;

            // A player's pet is blocked exactly when its owner is.
            if (target is NpcCharacter { PetOwner: Player petOwner })
            {
                if (ReferenceEquals(petOwner, attacker))
                    return false;
                target = petOwner;
            }

            return target is Player player && !IsPlayerVulnerable(attacker, player);
        }

        /// <summary>100% suppression gas (<see cref="FightMode.NoFight"/>) where the character stands: no fighting.</summary>
        public static bool IsInRestrictedGas(Character character)
        {
            ArgumentNullException.ThrowIfNull(character);
            return FightModeOf(character) == FightMode.NoFight;
        }

        /// <summary>
        /// 100% gas protects the target, except a player still in its disgrace: it keeps the PvP gas it left until the
        /// disgrace ends.
        /// </summary>
        static bool IsShieldedByGas(Character target)
            => IsInRestrictedGas(target) && target is not Player { SuppressionGas.InDisgrace: true };

        /// <summary>The suppression gas where <paramref name="character"/> stands; 75% off a playfield.</summary>
        public static FightMode FightModeOf(Character character)
        {
            ArgumentNullException.ThrowIfNull(character);
            return character.Playfield?.FightModeOf(character) ?? FightMode.Normal;
        }

        /// <summary>
        /// Whether a player may attack <paramref name="target"/>, as the client decides it from the target's gas
        /// (Gamecode.dll N3Msg_HasVulnerableFightMode, 0x10017052): 25% another side, 5% anyone outside the target's
        /// organization, 0% anyone. During a grace or disgrace the target is judged by the gas it came from
        /// (<see cref="SuppressionGasPeriod"/>). A PvP-flagged target can be attacked in any gas that allows fighting.
        /// </summary>
        static bool IsPlayerVulnerable(Character attacker, Player target)
        {
            if ((target.ActionRestrictionFlags & PlayerAttackable) != 0)
                return true;

            switch (target.SuppressionGas.Effective(FightModeOf(target)))
            {
                case FightMode.Side:
                    return attacker.Stats.GetOrZero(CharacterStat.Side) != target.Stats.GetOrZero(CharacterStat.Side);
                case FightMode.Organization:
                    int clan = target.Stats.GetOrZero(CharacterStat.Clan);
                    return clan == 0 || attacker.Stats.GetOrZero(CharacterStat.Clan) != clan;
                case FightMode.All:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Flags granted by active buffs. Arg1 of 0 (PvP Enabled 214879) or -1 (the Immortal nanos 242890, 304935: the
        /// client refuses an attack on their holder) means the bits last as long as the buff. A positive arg1 (Portable
        /// Surgery Clinic's 30) is not applied.
        /// </summary>
        public static ActionRestrictionFlags CollectActionRestrictions(IReadOnlyList<Buff> buffs, StatCollection stats)
        {
            ArgumentNullException.ThrowIfNull(buffs);
            ArgumentNullException.ThrowIfNull(stats);

            ActionRestrictionFlags flags = ActionRestrictionFlags.None;
            for (int i = 0; i < buffs.Count; i++)
            {
                IReadOnlyList<ItemSpell> spells = buffs[i].ModifierSpells;
                for (int spellIndex = 0; spellIndex < spells.Count; spellIndex++)
                {
                    ItemSpell spell = spells[spellIndex];
                    if (!spell.Is(FunctionType.ChangeActionRestriction))
                        continue;
                    if (!spell.MeetsRequirements(stats))
                        continue;
                    if (!spell.TryReadInt(0, out int bits))
                        continue;
                    if (spell.TryReadInt(1, out int mode) && mode > 0)
                        continue;

                    flags |= (ActionRestrictionFlags)bits;
                }
            }

            return flags;
        }
    }
}
