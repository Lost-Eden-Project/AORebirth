-- Notum Wars: a site whose owners terminated their own controller (/tower terminate).
--
-- Retail (patch "Upgrade: Missions", 2003): the organization that terminated can not plant a controller in the area for
-- 2 hours, and no organization of the same side for 1 hour. LostTerminated marks a site freed that way; LoserSide is the
-- side of the organization that freed it (or lost it).
--
-- Additive and safe to re-run.

SET @has_terminated := (SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
    WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'lc_sites' AND COLUMN_NAME = 'LostTerminated');
SET @sql := IF(@has_terminated = 0,
    'ALTER TABLE `lc_sites` ADD COLUMN `LostTerminated` TINYINT(1) NOT NULL DEFAULT 0 AFTER `LoserOrganizationId`, ADD COLUMN `LoserSide` INT NOT NULL DEFAULT 0 AFTER `LostTerminated`',
    'SELECT 1');
PREPARE statement FROM @sql;
EXECUTE statement;
DEALLOCATE PREPARE statement;
