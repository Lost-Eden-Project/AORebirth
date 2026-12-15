-- Player market rent: a shop pays rent every period from its balance, and one that cannot pay lapses.
--
-- PaidUntil (Unix seconds) is when the rent paid runs out. Renting pays the first period; each later one is taken from
-- the shop's Balance when it falls due, and the owner may pay periods ahead from their credits. A shop whose balance
-- cannot pay its rent lapses: PlayfieldId and TerminalInstance become NULL (its booth is free to rent again) and
-- LapsedAtUtc is set, while its items and Balance stay stored under its ShopId for its owner to reclaim or reopen.
--
-- Shops now stand in copies of the market (playfield ids 0x7C000001 up to the team copies at 0x7D000000). Every shop
-- rented at a booth outside a copy (the market playfield itself) lapses here, so its owner reopens it in a copy.
-- Existing shops are paid up for seven days. Safe to re-run.

SET @col_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.COLUMNS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND COLUMN_NAME = 'PaidUntil'
);

SET @sql := IF(@col_exists = 0,
	'ALTER TABLE `player_shops` ADD COLUMN `PaidUntil` BIGINT NOT NULL DEFAULT 0 AFTER `RentedAtUtc`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

SET @col_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.COLUMNS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'player_shops'
		AND COLUMN_NAME = 'LapsedAtUtc'
);

SET @sql := IF(@col_exists = 0,
	'ALTER TABLE `player_shops` ADD COLUMN `LapsedAtUtc` DATETIME(6) NULL DEFAULT NULL AFTER `PaidUntil`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

ALTER TABLE `player_shops` MODIFY COLUMN `PlayfieldId` INT NULL, MODIFY COLUMN `TerminalInstance` INT NULL;

UPDATE `player_shops` SET `PaidUntil` = UNIX_TIMESTAMP() + 604800 WHERE `PaidUntil` = 0;

UPDATE `player_shops`
SET `PlayfieldId` = NULL, `TerminalInstance` = NULL, `LapsedAtUtc` = UTC_TIMESTAMP(6)
WHERE `PlayfieldId` IS NOT NULL AND (`PlayfieldId` <= 2080374784 OR `PlayfieldId` >= 2097152000);
