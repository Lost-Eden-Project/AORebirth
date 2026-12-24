using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using AORebirth.Core.GameData;
using AORebirth.Database.Dao;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.CharacterCreation;
using LoginEngine.CharacterCreation;
using LoginEngine.Packets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySqlConnector;

namespace ZoneEngine_New.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CharacterCreationTests
{
    string directory = null!;
    string? previousOverride;
    object? previousCache;
    static FieldInfo Cache => typeof(NewCharacterStats).GetField("current", BindingFlags.Static | BindingFlags.NonPublic)!;
    static string DefaultFile => Path.Combine(AppContext.BaseDirectory, "GameData", "NewCharacter.json");
    string FilePath => Path.Combine(directory, "NewCharacter.json");

    [TestInitialize]
    public void Initialize()
    {
        directory = Path.Combine(Path.GetTempPath(), "aorebirth-character-creation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        previousCache = Cache.GetValue(null);
        Cache.SetValue(null, null);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Cache.SetValue(null, previousCache);
        Environment.SetEnvironmentVariable(GameDataPaths.EnvironmentVariableName, previousOverride);
        Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public void NoOverrideLoadsTheFileBesideTheRuntime()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.EnvironmentVariableName, null);
        Assert.AreEqual(Path.GetDirectoryName(DefaultFile), GameDataPaths.ResolveRuntimeRoot());
        NewCharacterStats starter = NewCharacterStats.Current;
        Assert.IsTrue(starter.StartLocation.Playfield > 0);
        Assert.IsTrue(starter.Stats.Single(s => s.Stat == 54).Value > 0);
        foreach (int breed in new[] { 1, 2, 3, 4 })
            Assert.IsNotNull(starter.AbilitiesFor(breed));
    }

    [DataTestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void EveryPlayerBreedLoadsItsAuthoredAbilities(int breed)
    {
        NewCharacterStats starter = NewCharacterStats.Load(DefaultFile);
        JsonObject authored = JsonNode.Parse(File.ReadAllText(DefaultFile))!["Breeds"]!.AsArray()
            .Select(n => n!.AsObject()).Single(n => n["Breed"]!.GetValue<int>() == breed);
        BreedAbilities abilities = starter.AbilitiesFor(breed);
        CollectionAssert.AreEqual(new[] { "Strength", "Psychic", "Sense", "Intelligence", "Stamina", "Agility" }
            .Select(name => authored[name]!.GetValue<int>()).ToArray(), abilities.ToLegacyOrder());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedCurrentLoadCanRecoverAfterTheFileIsCorrected(bool malformed)
    {
        Environment.SetEnvironmentVariable(GameDataPaths.EnvironmentVariableName, directory);
        if (malformed) File.WriteAllText(FilePath, "{broken-json");
        if (malformed) Assert.ThrowsExactly<InvalidDataException>(() => _ = NewCharacterStats.Current);
        else Assert.ThrowsExactly<FileNotFoundException>(() => _ = NewCharacterStats.Current);
        Assert.IsNull(Cache.GetValue(null));

        File.Copy(DefaultFile, FilePath, overwrite: true);
        NewCharacterStats starter = NewCharacterStats.Current;
        Assert.IsNotNull(starter.AbilitiesFor(4));
        Assert.AreSame(starter, Cache.GetValue(null));
    }

    [TestMethod]
    public void SuccessfulCurrentLoadDoesNotReadTheFileAgain()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.EnvironmentVariableName, directory);
        File.Copy(DefaultFile, FilePath);
        NewCharacterStats starter = NewCharacterStats.Current;
        File.WriteAllText(FilePath, "{now-invalid");
        Assert.AreSame(starter, NewCharacterStats.Current);
    }

    [TestMethod]
    public void AllExpansionsContainsEveryDefinedIndividualFlag()
    {
        int[] flags = Enum.GetValues<Expansions>().Where(value => value != Expansions.All)
            .Select(value => (int)value).ToArray();
        Assert.AreEqual(11, flags.Length);
        Assert.IsTrue(flags.All(value => value > 0 && (value & (value - 1)) == 0));
        Assert.AreEqual(2047, (int)Expansions.All);
        Assert.AreEqual(flags.Aggregate(0, (all, flag) => all | flag), (int)Expansions.All);
    }

