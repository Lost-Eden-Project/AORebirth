// Writes JSON schemas for the hand-edited GameData and Config files from the C# types ZoneEngine_New loads them into,
// so the schemas cannot drift from the server. Editors pick them up through .vscode/settings.json "json.schemas".
//
//   dotnet run --project Tools/GameDataSchemas [output-directory]
//
// The default output directory is AORebirth/Schemas under the repository root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons.Static;

string output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(FindRepositoryRoot(), "AORebirth", "Schemas");
Directory.CreateDirectory(output);

Type npcHash = typeof(NpcTemplateCatalog).GetNestedType("NpcHashDto", BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("NpcTemplateCatalog.NpcHashDto not found.");

Write("MonsterCombatRules", "Monster combat rules: combat behaviour keyed by mob hash.", nameof(MonsterCombatRules),
    typeof(Dictionary<string, MonsterCombatRules>), LoaderOptions(typeof(MonsterCombatRulesCatalog)));
Write("NpcTemplates", "NPC templates: mob hashes, their families and level bands.", "NpcTemplateCatalog.NpcHashDto",
    typeof(Dictionary<,>).MakeGenericType(typeof(string), npcHash), LoaderOptions(typeof(NpcTemplateCatalog)));
// Gameplay.json is written in camelCase; the loader matches names case-insensitively.
Write("Gameplay", "Gameplay settings (Config/Gameplay.json).", nameof(GameplaySettings),
    typeof(GameplaySettings), LoaderOptions(typeof(GameplaySettings), JsonNamingPolicy.CamelCase));
Type rewardFile = typeof(QuestRewardTable).GetNestedType("RewardFile", BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("QuestRewardTable.RewardFile not found.");
Write("QuestRewards", "Quest rewards: the items a Quests.json reward hash gives, first matching entry wins.", "QuestRewardTable.RewardFile",
    typeof(Dictionary<,>).MakeGenericType(typeof(string), rewardFile), LoaderOptions(typeof(QuestRewardTable)));
Write("Quests", "Quests: Quests.json quest templates, a list keyed by Hash.", nameof(QuestTemplate),
    typeof(List<QuestTemplate>), LoaderOptions(typeof(QuestTemplate)));
// Static dungeons: one GameData/Dungeons/Static/<entrance instance>.json per fixed dungeon behind a world door, and the
// per-style site pool GameData/Dungeons/Sites/<style>.json its chests, mines and turrets are rolled from.
Write("StaticDungeon", "Static dungeon: a fixed ACG dungeon behind a world door (Dungeons/Static/<entrance instance>.json).",
    nameof(StaticDungeonFile), typeof(StaticDungeonFile), LoaderOptions(typeof(StaticDungeonFile)));
Write("StaticDungeonSites", "Static dungeon site pool: chest, mine and turret spots per room template of one ACG style (Dungeons/Sites/<style>.json).",
    nameof(StaticDungeonSitePoolFile), typeof(StaticDungeonSitePoolFile), LoaderOptions(typeof(StaticDungeonFile)));
// Org cities: CityRules.json (the server's rules), and CityControllers.json and HouseTemplates.json (the client's RDB
// 1000039/1000040 records, exported by RDBDataExtractor into private GameData).
Write("CityRules", "Org city rules: billing, timers, who may build (CityRules.json).", "CityCatalog.RulesFile",
    typeof(ZoneEngine_New.Core.Cities.CityCatalog.RulesFile), LoaderOptions(typeof(ZoneEngine_New.Core.Cities.CityCatalog)));
Write("CityControllers", "Org city districts per playfield: costs and buildable zones (CityControllers.json, RDB 1000039).",
    "CityCatalog.ControllersFile", typeof(ZoneEngine_New.Core.Cities.CityCatalog.ControllersFile),
    LoaderOptions(typeof(ZoneEngine_New.Core.Cities.CityCatalog)));
Write("HouseTemplates", "Org city house templates: type, upkeep and footprint (HouseTemplates.json, RDB 1000040).",
    "CityCatalog.TemplatesFile", typeof(ZoneEngine_New.Core.Cities.CityCatalog.TemplatesFile),
    LoaderOptions(typeof(ZoneEngine_New.Core.Cities.CityCatalog)));
Write("CityRaidLandings", "Where an alien raid lands, per city controller (CityRaidLandings.json).", "CityRaidLandings.LandingsFile",
    typeof(ZoneEngine_New.Core.Cities.CityRaidLandings.LandingsFile), LoaderOptions(typeof(ZoneEngine_New.Core.Cities.CityCatalog)));
// Notum Wars land control: LandControl.json (rules, tower sites). Tower bodies and stats are NpcTemplates.json entries.
Write("LandControl", "Notum Wars land control: rules and tower sites (LandControl.json).",
    "LandControlCatalog.LandControlFile", typeof(ZoneEngine_New.Core.LandControl.LandControlCatalog.LandControlFile),
    LoaderOptions(typeof(ZoneEngine_New.Core.LandControl.LandControlCatalog)));
// Playfields/<id>/LandControlMap.json: where towers may stand, and (schema 2, the site's playfield editor) each tile's site.
// Written in camelCase by RDBDataExtractor and the site; the loader matches names case-insensitively.
Write("LandControlMap", "Notum Wars land control map: the 4 m tiles where towers may stand and their sites (Playfields/<id>/LandControlMap.json).",
    nameof(AORebirth.Core.GameData.LandControlMapData), typeof(AORebirth.Core.GameData.LandControlMapData),
    LoaderOptions(typeof(ZoneEngine_New.Core.LandControl.LandControlCatalog), JsonNamingPolicy.CamelCase));
// PlayfieldRules.json: what the server does differently per playfield. TeamPlayfields.json is the file it replaced, still
// read while PlayfieldRules.json is missing.
Write("PlayfieldRules", "Playfield rules: playfield id to its private copies, phases of a crowd, summon, /stuck, entry item and alien XP rules (PlayfieldRules.json).",
    "PlayfieldRuleCatalog.PlayfieldRulesFile", typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.PlayfieldRulesFile),
    LoaderOptions(typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog)));
