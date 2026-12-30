namespace ZoneEngine_New.Tests;

using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using AORebirth.Core.GameData;

using Dapper;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MySqlConnector;

using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Organizations;
using ZoneEngine_New.Core.Playfield;

/// <summary>An organization is renamed at most once in seven days, whoever leads it and whichever zone they ask from.</summary>
[TestClass]
[DoNotParallelize]
public sealed class OrganizationRenameCooldownTests
{
    const int OrganizationId = 77;
    const int OtherOrganizationId = 78;
    const int LeaderId = 9400;
    const int MemberId = 9401;

    static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void TheShippedCooldownIsSevenDaysAndAFileWithoutItMeansTheSame()
    {
        Assert.AreEqual(TimeSpan.FromDays(7), Rules().RenameCooldown);

        string root = Path.Combine(Path.GetTempPath(), "org-rename-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string from = GameDataPaths.ResolveRuntimeRoot();
            foreach (string file in new[] { GameDataPaths.OrganizationsFileName, GameDataPaths.GoverningFormsFileName })
                File.Copy(GameDataPaths.ResolveFile(from, file), Path.Combine(root, file));
            string path = Path.Combine(root, GameDataPaths.OrganizationsFileName);
            string json = File.ReadAllText(path);

            File.WriteAllText(path, json.Replace("\"RenameCooldownDays\": 7", "\"Unused\": 7"));
            Assert.AreEqual(TimeSpan.FromDays(7), OrganizationRules.Read(root).RenameCooldown, "a file from before the setting");

            File.WriteAllText(path, json.Replace("\"RenameCooldownDays\": 7", "\"RenameCooldownDays\": -1"));
            Assert.ThrowsExactly<InvalidDataException>(() => OrganizationRules.Read(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TheLeaderIsToldHowLongIsLeft()
    {
        const string again = "Your organization was renamed recently. It can be renamed again in ";
        Assert.IsNull(Refusal(null), "never renamed");
        Assert.AreEqual(again + "7 days.", Refusal(TimeSpan.Zero));
        Assert.AreEqual(again + "6 days and 23 hours.", Refusal(TimeSpan.FromHours(1)));
        Assert.AreEqual(again + "1 day and 1 hour.", Refusal(TimeSpan.FromHours(143)));
        Assert.AreEqual(again + "1 hour and 30 minutes.", Refusal(TimeSpan.FromMinutes(7 * 1440 - 90)));
        Assert.AreEqual(again + "1 minute.", Refusal(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1)));
        Assert.IsNull(Refusal(TimeSpan.FromDays(7)), "exactly seven days on");
        Assert.AreEqual("Your organization already has that name.", Refusal(null, "Lost Eden"), "no rename, so no cooldown either");
        Assert.IsNull(Refusal(null, "LOST Eden"), "a change of case is a rename");
    }

    /// <summary>
    /// /org name through the service and the real store. Writes to the database, so it runs only when
    /// AO_REBIRTH_MYSQL_CONNECTION names a throwaway schema (its name starts with "disposable_").
    /// </summary>
    [TestMethod]
    public void RenamesThroughTheDatabaseKeepTheCooldown()
    {
        string connection = Environment.GetEnvironmentVariable("AO_REBIRTH_MYSQL_CONNECTION") ?? string.Empty;
        if (connection.Length == 0
            || !new MySqlConnectionStringBuilder(connection).Database.StartsWith("disposable_", StringComparison.Ordinal))
            Assert.Inconclusive("AO_REBIRTH_MYSQL_CONNECTION does not name a disposable_ schema.");

        using var db = new MySqlConnection(new MySqlConnectionStringBuilder(connection) { AllowUserVariables = true }.ConnectionString);
        db.Open();
        Prepare(db);
        using OrganizationService zone = Service(new MySqlOrganizationStore());
        using OrganizationService otherZone = Service(new MySqlOrganizationStore());
        Player leader = Member(LeaderId), member = Member(MemberId);

        Rename(zone, member, "Members Choice");
        Assert.AreEqual("Lost Eden", Name(db), "only the leader");
        Rename(zone, leader, "Rivals");
        Rename(zone, leader, "Lost Eden");
        Assert.AreEqual("Lost Eden", Name(db));
        Assert.IsFalse(OnCooldown(db), "a taken name or the same name starts no cooldown");

        Rename(zone, leader, "Found Eden");
        Assert.AreEqual("Found Eden", Name(db));
        Assert.IsTrue(OnCooldown(db));
        Rename(zone, leader, "Third Eden");
        Rename(otherZone, leader, "Third Eden");
        Assert.AreEqual("Found Eden", Name(db), "refused from any zone");

        db.Execute("UPDATE org_organizations SET LeaderId=@MemberId WHERE OrganizationId=@OrganizationId", new { MemberId, OrganizationId });
        Rename(otherZone, member, "Third Eden");
        Assert.AreEqual("Found Eden", Name(db), "a new leader waits as well");
        db.Execute("UPDATE org_organizations SET LeaderId=@LeaderId WHERE OrganizationId=@OrganizationId", new { LeaderId, OrganizationId });

        Age(db, "INTERVAL 167 HOUR");
        Rename(zone, leader, "Third Eden");
        Assert.AreEqual("Found Eden", Name(db), "an hour short");
        Age(db, "INTERVAL 7 DAY");
        long version = Version(db);
        Task.WaitAll(Task.Run(() => Rename(zone, leader, "Third Eden")), Task.Run(() => Rename(otherZone, leader, "Fourth Eden")));
        StringAssert.Matches(Name(db), new("^(Third|Fourth) Eden$"));
        Assert.AreEqual(version + 1, Version(db), "two at once from two zones: one rename");
    }

    static void Prepare(MySqlConnection db)
    {
        string migrations = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(migrations, "Migrations")))
            migrations = Path.GetDirectoryName(migrations.TrimEnd(Path.DirectorySeparatorChar)) ?? throw new DirectoryNotFoundException("Migrations");
        migrations = Path.Combine(migrations, "Migrations");
        db.Execute("DROP TABLE IF EXISTS org_vote_ballots, org_votes, org_members, org_organizations, organizations, stats, characters");
        db.Execute("CREATE TABLE characters (Id INT PRIMARY KEY, Name VARCHAR(32) NOT NULL)");
        db.Execute("CREATE TABLE stats (Type INT, Instance INT, StatId INT, StatValue INT)");
        db.Execute("CREATE TABLE organizations (Id INT PRIMARY KEY, Creation DATETIME, Name VARCHAR(32), LeaderId INT, GovernmentForm INT, "
            + "Description VARCHAR(255), Objective VARCHAR(255), History VARCHAR(255), Bank BIGINT UNSIGNED)");
        db.Execute(File.ReadAllText(Path.Combine(migrations, "20261117_organizations.sql")));
        db.Execute("INSERT INTO characters VALUES (@LeaderId, 'Leader'), (@MemberId, 'Member')", new { LeaderId, MemberId });
        db.Execute("INSERT INTO org_organizations (OrganizationId, Name, LeaderId, CreatedAtUtc) VALUES "
            + "(@OrganizationId, 'Lost Eden', @LeaderId, UTC_TIMESTAMP(6)), (@OtherOrganizationId, 'Rivals', 1, UTC_TIMESTAMP(6))",
            new { OrganizationId, OtherOrganizationId, LeaderId });
        db.Execute("INSERT INTO org_members VALUES (@LeaderId, @OrganizationId, 0, UTC_TIMESTAMP(6)), (@MemberId, @OrganizationId, 1, UTC_TIMESTAMP(6))",
            new { LeaderId, MemberId, OrganizationId });
        string migration = File.ReadAllText(Path.Combine(migrations, "20261230_organization_rename_cooldown.sql"));
        db.Execute(migration);
        db.Execute(migration);
        Assert.IsFalse(OnCooldown(db), "an organization from before the change may rename at once");
    }

    static string Name(MySqlConnection db)
        => db.ExecuteScalar<string>("SELECT Name FROM org_organizations WHERE OrganizationId=@OrganizationId", new { OrganizationId })!;

    static long Version(MySqlConnection db)
        => db.ExecuteScalar<long>("SELECT Version FROM org_organizations WHERE OrganizationId=@OrganizationId", new { OrganizationId });

    static bool OnCooldown(MySqlConnection db)
        => db.ExecuteScalar<long>("SELECT COUNT(NameChangedAtUtc) FROM org_organizations WHERE OrganizationId=@OrganizationId", new { OrganizationId }) > 0;

    static void Age(MySqlConnection db, string interval)
        => db.Execute("UPDATE org_organizations SET NameChangedAtUtc=UTC_TIMESTAMP(6) - " + interval + " WHERE OrganizationId=@OrganizationId", new { OrganizationId });

    static Player Member(int id)
    {
        Player player = TestWorld.CreatePlayer(id);
        player.Organization = new PlayerOrganization(OrganizationId, "Lost Eden");
        return player;
    }

    /// <summary>/org name, until its database work is done.</summary>
    static void Rename(OrganizationService service, Player player, string name)
    {
        Private("Rename").Invoke(service, [player, name]);
        var busy = (IDictionary)typeof(OrganizationService).GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        Assert.IsTrue(SpinWait.SpinUntil(() => busy.Count == 0, TimeSpan.FromSeconds(10)), "the command finished");
    }

    static string? Refusal(TimeSpan? sinceRename, string name = "Found Eden")
    {
        using OrganizationService service = Service(Fake<IOrganizationStore>((m, _) => throw new NotSupportedException(m.Name)));
        return (string?)Private("RenameRefusal").Invoke(service, ["Lost Eden", name, Now - sinceRename, Now]);
    }

    static MethodInfo Private(string name) => typeof(OrganizationService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    static OrganizationRules Rules()
    {
        OrganizationRules rules = OrganizationRules.Load(GameDataPaths.ResolveRuntimeRoot(), new OrganizationBankPayoutTests.Logger());
        if (!rules.Enabled)
            Assert.Inconclusive("Organization rules not in this GameData: " + rules.DisabledReason);
        return rules;
    }

    static OrganizationService Service(IOrganizationStore store)
    {
        OrganizationRules rules = Rules();
        return new OrganizationService(store,
            Fake<IGameData>((m, _) => m.Name == "get_Organizations" ? rules : throw new NotSupportedException(m.Name)),
            new Lazy<PlayfieldManager>(() => throw new NotSupportedException()), Fake<IChatEngineLink>((_, _) => null),
            new OrganizationBankPayoutTests.Logger());
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, OrganizationBankPayoutTests.FakeProxy>();
        ((OrganizationBankPayoutTests.FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
