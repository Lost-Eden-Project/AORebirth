namespace AORebirth.Database.Schema;

public enum SchemaState { SCHEMA_CURRENT, SCHEMA_MIGRATION_REQUIRED, SCHEMA_INCOMPATIBLE, DATABASE_UNREACHABLE }

public sealed record SchemaCheckResult(SchemaState State, string Message, IReadOnlyList<string> PendingMigrations)
{
    public bool IsCurrent => State == SchemaState.SCHEMA_CURRENT;
}

public sealed record ColumnRequirement(string Table, string Column, string DataType, bool? Unsigned = null);
public sealed record SchemaColumn(string Table, string Column, string DataType, string ColumnType);
public sealed record SchemaIndex(string Table, string Name, bool Unique, string Columns);
public sealed record SchemaSnapshot(
    IReadOnlyList<SchemaColumn> Columns,
    IReadOnlyList<SchemaIndex> Indexes,
    IReadOnlyList<string> AppliedMigrations,
    long? NextInstanceId,
    long MaximumInstanceId,
    IReadOnlyDictionary<string, string> TableEngines);

/// <summary>Versioned minimum contract actually consumed by the NewEngine repositories.</summary>
public static class SchemaContract
{
    public static readonly IReadOnlyList<string> MigrationNames = Array.AsReadOnly(new[]
    {
        "20260904_item_instances_from_legacy.sql",
        "20260905_item_instance_id_sequence.sql",
        "20260906_item_instances_source.sql",
        "20260908_generated_mission_state.sql",
        "20260925_character_skill_locks.sql",
        "20260927_character_quests.sql",
        "20260928_quest_dungeon_keys.sql",
        "20261001_character_perk_locks.sql",
        "20261013_character_research.sql",
        "20261016_character_nano_line_locks.sql",
        "20261025_character_pet_names.sql",
        "20261029_daily_login_claims.sql",
        "20261030_daily_login_character_scope.sql",
        "20261102_account_sanctions.sql",
        "20261117_organizations.sql",
        "20261118_module_schema_migrations.sql",
        "20261118_player_bag_names.sql",
        "20261122_static_dungeon_instances.sql",
        "20261124_city_plots.sql",
        "20261125_player_shops.sql",
        "20261202_land_control.sql",
        "20261202_land_control_terminate.sql",
        "20261203_account_gm_roles.sql",
        "20261213_item_instances_expiry.sql",
        "20261215_player_market_rent.sql",
        "20261215_mail.sql",
        "20261218_player_shop_sales.sql",
        "20261218_player_shops_account.sql",
        "20261223_clear_sql_shop_inventories.sql",
        // After the Dec 23 one, which reached databases first: a ledger may not skip an entry.
        "20261221_offline_tells.sql",
        "20261223_unique_character_names.sql",
        "20261228_account_gm_pins.sql",
        "20261229_npc_script_state.sql",
        "20261230_organization_rename_cooldown.sql",
        "20270102_character_raid_locks.sql"
    });

    // Other governed components may legitimately record these unrelated migrations.
    public static readonly IReadOnlyList<string> OtherKnownMigrations = Array.AsReadOnly(new[]
    {
        "20260816_account_email_verification_tokens.sql",
        "20260831_account_password_reset_tokens.sql",
        // Replaced by 20261203_account_gm_roles.sql before any release: the account service owns a table named account_roles.
        "20261203_account_roles.sql"
    });

    public static readonly IReadOnlyList<ColumnRequirement> Columns = BuildColumns();