Write("TeamPlayfields", "Team playfields: playfield id to its team copy rule and exit (TeamPlayfields.json). Replaced by PlayfieldRules.json.",
    "PlayfieldRuleCatalog.TeamPlayfieldsFile", typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.TeamPlayfieldsFile),
    LoaderOptions(typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog)));
// Config/GmRoles.json: the staff roles (permissions and GM level); account_gm_roles holds which account has which. Written in
// camelCase like Gameplay.json; the loader matches names case-insensitively. Read by ZoneEngine_New, ChatEngine, LoginEngine.
Type gmRolesFile = typeof(AORebirth.Core.Security.StaffRoleCatalog).GetNestedType("FileModel", BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("StaffRoleCatalog.FileModel not found.");
Emit("GmRoles", "GM roles: the permissions and GM level of each staff role (Config/GmRoles.json).", "StaffRoleCatalog.FileModel",
    RefineGmRoles(LoaderOptions(typeof(AORebirth.Core.Security.StaffRoleCatalog), JsonNamingPolicy.CamelCase)
        .GetJsonSchemaAsNode(gmRolesFile, Exporter())));
// Xp.json: level rows keyed by level number, plus the NoKillXpFamilies list beside them.
Type xpLevelRow = typeof(GameDataStore).GetNestedType("XpLevelRow", BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("GameDataStore.XpLevelRow not found.");
JsonSerializerOptions xpOptions = LoaderOptions(typeof(NoKillXpFamilyCatalog));
Emit("Xp", "XP table: the level rows, keyed by level, and the NPC families whose kills give no XP.",
    "GameDataStore.XpLevelRow and NoKillXpFamilyCatalog.FamilyRow", new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            [NoKillXpFamilyCatalog.PropertyName] = Refine(
                xpOptions.GetJsonSchemaAsNode(typeof(List<NoKillXpFamilyCatalog.FamilyRow>), Exporter())),
        },
        ["patternProperties"] = new JsonObject { ["^[1-9][0-9]*$"] = xpOptions.GetJsonSchemaAsNode(xpLevelRow, Exporter()) },
        ["additionalProperties"] = false,
    });
