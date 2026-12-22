namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

using AORebirth.Core.Security;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Accounts;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Playfield;

/// <summary>
/// A command that hurts someone runs only once its GM types the code it answers with: a link clicked by mistake cannot
/// know it. And no one sanctions an account that outranks them.
/// </summary>
[TestClass]
public sealed class GmCommandConfirmationTests
{
    const string RolesJson = """
        { "schemaVersion": 1, "roles": {
            "everyone": { "permissions": [] },
            "helper": { "gmLevel": 1, "permissions": [ "command.account", "account.suspend" ] },
            "senior": { "gmLevel": 100, "permissions": [ "command.account", "account.*" ] },
            "admin": { "gmLevel": 1000, "permissions": [ "*" ] } } }
        """;

    static StaffRoleCatalog Roles => StaffRoleCatalog.Parse(RolesJson, "test");

    [TestMethod]
    public void NothingRunsUntilTheCodeIsTypedAndThenOnce()
    {
        using var rig = new Rig("admin");
        rig.Run("account", "ban", "Bob", "Gold", "selling");
        Assert.AreEqual(0, rig.Db.Issued.Count);
        string code = rig.Code();

        rig.Run("confirm", code);
        rig.Wait(1);
        Assert.AreEqual(("Bob", (long?)null, "Gold selling"), rig.Db.Issued.Single());

        rig.Run("confirm", code);
        Thread.Sleep(50);
        Assert.AreEqual(1, rig.Db.Issued.Count, "a code works once");
    }

    [TestMethod]
    public void AWrongCodeDropsTheCommandAndBlocksGuessing()
    {
        using var rig = new Rig("admin");
        long now = 1_000;
        rig.Dispatcher.Confirmation.Clock = () => now;
        rig.Run("account", "ban", "Bob");
        string code = rig.Code();
        rig.Run("confirm", code == "12345" ? "12346" : "12345");
        rig.Run("confirm", code);
        rig.Run("account", "ban", "Bob");
        StringAssert.Contains(rig.Last(), "refused");
        rig.Run("confirm", code);

        now += 60_000;
        rig.Run("account", "ban", "Bob");
        code = rig.Code();
        now += 60_000;
        rig.Run("confirm", code);
        Thread.Sleep(50);
        Assert.AreEqual(0, rig.Db.Issued.Count, "and a code left lying about runs out");
    }

    [TestMethod]
    public void RolesAreCheckedAgainWhenTheCodeComes()
    {
        using var rig = new Rig("admin");
        rig.Run("account", "ban", "Bob");
        string code = rig.Code();
        rig.Gm.Access = Roles.Resolve([]);
        rig.Run("confirm", code);
        Thread.Sleep(50);
        Assert.AreEqual(0, rig.Db.Issued.Count);
    }

    [TestMethod]
    public void NoOneSanctionsAnAccountThatOutranksThem()
    {
        using var rig = new Rig("senior");
        rig.Db.Roles["Boss"] = ["admin"];
        rig.Db.Roles["Peer"] = ["senior"];

        rig.Confirmed("account", "suspend", "Boss", "1d");
        rig.Confirmed("account", "ban", "Boss");
        rig.Confirmed("account", "unban", "Boss");
        rig.Confirmed("account", "suspend", "Peer", "1d");
        rig.Wait(1);
        rig.Confirmed("account", "ban", "Player");
        rig.Wait(2);
        Thread.Sleep(50);
        CollectionAssert.AreEquivalent(new[] { "Peer", "Player" }, rig.Db.Issued.Select(i => i.Account).ToArray());
        Assert.AreEqual(0, rig.Db.Lifts);
    }

    sealed class Rig : IDisposable
    {
        public readonly Player Gm = TestWorld.CreatePlayer(1, "Gm");
        public readonly RecordingZoneSession Session = new();
        public readonly Sanctions Db = new();
        public readonly GmCommandDispatcher Dispatcher;
        readonly AccountSanctionService _service;

        public Rig(string role)
        {
            Gm.Access = Roles.Resolve([role]);
            _service = new AccountSanctionService(Db, new Lazy<PlayfieldManager>(() => throw new InvalidOperationException("no players here")),
                new StubLogger(), roles: Roles);
            Dispatcher = new GmCommandDispatcher([new AccountCommand(_service)]);
        }

        public void Run(string name, params string[] args) => Dispatcher.TryExecute(Session, Gm, name, args);

        public void Confirmed(string name, params string[] args)
        {
            Run(name, args);
            Run("confirm", Code());
        }

        public string Last() => Session.Sent.OfType<ChatTextMessage>().Last().Text ?? string.Empty;

        public string Code()
        {
            Match code = Regex.Match(Last(), "\\.confirm (\\d{5})");
            Assert.IsTrue(code.Success, Last());
            return code.Groups[1].Value;
        }

        public void Wait(int issued) => Assert.IsTrue(SpinWait.SpinUntil(() => Db.Issued.Count >= issued, 5000));

        public void Dispose() => _service.Dispose();
    }

    sealed class Sanctions : IAccountSanctionRepository
    {
        readonly List<(string Account, long? Seconds, string Reason)> _issued = [];
        int _lifts;

        public readonly Dictionary<string, string[]> Roles = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<(string Account, long? Seconds, string Reason)> Issued { get { lock (_issued) return _issued.ToArray(); } }

        public int Lifts => Volatile.Read(ref _lifts);

        public AccountDetails? Details(string account)
            => new(1, account, DateTime.UtcNow, string.Empty, Roles.TryGetValue(account, out string[]? held) ? held : [], 0, 0, 0, []);

        public AccountSanction? Issue(string account, long? seconds, string issuedBy, string reason)
        {
            lock (_issued)
                _issued.Add((account, seconds, reason));
            return null;
        }

        public SanctionLift Lift(string account, string liftedBy, string reason)
        {
            Interlocked.Increment(ref _lifts);
            return new SanctionLift(true, 1, false);
        }

        public IReadOnlyList<AccountSanction> History(string account, int limit) => [];
        public IReadOnlyList<AccountBlock> Blocked(IReadOnlyCollection<string> accounts) => [];
        public string? FindAccount(string account) => account;
        public string? FindAccountOfCharacter(string characterName) => null;
    }
}
