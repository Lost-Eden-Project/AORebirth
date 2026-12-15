namespace ZoneEngine_New.Core.Network
{
    using LostEden.Protocol.Extensions;

    /// <summary>
    /// N3 type ids of Lost Eden's own messages, beyond the stock protocol: "LEI" + n. The messages themselves (client
    /// hello, team loot, bag names, player shops, open teams) are LostEden.Protocol.Extensions', the library the zone server and the
    /// Lost Eden client share (namespace LostEden.Protocol.Messages.N3Messages); 0x4C454901/02 are the ICC shop's,
    /// handled by its module. The stock client neither sends nor reads them; only a client that said hello is sent them.
    /// </summary>
    public static class ExtendedMessageType
    {
        /// <summary>Client to server: an updated client says it reads these messages (ClientHelloMessage).</summary>
        public const int ClientHello = LostEdenMessageType.ClientHello;

        /// <summary>Server to client: the team's loot mode (TeamLootModeMessage).</summary>
        public const int TeamLootMode = LostEdenMessageType.TeamLootMode;

        /// <summary>Server to client: a Need or Greed roll opened for an item (LootRollStartMessage).</summary>
        public const int LootRollStart = LostEdenMessageType.LootRollStart;

        /// <summary>Client to server: Need, Greed or Pass on an open roll (LootRollChoiceMessage).</summary>
        public const int LootRollChoice = LostEdenMessageType.LootRollChoice;

        /// <summary>Server to client: who won a roll and what everyone rolled (LootRollResultMessage).</summary>
        public const int LootRollResult = LostEdenMessageType.LootRollResult;

        /// <summary>Client to server: name (or clear the name of) one of the player's bags (BagNameSetMessage).</summary>
        public const int BagNameSet = LostEdenMessageType.BagNameSet;

        /// <summary>Server to client: a bag's stored name (BagNameMessage).</summary>
        public const int BagName = LostEdenMessageType.BagName;

        /// <summary>Client to server: a player shop action (PlayerShopActionMessage).</summary>
        public const int PlayerShopAction = LostEdenMessageType.PlayerShopAction;

        /// <summary>Server to client: a player shop's contents as the viewer may see them (PlayerShopViewMessage).</summary>
        public const int PlayerShopView = LostEdenMessageType.PlayerShopView;

        /// <summary>Server to client: how a player shop action went (PlayerShopResultMessage).</summary>
        public const int PlayerShopResult = LostEdenMessageType.PlayerShopResult;

        /// <summary>Server to client: a player shop terminal's name and owner (PlayerShopNameMessage).</summary>
        public const int PlayerShopName = LostEdenMessageType.PlayerShopName;

        /// <summary>Server to client: a player shop's rent, to its owner (PlayerShopRentMessage).</summary>
        public const int PlayerShopRent = LostEdenMessageType.PlayerShopRent;

        /// <summary>Server to client: open the market search for a Market Terminal (PlayerMarketOpenMessage).</summary>
        public const int PlayerMarketOpen = LostEdenMessageType.PlayerMarketOpen;

        /// <summary>Client to server: search every player shop (PlayerMarketSearchMessage).</summary>
        public const int PlayerMarketSearch = LostEdenMessageType.PlayerMarketSearch;

        /// <summary>Server to client: one page of a market search's matches (PlayerMarketResultsMessage).</summary>
        public const int PlayerMarketResults = LostEdenMessageType.PlayerMarketResults;

        /// <summary>Client to server: go to the market copy that holds a shop (PlayerMarketTravelMessage).</summary>
        public const int PlayerMarketTravel = LostEdenMessageType.PlayerMarketTravel;

        /// <summary>Server to client: how a market search or travel went (PlayerMarketResultMessage).</summary>
        public const int PlayerMarketResult = LostEdenMessageType.PlayerMarketResult;

        /// <summary>Client to server: an Open Teams action (OpenTeamActionMessage).</summary>
        public const int OpenTeamAction = LostEdenMessageType.OpenTeamAction;

        /// <summary>Server to client: a part of the Open Teams board (OpenTeamListMessage).</summary>
        public const int OpenTeamList = LostEdenMessageType.OpenTeamList;

        /// <summary>Server to client: the player's own listing (OpenTeamStateMessage).</summary>
        public const int OpenTeamState = LostEdenMessageType.OpenTeamState;

        /// <summary>Server to client: how an Open Teams action or request went (OpenTeamResultMessage).</summary>
        public const int OpenTeamResult = LostEdenMessageType.OpenTeamResult;

        /// <summary>Server to client, to a leader: a player asks to join (OpenTeamJoinRequestMessage).</summary>
        public const int OpenTeamJoinRequest = LostEdenMessageType.OpenTeamJoinRequest;
    }

    /// <summary>Registers Lost Eden's messages with the codec (once per process; safe to repeat).</summary>
    public static class ExtendedMessages
    {
        public static void Register()
        {
            LostEdenMessages.Register();
        }
    }
}