return 0;

// NoKillXpFamilies: Family is required and an NPCFamily value, 0 or more.
static JsonNode Refine(JsonNode list)
{
    if (list["items"] is JsonObject item && item["properties"] is JsonObject properties)
    {
        item["required"] = new JsonArray("Family");
        properties["Family"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "NPCFamily (stat 455)." };
    }

    return list;
}

// GmRoles.json: the rules StaffRoleCatalog.Parse holds the file to (role names, permission names, gmLevel 0 or more).
static JsonNode RefineGmRoles(JsonNode schema)
{
    const string RoleName = "^[a-z0-9_-]{1,32}$";
    if (schema is not JsonObject file || file["properties"] is not JsonObject fileProperties
        || fileProperties["roles"] is not JsonObject roles || roles["additionalProperties"] is not JsonObject role
        || role["properties"] is not JsonObject roleProperties)
        throw new InvalidOperationException("GmRoles schema does not have the expected shape.");

    file["required"] = new JsonArray("schemaVersion", "roles");
    fileProperties["schemaVersion"] = new JsonObject { ["const"] = AORebirth.Core.Security.StaffRoleCatalog.CurrentVersion };
    roles["propertyNames"] = new JsonObject { ["pattern"] = RoleName };
    roles["description"] = "Role name to role. \"" + AORebirth.Core.Security.StaffRoleCatalog.EveryoneRole
        + "\" applies to every account and cannot set a gmLevel or inherit.";
    roleProperties["gmLevel"] = new JsonObject
    {
        ["type"] = "integer", ["minimum"] = 0,
        ["description"] = "The GmLevel stat holders get (the client's GM flag); the highest of an account's roles wins.",
    };
    roleProperties["permissions"] = new JsonObject
    {
        ["type"] = "array",
        ["description"] = "command.<name> runs .<name>; actions have their own (set.other, account.ban, ...); a.* grants everything under a., * everything.",
        ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^(\*|[a-z0-9_-]+(\.[a-z0-9_-]+)*(\.\*)?)$" },
    };
    roleProperties["inherits"] = new JsonObject
    {
        ["type"] = "array",
        ["description"] = "Roles whose permissions and gmLevel this one includes.",
        ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = RoleName },
    };
    return schema;
}

void Write(string name, string title, string source, Type type, JsonSerializerOptions options)
    => Emit(name, title, source, options.GetJsonSchemaAsNode(type, Exporter()));

