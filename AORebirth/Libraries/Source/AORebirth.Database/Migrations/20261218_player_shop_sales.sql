-- Player shop sales: what each shop sold, to whom and for how much, so its owner is told of every sale (at once when
-- online, else at their next login) and can page through the shop's recent sales at its booth.
--
-- One row per stored sale, inserted in the buyer's sale transaction (the same one that moves the item and credits the
-- shop's Balance), so a sale that did not store leaves no row. The item is described by value (LowId, HighId, Quality,
-- StackCount): it belongs to the buyer now and its item_instances row is not referenced. BuyerName is the buyer's name
-- at the sale. SoldAt is Unix seconds (UTC).
--
-- Notified is 0 until the owner is told: a zone claims an owner's unnotified rows (reads and marks them in one
-- transaction), so every sale is announced once, whichever zone instance the owner is on.
--
-- Bounded: each sale transaction deletes the shop's rows beyond the newest Gameplay.json playerShops.salesHistory
-- (default 100), and giving a shop up deletes its rows.
--
-- Additive and safe to re-run.

CREATE TABLE IF NOT EXISTS `player_shop_sales` (
    `SaleId` BIGINT NOT NULL AUTO_INCREMENT,
    `ShopId` INT NOT NULL,
    `OwnerId` INT NOT NULL,
    `BuyerId` INT NOT NULL,
    `BuyerName` VARCHAR(32) NOT NULL,
    `LowId` INT NOT NULL,
    `HighId` INT NOT NULL,
    `Quality` INT NOT NULL,
    `StackCount` INT NOT NULL,
    `Price` INT NOT NULL,
    `SoldAt` BIGINT NOT NULL,
    `Notified` TINYINT NOT NULL DEFAULT 0,
    PRIMARY KEY (`SaleId`),
    KEY `IX_player_shop_sales_shop` (`ShopId`, `SaleId`),
    KEY `IX_player_shop_sales_unnotified` (`OwnerId`, `Notified`, `SaleId`),
    CONSTRAINT `CK_player_shop_sales_price` CHECK (`Price` > 0)
)
COMMENT='Recent sales of each player shop, kept for its owner''s notices and history'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
ENGINE=InnoDB;
