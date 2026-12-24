-- One character per name. Two accounts creating the same name at the same moment both passed the login server's check,
-- and mail, tells and invites by name could then reach the wrong one.
--
-- Existing duplicates: the oldest character (lowest Id) keeps the name. Each later one gets its own Id at the end, cut to
-- the client's 12 characters (Trader, Id 1234: Trader1234). Names compare as the column does, without regard to case.
-- Run twice, as a new name may be one another character already has. Safe to re-run: nothing is renamed without a duplicate.

UPDATE `characters` c
JOIN (SELECT `Name`, MIN(`Id`) AS `KeptId` FROM `characters` GROUP BY `Name` HAVING COUNT(*) > 1) d
	ON d.`Name` = c.`Name` AND c.`Id` <> d.`KeptId`
SET c.`Name` = CONCAT(LEFT(c.`Name`, 12 - CHAR_LENGTH(c.`Id`)), c.`Id`);

UPDATE `characters` c
JOIN (SELECT `Name`, MIN(`Id`) AS `KeptId` FROM `characters` GROUP BY `Name` HAVING COUNT(*) > 1) d
	ON d.`Name` = c.`Name` AND c.`Id` <> d.`KeptId`
SET c.`Name` = CONCAT(LEFT(c.`Name`, 12 - CHAR_LENGTH(c.`Id`)), c.`Id`);

SET @idx_exists := (
	SELECT COUNT(*)
	FROM INFORMATION_SCHEMA.STATISTICS
	WHERE TABLE_SCHEMA = DATABASE()
		AND TABLE_NAME = 'characters'
		AND INDEX_NAME = 'UX_characters_name'
);

SET @sql := IF(@idx_exists = 0,
	'ALTER TABLE `characters` ADD UNIQUE INDEX `UX_characters_name` (`Name`)',
	'SELECT 1');

PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;