JsonSchemaExporterOptions Exporter()
{
    return new JsonSchemaExporterOptions
    {
        TreatNullObliviousAsNonNullable = true,
        // A misspelt property loads as nothing at all; flag it in the editor.
        TransformSchemaNode = (context, node) =>
        {
            // QuestRewards item Ql is read as a raw JsonElement: a positive QL or "level" (the player's level).
            if (context.PropertyInfo is { Name: "Ql" } property && property.DeclaringType.DeclaringType == typeof(QuestRewardTable))
                return new JsonObject
                {
                    ["description"] = "QL to give: a positive number, or \"level\" for the player's level. Default 1.",
                    ["oneOf"] = new JsonArray(
                        new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                        new JsonObject { ["const"] = "level" }),
                };
            if (context.PropertyInfo is { } questProperty
                && (questProperty.DeclaringType == typeof(QuestTemplate) || questProperty.DeclaringType == typeof(QuestObjective))
                && node is JsonObject questNode)
                RefineQuestProperty(questProperty.Name, questNode);
            if (context.PropertyInfo is { } cityProperty
                && (cityProperty.DeclaringType.DeclaringType == typeof(ZoneEngine_New.Core.Cities.CityCatalog)
                    || cityProperty.DeclaringType.DeclaringType == typeof(ZoneEngine_New.Core.Cities.CityRaidLandings))
                && node is JsonObject cityNode)
                RefineCityProperty(cityProperty.Name, cityNode);
            if (context.PropertyInfo is { } mapProperty && mapProperty.DeclaringType == typeof(AORebirth.Core.GameData.LandControlMapData)
                && node is JsonObject mapNode)
                RefineLandControlMapProperty(mapProperty.Name, mapNode);
            if (context.PropertyInfo == null && context.TypeInfo.Type == typeof(AORebirth.Core.GameData.LandControlMapData)
                && node is JsonObject mapRoot)
                mapRoot["required"] = new JsonArray("tilesX", "tilesZ", "bits");
            // PlayfieldRules.json and TeamPlayfields.json: the ranges PlayfieldRuleCatalog.Parse holds them to.
            if (context.PropertyInfo is { } playfieldProperty && node is JsonObject playfieldNode)
                RefinePlayfieldRuleProperty(playfieldProperty.DeclaringType, playfieldProperty.Name, playfieldNode);
            // MonsterCombatRules.json: NpcBrain clamps DisplacedGraceSeconds to 0..MaxDisplacedGraceSeconds.
            if (context.PropertyInfo is { Name: nameof(MonsterCombatRules.DisplacedGraceSeconds) } graceProperty
                && graceProperty.DeclaringType == typeof(MonsterCombatRules) && node is JsonObject graceNode)
            {
                graceNode["minimum"] = 0;
                graceNode["maximum"] = MonsterCombatRules.MaxDisplacedGraceSeconds;
            }
            // Gameplay.json cities: multipliers GameplaySettings.Validate holds to 0..MaxModifier.
            if (context.PropertyInfo is { } priceProperty && priceProperty.DeclaringType == typeof(GameplayCities)
                && node is JsonObject priceNode)
            {
                priceNode["minimum"] = 0;
                priceNode["maximum"] = GameplayCities.MaxModifier;
            }
            // Gameplay.json mail: the ranges GameplayMail.IsValid holds them to.
            if (context.PropertyInfo is { } mailProperty && mailProperty.DeclaringType == typeof(GameplayMail)
                && node is JsonObject mailNode)
            {
                bool Is(string name) => string.Equals(mailProperty.Name, name, StringComparison.OrdinalIgnoreCase);
                (int min, int max) = Is(nameof(GameplayMail.Postage)) ? (0, ZoneEngine_New.Core.Characters.CashLimit.Max)
                    : Is(nameof(GameplayMail.MaxLetters)) ? (1, GameplayMail.MaxLettersLimit)
                    : Is(nameof(GameplayMail.MaxSubjectLength)) ? (1, GameplayMail.MaxSubjectLengthLimit)
                    : Is(nameof(GameplayMail.MaxBodyLength)) ? (1, GameplayMail.MaxBodyLengthLimit)
                    : Is(nameof(GameplayMail.RetentionDays)) ? (1, GameplayMail.MaxRetentionDaysLimit)
                    : (0, 3600);
                mailNode["minimum"] = min;
                mailNode["maximum"] = max;
            }
            // Gameplay.json movement: the ranges GameplayMovement.IsValid holds them to.
            if (context.PropertyInfo is { } movementProperty && movementProperty.DeclaringType == typeof(GameplayMovement)
                && node is JsonObject movementNode)
            {
                bool Is(string name) => string.Equals(movementProperty.Name, name, StringComparison.OrdinalIgnoreCase);
                (int Min, int Max)? range = Is(nameof(GameplayMovement.UdpPort)) || Is(nameof(GameplayMovement.UdpAdvertisedPort)) ? (0, 65535)
                    : Is(nameof(GameplayMovement.LagCompensationMs)) ? (0, GameplayMovement.MaxLagCompensationMs)
                    : Is(nameof(GameplayMovement.SnapshotKbitPerSecond))
                        ? (GameplayMovement.MinSnapshotKbitPerSecond, GameplayMovement.MaxSnapshotKbitPerSecond)
                    : null;
                if (range is { } limits)
                {
                    movementNode["minimum"] = limits.Min;
                    movementNode["maximum"] = limits.Max;
                }
                else if (Is(nameof(GameplayMovement.Playfields)))
                    movementNode["propertyNames"] = new JsonObject { ["pattern"] = "^[1-9][0-9]*$" };
            }
            // Quests.json reward items live in QuestRewards.json, keyed by Reward.Hash; Records is not read from it.
            if (context.TypeInfo.Type == typeof(QuestReward) && node is JsonObject rewardNode
                && rewardNode["properties"] is JsonObject rewardProperties)
                rewardProperties.Remove("Records");
            if (node is JsonObject obj && obj.ContainsKey("properties") && !obj.ContainsKey("additionalProperties"))
                obj["additionalProperties"] = false;
            return node;
        },
    };
}

