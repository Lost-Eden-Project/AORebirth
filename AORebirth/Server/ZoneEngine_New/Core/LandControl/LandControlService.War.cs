namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    /// <summary>Why a tower may not be attacked; each is the client's own refusal (CharacterAction 118 codes).</summary>
    public enum TowerAttackRefusal
    {
        None = 0,
        /// <summary>Code 1: CombatIsNotPossibleInThisDistrict (no planted site, not a player).</summary>
        NotPossible = 1,
        /// <summary>Code 2: the tower belongs to the attacker's side (25% gas) or organization.</summary>
        SameSide = 2,
        /// <summary>Code 10: the defense shield is up and the attacker's organization holds no site.</summary>
        DefenseShield = 10,
        /// <summary>Code 11: the controller's QL is outside the attacker's PvP range.</summary>
        LevelRange = 11,
        /// <summary>Code 13: the site's gas is 75%.</summary>
        Gas75 = 13,
    }

    public sealed partial class LandControlService
    {
        /// <summary>"Tower PvP" (ChangeActionRestriction PvPEnabled_Tower): a tower's attacker without an organization is open to everyone.</summary>
        const int TowerPvpNano = 202732;

        /// <summary>The Emergency Defense Shield Neutralizer's skill lock: Field Quantum Physics (RDB 204180 OnUse LockSkill 157).</summary>
        static readonly TimeSpan AttackRecordInterval = TimeSpan.FromMinutes(1);

        readonly ConcurrentDictionary<int, DateTime> _attackRecorded = new();
        readonly ConcurrentDictionary<(int Attacker, int PlayfieldId, int Site), DateTime> _attackAnnounced = new();

        // ------------------------------------------------------------------------------------------------ attack rules

        /// <summary>
        /// Whether <paramref name="attacker"/> may attack <paramref name="tower"/>: a player (or their pet) outside the
        /// owning organization, of another side at 25% gas or anyone at 5%, within the controller's PvP level range, and
        /// past the defense shield unless their organization holds a site of its own.
        /// </summary>
        public TowerAttackRefusal CanAttackTower(Character attacker, TowerNpc tower)
        {
            ArgumentNullException.ThrowIfNull(attacker);
            ArgumentNullException.ThrowIfNull(tower);
            Player? player = attacker as Player ?? (attacker is NpcCharacter { PetOwner: Player owner } ? owner : null);
            if (player == null || tower.IsDead || !_catalog.TryGetSite(tower.PlayfieldId, tower.Site, out LandControlSite site))
                return TowerAttackRefusal.NotPossible;
            LandControlSiteState state = SiteState(tower.PlayfieldId, tower.Site);
            if (!state.IsPlanted)
                return TowerAttackRefusal.NotPossible;
            int organizationId = player.Organization?.Id ?? 0;
            if (organizationId > 0 && organizationId == state.OrganizationId)
                return TowerAttackRefusal.SameSide;
            DateTime now = DateTime.UtcNow;
            switch (state.GasAt(now, site.Timing, Rules))
            {
                case FightMode.Normal:
                case FightMode.NoFight:
                    return TowerAttackRefusal.Gas75;
                case FightMode.Side:
                    if (player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base) == state.Side)
                        return TowerAttackRefusal.SameSide;
                    break;
            }

            int level = player.Stats.GetOrOne(CharacterStat.Level);
            int controllerLevel = Math.Min(state.ControllerQuality, PvpLevelRange.LevelCap);
            // The tower bots read a PvP range topping out at 220 as reaching every QL above it.
            int max = PvpLevelRange.Max(level);
            if (controllerLevel < PvpLevelRange.Min(level) || (max < PvpLevelRange.LevelCap && controllerLevel > max))
                return TowerAttackRefusal.LevelRange;
            if (!state.IsShieldDisabled(now, site.Timing, Rules) && (organizationId <= 0 || SitesOf(organizationId).Count == 0))
                return TowerAttackRefusal.DefenseShield;
            return TowerAttackRefusal.None;
        }

        /// <summary>Whether a tower may shoot <paramref name="target"/>: anyone who may attack it.</summary>
        public bool CanTowerAttack(TowerNpc tower, Character target)
            => target is Player or NpcCharacter { PetOwner: Player } && CanAttackTower(target, tower) == TowerAttackRefusal.None;

        /// <summary>The attacker's refusal line, when an attack on a tower was refused (AttackMessageHandler).</summary>
        public void SendAttackRefusal(Player player, TowerNpc tower)
        {
            switch (CanAttackTower(player, tower))
            {
                case TowerAttackRefusal.Gas75: ClientFeedback.Send(player, ClientFeedback.TowersOnlyBelow75Gas); break;
                case TowerAttackRefusal.DefenseShield: ClientFeedback.Send(player, ClientFeedback.TowerDefenseShieldEnabled); break;
                case TowerAttackRefusal.LevelRange: ClientFeedback.Send(player, ClientFeedback.TowerTooFarInLevel); break;
                case TowerAttackRefusal.SameSide: ClientFeedback.Send(player, ClientFeedback.AttackSameSide); break;
                default: ClientFeedback.Send(player, "Feedback_CombatIsNotPossibleInThisDistrict"); break;
            }
        }

        // ------------------------------------------------------------------------------------------------ damage

        /// <summary>
        /// A tower took damage (on the tick): the attack is recorded (the attacker's organization's penalty, the war
        /// announcement, the tower PvP flag of an attacker without one) and the owners hear of 75, 50 and 25% health.
        /// </summary>
        internal void OnTowerDamaged(TowerNpc tower, Character attacker, int hpRemoved)
        {
            Player? player = attacker as Player ?? (attacker is NpcCharacter { PetOwner: Player owner } ? owner : null);
            // The organization that did the most damage takes the site, not the last hit (retail).
            int maxHealth = tower.Stats.GetOrZero(CharacterStat.MaxHealth);
            bool newFight = maxHealth > 0 && tower.Stats.GetOrZero(CharacterStat.Health) + hpRemoved >= maxHealth;
            tower.RecordOrganizationDamage(player?.Organization?.Id ?? 0, player?.Organization?.Name ?? string.Empty,
                player?.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base) ?? 0, hpRemoved, newFight);
            if (player == null || !_catalog.TryGetSite(tower.PlayfieldId, tower.Site, out LandControlSite site))
                return;
            LandControlSiteState state = SiteState(tower.PlayfieldId, tower.Site);
            int attackerOrg = player.Organization?.Id ?? 0;
            DateTime now = DateTime.UtcNow;

            if (attackerOrg <= 0)
                FlagTowerAttacker(player);
            else if (!_attackRecorded.TryGetValue(attackerOrg, out DateTime recorded) || recorded + AttackRecordInterval <= now)
            {
                _attackRecorded[attackerOrg] = now;
                Queue(site.Key, () =>
                {
                    foreach ((int playfieldId, int number) in _store.RecordAttack(attackerOrg))
                        Refresh(playfieldId, number);
                });
            }

            AnnounceAttack(player, tower, site, state, now);

            int max = tower.Stats.GetOrZero(CharacterStat.MaxHealth);
            if (max <= 0)
                return;
            int percent = (int)Math.Clamp(tower.Stats.GetOrZero(CharacterStat.Health) * 100L / max, 0, 100);
            int threshold = Rules.HealthAnnouncePercents.Where(p => percent <= p && p < tower.AnnouncedPercent).DefaultIfEmpty(0).Min();
            if (threshold <= 0 || percent <= 0)
                return;
            tower.AnnouncedPercent = threshold;
            string where = site.Name;
            string text = player.Organization is { } organization
                ? string.Format(CultureInfo.InvariantCulture, "The tower {0} in {1} was just reduced to {2} % health by {3} from the {4} organization!",
                    tower.Name, where, threshold, player.Name, organization.Name)
                : string.Format(CultureInfo.InvariantCulture, "The tower {0} in {1} was just reduced to {2} % health by {3}!",
                    tower.Name, where, threshold, player.Name);
            TellOrganization(state.OrganizationId ?? 0, text);
        }

        /// <summary>
        /// The war announcement on the All Towers channel (text 506/12753364): once per attacker and site until the attacker
        /// has gone <see cref="LandControlRules.AttackAnnounceQuietMinutes"/> without attacking it. The owners' organization
        /// also hears its districts are open to attack (506/118352306).
        /// </summary>
        void AnnounceAttack(Player player, TowerNpc tower, LandControlSite site, LandControlSiteState state, DateTime now)
        {
            var key = (player.Identity.Instance, site.PlayfieldId, site.Site);
            bool quiet = !_attackAnnounced.TryGetValue(key, out DateTime last) || last + Rules.AttackAnnounceQuiet <= now;
            _attackAnnounced[key] = now;
            if (!quiet)
                return;
            int x = (int)tower.Position.x, z = (int)tower.Position.z;
            string playfieldName = PlayfieldName(site.PlayfieldId);
            string defender = SideName(state.Side);
            string text = player.Organization is { } organization
                ? string.Format(CultureInfo.InvariantCulture,
                    "The {0} organization {1} just entered a state of war! {2} attacked the {3} organization {4}'s tower in {5} at location ({6},{7}).",
                    SideName(player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base)), organization.Name, player.Name, defender,
                    state.OrganizationName, playfieldName, x, z)
                : string.Format(CultureInfo.InvariantCulture, "{0} just attacked the {1} organization {2}'s tower in {3} at location ({4}, {5}).",
                    player.Name, defender, state.OrganizationName, playfieldName, x, z);
            AnnounceToAll(text);
            if (player.Organization is { } attackers)
                TellOrganization(attackers.Id, string.Format(CultureInfo.InvariantCulture,
                    "{0} just initiated an attack in {1} at location ({2},{3}). That area is controlled by {4}. All districts controlled by "
                    + "your organization are open to attack! You are in a state of war.", player.Name, playfieldName, x, z, state.OrganizationName));
        }

        /// <summary>An attacker without an organization is open to everyone for a while (retail: the Land Control Tower flag).</summary>
        static void FlagTowerAttacker(Player player)
        {
            if (player.IsDead || player.TryGetBuff(TowerPvpNano, out _) || player.Playfield is not PlayfieldInstance playfield)
                return;
            NanoRuntime.TryApplyImmediate(player, player, TowerPvpNano, playfield.GetRequiredService<IItemBuilder>(),
                playfield.GetRequiredService<IInventoryRepository>(), DateTime.UtcNow, gmApply: true);
        }

        /// <summary>
        /// A tower fell (on the tick). Its row goes in the site's queue; the controller takes the whole site, and the site's
        /// loss is announced to everyone. The winners are the organization that did the most damage to the tower this
        /// fight, whoever (or whatever) dealt the last hit.
        /// </summary>
        internal void OnTowerKilled(TowerNpc tower, Character? killer)
        {
            if (!_catalog.TryGetSite(tower.PlayfieldId, tower.Site, out LandControlSite site))
                return;
            Player? player = killer as Player ?? (killer is NpcCharacter { PetOwner: Player owner } ? owner : null);
            string killerName = player?.Name ?? killer?.Name ?? string.Empty;
            string? killerOrg = player?.Organization?.Name;
            OrganizationDamage? winners = tower.TopOrganization(SiteState(site.PlayfieldId, site.Site).OrganizationId ?? 0);
            string towerName = tower.Name ?? "tower";
            int x = (int)tower.Position.x, z = (int)tower.Position.z;
            long towerId = tower.TowerId;
            Queue(site.Key, () =>
            {
                LandControlSiteState before = SiteState(site.PlayfieldId, site.Site);
                TowerDestroyResult result = _store.DestroyTower(site.PlayfieldId, site.Site, towerId);
                Publish(result.State);
                if (!result.Destroyed)
                    return;
                string playfieldName = PlayfieldName(site.PlayfieldId);
                int ownerOrg = before.OrganizationId ?? 0;
                TellOrganization(ownerOrg, killerOrg != null
                    ? string.Format(CultureInfo.InvariantCulture, "Your tower {0} at X:{1} and Z:{2} in {3} was just destroyed by {4} from the {5} organization!",
                        towerName, x, z, playfieldName, killerName, killerOrg)
                    : killerName.Length > 0
                        ? string.Format(CultureInfo.InvariantCulture, "Your tower {0} at X:{1} and Z:{2} in {3} was just destroyed by {4}!",
                            towerName, x, z, playfieldName, killerName)
                        : string.Format(CultureInfo.InvariantCulture, "Your tower {0} at X:{1} and Z:{2} in {3} was just destroyed!",
                            towerName, x, z, playfieldName));
                if (!result.SiteLost)
                    return;
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Land control site lost site={0} org={1} killer={2}",
                    site, ownerOrg, killerName));
                AnnounceOutcome(winners is { } won
                    ? string.Format(CultureInfo.InvariantCulture, "The {0} organization {1} attacked the {2} {3} at their base in {4}. The attackers won!!",
                        SideName(won.Side), won.Name, SideName(before.Side), before.OrganizationName, playfieldName)
                    : string.Format(CultureInfo.InvariantCulture, "Notum Wars Update: The {0} organization {1} lost their base in {2}.",
                        SideName(before.Side), before.OrganizationName, playfieldName));
            });
        }

        // ------------------------------------------------------------------------------------------------ shield

        /// <summary>
        /// Requirement operator CanDisableDefenseShield (83): the user stands in a planted site of another organization whose
        /// gas is below 75%.
        /// </summary>
        public bool CanDisableDefenseShield(Player player)
        {
            if (!Enabled || player.Playfield is not PlayfieldInstance playfield || !TrySiteAt(playfield, player, out LandControlSite site))
                return false;
            LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
            return state.IsPlanted && state.OrganizationId != (player.Organization?.Id ?? 0)
                && state.GasAt(DateTime.UtcNow, site.Timing, Rules) != FightMode.Normal;
        }

        /// <summary>
        /// OnUse DisableDefenseShield (53178) of an Emergency Defense Shield Neutralizer: the site's shield goes down until its
        /// gas is back at 75%; its owners plant nothing meanwhile. On the tick. True when the shield is taken down.
        /// </summary>
        public bool DisableShield(Player player, Item item)
        {
            if (!Enabled || player.Session == null || player.Playfield is not PlayfieldInstance playfield)
                return false;
            if (!TrySiteAt(playfield, player, out LandControlSite site))
            {
                SendBuild(player, BuildText.NeedsOtherController);
                return false;
            }

            LandControlSiteState state = SiteState(site.PlayfieldId, site.Site);
            DateTime now = DateTime.UtcNow;
            if (!state.IsPlanted || state.OrganizationId == (player.Organization?.Id ?? 0))
            {
                SendBuild(player, BuildText.NeedsOtherController);
                return false;
            }

            if (state.GasAt(now, site.Timing, Rules) == FightMode.Normal)
            {
                SendBuild(player, BuildText.Not75Gas);
                return false;
            }

            if (state.IsShieldDisabled(now, site.Timing, Rules))
            {
                SendBuild(player, BuildText.ShieldNotEnabled);
                return false;
            }

            if (item.Quality < state.ControllerQuality)
            {
                SendBuild(player, BuildText.DisablerQuality);
                return false;
            }

            int level = player.Stats.GetOrOne(CharacterStat.Level);
            int controllerLevel = Math.Min(state.ControllerQuality, PvpLevelRange.LevelCap);
            if (controllerLevel < PvpLevelRange.Min(level))
            {
                SendBuild(player, BuildText.TooHighLevel);
                return false;
            }

            int characterId = player.Identity.Instance;
            string name = player.Name ?? string.Empty;
            string? organizationName = player.Organization?.Name;
            if (player.Organization == null)
                FlagTowerAttacker(player);
            Queue(site.Key, () =>
            {
                LandControlSiteState? disabled = _store.DisableShield(site.PlayfieldId, site.Site, characterId);
                if (disabled == null)
                {
                    Refresh(site.PlayfieldId, site.Site);
                    return;
                }

                Publish(disabled);
                string owners = string.Format(CultureInfo.InvariantCulture, "Your controller tower in {0} in {1} has had its defense shield disabled by {2} ({3}).",
                    site.Name, PlayfieldName(site.PlayfieldId), name, organizationName != null
                        ? "a member of the organization " + organizationName
                        : "not a member of an organization");
                TellOrganization(disabled.OrganizationId ?? 0, owners);
                Dispatch(player, () => SendText(player, "The defense shield is disabled.  The towers are attackable!"));
            });
            return true;
        }

        // ------------------------------------------------------------------------------------------------ tower tick

        /// <summary>Each playfield with sites, on its tick: towers regenerate and armed towers shoot; vicinity effects follow.</summary>
        void TowerTick()
        {
            if (_disposed || !Enabled)
                return;
            try
            {
                foreach (int playfieldId in _catalog.Sites.Select(s => s.PlayfieldId).Distinct())
                {
                    if (!_playfields.Value.TryGet(playfieldId, out PlayfieldInstance? playfield) || playfield == null || playfield.IsDisposed
                        || !_fixtures.TryGetValue(playfield, out PlayfieldTowers? fixtures))
                        continue;
                    playfield.Dispatch(() => TickPlayfield(playfield, fixtures));
                }
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Land control tower tick failed");
            }
        }

        void TickPlayfield(PlayfieldInstance playfield, PlayfieldTowers fixtures)
        {
            if (playfield.IsDisposed)
                return;
            long nowMs = Environment.TickCount64;
            var players = new List<Player>();
            playfield.GetRequiredService<DynelRegistry>().CopyPlayers(players);
            foreach (TowerNpc tower in fixtures.Towers.Values)
            {
                if (tower.IsDead || tower.Playfield == null)
                    continue;
                if (tower.IsController)
                    ApplyControllerHealth(tower, SiteState(tower.PlayfieldId, tower.Site).StandingTowers.Count() - 1);
                Regenerate(tower);
                Fight(tower, players);
            }

            ApplyVicinity(playfield, fixtures, players);
        }

        /// <summary>
        /// A control tower's maximum health is its template's raised by <see cref="LandControlRules.ControllerHealthPercentPerStandingTower"/>
        /// for every other tower standing on its site (retail: a QL 275 controller with 7 towers had 1.21 times its lone
        /// health, QL 190 and 223 with 4 had 1.12). Health keeps its share of the maximum, so a tower planted or lost
        /// never heals or wounds the controller.
        /// </summary>
        internal void ApplyControllerHealth(TowerNpc controller, int otherTowers)
        {
            if (controller.TemplateMaxHealth <= 0)
                return;
            long wanted = controller.TemplateMaxHealth * (100L + Math.Max(0, otherTowers) * (long)Rules.ControllerHealthPercentPerStandingTower) / 100;
            int max = (int)Math.Clamp(wanted, 1, int.MaxValue);
            int current = controller.Stats.GetOrZero(CharacterStat.MaxHealth);
            if (max == current || current <= 0)
                return;
            int health = controller.Stats.GetOrZero(CharacterStat.Health);
            int scaled = (int)Math.Clamp((long)Math.Round(health * (double)max / current), 1, max);
            controller.Stats.Set(CharacterStat.MaxHealth, max, StatDetail.Base, dirty: true);
            controller.Stats.Set(CharacterStat.Health, scaled, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// A tower's own regeneration is its template's (HealDelta, the NPC passive regen); a control tower also regains
        /// <see cref="LandControlRules.ControllerRegenPercentPerStandingTower"/> of its maximum per minute for every other
        /// tower standing on its site. A tower back at full health is announced again from its first threshold.
        /// </summary>
        void Regenerate(TowerNpc tower)
        {
            int max = tower.Stats.GetOrZero(CharacterStat.MaxHealth);
            int health = tower.Stats.GetOrZero(CharacterStat.Health);
            if (max <= 0 || health >= max)
            {
                tower.AnnouncedPercent = 100;
                return;
            }

            if (!tower.IsController)
                return;
            int standing = SiteState(tower.PlayfieldId, tower.Site).StandingTowers.Count() - 1;
            double percentPerMinute = Math.Max(0, standing) * Rules.ControllerRegenPercentPerStandingTower;
            int gain = (int)Math.Ceiling(max * percentPerMinute / 100.0 / 60.0);
            if (gain <= 0)
                return;
            tower.Stats.Set(CharacterStat.Health, Math.Min(max, health + gain), StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// Whom the tower fights. Its weapons are its template's equipment (the retail monster weapons its
        /// SpecialAttackWeapon names) and they fire through the NPC combat every monster uses: hits, misses and their
        /// damage are the weapons'. The tower keeps its target while that player may still attack it and stands within
        /// its longest weapon's reach; otherwise it turns on the nearest such player, or stops.
        /// </summary>
        internal void Fight(TowerNpc tower, IReadOnlyList<Player> players)
        {
            double reach = 0;
            foreach (CharacterWeapon? weapon in tower.Weapons.Values)
                if (weapon?.Item != null)
                    reach = Math.Max(reach, weapon.GetAttackRange());

            bool Fightable(Player player) => !player.IsDead && player.Session != null && player.Playfield == tower.Playfield
                && tower.GetEdgeDistanceTo(player) <= reach && CanTowerAttack(tower, player);

            if (tower.FightingTarget.Instance != 0)
            {
                Player? current = players.FirstOrDefault(p => p.Identity == tower.FightingTarget);
                if (current != null && Fightable(current))
                    return;
            }

            Player? nearest = null;
            double best = double.MaxValue;
            if (reach > 0)
                foreach (Player player in players)
                {
                    double distance = tower.GetEdgeDistanceTo(player);
                    if (distance < best && Fightable(player))
                    {
                        best = distance;
                        nearest = player;
                    }
                }

            if (nearest == null)
                Ai.NpcAiCombat.AnnounceStopFight(tower);
            else
                tower.StartFighting(nearest.Identity, 0);
        }
    }
}
