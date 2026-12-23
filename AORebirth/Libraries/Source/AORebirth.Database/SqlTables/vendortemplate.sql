CREATE TABLE `vendortemplate` (
  `Hash` varchar(7) NOT NULL,
  `Lvl` int(32) NOT NULL DEFAULT '1',
  `Name` varchar(256) NOT NULL DEFAULT "",
  `ItemTemplate` int(32) NOT NULL DEFAULT '0',
  `ShopInvHash` varchar(4) NOT NULL,
  `MinQl` int(32) DEFAULT '1',
  `MaxQl` int(32) DEFAULT '1',
  `Id` int(32) unsigned NOT NULL AUTO_INCREMENT,
  `Buy` float(3,2) NOT NULL default '0.05', -- Price Modifiere Sell item to Shop
  `Sell` float(3,2) NOT NULL default '1.00', -- Price Modifiere Buy item from Shop
  `Skill` int(3) DEFAULT '161', -- Skill that change the Basic Price of a Item CompLiter(161) for Machines, Psychology(162) for Humans (SL Garden Shops)
  PRIMARY KEY (`ID`,`Hash`) USING BTREE
) ENGINE=MyISAM DEFAULT CHARSET=latin1;

-- No rows: a shop's stock is its own item record's list (items.dat ShopInventory), rolled from the item hashes. The
-- table stays because the engines' startup checks still require it.