    [DataTestMethod]
    [DataRow("0", "0")]
    [DataRow("127", "1")]
    [DataRow("2047", "511")]
    public void ConsoleAccountCreationAlwaysGrantsAllExpansionsAndPreservesOtherFields(string expansions, string gm)
    {
        string[] arguments = { "adduser", "ConsoleFixture", "Console-Password-123!", "8", expansions, gm,
            "console@example.test", "First", "Last" };
        Type program = typeof(CharacterName).Assembly.GetType("LoginEngine.Program", throwOnError: true)!;
        MethodInfo create = program.GetMethod("CreateAccountData", BindingFlags.Static | BindingFlags.NonPublic)!;
        var account = (DBLoginData)create.Invoke(null, new object[] { arguments })!;

        Assert.AreEqual((int)Expansions.All, account.Expansions);
        Assert.AreEqual(arguments[1], account.Username);
        Assert.AreEqual(8, account.AllowedCharacters);
        Assert.AreEqual(arguments[6], account.Email);
        Assert.AreEqual(arguments[7], account.FirstName);
        Assert.AreEqual(arguments[8], account.LastName);
        Assert.AreEqual(int.Parse(gm), account.GM);
        Assert.AreEqual(0, account.Flags);
        Assert.AreEqual(0, account.AccountFlags);
        Assert.IsFalse(string.IsNullOrEmpty(account.Password));
        Assert.AreNotEqual(arguments[2], account.Password);
    }

