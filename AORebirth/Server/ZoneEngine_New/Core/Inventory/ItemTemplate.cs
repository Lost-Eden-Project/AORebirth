namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Shared item definition shape (catalog entry or builder-baked effective def).
    /// Derived views (<see cref="Nanos.NanoSpell"/>) reinterpret the same stat map.
    /// </summary>
    public class ItemTemplate
    {
        public ItemTemplate()
        {
        }

        /// <summary>
        /// Reinterpretation copy for derived views. Collections are shared, not cloned:
        /// catalog templates are read-only after load.
        /// </summary>
        protected ItemTemplate(ItemTemplate other)
        {
            ArgumentNullException.ThrowIfNull(other);

            Id = other.Id;
            Name = other.Name;
            Quality = other.Quality;
            Flags = other.Flags;
            ItemType = other.ItemType;
            DynelType = other.DynelType;
            MultipleCount = other.MultipleCount;
            Stats = other.Stats;
            Attack = other.Attack;
            Defend = other.Defend;
            SpellList = other.SpellList;
            Actions = other.Actions;
            Relations = other.Relations;
            ShopInventory = other.ShopInventory;
            CanCancel = other.CanCancel;
        }

        public int Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public int Quality { get; init; }

        public int Flags { get; init; }

        public int ItemType { get; init; }

        public int DynelType { get; init; }

        public int MultipleCount { get; init; }

        public Dictionary<CharacterStat, int> Stats { get; init; } = new();

        public Dictionary<CharacterStat, int> Attack { get; init; } = new();

        public Dictionary<CharacterStat, int> Defend { get; init; } = new();

        public Dictionary<EventType, List<ItemSpell>> SpellList { get; init; } = new();

        public List<ItemAction> Actions { get; init; } = new();

        /// <summary>
        /// A shop's stock list as the client's item record carries it (items.dat ShopInventory): one line per item hash
        /// with its QL band and how many of it the shop stocks. Empty for anything that is not a shop.
        /// </summary>
        public IReadOnlyList<ShopInventoryEntry> ShopInventory { get; init; } = Array.Empty<ShopInventoryEntry>();

        public List<int> Relations { get; init; } = new();

        /// <summary>False when the owner may not dismiss the effect from NCU.</summary>
        public bool CanCancel { get; init; } = true;

        /// <summary>
        /// The count a freshly minted item starts with: MaxEnergy when set, otherwise MultipleCount, otherwise 1.
        /// Only a new mint takes it; a stored item keeps its own (possibly spent) count. A weapon's MaxEnergy is
        /// its clip size, not a count (see <see cref="IsClipWeapon"/>).
        /// </summary>
        public int MintStackCount
            => !IsClipWeapon && Stats.TryGetValue(CharacterStat.MaxEnergy, out int maxEnergy) && maxEnergy > 0 ? maxEnergy
                : Stats.TryGetValue(CharacterStat.MultipleCount, out int multipleCount) && multipleCount > 0 ? multipleCount
                : 1;

        /// <summary>
        /// A non-stackable weapon that fires ammo: its MaxEnergy is the clip size. Given that as its count the
        /// client sees a stack and will neither loot nor equip it. Ammo carries an AmmoType too, but ItemClass 0
        /// (every "Ammo:" box; weapons are 1), and its MaxEnergy is the rounds in the box (50000 in Box of Energy
        /// Weapon Ammo; retail's box read 49650 after a few clips).
        /// </summary>
        public bool IsClipWeapon
            => Stats.TryGetValue(CharacterStat.AmmoType, out int ammoType) && ammoType >= 1
                && Stats.TryGetValue(CharacterStat.ItemClass, out int itemClass) && itemClass > 0
                && !(Stats.TryGetValue(CharacterStat.Can, out int can) && ((CanFlags)(uint)can & CanFlags.Stackable) != 0);

        /// <summary>
        /// The client's weapon type bitmask (Gamecode.dll 0x1009c8e1, weapon object +0x1F0), which feeds the
        /// EquippedWeapons / EquippedRHWeapon criteria stats: 0x02 when the weapon takes no ammo (melee), then one
        /// pair of bits per Attack skill carrying at least half the weight (ranged skills at 50%, melee and gun
        /// skills above 50%), e.g. 2H Blunt 0x102, Pistol 0x404.
        /// </summary>
        public int GetWeaponTypeFlags()
        {
            int flags = Stats.TryGetValue(CharacterStat.AmmoType, out int ammoType) && ammoType >= 1 ? 0 : 0x02;
            foreach ((CharacterStat skill, int percent) in Attack)
            {
                flags |= (int)skill switch
                {
                    111 when percent >= 50 => 0x0C,     // Bow
                    114 when percent >= 50 => 0x14,     // MG / SMG
                    133 when percent >= 50 => 0x4004,
                    134 when percent >= 50 => 0x04,
                    110 when percent >= 50 => 0x10004,  // Heavy weapons
                    109 when percent >= 50 => 0x8004,   // Grenade
                    103 when percent > 50 => 0x22,      // 1H Edged
                    102 when percent > 50 => 0x42,      // 1H Blunt
                    105 when percent > 50 => 0x82,      // 2H Edged
                    107 when percent > 50 => 0x102,     // 2H Blunt
                    104 when percent > 50 => 0x4002,    // Melee energy
                    106 when percent > 50 => 0x202,     // Piercing
                    112 when percent > 50 => 0x404,     // Pistol
                    116 when percent > 50 => 0x804,     // Assault rifle
                    113 when percent > 50 => 0x1004,    // Rifle
                    115 when percent > 50 => 0x2004,    // Shotgun
                    _ => 0
                };
            }

            return flags;
        }

        /// <summary>
        /// Combat style from InitiativeType; handedness from MultiMelee/MultiRanged presence.
        /// </summary>
        public WeaponFlags GetWeaponFlags()
        {
            if (!Stats.TryGetValue(CharacterStat.InitiativeType, out int initiativeType)
                || initiativeType <= 0)
                return WeaponFlags.None;

            WeaponFlags flags;
            if (initiativeType == (int)CharacterStat.MeleeInit)
                flags = WeaponFlags.Melee;
            else if (initiativeType == (int)CharacterStat.RangedInit)
                flags = WeaponFlags.Ranged;
            else if (initiativeType == (int)CharacterStat.PhysicalInit)
                flags = WeaponFlags.Unarmed;
            else
                return WeaponFlags.None;

            if (HasMultiHandStat())
                flags |= WeaponFlags.OneHanded;
            else
                flags |= WeaponFlags.TwoHanded;

            return flags;
        }

        bool HasMultiHandStat()
            => HasPresentStat(CharacterStat.MultiMelee) || HasPresentStat(CharacterStat.MultiRanged);

        bool HasPresentStat(CharacterStat stat)
        {
            if (Attack.TryGetValue(stat, out int attackValue) && attackValue != 0)
                return true;
            return Stats.TryGetValue(stat, out int statValue) && statValue != 0;
        }

        /// <summary>
        /// True when <paramref name="actionType"/> is missing, or the action's requirement
        /// expression passes (legacy Events fold: leaf compares + And/Or/Not links).
        /// </summary>
        /// <param name="resolve">
        /// Optional character context for leaves a stat value cannot answer (HasPerk, IsPerkLocked,
        /// HasNotRunningNano): returns the leaf's result, or null to compare the stat as usual.
        /// </param>
        /// <param name="getTargetStat">
        /// The action's target, for checks an OnTarget marker aims at it (Fists of Stellar Harmony: the target must
        /// also be a Martial Artist). Null reads those checks from <paramref name="getStat"/>.
        /// </param>
        public bool MeetsActionRequirements(Func<CharacterStat, int> getStat, ActionType actionType,
            Func<ItemRequirement, bool?>? resolve = null, Func<CharacterStat, int>? getTargetStat = null,
            Func<ItemRequirement, bool?>? resolveTarget = null)
        {
            ArgumentNullException.ThrowIfNull(getStat);

            ItemAction? action = null;
            foreach (ItemAction candidate in Actions)
            {
                if (candidate.ActionType == (int)actionType)
                {
                    action = candidate;
                    break;
                }
            }

            return action == null || MeetsRequirements(action.Requirements, getStat, resolve, getTargetStat, resolveTarget);
        }

        /// <summary>
        /// Checks of <paramref name="actionType"/> that fail, each with the value it read and whether it read the
        /// target (an OnTarget leaf). Empty when the action passes or is missing; also empty when the expression fails
        /// without any single failing check.
        /// </summary>
        public IReadOnlyList<UnmetRequirement> UnmetActionRequirements(Func<CharacterStat, int> getStat, ActionType actionType,
            Func<ItemRequirement, bool?>? resolve = null, Func<CharacterStat, int>? getTargetStat = null,
            Func<ItemRequirement, bool?>? resolveTarget = null)
        {
            ArgumentNullException.ThrowIfNull(getStat);

            ItemAction? action = Actions.Find(candidate => candidate.ActionType == (int)actionType);
            if (action == null || MeetsRequirements(action.Requirements, getStat, resolve, getTargetStat, resolveTarget))
                return [];

            if (TryUnmetPostfix(action.Requirements, getStat, resolve, getTargetStat, resolveTarget, out List<UnmetRequirement> blamed))
                return blamed;

            var unmet = new List<UnmetRequirement>();
            bool onTarget = false;
            foreach (ItemRequirement requirement in action.Requirements)
            {
                // A selector holds until the next selector (see TryEvaluatePostfix).
                if (IsRequirementLinkOperator(requirement))
                    continue;
                if (IsSubjectSelector(requirement))
                {
                    onTarget = (Operator)requirement.Operator is Operator.OnTarget or Operator.OnFightingTarget
                        && getTargetStat != null;
                    continue;
                }

                bool leafOnTarget = onTarget && !IsEventCriterion(requirement);
                Func<CharacterStat, int> reader = leafOnTarget ? getTargetStat! : getStat;
                if (!EvaluateLeaf(requirement, reader, leafOnTarget ? resolveTarget ?? resolve : resolve))
                {
                    // As EvaluateLeaf reads it: a stat never set is 0, not the Unset sentinel (1234567890).
                    int actual = StatCollection.Normalize(reader((CharacterStat)requirement.StatNumber));
                    unmet.Add(new UnmetRequirement(requirement, actual, leafOnTarget));
                }
                if (requirement.ChildOperator != 0)
                    onTarget = false;
            }

            return unmet;
        }

        /// <summary>
        /// The failing checks of a postfix expression (see <see cref="TryEvaluatePostfix"/>) that are why it fails: a leaf
        /// under an Or that passed is not named. A QL 51 Health and Nano Recharger needs Treatment or First Aid 383; a user
        /// with the Treatment and a standing target was told "Your First Aid is required to be at least 383!" as well as
        /// "Target must be sitting" (bug #1107). A Not that fails names nothing (its subtree passed, no leaf to blame).
        /// False for the older ChildOperator fold or an expression that does not reduce to one value.
        /// </summary>
        static bool TryUnmetPostfix(IReadOnlyList<ItemRequirement> requirements, Func<CharacterStat, int> getStat,
            Func<ItemRequirement, bool?>? resolve, Func<CharacterStat, int>? getTargetStat,
            Func<ItemRequirement, bool?>? resolveTarget, out List<UnmetRequirement> unmet)
        {
            unmet = [];
            bool hasLeaf = false;
            bool hasLink = false;
            foreach (ItemRequirement requirement in requirements)
            {
                if (IsRequirementLinkOperator(requirement))
                    hasLink = true;
                else if (!IsSubjectSelector(requirement))
                {
                    if (requirement.ChildOperator != 0)
                        return false;
                    hasLeaf = true;
                }
            }
            if (!hasLeaf || !hasLink)
                return false;

            var values = new Stack<(bool Pass, List<UnmetRequirement> Blame)>();
            bool onTarget = false;
            foreach (ItemRequirement requirement in requirements)
            {
                // A selector holds until the next selector, as in TryEvaluatePostfix.
                if (IsSubjectSelector(requirement))
                {
                    onTarget = (Operator)requirement.Operator is Operator.OnTarget or Operator.OnFightingTarget
                        && getTargetStat != null;
                    continue;
                }

                if (!IsRequirementLinkOperator(requirement))
                {
                    bool leafOnTarget = onTarget && !IsEventCriterion(requirement);
                    Func<CharacterStat, int> reader = leafOnTarget ? getTargetStat! : getStat;
                    bool pass = EvaluateLeaf(requirement, reader, leafOnTarget ? resolveTarget ?? resolve : resolve);
                    // As EvaluateLeaf reads it: a stat never set is 0, not the Unset sentinel (1234567890).
                    values.Push((pass, pass ? [] :
                        [new UnmetRequirement(requirement, StatCollection.Normalize(reader((CharacterStat)requirement.StatNumber)), leafOnTarget)]));
                    continue;
                }

                if (values.Count == 0)
                    return false;
                (bool Pass, List<UnmetRequirement> Blame) right = values.Pop();
                if ((Operator)requirement.Operator == Operator.Not)
                {
                    values.Push((!right.Pass, []));
                    continue;
                }

                if (values.Count == 0)
                    return false;
                (bool Pass, List<UnmetRequirement> Blame) left = values.Pop();
                bool or = (Operator)requirement.Operator == Operator.Or;
                bool result = or ? left.Pass || right.Pass : left.Pass && right.Pass;
                var blame = new List<UnmetRequirement>();
                if (!result)
                {
                    // A failed Or: both sides failed. A failed And: each side that failed.
                    if (!left.Pass)
                        blame.AddRange(left.Blame);
                    if (!right.Pass)
                        blame.AddRange(right.Blame);
                }
                values.Push((result, blame));
            }

            if (values.Count != 1)
                return false;
            unmet = values.Pop().Blame;
            return true;
        }

        /// <summary>
        /// Legacy requirement expression fold (Events / Criteria):
        /// <list type="bullet">
        /// <item><see cref="IsRequirementLinkOperator"/> rows (And/Or/Not) are structural markers;
        /// <see cref="Operator.Not"/> inverts the accumulated result.</item>
        /// <item>Leaf rows are compared via <see cref="EvaluateRequirement"/> and combined with
        /// <see cref="ItemRequirement.ChildOperator"/> (<see cref="Operator.Or"/> or And).</item>
        /// </list>
        /// </summary>
        public static bool MeetsRequirements(
            IReadOnlyList<ItemRequirement> requirements,
            Func<CharacterStat, int> getStat,
            Func<ItemRequirement, bool?>? resolve = null,
            Func<CharacterStat, int>? getTargetStat = null,
            Func<ItemRequirement, bool?>? resolveTarget = null)
        {
            ArgumentNullException.ThrowIfNull(getStat);

            return MeetsRequirements(
                requirements,
                new RequirementSubject(getStat, resolve),
                user: null,
                target: getTargetStat != null ? new RequirementSubject(getTargetStat, resolveTarget ?? resolve) : null);
        }

        /// <summary>
        /// Same fold with a subject per selector: OnUser / OnCaster read <paramref name="user"/>, OnTarget reads
        /// <paramref name="target"/>, OnSelf and leaves without a selector read <paramref name="self"/>. A missing subject
        /// falls back to <paramref name="self"/>. Each subject brings its own resolver for leaves a stat value cannot
        /// answer (HasRunningNano, HasRunningNanoLine, HasPerk, ...).
        /// </summary>
        public static bool MeetsRequirements(
            IReadOnlyList<ItemRequirement> requirements,
            RequirementSubject self,
            RequirementSubject? user,
            RequirementSubject? target)
        {
            ArgumentNullException.ThrowIfNull(requirements);
            ArgumentNullException.ThrowIfNull(self.GetStat);

            int count = requirements.Count;
            if (count == 0)
                return true;

            if (TryEvaluatePostfix(requirements, self, user, target, out bool expression))
                return expression;

            bool result = true;
            bool hasReal = false;
            RequirementSubject? subject = null;
            for (int i = 0; i < count; i++)
            {
                ItemRequirement requirement = requirements[i];

                if (IsRequirementLinkOperator(requirement))
                {
                    if (hasReal && (Operator)requirement.Operator == Operator.Not)
                        result = !result;
                    continue;
                }

                if (IsSubjectSelector(requirement))
                {
                    subject = SelectSubject(requirement, self, user, target);
                    continue;
                }

                RequirementSubject reader = subject ?? self;
                bool pass = EvaluateLeaf(requirement, reader.GetStat, reader.Resolve);
                subject = null;

                if (!hasReal)
                {
                    result = pass;
                    hasReal = true;
                    continue;
                }

                if ((Operator)requirement.ChildOperator == Operator.Or)
                    result |= pass;
                else
                    result &= pass;
            }

            return !hasReal || result;
        }

        // AODB exports Criteria as postfix leaves and link operators. Older data can instead
        // carry ChildOperator on leaves; retain that representation's existing fold above.
        static bool TryEvaluatePostfix(IReadOnlyList<ItemRequirement> requirements,
            RequirementSubject self, RequirementSubject? user, RequirementSubject? target, out bool result)
        {
            result = false;
            bool hasLeaf = false;
            bool hasLink = false;
            foreach (ItemRequirement requirement in requirements)
            {
                if (IsRequirementLinkOperator(requirement))
                    hasLink = true;
                else if (!IsSubjectSelector(requirement))
                {
                    if (requirement.ChildOperator != 0)
                        return false;
                    hasLeaf = true;
                }
            }
            // A link-only placeholder and the older leaf fold are not postfix expressions.
            if (!hasLeaf || !hasLink)
                return false;

            var values = new Stack<bool>();
            RequirementSubject? subject = null;
            foreach (ItemRequirement requirement in requirements)
            {
                if (IsSubjectSelector(requirement))
                {
                    subject = SelectSubject(requirement, self, user, target);
                    continue;
                }

                if (!IsRequirementLinkOperator(requirement))
                {
                    RequirementSubject reader = IsEventCriterion(requirement) ? self : subject ?? self;
                    values.Push(EvaluateLeaf(requirement, reader.GetStat, reader.Resolve));
                    continue;
                }

                // A selector holds until the next selector; links do not reset it (Gamecode.dll 0x100065d8 case 0x12
                // sets the subject and only another selector changes it). Instill With Malign Intent 116814:
                // [..., OnTarget, Breed = 7, And, NPCFamily = 97, And] reads both from the target.
                if (values.Count == 0)
                    return true;
                bool right = values.Pop();
                if ((Operator)requirement.Operator == Operator.Not)
                    values.Push(!right);
                else
                {
                    if (values.Count == 0)
                        return true;
                    bool left = values.Pop();
                    values.Push((Operator)requirement.Operator == Operator.Or ? left || right : left && right);
                }
            }

            if (values.Count == 1)
                result = values.Pop();
            return true;
        }

        /// <summary>
        /// Event criteria (Rnd, LastRnd, SecondaryItemTemplate, SecondaryItemInstance) come from the event, not a
        /// character, so they always read the default subject even inside a selector's group.
        /// </summary>
        static bool IsEventCriterion(ItemRequirement requirement)
            => IsStatComparison(requirement)
                && (CharacterStat)requirement.StatNumber is CharacterStat.Rnd or CharacterStat.LastRnd
                    or CharacterStat.SecondaryItemTemplate or CharacterStat.SecondaryItemInstance;

        static bool IsStatComparison(ItemRequirement requirement)
            => (Operator)requirement.Operator is Operator.EqualTo or Operator.Unequal or Operator.GreaterThan
                or Operator.LessThan or Operator.BitAnd or Operator.NotBitAnd;

        /// <summary>
        /// OnTarget / OnFightingTarget / OnSelf / OnUser / OnCaster rows select the subject for the following check group;
        /// they are not checks themselves (Fists of Stellar Harmony ToUse: caster skills, caster VisualProfession 2,
        /// OnTarget, VisualProfession 2).
        /// </summary>
        public static bool IsSubjectSelector(ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);

            return (Operator)requirement.Operator is Operator.OnTarget or Operator.OnFightingTarget or Operator.OnSelf
                or Operator.OnUser or Operator.OnCaster;
        }

        // OnFightingTarget reads the target subject: a hostile action's target is the character being fought
        // (Pistol Mastery's follow-up needs "Affected by Quick Shot" 209924 running on it).
        static RequirementSubject SelectSubject(ItemRequirement selector, RequirementSubject self,
            RequirementSubject? user, RequirementSubject? target)
            => (Operator)selector.Operator switch
            {
                Operator.OnTarget or Operator.OnFightingTarget => target ?? self,
                Operator.OnUser or Operator.OnCaster => user ?? self,
                _ => self
            };

        /// <summary>
        /// And/Or/Not rows are expression-tree link operators, not stat checks.
        /// Authored criteria sometimes leave a compared stat on the link (item 222955's
        /// OnUseItemOn Or nodes carry stat 273); the operator is what makes it a link.
        /// </summary>
        public static bool IsRequirementLinkOperator(ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);

            return (Operator)requirement.Operator is Operator.And or Operator.Or or Operator.Not;
        }

        /// <summary>
        /// Runs every <see cref="EventType.OnUse"/> function on this template.
        /// An empty OnUse list is a successful no-op; only present but unhandled functions fail.
        /// </summary>
        /// <param name="skipPassiveModifiers">
        /// When true, Modify, ScalingModify, MonsterShape, SetFlag and HeadMesh are skipped because
        /// rebase already supplies the stats and appearance from active buffs.
        /// </param>
        /// <param name="source">
        /// Optional source for damage attribution (nano caster). Defaults to <paramref name="target"/>.
        /// </param>
        public bool ExecuteOnUseSpells(
            Character target,
            IInventoryRepository inventoryRepository,
            IItemBuilder items,
            bool skipPassiveModifiers = false,
            Character? source = null,
            SpellCriteria? criteria = null)
            => ExecuteSpells(
                EventType.OnUse,
                target,
                inventoryRepository,
                items,
                criteria,
                skipPassiveModifiers,
                source);

        /// <summary>
        /// Runs every function on <paramref name="eventType"/>. An empty OnUse list is a successful
        /// no-op; any other empty list does nothing. Criteria see <paramref name="criteria"/>
        /// (random roll, item used on the target) and otherwise the character's stats.
        /// </summary>
        public bool ExecuteSpells(
            EventType eventType,
            Character target,
            IInventoryRepository inventoryRepository,
            IItemBuilder items,
            SpellCriteria? criteria = null,
            bool skipPassiveModifiers = false,
            Character? source = null,
            bool userIsRecipient = false)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            ArgumentNullException.ThrowIfNull(items);

            if (!SpellList.TryGetValue(eventType, out List<ItemSpell>? spells) || spells.Count == 0)
                return eventType == EventType.OnUse;

            if (eventType is EventType.OnUse or EventType.OnUseItemOn
                && TryFindActiveSkillLock(eventType, target, source, DateTime.UtcNow, out int lockedStat, out TimeSpan remaining))
            {
                (source ?? target).SendSkillLocked(lockedStat, remaining);
                return false;
            }

            criteria ??= new SpellCriteria();
            bool executed = false;
            // A worn item is never destroyed where it is (Item.DestroyOne refuses wear pages): a use that would use it up
            // does nothing, or it would pay out and leave the item worn. Newcomer armor used where it was worn (SpawnItem
            // QL+1, DestroyItem, Hit Cash -50) handed out an upgraded copy, kept the worn piece and took the credits
            // (bug #927). One that keeps it (a garden key worn in a HUD slot on its statue: teleport, no DestroyItem for
            // the key) runs.
            if (eventType is EventType.OnUse or EventType.OnUseItemOn && WouldDestroyWornSubject(target, source, criteria, spells))
                return false;

            // An item used on a target is used up before anything it pays out: a reward or teleport that ran first could
            // otherwise land while the DestroyItem after it found the item gone or moved, keeping both. The caller has
            // checked the item is still in its slot and unlocked, so a DestroyItem that runs first only fails on its criteria.
            bool consumeFirst = eventType == EventType.OnUseItemOn && criteria.Subject != null;
            if (consumeFirst)
            {
                foreach (ItemSpell spell in spells)
                {
                    if (spell.Is(FunctionType.DestroyItem))
                        executed |= ExecuteSpell(target, source, spell, inventoryRepository, items, skipPassiveModifiers, criteria,
                            userIsRecipient: userIsRecipient);
                }
            }

            foreach (ItemSpell spell in spells)
            {
                if (consumeFirst && spell.Is(FunctionType.DestroyItem))
                    continue;
                bool ran = ExecuteSpell(target, source, spell, inventoryRepository, items, skipPassiveModifiers, criteria,
                    userIsRecipient: userIsRecipient);
                executed |= ran;
                // The Emergency Defense Shield Neutralizer 204180 lists DisableDefenseShield first and then what reports
                // the disable: its GfxEffect, the Field Quantum Physics LockSkill and SystemText "You disable the defense
                // shield." A refused disable (the item's QL under the controller's, the user out of the controller's level
                // range) has told the user why; the rest of the use does not run, or the user is locked and told of a
                // disable that never happened.
                if (!ran && spell.Is(FunctionType.DisableDefenseShield))
                    return false;
            }

            return executed;
        }

        /// <summary>True for the wear pages: weapons, armor, implants and the social tab.</summary>
        internal static bool IsWearSlot(Identity slot)
            => slot.Type is IdentityType.WeaponPage or IdentityType.ArmorPage or IdentityType.ImplantPage or IdentityType.SocialPage;

        /// <summary>
        /// True when <paramref name="eventType"/> would destroy the item it is used from while that item is worn: a
        /// DestroyItem whose criteria pass, on a subject in a wear slot. Such a use is refused, since the worn item stays.
        /// </summary>
        public bool WouldDestroyWornSubject(EventType eventType, Character target, Character? source, SpellCriteria criteria)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(criteria);
            return SpellList.TryGetValue(eventType, out List<ItemSpell>? spells)
                && WouldDestroyWornSubject(target, source, criteria, spells);
        }

        bool WouldDestroyWornSubject(Character target, Character? source, SpellCriteria criteria, List<ItemSpell> spells)
            => criteria.Subject != null
                && IsWearSlot(criteria.SubjectSlot)
                && spells.Exists(spell => spell.Is(FunctionType.DestroyItem) && SpellRequirementsMet(target, source, spell, criteria));

        /// <summary>
        /// A LockSkill in <paramref name="eventType"/> whose stat is still locked on the character it
        /// would lock. Such a use is refused outright: none of its functions run.
        /// </summary>
        public bool TryFindActiveSkillLock(
            EventType eventType,
            Character target,
            Character? source,
            DateTime nowUtc,
            out int statId,
            out TimeSpan remaining)
        {
            ArgumentNullException.ThrowIfNull(target);

            statId = 0;
            remaining = TimeSpan.Zero;
            if (!SpellList.TryGetValue(eventType, out List<ItemSpell>? spells))
                return false;

            foreach (ItemSpell spell in spells)
            {
                if (!spell.Is(FunctionType.LockSkill) || !ItemUseFunctions.TryReadSkillLock(spell, out int stat, out _))
                    continue;

                TimeSpan left = ResolveApplyOn(target, source, spell).SkillLocks.Remaining(stat, nowUtc);
                if (left <= TimeSpan.Zero)
                    continue;

                statId = stat;
                remaining = left;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Runs OnTerminate functions when a timed nano leaves NCU. <paramref name="source"/> is its caster while it is
        /// still there: as on landing and on each tick, User functions act on the caster and a Hit is the caster's.
        /// </summary>
        public bool ExecuteTerminateSpells(
            Character target,
            IInventoryRepository inventoryRepository,
            IItemBuilder items,
            Character? source = null)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(inventoryRepository);
            ArgumentNullException.ThrowIfNull(items);

            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Tick(this, casterPresent: source != null);
            return ExecuteSpells(
                EventType.OnTerminate,
                target,
                inventoryRepository,
                items,
                source: source,
                userIsRecipient: TerminateUserIsRecipient);
        }

        /// <summary>True when User / Wearer / Self functions act on the character running this template, not its source.</summary>
        protected virtual bool UserIsRecipient => false;

        /// <summary>
        /// True when OnTerminate User / Wearer / Self functions act on the character the template leaves, not its source:
        /// a hostile nano's end belongs to the NCU it ran in (Rik-Rak's 5 s Paralysis Field casts the 5 min field on
        /// "Self" when it ends: the player it held, not the boss; bug #308).
        /// </summary>
        protected virtual bool TerminateUserIsRecipient => false;

        Character ResolveApplyOn(Character target, Character? source, ItemSpell spell, bool userIsRecipient = false)
            => (UserIsRecipient || userIsRecipient)
                && spell.Target is (int)ItemTarget.User or (int)ItemTarget.Wearer or (int)ItemTarget.Self
                ? target
                : ItemUseFunctions.ResolveApplyOn(target, source, spell);

        /// <summary>
        /// The character <paramref name="spell"/> would act on if this template ran on <paramref name="target"/> from
        /// <paramref name="source"/> now, or null when its requirements would stop it. A random roll reads as 0.
        /// </summary>
        internal Character? RecipientOf(ItemSpell spell, Character target, Character source)
            => SpellRequirementsMet(target, source, spell, new SpellCriteria { NextRoll = static () => 0 })
                ? ResolveApplyOn(target, source, spell)
                : null;

        /// <summary>Executes one retained static action after its owner-specific scheduling and requirement gate.</summary>
        internal bool ExecuteStaticSpell(ItemSpell row, Character character, SpellCriteria criteria,
            bool requirementsAlreadyChecked = false)
            => ExecuteSpell(criteria.TriggerContext?.ExecutionTarget as Character ?? character,
                criteria.TriggerContext?.Source as Character ?? character, row,
                character.Playfield!.GetRequiredService<IInventoryRepository>(),
                character.Playfield.GetRequiredService<IItemBuilder>(), false, criteria,
                skipRequirements: requirementsAlreadyChecked);

        /// <summary>
        /// Whether <paramref name="spell"/>'s requirements pass: unselected leaves against the character it applies to
        /// (with <paramref name="criteria"/>'s overrides, e.g. the used item's id in stat 273), OnUser / OnCaster leaves
        /// against the user, OnTarget leaves against the selected world object or else the event target.
        /// </summary>
        bool SpellRequirementsMet(Character eventTarget, Character? source, ItemSpell spell, SpellCriteria criteria,
            bool userIsRecipient = false)
        {
            Character user = ItemUseFunctions.ResolveUser(eventTarget, source);
            Character applyOn = ResolveApplyOn(eventTarget, source, spell, userIsRecipient);
            Identity usedFrom = criteria.SubjectSlot;
            // An item used with a world object selected tests that object with its OnTarget leaves (Incarnator crystals).
            Dynel? selected = criteria.SelectedDynel;
            return ItemTemplate.MeetsRequirements(
                spell.Requirements,
                new RequirementSubject(stat => criteria.Resolve(stat, id => applyOn.Stats.Get(id)),
                    WithUseLocation(applyOn.ResolveRequirement, usedFrom)),
                new RequirementSubject(stat => user.Stats.Get(stat), WithUseLocation(user.ResolveRequirement, usedFrom)),
                selected != null
                    ? new RequirementSubject(stat => UseTargetRules.SelectedDynelStat(selected, stat),
                        WithUseLocation(null, usedFrom))
                    : new RequirementSubject(stat => eventTarget.Stats.Get(stat),
                        WithUseLocation(eventTarget.ResolveRequirement, usedFrom)));
        }

        /// <summary>
        /// Why no <see cref="EventType.OnUseItemOn"/> function took the item <paramref name="criteria"/> names, when the
        /// functions written for it (a SecondaryItemTemplate EqualTo check on its low id) all fail: their failing checks,
        /// each read as the function reads it. A Shining Ancient Statue 229067 teleports for the Enel key 226987 only
        /// with [GOS GreaterThan 0]. Null when no function is written for the item or one of them passes; empty when
        /// they fail but no single check can be named (an Or, a Not or a subject selector in the expression).
        /// </summary>
        public IReadOnlyList<UnmetRequirement>? UnmetUseItemOnCriteria(Character eventTarget, Character? source,
            SpellCriteria criteria)
        {
            ArgumentNullException.ThrowIfNull(eventTarget);
            ArgumentNullException.ThrowIfNull(criteria);

            if (!SpellList.TryGetValue(EventType.OnUseItemOn, out List<ItemSpell>? spells))
                return null;

            List<UnmetRequirement>? unmet = null;
            foreach (ItemSpell spell in spells)
            {
                if (!spell.Requirements.Exists(requirement => IsEventCriterion(requirement)
                        && (CharacterStat)requirement.StatNumber == CharacterStat.SecondaryItemTemplate
                        && (Operator)requirement.Operator == Operator.EqualTo
                        && requirement.Value == criteria.SecondaryItemTemplate))
                    continue;
                if (SpellRequirementsMet(eventTarget, source, spell, criteria))
                    return null;

                unmet ??= [];
                // Only a plain And chain fails on each of its failing checks.
                if (spell.Requirements.Exists(requirement => IsSubjectSelector(requirement)
                        || (Operator)requirement.Operator is Operator.Or or Operator.Not
                        || (Operator)requirement.ChildOperator == Operator.Or))
                    continue;

                Character applyOn = ResolveApplyOn(eventTarget, source, spell);
                Func<CharacterStat, int> read = stat => criteria.Resolve(stat, id => applyOn.Stats.Get(id));
                Func<ItemRequirement, bool?> resolve = WithUseLocation(applyOn.ResolveRequirement, criteria.SubjectSlot);
                foreach (ItemRequirement requirement in spell.Requirements)
                {
                    if (IsRequirementLinkOperator(requirement) || IsEventCriterion(requirement)
                        || EvaluateLeaf(requirement, read, resolve))
                        continue;
                    unmet.Add(new UnmetRequirement(requirement,
                        StatCollection.Normalize(read((CharacterStat)requirement.StatNumber)), OnTarget: false));
                }
            }

            return unmet;
        }

        bool ExecuteSpell(
            Character target,
            Character? source,
            ItemSpell spell,
            IInventoryRepository inventoryRepository,
            IItemBuilder items,
            bool skipPassiveModifiers,
            SpellCriteria criteria,
            bool isTick = false,
            bool skipRequirements = false,
            bool userIsRecipient = false)
        {
            // Each function names who it applies to (User / Wearer / Self: whoever used the item or cast the
            // nano; Target: the event target). A nano cast on someone else can still act on its caster, e.g. a
            // pet summon. Unselected requirement leaves are checked against that same character; OnUser / OnCaster
            // leaves read the user and OnTarget leaves the event target, so staged functions (Ritual of Devotion
            // 225317: stage 1 while no line-495 nano runs on the user, each later stage while the previous one runs)
            // pick exactly one branch.
            Character applyOn = ResolveApplyOn(target, source, spell, userIsRecipient);
            if (!skipRequirements && !SpellRequirementsMet(target, source, spell, criteria, userIsRecipient))
                return false;
            // A world object's own use: its User rows (GfxEffect, Set TimeExist 0) are the object's, not the player's.
            if (UsedObjectRows.TryRun(spell, criteria))
                return true;
            target = applyOn;

            if (spell.Is(FunctionType.Modify) || spell.Is(FunctionType.ScalingModify) || spell.Is(FunctionType.Skill)
                || spell.Is(FunctionType.ModifyPercentage) || spell.Is(FunctionType.MonsterShape)
                || spell.Is(FunctionType.CanFly))
            {
                if (skipPassiveModifiers)
                    return true;

                StatModifierSpells.Apply([spell], target.Stats);
                return true;
            }

            // A SetFlag on a mission bit is written to the character as the buff lands and stays when the buff goes; any
            // other SetFlag is held while the buff runs.
            if ((spell.Is(FunctionType.SetFlag) || spell.Is(FunctionType.ChangeActionRestriction)
                    || spell.Is(FunctionType.ChangeVariable) || spell.Is(FunctionType.HeadMesh))
                && skipPassiveModifiers && !SetsMissionBit(spell))
                return true;

            // A buff landing (skipPassiveModifiers) leaves a delayed single tick to its NCU entry, which runs it one
            // interval later: Soothing Herbs 263341 recasts itself at 45 s, not on the land.
            if (skipPassiveModifiers && Nanos.Buff.IsDelayedOnce(spell))
                return true;

            return ItemUseFunctions.TryExecute(Id, target, source, spell, inventoryRepository, items, criteria,
                isTick: isTick,
                templateDamageType: Stats.TryGetValue(CharacterStat.DamageType, out int damageType) ? damageType : 0,
                sourceTemplate: this);
        }

        static bool SetsMissionBit(ItemSpell spell)
            => spell.Is(FunctionType.SetFlag) && spell.TryReadInt(0, out int stat) && Quests.MissionBits.IsMissionBitStat(stat);

        internal bool ExecutePeriodicSpell(Character target, Character? source, ItemSpell spell,
            IInventoryRepository inventoryRepository, IItemBuilder items)
        {
            using Modules.HitOrigin.Scope origin = Modules.HitOrigin.Tick(this, casterPresent: source != null);
            return ExecuteSpell(target, source, spell, inventoryRepository, items,
                skipPassiveModifiers: false, new SpellCriteria(), isTick: true);
        }

        /// <summary>
        /// One requirement leaf against the character. A VisualProfession requirement also passes on the
        /// real Profession, so a disguise (False Profession) never locks a character out of its own nanos. Not a range
        /// check: those split everyone into groups of professions (Ground Chief Mikkelsen's debuffs 269660, 269663 to
        /// 269665), and a disguised agent in two or three groups at once took every group's effect (bug #1208).
        /// </summary>
        public static bool EvaluateLeaf(ItemRequirement requirement, Func<CharacterStat, int> getStat,
            Func<ItemRequirement, bool?>? resolve = null)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            ArgumentNullException.ThrowIfNull(getStat);

            if (resolve?.Invoke(requirement) is bool resolved)
                return resolved;

            // A stat the character does not hold reads as 0 (the Unset sentinel would fail "MonsterData EqualTo 0",
            // the not-morphed check on Holiday Hologram Blast, and pass any GreaterThan).
            var stat = (CharacterStat)requirement.StatNumber;
            if (EvaluateRequirement(StatCollection.Normalize(getStat(stat)), requirement))
                return true;

            return stat == CharacterStat.VisualProfession
                && (Operator)requirement.Operator is not (Operator.GreaterThan or Operator.LessThan)
                && EvaluateRequirement(StatCollection.Normalize(getStat(CharacterStat.Profession)), requirement);
        }

        /// <summary>
        /// Adds the action's target to <paramref name="resolve"/> for leaves that compare the user with it:
        /// <list type="bullet">
        /// <item>IsSameAs: <paramref name="user"/> is <paramref name="target"/>. Every IsSameAs in items.dat is a ToUse
        /// <c>IsSameAs, Not</c> pair ("not on yourself": Deprive Skills, Red Tape). No target is never the user.</item>
        /// <item>MustBeCastersPet: <paramref name="target"/> is a pet the user owns (Health and Nano Recharger 291082's
        /// alternative to a sitting non-NPC target; pet Trimmers).</item>
        /// <item>IsNpc with Value 3 (<see cref="ItemTarget.Target"/>): the value names whose kind is read (Gamecode.dll
        /// 100065d8 case 0x2c -> 10001fba: 3 is a player's selected target). The Jamming Device 281354, the Spirit Energy
        /// Bottle 281352 and the Energy Focus Disruptor 282147 are used only on an NPC; read on the user, no use ever
        /// passed. Any other value keeps <paramref name="resolve"/>.</item>
        /// </list>
        /// </summary>
        public static Func<ItemRequirement, bool?> WithActionTarget(Func<ItemRequirement, bool?>? resolve, object user,
            object? target)
        {
            ArgumentNullException.ThrowIfNull(user);
            return requirement => (Operator)requirement.Operator switch
            {
                Operator.IsSameAs => ReferenceEquals(user, target),
                Operator.MustBeCastersPet => target is NpcCharacter { Pet: { } pet } && ReferenceEquals(pet.Owner, user),
                Operator.IsNpc when requirement.Value == (int)ItemTarget.Target => target is NpcCharacter,
                _ => resolve?.Invoke(requirement)
            };
        }

        /// <summary>
        /// Adds <see cref="Operator.UseLocation"/> to <paramref name="resolve"/>: the leaf's value is a bit set tested
        /// against the place the used item was used from (<paramref name="usedFrom"/>, the event's
        /// <see cref="SpellCriteria.SubjectSlot"/>). The leaf's stat is not read. See <see cref="IsUsedFrom"/>.
        /// </summary>
        public static Func<ItemRequirement, bool?> WithUseLocation(Func<ItemRequirement, bool?>? resolve, Identity usedFrom)
            => requirement => (Operator)requirement.Operator == Operator.UseLocation
                ? IsUsedFrom(usedFrom, requirement.Value)
                : resolve?.Invoke(requirement);

        /// <summary>
        /// Stock UseLocation (Gamecode.dll 10047d30), on the identity type of the place the item is used from:
        /// bit 1 = a weapon, armor or implant page (not social); bit 2 = the main inventory; bit 4 = a type above
        /// 0xfa, which on stock is a bag (Container 0xC749). Here a bag slot is a packed Backpack identity, so it
        /// counts as the bag. No used item (type 0, stock's initial value) fails every bit. Only the Solar-Powered
        /// pistols (164489-164513) use it, with 2: they upgrade only when right-clicked from the main inventory.
        /// </summary>
        public static bool IsUsedFrom(Identity usedFrom, int bits)
        {
            int placeType = usedFrom.Type == IdentityType.Backpack ? (int)IdentityType.Container : (int)usedFrom.Type;
            return ((bits & 1) != 0 && usedFrom.Type is IdentityType.WeaponPage or IdentityType.ArmorPage or IdentityType.ImplantPage)
                || ((bits & 2) != 0 && usedFrom.Type == IdentityType.Inventory)
                || ((bits & 4) != 0 && placeType > 0xfa);
        }

        public static bool EvaluateRequirement(int statValue, ItemRequirement requirement)
        {
            ArgumentNullException.ThrowIfNull(requirement);

            int required = requirement.Value;
            return (Operator)requirement.Operator switch
            {
                Operator.EqualTo => statValue == required,
                Operator.GreaterThan => statValue > required,
                Operator.LessThan => statValue < required,
                Operator.BitAnd => (statValue & required) != 0,
                Operator.NotBitAnd => (statValue & required) == 0,
                Operator.Unequal => statValue != required,
                Operator.TestNumPets => Pets.PetTypes.TestNumPets(statValue, required),
                Operator.True => true,
                Operator.False => false,
                // Fail closed: a check nothing implements (not a comparison here, not answered by the character's
                // ResolveRequirement) must not pass. Links and subject selectors never reach this.
                _ => RejectUnimplemented(requirement)
            };
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> ReportedUnimplemented = new();

        static bool RejectUnimplemented(ItemRequirement requirement)
        {
            if (ReportedUnimplemented.TryAdd(requirement.Operator, 0))
                Utility.LogUtil.Debug(Utility.DebugInfoDetail.Engine,
                    "Requirement operator " + (Operator)requirement.Operator + " (" + requirement.Operator
                    + ") is not implemented; checks using it fail (stat " + requirement.StatNumber + ", value "
                    + requirement.Value + ").");
            return false;
        }
    }

    /// <summary>Whose stats and character state a requirement leaf reads (see <see cref="ItemTemplate.MeetsRequirements(IReadOnlyList{ItemRequirement}, RequirementSubject, RequirementSubject?, RequirementSubject?)"/>).</summary>
    /// <summary>A failing requirement leaf, the value it read and whether it read the target.</summary>
    public readonly record struct UnmetRequirement(ItemRequirement Requirement, int Have, bool OnTarget);

    public readonly record struct RequirementSubject(Func<CharacterStat, int> GetStat, Func<ItemRequirement, bool?>? Resolve = null);
}
