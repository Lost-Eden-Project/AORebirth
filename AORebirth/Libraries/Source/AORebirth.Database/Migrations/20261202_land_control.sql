-- Notum Wars land control: tower sites, their towers and organization contracts.
--
-- lc_sites has one row per tower site ever written, keyed by its playfield and its site number (LandControl.json); a
-- site nobody holds has no OrganizationId. The controller's quality and plant time fix the site's field type and its
-- daily gas cycle. LastOrgAttackUtc is the owning organization's latest attack on another site: its sites stay at 25%
-- gas for a while after it. ShieldDisabledAtUtc marks a defence shield an Emergency Defense Shield Neutralizer took down
-- (it stays down until the site's gas returns to 75%). LostAtUtc and LoserOrganizationId time the replant delays.
-- Version grows with every change, so every zone instance knows which sites to read again.
--
-- lc_towers holds every tower of a site, the controller (TowerType 1) included. A Pending tower holds its place while the
-- planter's tower item is taken; it stands once confirmed. Losing the controller takes every tower of the site with it.
--
-- lc_contracts holds the universal advantages an organization installed in its contract container (30 slots).
--
-- Additive and safe to re-run.

CREATE TABLE IF NOT EXISTS `lc_sites` (
    `PlayfieldId` INT NOT NULL,
    `Site` INT NOT NULL,
    `OrganizationId` INT NULL,
    `Side` INT NOT NULL DEFAULT 0,
    `ControllerQuality` INT NOT NULL DEFAULT 0,
    `PlantedAtUtc` DATETIME(6) NULL,
    `PlantedBy` INT NULL,
    `LastOrgAttackUtc` DATETIME(6) NULL,
    `ShieldDisabledAtUtc` DATETIME(6) NULL,
    `ShieldDisabledBy` INT NULL,
    `LostAtUtc` DATETIME(6) NULL,
    `LoserOrganizationId` INT NULL,
    `Version` BIGINT NOT NULL DEFAULT 0,
    PRIMARY KEY (`PlayfieldId`, `Site`),
    KEY `IX_lc_sites_organization` (`OrganizationId`)
)
COMMENT='Notum Wars tower sites; Version grows with every change'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS `lc_towers` (
    `TowerId` BIGINT NOT NULL AUTO_INCREMENT,
    `PlayfieldId` INT NOT NULL,
    `Site` INT NOT NULL,
    `TowerType` INT NOT NULL,
    `ItemLowId` INT NOT NULL,
    `ItemHighId` INT NOT NULL,
    `ItemQuality` INT NOT NULL,
    `PosX` FLOAT NOT NULL,
    `PosY` FLOAT NOT NULL,
    `PosZ` FLOAT NOT NULL,
    `PlantedBy` INT NOT NULL,
    `Pending` TINYINT(1) NOT NULL DEFAULT 1,
    `CreatedAtUtc` DATETIME(6) NOT NULL,
    PRIMARY KEY (`TowerId`),
    KEY `IX_lc_towers_site` (`PlayfieldId`, `Site`),
    KEY `IX_lc_towers_planter` (`PlantedBy`),
    CONSTRAINT `FK_lc_towers_site` FOREIGN KEY (`PlayfieldId`, `Site`)
        REFERENCES `lc_sites` (`PlayfieldId`, `Site`) ON DELETE CASCADE
)
COMMENT='Towers of Notum Wars sites; Pending holds the place until the tower item is taken'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS `lc_contracts` (
    `OrganizationId` INT NOT NULL,
    `Slot` INT NOT NULL,
    `ItemLowId` INT NOT NULL,
    `ItemHighId` INT NOT NULL,
    `ItemQuality` INT NOT NULL,
    `InstalledBy` INT NOT NULL,
    `InstalledAtUtc` DATETIME(6) NOT NULL,
    `Pending` TINYINT(1) NOT NULL DEFAULT 1,
    PRIMARY KEY (`OrganizationId`, `Slot`),
    CONSTRAINT `CK_lc_contracts_slot` CHECK (`Slot` >= 0 AND `Slot` < 30)
)
COMMENT='Universal advantages installed in an organization contract container; Pending until the item is taken'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;