void Emit(string name, string title, string source, JsonNode schema)
{
    if (schema is JsonObject root)
    {
        var ordered = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = name + ".schema.json",
            ["title"] = title,
            ["description"] = "Generated by Tools/GameDataSchemas from " + source + "; do not edit by hand.",
        };
        foreach ((string key, JsonNode? value) in root.ToList())
        {
            root.Remove(key);
            ordered[key] = value;
        }

        schema = ordered;
    }

    string path = Path.Combine(output, name + ".schema.json");
    File.WriteAllText(path, schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    Console.WriteLine(path);
}

// Quests.json value sets, taken from the private Quests.json (3022 quests, 2026-10-29). A quest hash is four
// characters, digits, capitals or '_'; mission bits are 0 to MissionBits.Count - 1.
static void RefineQuestProperty(string name, JsonObject node)
{
    const string hashPattern = "^[0-9A-Z_]{4}$";
    const string flag = "(NoXp|NoCash|Failed|NoDelete)";
    switch (name)
    {
        case nameof(QuestTemplate.Hash):
        case nameof(QuestTemplate.NextStep):
            node["pattern"] = hashPattern;
            break;
        case nameof(QuestTemplate.NextSteps):
            if (node["items"] is JsonObject nextStep)
                nextStep["pattern"] = hashPattern;
            node["uniqueItems"] = true;
            break;
        case nameof(QuestTemplate.Scope):
            node["enum"] = new JsonArray("Solo", "Team");
            break;
        case nameof(QuestTemplate.Action):
            node["enum"] = new JsonArray("KillOne", "KillMultiple", "TargetNpc", "TalkTo", "FindItem", "FindItem2",
                "ReturnToQuestGiver", "UseItemOnCharacter", "UseItemOnCharacterDev", "UseItemOnItem", "Assemble", "Equip",
                "CreateItem", "BringItemHere", "EscortItem", "Escort");
            break;
        case nameof(QuestTemplate.Flags):
            node["pattern"] = "^(None|" + flag + "(, " + flag + ")*)$";
            node["description"] = "Comma list of NoXp, NoCash, Failed, NoDelete, or \"None\".";
            break;
        case nameof(QuestTemplate.MissionBit):
            node["minimum"] = 0;
            node["maximum"] = MissionBits.Count - 1;
            break;
        case nameof(QuestTemplate.IconId):
        case nameof(QuestTemplate.QasInstance):
            node["minimum"] = 0;
            break;
        case nameof(QuestObjective.WorldItemInstance):
            node["minimum"] = 1;
            break;
    }
}

