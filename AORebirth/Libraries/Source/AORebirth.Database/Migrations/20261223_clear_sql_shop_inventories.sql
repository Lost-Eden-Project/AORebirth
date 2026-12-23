-- Shops no longer read their stock from SQL: every shop rolls its item record's own list (items.dat ShopInventory).
-- Clears the old vendor placements, vendor templates and stock rows; the tables stay (startup checks require them).
-- Safe to re-run.

DELETE FROM `vendors`;
DELETE FROM `vendortemplate`;
DELETE FROM `shopinventorytemplates`;
