-- Organization renames: when the leader last changed the name, so the next change can be refused until the cooldown
-- (Organizations.json, Name.RenameCooldownDays) has passed.
--
-- NULL: never renamed. Existing organizations start as NULL and may rename once straight away. Safe to re-run.

SET @col_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.COLUMNS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'org_organizations'
		AND COLUMN_NAME = 'NameChangedAtUtc'
);

SET @sql := IF(@col_exists = 0,
	'ALTER TABLE `org_organizations` ADD COLUMN `NameChangedAtUtc` DATETIME(6) NULL DEFAULT NULL AFTER `CreatedAtUtc`',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;
