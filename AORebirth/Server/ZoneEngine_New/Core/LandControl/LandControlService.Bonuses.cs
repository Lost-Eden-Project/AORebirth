namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.CompilerServices;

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
            => PersonalTowerTemplates(characterId).Select(t => t.Template).ToList();

        List<(LandControlTower Tower, ItemTemplate Template)> PersonalTowerTemplates(int characterId)
            => PersonalTowers(characterId).Select(t => (t, _items.CreateTemplate(t.ItemLowId, t.ItemHighId, t.Quality))).ToList();

        /// <summary>
        /// The personal tower modifiers each player's client was given, by tower id: the spells sent, so a tower that comes
        /// down takes off exactly what was put on.
        /// </summary>
        readonly ConditionalWeakTable<Player, Dictionary<long, IReadOnlyList<SpellData>>> _personalOnClient = new();

        /// <summary>
        /// The FullCharacter's personal tower modifier list (retail: one entry per PersonalModifier spell of every standing
        /// tower the character planted), and from now on what the client carries. A tower with a spell the list cannot hold
        /// is left out and sent in an ApplySpells once the client is in (<see cref="ClientEntered"/>).
        /// </summary>
        internal FullCharacterMessage.UnknownDataType4[] FullCharacterPersonalModifiers(Player player)
        {
            var onClient = new Dictionary<long, IReadOnlyList<SpellData>>();
            var entries = new List<FullCharacterMessage.UnknownDataType4>();
            if (Enabled)
                foreach ((LandControlTower tower, ItemTemplate template) in PersonalTowerTemplates(player.Identity.Instance))
                {
                    IReadOnlyList<SpellData> spells = TowerModifierSpells.Personal(template);
                    var towerEntries = new List<FullCharacterMessage.UnknownDataType4>(spells.Count);
                    foreach (SpellData spell in spells)
                        if (TowerModifierSpells.TryFullCharacterEntry(spell, out FullCharacterMessage.UnknownDataType4 entry))
                            towerEntries.Add(entry);
                    if (spells.Count == 0 || towerEntries.Count != spells.Count)
                        continue;
                    entries.AddRange(towerEntries);
                    onClient[tower.TowerId] = spells;
                }

            _personalOnClient.AddOrUpdate(player, onClient);
            return [.. entries];
        }

        /// <summary>
        /// Tells the client the personal tower modifiers it gained and lost since it was last told: one ApplySpells per
        /// tower, Execute 1 on a new tower and 0 (with the spells it was given) on one that came down.
        /// </summary>
        void SyncPersonalOnClient(Player player, List<(LandControlTower Tower, ItemTemplate Template)> towers)
        {
            if (player.Session is not { } session)
                return;
            var wanted = new Dictionary<long, IReadOnlyList<SpellData>>();
            foreach ((LandControlTower tower, ItemTemplate template) in towers)
            {
                IReadOnlyList<SpellData> spells = TowerModifierSpells.Personal(template);
                if (spells.Count > 0)
                    wanted[tower.TowerId] = spells;
            }

            Dictionary<long, IReadOnlyList<SpellData>> onClient = _personalOnClient.GetValue(player, _ => []);
            lock (onClient)
            {
                foreach (long towerId in onClient.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
                {
                    session.Send(TowerModifierSpells.Build(player, onClient[towerId], apply: false));
                    onClient.Remove(towerId);
                }

                foreach ((long towerId, IReadOnlyList<SpellData> spells) in wanted)
                {
                    if (onClient.ContainsKey(towerId))
                        continue;
                    session.Send(TowerModifierSpells.Build(player, spells, apply: true));
                    onClient[towerId] = spells;
                }
            }
        }

        /// <summary>
        /// The character's inspect window items (InfoPacket flag 4): the towers whose PersonalModifier they carry. The client
        /// lists each one under "PersonalTowerModifiers" with its name and tower type (GUI.dll character info 0x1003482c,
        /// event 0x1A). A tower without a PersonalModifier (a controller) would print nothing, so it is not sent. Empty when
        /// land control is off.
        /// </summary>
        internal AcgItem[] PersonalTowerItems(int characterId)
            => !Enabled ? [] : PersonalTowers(characterId)
                .Where(t => _items.CreateTemplate(t.ItemLowId, t.ItemHighId, t.Quality).SpellList.ContainsKey(EventType.PersonalModifier))
                .Select(t => new AcgItem { LowId = t.ItemLowId, HighId = t.ItemHighId, Quality = t.Quality }).ToArray();

        /// <summary>Every tower the character planted that stands on a planted site, in tower order.</summary>
        IEnumerable<LandControlTower> PersonalTowers(int characterId)
            => _sites.Values.Where(s => s.IsPlanted).SelectMany(s => s.StandingTowers)
                .Where(t => t.PlantedBy == characterId).OrderBy(t => t.TowerId);

        /// <summary>On the player's tick: the planter's personal tower modifiers from the cache, on the server and their client.</summary>
        void ApplyPersonal(Player player)
        {
            List<(LandControlTower Tower, ItemTemplate Template)> towers = Enabled ? PersonalTowerTemplates(player.Identity.Instance) : [];
            player.SetLandControlPersonal(towers.Select(t => t.Template).ToList());
            SyncPersonalOnClient(player, towers);
        }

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

        /// <summary>
        /// On the player's tick, after its client got its FullCharacter: the land control layers again. The FullCharacter
        /// carried the personal tower modifiers, so only a tower that changed since (or one it could not carry) is sent.
        /// </summary>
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
            // A controller's client appends "Time until suppression field changes ..." to this text with no break of its own.
            info.Info = "Organization: " + owner + (tower.IsController ? "\nCreated at UTC: " + created : string.Empty)
                + "\nAlignment: " + SideName(state.Side) + (tower.IsController ? "\n" : string.Empty);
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
    }
}
