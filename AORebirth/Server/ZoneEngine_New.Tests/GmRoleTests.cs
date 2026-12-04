namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;

    using AORebirth.Core.Security;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Accounts;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Commands;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    /// <summary>
    /// GM commands authorized by roles (Config/GmRoles.json + account_gm_roles) in place of GM levels: the shipped roles keep
    /// every current GM's access, commands and actions run only for a role that grants them, a role is granted or revoked
    /// only by someone holding all of it, a revoke stops the very next command, and zone-in resolves the account's roles.
    /// </summary>
    [TestClass]
    public sealed class GmRoleTests
    {
        /// <summary>The GM level each command needed before roles (built-in levels and Config/GmPermissions.json).</summary>
        static readonly Dictionary<string, int> OldCommandLevels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["online"] = 0, ["bug"] = 0,
            ["announce"] = 1, ["chest"] = 1, ["city"] = 1, ["clearshopstock"] = 1, ["debug"] = 1, ["despawn"] = 1,
            ["diag"] = 1, ["features"] = 1, ["gametime"] = 1, ["get"] = 1, ["give"] = 1, ["npc"] = 1, ["playfield"] = 1,
            ["quests"] = 1, ["serverstats"] = 1, ["set"] = 1, ["spawn"] = 1, ["staticdungeon"] = 1, ["tower"] = 1, ["tp"] = 1,
            ["weather"] = 1,
            ["gamedata"] = 2, ["account"] = 100, ["ac"] = 100, ["visibility"] = 100,
            ["missionaccess"] = 511, ["module"] = 1000, ["shutdown"] = 1000,
        };

        /// <summary>The actions inside commands and the GM level they needed.</summary>
        static readonly Dictionary<string, int> OldActionLevels = new(StringComparer.Ordinal)
        {
            [StaffPermission.SetOther] = 100,
            [StaffPermission.AccountInfo] = 100, [StaffPermission.AccountHistory] = 100, [StaffPermission.AccountSuspend] = 100,
            [StaffPermission.AccountBan] = 1000, [StaffPermission.AccountUnban] = 1000,
            // The GM channel and joining any raid or organization channel: any GM level above 0.
            [StaffPermission.ChatChannelGm] = 1, [StaffPermission.ChatChannelAny] = 1,
        };

        const string TestRoles = """
            {
              "schemaVersion": 1,
              "roles": {
                "everyone": { "permissions": [ "command.online" ] },
                "gamemaster": { "gmLevel": 1, "permissions": [ "command.probe", "command.set" ] },
                "senior": { "gmLevel": 100, "inherits": [ "gamemaster" ], "permissions": [ "set.other", "command.account", "account.info", "account.suspend" ] },
                "lead": { "gmLevel": 1, "inherits": [ "gamemaster" ], "permissions": [ "role.grant", "command.role" ] },
                "loud": { "gmLevel": 5, "permissions": [ "command.probe" ] },
                "auditor": { "permissions": [ "account.*" ] },
                "admin": { "gmLevel": 1000, "permissions": [ "*" ] }
              }
            }
            """;

        static StaffRoleCatalog Roles => StaffRoleCatalog.Parse(TestRoles, "test");

        [TestMethod]
        public void TheShippedRolesKeepEveryOldGmLevelBandsAccessExactly()
        {
            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            // What 20261203_account_gm_roles seeds for each login.GM band.
            var bands = new (string? Role, int Level)[] { (null, 0), ("gamemaster", 1), ("senior_gm", 100), ("admin", 1000) };
            foreach ((string? role, int level) in bands)
            {
                StaffAccess access = shipped.Resolve(role == null ? [] : [role]);
                Assert.AreEqual(level, access.GmLevel, (role ?? "no role") + " GmLevel");
                foreach ((string command, int needed) in OldCommandLevels)
                {
                    // The bands are 1, 100, 1000: a level between (gamedata 2, missionaccess 511) belongs to the next band up.
                    Assert.AreEqual(needed <= level, access.Has(StaffPermission.ForCommand(command)),
                        (role ?? "no role") + " ." + command + " (was GM level " + needed + ")");
                }

                foreach ((string action, int needed) in OldActionLevels)
                    Assert.AreEqual(needed <= level, access.Has(action), (role ?? "no role") + " " + action + " (was GM level " + needed + ")");
            }

            Assert.IsFalse(shipped.Resolve(["senior_gm"]).Has(StaffPermission.RoleGrant), "Only an administrator grants roles.");
            Assert.IsTrue(shipped.Resolve(["admin"]).Has(StaffPermission.RoleGrant));
        }

        [TestMethod]
        public void EveryBuiltInCommandIsGrantedByAShippedRole()
        {
            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            string[] names = typeof(IGmCommand).Assembly.GetTypes()
                .Where(type => typeof(IGmCommand).IsAssignableFrom(type) && type is { IsClass: true, IsAbstract: false }
                    && type != typeof(ZoneEngine_New.Core.Modules.ModuleGmCommandAdapter))
                .Select(type => ((IGmCommand)RuntimeHelpers.GetUninitializedObject(type)).Name)
                .ToArray();
            Assert.IsTrue(names.Length >= 25, "Found the built-in commands.");
            CollectionAssert.Contains(names, "role");
            foreach (string name in names)
            {
                string permission = StaffPermission.ForCommand(name);
                Assert.IsTrue(shipped.Roles.Values.Any(role => role.EffectivePermissions.Any(p => StaffPermission.Covers(p, permission))),
                    "No shipped role grants " + permission + ", so nobody could run ." + name + ".");
            }
        }

        [TestMethod]
        public void RolesInheritMatchPatternsAndTheHighestGmLevelWins()
        {
            StaffRoleCatalog roles = Roles;
            StaffAccess none = roles.Resolve([]);
            Assert.AreEqual(0, none.GmLevel);
            Assert.IsTrue(none.Has("command.online"), "everyone applies to every account.");
            Assert.IsFalse(none.Has("command.probe"));

            StaffAccess senior = roles.Resolve(["senior"]);
            Assert.AreEqual(100, senior.GmLevel);
            Assert.IsTrue(senior.Has("command.probe"), "Inherited from gamemaster.");
            Assert.IsTrue(senior.Has("set.other"));
            Assert.IsFalse(senior.Has("account.ban"));

            StaffAccess auditor = roles.Resolve(["auditor"]);
            Assert.IsTrue(auditor.Has("account.ban") && auditor.Has("account.history") && auditor.Has("account.*"));
            Assert.IsFalse(auditor.Has("accounts.ban") || auditor.Has("command.account") || auditor.Has("account"),
                "account.* covers names under account. only.");

            StaffAccess both = roles.Resolve(["gamemaster", "loud", "GAMEMASTER", "no-such-role", " "]);
            Assert.AreEqual(5, both.GmLevel);
            CollectionAssert.AreEqual(new[] { "gamemaster", "loud" }, both.Roles.ToArray(), "Unknown names give nothing; duplicates count once.");

            Assert.IsTrue(roles.Resolve(["admin"]).Has("anything.at.all"));
            Assert.IsFalse(roles.Resolve(["auditor"]).Has("*"));
        }

        [TestMethod]
        public void ABrokenRolesFileIsRefusedAtLoad()
        {
            string[] broken =
            [
                """{ "schemaVersion": 2, "roles": {} }""",
                """{ "schemaVersion": 1, "roles": { "a": { "inherits": [ "b" ] }, "b": { "inherits": [ "a" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "inherits": [ "missing" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "permissions": [ "Command.Give" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "permissions": [ "command..give" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "permissions": [ "command.*.give" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "permision": [ "command.give" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "a": { "gmLevel": -1 } } }""",
                """{ "schemaVersion": 1, "roles": { "Admin": { "permissions": [ "*" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "everyone": { "gmLevel": 1 } } }""",
                """{ "schemaVersion": 1, "roles": { "everyone": {}, "a": { "inherits": [ "everyone" ] } } }""",
                """{ "schemaVersion": 1, "roles": { "this-role-name-is-longer-than-32-chars": {} } }""",
            ];
            foreach (string json in broken)
                Assert.ThrowsExactly<InvalidDataException>(() => StaffRoleCatalog.Parse(json, "test"), json);

            Assert.AreEqual(0, StaffRoleCatalog.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")).Roles.Count,
                "No file: no roles, so no one has any GM permission.");
        }

        [TestMethod]
        public void ACommandRunsOnlyForARoleThatGrantsItAndARefusalRunsNothing()
        {
            using var world = new GmWorld();
            var probe = new Probe("probe");
            var secret = new Probe("secret");
            var dispatcher = new GmCommandDispatcher([probe, secret]);
            Player player = world.Player(1, "Gm");
            var session = new RecordingZoneSession();

            dispatcher.TryExecute(session, player, "probe", []);
            Assert.AreEqual(0, probe.Runs, "No roles: refused.");
            StringAssert.Contains(LastText(session), "command.probe");

            dispatcher.TryExecute(session, player, "probe", ["-h"]);
            Assert.IsFalse(LastText(session).Contains("probe help", StringComparison.Ordinal), "No help popup for a command one may not run.");

            player.Access = Roles.Resolve(["gamemaster"]);
            dispatcher.TryExecute(session, player, "PROBE", ["x"]);
            Assert.AreEqual(1, probe.Runs);
            dispatcher.TryExecute(session, player, "secret", []);
            Assert.AreEqual(0, secret.Runs);

            // The index after an unknown command lists only what the roles allow.
            dispatcher.TryExecute(session, player, "nosuchcommand", []);
            string index = LastText(session);
            StringAssert.Contains(index, ".probe");
            Assert.IsFalse(index.Contains(".secret", StringComparison.Ordinal));

            player.Access = Roles.Resolve(["admin"]);
            dispatcher.TryExecute(session, player, "secret", []);
            Assert.AreEqual(1, secret.Runs);
        }

        [TestMethod]
        public void SettingAnotherCharactersStatsNeedsSetOther()
        {
            using var world = new GmWorld();
            Player gm = world.Player(1, "Gm");
            Player target = world.Player(2, "Target");
            var session = new RecordingZoneSession();
            var dispatcher = new GmCommandDispatcher([new SetCommand()]);
            gm.Access = Roles.Resolve(["gamemaster"]);

            dispatcher.TryExecute(session, gm, "set", ["health", "77"]);
            Assert.AreEqual(77, gm.Stats.Get(CharacterStat.Health), "Own stats with command.set alone.");

            gm.SetTarget(target.Identity);
            dispatcher.TryExecute(session, gm, "set", ["health", "250"]);
            Assert.IsFalse(target.Stats.TryGetValue(CharacterStat.Health, out _), "Another character's stats need set.other.");
            StringAssert.Contains(LastText(session), StaffPermission.SetOther);

            gm.Access = Roles.Resolve(["senior"]);
            dispatcher.TryExecute(session, gm, "set", ["health", "250"]);
            Assert.AreEqual(250, target.Stats.Get(CharacterStat.Health));

            dispatcher.TryExecute(session, gm, "set", ["gmlevel", "1000"]);
            Assert.AreNotEqual(1000, target.Stats.GetOrZero(CharacterStat.GmLevel), "GmLevel only comes from roles.");
        }

        [TestMethod]
        public void BanningNeedsAccountBanEvenWithTheRestOfTheAccountCommand()
        {
            using var world = new GmWorld();
            var repository = new SanctionRecorder();
            using var sanctions = new AccountSanctionService(repository, new Lazy<PlayfieldManager>(() => throw new AssertFailedException("unused")),
                new StubLogger());
            var dispatcher = new GmCommandDispatcher([new AccountCommand(sanctions)]);
            Player gm = world.Player(1, "Gm");
            gm.Access = Roles.Resolve(["senior"]);
            var session = new RecordingZoneSession();

            dispatcher.TryExecute(session, gm, "account", ["ban", "Bob", "Gold", "selling"]);
            dispatcher.TryExecute(session, gm, "account", ["unban", "Bob"]);
            dispatcher.TryExecute(session, gm, "account", ["history", "Bob"]);
            Thread.Sleep(200);

            Assert.AreEqual(0, repository.Calls, "Refused before the account is looked up or anything written.");
            string[] lines = session.Sent.OfType<ChatTextMessage>().Select(m => m.Text ?? string.Empty).ToArray();
            Assert.IsTrue(lines.Any(l => l.Contains(StaffPermission.AccountBan, StringComparison.Ordinal)));
            Assert.IsTrue(lines.Any(l => l.Contains(StaffPermission.AccountUnban, StringComparison.Ordinal)));
            Assert.IsTrue(lines.Any(l => l.Contains(StaffPermission.AccountHistory, StringComparison.Ordinal)));
        }

        [TestMethod]
        public void NoOneGrantsOrRevokesARoleBeyondWhatTheyHold()
        {
            var repository = new RoleRecorder();
            var service = new AccountRoleService(repository, Roles, new Lazy<PlayfieldManager>(EmptyPlayfieldManager), new StubLogger());
            StaffAccess gamemaster = Roles.Resolve(["gamemaster"]);
            StaffAccess lead = Roles.Resolve(["lead"]);
            StaffAccess admin = Roles.Resolve(["admin"]);

            // EXPLOIT guard: self-promotion and handing out more than one holds; every refusal writes nothing.
            Refused(service, gamemaster, "gamemaster", StaffPermission.RoleGrant);
            Refused(service, lead, "senior", "you hold yourself");
            Refused(service, lead, "admin", "you hold yourself");
            Refused(service, lead, "loud", "you hold yourself");
            Refused(service, lead, "everyone", "Every account");
            Refused(service, lead, "no-such-role", "No role named");
            Refused(service, lead, "admin", "you hold yourself", grant: false);
            Assert.AreEqual(0, repository.Writes.Count);

            RoleChangeResult granted = service.Change(lead, "gm:Lead", "bob", " GameMaster ", grant: true).Result;
            Assert.IsTrue(granted.Ok && granted.Changed);
            RoleChangeResult again = service.Change(lead, "gm:Lead", "bob", "gamemaster", grant: true).Result;
            Assert.IsTrue(again.Ok && !again.Changed, "Granting twice keeps one role.");
            CollectionAssert.AreEqual(new[] { "gamemaster" }, repository.Held("bob").ToArray());

            Assert.IsTrue(service.Change(admin, "gm:Admin", "bob", "admin", grant: true).Result.Changed);
            Refused(service, lead, "admin", "you hold yourself", grant: false);
            CollectionAssert.AreEqual(new[] { "admin", "gamemaster" }, repository.Held("bob").ToArray());

            Assert.IsTrue(service.Change(admin, "gm:Admin", "bob", "admin", grant: false).Result.Changed);
            CollectionAssert.AreEqual(new[] { "gamemaster" }, repository.Held("bob").ToArray());
        }

        [TestMethod]
        public void ARevokedRoleStopsTheNextCommandAndSetsTheGmLevel()
        {
            using var world = new GmWorld();
            var probe = new Probe("probe");
            var dispatcher = new GmCommandDispatcher([probe]);
            Player gm = world.Player(1, "Gm");
            var session = new RecordingZoneSession();
            gm.Session = session;

            AccountRoleService.ApplyTo(gm, Roles.Resolve(["senior"]));
            Assert.AreEqual(100, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            StringAssert.Contains(LastText(session), "senior");
            dispatcher.TryExecute(session, gm, "probe", []);
            Assert.AreEqual(1, probe.Runs);

            AccountRoleService.ApplyTo(gm, Roles.Resolve([]));
            Assert.AreEqual(0, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            Assert.IsFalse(gm.IsGm);
            StringAssert.Contains(LastText(session), "(none)");
            dispatcher.TryExecute(session, gm, "probe", []);
            Assert.AreEqual(1, probe.Runs, "Refused right after the revoke.");
        }

        [TestMethod]
        public void RefreshAppliesARoleEditedInTheDatabaseToTheCharacterInPlay()
        {
            using var world = new GmWorld();
            var probe = new Probe("probe");
            var dispatcher = new GmCommandDispatcher([probe]);
            Player bob = world.Player(1, "Bob");
            Player alice = world.Player(2, "Alice");
            var bobSession = new AccountSession("bob");
            var aliceSession = new AccountSession("alice");
            bob.Session = bobSession;
            alice.Session = aliceSession;
            var repository = new RoleRecorder();
            var service = new AccountRoleService(repository, Roles, new Lazy<PlayfieldManager>(() => PlayfieldManagerWith(bob, alice)),
                new StubLogger());
            using IDisposable tick = world.EnterTick();

            // The website or SQL gives bob senior: nothing happens until a refresh.
            repository.Grant("bob", "senior", "website");
            dispatcher.TryExecute(bobSession, bob, "probe", []);
            Assert.AreEqual(0, probe.Runs);

            RoleRefreshResult refreshed = service.Refresh("BOB");
            Assert.AreEqual(new RoleRefreshResult(1, 1, 1), refreshed);
            Assert.AreEqual(100, bob.Stats.GetOrZero(CharacterStat.GmLevel));
            StringAssert.Contains(bobSession.LastText, "senior");
            dispatcher.TryExecute(bobSession, bob, "probe", []);
            Assert.AreEqual(1, probe.Runs);
            Assert.AreEqual(string.Empty, aliceSession.LastText, "Another account is not touched.");

            // Refreshing everyone: one read for all accounts in play, and only a character whose roles changed is told.
            int told = bobSession.Texts;
            Assert.AreEqual(new RoleRefreshResult(2, 2, 0), service.Refresh(null));
            Assert.AreEqual(told, bobSession.Texts);

            // EXPLOIT guard: a role taken away in the database stops the next command once refreshed.
            repository.Revoke("bob", "senior");
            Assert.AreEqual(new RoleRefreshResult(2, 2, 1), service.Refresh(null));
            Assert.AreEqual(3, repository.ReadsOf);
            Assert.AreEqual(0, bob.Stats.GetOrZero(CharacterStat.GmLevel));
            dispatcher.TryExecute(bobSession, bob, "probe", []);
            Assert.AreEqual(1, probe.Runs);
        }

        [TestMethod]
        public void ZoneInResolvesTheAccountsRolesIntoAccessAndGmLevel()
        {
            var store = new HydrationStore(PersistedCharacter(["senior", "retired-role"]));
            var service = new CharacterHydrationService(store, store, store, store, store, store, new StubLogger(), roles: Roles);
            CharacterHydrationResult? loaded = service.LoadForLogin(9951);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(100, loaded.Character.GmLevel);
            CollectionAssert.AreEqual(new[] { "senior" }, loaded.Character.Access.Roles.ToArray(), "A role gone from GmRoles.json gives nothing.");
            Assert.IsTrue(loaded.Character.Access.Has(StaffPermission.SetOther));

            var player = TestWorld.CreatePlayer(loaded.Character.Id);
            player.Stats.Set(CharacterStat.GmLevel, 1000, StatDetail.Base);
            new PlayerHydrator(new StubItemBuilder(), WithoutXpTable(new StubGameData(HashItemCatalog.Parse("{}")))).Apply(player, loaded);
            Assert.AreEqual(100, player.Stats.GetOrZero(CharacterStat.GmLevel), "The stored stat is replaced by the roles' level.");
            Assert.IsTrue(player.Access.Has("command.probe"));

            var plain = new HydrationStore(PersistedCharacter([]));
            CharacterHydrationResult? player2 = new CharacterHydrationService(plain, plain, plain, plain, plain, plain, new StubLogger(), roles: Roles)
                .LoadForLogin(9951);
            Assert.IsNotNull(player2);
            Assert.AreEqual(0, player2.Character.GmLevel);
            Assert.IsFalse(player2.Character.Access.Has("command.probe"));
        }

        static void Refused(AccountRoleService service, StaffAccess grantor, string role, string reason, bool grant = true)
        {
            RoleChangeResult result = service.Change(grantor, "gm:Test", "bob", role, grant).Result;
            Assert.IsFalse(result.Ok, role);
            StringAssert.Contains(result.Error, reason);
        }

        static string LastText(RecordingZoneSession session)
            => session.Sent.OfType<ChatTextMessage>().LastOrDefault()?.Text ?? string.Empty;

        static string ShippedRolesPath()
        {
            string beside = Path.Combine(AppContext.BaseDirectory, "Config", StaffRoleCatalog.ConfigFileName);
            if (File.Exists(beside))
                return beside;
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "AORebirth", "Config", StaffRoleCatalog.ConfigFileName);
                if (File.Exists(candidate))
                    return candidate;
            }

            throw new AssertFailedException("Config/GmRoles.json not found.");
        }

        static PlayfieldManager EmptyPlayfieldManager() => PlayfieldManagerWith();

        /// <summary>A manager holding only <paramref name="players"/> (SnapshotPlayers is all a role refresh uses).</summary>
        static PlayfieldManager PlayfieldManagerWith(params Player[] players)
        {
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, new Lock());
            typeof(PlayfieldManager).GetField("_playersByCharacterId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, players.ToDictionary(player => player.Identity.Instance));
            return manager;
        }

        static CharacterHydrationResult PersistedCharacter(string[] roles)
        {
            var values = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.Flags] = 0x00081241, [CharacterStat.Breed] = 1, [CharacterStat.Sex] = 2,
                [CharacterStat.Profession] = 1, [CharacterStat.Fatness] = 0, [CharacterStat.Race] = 1,
                [CharacterStat.HeadMesh] = 40683, [CharacterStat.VisualFlags] = 31, [CharacterStat.Scale] = 100,
                [CharacterStat.Level] = 1, [CharacterStat.TitleLevel] = 1, [CharacterStat.Side] = 0,
                [CharacterStat.Expansion] = 2047,
                [CharacterStat.Strength] = 6, [CharacterStat.Agility] = 6, [CharacterStat.Stamina] = 6,
                [CharacterStat.Intelligence] = 6, [CharacterStat.Sense] = 6, [CharacterStat.Psychic] = 6,
                [CharacterStat.BodyDevelopment] = 5, [CharacterStat.NanoPool] = 5,
                [CharacterStat.MaxHealth] = 31, [CharacterStat.Health] = 25,
                [CharacterStat.MaxNanoEnergy] = 29, [CharacterStat.CurrentNano] = 20,
                [CharacterStat.RunSpeed] = 100, [CharacterStat.Cash] = 0, [CharacterStat.XP] = 0
            };
            return new CharacterHydrationResult
            {
                Character = new CharacterRecord { Id = 9951, Name = "RoleFixture", Playfield = 4582, X = 100, Y = 0, Z = 100, HeadingW = 1,
                    Roles = roles },
                Stats = values.Select(pair => new StatRecord { StatId = (int)pair.Key, StatValue = pair.Value }).ToArray(),
            };
        }

        /// <summary><paramref name="inner"/> with no XP table (the stub throws on it), for a hydration that needs none.</summary>
        static IGameData WithoutXpTable(IGameData inner)
        {
            IGameData proxy = DispatchProxy.Create<IGameData, NoXpGameData>();
            ((NoXpGameData)(object)proxy).Inner = inner;
            return proxy;
        }

        public class NoXpGameData : DispatchProxy
        {
            internal IGameData Inner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method!.Name == nameof(IGameData.TryGetXpLevel))
                {
                    args![1] = default(XpLevelEntry);
                    return false;
                }

                try
                {
                    return method.Invoke(Inner, args);
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                {
                    throw exception.InnerException;
                }
            }
        }

        /// <summary>A command that counts its runs.</summary>
        sealed class Probe(string name) : IGmCommand
        {
            public int Runs { get; private set; }

            public string Name => name;

            public string Usage => "." + name;

            public GmCommandHelp Help { get; } = new("A probe.", [new("." + name, "Runs.")], []);

            public void Execute(GmCommandContext context) => Runs++;
        }

        /// <summary>Players on one stand-in playfield (a DynelRegistry and locality, nothing else).</summary>
        sealed class GmWorld : IDisposable
        {
            readonly ServiceProvider _services;
            readonly DynelRegistry _registry = new();
            readonly Playfield _playfield;

            public GmWorld()
            {
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(1, null))
                    .BuildServiceProvider();
                typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, _services);
            }

            public Player Player(int id, string name)
            {
                Player player = TestWorld.CreatePlayer(id, name);
                player.Name = name;
                player.Playfield = _playfield;
                _registry.Register(player);
                return player;
            }

            /// <summary>
            /// Holds the playfield's tick lock on this thread, as a tick does, so a player projection runs at once instead of
            /// waiting in the inbound queue of this stand-in playfield.
            /// </summary>
            public IDisposable EnterTick()
            {
                FieldInfo field = typeof(Playfield).GetField("_tickSync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var tick = (Lock?)field.GetValue(_playfield) ?? new Lock();
                field.SetValue(_playfield, tick);
                tick.Enter();
                return new Exit(tick);
            }

            public void Dispose() => _services.Dispose();

            sealed class Exit(Lock tick) : IDisposable
            {
                public void Dispose() => tick.Exit();
            }
        }

        /// <summary>A session of a named account, recording the chat lines sent to it.</summary>
        sealed class AccountSession(string account) : ZoneEngine_New.Core.Network.IZoneSession
        {
            readonly List<string> _texts = [];

            public string AccountName => account;

            public int Texts => _texts.Count;

            public string LastText => _texts.Count == 0 ? string.Empty : _texts[^1];

            public ZoneEngine_New.Core.Network.SessionState State { get; set; } = ZoneEngine_New.Core.Network.SessionState.InPlay;

            public Player? Player { get; private set; }

            public void BindPlayer(Player player) => Player = player;

            public void UnbindPlayer() => Player = null;

            public bool TransferToPlayfield(Playfield destination, AORebirth.Core.Vector.Vector3 landing) => throw new NotSupportedException();

            public void SendSamePlayfieldRespawnTeleport(AORebirth.Core.Vector.Vector3 landing) => throw new NotSupportedException();

            public void Send(byte[] packet)
            {
            }

            public void Send(LostEden.Protocol.Messages.MessageBody body)
            {
                if (body is ChatTextMessage text)
                    _texts.Add(text.Text ?? string.Empty);
            }

            public void Send(LostEden.Protocol.Messages.MessageBody body, int sender, int receiver) => Send(body);

            public void SendInitiateCompression()
            {
            }

            public void Close() => State = ZoneEngine_New.Core.Network.SessionState.Closed;
        }

        /// <summary>An account_gm_roles stand-in keeping rows in memory, as INSERT IGNORE and DELETE would.</summary>
        sealed class RoleRecorder : IAccountRoleRepository
        {
            readonly Dictionary<string, SortedSet<string>> _rows = new(StringComparer.OrdinalIgnoreCase);

            public List<string> Writes { get; } = [];

            public IReadOnlyList<string> Held(string account) => Roles(account);

            public IReadOnlyList<string> Roles(string account)
            {
                lock (_rows)
                    return _rows.TryGetValue(account, out SortedSet<string>? held) ? held.ToArray() : [];
            }

            public IReadOnlyDictionary<string, IReadOnlyList<string>> RolesOf(IReadOnlyCollection<string> accounts)
            {
                ReadsOf++;
                var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (string account in accounts)
                {
                    IReadOnlyList<string> held = Roles(account);
                    if (held.Count > 0)
                        result[account] = held;
                }

                return result;
            }

            public int ReadsOf { get; private set; }

            public bool Grant(string account, string role, string grantedBy)
            {
                lock (_rows)
                {
                    Writes.Add("grant " + role);
                    if (!_rows.TryGetValue(account, out SortedSet<string>? held))
                        _rows[account] = held = new SortedSet<string>(StringComparer.Ordinal);
                    return held.Add(role);
                }
            }

            public bool Revoke(string account, string role)
            {
                lock (_rows)
                {
                    Writes.Add("revoke " + role);
                    return _rows.TryGetValue(account, out SortedSet<string>? held) && held.Remove(role);
                }
            }
        }

        /// <summary>Counts every call: a refused action must not reach the sanction store.</summary>
        sealed class SanctionRecorder : IAccountSanctionRepository
        {
            int _calls;

            public int Calls => Volatile.Read(ref _calls);

            T Count<T>(T result)
            {
                Interlocked.Increment(ref _calls);
                return result;
            }

            public AccountDetails? Details(string account) => Count<AccountDetails?>(null);

            public AccountSanction? Issue(string account, long? seconds, string issuedBy, string reason) => Count<AccountSanction?>(null);

            public SanctionLift Lift(string account, string liftedBy, string reason) => Count(new SanctionLift(false, 0, false));

            public IReadOnlyList<AccountSanction> History(string account, int limit) => Count<IReadOnlyList<AccountSanction>>([]);

            // The background sweep asks this for accounts in play; there are none.
            public IReadOnlyList<AccountBlock> Blocked(IReadOnlyCollection<string> accounts) => [];

            public string? FindAccount(string account) => Count<string?>(account);

            public string? FindAccountOfCharacter(string characterName) => Count<string?>(null);
        }

        sealed class HydrationStore(CharacterHydrationResult stored) :
            ICharacterRepository, IStatRepository, IInventoryRepository,
            IUploadedNanoRepository, IActiveNanoRepository, ISkillLockRepository
        {
            public CharacterRecord? GetById(int id) => id == stored.Character.Id ? stored.Character : null;
            IReadOnlyList<StatRecord> IStatRepository.GetForCharacter(int id) => stored.Stats;
            public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int id) => stored.Items;
            IReadOnlyList<int> IUploadedNanoRepository.GetForCharacter(int id) => stored.UploadedNanoIds;
            IReadOnlyList<ActiveNanoRecord> IActiveNanoRepository.GetForCharacter(int id) => stored.ActiveNanos;
            IReadOnlyList<SkillLockRecord> ISkillLockRepository.GetForCharacter(int id) => stored.SkillLocks;
            public void SetOnline(int id) => throw new AssertFailedException("Hydration wrote online state.");
            public void SetOffline(int id) => throw new AssertFailedException("Hydration wrote online state.");
            public void SaveLocation(CharacterRecord character, int online) => throw new AssertFailedException("Hydration wrote location.");
            public void SaveSnapshot(CharacterRecord character, int online, IReadOnlyList<StatRecord> stats)
                => throw new AssertFailedException("Hydration wrote a snapshot.");
            public bool SaveOnlineCheckpoint(int id, CharacterRecord? location, IReadOnlyList<StatRecord> stats)
                => throw new AssertFailedException("Hydration wrote a checkpoint.");
            public void UpsertForCharacter(int id, IReadOnlyList<StatRecord> stats) => throw new AssertFailedException("Hydration wrote stats.");
            public IReadOnlyList<ItemInstanceRecord> GetBankItems(int id) => throw new AssertFailedException("Hydration read the bank.");
            public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int id) => throw new AssertFailedException("Hydration read a bag.");
            public int LeaseInstanceIdBlock(int count) => throw new AssertFailedException("Hydration leased item ids.");
            public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new AssertFailedException("Hydration inserted an item.");
            public void UpdateLocation(int id, int type, int instance, int placement) => throw new AssertFailedException("Hydration moved an item.");
            public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new AssertFailedException("Hydration moved items.");
            public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
                => throw new AssertFailedException("Hydration wrote inventory.");
        }
    }
}
