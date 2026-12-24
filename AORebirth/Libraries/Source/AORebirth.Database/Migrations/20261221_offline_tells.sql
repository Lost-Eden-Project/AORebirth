-- Offline tells: a tell sent to a character who is not on chat waits here and reaches them at their next chat login.
--
-- One row per tell. RecipientId is the character it waits for; the chat engine takes all of a recipient's rows in one
-- transaction (read, then delete up to the last read TellId) when that character logs in, so a tell is delivered once.
-- SenderName is the sender's name when it was sent, so the recipient's client can show it even if the sender is gone.
-- Gm is 1 when the sender was a GM (the line shows as a GM tell). A recipient holds at most a fixed number of tells,
-- and a sender has at most a fixed number waiting across every recipient; the chat engine enforces both on insert.
--
-- Additive and safe to re-run.

CREATE TABLE IF NOT EXISTS `offline_tells` (
    `TellId` BIGINT NOT NULL AUTO_INCREMENT,
    `RecipientId` INT NOT NULL,
    `SenderId` INT NOT NULL,
    `SenderName` VARCHAR(32) NOT NULL,
    `Message` MEDIUMTEXT NOT NULL,
    `Gm` TINYINT NOT NULL DEFAULT 0,
    `SentAtUtc` DATETIME(6) NOT NULL,
    PRIMARY KEY (`TellId`),
    KEY `IX_offline_tells_recipient` (`RecipientId`, `TellId`),
    KEY `IX_offline_tells_sender` (`SenderId`)
)
COMMENT='Tells waiting for a character who was offline when they were sent'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;