// PlayfieldRules.json, and the TeamPlayfields.json it replaced.
static void RefinePlayfieldRuleProperty(Type declaring, string name, JsonObject node)
{
    if (declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.PlayfieldRulesFile)
        && name == nameof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.PlayfieldRulesFile.Playfields))
        node["propertyNames"] = new JsonObject { ["pattern"] = "^[1-9][0-9]{0,4}$" };
    else if (declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldRule))
    {
        switch (name)
        {
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.Copies):
                node["description"] = "Who shares a private copy of the playfield; left out, everybody shares the one playfield.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.RaidLockHours):
                node["minimum"] = 0;
                node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldRule.MostRaidLockHours;
                node["description"] = "Hours a boss kill locks everyone in the copy to that raid; every boss starts them over. 0 for no raid lock. Needs Copies.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.Split):
                node["description"] = "Splits a crowd into phases of the playfield, without a loading screen, and merges them again; left out, never. Not with Copies.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.NoSummon):
                node["description"] = "true: no one may be summoned to or from here.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.StuckToRespawn):
                node["description"] = "true: /stuck goes to the player's respawn point, not the usual /stuck location.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.EntryItem):
                node["minimum"] = 0;
                node["description"] = "Item whose OnUse runs on every player entering; 0 for none.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldRule.AlienXpPercent):
                node["minimum"] = 0;
                node["description"] = "Percent of the usual alien XP an alien killed here pays. Default 100.";
                break;
        }
    }
    else if (declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule))
    {
        switch (name)
        {
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.At):
                node["minimum"] = 2;
                node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.MostPlayers;
                node["description"] = "Players in a phase before new arrivals go to another one.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.TeamRoom):
                node["minimum"] = 0;
                node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.MostPlayers;
                node["description"] = "How many over At a phase takes when they join their team there. Raids always stay together. Default 12.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.Max):
                node["minimum"] = 2;
                node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.MostPhases;
                node["description"] = "Most phases at once, the playfield itself included. Default 4.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.MergeAt):
                node["minimum"] = 0;
                node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.MostPlayers;
                node["description"] = "Two phases merge at this many players or fewer between them; 0 or left out for two thirds of At.";
                break;
            case nameof(ZoneEngine_New.Core.Playfield.PlayfieldSplitRule.SharedRespawnSeconds):
                node["minimum"] = 0;
                node["description"] = "Spawns that take this many seconds or more to come back, their respawn chance counted, exist once for all phases together. Default 1800; 0 shares none.";
                break;
        }
    }
    else if (declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldCopyRule)
        && name == nameof(ZoneEngine_New.Core.Playfield.PlayfieldCopyRule.Per))
        node["description"] = "Who has a copy of their own. Team: a team or whole raid, nobody alone. RaidTeam: each raid team of six, "
            + "nobody alone. Character: each character. TeamOrCharacter: a team, and a player without a team alone.";
    else if (declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldCopyRule)
            && name == nameof(ZoneEngine_New.Core.Playfield.PlayfieldCopyRule.Max)
        || declaring == typeof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.TeamPlayfield)
            && name == nameof(ZoneEngine_New.Core.Playfield.PlayfieldRuleCatalog.TeamPlayfield.MaxCopies))
    {
        node["minimum"] = 1;
        node["maximum"] = ZoneEngine_New.Core.Playfield.PlayfieldCopyRule.MaxLimit;
    }
}