    // Mike explicitly approved the additive generated-mission schema on 2026-09-08.
    // Existing authored mission/reward tables remain baseline-owned, never bootstrapped here.
    public static readonly IReadOnlyList<string> MigrationOwnedTables = Array.AsReadOnly(new[]
    {
        "item_instances", "item_instance_id_sequence", "schema_migrations",
        "generatedmissionsequences", "generatedmissionbatches", "generatedmissionoffers",
        "generatedmissionbindings", "generatedmissionobservations", "generatedmissionartifacts", "generatedmissionobjects",
        "characterskilllocks", "characterquests", "generatedquests", "questdungeonkeys",
        "characterperklocks", "characterresearch", "characternanolinelocks", "characterpetnames", "characterbagnames", "dailyloginclaims",
        "account_sanctions", "account_gm_roles", "account_gm_pins",
        "org_organizations", "org_members", "org_votes", "org_vote_ballots",
        "module_schema_migrations", "staticdungeoninstances",
        "city_plots", "city_houses",
        "player_shops", "player_shop_items", "player_shop_sales",
        "lc_sites", "lc_towers", "lc_contracts",
        "mail", "offline_tells", "npc_script_state", "characterraidlocks"
    });

    public static readonly IReadOnlyList<(string Table, string Columns)> UniqueKeys = Array.AsReadOnly(new[]
    {
        ("item_instances", "InstanceId"), ("item_instances", "ContainerType,ContainerInstance,ContainerPlacement"),
        ("item_instance_id_sequence", "Id"), ("schema_migrations", "MigrationName"), ("stats", "Type,Instance,StatId"),
        ("characters", "Name"),
        ("missionrewardledger", "CharacterId,QuestId,RewardKey"), ("charactersactivenanos", "Id"), ("generatedmissionsequences", "SequenceName"),
        ("missionstates", "CharacterId,QuestId"), ("missionobjectiveprogress", "CharacterId,QuestId,ObjectiveId"),
        ("missionflags", "CharacterId,QuestId,FlagKey"), ("missionaccountflags", "AccountKey,FlagKey"),
        ("missionobjectiveobservations", "CharacterId,QuestId,ObjectiveId,ObservationKey"),
        ("generatedmissionbatches", "OwnerId,BatchIdentity"), ("generatedmissionbatches", "BatchIdentity"),
        ("generatedmissionoffers", "OfferType,OfferInstance"), ("generatedmissionoffers", "OwnerId,BatchIdentity,OfferIndex"),
        ("generatedmissionbindings", "QuestType,QuestInstance"), ("generatedmissionbindings", "OwnerId,OfferType,OfferInstance"),
        ("generatedmissionbindings", "ActivePlayfield"), ("generatedmissionbindings", "KeyInstance"),
        ("generatedmissionobservations", "OwnerId,QuestType,QuestInstance,ObservationIdentity"),
        ("generatedmissionartifacts", "InstanceId"), ("generatedmissionobjects", "QuestType,QuestInstance,RuntimeType,RuntimeInstance"),
        ("generatedmissionobjects", "RuntimeType,RuntimeInstance"), ("characterskilllocks", "CharacterId,StatId"),
        ("characterquests", "CharacterId,QuestId"), ("generatedquests", "QuestId"), ("questdungeonkeys", "KeyInstanceId"),
        ("characterperklocks", "CharacterId,PerkId"),
        ("characterresearch", "CharacterId,ResearchId"),
        ("characternanolinelocks", "CharacterId,NanoStrain"),
        ("characterpetnames", "CharacterId,PetType"),
        ("characterbagnames", "CharacterId,BagInstanceId"),
        ("staticdungeoninstances", "PlayfieldId"), ("staticdungeoninstances", "EntranceType,EntranceInstance,OwnerKind,OwnerId"),
        ("dailyloginclaims", "Id"), ("dailyloginclaims", "ClaimToken"), ("dailyloginclaims", "CharacterId,ClaimDateUtc"),
        ("account_sanctions", "SanctionId"), ("account_gm_roles", "AccountId,Role"), ("account_gm_pins", "AccountId"),
        ("org_organizations", "OrganizationId"), ("org_organizations", "Name"), ("org_members", "CharacterId"),
        ("org_votes", "VoteId"), ("org_vote_ballots", "VoteId,CharacterId"),
        ("module_schema_migrations", "ModuleId,MigrationName"),
        ("city_plots", "PlayfieldId,ControllerIndex"), ("city_plots", "OrganizationId"),
        ("city_houses", "HouseId"), ("city_houses", "PlayfieldId,ControllerIndex,TileX,TileZ"),
        ("player_shops", "ShopId"), ("player_shops", "PlayfieldId,TerminalInstance"), ("player_shops", "AccountId"),
        ("player_shop_items", "ItemInstanceId"), ("player_shop_sales", "SaleId"),
        ("lc_sites", "PlayfieldId,Site"), ("lc_towers", "TowerId"), ("lc_contracts", "OrganizationId,Slot"),
        ("mail", "MailId"), ("mail", "ItemInstanceId"),
        ("offline_tells", "TellId"),
        ("npc_script_state", "PlayfieldId,NpcHash,Name"),
        ("characterraidlocks", "CharacterId,PlayfieldId")
    });