    [DataTestMethod]
    [DataRow("Stats")]
    [DataRow("Breeds")]
    [DataRow("StartLocation")]
    [DataRow("X")]
    [DataRow("Level")]
    [DataRow("NanoPool")]
    [DataRow("BodyDevelopment")]
    [DataRow("DuplicateStat")]
    [DataRow("DuplicateBreed")]
    [DataRow("EmptyBreeds")]
    [DataRow("ZeroAbility")]
    [DataRow("ZeroLevel")]
    [DataRow("ZeroPlayfield")]
    public void IncompleteCreationDataIsRejected(string defect)
    {
        JsonObject data = JsonNode.Parse(File.ReadAllText(DefaultFile))!.AsObject();
        JsonArray stats = data["Stats"]!.AsArray();
        JsonArray breeds = data["Breeds"]!.AsArray();
        switch (defect)
        {
            case "Stats": case "Breeds": case "StartLocation": data.Remove(defect); break;
            case "X": data["StartLocation"]!.AsObject().Remove("X"); break;
            case "Level": RemoveStat(54); break;
            case "NanoPool": RemoveStat(132); break;
            case "BodyDevelopment": RemoveStat(152); break;
            case "DuplicateStat": stats.Add(stats[0]!.DeepClone()); break;
            case "DuplicateBreed": breeds.Add(breeds[0]!.DeepClone()); break;
            case "EmptyBreeds": breeds.Clear(); break;
            case "ZeroAbility": breeds[0]!["Strength"] = 0; break;
            case "ZeroLevel": stats.Single(s => s!["Stat"]!.GetValue<int>() == 54)!["Value"] = 0; break;
            case "ZeroPlayfield": data["StartLocation"]!["Playfield"] = 0; break;
            default: Assert.Fail("Unknown test case"); break;
        }
        File.WriteAllText(FilePath, data.ToJsonString());
        Assert.ThrowsExactly<InvalidDataException>(() => NewCharacterStats.Load(FilePath));
        void RemoveStat(int id) => stats.Remove(stats.Single(s => s!["Stat"]!.GetValue<int>() == id));
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(5)]
    [DataRow(99)]
    public void InvalidBreedIsRejectedBeforeOpeningAConnection(int breed)
    {
        var character = Character(breed);
        AssertRejectedBeforeConnection(() => character.CreateNewChar(false, NewCharacterStats.Load(DefaultFile),
            Account(), Package(), RefuseConnection));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingAccountIsRejectedBeforeOpeningAConnection(bool emptyAccount)
    {
        AssertRejectedBeforeConnection(() => Character(1).CreateNewChar(false, NewCharacterStats.Load(DefaultFile),
            emptyAccount ? new DBLoginData() : null!, Package(), RefuseConnection));
    }

    /// <summary>
    /// EXPLOIT: two accounts create the same name at once. The second insert meets the unique index; its player is told the
    /// name is in use (0, the client's own message) rather than disconnected, and nothing of the character is stored.
    /// </summary>
    [TestMethod]
    public void LosingTheRaceForANameIsRefusedAsNameInUse()
    {
        var database = new NameTakenDatabase(MySqlErrorCode.DuplicateKeyEntry);
        Assert.AreEqual(0, Create(database));
        Assert.IsTrue(database.Inserted && database.RolledBack);
        Assert.IsFalse(database.Committed);
    }

    /// <summary>Any other failure of the insert is no name refusal.</summary>
    [TestMethod]
    public void AnotherInsertFailureIsNotShownAsNameInUse()
    {
        var database = new NameTakenDatabase(MySqlErrorCode.LockDeadlock);
        Assert.ThrowsExactly<InvalidOperationException>(() => Create(database));
        Assert.IsTrue(database.Inserted && database.RolledBack);
    }

    static int Create(NameTakenDatabase database) => Character(1).CreateNewChar(false, NewCharacterStats.Load(DefaultFile),
        new DBLoginData { Id = 1, Username = "creation_fixture", Expansions = (int)Expansions.All, AllowedCharacters = 8 },
        Package(), () => database);

    /// <summary>An account with a free slot, whose character insert fails as MySQL would.</summary>
    sealed class NameTakenDatabase(MySqlErrorCode error) : DbConnection
    {
        ConnectionState _state = ConnectionState.Closed;
        public bool Inserted, RolledBack, Committed;

        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "fixture";
        public override string DataSource => "fixture";
        public override string ServerVersion => "fixture";
        public override ConnectionState State => _state;
        public override void Open() => _state = ConnectionState.Open;
        public override void Close() => _state = ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel level) => new Transaction(this);
        protected override DbCommand CreateDbCommand() => new Command(this);

        object Run(string sql)
        {
            if (sql.Contains("FROM login")) return 1;
            if (sql.Contains("COUNT(*)")) return 0L;
            StringAssert.Matches(sql, new System.Text.RegularExpressions.Regex("INSERT INTO `?characters`?[ (]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            Inserted = true;
            throw (MySqlException)Activator.CreateInstance(typeof(MySqlException), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { error, "fixture" }, null)!;
        }

        sealed class Transaction(NameTakenDatabase database) : DbTransaction
        {
            public override IsolationLevel IsolationLevel => IsolationLevel.RepeatableRead;
            protected override DbConnection DbConnection => database;
            public override void Commit() => database.Committed = true;
            public override void Rollback() => database.RolledBack = true;
        }

        sealed class Command(NameTakenDatabase database) : DbCommand
        {
            readonly MySqlCommand _parameters = new();
            [AllowNull] public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; } = CommandType.Text;
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; } = database;
            protected override DbTransaction? DbTransaction { get; set; }
            protected override DbParameterCollection DbParameterCollection => _parameters.Parameters;
            protected override DbParameter CreateDbParameter() => new MySqlParameter();
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery() => Convert.ToInt32(database.Run(CommandText));
            public override object ExecuteScalar() => database.Run(CommandText);
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                database.Run(CommandText);
                throw new AssertFailedException("Unexpected read: " + CommandText);
            }
        }
    }

    static CharacterName Character(int breed) => new CharacterName
    {
        AccountName = "creation_fixture", Name = "CreationFixture", Breed = breed, Profession = 1,
        Gender = 0, HeadMesh = 1, MonsterScale = 100, Fatness = 0
    };
    static DBLoginData Account() => new DBLoginData { Id = 1, Username = "creation_fixture", Expansions = (int)Expansions.All };
    static CharacterStartProfessionPackage Package() => new CharacterStartProfessionPackage(1, "fixture", "test",
        Array.Empty<CharacterStartPackageItem>(), Array.Empty<int>());
    static System.Data.IDbConnection RefuseConnection() => throw new AssertFailedException("Invalid creation opened a database connection.");
    [TestMethod]
    public void OnlyTheThreeSizesTheCreationScreenOffersAreKept()
    {
        foreach (int offered in new[] { 90, 100, 110 })
            Assert.AreEqual(offered, CharacterName.ValidScale(offered));
        foreach (int forged in new[] { 0, -1, 1, 89, 95, 111, 5000, int.MaxValue, int.MinValue })
            Assert.AreEqual(100, CharacterName.ValidScale(forged), forged.ToString());
    }

    static void AssertRejectedBeforeConnection(Action operation)
    {
        Exception? failure = null;
        try { operation(); } catch (Exception exception) { failure = exception; }
        Assert.IsNotNull(failure);
        Assert.IsTrue(failure is InvalidOperationException || failure is ArgumentException,
            "Expected input rejection, got " + failure.GetType().Name);
    }
}
