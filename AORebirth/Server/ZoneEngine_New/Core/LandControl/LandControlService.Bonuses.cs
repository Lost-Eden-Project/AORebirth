namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Inventory;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    public sealed partial class LandControlService
    {
        // ------------------------------------------------------------------------------------------------ personal modifiers

        /// <summary>
        /// The tower items whose PersonalModifier the character carries everywhere: every tower they planted that stands
        /// (Delmus: the planter, globally, while they own the tower).
        /// </summary>
        internal IReadOnlyList<ItemTemplate> PersonalTemplates(int characterId)
        {
            var templates = new List<ItemTemplate>();
            foreach (LandControlSiteState state in _sites.Values)
                foreach (LandControlTower tower in state.StandingTowers)
                    if (tower.PlantedBy == characterId && state.IsPlanted)
                        templates.Add(_items.CreateTemplate(tower.ItemLowId, tower.ItemHighId, tower.Quality));
            return templates;
        }

        /// <summary>On the player's tick: the planter's personal tower modifiers from the cache.</summary>
        void ApplyPersonal(Player player)
            => player.SetLandControlPersonal(Enabled ? PersonalTemplates(player.Identity.Instance) : []);

        /// <summary>
        /// A site changed: the planters of its towers before and after get their personal modifiers again, and the side
        /// XP bonus is counted again.
        /// </summary>
        void RefreshBonuses(LandControlSiteState? previous, LandControlSiteState next)
        {
            var planters = new HashSet<int>();
            foreach (LandControlTower tower in (previous?.Towers ?? []).Concat(next.Towers))
                planters.Add(tower.PlantedBy);
            bool sameTowers = previous != null && previous.IsPlanted == next.IsPlanted
                && previous.StandingTowers.Select(t => t.TowerId).SequenceEqual(next.StandingTowers.Select(t => t.TowerId));
            if (!sameTowers)
                foreach (int characterId in planters)
                    if (_playfields.Value.FindPlayer(characterId, out Player player))
                        Dispatch(player, () => ApplyPersonal(player));
            RecountSideBonus();
            if (previous?.OrganizationId != next.OrganizationId || previous?.IsPlanted != next.IsPlanted
                || previous?.ControllerQuality != next.ControllerQuality)
            {
                foreach (int organizationId in new[] { previous?.OrganizationId ?? 0, next.OrganizationId ?? 0 }.Where(o => o > 0).Distinct())
                    RefreshContracts(organizationId);
            }
        }

        /// <summary>
        /// The player's organization changed (or was checked after login): their own towers follow (a planter who left the
        /// organization or changed side loses every tower), and their bonuses are applied again.
        /// </summary>
        void OnMembershipReconciled(Player player)
        {
            if (!Enabled)
                return;
            int characterId = player.Identity.Instance;
            int organizationId = player.Organization?.Id ?? 0;
            int side = player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base);
            bool orphaned = _sites.Values.Any(s => s.Towers.Any(t => t.PlantedBy == characterId)
                && (s.OrganizationId != organizationId || s.Side != side));
            if (orphaned)
                RemoveTowersOf(characterId);
            ApplyPersonal(player);
            ApplyContracts(player);
        }

        /// <summary>On the player's tick, after its client got its FullCharacter: the land control layers again.</summary>
        public void ClientEntered(Player player)
        {
            if (!Enabled)
                return;
            ResetSentContracts(player);
            ApplyPersonal(player);
            ApplyContracts(player);
        }

        /// <summary>The character's towers come down (left the organization, changed side). Off the tick.</summary>
        void RemoveTowersOf(int characterId)
        {
            Queue((0, characterId), () =>
            {
                foreach (LandControlSiteState state in _store.RemoveTowersOf(characterId))
                    Publish(state);
            });
        }

        // ------------------------------------------------------------------------------------------------ vicinity

        /// <summary>
        /// On the playfield's tick: each player's friendly tower effects (OnFriendlyInVicinity of every standing tower of
        /// their side within the vicinity radius). Only a changed set rebuilds the player's stats.
        /// </summary>
        void ApplyVicinity(PlayfieldInstance playfield, PlayfieldTowers fixtures, List<Player> players)
        {
            float radius = Rules.VicinityRadius;
            foreach (Player player in players)
            {
                if (player.IsDead)
                {
                    player.TowerPulses = TowerPulse.None;
                    continue;
                }

                int side = player.Stats.GetOrZero(CharacterStat.Side, StatDetail.Base);
                List<ItemTemplate>? near = null;
                List<ItemTemplate>? hostile = null;
                TowerPulse pulses = TowerPulse.None;
                foreach (TowerNpc tower in fixtures.Towers.Values)
                {
                    if (tower.IsDead || tower.Playfield == null || tower.GetEdgeDistanceTo(player) > radius)
                        continue;
                    if (tower.Stats.GetOrZero(CharacterStat.Side) == side)
                    {
                        ItemTemplate template = _items.CreateTemplate(tower.ItemLowId, tower.ItemHighId, tower.Quality);
                        if (template.SpellList.ContainsKey(EventType.OnFriendlyInVicinity))
                            (near ??= []).Add(template);
                        continue;
                    }

                    // An enemy of the tower: anyone who may attack it now (the site's gas, side, organization, level).
                    if (!CanTowerAttack(tower, player))
                        continue;
                    pulses |= TowerPulses.ForTowerType(tower.TowerType);
                    ItemTemplate hostileTemplate = _items.CreateTemplate(tower.ItemLowId, tower.ItemHighId, tower.Quality);
                    if (hostileTemplate.SpellList.ContainsKey(EventType.OnEnemyInVicinity))
                        (hostile ??= []).Add(hostileTemplate);
                }

                player.SetLandControlVicinity(near ?? (IReadOnlyList<ItemTemplate>)[]);
                player.SetLandControlHostile(hostile ?? (IReadOnlyList<ItemTemplate>)[]);
                TowerPulse gained = pulses & ~player.TowerPulses;
                player.TowerPulses = pulses;
                // An Uncloak Pulse Turret keeps its enemies out of stealth; an Anti-Aircraft one lands them.
                if ((pulses & TowerPulse.Uncloak) != 0)
                    player.BreakSneak();
                if ((gained & TowerPulse.AntiAircraft) != 0)
                {
                    player.Motor.RefreshFlightAuthority();
                    TowerPulses.Tell(player, "An anti-aircraft pulse turret nearby grounds you.");
                }
            }
        }

        // ------------------------------------------------------------------------------------------------ side XP bonus

        volatile int[] _controllersBySide = new int[3];

        void RecountSideBonus()
        {
            var counts = new int[3];
            foreach (LandControlSiteState state in _sites.Values)
                if (state.IsPlanted && state.Side is >= 0 and <= 2)
                    counts[state.Side]++;
            _controllersBySide = counts;
        }

        /// <summary>
        /// The side XP bonus percent land control gives <paramref name="side"/>: <see cref="LandControlRules.SideXpBonusPerController"/>
        /// per controller the side holds, at most <see cref="LandControlRules.SideXpBonusMaxPercent"/>.
        /// </summary>
        public double SideXpBonusPercent(int side)
        {
            if (!Enabled || side is < 0 or > 2)
                return 0;
            return Math.Min(Rules.SideXpBonusMaxPercent, _controllersBySide[side] * Rules.SideXpBonusPerController);
        }

        // ------------------------------------------------------------------------------------------------ org info

        /// <summary>The organization's held sites for its /org info window (OrgServer OrgInfo land control areas).</summary>
        public ControlledArea[] ControlledAreas(int organizationId)
        {
            if (!Enabled || organizationId <= 0)
                return [];
            return SitesOf(organizationId)
                .Where(s => s.IsOwned && _catalog.TryGetSite(s.PlayfieldId, s.Site, out _))
                .OrderBy(s => s.PlayfieldId).ThenBy(s => s.Site)
                .Select(s =>
                {
                    _catalog.TryGetSite(s.PlayfieldId, s.Site, out LandControlSite site);
                    return new ControlledArea
                    {
                        PlayfieldId = (PlayfieldId)s.PlayfieldId,
                        Identity = new Identity(IdentityType.Playfield, s.PlayfieldId),
                        Area = site.Name,
                        // OrgInfo shows +0x2C (the wire's 4th field) as a plain number and +0x28 (the 5th) as a Roman numeral.
                        Level = s.ControllerQuality,
                        Type = s.FieldType(Rules),
                    };
                })
                .ToArray();
        }

        // ------------------------------------------------------------------------------------------------ inspect

        /// <summary>
        /// The inspect window of a tower (InfoPacket with the tower's item; a controller also its gas timer and its owner).
        /// </summary>
        internal InfoPacketMessage BuildInfoPacket(TowerNpc tower)
        {
            InfoPacketMessage message = tower.BuildTowerInfoPacket(tower.IsController ? InfoPacketType.ControlTower : InfoPacketType.Tower);
            InfoPacket info = message.Info;
            info.Clan = SiteState(tower.PlayfieldId, tower.Site).OrganizationId ?? 0;
            info.Items = [new AcgItem { LowId = tower.ItemLowId, HighId = tower.ItemHighId, Quality = tower.Quality }];
            LandControlSiteState state = SiteState(tower.PlayfieldId, tower.Site);
            string owner = state.OrganizationName;
            string created = state.PlantedAtUtc?.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            info.Info = "Organization: " + owner + (tower.IsController ? "\nCreated at UTC: " + created : string.Empty)
                + "\nAlignment: " + SideName(state.Side) + PersonalBenefitsText(tower, state);
            if (tower.IsController && _catalog.TryGetSite(tower.PlayfieldId, tower.Site, out LandControlSite site) && state.PlantedAtUtc is { } planted)
            {
                DateTime now = DateTime.UtcNow;
                DateTime? penalty = state.PenaltyUntil(Rules);
                DateTime next = GasSchedule.NextChange(planted, site.Timing, penalty, now, Rules);
                info.GasSeconds = (int)Math.Clamp(Math.Ceiling((next - now).TotalSeconds), 0, int.MaxValue);
                // The gas the field changes TO at that time: the client prints 0 as 75%, 1 as 25%, 2 as 5% in
                // "Time until suppression field changes to %u%%" (Gamecode FUN_100461ca, LDB 1000 TimeUntilGasChanges).
                info.Gas = GasSchedule.Mode(planted, site.Timing, penalty, next, Rules) switch
                {
                    FightMode.Side => 1,
                    FightMode.Organization => 2,
                    _ => 0,
                };
            }

            return message;
        }

        /// <summary>
        /// The inspect window's personal benefits: what a tower's PersonalModifier gives its planter everywhere, at the
        /// tower's QL (<see cref="PersonalTemplates"/>). A controller has none of its own, so it lists every standing tower of
        /// its site that gives one; any other tower lists its own. Empty when there are none.
        /// </summary>
        string PersonalBenefitsText(TowerNpc tower, LandControlSiteState state)
        {
            IEnumerable<(int Low, int High, int Quality)> sources = !tower.IsController ? [(tower.ItemLowId, tower.ItemHighId, tower.Quality)]
                : state.IsPlanted ? state.StandingTowers.OrderBy(t => t.TowerId).Select(t => (t.ItemLowId, t.ItemHighId, t.Quality))
                : [];
            var lines = new System.Text.StringBuilder();
            foreach ((int low, int high, int quality) in sources)
            {
                ItemTemplate template = _items.CreateTemplate(low, high, quality);
                if (!template.SpellList.TryGetValue(EventType.PersonalModifier, out List<ItemSpell>? spells))
                    continue;
                string effects = string.Join(", ", spells.Select(DescribePersonal).OfType<string>());
                if (effects.Length == 0)
                    continue;
                lines.Append('\n');
                if (tower.IsController)
                {
                    string name = _templates.TryGet(low, out ItemTemplate named) && !string.IsNullOrEmpty(named.Name) ? named.Name : template.Name;
                    lines.Append(name).Append(" (QL ").Append(quality).Append("): ");
                }

                lines.Append(effects);
            }

            return lines.Length == 0 ? string.Empty : "\n\nPersonal benefits (to the planter):" + lines;
        }

        /// <summary>One PersonalModifier function as the planter gets it ("Max Health +750"); null for one that adds no stat.</summary>
        string? DescribePersonal(ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int stat) || !spell.TryReadInt(1, out int value) || value == 0
                || stat is (int)CharacterStat.Health or (int)CharacterStat.Cash)
                return null;
            string text = _statNames.Value.Name(stat) + " " + value.ToString("+0;-0", System.Globalization.CultureInfo.InvariantCulture);
            if (spell.Is(FunctionType.Modify))
                return text;
            if (spell.Is(FunctionType.ModifyPercentage))
                return text + "%";
            if (spell.Is(FunctionType.ScalingModify))
                return text + " at level 200";
            return null;
        }
    }
}
