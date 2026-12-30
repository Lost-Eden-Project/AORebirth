namespace ZoneEngine_New.Core.Nanos
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;

    /// <summary>
    /// Instant item/nano functions that land a child nano without touching cast state.
    /// </summary>
    internal static class NanoCastFunctions
    {
        const int MaxDepth = 8;

        static readonly AsyncLocal<int> Depth = new();

        static readonly AsyncLocal<bool> AuraPulse = new();

        /// <summary>
        /// True while an aura (<see cref="IsAura"/>) is landing its child on the characters around its owner, and for every
        /// nano that landing casts in turn.
        /// </summary>
        internal static bool IsAuraPulse => AuraPulse.Value;

        public static bool TryExecute(
            Character target,
            Character? source,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            ItemTemplate? carrier = null)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(spell);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(inventory);

            Character caster = source ?? target;
            DateTime nowUtc = DateTime.UtcNow;
            int depth = Depth.Value;
            if (depth >= MaxDepth)
                return false;

            Depth.Value = depth + 1;
            try
            {
                return ((FunctionType)spell.FunctionType) switch
                {
                    FunctionType.CastNano => CastNano(caster, target, spell, items, inventory, nowUtc),
                    FunctionType.CastNanoIfPossible => CastNanoIfPossible(caster, target, spell, items, inventory, nowUtc),
                    FunctionType.NpcCastNanoIfPossible => CastNanoIfPossible(caster, target, spell, items, inventory, nowUtc),
                    FunctionType.CastNanoIfPossibleOnFightTarget => CastNanoOnFightTarget(caster, spell, items, inventory, nowUtc),
                    FunctionType.NpcCastNanoIfPossibleOnFightTarget => CastNanoOnFightTarget(caster, spell, items, inventory, nowUtc),
                    FunctionType.AreaCastNano => AreaCastNano(caster, target, spell, items, inventory, nowUtc, carrier),
                    FunctionType.TeamCastNano => TeamCastNano(caster, target, spell, items, inventory, nowUtc,
                        reachesPets: carrier == null || !CastsOnPets(carrier)),
                    FunctionType.PlayfieldNano => PlayfieldNano(caster, spell, items, inventory, nowUtc),
                    FunctionType.CastOnPets => CastOnPets(caster, spell, items, inventory, nowUtc),
                    _ => false
                };
            }
            finally
            {
                Depth.Value = depth;
            }
        }

        static bool CastNano(
            Character caster,
            Character target,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;

            return ApplyChild(caster, target, nanoId, items, inventory, nowUtc);
        }

        /// <summary>
        /// Lands a CastNano child. Inside a playfield landing on <paramref name="target"/> the child is part of that
        /// player's own cast (<see cref="NanoRuntime.IsPlayfieldLandingOn"/>) and lands as the playfield child did: as
        /// the source's attack when it is hostile and the source could attack the player, otherwise as a playfield
        /// effect. Notum Disconnect 280468's Corrupted NCU 280469 reaches each unblessed player so (team request #152).
        /// </summary>
        static bool ApplyChild(
            Character caster,
            Character target,
            int nanoId,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (target is not Player player || !NanoRuntime.IsPlayfieldLandingOn(player))
                return NanoRuntime.TryApplyImmediate(caster, target, nanoId, items, inventory, nowUtc);
            if (!TryResolveChild(items, nanoId, out NanoSpell? child) || child == null)
                return false;

            bool attack = child.IsHostile && CombatRules.CanAttack(caster, player);
            return NanoRuntime.TryApplyPlayfieldLanding(caster, player, nanoId, items, inventory, nowUtc, attack);
        }

        /// <summary>
        /// Same nano id as <see cref="FunctionType.CastNano"/>. A child that cannot land
        /// does not fail the parent event.
        /// </summary>
        static bool CastNanoIfPossible(
            Character caster,
            Character target,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;

            ApplyChild(caster, target, nanoId, items, inventory, nowUtc);
            return true;
        }

        /// <summary>
        /// Same nano id as <see cref="FunctionType.CastNano"/>, aimed at the caster's fighting target.
        /// No current target is a successful no-op.
        /// </summary>
        static bool CastNanoOnFightTarget(
            Character caster,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;

            Character? fightTarget = caster.TryResolveFightingTarget();
            if (fightTarget != null)
                NanoRuntime.TryApplyImmediate(caster, fightTarget, nanoId, items, inventory, nowUtc);
            return true;
        }

        /// <summary>
        /// An aura: an area cast around its owner that repeats while its carrier runs. Disruptive Void Projector 154715 and
        /// Null Space Disruptor 154725 carry their child twice, one AreaCastNano for the land (TickCount 1, no interval) and
        /// one repeating (720 ticks of 20 s), so the land's pulse is known by the repeating one beside it. An area cast that
        /// runs once (Active Distributed Entanglement 85222) or is centred on a target is a direct debuff.
        /// </summary>
        static bool IsAura(ItemSpell spell, int childId, ItemTemplate? carrier)
        {
            if (spell.Target == (int)ItemTarget.Target)
                return false;
            if (Repeats(spell))
                return true;
            if (carrier == null || !carrier.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells))
                return false;

            foreach (ItemSpell other in spells)
            {
                if (other.Is(FunctionType.AreaCastNano) && other.Target != (int)ItemTarget.Target && Repeats(other)
                    && other.TryReadInt(0, out int otherChild) && otherChild == childId)
                    return true;
            }

            return false;

            // A negative count repeats for good (a perk's pulse).
            static bool Repeats(ItemSpell candidate)
                => candidate.TickInterval > 0 && candidate.TickCount is (> 1 or < 0);
        }

        static bool AreaCastNano(
            Character caster,
            Character target,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc,
            ItemTemplate? carrier)
        {
            if (!spell.TryReadInt(0, out int childId))
                return false;

            bool outer = AuraPulse.Value;
            AuraPulse.Value = outer || IsAura(spell, childId, carrier);
            try
            {
                return SpreadArea(caster, target, spell, items, inventory, nowUtc);
            }
            finally
            {
                AuraPulse.Value = outer;
            }
        }

        static bool SpreadArea(
            Character caster,
            Character target,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;
            if (!spell.TryReadInt(1, out int radius) || radius < 0)
                return false;
            if (!TryResolveChild(items, nanoId, out NanoSpell? child) || child == null)
                return false;

            // ItemTarget.Target (nukes such as 28638) is centered on the cast recipient.
            // User and Wearer stay centered on the caster.
            Character center = spell.Target == (int)ItemTarget.Target ? target : caster;
            Playfield? playfield = center.Playfield ?? caster.Playfield;
            DynelRegistry? registry = playfield?.GetService<DynelRegistry>();
            if (registry == null)
            {
                if (AcceptsRecipient(caster, center, child, area: true) && MeetsAreaChildRequirements(child, center))
                    NanoRuntime.TryApplyImmediate(caster, center, nanoId, items, inventory, nowUtc, areaSpread: true);
                return true;
            }

            foreach (Dynel dynel in registry.Dynels())
            {
                if (dynel is not Character candidate)
                    continue;
                if (!ReferenceEquals(candidate.Playfield, playfield))
                    continue;
                if (center.Distance3D(candidate) > radius)
                    continue;
                if (!AcceptsRecipient(caster, candidate, child, area: true))
                    continue;
                if (!MeetsAreaChildRequirements(child, candidate))
                    continue;
                // The area spreads from its centre only to what that centre can see: a wall or a closed door between
                // them shelters the candidate (area nukes such as 100198).
                if (!center.HasLineOfSightTo(candidate))
                    continue;
                if (ResistsArea(caster, center, candidate, child))
                    continue;

                NanoRuntime.TryApplyImmediate(caster, candidate, nanoId, items, inventory, nowUtc, areaSpread: true);
            }

            return true;
        }

        /// <summary>
        /// An area child's ToUse criteria are read from the character it would land on, before the landing (a landing
        /// replaces what the criteria looked for), every leaf from that character as a team child's are
        /// (<see cref="MeetsTeamChildRequirements"/>), not caster/target split as a normal cast's. Retail writes them
        /// for the recipient: Execute Debuff Curse 291192 spreads the cursed shapes 291190/291193/291194/291195, each
        /// "HasRunningNano &lt;shape buff&gt; And NpcFamily EqualTo 0", so only players holding that shape are cursed;
        /// Burned From Within 291197 "HasNotRunningNanoLine 963 And NpcFamily EqualTo 0" spares the already cursed. The
        /// "NpcFamily EqualTo 0" (a player) would fail on the NPC caster; none of items.dat's 198 area children with a
        /// ToUse carries a caster leaf (Profession, perks); their selectors are OnSelf, the recipient. Team request 138.
        /// </summary>
        static bool MeetsAreaChildRequirements(NanoSpell child, Character candidate)
            => child.MeetsActionRequirements(stat => candidate.Stats.Get(stat), ActionType.ToUse, candidate.ResolveRequirement);

        /// <summary>
        /// A hostile area child rolls each caught character's own nano defense (Nano Resist + Add All Def.) against the
        /// child's attack skills, as a cast on that character does. The centre of a target-centred area is skipped: it
        /// is the character the parent nano was cast on, which rolled already. A self-centred area (Active Distributed
        /// Entanglement 85222, child 82905) never rolls its caster.
        /// </summary>
        static bool ResistsArea(Character caster, Character center, Character candidate, NanoSpell child)
        {
            if (!child.IsHostile || ReferenceEquals(candidate, caster)
                || (ReferenceEquals(candidate, center) && !ReferenceEquals(center, caster)))
                return false;

            if (DamageCalculator.ResolveNanoLand(caster, candidate, child, out _, out _, out _))
                return false;
            NanoRuntime.NanoMissed(caster, candidate, child, AORebirth.Modules.Events.HealthResult.Resisted);
            return true;
        }

        /// <summary>
        /// Casts the child on the team of the character the function applies to, still from
        /// <paramref name="caster"/>. A self-cast team nano names its caster (User / Wearer); one aimed at a
        /// Target, such as 90449 (child 90445), buffs that target's team. Without a team only that character
        /// gets it. The caster's own pets count as its side of the team: when the caster receives the child, so
        /// do its living pets on its playfield (<see cref="ApplyTeamNano"/>). Each member must meet the child's own
        /// ToUse criteria: Jury-rigged NCU Analyzer 163081's child 163006 needs Level &gt; 49, so a lower-level teammate
        /// is skipped while the rest of the team still gets it.
        /// </summary>
        static bool TeamCastNano(
            Character caster,
            Character recipient,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc,
            bool reachesPets)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;
            if (!TryResolveChild(items, nanoId, out NanoSpell? child) || child == null)
                return false;

            if (recipient is not Player player)
            {
                if (!recipient.IsDead)
                    ApplyTeamNano(caster, recipient, child, items, inventory, nowUtc, reachesPets);
                return true;
            }

            Playfield? playfield = player.Playfield;
            TeamService? teams = playfield?.GetService<TeamService>();
            PlayfieldManager? manager = playfield?.GetService<PlayfieldManager>();
            // A raid group is its own team here: team buffs, heals and aura pulses never cross into other raid groups.
            TeamSnapshot? team = teams?.GetImmediateTeam(player);
            if (team == null || manager == null)
            {
                if (!player.IsDead)
                    ApplyTeamNano(caster, player, child, items, inventory, nowUtc, reachesPets);
                return true;
            }

            // Only teammates the team's centre can see: on its playfield and in its client's cell visibility
            // (PlayfieldLocality). The centre itself always gets it.
            PlayfieldLocality? locality = playfield?.GetService<PlayfieldLocality>();
            for (int i = 0; i < team.MemberIds.Count; i++)
            {
                if (!manager.FindPlayer(team.MemberIds[i], out Player? mate) || mate == null || mate.IsDead)
                    continue;
                if (!ReferenceEquals(mate, player)
                    && (!ReferenceEquals(mate.Playfield, playfield) || locality == null || !locality.IsVisibleTo(mate, player)))
                    continue;

                ApplyTeamNano(caster, mate, child, items, inventory, nowUtc, reachesPets);
            }

            return true;
        }

        /// <summary>
        /// Applies a team nano's child to one team member that meets the child's ToUse criteria. When that member is
        /// the caster, the caster's living pets on its playfield that meet them get it too: a team buff originating
        /// from a pet owner covers its pets, while a teammate's pets stay with their own owner. A caster below the
        /// child's criteria still passes it on to its pets. A member whose own running buff launches the child and
        /// outranks it is skipped without a land or an NCU error: the Umbral Wrangler trader keeps the parent and gives
        /// the +skill wrangle only to the team (bugs #793, #800, #807, #827); its pets still get it. A nano that names what its
        /// caster's pets get itself (<paramref name="reachesPets"/> false, see <see cref="CastsOnPets"/>) sends them no team child.
        /// </summary>
        static void ApplyTeamNano(
            Character caster,
            Character member,
            NanoSpell child,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc,
            bool reachesPets)
        {
            int nanoId = child.Id;
            if (MeetsTeamChildRequirements(child, member) && !BuffApplyRules.IsRefusedByItsLauncher(child, member.Buffs))
                NanoRuntime.TryApplyImmediate(caster, member, nanoId, items, inventory, nowUtc);
            if (!reachesPets || !ReferenceEquals(member, caster) || caster.OwnedPets.Count == 0)
                return;

            // Snapshot: applying the child can rebase a pet, and nothing here may observe a list that changes under it.
            NpcCharacter[] pets = [.. caster.OwnedPets.All];
            foreach (NpcCharacter pet in pets)
            {
                if (pet.IsDead || !ReferenceEquals(pet.Playfield, caster.Playfield))
                    continue;
                if (!MeetsTeamChildRequirements(child, pet))
                    continue;
                NanoRuntime.TryApplyImmediate(caster, pet, nanoId, items, inventory, nowUtc);
            }
        }

        /// <summary>
        /// Whether <paramref name="carrier"/> has a CastOnPets of its own beside its team cast, as the reflect, shield and
        /// speech auras do: that one covers the pets, on its own interval. Empowered Pre-Nullity Cocoon 273341 gives them a
        /// stronger shield (302414) than the team (302379), which they would refuse at every pulse (bug #243).
        /// </summary>
        static bool CastsOnPets(ItemTemplate carrier)
            => carrier.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells)
                && spells.Exists(spell => spell.Is(FunctionType.CastOnPets));

        /// <summary>A team nano's child reads its ToUse criteria from the member it would land on.</summary>
        static bool MeetsTeamChildRequirements(NanoSpell child, Character member)
            => child.MeetsActionRequirements(stat => member.Stats.Get(stat), ActionType.ToUse, member.ResolveRequirement);

        /// <summary>
        /// PlayfieldNano ("CastOnPf") [nano id]: the child lands on every living player on the caster's playfield, the
        /// caster too when it is a player; never on NPCs or pets. Its users are playfield events, whatever the child's
        /// Can flags: Touched by the Ancient 281064 (friendly, Can 0), the Solve Mission Playfield items (hostile
        /// children a player uses on its own mission), the S7 tower's Life Absorber 287858 and Stunned 287855.
        /// A hostile child from a character that could attack that player lands as its attack (evade, strain resist,
        /// aggro); otherwise it lands as a playfield effect, an attack by no one, as a GM-applied nano does. Each player
        /// is shown the landing, and every nano the child's functions land on them, as their own cast, as retail does
        /// (<see cref="NanoRuntime.TryApplyPlayfieldLanding"/>).
        /// </summary>
        static bool PlayfieldNano(
            Character caster,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;
            if (!TryResolveChild(items, nanoId, out NanoSpell? child) || child == null)
                return false;

            Playfield? playfield = caster.Playfield;
            DynelRegistry? registry = playfield?.GetService<DynelRegistry>();
            if (registry == null)
            {
                if (caster is Player alone)
                    LandPlayfieldNano(caster, alone, child, items, inventory, nowUtc);
                return true;
            }

            // A snapshot: a landing can spawn NPCs (Life Absorber's DFLE) or move a player off the playfield.
            foreach (Player player in registry.PlayerEntities())
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, playfield))
                    continue;

                LandPlayfieldNano(caster, player, child, items, inventory, nowUtc);
            }

            return true;
        }

        /// <summary>
        /// Lands the child on one player who meets its ToUse criteria, read from that player before it lands, as an area
        /// or team child's are (<see cref="MeetsTeamChildRequirements"/>). Alien Cocoon 280486's "HasNotRunningNano
        /// 280486 / 257127 / 280487 / 280467" means a cocooned player is not cocooned again by the next Green Spot's copy,
        /// and the Focus of Ire holder never (retail 2026-12-14: one land per player, not one per caster; request #152).
        /// </summary>
        static void LandPlayfieldNano(
            Character caster,
            Player player,
            NanoSpell child,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!MeetsTeamChildRequirements(child, player))
                return;

            bool attack = child.IsHostile && CombatRules.CanAttack(caster, player);
            NanoRuntime.TryApplyPlayfieldLanding(caster, player, child.Id, items, inventory, nowUtc, attack);
        }

        /// <summary>
        /// CastOnPets [nano id]: the child nano lands on each of the caster's living pets whose stats meet the child's
        /// ToUse criteria (Channel Rage 227693's tiers 227683-227692: NPCFamily = 97, the Metaphysicist's demon). With no
        /// such pet it does nothing, successfully.
        /// </summary>
        static bool CastOnPets(
            Character caster,
            ItemSpell spell,
            IItemBuilder items,
            IInventoryRepository inventory,
            DateTime nowUtc)
        {
            if (!spell.TryReadInt(0, out int nanoId) || nanoId <= 0)
                return false;
            if (!TryResolveChild(items, nanoId, out NanoSpell? child) || child == null)
                return false;

            NpcCharacter[] pets = [.. caster.OwnedPets.All];
            foreach (NpcCharacter pet in pets)
            {
                if (pet.IsDead || !ReferenceEquals(pet.Playfield, caster.Playfield))
                    continue;
                if (!child.MeetsActionRequirements(stat => pet.Stats.Get(stat), ActionType.ToUse, pet.ResolveRequirement))
                    continue;

                NanoRuntime.TryApplyImmediate(caster, pet, nanoId, items, inventory, nowUtc);
            }

            return true;
        }

        static bool TryResolveChild(IItemBuilder items, int nanoId, out NanoSpell? spell)
        {
            spell = null;
            ItemTemplate template = items.CreateTemplate(nanoId, nanoId, quality: 1);
            if (template.Id != nanoId)
                return false;

            spell = NanoSpell.From(template);
            return true;
        }

        /// <param name="area">
        /// An AreaCastNano spread: a hostile child catches only what its caster could attack
        /// (<see cref="IsCaughtByHostileArea"/>); a friendly one only the caster's own side
        /// (<see cref="IsCaughtByFriendlyArea"/>).
        /// </param>
        internal static bool AcceptsRecipient(Character source, Character candidate, NanoSpell child, bool area = false)
        {
            if (candidate.IsDead)
                return false;

            CanFlags can = ReadCan(child);
            bool self = ReferenceEquals(source, candidate);
            if (child.IsHostile && !self && IsSparedByNpcArea(source, candidate))
                return false;
            if (area)
                return child.IsHostile ? IsCaughtByHostileArea(source, candidate) : IsCaughtByFriendlyArea(source, candidate);
            if ((can & (CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly | CanFlags.ApplyOnHostile)) == 0)
            {
                // Area nukes such as Volcanic Eruption store Can as 0 and IsHostile on the child.
                if (child.IsHostile)
                    return CombatRules.CanAttack(source, candidate);

                return self;
            }

            bool accepted;
            if (self)
                accepted = (can & CanFlags.ApplyOnSelf) != 0;
            else if (candidate.IsPlayer)
                accepted = (can & CanFlags.ApplyOnFriendly) != 0;
            else
                accepted = candidate is NpcCharacter npc
                    && npc.Attackable
                    && (can & CanFlags.ApplyOnHostile) != 0;

            return !child.IsHostile || (accepted && CombatRules.CanAttack(source, candidate));
        }

        /// <summary>
        /// A hostile area effect catches only what its source could attack (<see cref="CombatRules.CanAttack"/>: never
        /// the source, its team or raid, players it may not fight by PvP flags, gas or level range). Pets owned by the
        /// source or its team/raid, NPCs that cannot be attacked, and the NPCs an NPC source leaves alone
        /// (<see cref="IsSparedByNpcArea"/>) are spared too. Each candidate is judged against the source, not the
        /// area's centre, so a target-centred area never reaches the caster's allies around that target. A player's reaches
        /// only players who could attack them back (<see cref="CombatRules.IsAreaFairGame"/>).
        /// </summary>
        internal static bool IsCaughtByHostileArea(Character source, Character candidate)
            => !ReferenceEquals(source, candidate)
                && candidate is not NpcCharacter { Attackable: false }
                && !IsFriendlyPet(source, candidate)
                && !IsSparedByNpcArea(source, candidate)
                && CombatRules.CanAttack(source, candidate)
                && CombatRules.IsAreaFairGame(source, candidate);

        /// <summary>
        /// A friendly area effect (Bio Rejuvenation 215578's area heals) reaches only the source's side, a pet counting as
        /// its owner: a player's reaches players and their pets it could not attack (never mobs, nor PvP enemies), an
        /// NPC's reaches NPCs and their pets (never players or players' pets).
        /// </summary>
        internal static bool IsCaughtByFriendlyArea(Character source, Character candidate)
        {
            if (ReferenceEquals(source, candidate))
                return true;

            Character sourceSide = source is NpcCharacter { PetOwner: Character sourceOwner } ? sourceOwner : source;
            Character candidateSide = candidate is NpcCharacter { PetOwner: Character candidateOwner } ? candidateOwner : candidate;
            if (sourceSide.IsPlayer != candidateSide.IsPlayer)
                return false;
            if (!sourceSide.IsPlayer || ReferenceEquals(sourceSide, candidateSide))
                return true;

            return !CombatRules.CanAttack(sourceSide, candidateSide);
        }

        /// <summary>Pet affiliation follows its owner; a raid uses the existing team membership rules.</summary>
        internal static bool IsFriendlyPet(Character source, Character candidate)
        {
            if (candidate is not NpcCharacter { PetOwner: Character owner })
                return false;

            Character sourceOwner = source is NpcCharacter { PetOwner: Character casterOwner } ? casterOwner : source;
            if (ReferenceEquals(sourceOwner, owner))
                return true;

            return sourceOwner is Player sourcePlayer && owner is Player ownerPlayer
                && (sourcePlayer.Playfield ?? ownerPlayer.Playfield)?.GetService<TeamService>()
                    ?.AreTeammates(sourcePlayer, ownerPlayer) == true;
        }

        /// <summary>
        /// An NPC's hostile area nano leaves other NPCs alone unless it is fighting that NPC.
        /// Players' pets are fair game: they fight for their master. NPC-owned pets are spared.
        /// </summary>
        static bool IsSparedByNpcArea(Character source, Character candidate)
        {
            if (source.IsPlayer || candidate is not NpcCharacter npc)
                return false;
            if (IsPlayerPet(npc))
                return false;

            return source.FightingTarget != npc.Identity;
        }

        static bool IsPlayerPet(NpcCharacter npc)
        {
            int master = npc.Stats.GetOrZero(CharacterStat.PetMaster);
            if (master == 0)
                return false;

            PlayfieldManager? manager = npc.Playfield?.GetService<PlayfieldManager>();
            return manager != null && manager.FindPlayer(master, out _);
        }

        static CanFlags ReadCan(NanoSpell child)
        {
            if (!child.Stats.TryGetValue(CharacterStat.Can, out int value) || StatCollection.IsUnset(value))
                return 0;

            // Bit 31 (ApplyOnFightingTarget) is negative as a signed int. Keep the flag word.
            return (CanFlags)(uint)value;
        }
    }
}