    private static IReadOnlyList<ColumnRequirement> BuildColumns()
    {
        var result = new List<ColumnRequirement>();
        void Add(string table, string type, string names, bool? unsigned = null)
        {
            result.AddRange(names.Split(' ').Select(name => new ColumnRequirement(table, name, type, unsigned)));
        }
        Add("characters", "int", "Id Playfield");
        Add("characters", "varchar", "Name FirstName LastName Username");
        Add("characters", "float", "X Y Z HeadingW HeadingX HeadingY HeadingZ");
        Add("characters", "smallint", "Online");
        Add("stats", "int", "Type Instance StatId StatValue");
        Add("charactersuploadednanos", "int", "CharacterId NanoId");
        Add("charactersactivenanos", "int", "Id CharacterId NanoInstance DurationCentiseconds", false);
        Add("charactersactivenanos", "int", "NanoId Strain", true);
        Add("charactersactivenanos", "bigint", "ExpiresAtUtcTicks", false);
        Add("itemnames", "int", "Id");
        Add("itemnames", "varchar", "Name");
        Add("item_instances", "int", "InstanceId ContainerType ContainerInstance ContainerPlacement ItemType LowId HighId Quality StackCount", false);
        Add("item_instances", "tinyint", "Source", true);
        Add("item_instances", "bigint", "ExpiresAtUtcTicks", false);
        Add("item_instance_id_sequence", "tinyint", "Id", false);
        Add("item_instance_id_sequence", "int", "NextInstanceId", false);
        Add("schema_migrations", "varchar", "MigrationName");
        Add("schema_migrations", "datetime", "AppliedAtUtc");
        Add("missionrewardledger", "int", "CharacterId Status Attempts");
        Add("missionrewardledger", "varchar", "QuestId RewardKey RewardType EffectReference LastError ClaimToken");
        Add("missionrewardledger", "bigint", "AppliedAtUtcTicks CreatedAtUtcTicks UpdatedAtUtcTicks Version ClaimedAtUtcTicks ClaimExpiresAtUtcTicks");
        // Existing authored tables are required baseline dependencies, not migration-owned tables.
        Add("missionstates", "int", "CharacterId State");
        Add("missionstates", "varchar", "QuestId CurrentStepId");
        Add("missionstates", "bigint", "OfferedAtUtcTicks AcceptedAtUtcTicks CompletedAtUtcTicks FailedAtUtcTicks AbandonedAtUtcTicks CreatedAtUtcTicks UpdatedAtUtcTicks Version");
        Add("missionobjectiveprogress", "int", "CharacterId Progress RequiredCount");
        Add("missionobjectiveprogress", "varchar", "QuestId ObjectiveId LastObservationKey");
        Add("missionobjectiveprogress", "bigint", "CreatedAtUtcTicks UpdatedAtUtcTicks Version");
        Add("missionflags", "int", "CharacterId");
        Add("missionflags", "varchar", "QuestId FlagKey Value");
        Add("missionflags", "bigint", "CreatedAtUtcTicks UpdatedAtUtcTicks Version");
        Add("missionaccountflags", "varchar", "AccountKey FlagKey Value SourceQuestId");
        Add("missionaccountflags", "bigint", "CreatedAtUtcTicks UpdatedAtUtcTicks Version");
        Add("missionobjectiveobservations", "int", "CharacterId");
        Add("missionobjectiveobservations", "varchar", "QuestId ObjectiveId ObservationKey EventType SourceIdentity TargetIdentity");
        Add("missionobjectiveobservations", "bigint", "ObservedAtUtcTicks");
        Add("generatedmissionsequences", "varchar", "SequenceName");
        Add("generatedmissionsequences", "int", "NextIdentity MaximumIdentity", false);
        Add("generatedmissionbatches", "varchar", "BatchIdentity");
        Add("generatedmissionbatches", "int", "OwnerId OwnerType RollSeed ResponseNonce Fee TerminalType TerminalInstance TerminalPlayfield LevelSlider GoodBadSlider OrderChaosSlider OpenHiddenSlider PhysicalMysticalSlider HeadOnStealthSlider MoneyExperienceSlider CashBefore CashAfter", false);
        Add("generatedmissionbatches", "bigint", "OfferedAtUtcTicks ExpiresAtUtcTicks", false);
        Add("generatedmissionoffers", "varchar", "BatchIdentity Title");
        Add("generatedmissionoffers", "text", "Description");
        Add("generatedmissionoffers", "char", "FrozenWireSha256");
        Add("generatedmissionoffers", "mediumblob", "FrozenWireBody");
        Add("generatedmissionoffers", "int", "OwnerId OfferIndex OfferType OfferInstance MissionType Quality DestinationType DestinationInstance DestinationPlayfield EntranceType EntranceInstance EntranceLow EntranceHigh CashReward ExperienceReward RewardLowId RewardHighId RewardQuality RewardCount State", false);
        Add("generatedmissionoffers", "float", "DestinationX DestinationY DestinationZ");
        Add("generatedmissionoffers", "bigint", "OfferedAtUtcTicks ExpiresAtUtcTicks Version", false);
        Add("generatedmissionbindings", "varchar", "BundleId");
        Add("generatedmissionbindings", "char", "BundleSha256");
        Add("generatedmissionbindings", "int", "OwnerId OfferType OfferInstance QuestType QuestInstance TeamType TeamInstance KeyInstance BuildingType BuildingInstance LivePlayfield ActivePlayfield ObjectiveType ObjectiveInstance ObjectiveTemplateId ObjectiveInteraction RequiredCount Progress State", false);
        Add("generatedmissionbindings", "bigint", "CleanupCheckpoints AcceptedAtUtcTicks ExpiresAtUtcTicks CompletedAtUtcTicks UpdatedAtUtcTicks Version", false);
        Add("generatedmissionbindings", "int", "TokenProgressPercent TokenClaimLevel TokenClaimSide TokenDisposition TokenCount", false);
        Add("generatedmissionbindings", "bigint", "CompletionFrozenAtUtcTicks", false);
        Add("generatedmissionobservations", "varchar", "ObservationIdentity");
        Add("generatedmissionobservations", "int", "OwnerId QuestType QuestInstance LivePlayfield ObjectiveType ObjectiveInstance ObjectiveTemplateId Interaction", false);
        Add("generatedmissionobservations", "bigint", "ObservedAtUtcTicks", false);
        Add("generatedmissionartifacts", "int", "OwnerId QuestType QuestInstance InstanceId ArtifactRole", false);
        Add("generatedmissionartifacts", "bigint", "CreatedAtUtcTicks", false);
        Add("generatedmissionobjects", "int", "OwnerId QuestType QuestInstance RuntimeType RuntimeInstance CapturedType CapturedInstance Kind TemplateId CurrentHealth MaxHealth Level", false);
        Add("generatedmissionobjects", "float", "X Y Z HeadingX HeadingY HeadingZ HeadingW");
        Add("generatedmissionobjects", "int", "DeathActorId CorpseCredits", false);
        Add("generatedmissionobjects", "tinyint", "IsDead IsOpen IsLocked LootResolved ObjectiveConsumed CorpseClaimed", false);
        Add("generatedmissionobjects", "bigint", "Version UpdatedAtUtcTicks DiedAtUtcTicks CorpseExpiresAtUtcTicks", false);
        Add("characterskilllocks", "int", "CharacterId StatId", false);
        Add("characterskilllocks", "bigint", "ExpiresAtUtcTicks", false);
        Add("characterquests", "int", "CharacterId Source State Progress RequiredCount", false);
        Add("characterquests", "bigint", "AssignedAtUtcTicks UpdatedAtUtcTicks", false);
        Add("characterquests", "varchar", "QuestId");
        Add("generatedquests", "int", "OwnerType OwnerId", false);
        Add("generatedquests", "bigint", "CreatedAtUtcTicks ExpiresAtUtcTicks UpdatedAtUtcTicks", false);
        Add("generatedquests", "varchar", "QuestId");
        Add("generatedquests", "mediumtext", "DefinitionJson AcgBuildingGeneratorJson");
        Add("questdungeonkeys", "int", "KeyInstanceId", false);
        Add("questdungeonkeys", "bigint", "CreatedAtUtcTicks", false);
        Add("questdungeonkeys", "varchar", "QuestId");
        Add("characterperklocks", "int", "CharacterId PerkId", false);
        Add("characterperklocks", "bigint", "ExpiresAtUtcTicks", false);
        Add("characterresearch", "int", "CharacterId ResearchId RemainingXp", false);
        Add("characternanolinelocks", "int", "CharacterId NanoStrain", false);
        Add("characternanolinelocks", "bigint", "ExpiresAtUtcTicks", false);
        Add("characterraidlocks", "int", "CharacterId PlayfieldId RaidId", false);
        Add("characterraidlocks", "bigint", "ExpiresAtUtcTicks", false);
        Add("characterpetnames", "int", "CharacterId PetType", false);
        Add("characterpetnames", "varchar", "Name", false);
        Add("characterbagnames", "int", "CharacterId BagInstanceId", false);
        Add("characterbagnames", "varchar", "Name", false);
        Add("dailyloginclaims", "bigint", "Id CreatedAtUtcTicks", false);
        Add("dailyloginclaims", "int", "AccountId CharacterId", false);
        Add("dailyloginclaims", "varchar", "ClaimToken");
        Add("dailyloginclaims", "date", "ClaimDateUtc");
        Add("dailyloginclaims", "mediumtext", "StateJson ResultJson");
        Add("dailyloginclaims", "tinyint", "IsLegacyImport", true);
        Add("account_sanctions", "bigint", "SanctionId", false);
        Add("account_sanctions", "int", "AccountId", false);
        Add("account_sanctions", "datetime", "IssuedAtUtc EndsAtUtc LiftedAtUtc");
        Add("account_sanctions", "varchar", "IssuedBy Reason LiftedBy LiftReason");
        Add("account_gm_roles", "int", "AccountId", false);
        Add("account_gm_roles", "varchar", "Role GrantedBy", false);
        Add("account_gm_roles", "datetime", "GrantedAtUtc", false);
        Add("account_gm_pins", "int", "AccountId Failures", false);
        Add("account_gm_pins", "varchar", "PinHash SetBy", false);
        Add("account_gm_pins", "char", "UnlockedLogin");
        Add("account_gm_pins", "datetime", "SetAtUtc LastFailedAtUtc LockedUntilUtc UnlockedAtUtc");
        Add("org_organizations", "int", "OrganizationId GoverningForm LeaderId", false);
        Add("org_organizations", "varchar", "Name Description Objective History");
        Add("org_organizations", "bigint", "Bank Version", false);
        Add("org_organizations", "datetime", "CreatedAtUtc NameChangedAtUtc");
        Add("org_members", "int", "CharacterId OrganizationId OrgRank", false);
        Add("org_members", "datetime", "JoinedAtUtc");
        Add("org_votes", "bigint", "VoteId", false);
        Add("org_votes", "int", "OrganizationId StartedBy", false);
        Add("org_votes", "varchar", "Question Choices StopReason");
        Add("org_votes", "datetime", "StartedAtUtc OpensAtUtc EndsAtUtc ClosedAtUtc");
        Add("org_vote_ballots", "bigint", "VoteId", false);
        Add("org_vote_ballots", "int", "CharacterId Choice", false);
        Add("org_vote_ballots", "datetime", "CastAtUtc");
        Add("module_schema_migrations", "varchar", "ModuleId MigrationName");
        Add("module_schema_migrations", "char", "Sha256");
        Add("module_schema_migrations", "datetime", "AppliedAtUtc");
        Add("city_plots", "int", "PlayfieldId ControllerIndex OrganizationId PurchasedBy CloakState LockoutOrganizationId", false);
        Add("city_plots", "bigint", "OwnershipId Version", false);
        Add("city_plots", "tinyint", "ClaimPending", false);
        Add("city_plots", "datetime", "ClaimedAtUtc PurchasedAtUtc NextBillAtUtc UpkeepWarnedForUtc EmptySinceUtc HeadquartersBuiltAtUtc CloakToggledAtUtc LockoutUntilUtc");
        Add("city_plots", "float", "ControllerCharge");
        Add("city_houses", "bigint", "HouseId", false);
        Add("city_houses", "int", "PlayfieldId ControllerIndex TemplateId TileX TileZ Rotation BuiltBy ItemLowId ItemHighId ItemQuality", false);
        Add("city_houses", "tinyint", "Pending", false);
        Add("city_houses", "datetime", "CreatedAtUtc DemolishAtUtc");
        Add("player_shops", "int", "ShopId PlayfieldId TerminalInstance OwnerId AccountId", false);
        Add("player_shops", "varchar", "Name");
        Add("player_shops", "bigint", "Balance PaidUntil", false);
        Add("player_shops", "datetime", "RentedAtUtc LapsedAtUtc");
        Add("player_shop_items", "int", "ItemInstanceId ShopId Price", false);
        Add("player_shop_sales", "bigint", "SaleId SoldAt", false);
        Add("player_shop_sales", "int", "ShopId OwnerId BuyerId LowId HighId Quality StackCount Price", false);
        Add("player_shop_sales", "varchar", "BuyerName");
        Add("player_shop_sales", "tinyint", "Notified", false);
        Add("npc_script_state", "int", "PlayfieldId", false);
        Add("npc_script_state", "varchar", "NpcHash Name");
        Add("npc_script_state", "bigint", "ExpiresAtUtcTicks", false);
        Add("mail", "int", "MailId RecipientId SenderId ItemInstanceId", false);
        Add("mail", "varchar", "SenderName Subject");
        Add("mail", "text", "Body");
        Add("mail", "bigint", "Credits Cod", false);
        Add("mail", "tinyint", "Returned", false);
        Add("mail", "datetime", "SentAtUtc ReadAtUtc");
        Add("offline_tells", "bigint", "TellId", false);
        Add("offline_tells", "int", "RecipientId SenderId", false);
        Add("offline_tells", "varchar", "SenderName");
        Add("offline_tells", "mediumtext", "Message");
        Add("offline_tells", "tinyint", "Gm", false);
        Add("offline_tells", "datetime", "SentAtUtc");
        Add("lc_sites", "int", "PlayfieldId Site OrganizationId Side ControllerQuality PlantedBy ShieldDisabledBy LoserOrganizationId LoserSide", false);
        Add("lc_sites", "tinyint", "LostTerminated", false);
        Add("lc_sites", "bigint", "Version", false);
        Add("lc_sites", "datetime", "PlantedAtUtc LastOrgAttackUtc ShieldDisabledAtUtc LostAtUtc");
        Add("lc_towers", "bigint", "TowerId", false);
        Add("lc_towers", "int", "PlayfieldId Site TowerType ItemLowId ItemHighId ItemQuality PlantedBy", false);
        Add("lc_towers", "float", "PosX PosY PosZ");
        Add("lc_towers", "tinyint", "Pending", false);
        Add("lc_towers", "datetime", "CreatedAtUtc");
        Add("lc_contracts", "int", "OrganizationId Slot ItemLowId ItemHighId ItemQuality InstalledBy", false);
        Add("lc_contracts", "tinyint", "Pending", false);
        Add("lc_contracts", "datetime", "InstalledAtUtc");
        Add("login", "int", "Id Flags");
        Add("login", "varchar", "Username");
        return result.AsReadOnly();
    }
}
