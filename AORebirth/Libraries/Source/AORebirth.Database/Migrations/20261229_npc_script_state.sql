-- Timed flags an NPC keeps across playfield unloads, zone restarts and zone swaps: Elliot Fairlane's reward window after a
-- hand-in. Set by a dialog's {npcflag NAME SECONDS}, in the transaction that takes the hand-in's item.
--
-- ExpiresAtUtcTicks (.NET UTC ticks) only ever moves later, so writes from different players' lanes may land in any order.
-- One row per NPC hash, playfield and flag name; an expired row means "not set" and is reused by the next hand-in.
-- Additive: no existing table or row is changed.

CREATE TABLE IF NOT EXISTS `npc_script_state` (
    `PlayfieldId` INT NOT NULL,
    `NpcHash` VARCHAR(32) NOT NULL,
    `Name` VARCHAR(32) NOT NULL,
    `ExpiresAtUtcTicks` BIGINT NOT NULL,
    PRIMARY KEY (`PlayfieldId`, `NpcHash`, `Name`)
)
COMMENT='Timed flags of NPCs (dialog npcflag)'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
ENGINE=InnoDB;
