namespace ZoneEngine_New.Core.LandControl
{
    using System;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// A standing land control tower: an NPC built from the tower item it was planted from (its name and QL) and the
    /// NpcTemplates.json template of that item's NPC hash (body, health, weapons, effects). It never moves, leaves no
    /// corpse and gives no XP; whom it fights, its damage and its death go to <see cref="LandControlService"/>.
    /// </summary>
    public sealed class TowerNpc : NpcCharacter
    {
        public TowerNpc(Identity identity, IItemBuilder items)
            : base(identity, items)
        {
        }

        public LandControlService? Service { get; internal set; }

        public int PlayfieldId { get; internal set; }

        public int Site { get; internal set; }

        public long TowerId { get; internal set; }

        public int TowerType { get; internal set; }

        public int Quality { get; internal set; }

        public int ItemLowId { get; internal set; }

        public int ItemHighId { get; internal set; }

        public int PlantedBy { get; internal set; }

        public bool IsController => TowerType == TowerTypes.Controller;

        /// <summary>Until when a client that first sees the tower plays its build effect (SimpleCharFullUpdate's tower byte).</summary>
        internal DateTime BuildEffectUntilUtc { get; set; }

        /// <summary>The lowest health percent already announced to the owners, so each threshold is told once per fight.</summary>
        internal int AnnouncedPercent { get; set; } = 100;

        /// <summary>Its template's maximum health at its QL: a controller's maximum is this raised by the towers on its site.</summary>
        internal int TemplateMaxHealth { get; set; }

        /// <summary>A tower destroyed by the service (its site was lost): it leaves without being announced again.</summary>
        internal bool Retired { get; set; }

        internal override byte TowerBuildEffect => DateTime.UtcNow < BuildEffectUntilUtc ? (byte)1 : (byte)0;

        protected override void OnDamaged(Character attacker, int hpRemoved, HitType hitType)
        {
            base.OnDamaged(attacker, hpRemoved, hitType);
            Service?.OnTowerDamaged(this, attacker);
        }

        public override void OnDeath(Character? killer = null)
        {
            if (IsDead)
                return;
            // A tower's fall is land control's business: no XP, no faction, no PvP title, no loot.
            ClearKillRewards();
            if (!Retired)
                Service?.OnTowerKilled(this, killer);
            base.OnDeath(killer);
        }

        /// <summary>A tower leaves no corpse; its proxy's destroyed mesh is the client's.</summary>
        protected override void SpawnDeathCorpse()
        {
        }

        public override InfoPacketMessage BuildInfoPacket()
            => Service?.BuildInfoPacket(this) ?? base.BuildInfoPacket();

        /// <summary>The NPC info packet the service fills in (the tower shapes of the client's inspect window).</summary>
        internal InfoPacketMessage BuildTowerInfoPacket(Entities.InfoPacketType type)
            => BuildCharacterInfoPacket(1, type, string.Empty, string.Empty);
    }
}
