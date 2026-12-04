-- GM roles: which staff roles each login account holds. The roles themselves (their permissions and the GmLevel they
-- give) are defined in Config/GmRoles.json; the engines resolve an account's rows against it. login.GM is no longer read
-- for authorization.
--
-- Seeded once from login.GM so every current GM keeps exactly the access the old GM level bands gave:
--   GM 1-99 -> gamemaster, GM 100-999 -> senior_gm, GM 1000 and above -> admin.
-- Their GmLevel stat becomes the role's (1, 100 or 1000), so an account at another level, e.g. 511, is set to its band's.
--
-- Additive: login.GM is left as it is. INSERT IGNORE on the (AccountId, Role) key never duplicates or overwrites a row
-- (note that running the seed again would give back a seeded role revoked since).

CREATE TABLE IF NOT EXISTS `account_gm_roles` (
    `AccountId` INT NOT NULL,
    `Role` VARCHAR(32) NOT NULL,
    `GrantedAtUtc` DATETIME(6) NOT NULL,
    `GrantedBy` VARCHAR(64) NOT NULL,
    PRIMARY KEY (`AccountId`, `Role`)
)
COMMENT='GM roles held by each login account; the roles are defined in Config/GmRoles.json'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
ENGINE=InnoDB;

INSERT IGNORE INTO `account_gm_roles` (`AccountId`, `Role`, `GrantedAtUtc`, `GrantedBy`)
SELECT `Id`, 'gamemaster', UTC_TIMESTAMP(6), 'migration:login.GM' FROM `login` WHERE `GM` BETWEEN 1 AND 99;

INSERT IGNORE INTO `account_gm_roles` (`AccountId`, `Role`, `GrantedAtUtc`, `GrantedBy`)
SELECT `Id`, 'senior_gm', UTC_TIMESTAMP(6), 'migration:login.GM' FROM `login` WHERE `GM` BETWEEN 100 AND 999;

INSERT IGNORE INTO `account_gm_roles` (`AccountId`, `Role`, `GrantedAtUtc`, `GrantedBy`)
SELECT `Id`, 'admin', UTC_TIMESTAMP(6), 'migration:login.GM' FROM `login` WHERE `GM` >= 1000;
