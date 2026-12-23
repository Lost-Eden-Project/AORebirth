namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Interfaces.Persistence.Characters;
    using MySqlConnector;

    internal static partial class Program
    {
        // A trade stores what else its characters changed (experience, a negative faction standing) with the items and
        // credits, or none of it.
        private static void ValidateTradeStats(string connectionString)
        {
            const int cash = 61, experience = 52, faction = 570;
            var dao = new MySqlCharacterPersistenceDao(() => new MySqlConnection(connectionString));
            ItemCreditMutationData Trade(int credits, params CharacterStatData[] stats) => new ItemCreditMutationData
            {
                Characters = new List<CharacterCreditData>
                {
                    new CharacterCreditData { CharacterId = ArtifactOwner, Cash = credits, FinalStats = stats }
                }
            };

            dao.CommitItemCredits(Trade(950, new CharacterStatData { StatId = experience, StatValue = 1234 },
                new CharacterStatData { StatId = faction, StatValue = -40 }));
            Require(TradeStat(connectionString, cash) == 950 && TradeStat(connectionString, experience) == 1234
                && TradeStat(connectionString, faction) == -40, "trade-stores-its-credits-and-the-other-changed-stats");

            Expect<ArgumentException>(() => dao.CommitItemCredits(Trade(900, new CharacterStatData { StatId = cash, StatValue = 5000 })),
                "trade-refuses-a-second-credits-value");
            Require(TradeStat(connectionString, cash) == 950, "refused-trade-stores-nothing");

            dao.CommitItemCredits(Trade(940));
            Require(TradeStat(connectionString, cash) == 940 && TradeStat(connectionString, experience) == 1234, "trade-without-other-stats-leaves-them");
        }

        private static int TradeStat(string connectionString, int stat)
        {
            using (var connection = new MySqlConnection(connectionString))
            {
                connection.Open();
                using (MySqlCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT StatValue FROM stats WHERE Instance=" + ArtifactOwner.ToString(CultureInfo.InvariantCulture)
                        + " AND StatId=" + stat.ToString(CultureInfo.InvariantCulture);
                    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
            }
        }
    }
}