// The ranges CityCatalog checks on load (CityRules.Validate and the file checks).
static void RefineCityProperty(string name, JsonObject node)
{
    switch (name)
    {
        case "BillingPeriodDays":
        case "EmptyPlotReleaseHours":
        case "AdvantageQuality":
        case "PendingTimeoutMinutes":
        case "PlayfieldId":
        case "Id":
            node["minimum"] = 1;
            break;
        case "UpkeepWarningHours":
        case "NoHeadquartersLockoutHours":
        case "DemolishSeconds":
        case "CloakToggleCooldownSeconds":
        case "ManageMinRanksAboveLowest":
        case "PurchaseCost":
        case "UpkeepCost":
        case "Upkeep":
        case "ZoneId":
        case "Index":
            node["minimum"] = 0;
            break;
        case "StartingControllerCharge":
        case "AdvantageChargeThreshold":
            node["minimum"] = 0;
            node["maximum"] = 1;
            break;
        case "Playfields":
            node["minItems"] = 1;
            node["description"] = "The playfield ids whose districts are for sale.";
            break;
        case "MaxHousesPerPlot":
            node["minimum"] = 1;
            node["maximum"] = ZoneEngine_New.Core.Cities.CityLimits.MaxHousesPerPlotCap;
            break;
        case "TilesX":
        case "TilesZ":
            node["minimum"] = 1;
            node["maximum"] = 64;
            break;
        case "HouseType":
            node["minimum"] = 0;
            node["maximum"] = 9;
            break;
        case "Mask":
            node["pattern"] = "^[0-9a-fA-F]{26}$";
            node["description"] = "13 bytes of hex: 100 bits, bit z * 10 + x, lowest bit first.";
            break;
        case "Layout":
            node["pattern"] = "^([0-9a-fA-F]{2})+$";
            node["description"] = "TilesX * TilesZ bits of hex, bit z * TilesX + x, lowest bit first.";
            break;
    }
}

// LandControlMap.json: what LandControlMapData.IsValid and LandControlCatalog.ApplyTileSites hold the file to.
static void RefineLandControlMapProperty(string name, JsonObject node)
{
    switch (name)
    {
        case "schemaVersion":
            node["enum"] = new JsonArray(AORebirth.Core.GameData.LandControlMapData.SupportedSchemaVersion,
                AORebirth.Core.GameData.LandControlMapData.SiteTilesSchemaVersion);
            node["description"] = "1: the client's map (bits only). 2: adds siteTiles.";
            break;
        case "tilesX":
        case "tilesZ":
            node["minimum"] = 1;
            node["description"] = "Tiles along the axis; a new map uses metadata.json width - 1 (tilesX) and height - 1 (tilesZ).";
            break;
        case "tileSize":
            node["const"] = AORebirth.Core.GameData.LandControlMapData.TileSizeMetres;
            break;
        case "bits":
            node["type"] = "string";
            node["contentEncoding"] = "base64";
            node["description"] = "One bit per tile, row-major by z, each row padded to whole bytes, least significant bit first; "
                + "1 is placeable. With siteTiles it must equal (siteTiles != 0).";
            break;
        case "siteTiles":
            node["contentEncoding"] = "base64";
            node["description"] = "Schema 2: base64 of gzip of tilesX * tilesZ bytes, row-major by z, no padding: the tile's site "
                + "number (1-" + AORebirth.Core.GameData.LandControlMapData.MaxTileSite + ", a Sites row of LandControl.json for this "
                + "playfield), 0 none.";
            break;
        case "rowBytes":
        case "isValid":
            node["description"] = "Written by RDBDataExtractor; not read.";
            break;
    }
}

// The loader's own options (naming, enum converters), with a resolver so the exporter can read them.
static JsonSerializerOptions LoaderOptions(Type loader, JsonNamingPolicy? naming = null)
{
    var source = loader.GetField("JsonOptions", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
        as JsonSerializerOptions ?? throw new InvalidOperationException(loader.Name + ".JsonOptions not found.");
    var options = new JsonSerializerOptions(source) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    if (naming != null)
        options.PropertyNamingPolicy = naming;
    return options;
}

static string FindRepositoryRoot()
{
    for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")) && Directory.Exists(Path.Combine(dir.FullName, "AORebirth")))
            return dir.FullName;
    }

    throw new InvalidOperationException("Repository root not found; pass the output directory.");
}
