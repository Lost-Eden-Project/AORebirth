namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;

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

        /// <summary>
        /// The damage each attacking organization did to this tower since it was last at full health, by organization id.
        /// The tower's playfield tick owns it (damage and death both run there).
        /// </summary>
        readonly Dictionary<int, OrganizationDamage> _organizationDamage = [];

        /// <summary>Adds an organization's damage to this fight's tally; a hit on a tower at full health starts a new fight.</summary>
        internal void RecordOrganizationDamage(int organizationId, string organizationName, int side, int hpRemoved, bool newFight)
        {
            if (newFight)
                _organizationDamage.Clear();
            if (organizationId <= 0 || hpRemoved <= 0)
                return;
            long total = hpRemoved + (_organizationDamage.TryGetValue(organizationId, out OrganizationDamage known) ? known.Damage : 0);
            _organizationDamage[organizationId] = new OrganizationDamage(organizationId, organizationName, side, total);
        }

        /// <summary>The organization that did the most damage this fight, other than <paramref name="ownerOrganizationId"/>; null if none.</summary>
        internal OrganizationDamage? TopOrganization(int ownerOrganizationId)
        {
            OrganizationDamage? top = null;
            foreach (OrganizationDamage share in _organizationDamage.Values)
            {
                if (share.OrganizationId != ownerOrganizationId && (top == null || share.Damage > top.Value.Damage))
                    top = share;
            }

            return top;
        }

        protected override void OnDamaged(Character attacker, int hpRemoved, HitType hitType)
        {
            base.OnDamaged(attacker, hpRemoved, hitType);
            Service?.OnTowerDamaged(this, attacker, hpRemoved);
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

    /// <summary>An organization's damage to a tower in one fight, with its name and side as they were when it attacked.</summary>
    internal readonly record struct OrganizationDamage(int OrganizationId, string Name, int Side, long Damage);
}
