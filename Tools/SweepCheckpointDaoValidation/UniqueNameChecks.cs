namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using MySqlConnector;

    internal static partial class Program
    {
        // 20261223_unique_character_names.sql on names that already collide, twice, then two creations racing for one name.
        private static void ValidateUniqueCharacterNames(string connectionString)
        {
            string migration = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "AORebirth", "Libraries", "Source",
                "AORebirth.Database", "Migrations", "20261223_unique_character_names.sql"));
            using (MySqlConnection connection = Open(connectionString + ";Allow User Variables=true"))
            {
                AddNamed(connection, null, 70001, "Trader");
                AddNamed(connection, null, 70002, "trader");
                AddNamed(connection, null, 70003, "Trader");
                AddNamed(connection, null, 70004, "Longestname1");
                AddNamed(connection, null, 70005, "Longestname1");
                AddNamed(connection, null, 70006, "Trader70003"); // The new name of 70003 is already this one's.
                AddNamed(connection, null, 70007, "Loner");
                for (int run = 0; run < 2; run++)
                {
                    using (var command = new MySqlCommand(migration, connection))
                        command.ExecuteNonQuery();
                    Require(NameOf(connection, 70001) == "Trader" && NameOf(connection, 70004) == "Longestname1", "the-oldest-keeps-its-name-" + run);
                    Require(NameOf(connection, 70002) == "trader70002" && NameOf(connection, 70003) == "Trader70003", "later-ones-get-their-id-" + run);
                    Require(NameOf(connection, 70005) == "Longest70005", "a-long-name-is-cut-to-twelve-" + run);
                    Require(NameOf(connection, 70006) == "Trader770006", "a-taken-new-name-moves-on-" + run);
                    Require(NameOf(connection, 70007) == "Loner", "a-single-name-is-left-alone-" + run);
                }
            }

            using (MySqlConnection first = Open(connectionString))
            using (MySqlConnection second = Open(connectionString))
            using (MySqlTransaction winning = first.BeginTransaction())
            using (MySqlTransaction losing = second.BeginTransaction())
            {
                AddNamed(first, winning, 70011, "Racer");
                Task late = Task.Run(() => AddNamed(second, losing, 70012, "RACER"));
                Thread.Sleep(300);
                Require(!late.IsCompleted, "the-second-creation-waits-for-the-first");
                winning.Commit();
                Expect<MySqlException>(() => late.GetAwaiter().GetResult(), "the-second-creation-is-refused");
                losing.Rollback();
            }
            Require(Scalar(connectionString, "SELECT COUNT(*) FROM characters WHERE Name='Racer'") == 1, "one-character-has-the-name");
        }

        private static void AddNamed(MySqlConnection connection, MySqlTransaction transaction, int id, string name)
        {
            using (var command = new MySqlCommand(
                       "INSERT INTO characters (Id, Username, Name, FirstName, LastName, playfield, X, Y, Z, HeadingX, HeadingY, HeadingZ, HeadingW) "
                       + "VALUES (@Id, 'validation_account', @Name, '', '', 1, 0, 0, 0, 0, 0, 0, 1)", connection, transaction))
            {
                command.Parameters.AddWithValue("@Id", id);
                command.Parameters.AddWithValue("@Name", name);
                command.ExecuteNonQuery();
            }
        }

        private static string NameOf(MySqlConnection connection, int id)
        {
            using (var command = new MySqlCommand("SELECT Name FROM characters WHERE Id=" + id, connection))
                return (string)command.ExecuteScalar();
        }
    }
}
