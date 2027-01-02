namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using TextureOverride = LostEden.Protocol.GameData.SimpleCharInfo.TextureOverride;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Teams;

    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;

    /// <summary>
    /// Corpse dynel left when a character dies. Holds rolled loot in <see cref="LootableDynel.Loot"/>.
    /// </summary>
    public class Corpse : LootableDynel
    {
        public const int LootCapacity = 20;

        /// <summary>Lifetime in centiseconds (1/100 s). 18000 = 3 minutes.</summary>
        private const int DefaultTimeExist = 18000;

        /// <summary>A <see cref="Mobs.NpcFeature.Boss"/> NPC's corpse lifetime in centiseconds: 30 minutes.</summary>
        private const int BossTimeExist = 180000;
        private const int DefaultDeadTimer = 60;

        /// <summary>Retail corpse Flags on CorpseFullUpdate.</summary>
        private const int DefaultFlags = 1579013;
        public const int LootReserveSeconds = 60;

        // A player's corpse, from live "Remains of Aagent" (female Nanomage, capture 2026-10-07T17:53:00Z, as seen by
        // another player): CanChangeClothes 1, DeadTimer 75, no cash, the body CAT mesh (5941, nanomage_female.cir),
        // and its ItemAnimEffect differs from an NPC's in the spell's second header int, AnimEffect, Sex and Breed.
        private const int PlayerDeadTimer = 75;
        private const int PlayerAnimUnknown1 = 0x3A24246F;
        private const int PlayerAnimEffect = 501;
        private const int PlayerAnimSex = 3;

        private readonly bool _ownerIsPlayer;
        private readonly bool _ownerWoreRobe;

        private readonly IGameData _gameData;
        private readonly double _collisionRadius;
        private bool _cashClaimed;

        public Corpse(Identity identity, Character dead, IGameData gameData)
            : base(identity, IdentityType.Corpse, LootCapacity)
        {
            ArgumentNullException.ThrowIfNull(dead);
            ArgumentNullException.ThrowIfNull(gameData);

            _gameData = gameData;
            _ownerIsPlayer = dead.IsPlayer;
            _ownerWoreRobe = dead.WearsRobeShape;
            _collisionRadius = dead.GetCollisionRadius();
            Owner = dead.Identity;
            Name = string.IsNullOrEmpty(dead.Name)
                ? "Remains"
                : "Remains of " + dead.Name;
            Position = dead.Position;
            Rotation = dead.Rotation;
            Playfield = dead.Playfield;
            LootLevel = dead.Stats.GetOrOne(CharacterStat.Level);
            AuditSource = Modules.ModuleHooks.SourceOf(dead) with { DetailId = identity.Instance };
            if (dead is NpcCharacter npc)
            {
                ItemTable = WithPlayfieldLoot(npc.MobTemplate?.ItemTable, dead.Playfield);
                CarriedItems = npc.IsReturnedObjective ? null : npc.TakeCarriedLoot();
                LootEquipment = new List<Inventory.Item>(npc.Equipment.Content.Values);
                CorpseFullUpdateTemplate = CopyCorpseFullUpdateTemplate(npc.MobTemplate?.CorpseFullUpdateTemplate);
            }

            TimeExist = dead is NpcCharacter { MobTemplate: { } template } && template.Has(Mobs.NpcFeature.Boss)
                ? BossTimeExist
                : DefaultTimeExist;
            ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(TimeExist * 10);
            CopySourceStats(dead);
            OwnerTextures = dead.BuildWireTextures();
            OwnerTextureOverrides = dead.CopyTextureOverrides() ?? [];
        }

        /// <summary>
        /// The body radius of the character that died. The client's use range (Gamecode.dll 0x10059fc7) is 5 m between the
        /// two bounding spheres (center distance minus both radii), and the corpse keeps its body's size. With a radius
        /// of 0 the server measured a corpse farther away than the client did, and closed loot the client could still open.
        /// </summary>
        public override double GetCollisionRadius() => _collisionRadius;

        public Identity LootWinner { get; set; } = Identity.None;

        /// <summary>
        /// The NPC's own table plus the rows its playfield adds to every corpse (a quest dungeon's Dungeon.MobLoot);
        /// the template's list itself when the playfield adds none.
        /// </summary>
        static List<MobItemTableEntry>? WithPlayfieldLoot(List<MobItemTableEntry>? own, ZoneEngine_New.Core.Playfield.Playfield? playfield)
        {
            if (playfield is not ZoneEngine_New.Core.Playfield.AcgDungeonPlayfield { Layout.MobLoot: { Count: > 0 } extra })
                return own;
            var table = own == null ? new List<MobItemTableEntry>(extra.Count) : new List<MobItemTableEntry>(own);
            table.AddRange(extra);
            return table;
        }

        /// <summary>
        /// NPCs did the killing: no item table or equipment roll and no credits. Items the NPC was explicitly given to
        /// carry (SpawnItem) still drop. Call before <see cref="LootableDynel.ResolveLoot"/>.
        /// </summary>
        public void ForfeitSpoils()
        {
            ItemTable = null;
            LootEquipment = null;
            SourceStats[CharacterStat.Cash] = 0;
        }

        public DateTime ReservedUntilUtc { get; set; }

        /// <summary><see cref="NpcCharacter.Kill"/> of whose remains these are. EXPLOIT guard: looting it is as good as killing it.</summary>
        internal (string Point, DateTime DueUtc)? Kill { get; init; }

        /// <summary>
        /// Members who were put on this corpse's Need or Greed rolls (bug 1088). They keep the winner's loot rights while the
        /// corpse is reserved even after leaving the team, so a released roll is still theirs to loot when the team breaks up.
        /// </summary>
        readonly HashSet<int> _rollers = new();

        public void ShareLootRights(IEnumerable<int> characterIds)
        {
            ArgumentNullException.ThrowIfNull(characterIds);
            _rollers.UnionWith(characterIds);
        }

        protected override bool CanOpenLoot(Player player)
        {
            if (LootWinner.Instance == 0 || DateTime.UtcNow >= ReservedUntilUtc)
                return true;

            if (player.Identity.Instance == LootWinner.Instance || _rollers.Contains(player.Identity.Instance))
                return true;

            // The winner's teammates share loot rights.
            TeamSnapshot? team = Playfield?.GetService<TeamService>()?.GetTeam(player);
            return team != null && team.MemberIds.Contains(LootWinner.Instance);
        }

        /// <summary>
        /// <paramref name="player"/> won this corpse's loot, rolled for it or is in the winner's team, whether or not the
        /// corpse is still reserved for them.
        /// </summary>
        internal bool IsClaimedBy(Player player)
        {
            if (LootWinner.Instance == 0)
                return false;
            if (player.Identity.Instance == LootWinner.Instance || _rollers.Contains(player.Identity.Instance))
                return true;
            return Playfield?.GetService<TeamService>()?.GetTeam(player)?.MemberIds.Contains(LootWinner.Instance) == true;
        }

        /// <summary>Reserved for its winner and theirs, and something is left to take.</summary>
        internal bool IsHeldForWinner(DateTime nowUtc)
            => LootWinner.Instance != 0 && nowUtc < ReservedUntilUtc
                && (Loot.Content.Count > 0 || (!_cashClaimed && SourceStats.TryGetValue(CharacterStat.Cash, out int cash) && cash > 0));

        protected override void OnOpenRefusedInUse(Player player)
            => Helpers.ClientFeedback.Send(player, Helpers.ClientFeedback.SomebodyAlreadyLootingRemains);

        protected override void OnOpenRefusedNoRights(Player player)
            => Helpers.ClientFeedback.Send(player, Helpers.ClientFeedback.NotAllowedToLootRemains);

        /// <summary>
        /// First opener receives any cash on the corpse, up to the credit cap (the rest is lost); later openers get none.
        /// </summary>
        protected override void OnOpened(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);

            if (Kill is { } kill && kill.DueUtc > DateTime.UtcNow && Playfield is { } playfield)
                playfield.GetService<Core.Playfield.PlayfieldManager>()?.Phases?.NoteKill(playfield, kill.Point, kill.DueUtc, [player.Identity.Instance]);

            if (_cashClaimed)
                return;

            if (!SourceStats.TryGetValue(CharacterStat.Cash, out int cash) || cash <= 0)
            {
                _cashClaimed = true;
                return;
            }

            // The first opener always takes all of it. Everyone else's client clears the corpse's cash when the opener's
            // Use is announced, so anything left behind would reach a later opener without their client showing it.
            _cashClaimed = true;
            SourceStats[CharacterStat.Cash] = 0;

            using var reason = Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.Loot, AuditSource);
            int current = Math.Max(0, player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base));
            int taken = Math.Min(cash, Characters.CashLimit.Room(current));
            if (taken < cash)
            {
                // At the credit cap: only what fits is kept and the rest is lost. The client adds the whole amount
                // itself, so it is told the real total.
                player.Stats.Set(CharacterStat.Cash, current + taken, StatDetail.Base, dirty: true);
                player.FlushDirtyStats();
                player.Session?.Send(new LostEden.Protocol.Messages.N3Messages.ChatTextMessage
                {
                    Identity = player.Identity,
                    Text = "You cannot carry more than "
                        + Characters.CashLimit.Max.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " credits.",
                    Unknown1 = 0,
                    Unknown2 = 0
                });
                return;
            }

            player.Stats.Set(CharacterStat.Cash, current + cash, StatDetail.Base, dirty: false); // The client adds it itself.
        }

        public Identity Owner { get; }

        /// <summary>
        /// Who died, captured at death for module audit events (module API 1.17): the NPC's or player's identity,
        /// template hash, name and level, with <c>DetailId</c> this corpse's instance. The dead may be gone by the loot.
        /// </summary>
        internal AORebirth.Modules.Events.StatChangeSource AuditSource { get; }

        public string Name { get; }

        /// <summary>Full lifetime at death; units are centiseconds. CFU sends what is left of it.</summary>
        public int TimeExist { get; }

        public DateTime ExpiresAtUtc { get; }

        public bool IsExpired => DateTime.UtcNow >= ExpiresAtUtc;

        /// <summary>
        /// Lifetime left, in centiseconds. A client that loads the corpse after it spawned starts its decay countdown
        /// from the TimeExist it is sent, so it must be told what remains, not the full lifetime.
        /// </summary>
        int RemainingTimeExist()
        {
            double remaining = Math.Ceiling((ExpiresAtUtc - DateTime.UtcNow).TotalMilliseconds / 10.0);
            return (int)Math.Clamp(remaining, 0, TimeExist);
        }

        Dictionary<CharacterStat, int> SourceStats { get; } = new();

        /// <summary>Owner's textures captured at death.</summary>
        Texture[] OwnerTextures { get; }

        /// <summary>Owner's material texture overrides (SCFU extended textures) captured at death.</summary>
        TextureOverride[] OwnerTextureOverrides { get; }

        MobCorpseFullUpdateTemplate? CorpseFullUpdateTemplate { get; }

        public override byte[]? BuildSpawnPacket(Identity receiver)
        {
            if (CorpseFullUpdateTemplate == null || CorpseFullUpdateTemplate.PacketTemplate.Length == 0)
                return null;

            byte[] packet = CopyBytes(CorpseFullUpdateTemplate.PacketTemplate);
            int sender = Playfield?.ClientPlayfieldId ?? 0;
            int playfieldId = Playfield?.ClientPlayfieldId ?? 0;
            SourceStats.TryGetValue(CharacterStat.Cash, out int cash);
            SourceStats.TryGetValue(CharacterStat.MonsterData, out int monsterData);
            TryResolveCatMesh(out int catMesh);

            WriteUInt16(packet, CorpseFullUpdateTemplate.MessageIdOffset, CorpseFullUpdateTemplate.MessageId, nameof(CorpseFullUpdateTemplate.MessageId));
            WriteUInt16(packet, CorpseFullUpdateTemplate.PacketLengthOffset, packet.Length, nameof(CorpseFullUpdateTemplate.PacketLengthOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.SenderInstanceOffset, sender, nameof(CorpseFullUpdateTemplate.SenderInstanceOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.ReceiverInstanceOffset, receiver.Instance, nameof(CorpseFullUpdateTemplate.ReceiverInstanceOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.CorpseInstanceOffset, Identity.Instance, nameof(CorpseFullUpdateTemplate.CorpseInstanceOffset));
            WriteSingle(packet, CorpseFullUpdateTemplate.PositionXOffset, (float)Position.x, nameof(CorpseFullUpdateTemplate.PositionXOffset));
            WriteSingle(packet, CorpseFullUpdateTemplate.PositionYOffset, (float)Position.y, nameof(CorpseFullUpdateTemplate.PositionYOffset));
            WriteSingle(packet, CorpseFullUpdateTemplate.PositionZOffset, (float)Position.z, nameof(CorpseFullUpdateTemplate.PositionZOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.PlayfieldIdOffset, playfieldId, nameof(CorpseFullUpdateTemplate.PlayfieldIdOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.DeadNpcInstanceOffset, Owner.Instance, nameof(CorpseFullUpdateTemplate.DeadNpcInstanceOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.CatMeshOffset, catMesh, nameof(CorpseFullUpdateTemplate.CatMeshOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.CashOffset, Math.Max(0, cash), nameof(CorpseFullUpdateTemplate.CashOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.MonsterDataOffset, monsterData, nameof(CorpseFullUpdateTemplate.MonsterDataOffset));
            WriteInt32(packet, CorpseFullUpdateTemplate.TailDeadNpcInstanceOffset, Owner.Instance, nameof(CorpseFullUpdateTemplate.TailDeadNpcInstanceOffset));
            return packet;
        }

        static byte[] CopyBytes(byte[] source)
        {
            var copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }

        static MobCorpseFullUpdateTemplate? CopyCorpseFullUpdateTemplate(MobCorpseFullUpdateTemplate? source)
        {
            if (source == null || source.PacketTemplate.Length == 0)
                return null;

            return new MobCorpseFullUpdateTemplate
            {
                PacketTemplate = CopyBytes(source.PacketTemplate),
                MessageId = source.MessageId,
                MessageIdOffset = source.MessageIdOffset,
                PacketLengthOffset = source.PacketLengthOffset,
                SenderInstanceOffset = source.SenderInstanceOffset,
                ReceiverInstanceOffset = source.ReceiverInstanceOffset,
                CorpseInstanceOffset = source.CorpseInstanceOffset,
                PositionXOffset = source.PositionXOffset,
                PositionYOffset = source.PositionYOffset,
                PositionZOffset = source.PositionZOffset,
                PlayfieldIdOffset = source.PlayfieldIdOffset,
                DeadNpcInstanceOffset = source.DeadNpcInstanceOffset,
                CatMeshOffset = source.CatMeshOffset,
                CashOffset = source.CashOffset,
                MonsterDataOffset = source.MonsterDataOffset,
                TailDeadNpcInstanceOffset = source.TailDeadNpcInstanceOffset
            };
        }

        static void WriteUInt16(byte[] packet, int offset, int value, string name)
        {
            if (offset < 0)
                return;

            if (value < ushort.MinValue || value > ushort.MaxValue)
                throw new InvalidOperationException($"{name} value {value} is outside UInt16 range.");

            RequireRange(packet, offset, sizeof(ushort), name);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset, sizeof(ushort)), (ushort)value);
        }

        static void WriteInt32(byte[] packet, int offset, int value, string name)
        {
            if (offset < 0)
                return;

            RequireRange(packet, offset, sizeof(int), name);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(offset, sizeof(int)), value);
        }

        static void WriteSingle(byte[] packet, int offset, float value, string name)
        {
            if (offset < 0)
                return;

            RequireRange(packet, offset, sizeof(float), name);
            BinaryPrimitives.WriteSingleBigEndian(packet.AsSpan(offset, sizeof(float)), value);
        }

        static void RequireRange(byte[] packet, int offset, int count, string name)
        {
            if (offset > packet.Length - count)
                throw new InvalidOperationException($"{name} offset {offset} is outside the corpse packet template.");
        }

        public override MessageBody BuildSpawnMessage()
        {
            int playfieldId = Playfield != null ? Playfield.ClientPlayfieldId : 0;
            MsgVector3 position = Position;
            MsgQuaternion heading = Rotation;

            TryResolveCatMesh(out int catMesh);
            SourceStats.TryGetValue(CharacterStat.MonsterData, out int monsterData);

            // Wire constants from live retail CorpseFullUpdate.
            return new CorpseFullUpdateMessage
            {
                Identity = Identity,
                Unknown = 0,
                Version = 8,
                Unknown2 = 0x0B,
                Owner = Identity.None,
                Position = position,
                Heading = heading,
                PlayfieldId = playfieldId,
                StateMachine = Identity.None,
                Unknown3 = 0x6F,
                Stats = BuildStats(catMesh),
                // The name's length prefix counts its terminator; the codec writes the string as given.
                Name = Name + '\0',
                Unknown4 = 0x02,
                Unknown5 = 0x32,
                UnknownArray = [],
                Unknown6 = 0x03,
                Spells = _ownerIsPlayer ? BuildPlayerAnimationEffects() : BuildAnimationEffects(monsterData),
                // The dead character.
                UnknownIdentity = Owner,
                Textures = OwnerTextures.Length > 0 ? OwnerTextures : BuildDefaultTextures(),
                HasTextureOverrides = OwnerTextureOverrides.Length > 0 ? 1 : 0,
                TextureOverrides = OwnerTextureOverrides
            };
        }

        static Texture[] BuildDefaultTextures()
        {
            var textures = new Texture[5];
            for (int i = 0; i < textures.Length; i++)
            {
                textures[i] = new Texture
                {
                    Place = i,
                    Id = 0,
                    Unknown = 0
                };
            }

            return textures;
        }

        GameTuple<Stat, int>[] BuildStats(int catMesh)
        {
            // Live Remains CFU: CATMesh present, MonsterData absent; include zeroed companion stats.
            List<GameTuple<Stat, int>> stats =
            [
                Tuple(CharacterStat.Flags, DefaultFlags),
                Tuple(CharacterStat.StaticInstance, 0),
                Tuple(CharacterStat.ACGItemLevel, 0),
                Tuple(CharacterStat.ACGItemTemplateID, 0),
                Tuple(CharacterStat.ACGItemTemplateID2, 0),
                Tuple(CharacterStat.MultipleCount, 1),
            ];

            AddCopied(stats, CharacterStat.Scale);
            stats.Add(Tuple(CharacterStat.CanChangeClothes, _ownerIsPlayer ? 1 : 0));
            AddCopied(stats, CharacterStat.Sex);
            AddCopied(stats, CharacterStat.Breed);
            AddCopied(stats, CharacterStat.Race);
            stats.Add(Tuple(CharacterStat.CorpseType, (int)Owner.Type));
            stats.Add(Tuple(CharacterStat.CorpseInstance, Owner.Instance));

            if (_ownerIsPlayer)
            {
                // Live order for a player's corpse: CATMesh, Cash 0, TimeExist, DeadTimer, HeadMesh.
                int playerCatMesh = catMesh != 0 ? catMesh : BreedBodyCatMesh();
                if (playerCatMesh != 0)
                    stats.Add(Tuple(CharacterStat.CATMesh, playerCatMesh));
                stats.Add(Tuple(CharacterStat.Cash, 0));
                stats.Add(Tuple(CharacterStat.TimeExist, RemainingTimeExist()));
                stats.Add(Tuple(CharacterStat.DeadTimer, PlayerDeadTimer));
                AddCopied(stats, CharacterStat.HeadMesh);
                return stats.ToArray();
            }

            if (catMesh != 0)
                stats.Add(Tuple(CharacterStat.CATMesh, catMesh));

            AddCopied(stats, CharacterStat.Cash);
            AddCopied(stats, CharacterStat.HeadMesh);
            stats.Add(Tuple(CharacterStat.TimeExist, RemainingTimeExist()));
            stats.Add(Tuple(CharacterStat.DeadTimer, DefaultDeadTimer));

            return stats.ToArray();
        }

        /// <summary>
        /// The corpse's ItemAnimEffect spell, as the client reads a SpellData_t: no criteria, the common Duration 1
        /// (Interval, ApplyOn and TargetList 0), then the function's own TargetType 0, TargetInstance 0, the AnimEffect,
        /// AnimFlag 1, the Sex, the Breed (live's MonsterData field) and Radius 0.
        /// </summary>
        static SpellData ItemAnimEffect(int unknown1, int animEffect, int sex, int breed) => new()
        {
            Function = SpellFunction.ItemAnimEffect,
            Unknown1 = unknown1,
            Version = SpellFormats.Version,
            Criteria = [],
            Properties = new Dictionary<SpellPropertyOperator, int>
            {
                [SpellPropertyOperator.Duration] = 1,
                [SpellPropertyOperator.Interval] = 0,
                [SpellPropertyOperator.ApplyOn] = 0,
                [SpellPropertyOperator.TargetList] = 0,
                [SpellPropertyOperator.TargetType] = 0,
                [SpellPropertyOperator.TargetInstance] = 0,
                [SpellPropertyOperator.AnimEffect] = animEffect,
                [SpellPropertyOperator.AnimFlag] = 1,
                [SpellPropertyOperator.Sex] = sex,
                [SpellPropertyOperator.Breed] = breed,
                [SpellPropertyOperator.Radius] = 0
            }
        };

        internal static SpellData[] BuildAnimationEffects(int monsterData) => [ItemAnimEffect(0, 500, 4, monsterData)];

        /// <summary>
        /// The body CAT mesh of a player without MonsterData. The client picks the base body from Breed and Sex
        /// (Gamecode.dll 0x1005780e); the RDB also carries a fat, thin and robe .cir for each, picked here by Fatness
        /// (0 thin, 1 normal, 2 fat) and the robe shape. Ids are the .cir names' CatMesh ids (RDB InfoObject names).
        /// Live has shown only the normal body (5941, nanomage_female.cir); the variants are being tried. 0 when none.
        /// </summary>
        int BreedBodyCatMesh()
        {
            SourceStats.TryGetValue(CharacterStat.Breed, out int breed);
            SourceStats.TryGetValue(CharacterStat.Sex, out int sex);
            if (!SourceStats.TryGetValue(CharacterStat.Fatness, out int fatness))
                fatness = 1;

            // normal, fat, thin, robe, fat robe, thin robe
            int[]? bodies = (breed, sex) switch
            {
                (1, 2) => [5907, 17532, 17534, 17870, 17867, 17872],   // solitus_male
                (1, 3) => [5927, 17528, 17530, 17919, 17917, 17921],   // solitus_female
                (2, 2) => [5914, 23377, 23378, 17915, 23376, 23379],   // opifex_male
                (2, 3) => [5934, 23373, 23374, 17913, 23372, 23375],   // opifex_female
                (3, 2) => [5921, 17905, 17909, 17903, 17907, 17911],   // nanomage_male
                (3, 3) => [5941, 23368, 23370, 17901, 23369, 23371],   // nanomage_female
                (4, 1) => [5900, 23365, 23366, 17899, 23364, 23367],   // athrox_male
                (5, 1) => [41432, 41432, 41432, 41432, 41432, 41432],  // unfinished-breed
                _ => null
            };
            if (bodies == null)
                return 0;

            int shape = fatness switch { 2 => 1, 0 => 2, _ => 0 };
            return bodies[shape + (_ownerWoreRobe ? 3 : 0)];
        }

        /// <summary>
        /// A player's corpse effect. Live's Breed argument is 3 for a Nanomage whose Breed and Sex are both 3; it is
        /// taken as the Breed until a capture of another breed tells them apart.
        /// </summary>
        SpellData[] BuildPlayerAnimationEffects()
        {
            SourceStats.TryGetValue(CharacterStat.Breed, out int breed);
            return [ItemAnimEffect(PlayerAnimUnknown1, PlayerAnimEffect, PlayerAnimSex, breed)];
        }

        bool TryResolveCatMesh(out int catMesh)
        {
            catMesh = 0;
            if (!SourceStats.TryGetValue(CharacterStat.MonsterData, out int monsterData))
                return false;

            return _gameData.TryGetCatMesh(monsterData, out catMesh) && catMesh != 0;
        }

        void CopySourceStats(Character dead)
        {
            CharacterStat[] copy =
            [
                CharacterStat.Cash,
                CharacterStat.Sex,
                CharacterStat.Breed,
                CharacterStat.Race,
                CharacterStat.Scale,
                CharacterStat.MonsterData,
                CharacterStat.Fatness
            ];

            foreach (CharacterStat stat in copy)
            {
                // A player's corpse is empty: their cash stays with them, so opening it must not hand out a copy.
                if (stat == CharacterStat.Cash && dead.IsPlayer)
                    continue;

                // NPC family 0 (guards and similar) drops no credits.
                if (stat == CharacterStat.Cash && dead.Stats.GetOrZero(CharacterStat.NPCFamily) == 0)
                    continue;

                // Nor does a vendor, whatever family its template carries (Clan merchants 1, Omni 2, the Equipment
                // Vendor 87): its Cash stat is the shop's float, not loot (bug #136).
                if (stat == CharacterStat.Cash && dead is NpcCharacter { Shop: not null })
                    continue;

                int value = dead.Stats.Get(stat);
                if (!StatCollection.IsUnset(value))
                    SourceStats[stat] = value;
            }

            // The corpse carries one head mesh: the one the character showed, helmet or template head included.
            int headMesh = dead.ResolveShownHeadMesh();
            if (headMesh != 0)
                SourceStats[CharacterStat.HeadMesh] = headMesh;
        }

        void AddCopied(List<GameTuple<Stat, int>> stats, CharacterStat stat)
        {
            if (SourceStats.TryGetValue(stat, out int value))
                stats.Add(Tuple(stat, value));
        }

        static GameTuple<Stat, int> Tuple(CharacterStat stat, int value) => new((Stat)stat, value);
    }
}
