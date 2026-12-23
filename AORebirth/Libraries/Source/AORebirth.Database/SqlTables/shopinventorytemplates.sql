CREATE TABLE  `shopinventorytemplates` (
  `Id` int(32) unsigned NOT NULL AUTO_INCREMENT,
  `Hash` varchar(100) NOT NULL,
  `LowId` int(32) DEFAULT NULL,
  `HighId` int(32) DEFAULT NULL,
  `MinQl` int(32) DEFAULT NULL,
  `MaxQl` int(32) DEFAULT NULL,
  `MultipleCount` int(32) DEFAULT NULL,
  `AdminDescription`varchar(256) NOT NULL DEFAULT '""',
  `Active` int(1) DEFAULT NULL,
  PRIMARY KEY (`Id`,`HASH`)
) ENGINE=MyISAM AUTO_INCREMENT=313745 DEFAULT CHARSET=latin1;

-- No rows: a shop's stock is its own item record's list (items.dat ShopInventory), rolled from the item hashes. The
-- table stays because the engines' startup checks still require it.
