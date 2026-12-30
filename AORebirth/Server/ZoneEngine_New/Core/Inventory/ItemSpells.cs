namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;

    public sealed class ItemRequirement
    {
        public int ChildOperator { get; set; }

        public int Operator { get; set; }

        public int StatNumber { get; set; }

        public int Target { get; set; }

        public int Value { get; set; }

        public ItemRequirement Copy()
        {
            return new ItemRequirement
            {
                ChildOperator = ChildOperator,
                Operator = Operator,
                StatNumber = StatNumber,
                Target = Target,
                Value = Value
            };
        }
    }

    public sealed class ItemSpell
    {
        public int FunctionType { get; set; }

        public int Target { get; set; }

        public int TickCount { get; set; }

        public uint TickInterval { get; set; }

        /// <summary>Original common SpellStat35 metadata; its native semantic name remains unverified.</summary>
        public int Metadata35 { get; set; } = -1;

        public List<object> Arguments { get; set; } = new();

        public List<ItemRequirement> Requirements { get; set; } = new();

        public int ArgumentCount => Arguments.Count;

        public bool Is(FunctionType function) => FunctionType == (int)function;

        public bool MeetsRequirements(StatCollection stats)
        {
            ArgumentNullException.ThrowIfNull(stats);

            return MeetsRequirements(stat => stats.Get(stat));
        }

        public bool MeetsRequirements(Func<CharacterStat, int> getStat)
        {
            ArgumentNullException.ThrowIfNull(getStat);

            return ItemTemplate.MeetsRequirements(Requirements, getStat);
        }

        public bool TryReadInt(int index, out int value)
        {
            value = 0;
            if (index < 0 || index >= Arguments.Count)
                return false;

            switch (Arguments[index])
            {
                case int i:
                    value = i;
                    return true;
                case long l when l >= int.MinValue && l <= int.MaxValue:
                    value = (int)l;
                    return true;
                case uint u when u <= int.MaxValue:
                    value = (int)u;
                    return true;
                case short s:
                    value = s;
                    return true;
                case byte b:
                    value = b;
                    return true;
                default:
                    return false;
            }
        }

        public bool TryReadString(int index, out string value)
        {
            value = string.Empty;
            if (index < 0 || index >= Arguments.Count)
                return false;

            if (Arguments[index] is not string text)
                return false;

            value = text;
            return true;
        }

        /// <summary>
        /// Texture spell payload: argument 0 is the texture id, argument 1 the texture place.
        /// </summary>
        public bool TryReadTexture(out int place, out int textureId)
        {
            place = 0;
            return TryReadInt(0, out textureId) && TryReadInt(1, out place);
        }

        /// <summary>
        /// Mesh spell payload. Two or more arguments carry the override texture first and the mesh
        /// id second; a single argument is the mesh id with no override.
        /// </summary>
        public bool TryReadMesh(out int meshId, out int overrideTextureId)
        {
            meshId = 0;
            overrideTextureId = 0;
            if (Arguments.Count >= 2)
                return TryReadInt(0, out overrideTextureId) && TryReadInt(1, out meshId);

            return TryReadInt(0, out meshId);
        }

        public ItemSpell Copy()
        {
            var copy = new ItemSpell
            {
                FunctionType = FunctionType,
                Target = Target,
                TickCount = TickCount,
                TickInterval = TickInterval,
                Metadata35 = Metadata35,
                Arguments = new List<object>(Arguments),
                Requirements = new List<ItemRequirement>(Requirements.Count)
            };

            foreach (ItemRequirement requirement in Requirements)
                copy.Requirements.Add(requirement.Copy());

            return copy;
        }
    }

    /// <summary>
    /// Stats that exist only while one event runs. <see cref="CharacterStat.Rnd"/> rolls 1–100
    /// and that value stays available as <see cref="CharacterStat.LastRnd"/> for later functions
    /// in the same event. <see cref="CharacterStat.SecondaryItemTemplate"/> is the low id of the
    /// item used on the target.
    /// </summary>
    public sealed class SpellCriteria
    {
        /// <summary>Static event owner, source and accepted invocation, kept separate from the character recipient.</summary>
        public WorldSimulation.AreaTriggerContext? TriggerContext { get; init; }

        public const int RollMin = 1;
        public const int RollMaxInclusive = 100;

        public int SecondaryItemTemplate { get; init; }

        /// <summary>
        /// Door the character walked into. Vicinity <see cref="FunctionType.TeleportProxy"/> records
        /// this as the way back when the spell itself does not name a source door.
        /// </summary>
        public int SourceDoorInstance { get; init; }

        /// <summary>Item the event may destroy (the one used on the target, or the item being used).</summary>
        public Item? Subject { get; init; }

        public Identity SubjectSlot { get; init; }

        /// <summary>
        /// The world object (statel, item dynel) the user had selected when using an item. Set, OnTarget and
        /// OnFightingTarget criteria leaves read it (<see cref="UseTargetRules.SelectedDynelStat"/>) instead of the
        /// event target: the Novictalized crystals' "OnTarget, 702 == 227466" tests the selected Incarnator.
        /// </summary>
        public Dynel? SelectedDynel { get; init; }

        /// <summary>
        /// The world object (a placed or spawned item, a statel) whose own OnUse or OnUseItemOn is running. Its User
        /// rows name the object itself, not the player: the Sector 7 Strange Device 287902 ends with GfxEffect 71214 and
        /// Set TimeExist 0 on ApplyOn User, which play at the device and take it out of the world (team request #93).
        /// </summary>
        public StaticDynel? UsedObject { get; init; }

        /// <summary>Set when one of <see cref="UsedObject"/>'s rows ended it (Set TimeExist): the caller removes it.</summary>
        public bool UsedObjectEnds { get; set; }

        /// <summary>
        /// The functions run as a weapon's OnHit proc: a CastChance nano whose every function names the User or Wearer is
        /// the attacker's own (Glory 250469 from the Kyr'Ozch weapons' Fightingtarget CastChance, bug #773), the rule
        /// <see cref="Nanos.ProcRules"/> applies to AddOffProc.
        /// </summary>
        public bool WeaponProc { get; init; }

        /// <summary>
        /// The functions run from a reward item a completed quest uses on the player, paid once per completion: its flat XP
        /// is worth Shadow Knowledge at a shadowlevel (<see cref="Entities.XpSource.QuestItem"/>).
        /// </summary>
        public bool QuestReward { get; init; }

        /// <summary>Test hook. Production rolls <see cref="RollMin"/> through <see cref="RollMaxInclusive"/>.</summary>
        public Func<int>? NextRoll { get; init; }

        int _lastRnd;

        public int Resolve(CharacterStat stat, Func<CharacterStat, int> characterStat)
        {
            ArgumentNullException.ThrowIfNull(characterStat);

            switch (stat)
            {
                case CharacterStat.SecondaryItemTemplate:
                    return SecondaryItemTemplate;
                // Stat 83 names the used item by its template id too: the Sector 7 Empty Power Core Slot 287981 takes the
                // Power Core on "83 == 287978", as do the Mineral Rich Rock 265477 (Rock Sampler 263794), the Corrupted
                // Crystals, the desert orchids and the Tombstone 262314 (team request #93). Each of those that hands out an
                // item or a monster also ends itself on that use (UsedObjectRows), so one use pays once.
                case CharacterStat.SecondaryItemInstance when SecondaryItemTemplate != 0:
                    return SecondaryItemTemplate;
                case CharacterStat.Rnd:
                    _lastRnd = NextRoll != null
                        ? NextRoll()
                        : Random.Shared.Next(RollMin, RollMaxInclusive + 1);
                    return _lastRnd;
                case CharacterStat.LastRnd:
                    return _lastRnd;
                default:
                    return characterStat(stat);
            }
        }
    }

    /// <summary>
    /// One line of a shop item's stock list (items.dat ShopInventory, from the client's RDB record): <see cref="Amount"/>
    /// rolls for each child of item hash <see cref="Hash"/> between <see cref="MinQl"/> and <see cref="MaxQl"/>. Regen,
    /// Interval and Chance are carried as the record has them; neither the shop stock nor its prices use them. Chance is
    /// 100 or 105 on most lines and runs from 1 to 200000: retail stocks an Ofab line of 20 every time, at full price.
    /// </summary>
    public sealed class ShopInventoryEntry
    {
        public string Hash { get; init; } = string.Empty;

        public int MinQl { get; init; }

        public int MaxQl { get; init; }

        public int Amount { get; init; }

        public int Regen { get; init; }

        public int Interval { get; init; }

        public uint Chance { get; init; }
    }

    public sealed class ItemAction
    {
        public int ActionType { get; set; }

        public List<ItemRequirement> Requirements { get; set; } = new();

        public ItemAction Copy()
        {
            var copy = new ItemAction
            {
                ActionType = ActionType,
                Requirements = new List<ItemRequirement>(Requirements.Count)
            };

            foreach (ItemRequirement requirement in Requirements)
                copy.Requirements.Add(requirement.Copy());

            return copy;
        }
    }
}
