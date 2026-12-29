namespace ZoneEngine_New.Core.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    /// <summary>
    /// Config/Gameplay.json: tunable gameplay rules, loaded once at startup. Resolved beside the GameData tree first
    /// (a deployment's own Config folder), else beside the process, where the repo copy is placed by the build.
    /// </summary>
    public sealed class GameplaySettings
    {
        public const int CurrentVersion = 1;

        public const string ConfigFileName = "Gameplay.json";

        static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public int SchemaVersion { get; init; } = CurrentVersion;

        /// <summary>Seconds a successful /stuck locks the Stability skill, and so how long until the next one.</summary>
        public int StuckCooldownSeconds { get; init; } = 300;

        /// <summary>Where /stuck sends a player.</summary>
        public GameplayLocation? StuckLocation { get; init; }

        /// <summary>
        /// Playfields (tutorial-island style zones) where /stuck sends the player to their respawn point (save point,
        /// else the new-character start) instead of <see cref="StuckLocation"/>.
        /// </summary>
        public IReadOnlyList<int> StuckToRespawnPlayfields { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Playfields no one may be summoned to or from (Summon Player, Summon Team Members), matched by playfield id or by
        /// the resource a proxy instance copies. The Shadowlands refuse summons both ways without being listed.
        /// </summary>
        public IReadOnlyList<int> NoSummonPlayfields { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Playfield id (or the resource a proxy instance copies) to its "Playfield Item": an item whose OnUse runs on
        /// every player entering that playfield, by login, zone change or transfer (239736 Adonis Abyss casts its
        /// environmental protection, 256413 ICC Shuttleport ejects characters above level 19). The item's own criteria
        /// decide who it acts on.
        /// </summary>
        public Dictionary<int, int> PlayfieldItems { get; init; } = new();

        /// <summary>
        /// A reload takes rounds from a stack of the weapon's ammo. Off, clips still run dry and reload (with the same
        /// pause), but fill without any ammo in the inventory.
        /// </summary>
        public bool RequireAmmo { get; init; } = true;

        /// <summary>
        /// Seconds NPCs leave a player alone after the client has finished loading a zone (or logging in); they never
        /// aggro on or attack one still loading. 0 ends the grace as soon as the client is in play.
        /// </summary>
        public double ZoneInGraceSeconds { get; init; } = 1;

        /// <summary>
        /// How often a fighting NPC decides who to attack. Between those decisions it stays on its target even when
        /// someone else has passed it on the hate list; it only picks again early when its target is gone, dead or out of
        /// reach. 0 picks the top threat on every think.
        /// </summary>
        public double AggroIntervalSeconds { get; init; } = 2;

        /// <summary>Threat from healing, and the boss and immobile-NPC target rules.</summary>
        public GameplayThreat Threat { get; init; } = new();

        /// <summary>XP rules.</summary>
        public GameplayXp Xp { get; init; } = new();

        /// <summary>How district-spawned NPCs wander around their spawn point.</summary>
        public GameplayWander Wander { get; init; } = new();

        /// <summary>Rules for a player fighting a player.</summary>
        public GameplayPvp Pvp { get; init; } = new();

        /// <summary>Nearby NPCs joining a fight one of their own is drawn into.</summary>
        public GameplaySocialAggro SocialAggro { get; init; } = new();

        /// <summary>Unprovoked (proximity) aggro limits.</summary>
        public GameplayProximityAggro ProximityAggro { get; init; } = new();

        /// <summary>How far an NPC may be pulled from home before it gives up and walks back.</summary>
        public GameplayLeash Leash { get; init; } = new();

        /// <summary>How much of a fight a player's pet starts falls back on the player.</summary>
        public GameplayPets Pets { get; init; } = new();

        /// <summary>Where the shared Rubi-Ka clock stood at its epoch.</summary>
        public GameplayWorldClock WorldClock { get; init; } = new();

        /// <summary>How often NPCs cast their uploaded nanos, and what they cast in a fight.</summary>
        public GameplayNpcNanos NpcNanos { get; init; } = new();

        /// <summary>Player shops: the "Shop for Rent" terminals a player rents and stocks.</summary>
        public GameplayPlayerShops PlayerShops { get; init; } = new();

        /// <summary>Mail terminals: postage, mailbox size, letter limits and how long a read letter is kept.</summary>
        public GameplayMail Mail { get; init; } = new();

        /// <summary>Org city prices: what a district costs to buy and what districts and houses cost in upkeep.</summary>
        public GameplayCities Cities { get; init; } = new();

        /// <summary>Corpse loot rolls.</summary>
        public GameplayLoot Loot { get; init; } = new();

        /// <summary>Inventory rules: how many items the overflow window keeps.</summary>
        public GameplayInventory Inventory { get; init; } = new();

        /// <summary>Seasonal population switches, read once at startup.</summary>
        public GameplayEvents Events { get; init; } = new();

        /// <summary>IP Reset Points (RP) granted on reaching level milestones; the starting pool is in NewCharacter.json.</summary>
        public GameplayResetPoints IpResetPoints { get; init; } = new();

        /// <summary>Shadowlands faction standing moved by kills.</summary>
        public GameplayFactions Factions { get; init; } = new();

        /// <summary>How a monster's agg/def slider is set by the targets on its hate list and its level over the one it is on.</summary>
        public GameplayMonsterAggDef MonsterAggDef { get; init; } = new();

        /// <summary>The movement netcode: who decides where a player is, and what clients are sent of each other.</summary>
        public GameplayMovement Movement { get; init; } = new();

        /// <summary>How a monster's fight agg/def boosts its attack rating, how far its attack rating scales damage, and its damage soft cap.</summary>
        public GameplayMonsterAttack MonsterAttack { get; init; } = new();

        public static string ResolvePath(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            string? parent = Directory.GetParent(Path.GetFullPath(gameDataRoot))?.FullName;
            if (!string.IsNullOrEmpty(parent))
            {
                string besideGameData = Path.Combine(parent, "Config", ConfigFileName);
                if (File.Exists(besideGameData))
                    return besideGameData;
            }

            return Path.Combine(AppContext.BaseDirectory, "Config", ConfigFileName);
        }

        public static GameplaySettings Load(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!File.Exists(path))
                throw new FileNotFoundException("Gameplay config was not found.", path);

            GameplaySettings? settings;
            try
            {
                settings = JsonSerializer.Deserialize<GameplaySettings>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException("Gameplay config is invalid: " + path, exception);
            }

            if (settings == null)
                throw new InvalidDataException("Gameplay config is empty: " + path);

            settings.Validate(path);
            return settings;
        }

        void Validate(string path)
        {
            if (SchemaVersion != CurrentVersion)
                throw new InvalidDataException(path + ": schemaVersion must be " + CurrentVersion + " but was " + SchemaVersion + ".");
            if (StuckCooldownSeconds < 0)
                throw new InvalidDataException(path + ": stuckCooldownSeconds must not be negative.");
            if (StuckLocation is not GameplayLocation stuck || !stuck.IsValid)
                throw new InvalidDataException(path + ": stuckLocation needs a positive playfield and finite x, y, z.");
            if (StuckToRespawnPlayfields == null)
                throw new InvalidDataException(path + ": stuckToRespawnPlayfields must be a list (or omitted).");
            foreach (int playfield in StuckToRespawnPlayfields)
            {
                if (playfield <= 0)
                    throw new InvalidDataException(path + ": stuckToRespawnPlayfields entries must be positive playfield ids.");
            }
            if (PlayfieldItems == null)
                throw new InvalidDataException(path + ": playfieldItems must be an object of playfield id to item id (or omitted).");
            foreach ((int playfield, int item) in PlayfieldItems)
            {
                if (playfield <= 0 || item <= 0)
                    throw new InvalidDataException(path + ": playfieldItems maps positive playfield ids to positive item ids.");
            }
            if (!double.IsFinite(ZoneInGraceSeconds) || ZoneInGraceSeconds < 0)
                throw new InvalidDataException(path + ": zoneInGraceSeconds must be a finite number, 0 or more.");
            if (Xp == null || !double.IsFinite(Xp.KillPercentAtGreyRange) || Xp.KillPercentAtGreyRange < 0 || Xp.KillPercentAtGreyRange > 100)
                throw new InvalidDataException(path + ": xp.killPercentAtGreyRange must be a finite number from 0 to 100.");
            if (!double.IsFinite(Xp.GlobalModifier) || Xp.GlobalModifier < 0)
                throw new InvalidDataException(path + ": xp.globalModifier must be a finite, non-negative multiplier.");
            if (!double.IsFinite(Xp.ShadowlandsModifier) || Xp.ShadowlandsModifier < 0)
                throw new InvalidDataException(path + ": xp.shadowlandsModifier must be a finite, non-negative multiplier.");
            if (!double.IsFinite(Xp.AlienRegularXpModifier) || Xp.AlienRegularXpModifier < 0)
                throw new InvalidDataException(path + ": xp.alienRegularXpModifier must be a finite, non-negative multiplier.");
            if (!double.IsFinite(Xp.SideBonusPercent) || Xp.SideBonusPercent < 0 || Xp.SideBonusPercent > short.MaxValue / 100d)
                throw new InvalidDataException(path + ": xp.sideBonusPercent must fit the non-negative, hundredths-of-percent InfoPacket field.");
            if (Xp.Caps == null || !Xp.Caps.IsValid)
                throw new InvalidDataException(path + ": xp.caps killXp, quest and research must be finite, non-negative percents.");
            if (Xp.NoKillXpNpcFamilies == null)
                throw new InvalidDataException(path + ": xp.noKillXpNpcFamilies must be a list of NPCFamily values (it may be empty).");
            if (Xp.AlienPlayfieldPercent == null)
                throw new InvalidDataException(path + ": xp.alienPlayfieldPercent must be an object of playfield id to percent (or omitted).");
            foreach ((int playfield, double percent) in Xp.AlienPlayfieldPercent)
            {
                if (playfield <= 0 || !double.IsFinite(percent) || percent < 0)
                    throw new InvalidDataException(path + ": xp.alienPlayfieldPercent maps positive playfield ids to finite, non-negative percents.");
            }
            if (Xp.DeathXpLossGraceLevel < 0)
                throw new InvalidDataException(path + ": xp.deathXpLossGraceLevel must be 0 (every level can lose XP) or more.");
            if (Xp.DefaultXpPoolRecoveryPercent is < 0 or > 100)
                throw new InvalidDataException(path + ": xp.defaultXpPoolRecoveryPercent must be from 0 to 100.");
            if (Xp.TradeskillXpPerQl < 0)
                throw new InvalidDataException(path + ": xp.tradeskillXpPerQl must be 0 or more.");
            if (Xp.DoorPickXpPerLevel < 0)
                throw new InvalidDataException(path + ": xp.doorPickXpPerLevel must be 0 (off) or more.");
            if (Xp.TeamMemberPercent == null || Array.Exists(Xp.TeamMemberPercent, x => !double.IsFinite(x) || x < 0))
                throw new InvalidDataException(path + ": xp.teamMemberPercent must be a list of finite, non-negative percents (it may be empty).");
            if (Leash == null
                || !float.IsFinite(Leash.IndoorRange) || Leash.IndoorRange <= 0
                || !float.IsFinite(Leash.OutdoorRange) || Leash.OutdoorRange <= 0)
                throw new InvalidDataException(path + ": leash.indoorRange and outdoorRange must be finite distances above 0.");
            if (!float.IsFinite(Leash.OutOfSightSeconds) || Leash.OutOfSightSeconds < 0
                || !float.IsFinite(Leash.OutOfSightCloseRange) || Leash.OutOfSightCloseRange < 0)
                throw new InvalidDataException(path + ": leash.outOfSightSeconds and outOfSightCloseRange must be 0 or more.");
            // A wanderer more than the leash range from its spawn point would be sent home mid-stroll.
            if (Wander == null || !float.IsFinite(Wander.Radius) || Wander.Radius < 0
                || Wander.Radius >= Leash.ShortestRange)
                throw new InvalidDataException(path + ": wander.radius must be 0 (off) up to below the "
                    + Leash.ShortestRange + " m leash range.");
            if (!double.IsFinite(Wander.MinPauseSeconds) || !double.IsFinite(Wander.MaxPauseSeconds)
                || Wander.MinPauseSeconds < 0 || Wander.MaxPauseSeconds < Wander.MinPauseSeconds)
                throw new InvalidDataException(path + ": wander pause seconds must be non-negative with min <= max.");
            if (Pvp == null || !double.IsFinite(Pvp.DamagePercent) || Pvp.DamagePercent < 0)
                throw new InvalidDataException(path + ": pvp.damagePercent must be a finite, non-negative number.");
            if (!double.IsFinite(Pvp.CritChancePercent) || Pvp.CritChancePercent < 0)
                throw new InvalidDataException(path + ": pvp.critChancePercent must be a finite, non-negative number.");
            if (!double.IsFinite(Pvp.MaxHitPercent) || Pvp.MaxHitPercent <= 0)
                throw new InvalidDataException(path + ": pvp.maxHitPercent must be a positive number (100 for no cap).");
            if (Pvp.DeflectPerGlancePercent < 1 || Pvp.MaxGlancePercent is < 0 or > 100)
                throw new InvalidDataException(path + ": pvp needs deflectPerGlancePercent of 1 or more and maxGlancePercent from 0 to 100.");
            if (Pvp.AttackerFlagNano < 0)
                throw new InvalidDataException(path + ": pvp.attackerFlagNano must be a nano id, or 0 for none.");
            if (ProximityAggro == null || !float.IsFinite(ProximityAggro.MaxWalkFactor) || ProximityAggro.MaxWalkFactor < 0)
                throw new InvalidDataException(path + ": proximityAggro.maxWalkFactor must be a finite number, 0 or more.");
            if (!float.IsFinite(ProximityAggro.IndoorRangePercent) || ProximityAggro.IndoorRangePercent < 0
                || !float.IsFinite(ProximityAggro.OutdoorRangePercent) || ProximityAggro.OutdoorRangePercent < 0)
                throw new InvalidDataException(path + ": proximityAggro.indoorRangePercent and outdoorRangePercent must be finite percents, 0 or more.");
            if (Loot == null || Loot.QualityVariancePercent is < 0 or > 100)
                throw new InvalidDataException(path + ": loot.qualityVariancePercent must be 0 to 100.");
            if (Loot.ContainerQualityBelowPercent is < 0 or > 100)
                throw new InvalidDataException(path + ": loot.containerQualityBelowPercent must be 0 to 100.");
            if (Loot.NeedGreedRollSeconds is < 5 or > 120)
                throw new InvalidDataException(path + ": loot.needGreedRollSeconds must be 5 to 120 (a corpse lasts 3 minutes).");
            if (!float.IsFinite(Loot.NeedGreedRange) || Loot.NeedGreedRange < 0)
                throw new InvalidDataException(path + ": loot.needGreedRange must be a finite distance, 0 or more.");
            if (SocialAggro == null
                || !float.IsFinite(SocialAggro.DefaultRadius) || SocialAggro.DefaultRadius < 0
                || !float.IsFinite(SocialAggro.NpcVsNpcDefaultRadius) || SocialAggro.NpcVsNpcDefaultRadius < 0
                || !float.IsFinite(SocialAggro.GuardDefaultRadius) || SocialAggro.GuardDefaultRadius < 0
                || !float.IsFinite(SocialAggro.DistrictDefaultRadius) || SocialAggro.DistrictDefaultRadius < 0
                || !float.IsFinite(SocialAggro.MaxRadius) || SocialAggro.MaxRadius < 0
                || SocialAggro.DefaultRadius >= Leash.ShortestRange
                || SocialAggro.NpcVsNpcDefaultRadius >= Leash.ShortestRange
                || SocialAggro.GuardDefaultRadius >= Leash.ShortestRange
                || SocialAggro.DistrictDefaultRadius >= Leash.ShortestRange
                || SocialAggro.MaxRadius >= Leash.ShortestRange)
                throw new InvalidDataException(path + ": socialAggro.defaultRadius, npcVsNpcDefaultRadius, guardDefaultRadius, districtDefaultRadius and maxRadius must be 0 up to below the "
                    + Leash.ShortestRange + " m leash range.");
            if (!float.IsFinite(SocialAggro.ThreatOnlyRadiusPercent) || SocialAggro.ThreatOnlyRadiusPercent < 0
                || SocialAggro.ThreatOnlyRadiusPercent > 100)
                throw new InvalidDataException(path + ": socialAggro.threatOnlyRadiusPercent must be 0 to 100.");
            if (!float.IsFinite(SocialAggro.ProximityRadiusPercent) || SocialAggro.ProximityRadiusPercent < 0
                || SocialAggro.ProximityRadiusPercent > 100)
                throw new InvalidDataException(path + ": socialAggro.proximityRadiusPercent must be 0 to 100.");
            if (!float.IsFinite(SocialAggro.TauntRadiusPercent) || SocialAggro.TauntRadiusPercent < 0
                || SocialAggro.TauntRadiusPercent > 100)
                throw new InvalidDataException(path + ": socialAggro.tauntRadiusPercent must be 0 to 100.");
            if (!float.IsFinite(SocialAggro.RadiusPercent) || SocialAggro.RadiusPercent < 0 || SocialAggro.RadiusPercent > 100)
                throw new InvalidDataException(path + ": socialAggro.radiusPercent must be 0 to 100.");
            if (SocialAggro.MaxHelpers < 0)
                throw new InvalidDataException(path + ": socialAggro.maxHelpers must be 0 (no limit) or more.");
            if (Pets == null || !float.IsFinite(Pets.OwnerThreatSharePercent) || Pets.OwnerThreatSharePercent < 0)
                throw new InvalidDataException(path + ": pets.ownerThreatSharePercent must be a finite, non-negative percent.");
            if (!float.IsFinite(Pets.OwnerAggroStayPercent) || Pets.OwnerAggroStayPercent < 0 || Pets.OwnerAggroStayPercent > 100)
                throw new InvalidDataException(path + ": pets.ownerAggroStayPercent must be 0 to 100.");
            if (!float.IsFinite(Pets.OwnerAggroFarRange) || Pets.OwnerAggroFarRange < 0)
                throw new InvalidDataException(path + ": pets.ownerAggroFarRange must be a finite number of meters, 0 or more.");
            if (!float.IsFinite(Pets.OwnerAggroFarChancePercent) || Pets.OwnerAggroFarChancePercent < 0
                || Pets.OwnerAggroFarChancePercent > 100)
                throw new InvalidDataException(path + ": pets.ownerAggroFarChancePercent must be 0 to 100.");
            if (Pets.OwnerAggroChance == null || !Pets.OwnerAggroChance.IsValid)
                throw new InvalidDataException(path + ": pets.ownerAggroChance ceilingPercent, scalePercent and perAggressiveness must be finite numbers.");
            if (!double.IsFinite(AggroIntervalSeconds) || AggroIntervalSeconds < 0)
                throw new InvalidDataException(path + ": aggroIntervalSeconds must be a finite number, 0 or more.");
            if (Threat == null || !Threat.IsValid)
                throw new InvalidDataException(path + ": threat.healThreatPercent must be a finite percent, 0 or more, and "
                    + "bossLowHealthPercent and bossSittingAggroPercent from 0 to 100.");
            if (Movement == null || !Movement.IsValid)
                throw new InvalidDataException(path + ": movement needs positive playfield ids, UDP ports of 0 (off) to 65535, "
                    + "lagCompensationMs from 0 to " + GameplayMovement.MaxLagCompensationMs + " and snapshotKbitPerSecond from "
                    + GameplayMovement.MinSnapshotKbitPerSecond + " to " + GameplayMovement.MaxSnapshotKbitPerSecond + ".");
            if (WorldClock == null || !WorldClock.TryGetEpoch(out _) || WorldClock.DayAtEpoch < 0
                || WorldClock.TimeOfDayAtEpochSeconds < 0 || WorldClock.TimeOfDayAtEpochSeconds >= Network.GameClock.SecondsPerDay)
                throw new InvalidDataException(path + ": worldClock needs an ISO 8601 epochUtc, dayAtEpoch 0 or more, and "
                    + "timeOfDayAtEpochSeconds from 0 up to below the " + Network.GameClock.SecondsPerDay + " s day.");
            if (NpcNanos == null || !NpcNanos.IsValid)
                throw new InvalidDataException(path + ": npcNanos needs finite, non-negative intervals with min <= max, "
                    + "idleCheckSeconds and supportRange above 0, healBelowPercent from 0 to 100, and a finite, non-negative "
                    + "idleBuffMinDurationSeconds.");
            if (Inventory == null || Inventory.OverflowCapacity < 1
                || Inventory.OverflowCapacity > ZoneEngine_New.Core.Inventory.PlayerInventory.OverflowCapacity)
                throw new InvalidDataException(path + ": inventory.overflowCapacity must be from 1 to "
                    + ZoneEngine_New.Core.Inventory.PlayerInventory.OverflowCapacity + " (the overflow window's slots).");
            if (Inventory.MaxCredits < 1)
                throw new InvalidDataException(path + ": inventory.maxCredits must be from 1 to " + int.MaxValue + ".");
            if (Events == null || Events.Halloween == null)
                throw new InvalidDataException(path + ": events and events.halloween must be objects.");
            if (Events.Seasons == null || Events.Seasons.Values.Any(season => season == null || !season.IsValid))
                throw new InvalidDataException(path + ": events.seasons need event names and an endUtc after startUtc.");
            if (Events.Seasons.Values.SelectMany(season => season.Events).GroupBy(name => name, StringComparer.Ordinal).Any(names => names.Count() > 1))
                throw new InvalidDataException(path + ": events.seasons: an event name belongs to one season only.");
            if (Events.GlobalBuff == null || !Events.GlobalBuff.IsValid)
                throw new InvalidDataException(path + ": events.globalBuff needs a nanoId of 0 (off) or more, and an endUtc after its startUtc.");
            if (Factions == null)
                throw new InvalidDataException(path + ": factions must be an object (or omitted).");
            Factions.Validate(path);
            if (MonsterAggDef == null || !MonsterAggDef.IsValid)
                throw new InvalidDataException(path + ": monsterAggDef needs perTarget and perLevel of 0 or more, min from "
                    + GameplayMonsterAggDef.SliderLowest + " up to max, max up to " + GameplayMonsterAggDef.SliderHighest
                    + ", and topTargetSettleSeconds of 0 or more.");
            if (MonsterAttack == null || !MonsterAttack.IsValid)
                throw new InvalidDataException(path + ": monsterAttack needs aggDefPerBoostPercent of 1 or more, maxBoostPercent from 0 to "
                    + GameplayMonsterAttack.MaxBoostPercentLimit + ", deflectPerGlancePercent of 1 or more, maxGlancePercent from 0 to 100, damageArCap of 0 (none) or more, and damageSoftCapSteps of rising damage above 0.");
            if (PlayerShops == null || !PlayerShops.IsValid)
                throw new InvalidDataException(path + ": playerShops needs rentCost 0 or more, rentPeriodDays from 1 to "
                    + GameplayPlayerShops.MaxRentPeriodDaysLimit + ", maxPrepaidPeriods from 1 to " + GameplayPlayerShops.MaxPrepaidPeriodsLimit
                    + ", rentWarningHours 0 or more, maxItems from 1 to " + GameplayPlayerShops.MaxItemsLimit + ", maxNameLength from 1 to "
                    + GameplayPlayerShops.MaxNameLengthLimit + ", salesHistory from 1 to " + GameplayPlayerShops.MaxSalesHistoryLimit
                    + " and marketTerminalItems of positive item ids.");
            if (Mail == null || !Mail.IsValid || Mail.Postage > Inventory.MaxCredits)
                throw new InvalidDataException(path + ": mail needs postage from 0 to inventory.maxCredits, maxLetters from 1 to "
                    + GameplayMail.MaxLettersLimit + ", maxSubjectLength from 1 to " + GameplayMail.MaxSubjectLengthLimit
                    + ", maxBodyLength from 1 to " + GameplayMail.MaxBodyLengthLimit + ", retentionDays from 1 to "
                    + GameplayMail.MaxRetentionDaysLimit + " and sendCooldownSeconds from 0 to 3600.");
            if (Cities == null || !Cities.IsValid)
                throw new InvalidDataException(path + ": cities.purchaseCostModifier and upkeepCostModifier must be finite multipliers from 0 to "
                    + GameplayCities.MaxModifier + ".");
        }
    }

    /// <summary>
    /// The cities section of Gameplay.json: multipliers on the org city prices in CityControllers.json and
    /// HouseTemplates.json. They apply when the city data loads, so the price the window shows, the bank check, the
    /// charge and the monthly bill all use the same scaled credits. 1 keeps the data's prices; 0 makes them free.
    /// </summary>
    public sealed class GameplayCities
    {
        public const double MaxModifier = 100;

        /// <summary>Multiplies a district's purchase cost.</summary>
        public double PurchaseCostModifier { get; init; } = 1;

        /// <summary>Multiplies the monthly upkeep: a district's own and every standing house's.</summary>
        public double UpkeepCostModifier { get; init; } = 1;

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsValid => IsModifier(PurchaseCostModifier) && IsModifier(UpkeepCostModifier);

        /// <summary>Whether both modifiers leave the data's prices as they are.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsIdentity => PurchaseCostModifier == 1 && UpkeepCostModifier == 1;

        public long Purchase(long cost) => Scale(cost, PurchaseCostModifier);

        public long Upkeep(long cost) => Scale(cost, UpkeepCostModifier);

        /// <summary>Whole credits, halves rounded up, never negative and never past <see cref="long.MaxValue"/>.</summary>
        static long Scale(long cost, double modifier)
        {
            if (cost <= 0)
                return 0;
            double scaled = Math.Round(cost * modifier, MidpointRounding.AwayFromZero);
            return scaled >= long.MaxValue ? long.MaxValue : (long)scaled;
        }

        static bool IsModifier(double value) => double.IsFinite(value) && value is >= 0 and <= MaxModifier;
    }

    /// <summary>
    /// The monsterAggDef section of Gameplay.json: a monster's agg/def slider (AggDef, stat 51) is set by its fight,
    /// not by its template: <see cref="PerTarget"/> for every live target on its hate list (players, their pets, other
    /// NPCs), plus <see cref="PerLevel"/> for every level the monster has over the target it is attacking (negative
    /// below it), held from <see cref="Min"/> to <see cref="Max"/>. Reimagine's live measurements across Rubi-Ka, the
    /// Shadowlands, aliens, bosses and low mobs (2026-12-10, anarchaeology.github.io/theory/mob-bar.html): 20 a target,
    /// 3 a level, 0 to 150; the template's stored AggDef plays no part while the mob fights. The level term counts only
    /// once the mob has held the same target for <see cref="TopTargetSettleSeconds"/> and never while a pet flicker has
    /// it on the pet's owner: during such flicker there is no clear top of the hate list. A mob with nobody left to
    /// fight is back on its template's slider. perTarget and perLevel both 0 turn the rule off.
    /// </summary>
    public sealed class GameplayMonsterAggDef
    {
        public const int SliderLowest = -100;

        public const int SliderHighest = 1000;

        /// <summary>AggDef for every live target on the hate list.</summary>
        public int PerTarget { get; init; } = 20;

        /// <summary>AggDef for every level the monster has over the target it is on; taken off for every level under it.</summary>
        public int PerLevel { get; init; } = 3;

        /// <summary>The lowest AggDef the fight value goes to.</summary>
        public int Min { get; init; }

        /// <summary>The highest AggDef the fight value goes to.</summary>
        public int Max { get; init; } = 150;

        /// <summary>
        /// How long the monster has to have held one target before the level term counts: a target swap drops the
        /// term until the new one has been held this long. 0 counts it at once.
        /// </summary>
        public double TopTargetSettleSeconds { get; init; } = 2;

        public bool IsValid => PerTarget >= 0 && PerLevel >= 0 && Min >= SliderLowest && Max <= SliderHighest && Min <= Max
            && double.IsFinite(TopTargetSettleSeconds) && TopTargetSettleSeconds >= 0;

        /// <summary>False with both steps 0: the template's slider stays.</summary>
        public bool Enabled => PerTarget > 0 || PerLevel > 0;

        /// <summary>
        /// The slider for <paramref name="targets"/> live targets and the monster's level over the one it is on,
        /// <paramref name="levelGap"/>; null with no settled target, dropping the level term.
        /// </summary>
        public int For(int targets, int? levelGap)
            => Math.Clamp(PerTarget * targets + (levelGap is int gap ? PerLevel * gap : 0), Min, Max);
    }

    /// <summary>
    /// The monsterAttack section of Gameplay.json: how a monster's weapon hits scale (Reimagine's live measurements,
    /// anarchaeology.github.io/theory/mob-damage.html, 18.4 mob weapon skills confirmed for 18.8.62). The monster's fight
    /// agg/def (<see cref="GameplayMonsterAggDef"/>) boosts its weapon skill: boost % = agg/def / <see
    /// cref="AggDefPerBoostPercent"/>, rounded down, held to 0..<see cref="MaxBoostPercent"/>; attack rating = weapon skill x
    /// (1 + boost % / 100), rounded down, plus Add All Off., which is not boosted. That rating rolls the hit; its damage
    /// multiplier (AR / 400 + 1) counts it only up to <see cref="DamageArCap"/>, or the held weapon's MBS when lower (The
    /// Beast and Anansi's hands hit as AR ~3950; an Add All Off. debuff does nothing to damage until the rating drops below
    /// it). A hit past the first of <see cref="DamageSoftCapSteps"/> counts half, past the next a quarter, and so on, as
    /// player Full Auto: 10000 and 13000, so 14000 after armour lands 11750. Only monsters that fight with a fight agg/def
    /// get the boost; pets keep their own slider and get none.
    /// </summary>
    public sealed class GameplayMonsterAttack
    {
        public const int MaxBoostPercentLimit = 100;

        /// <summary>Fight agg/def for every percent of weapon skill boost.</summary>
        public int AggDefPerBoostPercent { get; init; } = 8;

        /// <summary>The largest weapon skill boost, in percent.</summary>
        public int MaxBoostPercent { get; init; } = 18;

        /// <summary>The highest attack rating a monster's damage multiplier counts; 0: no cap past the weapon's MBS.</summary>
        public int DamageArCap { get; init; } = 3950;

        /// <summary>Damage past each step counts half as much as below it; empty: no soft cap.</summary>
        public int[] DamageSoftCapSteps { get; init; } = [10000, 13000];

        /// <summary>A player's Deflect (stat 145) for every percent of a monster's hits that glance for half damage.</summary>
        public int DeflectPerGlancePercent { get; init; } = 300;

        /// <summary>The largest share of a monster's hits that glance, in percent; 0: none do.</summary>
        public int MaxGlancePercent { get; init; } = 10;

        public bool IsValid => AggDefPerBoostPercent >= 1 && MaxBoostPercent is >= 0 and <= MaxBoostPercentLimit && DamageArCap >= 0
            && DeflectPerGlancePercent >= 1 && MaxGlancePercent is >= 0 and <= 100
            && DamageSoftCapSteps != null && StepsRise(DamageSoftCapSteps);

        /// <summary>The weapon skill boost in percent at fight agg/def <paramref name="aggDef"/>.</summary>
        public int BoostPercent(int aggDef) => Math.Clamp(aggDef / AggDefPerBoostPercent, 0, MaxBoostPercent);

        /// <summary>The percent of a monster's hits that glance off a player with <paramref name="deflect"/> Deflect.</summary>
        public double GlancePercent(int deflect) => Math.Clamp((double)deflect / DeflectPerGlancePercent, 0, MaxGlancePercent);

        static bool StepsRise(int[] steps)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                if (steps[i] <= 0 || (i > 0 && steps[i] <= steps[i - 1]))
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The factions section of Gameplay.json: Shadowlands kill faction, as retail's sided-mob info packets (0x70) and
    /// recorded kills show it. A monster carries each of its <see cref="Stats"/> with retail's sign: a negative value on
    /// every faction it belongs to and the same amount, positive, on each of those factions' opposing faction (Followers
    /// and Devoted, Operators and Conservers, The Unredeemed and The Redeemed); Guardian of Shadow positive only. A kill
    /// raises every standing the monster carries positive toward that value (<see cref="Gain"/>) and lowers every standing
    /// it carries negative (<see cref="Loss"/>), each on its own.
    /// </summary>
    public sealed class GameplayFactions
    {
        /// <summary>Faction with Omni-Armed Forces, the first of the client's faction standings.</summary>
        public const int FirstFactionStat = (int)CharacterStat.OTArmedForces;

        /// <summary>Faction with The Redeemed, the last of the client's faction standings.</summary>
        public const int LastFactionStat = (int)CharacterStat.ClanRedeemed;

        /// <summary>
        /// The faction stats a kill reads on the monster and moves on the player: Guardian of Shadow, Followers, Operators,
        /// The Unredeemed, Devoted, Conservers and The Redeemed. Empty turns kill faction off.
        /// </summary>
        public IReadOnlyList<int> Stats { get; init; } =
        [
            (int)CharacterStat.GOS,
            (int)CharacterStat.OTFollowers,
            (int)CharacterStat.OTOperator,
            (int)CharacterStat.OTUnredeemed,
            (int)CharacterStat.ClanDevoted,
            (int)CharacterStat.ClanConserver,
            (int)CharacterStat.ClanRedeemed,
        ];

        /// <summary>
        /// A gain is at most the distance from the standing to the monster's value divided by this, rounded down, so
        /// repeated kills stop at value - (divisor - 1): value - 9 at retail's 10.
        /// </summary>
        public int GainDistanceDivisor { get; init; } = 10;

        /// <summary>A gain is also at most this percent of the standing's size (rounded down), or <see cref="MinGain"/> when that is more.</summary>
        public double GainStandingPercent { get; init; } = 15;

        /// <summary>What a gain may always reach however small the standing (retail 5), unless the distance to the monster's value allows less.</summary>
        public int MinGain { get; init; } = 5;

        /// <summary>A loss is this percent of the standing's size (rounded down), or <see cref="MinLoss"/> when that is more.</summary>
        public double LossStandingPercent { get; init; } = 5;

        /// <summary>The smallest loss a kill takes (retail 5).</summary>
        public int MinLoss { get; init; } = 5;

        /// <summary>Lowest standing a kill loss takes a character to (the client's scale runs -50,000 to 50,000).</summary>
        public int MinStanding { get; init; } = -50000;

        /// <summary>Highest standing a kill gain takes a character to (the 50,000 cap).</summary>
        public int MaxStanding { get; init; } = 50000;

        /// <summary>
        /// A monster attacks on sight a player whose standing with any faction it belongs to (a stat it carries negative) is
        /// at or below this, unless it is gray to the player. -1001 is the top of the client's "Disliked by" range. A value
        /// below <see cref="MinStanding"/> turns it off.
        /// </summary>
        public int HostileAt { get; init; } = -1001;

        /// <summary>
        /// The standing that scales a player's Shadow Knowledge from every Shadowlands kill, by the player's side, whatever
        /// the monster's faction: Clan reads The Redeemed, Omni The Unredeemed, Neutral Guardian of Shadow.
        /// </summary>
        public GameplayShadowKnowledgeStandings ShadowKnowledgeStandings { get; init; } = new();

        /// <summary>
        /// Standing ranks, lowest first, named in the rank-change messages. Empty sends none. Shared by every standing.
        /// </summary>
        public IReadOnlyList<GameplayFactionRank> Ranks { get; init; } = [];

        internal static bool IsFactionStat(int stat) => stat >= FirstFactionStat && stat <= LastFactionStat;

        internal void Validate(string path)
        {
            if (GainDistanceDivisor < 1)
                throw new InvalidDataException(path + ": factions.gainDistanceDivisor must be 1 or more.");
            if (!double.IsFinite(GainStandingPercent) || GainStandingPercent < 0 || GainStandingPercent > 100)
                throw new InvalidDataException(path + ": factions.gainStandingPercent must be 0 to 100.");
            if (!double.IsFinite(LossStandingPercent) || LossStandingPercent < 0 || LossStandingPercent > 100)
                throw new InvalidDataException(path + ": factions.lossStandingPercent must be 0 to 100.");
            if (MinGain < 0 || MinLoss < 0)
                throw new InvalidDataException(path + ": factions.minGain and minLoss must be 0 or more.");
            if (MinStanding > 0 || MaxStanding < 0 || MinStanding >= MaxStanding)
                throw new InvalidDataException(path + ": factions.minStanding must be 0 or less and maxStanding 0 or more, min below max.");
            if (HostileAt >= 0)
                throw new InvalidDataException(path + ": factions.hostileAt must be below 0.");
            if (Stats == null)
                throw new InvalidDataException(path + ": factions.stats must be a list (it may be empty).");
            var seen = new HashSet<int>();
            foreach (int stat in Stats)
            {
                if (!IsFactionStat(stat))
                    throw new InvalidDataException(path + ": factions.stats must be faction stats (" + FirstFactionStat + " to " + LastFactionStat + ").");
                if (!seen.Add(stat))
                    throw new InvalidDataException(path + ": factions.stats has " + stat + " more than once.");
            }
            if (ShadowKnowledgeStandings == null)
                throw new InvalidDataException(path + ": factions.shadowKnowledgeStandings must be an object.");
            ShadowKnowledgeStandings.Validate(path);
            if (Ranks == null)
                throw new InvalidDataException(path + ": factions.ranks must be a list (it may be empty).");
            for (int i = 0; i < Ranks.Count; i++)
            {
                GameplayFactionRank rank = Ranks[i];
                if (rank == null || string.IsNullOrWhiteSpace(rank.Raised) || string.IsNullOrWhiteSpace(rank.Lowered)
                    || rank.Raised.Length > Helpers.ClientFeedback.MaxTextArgumentLength
                    || rank.Lowered.Length > Helpers.ClientFeedback.MaxTextArgumentLength)
                    throw new InvalidDataException(path + ": factions.ranks entries need raised and lowered text of 1 to "
                        + Helpers.ClientFeedback.MaxTextArgumentLength + " characters.");
                if (i > 0 && rank.Min <= Ranks[i - 1].Min)
                    throw new InvalidDataException(path + ": factions.ranks must be in rising min order without repeats.");
            }
        }
    }

    /// <summary>
    /// factions.shadowKnowledgeStandings: the faction stat whose standing scales each side's Shadow Knowledge. 0 for a side
    /// pays that side full SK. Any other side (GM, advisor) has none and is paid in full.
    /// </summary>
    public sealed class GameplayShadowKnowledgeStandings
    {
        /// <summary>Neutral (side 0): Faction with Guardian of Shadow.</summary>
        public int Neutral { get; init; } = (int)CharacterStat.GOS;

        /// <summary>Clan (side 1): Faction with The Redeemed.</summary>
        public int Clan { get; init; } = (int)CharacterStat.ClanRedeemed;

        /// <summary>Omni (side 2): Faction with The Unredeemed.</summary>
        public int Omni { get; init; } = (int)CharacterStat.OTUnredeemed;

        /// <summary>The standing stat for <paramref name="side"/>'s Shadow Knowledge; 0 for none.</summary>
        internal int ForSide(int side) => side switch
        {
            0 => Neutral,
            1 => Clan,
            2 => Omni,
            _ => 0,
        };

        internal void Validate(string path)
        {
            foreach (int stat in new[] { Neutral, Clan, Omni })
            {
                if (stat != 0 && !GameplayFactions.IsFactionStat(stat))
                    throw new InvalidDataException(path + ": factions.shadowKnowledgeStandings neutral, clan and omni must be 0 or faction stats ("
                        + GameplayFactions.FirstFactionStat + " to " + GameplayFactions.LastFactionStat + ").");
            }
        }
    }

    /// <summary>
    /// One factions.ranks entry: the standing from <see cref="Min"/> up to the next rank's. The client says "They now see
    /// you as {Raised} them!" on rising into it and "You are now a {Lowered} them!" on falling into it.
    /// </summary>
    public sealed class GameplayFactionRank
    {
        public int Min { get; init; }

        public string Raised { get; init; } = string.Empty;

        public string Lowered { get; init; } = string.Empty;
    }

    /// <summary>
    /// IP Reset Points granted when a character reaches a title level (<see cref="TitleLevels"/>) or an alien level
    /// (<see cref="AlienLevels"/>). Each milestone pays once, on the way up; a level set lower takes nothing back.
    /// </summary>
    public sealed class GameplayResetPoints
    {
        /// <summary>Title level → reset points granted on reaching it.</summary>
        public Dictionary<int, int> TitleLevels { get; init; } = new();

        /// <summary>Alien level → reset points granted on reaching it.</summary>
        public Dictionary<int, int> AlienLevels { get; init; } = new();

        /// <summary>Points for every milestone in (<paramref name="from"/>, <paramref name="to"/>].</summary>
        public static int Between(Dictionary<int, int> milestones, int from, int to)
        {
            int points = 0;
            foreach (KeyValuePair<int, int> milestone in milestones)
            {
                if (milestone.Key > from && milestone.Key <= to)
                    points += milestone.Value;
            }

            return points;
        }
    }

    public sealed class GameplayEvents
    {
        public GameplayHalloween Halloween { get; init; } = new();

        /// <summary>
        /// Seasonal spawns by season ("christmas"): the Spawns.json event names each season switches. The points stay in
        /// GameData the whole year with their events inactive; while the season runs they spawn, otherwise they do not,
        /// whatever their own Active says. A name no season lists keeps following its own Active.
        /// </summary>
        public Dictionary<string, GameplaySeason> Seasons { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>A buff every player gets on entering the world while the event runs.</summary>
        public GameplayGlobalBuff GlobalBuff { get; init; } = new();
    }

    /// <summary>
    /// events.globalBuff: while <see cref="IsActive"/>, every player logging in, zoning or reconnecting who does not
    /// already hold <see cref="NanoId"/> gets it, landed as a GM's .give buff lands (no cast). The buff runs its own
    /// duration and is given again on the next entry once it is gone. Start and end are optional UTC times
    /// ("2027-01-01T00:00:00Z"): no start runs it from startup, no end runs it until the config changes.
    /// </summary>
    public sealed class GameplayGlobalBuff
    {
        /// <summary>The buff nano; 0 turns the event off.</summary>
        public int NanoId { get; init; }

        /// <summary>When players start getting the buff (UTC). Null: from startup.</summary>
        public DateTime? StartUtc { get; init; }

        /// <summary>When players stop getting the buff (UTC). Null: never. Buffs already given run out on their own.</summary>
        public DateTime? EndUtc { get; init; }

        public bool IsActive(DateTime nowUtc)
            => NanoId > 0
                && (StartUtc is not DateTime start || nowUtc >= AsUtc(start))
                && (EndUtc is not DateTime end || nowUtc < AsUtc(end));

        internal bool IsValid
            => NanoId >= 0 && !(StartUtc is DateTime start && EndUtc is DateTime end && AsUtc(end) <= AsUtc(start));

        /// <summary>A time written with an offset reads as local; one with Z or no zone is taken as UTC.</summary>
        internal static DateTime AsUtc(DateTime time) => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time;
    }

    /// <summary>
    /// One season of events.seasons: enabled, and optionally between two UTC times ("2026-12-22T00:00:00Z"). Read as a
    /// playfield loads or its spawns are reloaded, so a playfield already running changes over at its next load.
    /// </summary>
    public sealed class GameplaySeason
    {
        public bool Enabled { get; init; }

        /// <summary>When the season starts (UTC). Null: as soon as it is enabled.</summary>
        public DateTime? StartUtc { get; init; }

        /// <summary>When it ends (UTC). Null: never.</summary>
        public DateTime? EndUtc { get; init; }

        /// <summary>The Spawns.json event names it switches ("christmas_all", "christmas_decor"), exactly as written there.</summary>
        public IReadOnlyList<string> Events { get; init; } = [];

        public bool IsActive(DateTime nowUtc)
            => Enabled
                && (StartUtc is not DateTime start || nowUtc >= GameplayGlobalBuff.AsUtc(start))
                && (EndUtc is not DateTime end || nowUtc < GameplayGlobalBuff.AsUtc(end));

        internal bool IsValid
            => Events != null && Events.All(name => !string.IsNullOrWhiteSpace(name))
                && !(StartUtc is DateTime start && EndUtc is DateTime end
                    && GameplayGlobalBuff.AsUtc(end) <= GameplayGlobalBuff.AsUtc(start));
    }

    public sealed class GameplayHalloween
    {
        public bool Enabled { get; init; }
    }

    /// <summary>
    /// The npcNanos section of Gameplay.json: the pace of an NPC's own nano casting (<see cref="Ai.NpcNanoCaster"/>).
    /// In a fight an NPC casts hostile nanos and pet summons first, then heals; buffs wait for the fight to end unless
    /// <see cref="BuffInCombat"/> allows them. Each cast is followed by a random wait in the matching interval, and a
    /// look that found nothing to cast waits <see cref="IdleCheckSeconds"/>.
    /// </summary>
    public sealed class GameplayNpcNanos
    {
        internal static readonly GameplayNpcNanos Default = new();

        /// <summary>Wait after a hostile nano, heal or summon before the next look.</summary>
        public double MinCastIntervalSeconds { get; init; } = 10;

        public double MaxCastIntervalSeconds { get; init; } = 20;

        /// <summary>Wait after a buff before the next look: idle NPCs buffing themselves and their neighbours.</summary>
        public double MinBuffIntervalSeconds { get; init; } = 20;

        public double MaxBuffIntervalSeconds { get; init; } = 40;

        /// <summary>Wait after a look that found nothing to cast.</summary>
        public double IdleCheckSeconds { get; init; } = 3;

        /// <summary>Buffs may also be cast during a fight, after the hostile nanos and heals.</summary>
        public bool BuffInCombat { get; init; }

        /// <summary>Friendly nanos reach NPCs this close, in meters, when the nano has no AttackRange.</summary>
        public double SupportRange { get; init; } = 20;

        /// <summary>Heals only go on characters under this health percent (a pet heals its own all the way to full).</summary>
        public int HealBelowPercent { get; init; } = 75;

        /// <summary>
        /// Out of a fight an NPC casts only buffs that last at least this many seconds (a buff it casts through a CastNano
        /// child counts at the child's duration; one that runs until removed always qualifies). A shorter buff, such as
        /// Challenger to Titan's 51 s, waits for a fight and is cast there as <see cref="BuffInCombat"/> allows; recast
        /// idle, it emptied the NPC's nano pool before a player arrived (team request #150). 0 casts every buff idle.
        /// </summary>
        public double IdleBuffMinDurationSeconds { get; init; }

        internal bool IsValid
            => IsInterval(MinCastIntervalSeconds, MaxCastIntervalSeconds)
                && IsInterval(MinBuffIntervalSeconds, MaxBuffIntervalSeconds)
                && double.IsFinite(IdleCheckSeconds) && IdleCheckSeconds > 0
                && double.IsFinite(SupportRange) && SupportRange > 0
                && HealBelowPercent is >= 0 and <= 100
                && double.IsFinite(IdleBuffMinDurationSeconds) && IdleBuffMinDurationSeconds >= 0;

        static bool IsInterval(double min, double max)
            => double.IsFinite(min) && double.IsFinite(max) && min >= 0 && max >= min;
    }

    /// <summary>
    /// The inventory section of Gameplay.json. An item given or returned to a player whose inventory is full goes to the
    /// overflow window, which is saved with the character. It holds at most <see cref="OverflowCapacity"/> items: one
    /// more removes the oldest. From overflow a player can only delete an item or move it into the inventory.
    /// </summary>
    public sealed class GameplayInventory
    {
        /// <summary>Retail's overflow window: 20 slots (its InventoryUpdate, capture 2026-10-18T20:05:29Z).</summary>
        public const int DefaultOverflowCapacity = 20;

        /// <summary>Most items the overflow window keeps; a new one past this deletes the oldest.</summary>
        public int OverflowCapacity { get; init; } = DefaultOverflowCapacity;

        /// <summary>
        /// Most credits a character may hold; nothing takes one past it. Above 1,000,000,000 the client's credits
        /// window stops updating (it ignores larger values), but the server keeps the real amount.
        /// </summary>
        public int MaxCredits { get; init; } = ZoneEngine_New.Core.Characters.CashLimit.Default;
    }

    /// <summary>
    /// The worldClock section of Gameplay.json: the one Rubi-Ka clock every player is sent (GameTime). The client runs
    /// a 27-hour day at 15 game seconds per real second from what it is sent, so these only fix where that clock stood
    /// at <see cref="EpochUtc"/>; the server time the same message carries is real UTC seconds.
    /// </summary>
    public sealed class GameplayWorldClock
    {
        /// <summary>When the clock read <see cref="DayAtEpoch"/> and <see cref="TimeOfDayAtEpochSeconds"/>, ISO 8601 UTC.</summary>
        public string EpochUtc { get; init; } = "2026-01-01T00:00:00Z";

        /// <summary>Day number at the epoch (GameTime_t::GetCurrentDay).</summary>
        public int DayAtEpoch { get; init; } = 185408;

        /// <summary>Time of day at the epoch in game seconds of the 97200 s day (30024 is 08:20:24, dawn).</summary>
        public int TimeOfDayAtEpochSeconds { get; init; } = 30024;

        public bool TryGetEpoch(out DateTime epochUtc)
            => DateTime.TryParse(EpochUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out epochUtc);
    }

    /// <summary>
    /// The pets section of Gameplay.json. A pet that fights for a player is not a free shield: the NPCs it fights also
    /// hold its owner responsible, so an owner whose pet dies, is dismissed or is somewhere the NPC cannot reach is the
    /// NPC's next target instead of the NPC walking home unharmed.
    /// </summary>
    public sealed class GameplayPets
    {
        /// <summary>
        /// Percent of every threat a player's pet earns (damage, taunts, hostile nanos) that its owner earns as well. The
        /// pet keeps the full amount. 0 (the default) leaves the owner with only the minimum entry from <see
        /// cref="OwnerAlwaysOnHateList"/> plus their own acts: the owner's share of the hits comes from the <see
        /// cref="OwnerAggroChance"/> flicker, and a share on top would lift the owner above the pet and skip that roll.
        /// </summary>
        public float OwnerThreatSharePercent { get; init; } = 0f;

        /// <summary>
        /// The owner goes on the NPC's hate list the moment their pet first draws its threat, at least at the proximity
        /// minimum, even with a 0 share. Without this an NPC whose pet target is gone has nobody left and resets.
        /// </summary>
        public bool OwnerAlwaysOnHateList { get; init; } = true;

        /// <summary>
        /// The owner of the pet an NPC is fighting is engageable out to the leash range, like the pet itself, instead
        /// of the shorter range a bystander must be within. An owner standing back behind their pet is in the fight.
        /// </summary>
        public bool OwnerSharesPetEngageRange { get; init; } = true;

        /// <summary>
        /// Aggro flicker off a player's pet. On each aggro decision (<see cref="GameplaySettings.AggroIntervalSeconds"/>)
        /// where the pet is the NPC's top threat, the NPC rolls this chance to attack the next highest threat on its
        /// hate list instead: the owner, or whoever has more threat than the owner (it switches only to one it can
        /// see). The pet's Aggressiveness (pet trimmers) lowers the chance. Anyone above the pet on the hate list is
        /// simply the NPC's target, with no roll.
        /// </summary>
        public GameplayPetOwnerAggroChance OwnerAggroChance { get; init; } = new();

        /// <summary>
        /// Meters from the NPC beyond which the one a pet flicker would turn it on gets only <see
        /// cref="OwnerAggroFarChancePercent"/> of the <see cref="OwnerAggroChance"/> roll. Live flicker data was taken at
        /// 10-20 m; standing further back roughly halved it.
        /// </summary>
        public float OwnerAggroFarRange { get; init; } = 20f;

        /// <summary>
        /// Percent of the <see cref="OwnerAggroChance"/> roll kept for one beyond <see cref="OwnerAggroFarRange"/>. 100
        /// ignores range; 50 halves the flicker chance at range.
        /// </summary>
        public float OwnerAggroFarChancePercent { get; init; } = 50f;

        /// <summary>
        /// How long a flicker lasts. An NPC the flicker turned on the owner holds them for one aggro decision (one
        /// swing); at the next decision it stays on the owner with a chance of this percent times the owner's threat as
        /// a fraction of the pet's (an owner at a quarter of the pet's threat: a quarter of this), otherwise it goes back
        /// to the pet without a new flicker roll. An owner who stands back gets one swing and loses the NPC again; one
        /// nuking hard keeps it. 0 always sends it back after one decision; the flicker roll itself is unchanged.
        /// </summary>
        public float OwnerAggroStayPercent { get; init; } = 100f;
    }

    /// <summary>
    /// The threat section of Gameplay.json. Damage is threat point for point (NpcCharacter.OnDamaged); these are the
    /// other live rules: healing threat, a boss locked on a nearly dead player, a boss turning on a
    /// player sitting in front of it, and an NPC that cannot move fighting whoever it can reach.
    /// </summary>
    public sealed class GameplayThreat
    {
        /// <summary>
        /// Percent of the health a heal actually restored (no overheal) the healer earns as threat on every NPC that has
        /// the healed one on its hate list. 50 is live: 2 points of healing make 1 point of threat. 0 turns it off.
        /// </summary>
        public float HealThreatPercent { get; init; } = 50f;

        /// <summary>
        /// A player on a boss's hate list below this percent of MaxHealth, inside the boss's attack range and line of
        /// sight, holds the boss's aggro until healed back to it (or out of reach or sight). Several such players: the
        /// highest threat of them. 0 turns it off.
        /// </summary>
        public float BossLowHealthPercent { get; init; } = 15f;

        /// <summary>
        /// Percent chance, rolled on each aggro decision (<see cref="GameplaySettings.AggroIntervalSeconds"/>), that a
        /// boss turns on a player on its hate list sitting inside its attack range and line of sight, until the next
        /// decision. NOTE: the percent is a stand-in; live gave only "a % chance every 2 s". 0 turns it off.
        /// </summary>
        public double BossSittingAggroPercent { get; init; } = 25;

        /// <summary>
        /// A rooted NPC, or one that cannot move at all (NoMove), fights the highest threat it can hit from where it
        /// stands (attack range and line of sight), at once rather than on the next aggro decision. With nobody in reach
        /// it keeps its target. False leaves it on the plain top threat.
        /// </summary>
        public bool ImmobileFightsInReach { get; init; } = true;

        public bool IsValid
            => float.IsFinite(HealThreatPercent) && HealThreatPercent >= 0
               && float.IsFinite(BossLowHealthPercent) && BossLowHealthPercent is >= 0 and <= 100
               && double.IsFinite(BossSittingAggroPercent) && BossSittingAggroPercent is >= 0 and <= 100;
    }

    /// <summary>
    /// The pets.ownerAggroChance section of Gameplay.json: percent chance = ceilingPercent - scalePercent *
    /// exp(perAggressiveness * pet Aggressiveness), held to 0-100. The defaults are the fit to live measurements: about
    /// 50% for an untrimmed pet, about 15% at Aggressiveness 90, none from about 114. A scalePercent of 0 with a
    /// ceilingPercent of 0 turns the flicker off.
    /// </summary>
    public sealed class GameplayPetOwnerAggroChance
    {
        public double CeilingPercent { get; init; } = 79.181;

        public double ScalePercent { get; init; } = 28.683;

        public double PerAggressiveness { get; init; } = 0.0088877;

        public bool IsValid
            => double.IsFinite(CeilingPercent) && double.IsFinite(ScalePercent) && double.IsFinite(PerAggressiveness);

        /// <summary>The chance, 0 to 100, that the NPC attacks the owner instead of a pet with this Aggressiveness.</summary>
        public double PercentFor(int aggressiveness)
        {
            double percent = CeilingPercent - ScalePercent * Math.Exp(PerAggressiveness * aggressiveness);
            return double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
        }
    }

    /// <summary>
    /// The socialAggro section of Gameplay.json. When an NPC gains a new attacker (hit, or proximity aggro), nearby NPCs
    /// on the same Side join the fight against that attacker. How far each helper comes is its own spawn point's
    /// AssistanceRadius (GameData Playfields/{id}/Spawns.json); 0 there means it never assists. Pets, non-attackable,
    /// evading and pacified NPCs never join.
    /// </summary>
    /// <summary>Unprovoked (proximity) aggro limits.</summary>
    public sealed class GameplayProximityAggro
    {
        /// <summary>
        /// An NPC only aggroes a player it can walk to within this many times its aggro range: one under a bridge sees
        /// the player overhead, but the way up is far longer than that, so it stays put. 0 turns the check off. Fights
        /// already started (attacks, calls for help) chase as before.
        /// </summary>
        public float MaxWalkFactor { get; init; } = 2f;

        /// <summary>Percent of an NPC's ProximityRangeIndoors used as its aggro range on an indoor playfield. 100 leaves it as it is.</summary>
        public float IndoorRangePercent { get; init; } = 100f;

        /// <summary>Percent of an NPC's ProximityRangeOutdoors used as its aggro range on an outdoor playfield. 100 leaves it as it is.</summary>
        public float OutdoorRangePercent { get; init; } = 100f;
    }

    /// <summary>
    /// The leash section of Gameplay.json: how far (metres) an NPC may be from its home point before it drops the
    /// fight and walks back. The target it is already chasing stays engageable out to the same range.
    /// </summary>
    public sealed class GameplayLeash
    {
        /// <summary>Settings used where a playfield has no Gameplay.json service (tests, tools).</summary>
        public static readonly GameplayLeash Default = new();

        /// <summary>Leash on an indoor playfield (and one with no metadata).</summary>
        public float IndoorRange { get; init; } = 70f;

        /// <summary>Leash on an outdoor playfield.</summary>
        public float OutdoorRange { get; init; } = 200f;

        /// <summary>
        /// Seconds an NPC keeps after an enemy it can no longer see. Past this it gives up on that enemy, and with
        /// nobody else to fight it leashes home, however short the walk to the enemy still is: a player who ran off
        /// through corridors is not chased through the rest of the dungeon. 0 turns it off.
        /// </summary>
        public float OutOfSightSeconds { get; init; } = 10f;

        /// <summary>
        /// An unseen enemy this close (metres, edge to edge) still counts as seen: one ducked behind a pillar next to
        /// the NPC is found, not given up on.
        /// </summary>
        public float OutOfSightCloseRange { get; init; } = 10f;

        /// <summary>The shorter leash: wander and social-aggro radii must stay inside it on every playfield.</summary>
        public float ShortestRange => Math.Min(IndoorRange, OutdoorRange);

        public float RangeFor(bool indoor) => indoor ? IndoorRange : OutdoorRange;
    }

    public sealed class GameplaySocialAggro
    {
        /// <summary>Off: no NPC answers a call for help.</summary>
        public bool Enabled { get; init; } = true;

        /// <summary>
        /// How far a call for help carries from an attacked NPC whose spawn point has none (AssistanceRadius 0) or that
        /// has no spawn point (summoned, GM spawn). 0 keeps those from calling for help.
        /// </summary>
        public float DefaultRadius { get; init; }

        /// <summary>
        /// Cap on a spawn point's AssistanceRadius (the data reaches 200). Every call radius is meters from the caller's
        /// centre to the helper's: a big body does not carry a call further than a small one.
        /// </summary>
        public float MaxRadius { get; init; } = 30f;

        /// <summary>
        /// Call radius against an NPC attacker (not a player's pet) for an NPC whose spawn point has none: NPC-versus-NPC
        /// fights (a hated family, a guard defending) pull in the victim's kind even where the spawn data gives no radius.
        /// 0 falls back to defaultRadius.
        /// </summary>
        public float NpcVsNpcDefaultRadius { get; init; }

        /// <summary>
        /// Call radius between guards of one side, whatever the attacker (a player of their own side included), when
        /// the attacked guard's spawn point gives none. Guard spawns mostly carry AssistanceRadius 0, and a player
        /// attacker otherwise falls to <see cref="DefaultRadius"/>. 0 falls back to the other defaults.
        /// </summary>
        public float GuardDefaultRadius { get; init; }

        /// <summary>
        /// Call radius for an NPC spawned from a playfield's Districts.json (a district camp: the Rhinoman Village in
        /// Varmint Woods). District data carries no AssistanceRadius, so without this every district NPC calls with
        /// <see cref="DefaultRadius"/>. Who answers is still filtered as for any call (Social or aggressive, same side
        /// and clan, line of sight). 0 falls back to the other defaults. Team request 147.
        /// </summary>
        public float DistrictDefaultRadius { get; init; }

        /// <summary>
        /// How far the call of an attacked NPC with <paramref name="assistanceRadius"/> from its spawn point reaches;
        /// <paramref name="npcAttacker"/> when the enemy is an NPC that is not a player's pet, <paramref name="guards"/>
        /// when a guard is answering a guard, <paramref name="district"/> when the caller spawned from Districts.json.
        /// </summary>
        public float RadiusFor(int assistanceRadius, bool npcAttacker = false, bool guards = false, SocialCall call = SocialCall.Damage,
            bool district = false)
        {
            float fallback = guards && GuardDefaultRadius > 0 ? GuardDefaultRadius
                : district && DistrictDefaultRadius > 0 ? DistrictDefaultRadius
                : npcAttacker && NpcVsNpcDefaultRadius > 0 ? NpcVsNpcDefaultRadius
                : DefaultRadius;
            float radius = Math.Min(assistanceRadius > 0 ? assistanceRadius : fallback, MaxRadius) * RadiusPercent / 100f;
            // Guards answering a guard are one force: a taunt on one still brings the rest at the full radius.
            return guards ? radius : radius * CallPercent(call) / 100f;
        }

        /// <summary>
        /// Percent of the call radius that <paramref name="call"/> carries. Damage, the loudest act, calls the whole
        /// radius; every other act a share of it.
        /// </summary>
        public float CallPercent(SocialCall call) => call switch
        {
            SocialCall.Proximity => ProximityRadiusPercent,
            SocialCall.Threat => ThreatOnlyRadiusPercent,
            SocialCall.Taunt => TauntRadiusPercent,
            _ => 100f
        };

        /// <summary>
        /// Percent of the call radius when the attacker's first threat was not damage (a debuff, a hostile nano that did
        /// no damage, a heal on someone the NPC fights). The attacker's first taunt or damage afterwards calls again at
        /// its own radius. Guards answering a guard always come from the full radius. 100 leaves it as it is.
        /// </summary>
        public float ThreatOnlyRadiusPercent { get; init; } = 100f;

        /// <summary>
        /// Percent of the call radius when the NPC noticed the player on its own (proximity aggro, a face pull). Below
        /// tauntRadiusPercent makes walking up to a mob and backing off the quiet pull: the player's first damage calls
        /// the whole radius from wherever the mob then stands. 100 leaves it as it is.
        /// </summary>
        public float ProximityRadiusPercent { get; init; } = 100f;

        /// <summary>
        /// Percent of the call radius for a taunt (TauntNpc: an Aggression Enhancer, a taunt nano), called at once from
        /// where the taunted mob stands, before it runs to the taunter: a taunt from range does not leave the pack
        /// behind. 100 leaves it as loud as a hit.
        /// </summary>
        public float TauntRadiusPercent { get; init; } = 100f;

        /// <summary>
        /// Percent of every call radius (spawn AssistanceRadius and the defaults alike, guards included), applied after
        /// the maxRadius cap and before threatOnlyRadiusPercent. 100 leaves it as it is.
        /// </summary>
        public float RadiusPercent { get; init; } = 100f;

        /// <summary>The farthest any helper can come: how far a call for help has to look.</summary>
        public float SearchRadius => Math.Max(Math.Max(Math.Max(DefaultRadius, NpcVsNpcDefaultRadius), GuardDefaultRadius), MaxRadius)
            * RadiusPercent / 100f;

        /// <summary>
        /// Helpers must share the NPC's Clan (5), its kind of creature, as well as its Side. Guards answering a guard are
        /// one force whatever their kind, so this does not hold them back.
        /// </summary>
        public bool SameClanOnly { get; init; } = true;

        /// <summary>Helpers must have line of sight to the NPC under attack.</summary>
        public bool RequireLineOfSight { get; init; } = true;

        /// <summary>Most NPCs one call brings in, nearest first. 0 means no limit.</summary>
        public int MaxHelpers { get; init; }

        /// <summary>A helper calls for help in turn. Off keeps one pull from spreading across a whole area.</summary>
        public bool Chain { get; init; }
    }

    /// <summary>
    /// The kind of act an attacker did to an NPC: how far that NPC's call for help carries (Gameplay.json socialAggro,
    /// <see cref="GameplaySocialAggro.CallPercent"/>). An act with a wider share than any before it calls again at its
    /// own radius; a narrower one never calls again.
    /// </summary>
    public enum SocialCall
    {
        /// <summary>The NPC noticed the player on its own (proximity aggro): socialAggro.proximityRadiusPercent.</summary>
        Proximity,

        /// <summary>Threat without damage (a debuff, a hostile nano, a heal): socialAggro.threatOnlyRadiusPercent.</summary>
        Threat,

        /// <summary>A taunt (TauntNpc): socialAggro.tauntRadiusPercent.</summary>
        Taunt,

        /// <summary>Damage: the full radius.</summary>
        Damage
    }

    /// <summary>
    /// The pvp section of Gameplay.json: a player's attack on a player, its own included (self damage counts). 100 leaves
    /// a value of the first three as it is. A pet is no player: its hits on a player follow monsterAttack.
    /// </summary>
    public sealed class GameplayPvp
    {
        /// <summary>Percent of its rolled amount that a player's damage to a player deals.</summary>
        public double DamagePercent { get; init; } = 100;

        /// <summary>Percent of a player's critical chance (CriticalIncrease) that applies against a player.</summary>
        public double CritChancePercent { get; init; } = 100;

        /// <summary>
        /// Most of the target's max health one player-on-player hit can take, in percent, after
        /// <see cref="DamagePercent"/>. 100 is no cap.
        /// </summary>
        public double MaxHitPercent { get; init; } = 100;

        /// <summary>
        /// A player's Deflect (stat 145) for every percent of another player's weapon hits that glance for half damage. The
        /// monsterAttack number reused: no live measurement of it between players.
        /// </summary>
        public int DeflectPerGlancePercent { get; init; } = 300;

        /// <summary>The largest share of a player's weapon hits on a player that glance, in percent; 0: none do.</summary>
        public int MaxGlancePercent { get; init; } = 10;

        /// <summary>
        /// The nano a player gets for starting a fight with, or aiming a hostile action at, a player (214879, the PvP
        /// flag). Landed only while the player does not already have it running. 0 turns it off.
        /// </summary>
        public int AttackerFlagNano { get; init; }

        static bool IsPvp(Entities.Character? source, Entities.Character target)
            => source is Entities.Player && target is Entities.Player;

        /// <summary>
        /// <paramref name="damage"/> as <paramref name="source"/> deals it to <paramref name="target"/>: in PvP scaled by
        /// <see cref="DamagePercent"/> (rounded half up, never below 1 while there was any). The hit cap is
        /// <see cref="CapHit"/>, applied to what gets past the target's absorb layers.
        /// </summary>
        public int ScaleDamage(Entities.Character? source, Entities.Character target, int damage)
        {
            if (damage <= 0 || !IsPvp(source, target))
                return damage;
            if (DamagePercent == 0)
                return 0;

            return DamagePercent == 100
                ? damage
                : (int)Math.Clamp(Math.Round(damage * DamagePercent / 100, MidpointRounding.AwayFromZero), 1, int.MaxValue);
        }

        /// <summary>
        /// <paramref name="damage"/> held to <see cref="MaxHitPercent"/> of the target's max health, in PvP. Applied to what
        /// reaches health after the absorb layers, never to the layers: a layer takes the full hit, so a low max health
        /// does not shrink what a shield has to take (retail moved the cap behind the absorbs for that reason).
        /// </summary>
        public int CapHit(Entities.Character? source, Entities.Character target, int damage)
        {
            if (damage <= 0 || MaxHitPercent >= 100 || !IsPvp(source, target))
                return damage;

            int maxHealth = target.Stats.GetOrZero(CharacterStat.MaxHealth);
            if (maxHealth <= 0)
                return damage;

            int cap = (int)Math.Max(1, Math.Round(maxHealth * MaxHitPercent / 100, MidpointRounding.AwayFromZero));
            return Math.Min(damage, cap);
        }

        /// <summary>The percent chance to crit, <paramref name="critChance"/>, scaled in PvP.</summary>
        public double ScaleCritChance(Entities.Character source, Entities.Character target, double critChance)
            => IsPvp(source, target) ? critChance * CritChancePercent / 100 : critChance;

        /// <summary>The percent of a player's hits that glance off a player with <paramref name="deflect"/> Deflect.</summary>
        public double GlancePercent(int deflect) => Math.Clamp((double)deflect / DeflectPerGlancePercent, 0, MaxGlancePercent);
    }

    /// <summary>The wander section of Gameplay.json.</summary>
    public sealed class GameplayWander
    {
        /// <summary>Meters around the district spawn point an NPC is scattered and wanders within. 0 turns wandering off.</summary>
        public float Radius { get; init; } = 50f;

        /// <summary>Shortest time an NPC stands still between strolls.</summary>
        public double MinPauseSeconds { get; init; } = 5;

        /// <summary>Longest time an NPC stands still between strolls.</summary>
        public double MaxPauseSeconds { get; init; } = 20;
    }

    /// <summary>The xp section of Gameplay.json.</summary>
    public sealed class GameplayXp
    {
        /// <summary>
        /// Multiplier on every regular XP grant (kill, quest, tradeskill, daily and mission rewards), before the side bonus
        /// and the per-grant caps. 1.0 leaves XP unchanged. Alien XP is not affected.
        /// </summary>
        public double GlobalModifier { get; init; } = 1.0;

        /// <summary>
        /// Extra multiplier, on top of <see cref="GlobalModifier"/>, for regular XP earned on a Shadowlands playfield
        /// (ExpansionPlayfield 1, <see cref="Entities.PlayfieldEntryFlags"/>). 1.0 leaves it unchanged.
        /// </summary>
        public double ShadowlandsModifier { get; init; } = 1.0;

        /// <summary>The regular XP multiplier on a playfield that is (or is not) in the Shadowlands.</summary>
        public double RateMultiplier(bool shadowlands) => GlobalModifier * (shadowlands ? ShadowlandsModifier : 1.0);

        /// <summary>
        /// Fraction of the regular kill XP an alien (NPCFamily 220) is worth: it scales the kill's pool (the level's
        /// KillAward plus the alien's XP stat) before it is shared. Alien XP is not affected. 1.0 leaves it unchanged; 0
        /// makes aliens worth no regular XP at all, the grey 1 XP included.
        /// </summary>
        public double AlienRegularXpModifier { get; init; } = 1.0;

        /// <summary>Flat Side XP bonus for every player's regular kill and quest XP. 0 disables it.</summary>
        public double SideBonusPercent { get; init; }

        /// <summary>
        /// Percent of the victim's KillAward removed when the victim is a full grey range (the recipient's Xp.json
        /// XPKillRange) below the recipient, and added when it is that far above; in between it scales linearly, and
        /// past the range above it stays capped. 30 pays 70% just before grey and at most 130% (formula by Spinnerite).
        /// </summary>
        public double KillPercentAtGreyRange { get; init; } = 30;

        /// <summary>
        /// Least alien XP each recipient gets from an alien that is not grey to them (grey: more than the recipient's
        /// Xp.json XPKillRange below them, as for regular XP), solo or as a team member's cut. The solo formula reaches
        /// 0 at about 1.5x the alien's level, well inside the levels the client still shows green.
        /// </summary>
        public int AlienMinimumXp { get; init; } = 150;

        /// <summary>
        /// Playfield id (or the resource a team copy or proxy instance copies) to the percent of the solo alien XP an alien
        /// killed there is worth (team request #141: Sector 10, 4374, pays 120). It scales the solo formula before the
        /// damage share and the team split; <see cref="AlienMinimumXp"/>, the XP modifier and the per-grant cap apply after
        /// it, as everywhere. A playfield not listed pays 100.
        /// </summary>
        public Dictionary<int, double> AlienPlayfieldPercent { get; init; } = new();

        /// <summary>
        /// The <see cref="AlienPlayfieldPercent"/> of a kill on the playfield <paramref name="playfieldId"/> that copies
        /// <paramref name="resourceId"/> (the same id for an ordinary playfield): the instance's own entry first, else its
        /// resource's, else 100.
        /// </summary>
        public double AlienPercentFor(int playfieldId, int resourceId)
        {
            if (AlienPlayfieldPercent.TryGetValue(playfieldId, out double percent)
                || AlienPlayfieldPercent.TryGetValue(resourceId, out percent))
                return percent;
            return 100;
        }

        /// <summary>
        /// NPCFamily (455) values whose kills give no XP at all, not even the grey 1 XP. Family 0 is the guards and
        /// civilians (Newland Militia Guard and some 78 other templates). An NPC with no NPCFamily stat is not family 0.
        /// </summary>
        public int[] NoKillXpNpcFamilies { get; init; } = [0];

        /// <summary>
        /// The death XP loss grace level: characters below it lose no XP when they die (live's insurance terminal says
        /// you are "always" saved there). 0 turns the grace off.
        /// </summary>
        public int DeathXpLossGraceLevel { get; init; } = 20;

        /// <summary>
        /// Percent of a kill's XP (before the side bonus) that also comes back from the death pool (XP lost on deaths since
        /// the last insurance save), at least 1 XP and at most what the pool holds. Live: 50.
        /// </summary>
        public int DefaultXpPoolRecoveryPercent { get; init; } = 50;

        /// <summary>
        /// The shadowlevel divider: at level 200 and above a kill's XP is paid as Shadow Knowledge (SK, stat 573), this
        /// many XP to 1 SK (1,000,000 XP is 1,000 SK). Everything else about it works as XP does: the caps, the death
        /// loss, the death pool and its recovery, the insurance save.
        /// </summary>
        public int XpPerShadowKnowledge { get; init; } = 1000;

        /// <summary>A successful tradeskill combine gives XP (<see cref="TradeskillXpPerQl"/> per result QL). Off by default.</summary>
        public bool TradeskillGrantsXp { get; init; }

        /// <summary>XP per QL of a combine's result while <see cref="TradeskillGrantsXp"/> is on.</summary>
        public int TradeskillXpPerQl { get; init; } = 5;

        /// <summary>
        /// XP for picking a locked door open: this x the picker's level, paid once per door. 0 turns it off.
        /// </summary>
        public int DoorPickXpPerLevel { get; init; } = 100;

        /// <summary>Per-grant caps, in percent of the current level's XP bar.</summary>
        public GameplayXpCaps Caps { get; init; } = new();

        /// <summary>
        /// Percent of the team's kill share (regular and alien XP) each nearby member gets, by how many share it: entry 0
        /// for one, entry 1 for two, and so on; a bigger team uses the last entry. 1 100%, 2 82.5% (165% in all),
        /// 3 75% (225%), 4 70% (280%), 5 65% (330%), 6 62.5% (375%).
        /// NOTE: this table is NOT correct. It is a stand-in until live's team XP rule is known. Empty splits the share
        /// evenly (100% / members).
        /// </summary>
        public double[] TeamMemberPercent { get; init; } = [100, 82.5, 75, 70, 65, 62.5];

        /// <summary>One member's percent of the team share when <paramref name="members"/> share it.</summary>
        public double MemberPercent(int members)
        {
            if (members <= 1)
                return TeamMemberPercent.Length > 0 ? TeamMemberPercent[0] : 100;
            if (TeamMemberPercent.Length == 0)
                return 100.0 / members;
            return TeamMemberPercent[Math.Min(members, TeamMemberPercent.Length) - 1];
        }

        public bool GivesNoKillXp(int npcFamily) => Array.IndexOf(NoKillXpNpcFamilies, npcFamily) >= 0;
    }

    /// <summary>
    /// The xp.caps section of Gameplay.json: the most one grant may give, in percent of the current level's XP bar
    /// (NextLevelXp; the alien level's bar for alien XP), never below 1.
    /// </summary>
    public sealed class GameplayXpCaps
    {
        public static GameplayXpCaps Default { get; } = new();

        /// <summary>Kill XP, and alien XP.</summary>
        public double KillXp { get; init; } = 10;

        /// <summary>Quest XP rewards.</summary>
        public double Quest { get; init; } = 20;

        /// <summary>
        /// The personal research share of one grant, in percent of the XP the selected research tier needs in all (not of
        /// the level bar). Taken before the XP caps; the rest of the share stays XP.
        /// </summary>
        public double Research { get; init; } = 10;

        internal bool IsValid => IsPercent(KillXp) && IsPercent(Quest) && IsPercent(Research);

        /// <summary><paramref name="percent"/> of <paramref name="levelBar"/>, rounded down, at least 1.</summary>
        public static long Of(double percent, long levelBar)
            => (long)Math.Clamp(Math.Floor(levelBar * percent / 100), 1, int.MaxValue);

        static bool IsPercent(double value) => double.IsFinite(value) && value >= 0;
    }

    /// <summary>A playfield and position in Gameplay.json.</summary>
    /// <summary>The shops section of Gameplay.json.</summary>
    /// <summary>Corpse loot rolls.</summary>
    public sealed class GameplayLoot
    {
        /// <summary>
        /// Every corpse drop rolls its QL within this percent either side of where it is centred: an item table row on
        /// the NPC's level, an equipment spawn (Lootgiver, Boss Modifier) on its own QL. An item table row with its own
        /// levelMod uses that instead. 0 drops at exactly that QL.
        /// </summary>
        public int QualityVariancePercent { get; init; } = 25;

        /// <summary>
        /// A container with a QL range whose SpawnItem row is a random-loot roll (Flags bit 2; Soul Capsule, Personal Safe:
        /// the row's QL follows its own) gives an item from this percent below the row's QL up to the row's QL, never above
        /// it. A fixed row (Flags without bit 2: Unpolluted Crystal, Nano Input Hoods) gives exactly the QL it asks. 0 gives the row's QL only. A one-QL
        /// container (the Collector chests) gives any item its row's min..max allows instead. 25 is a placeholder until
        /// measured: retail observations (QL 250 capsules giving 240-250) point to about 5.
        /// </summary>
        public int ContainerQualityBelowPercent { get; init; } = 25;

        /// <summary>Seconds a Need or Greed roll stays open; whoever has not answered by then passes.</summary>
        public int NeedGreedRollSeconds { get; init; } = 45;

        /// <summary>
        /// How close to the corpse (metres) a team member must be, on its playfield, when it drops to roll on its items;
        /// for a chest, how close when a teammate opens it.
        /// </summary>
        public float NeedGreedRange { get; init; } = 100f;
    }

    /// <summary>The playerShops section of Gameplay.json.</summary>
    public sealed class GameplayPlayerShops
    {
        /// <summary>Most items a shop may be configured to hold (its slot range).</summary>
        public const int MaxItemsLimit = 200;

        /// <summary>Longest shop name that may be configured (the player_shops.Name column holds 64).</summary>
        public const int MaxNameLengthLimit = 64;

        /// <summary>Longest rent period that may be configured, in days.</summary>
        public const int MaxRentPeriodDaysLimit = 365;

        /// <summary>Most rent periods that may be paid ahead.</summary>
        public const int MaxPrepaidPeriodsLimit = 52;

        /// <summary>Most sales a shop's history may be configured to keep.</summary>
        public const int MaxSalesHistoryLimit = 500;

        /// <summary>
        /// Credits one rent period costs. Renting or reopening a shop pays the first period from the character's credits;
        /// the owner pays each later one at the booth (never taken from the shop's balance), and a shop whose paid time runs
        /// out lapses (closes and frees its booth, keeping its items and balance for its owner). Never refunded. 0 rents
        /// for free, and such a shop never lapses.
        /// </summary>
        public int RentCost { get; init; } = 100_000;

        /// <summary>Days one rent payment keeps a shop open.</summary>
        public int RentPeriodDays { get; init; } = 7;

        /// <summary>How many periods an owner may have paid ahead at once (PayRent at the booth).</summary>
        public int MaxPrepaidPeriods { get; init; } = 4;

        /// <summary>An owner logging in is warned when their shop's paid rent runs out within this many hours.</summary>
        public int RentWarningHours { get; init; } = 24;

        /// <summary>Most items a shop holds for sale at once.</summary>
        public int MaxItems { get; init; } = 50;

        /// <summary>Longest name an owner may give their shop.</summary>
        public int MaxNameLength { get; init; } = 40;

        /// <summary>
        /// How many of a shop's most recent sales are kept, in storage and in memory, for its owner's sales history at the
        /// booth; each sale deletes the oldest beyond it. An owner offline for more sales than this is told of the newest.
        /// </summary>
        public int SalesHistory { get; init; } = 100;

        /// <summary>
        /// Item templates of the Market Terminals placed in the playfields' Dynels.dat (Market Terminal, 257705): using
        /// one opens the market search, from which a player goes to the market copy holding a shop.
        /// </summary>
        public IReadOnlyList<int> MarketTerminalItems { get; init; } = [];

        [System.Text.Json.Serialization.JsonIgnore]
        public TimeSpan RentPeriod => TimeSpan.FromDays(RentPeriodDays);

        public bool IsValid => RentCost >= 0 && MaxItems is >= 1 and <= MaxItemsLimit
            && MaxNameLength is >= 1 and <= MaxNameLengthLimit
            && RentPeriodDays is >= 1 and <= MaxRentPeriodDaysLimit
            && MaxPrepaidPeriods is >= 1 and <= MaxPrepaidPeriodsLimit
            && RentWarningHours >= 0
            && SalesHistory is >= 1 and <= MaxSalesHistoryLimit
            && MarketTerminalItems != null && System.Linq.Enumerable.All(MarketTerminalItems, item => item > 0);
    }

    public sealed class GameplayLocation
    {
        public int Playfield { get; init; }

        public float X { get; init; }

        public float Y { get; init; }

        public float Z { get; init; }

        public bool IsValid => Playfield > 0 && float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);
    }
}
