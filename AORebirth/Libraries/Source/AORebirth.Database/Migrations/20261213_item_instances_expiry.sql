-- Add item_instances.ExpiresAtUtcTicks: when a temporary item stops existing (UTC DateTime ticks).
-- A SpawnItem function's TimeExist argument (seconds) sets it for an item spawned into an inventory: Sealed Inner
-- Sanctum Pass 207107 ("That pass will only exist for one minute", TimeExist 60), F-Grid's Data Receptacle, summoned
-- weapons and grid armor. NULL (every existing row) never expires. Safe to re-run.

SET @col_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.COLUMNS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'item_instances'
		AND COLUMN_NAME = 'ExpiresAtUtcTicks'
);

SET @sql := IF(@col_exists = 0,
	'ALTER TABLE `item_instances` ADD COLUMN `ExpiresAtUtcTicks` BIGINT NULL DEFAULT NULL AFTER `Source`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;
