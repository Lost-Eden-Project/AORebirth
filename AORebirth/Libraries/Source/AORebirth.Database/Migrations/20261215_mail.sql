-- Mail: letters a character sends another from a mail terminal (they replace the GMI as the way to send items and
-- credits to a player who is not there).
--
-- One row per letter, keyed by its MailId: an item instance id the zone allocated, so every zone instance hands out
-- distinct ones. RecipientId is the character whose mailbox holds it; only that character's transaction changes it, and
-- a send only inserts. SenderId is the character it came from, 0 for the mail system (a cash-on-delivery payment).
--
-- A letter's item stays in item_instances, keeping its InstanceId: ContainerType 0xC773 (the Mail Terminal identity
-- type), ContainerInstance the MailId, ContainerPlacement 0. ItemInstanceId names it, and is NULL once it is taken.
-- Credits are credits for the reader; Cod is what the reader pays to take the item (the payment goes to the sender as a
-- letter of its own). A letter carries one or the other, and a charge only with an item.
--
-- A returned letter (Returned 1) changes hands with what it holds; it cannot be returned again. A letter that holds
-- nothing is deleted some days after SentAtUtc (IX_mail_sent); a letter that holds anything never expires.
--
-- Additive and safe to re-run.

CREATE TABLE IF NOT EXISTS `mail` (
    `MailId` INT NOT NULL,
    `RecipientId` INT NOT NULL,
    `SenderId` INT NOT NULL,
    `SenderName` VARCHAR(32) NOT NULL,
    `Subject` VARCHAR(128) NOT NULL,
    `Body` TEXT NOT NULL,
    `Credits` BIGINT NOT NULL DEFAULT 0,
    `Cod` BIGINT NOT NULL DEFAULT 0,
    `ItemInstanceId` INT NULL,
    `Returned` TINYINT NOT NULL DEFAULT 0,
    `SentAtUtc` DATETIME(6) NOT NULL,
    `ReadAtUtc` DATETIME(6) NULL,
    PRIMARY KEY (`MailId`),
    UNIQUE KEY `UX_mail_item` (`ItemInstanceId`),
    KEY `IX_mail_recipient` (`RecipientId`, `SentAtUtc`),
    KEY `IX_mail_sent` (`SentAtUtc`),
    CONSTRAINT `CK_mail_credits` CHECK (`Credits` >= 0),
    CONSTRAINT `CK_mail_cod` CHECK (`Cod` >= 0 AND (`Cod` = 0 OR (`ItemInstanceId` IS NOT NULL AND `Credits` = 0)))
)
COMMENT='Letters in mailboxes; a letter''s item is item_instances ContainerType 0xC773, ContainerInstance MailId'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;
