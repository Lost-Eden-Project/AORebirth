-- Raid locks (PlayfieldRules.json RaidLockHours): one row per character and raid playfield, naming the raid the character
-- may be in until an absolute UTC expiry, so logging out does not pause it. Additive and safe to re-run.

CREATE TABLE IF NOT EXISTS `characterraidlocks` (
	`CharacterId` INT(32) NOT NULL,
	`PlayfieldId` INT(32) NOT NULL,
	`RaidId` INT(32) NOT NULL,
	`ExpiresAtUtcTicks` BIGINT(20) NOT NULL,
	PRIMARY KEY (`CharacterId`, `PlayfieldId`)
)
COLLATE='latin1_general_ci'
ENGINE=InnoDB;
