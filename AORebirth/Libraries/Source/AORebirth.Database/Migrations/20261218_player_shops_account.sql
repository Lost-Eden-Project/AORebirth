-- Player shops belong to login accounts: one shop per account, run by every character of the account.
--
-- AccountId (login.Id) is the account a shop belongs to; UX_player_shops_account allows one shop per account, so two
-- characters of one account renting at once (on any two zone instances) cannot both store. OwnerId stays the character
-- that rented the shop (its label's name) and is no longer unique: a character may have an older character-only shop
-- (below) beside its account's shop.
--
-- Existing shops: each account's earliest rented shop becomes its account shop. A shop the account cannot take (the
-- account already has one, or its character has no login row) keeps AccountId NULL and lapses: its booth is free, and
-- its items and balance stay stored for the renting character to take back and give the shop up. Safe to re-run: an
-- account that holds a shop is given no other.

SET @col_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.COLUMNS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND COLUMN_NAME = 'AccountId'
);

SET @sql := IF(@col_exists = 0,
	'ALTER TABLE `player_shops` ADD COLUMN `AccountId` INT NULL DEFAULT NULL AFTER `OwnerId`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

-- DISTINCT keeps the derived table materialized, so player_shops may be read while it is updated.
UPDATE `player_shops` s
JOIN (
	SELECT DISTINCT s2.`ShopId`, l.`Id` AS `AccountId`
	FROM `player_shops` s2
	JOIN `characters` c ON c.`Id` = s2.`OwnerId`
	JOIN `login` l ON l.`Username` = c.`Username`
	WHERE s2.`AccountId` IS NULL
		AND NOT EXISTS (SELECT 1 FROM `player_shops` held WHERE held.`AccountId` = l.`Id`)
		AND s2.`ShopId` = (
			SELECT s3.`ShopId`
			FROM `player_shops` s3
			JOIN `characters` c3 ON c3.`Id` = s3.`OwnerId`
			WHERE c3.`Username` = c.`Username` AND s3.`AccountId` IS NULL
			ORDER BY s3.`RentedAtUtc`, s3.`ShopId`
			LIMIT 1)
) pick ON pick.`ShopId` = s.`ShopId`
SET s.`AccountId` = pick.`AccountId`;

UPDATE `player_shops`
SET `PlayfieldId` = NULL, `TerminalInstance` = NULL, `LapsedAtUtc` = UTC_TIMESTAMP(6)
WHERE `AccountId` IS NULL AND `PlayfieldId` IS NOT NULL;

SET @idx_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.STATISTICS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND INDEX_NAME = 'UX_player_shops_owner'
);

SET @sql := IF(@idx_exists > 0,
	'ALTER TABLE `player_shops` DROP INDEX `UX_player_shops_owner`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

SET @idx_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.STATISTICS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND INDEX_NAME = 'IX_player_shops_owner'
);

SET @sql := IF(@idx_exists = 0,
	'ALTER TABLE `player_shops` ADD INDEX `IX_player_shops_owner` (`OwnerId`)',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

SET @idx_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.STATISTICS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND INDEX_NAME = 'UX_player_shops_account'
);

SET @sql := IF(@idx_exists = 0,
	'ALTER TABLE `player_shops` ADD UNIQUE INDEX `UX_player_shops_account` (`AccountId`)',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

ALTER TABLE `player_shops` COMMENT='Rented player shop booths; one per login account, run by every character of the account';
