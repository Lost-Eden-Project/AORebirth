namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// CityRules.json "Raid": what starts an alien raid on an org city. The raid itself (its timings, music and ship
    /// scripts, waves, General, end) is the NPC script of <see cref="DirectorHash"/>, an invisible NPC put at the city
    /// controller when the raid starts (GameData/NpcScripts, bound by hash, per playfield where a city differs). Nothing
    /// of a raid is in the client (Gamecode, City.dll and GUI.dll hold no raid logic); docs/CITY_RAIDS.md has the capture.
    /// </summary>
    public sealed class CityRaidRules
    {
        public bool Enabled { get; set; } = true;

        /// <summary>The controller's charge needed to start a raid, and to lower the cloak at all (30%).</summary>
        public float MinCharge { get; set; } = 0.3f;

        /// <summary>The raid director's NPC hash: its NPC script runs the raid.</summary>
        public string DirectorHash { get; set; } = "RDIR";
    }

    /// <summary>
    /// A city raid's group as a raid script spawn reads it: the members counted, their highest level, and the sums of
    /// their levels and title levels. All zero with nobody.
    /// </summary>
    public readonly record struct RaidGroupLevels(int Members, int Highest, int LevelSum, int TitleLevelSum);

    public sealed partial class CityService
    {
        // The raid director running on each district, while it lives, and the character who started each director's raid.
        readonly ConcurrentDictionary<(int, int), NpcCharacter> _raids = new();
        readonly ConcurrentDictionary<int, int> _raidInitiators = new();

        // The district each director raids, by director instance: its waves go to that district's controller, not the
        // one nearest them (a city's districts stand close, and the landing point can be nearer another district's).
        readonly ConcurrentDictionary<int, CityControllerDefinition> _raidDistricts = new();

        /// <summary>
        /// The district of the raid <paramref name="npc"/> belongs to: it is that raid's director, or an NPC the director's
        /// SpawnNpc made (at any depth). Null for any other NPC, or once that raid's director is no longer the running one.
        /// </summary>
        CityControllerDefinition? RaidDistrictOf(NpcCharacter npc)
        {
            NpcCharacter? at = npc;
            for (int depth = 0; at != null && depth < 16; depth++, at = at.ScriptOwner)
            {
                if (_raidDistricts.TryGetValue(at.Identity.Instance, out CityControllerDefinition? controller)
                    && _raids.TryGetValue((controller.PlayfieldId, controller.Index), out NpcCharacter? director)
                    && ReferenceEquals(director, at))
                    return controller;
            }
            return null;
        }

        /// <summary>
        /// The controller a raid script NPC acts on: its raid's district when it belongs to one and that controller stands
        /// on its playfield, within <paramref name="range"/> metres; otherwise the controller nearest it within range.
        /// </summary>
        (CityControllerDefinition Controller, Dynel Dynel)? ControllerFor(PlayfieldInstance playfield, NpcCharacter npc, float range = float.MaxValue)
        {
            if (RaidDistrictOf(npc) is { } raided)
            {
                if (!Enabled || ControllerDynel(playfield, raided) is not { } dynel)
                    return null;
                double dx = dynel.Position.xf - npc.Position.xf, dz = dynel.Position.zf - npc.Position.zf;
                return dx * dx + dz * dz <= range * (double)range ? (raided, dynel) : null;
            }
            return NearestController(playfield, npc.Position, range);
        }

        /// <summary>
        /// The raid group of the raid <paramref name="director"/> runs: the team or raid the character who lowered the
        /// cloak is in now (or that character alone), counting those alive, on the director's playfield and within
        /// <paramref name="range"/> metres of it, and the highest level among them. Read each time it is asked, so a
        /// group that leaves, goes inside a building (another playfield) or dies counts no more. (0, 0) with nobody.
        /// </summary>
        public (int Members, int Highest) RaidGroup(NpcCharacter director, float range)
        {
            RaidGroupLevels group = RaidGroup(director, range, null);
            return (group.Members, group.Highest);
        }

        /// <summary>
        /// <see cref="RaidGroup(NpcCharacter, float)"/> with the counted members' level and title level sums, also filling
        /// <paramref name="levels"/> (cleared first) with each counted member's level, ordered by character id.
        /// </summary>
        public RaidGroupLevels RaidGroup(NpcCharacter director, float range, List<(int Id, int Level)>? levels)
        {
            levels?.Clear();
            if (!_raidInitiators.TryGetValue(director.Identity.Instance, out int initiatorId)
                || director.Playfield is not { } playfield
                || !_playfields.Value.FindPlayer(initiatorId, out Player initiator))
                return default;

            IEnumerable<int> ids = initiator.Playfield?.GetService<Teams.TeamService>()?.GetTeam(initiator) is { } team
                ? team.MemberIds
                : new[] { initiatorId };
            int members = 0, highest = 0, levelSum = 0, titleLevelSum = 0;
            double range2 = range * (double)range;
            foreach (int id in ids)
            {
                if (!_playfields.Value.FindPlayer(id, out Player member) || !ReferenceEquals(member.Playfield, playfield) || member.IsDead)
                    continue;
                double dx = member.Position.xf - director.Position.xf, dz = member.Position.zf - director.Position.zf;
                if (dx * dx + dz * dz > range2)
                    continue;
                members++;
                int level = member.Stats.GetOrOne(CharacterStat.Level);
                highest = Math.Max(highest, level);
                levelSum += level;
                titleLevelSum += member.Stats.GetOrOne(CharacterStat.TitleLevel);
                levels?.Add((id, level));
            }
            levels?.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            return new RaidGroupLevels(members, highest, levelSum, titleLevelSum);
        }

        /// <summary>A raid is running on the district: its director lives.</summary>
        public bool RaidRunning(int playfieldId, int index)
            => _raids.TryGetValue((playfieldId, index), out NpcCharacter? director) && !director.IsDead && director.Playfield != null;

        /// <summary>
        /// The cloak went down: the raid director spawns at the city controller (the guide: lowering the cloak brings an
        /// attack; the cloak cannot be lowered below the minimum charge). Off the tick: the spawn goes to the city playfield's tick, and nothing happens
        /// when that playfield is not running.
        /// </summary>
        void ScheduleRaid(CityControllerDefinition controller, CityPlotState state, int initiatorId)
        {
            CityRaidRules rules = Rules.Raid;
            if (!rules.Enabled || string.IsNullOrEmpty(rules.DirectorHash) || state.OrganizationId is not int org || org <= 0
                || state.ControllerCharge < rules.MinCharge
                || !_playfields.Value.TryGet(controller.PlayfieldId, out PlayfieldInstance? playfield) || playfield == null)
                return;
            playfield.Dispatch(() => StartRaid(playfield, controller, initiatorId, out _));
        }

        /// <summary>
        /// Spawns the raid director at the district's controller, its raid group the one <paramref name="initiatorId"/> is
        /// in. On the city playfield's tick. Null when it started (<paramref name="director"/> is it); otherwise why not.
        /// </summary>
        string? StartRaid(PlayfieldInstance playfield, CityControllerDefinition controller, int initiatorId, out NpcCharacter? director)
        {
            director = null;
            string hash = Rules.Raid.DirectorHash;
            if (string.IsNullOrEmpty(hash))
                return "CityRules.json Raid.DirectorHash is empty.";
            if (RaidRunning(controller.PlayfieldId, controller.Index))
                return "A raid is already running on this district.";
            if (ControllerDynel(playfield, controller) is not { } dynel)
                return "The district's city controller is not on this playfield.";
            if (!_gameData.TryResolveMobTemplate(hash, null, out Mobs.MobTemplate template))
            {
                _logger.Warn("City raid director hash " + hash + " is not an NPC template");
                return "Raid director hash " + hash + " is not an NPC template.";
            }

            // Server only and brainless: it stands at the controller and runs its script; no client ever has it.
            director = playfield.GetRequiredService<SpawnService>().SpawnMob(template,
                new Vector3(dynel.Position.xf, dynel.Position.yf, dynel.Position.zf),
                // Facing north (no turn): its script's offsets are world axes. Without a heading the rotation is all
                // zeros and every offset it turns comes out NaN.
                new AORebirth.Core.Vector.Quaternion(0, 0, 0, 1), null, SpawnSource.Script,
                spawnHash: hash, configure: npc => ConfigureDirector(npc, controller), attachDefaultBrain: false);
            _raids[(controller.PlayfieldId, controller.Index)] = director;
            _raidInitiators[director.Identity.Instance] = initiatorId;
            _raidDistricts[director.Identity.Instance] = controller;
            _logger.Info("City raid started playfield=" + controller.PlayfieldId + " controller=" + controller.Index
                + " director=" + director.Identity.Instance);
            return null;
        }

        /// <summary>The controller's own landing (CityRaidLandings.json) replaces its script's, which is an offset from the director.</summary>
        void ConfigureDirector(NpcCharacter director, CityControllerDefinition controller)
        {
            director.ServerOnly = true;
            if (!_catalog.RaidLandings.TryGet(controller.PlayfieldId, controller.Index, out Vector3 landing))
                return;
            Vector3 at = director.Position;
            director.ScriptVectors = new Dictionary<string, Vector3>
            {
                [CityRaidLandings.ScriptParameter] = new Vector3(landing.x - at.x, landing.y - at.y, landing.z - at.z)
            };
        }

        /// <summary>The city controllers standing on <paramref name="playfield"/> (its districts' CityController dynels).</summary>
        IEnumerable<(CityControllerDefinition Controller, Dynel Dynel)> ControllersOn(PlayfieldInstance playfield)
        {
            if (!Enabled || playfield.IsProxyInstance || !_catalog.TryGetPlayfield(playfield.Identity.Instance, out CityPlayfieldDefinition city))
                yield break;
            foreach (CityControllerDefinition controller in city.Controllers)
                if (ControllerDynel(playfield, controller) is { } dynel)
                    yield return (controller, dynel);
        }

        (CityControllerDefinition Controller, Dynel Dynel)? NearestController(PlayfieldInstance playfield, Vector3 at, float range = float.MaxValue)
        {
            (CityControllerDefinition, Dynel)? best = null;
            double bestDistance = range * (double)range;
            foreach ((CityControllerDefinition controller, Dynel dynel) in ControllersOn(playfield))
            {
                double dx = dynel.Position.xf - at.xf, dz = dynel.Position.zf - at.zf;
                double d = dx * dx + dz * dz;
                if (d <= bestDistance)
                {
                    bestDistance = d;
                    best = (controller, dynel);
                }
            }
            return best;
        }

        /// <summary>The position of the city controller <paramref name="npc"/> acts on (NPC script move target
        /// "Controller"): its raid's district's, else the nearest.</summary>
        public Vector3? ControllerNear(PlayfieldInstance playfield, NpcCharacter npc)
            => ControllerFor(playfield, npc) is { } found
                ? new Vector3(found.Dynel.Position.xf, found.Dynel.Position.yf, found.Dynel.Position.zf)
                : null;

        /// <summary>The charge (0..1) of the city controller <paramref name="npc"/> acts on; null with none (NPC script
        /// condition ControllerChargeBelow).</summary>
        public float? ChargeNear(PlayfieldInstance playfield, NpcCharacter npc)
            => ControllerFor(playfield, npc) is { } found
                ? Plot(found.Controller.PlayfieldId, found.Controller.Index).ControllerCharge
                : null;

        /// <summary>
        /// Takes <paramref name="amount"/> (0..1) off the charge of the city controller <paramref name="npc"/> acts on (its
        /// raid's district's, else the nearest) when within <paramref name="range"/> metres of it (NPC script
        /// DrainController, an alien hacker's). Each drain is its own queued write: hackers drain a few percent a minute,
        /// and one held back to be batched with a later drain was lost when no later drain came (the raid ended).
        /// </summary>
        public void DrainNear(PlayfieldInstance playfield, NpcCharacter npc, float range, float amount)
        {
            if (amount <= 0 || ControllerFor(playfield, npc, range) is not { } found
                || !Plot(found.Controller.PlayfieldId, found.Controller.Index).IsOwned)
                return;
            var key = (found.Controller.PlayfieldId, found.Controller.Index);
            float take = amount;
            Queue(key, () =>
            {
                CityPlotState? state = _store.AdjustCharge(key.PlayfieldId, key.Index, -take);
                if (state != null)
                    Publish(state);
            });
        }

        /// <summary>
        /// A Controller Recompiler Unit used on a city controller (UseItemOnItem): the controller's charge rises by the
        /// item's CityTerminalRechargePercent (QL100 Efficient: 100), at most full, and the item is used up. Anyone may
        /// charge any owned district's controller (the guide). False when the item or target is not one.
        /// </summary>
        public bool TryRecharge(Player player, PlayfieldInstance playfield, Identity sourceSlot, Identity target)
        {
            if (!Enabled || target.Type != IdentityType.CityController || !player.Inventory.IsHydrated
                || !player.Inventory.TryGetUseItem(sourceSlot, out Inventory.Item item) || item.Locked
                || item.Definition?.Stats.TryGetValue(CharacterStat.CityTerminalRechargePercent, out int percent) != true || percent <= 0)
                return false;
            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel) || dynel == null
                || !TryGetController(playfield, dynel.Identity.Instance, out CityControllerDefinition controller))
                return false;
            double dx = dynel.Position.xf - player.Position.xf, dz = dynel.Position.zf - player.Position.zf;
            if (Math.Sqrt(dx * dx + dz * dz) > Rules.InteractionRange)
                return false;
            if (!Plot(controller.PlayfieldId, controller.Index).IsOwned)
                return false;
            // One unit is used up (a stack keeps the rest), and the charge is queued only once that is stored: queued
            // at once, a player's lane discarded before the retire ran kept both the item and the charge.
            return playfield.GetRequiredService<Inventory.InventoryActionService>().TryConsumeOne(player, sourceSlot, item.InstanceId,
                stored: () => Queue((controller.PlayfieldId, controller.Index), () =>
                {
                    CityPlotState? state = _store.AdjustCharge(controller.PlayfieldId, controller.Index, percent / 100f);
                    if (state != null)
                        Publish(state);
                }));
        }
    }
}
