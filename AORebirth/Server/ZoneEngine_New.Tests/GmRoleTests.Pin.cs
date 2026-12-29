namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;
    using AORebirth.Modules.Events;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Accounts;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Chat;
    using ZoneEngine_New.Core.Commands;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.MessageHandlers;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>The GM PIN on the zone: roles give nothing until this login enters it, and the PIN reaches no log.</summary>
    public sealed partial class GmRoleTests
    {
        const string Pin = "482913";
        const string WrongPin = "111222";

        [TestMethod]
        [DoNotParallelize]
        public void GmRolesGiveNothingUntilThePinIsEntered()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);

            Assert.IsTrue(gm.Access.Locked);
            Assert.IsFalse(gm.IsGm);
            Assert.AreEqual(0, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            test.Type(gm, ".probe");
            Assert.AreEqual(0, test.Probe.Runs, "Locked: only what everyone has.");

            test.Type(gm, ".pin " + WrongPin);
            StringAssert.Contains(session.LastText, "Wrong PIN (1 of 5)");
            test.Type(gm, ".probe");
            Assert.AreEqual(0, test.Probe.Runs);

            test.Type(gm, ".pin " + Pin);
            Assert.IsTrue(session.AllTexts.Contains("PIN accepted."));
            Assert.IsFalse(gm.Access.Locked);
            Assert.AreEqual(1000, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            test.Type(gm, ".probe");
            Assert.AreEqual(1, test.Probe.Runs);
        }

        [TestMethod]
        [DoNotParallelize]
        public void APlayerWithoutGmRolesNoticesNothing()
        {
            using var test = new PinWorld();
            Player player = test.LogIn(1, "plain", "login-a", out AccountSession session);
            player.SendStaffLockNotice();
            Assert.IsFalse(player.Access.Locked);
            Assert.AreEqual(0, session.Texts);
            test.Type(player, ".pin " + Pin);
            StringAssert.Contains(string.Join("\n", session.AllTexts), "Unknown command: .pin");
            Assert.AreEqual(0, test.Store.Charges, "Nothing is checked for an account without roles.");
        }

        /// <summary>With the switch off nothing is locked, and a PIN can still be tried before it is turned on.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void WithTheSwitchOffRolesWorkAsBefore()
        {
            using var test = new PinWorld(required: false);
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);
            Assert.AreEqual(1000, gm.Access.GmLevel);
            test.Type(gm, ".probe");
            Assert.AreEqual(1, test.Probe.Runs);
            test.Type(gm, ".pin " + Pin);
            StringAssert.Contains(session.LastText, "PIN accepted");
            Assert.AreEqual(1000, gm.Access.GmLevel);
        }

        /// <summary>
        /// Zoning keeps the client's login cookies: the live character keeps its unlock, and a zone instance that has never seen
        /// it (a swap, another host) finds it in the database. EXPLOIT guard: a new login of the account does not.
        /// </summary>
        [TestMethod]
        [DoNotParallelize]
        public void ZoningAndAZoneSwapKeepTheUnlockAndANewLoginDoesNot()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out _);
            test.Type(gm, ".pin " + Pin);

            // Zoning within this process: the same character, a new connection of the same login.
            gm.EnterOnline(new AccountSession("boss", "login-a"));
            Assert.AreEqual(1000, gm.Access.GmLevel);
            test.Type(gm, ".probe");
            Assert.AreEqual(1, test.Probe.Runs);

            // Another process loads the character from the database.
            Player arrived = test.LogIn(2, "boss", "login-a", out _);
            Assert.AreEqual(1000, arrived.Access.GmLevel);
            Assert.IsTrue(arrived.IsStaffUnlocked);

            Player relogged = test.LogIn(3, "boss", "login-b", out _);
            Assert.IsTrue(relogged.Access.Locked);
            Assert.AreEqual(0, relogged.Stats.GetOrZero(CharacterStat.GmLevel));
        }

        /// <summary>
        /// EXPLOIT guard: someone with the password logs in over a GM who is in play or link-dead, and takes over the very
        /// character the GM unlocked. It is locked before anything runs on the new connection.
        /// </summary>
        [TestMethod]
        [DoNotParallelize]
        public void ALoginTakingOverAnUnlockedCharacterIsLocked()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out _);
            test.Type(gm, ".pin " + Pin);
            Assert.AreEqual(1000, gm.Access.GmLevel);

            var thief = new AccountSession("boss", "login-b");
            gm.EnterOnline(thief);
            Assert.IsTrue(gm.Access.Locked);
            Assert.AreEqual(0, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            test.Type(gm, ".probe");
            Assert.AreEqual(0, test.Probe.Runs);

            // The first login is not unlocked again by coming back either.
            gm.EnterOnline(new AccountSession("boss", "login-a"));
            Assert.IsTrue(gm.Access.Locked);
        }

        /// <summary>EXPLOIT guard: an entry still being checked when another login takes the character does not unlock it.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void APinStillBeingCheckedDoesNotUnlockTheNextLogin()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession first);
            test.Pins.Enter(gm, first, Pin).Wait();
            var thief = new AccountSession("boss", "login-b");
            gm.EnterOnline(thief);
            test.World.Tick(test.Manager);
            Assert.IsTrue(gm.Access.Locked);
            Assert.AreEqual(0, thief.Texts);
        }

        [TestMethod]
        [DoNotParallelize]
        public void ARoleRefreshKeepsALockedCharacterLocked()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);

            test.Roles.Refresh("boss");
            test.World.Tick(test.Manager);
            Assert.IsTrue(gm.Access.Locked);

            // A role granted meanwhile is held, and locked too.
            test.RoleRows.Grant("boss", "loud", "website");
            test.Roles.Refresh(null);
            test.World.Tick(test.Manager);
            Assert.IsTrue(gm.Access.Locked);
            CollectionAssert.Contains(gm.Access.Held.ToArray(), "loud");
            Assert.AreEqual(0, gm.Stats.GetOrZero(CharacterStat.GmLevel));
            Assert.AreEqual(0, session.Texts, "Nothing changed for them, so nothing is said.");

            test.Type(gm, ".pin " + Pin);
            CollectionAssert.Contains(gm.Access.Roles.ToArray(), "loud");
            test.Roles.Refresh("boss");
            test.World.Tick(test.Manager);
            Assert.AreEqual(1000, gm.Access.GmLevel, "And an unlocked one unlocked.");
        }

        [TestMethod]
        [DoNotParallelize]
        public void ANewPinLocksWhoeverUsedTheOldOne()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out _);
            test.Type(gm, ".pin " + Pin);
            // The website or the LoginEngine console.
            Assert.IsNull(new StaffPins(test.Store).Set("boss", "999888", "website"));
            // Nobody says so in game: the sweep finds it.
            test.Roles.Sweep();
            test.World.Tick(test.Manager);
            Assert.IsTrue(gm.Access.Locked);
            Assert.AreEqual(0, gm.Stats.GetOrZero(CharacterStat.GmLevel));
        }

        /// <summary>EXPLOIT guard: five wrong PINs lock the account out, whichever login or connection they come from.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void WrongPinsLockTheAccountOutAcrossLogins()
        {
            using var test = new PinWorld();
            AccountSession session = null!;
            for (int attempt = 1; attempt <= StaffPin.MaxFailures; attempt++)
            {
                Player gm = test.LogIn(attempt, "boss", "login-" + attempt, out session);
                test.Type(gm, ".pin " + WrongPin);
            }

            StringAssert.Contains(session.LastText, "try again in 15 minutes");
            Player next = test.LogIn(50, "boss", "login-x", out session);
            test.Type(next, ".pin " + Pin);
            StringAssert.Contains(session.LastText, "Too many wrong PINs");
            Assert.IsTrue(next.Access.Locked, "Not even the right one, while waiting.");
            Assert.AreEqual(StaffPin.MaxFailures + 1, test.Log.Lines.Count(line => line.StartsWith("GM PIN ", StringComparison.Ordinal)),
                "One line for each refused attempt.");

            test.Store.Now += TimeSpan.FromSeconds(StaffPin.LockoutSeconds + 1);
            test.Type(next, ".pin " + Pin);
            Assert.IsFalse(next.Access.Locked);
        }

        /// <summary>EXPLOIT guard: attempts made at the same moment are each counted before they are checked.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void AttemptsAtTheSameMomentCannotPassTheLimit()
        {
            var store = new PinStore();
            var pins = new StaffPins(store);
            pins.Set("boss", Pin, "test");
            StaffPinResult[] results = new StaffPinResult[12];
            Parallel.For(0, results.Length, i => results[i] = pins.Enter("boss", WrongPin, "login-a", "test"));
            Assert.AreEqual(StaffPin.MaxFailures, results.Count(result => result.Outcome == StaffPinOutcome.Wrong));
            Assert.AreEqual(results.Length - StaffPin.MaxFailures, results.Count(result => result.Outcome == StaffPinOutcome.LockedOut));
        }

        [TestMethod]
        [DoNotParallelize]
        [DataRow(true)]
        [DataRow(false)]
        public void AnAccountWithoutAPinChoosesItWithItsFirstEntry(bool required)
        {
            using var test = new PinWorld(required);
            Player gm = test.LogIn(1, "helper", "login-a", out AccountSession session);
            foreach (string line in new[] { ".pin", ".pin 123", ".pin abcdef", ".pin change 111222 " + Pin })
            {
                test.Type(gm, line);
                StringAssert.Contains(session.LastText, "You have no GM PIN yet", line);
                Assert.IsNull(test.Store.HashOf("helper"), line);
                Assert.AreEqual(required, gm.Access.Locked, line);
            }

            test.Type(gm, ".pin " + Pin);
            Assert.IsTrue(session.AllTexts.Any(text => text.StartsWith("New GM PIN set", StringComparison.Ordinal)));
            Assert.IsFalse(gm.Access.Locked);
            Assert.IsTrue(gm.IsStaffUnlocked);
            Assert.AreEqual("gm:" + gm.Name, test.Store.SetByOf("helper"));
            Assert.AreEqual(1, test.Log.Lines.Count(line => line.StartsWith("GM PIN first set by its own account=helper character=1 ", StringComparison.Ordinal)));
            Assert.IsFalse(string.Join("\n", test.Log.Lines.Concat(session.AllTexts)).Contains(Pin, StringComparison.Ordinal));

            // From now on it is checked, and a bare .pin gives the usage.
            Player again = test.LogIn(2, "helper", "login-b", out session);
            test.Type(again, ".pin");
            StringAssert.Contains(session.LastText, "Usage: .pin (PIN)");
            test.Type(again, ".pin " + WrongPin);
            StringAssert.Contains(session.LastText, "Wrong PIN (1 of 5)");
            Assert.AreEqual(required, again.Access.Locked);
            test.Type(again, ".pin " + Pin);
            Assert.IsTrue(again.IsStaffUnlocked);

            // After clearpin the owner chooses again.
            Assert.IsTrue(new StaffPins(test.Store).Clear("helper"));
            Player cleared = test.LogIn(3, "helper", "login-c", out session);
            test.Type(cleared, ".pin 777888");
            Assert.IsTrue(session.AllTexts.Any(text => text.StartsWith("New GM PIN set", StringComparison.Ordinal)));
        }

        [TestMethod]
        [DoNotParallelize]
        public void AnAccountWithoutGmRolesChoosesNoPin()
        {
            using var test = new PinWorld();
            Player plain = test.LogIn(1, "plain", "login-a", out _);
            test.Type(plain, ".pin " + Pin);
            Assert.IsNull(test.Store.HashOf("plain"));
        }

        /// <summary>EXPLOIT guard: of first PINs chosen at the same moment one is kept, and only its login is unlocked.</summary>
        [TestMethod]
        public void FirstPinsChosenAtTheSameMomentKeepOne()
        {
            var store = new PinStore { AtFirst = new Barrier(6) };
            var pins = new StaffPins(store);
            var results = new StaffPinResult[6];
            Thread[] logins = [.. Enumerable.Range(0, results.Length).Select(i => new Thread(() =>
                results[i] = pins.Enter("helper", "48291" + i, "login-" + i, "gm:" + i)))];
            foreach (Thread login in logins)
                login.Start();
            foreach (Thread login in logins)
                login.Join();
            int winner = Array.FindIndex(results, result => result.Outcome == StaffPinOutcome.Correct);
            Assert.AreEqual(results.Length - 1, results.Count(result => result.Outcome == StaffPinOutcome.SetMeanwhile));
            Assert.AreEqual("gm:" + winner, store.SetByOf("helper"));
            for (int i = 0; i < results.Length; i++)
                Assert.AreEqual(i == winner, pins.IsUnlocked("helper", "login-" + i));
        }

        /// <summary>EXPLOIT guard: a PIN an administrator sets while a first one is being chosen stays the administrator's.</summary>
        [TestMethod]
        public void AFirstPinDoesNotReplaceTheOneAnAdministratorJustSet()
        {
            var store = new PinStore();
            var pins = new StaffPins(store);
            store.BeforeFirst = () => pins.Set("helper", "999888", "admin");
            StaffPinResult result = pins.Enter("helper", Pin, "login-a", "gm:Helper");
            Assert.AreEqual(StaffPinOutcome.SetMeanwhile, result.Outcome);
            StringAssert.Contains(result.Message, "was not set");
            Assert.IsFalse(pins.IsUnlocked("helper", "login-a"));
            Assert.AreEqual(StaffPinOutcome.Correct, pins.Enter("helper", "999888", "login-a", "gm:Helper").Outcome);
        }

        /// <summary>EXPLOIT guard: the module audit event and the logs keep command arguments, which here are a PIN.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void ThePinReachesNoLogNoAuditEventAndNoBystander()
        {
            using var test = new PinWorld();
            var audited = new List<GmCommandUsedEvent>();
            test.World.Events.GmCommandUsed.Add("audit", audited.Add);
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);

            foreach (string line in new[]
                     {
                         ".pin " + WrongPin, ".PIN " + Pin, ". pin " + Pin, ".pni " + Pin, ".pin change " + Pin + " 555666",
                         ".pin chnage 555666 " + Pin, ".pin set helper 777888", ".pin set 777888 helper", ".pin set boss 777888",
                         "pin 555666", "/pin 555666", "pin555666", "pin change 555666 777888", " .pin change 555666 777888", ".pin555666", ".pim 555666", "/pim 555666",
                         "555666", ",pin 555666", ".pin 555666 .", ".pin",
                     })
                test.Type(gm, line);

            Assert.IsTrue(audited.Count > 0);
            string everything = string.Join("\n", test.Log.Lines.Concat(audited.SelectMany(used => used.Args)).Concat(session.AllTexts)
                .Concat(test.Said));
            foreach (string pin in new[] { Pin, WrongPin, "555666", "777888" })
                Assert.IsFalse(everything.Contains(pin, StringComparison.Ordinal), pin + " in:\n" + everything);
            Assert.IsTrue(audited.Any(used => used.Command == "pin" && used.Args.SequenceEqual(new[] { "set", "helper" })),
                "Who set whose PIN is kept.");
            Assert.AreEqual(0, test.Said.Count);

            // An ordinary line is said, digits and all.
            test.Type(gm, "meet at 555 666");
            CollectionAssert.AreEqual(new[] { "meet at 555 666" }, test.Said);
        }

        [TestMethod]
        [DoNotParallelize]
        public void SettingAnotherAccountsPinNeedsOnesOwnAndEveryRoleItHolds()
        {
            using var test = new PinWorld();
            test.RoleRows.Grant("leader", "lead", "test");
            new StaffPins(test.Store).Set("leader", Pin, "test");
            string bossHash = test.Store.HashOf("boss")!;

            Player lead = test.LogIn(1, "leader", "login-a", out AccountSession session);
            test.Type(lead, ".pin set helper 777888");
            StringAssert.Contains(session.LastText, "Enter your own PIN first");
            test.Type(lead, ".pin " + Pin);

            // EXPLOIT guard: a lesser GM choosing an administrator's PIN could then use a stolen administrator password.
            test.Type(lead, ".pin set boss 777888");
            StringAssert.Contains(session.LastText, "which you could not grant");
            Assert.AreEqual(bossHash, test.Store.HashOf("boss"));

            test.Type(lead, ".pin set leader 777888");
            StringAssert.Contains(session.LastText, ".pin change");
            test.Type(lead, ".pin set plain 777888");
            StringAssert.Contains(session.LastText, "no GM role");
            test.Type(lead, ".pin set helper 123");
            StringAssert.Contains(session.LastText, "6 to 12 digits");
            Assert.IsNull(test.Store.HashOf("helper"));

            test.Type(lead, ".pin set helper 777888");
            Player helper = test.LogIn(2, "helper", "login-h", out _);
            test.Type(helper, ".pin 777888");
            Assert.IsFalse(helper.Access.Locked);

            // EXPLOIT guard: with the switch off everyone has their roles, but still sets no PIN without their own.
            StaffPin.Required = false;
            Player open = test.LogIn(3, "boss", "login-c", out AccountSession openSession);
            test.Type(open, ".pin set helper 121212");
            StringAssert.Contains(openSession.LastText, "Enter your own PIN first");
        }

        [TestMethod]
        [DoNotParallelize]
        public void ChangingOnesPinNeedsTheOldOne()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);
            test.Type(gm, ".pin change " + WrongPin + " 777888");
            StringAssert.Contains(session.LastText, "Wrong PIN (1 of 5)");
            Assert.IsTrue(gm.Access.Locked);
            test.Type(gm, ".pin change " + Pin + " 777888");
            Assert.IsFalse(gm.Access.Locked, "It proves the PIN as entering it does.");

            Player again = test.LogIn(2, "boss", "login-b", out _);
            test.Type(again, ".pin " + Pin);
            Assert.IsTrue(again.Access.Locked);
            test.Type(again, ".pin 777888");
            Assert.IsFalse(again.Access.Locked);
        }

        /// <summary>
        /// EXPLOIT guard: a chat connection needs only the password. One that has not entered the PIN runs no GM command on the
        /// character the real GM unlocked.
        /// </summary>
        [TestMethod]
        [DoNotParallelize]
        public void ALockedChatConnectionRunsNoCommandOnAnUnlockedCharacter()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);
            test.Type(gm, ".pin " + Pin);
            Assert.IsTrue(test.Dispatcher.TryExecuteText(session, gm, ".probe", lockedChat: true));
            Assert.AreEqual(0, test.Probe.Runs);
            StringAssert.Contains(session.LastText, "has not entered your PIN");
            Assert.IsTrue(test.Dispatcher.TryExecuteText(session, gm, ".pin set helper 777888", lockedChat: true));
            Assert.IsNull(test.Store.HashOf("helper"));
            Assert.IsTrue(test.Dispatcher.TryExecuteText(session, gm, ".probe", lockedChat: false));
            Assert.AreEqual(1, test.Probe.Runs);
        }

        /// <summary>EXPLOIT guard: before the PIN is required, such a connection could choose another account's PIN in advance.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void ALockedChatConnectionSetsNoPinWhileTheSwitchIsOff()
        {
            using var test = new PinWorld(required: false);
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);
            test.Type(gm, ".pin " + Pin);
            Assert.IsTrue(test.Dispatcher.TryExecuteText(session, gm, ".pin set helper 777888", lockedChat: true));
            StringAssert.Contains(session.LastText, "has not entered your PIN");
            Assert.IsNull(test.Store.HashOf("helper"));
            test.Dispatcher.TryExecuteText(session, gm, ".probe", lockedChat: true);
            Assert.AreEqual(1, test.Probe.Runs, "Other commands work from chat as before.");
        }

        /// <summary>
        /// EXPLOIT guard: a GM who hid with .visibility off left a character no player sees and no NPC attacks to anyone with
        /// the password.
        /// </summary>
        [TestMethod]
        [DoNotParallelize]
        public void AHiddenGmIsNotHiddenWhileLocked()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out _);
            test.Type(gm, ".pin " + Pin);
            gm.HiddenFromPlayers = true;
            try
            {
                gm.EnterOnline(new AccountSession("boss", "login-b"));
                Assert.IsFalse(gm.HiddenFromPlayers);
                test.Type(gm, ".pin " + Pin);
                Assert.IsTrue(gm.HiddenFromPlayers, "And hidden again for the GM.");
            }
            finally
            {
                gm.HiddenFromPlayers = false;
            }
        }

        /// <summary>EXPLOIT guard: a PIN reset by an administrator while the old one is being changed stays the administrator's.</summary>
        [TestMethod]
        public void ChangingAPinDoesNotOverwriteAReset()
        {
            var store = new PinStore();
            var pins = new StaffPins(store);
            pins.Set("boss", Pin, "test");
            string old = store.HashOf("boss")!;
            pins.Set("boss", "999888", "admin");
            Assert.IsFalse(store.Replace("boss", old, "stolen", "gm:Thief", "login-b"));
            Assert.IsFalse(pins.IsUnlocked("boss", "login-b"));
        }

        [TestMethod]
        public void OrdinaryLinesDoNotLookLikeAPin()
        {
            foreach (string line in new[] { "sell for 5000000", "price 1000000 credits", "at 482, 913", "pin the boss", "pin 12345",
                         "point 1000000", "<a href=\"itemref://123456/123456/200\">x</a>", "hi 482913", "" })
                Assert.IsFalse(StaffPin.LooksLikePin(line), line);
        }

        /// <summary>When the PIN state cannot be read the roles stay locked.</summary>
        [TestMethod]
        [DoNotParallelize]
        public void AnUnreadableDatabaseLeavesRolesLocked()
        {
            using var test = new PinWorld();
            Player gm = test.LogIn(1, "boss", "login-a", out AccountSession session);
            test.Store.Broken = true;
            test.Type(gm, ".pin " + Pin);
            StringAssert.Contains(session.LastText, "could not be checked");
            Assert.IsTrue(gm.Access.Locked);
            Assert.IsTrue(test.LogIn(2, "boss", "login-a", out _).Access.Locked);
        }

        [TestMethod]
        public void TheLoginKeyTellsLoginsApartAndPinsAreDigits()
        {
            Assert.AreEqual(StaffPin.LoginKey(7, 1, 2), StaffPin.LoginKey(7, 1, 2));
            Assert.AreEqual(64, StaffPin.LoginKey(7, 1, 2).Length);
            Assert.AreEqual(4, new[] { StaffPin.LoginKey(7, 1, 2), StaffPin.LoginKey(8, 1, 2), StaffPin.LoginKey(7, 2, 1),
                StaffPin.LoginKey(7, 0x12, 0) }.Distinct().Count());
            foreach (string bad in new[] { "", "12345", "1234567890123", "12345a", "١٢٣٤٥٦" })
                Assert.IsNotNull(StaffPin.Problem(bad), bad);
            Assert.IsNull(StaffPin.Problem(Pin));
            Assert.IsTrue(StaffPin.IsOn(" 1 ") && StaffPin.IsOn("TRUE") && !StaffPin.IsOn(null) && !StaffPin.IsOn("0"));
        }

        /// <summary>Accounts boss (admin, with a PIN), helper (gamemaster, none) and plain (no roles) on one zone.</summary>
        sealed class PinWorld : IDisposable
        {
            readonly bool _before = StaffPin.Required;
            readonly Dictionary<int, Player> _players = [];
            readonly TextMessageHandler _say;

            public PinWorld(bool required = true)
            {
                StaffPin.Required = required;
                RoleRows.Grant("boss", "admin", "test");
                RoleRows.Grant("helper", "gamemaster", "test");
                var pins = new StaffPins(Store);
                pins.Set("boss", Pin, "test");
                Roles = new AccountRoleService(RoleRows, GmRoleTests.Roles, new Lazy<PlayfieldManager>(() => Manager), Log, pins: pins);
                Pins = new AccountPinService(pins, Roles, Log);
                var accounts = new AccountSanctionService(new SanctionRecorder(), new Lazy<PlayfieldManager>(() => Manager), Log);
                Dispatcher = new GmCommandDispatcher([Probe, new PinCommand(Pins, accounts)], logger: Log);
                _say = new TextMessageHandler(Dispatcher, new VicinityChatRelay(new SaidLink(Said), Log));
            }

            public GmWorld World { get; } = new();

            public PinStore Store { get; } = new();

            public RoleRecorder RoleRows { get; } = new();

            public LineLogger Log { get; } = new();

            public Probe Probe { get; } = new("probe");

            public List<string> Said { get; } = [];

            public AccountRoleService Roles { get; }

            public AccountPinService Pins { get; }

            public GmCommandDispatcher Dispatcher { get; }

            public PlayfieldManager Manager => PlayfieldManagerWith([.. _players.Values]);

            /// <summary>A zone-in with the character loaded from the database, as ZoneLoginHandler does it.</summary>
            public Player LogIn(int id, string account, string loginKey, out AccountSession session)
            {
                string[] held = [.. RoleRows.Held(account)];
                CharacterHydrationResult stored = PersistedCharacter(held);
                var store = new HydrationStore(stored);
                CharacterHydrationResult loaded = new CharacterHydrationService(store, store, store, store, store, store, new StubLogger(),
                    roles: GmRoleTests.Roles).LoadForLogin(stored.Character.Id)!;
                loaded = Pins.Restore(loaded, account, loginKey);
                Player player = World.Player(id, account);
                player.Access = loaded.Character.Access;
                player.StaffUnlockedLogin = loaded.Character.StaffUnlockedLogin;
                player.Stats.Set(CharacterStat.GmLevel, loaded.Character.GmLevel, StatDetail.Base);
                session = new AccountSession(account, loginKey);
                player.EnterOnline(session);
                _players[id] = player;
                return player;
            }

            /// <summary>Says a line nearby, and waits for a PIN check it started.</summary>
            public void Type(Player player, string line)
            {
                var session = (AccountSession)player.Session!;
                int before = session.Texts;
                int said = Said.Count;
                using (World.EnterTick())
                    _say.Handle(new TextMessage { Text = line }, session);
                var waited = Stopwatch.StartNew();
                while (session.Texts == before && Said.Count == said && waited.Elapsed < TimeSpan.FromSeconds(line.StartsWith(".probe", StringComparison.Ordinal) ? 0 : 20))
                {
                    World.Tick(Manager);
                    Thread.Sleep(5);
                }
            }

            public void Dispose()
            {
                StaffPin.Required = _before;
                World.Dispose();
            }
        }

        /// <summary>account_gm_pins in memory, one lock for its row lock.</summary>
        sealed class PinStore : IStaffPinStore
        {
            sealed class Row
            {
                public string Hash = string.Empty;
                public int Failures;
                public DateTime LockedUntil;
                public string? Login;
                public string? SetBy;
            }

            readonly Dictionary<string, Row> _rows = new(StringComparer.OrdinalIgnoreCase);

            public DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

            public bool Broken;

            public int Charges;

            public string? HashOf(string account) => Find(account)?.Hash;

            public string? SetByOf(string account) => Find(account)?.SetBy;

            /// <summary>Where first PINs wait for each other.</summary>
            public Barrier? AtFirst;

            /// <summary>What happens just before a first PIN is stored.</summary>
            public Action? BeforeFirst;

            public bool HasPin(string account)
            {
                lock (_rows)
                    return Find(account) != null;
            }

            public bool SetFirst(string account, string pinHash, string setBy, string loginKey)
            {
                AtFirst?.SignalAndWait();
                BeforeFirst?.Invoke();
                lock (_rows)
                {
                    if (Find(account) != null)
                        return false;
                    _rows[account] = new Row { Hash = pinHash, Login = loginKey, SetBy = setBy };
                    return true;
                }
            }

            Row? Find(string account)
            {
                if (Broken)
                    throw new InvalidOperationException("no database");
                return _rows.GetValueOrDefault(account);
            }

            public StaffPinCharge Charge(string account)
            {
                lock (_rows)
                {
                    Charges++;
                    if (Find(account) is not { } row)
                        return default;
                    if (row.LockedUntil > Now)
                        return new StaffPinCharge { PinHash = row.Hash, Failures = row.Failures, RefusedForSeconds = (int)(row.LockedUntil - Now).TotalSeconds };
                    row.Failures = row.Failures >= StaffPin.MaxFailures ? 1 : row.Failures + 1;
                    if (row.Failures >= StaffPin.MaxFailures)
                        row.LockedUntil = Now.AddSeconds(StaffPin.LockoutSeconds);
                    return new StaffPinCharge { PinHash = row.Hash, Failures = row.Failures };
                }
            }

            public bool Succeed(string account, string pinHash, string loginKey)
            {
                lock (_rows)
                {
                    if (Find(account) is not { } row || row.Hash != pinHash)
                        return false;
                    row.Failures = 0;
                    row.LockedUntil = default;
                    row.Login = loginKey ?? row.Login;
                    return true;
                }
            }

            public bool IsUnlocked(string account, string loginKey)
            {
                lock (_rows)
                    return Find(account)?.Login == loginKey;
            }

            public bool Set(string account, string pinHash, string setBy)
            {
                lock (_rows)
                    _rows[account] = new Row { Hash = pinHash };
                return true;
            }

            public bool Replace(string account, string oldHash, string newHash, string setBy, string loginKey)
            {
                lock (_rows)
                {
                    if (Find(account) is not { } row || row.Hash != oldHash)
                        return false;
                    _rows[account] = new Row { Hash = newHash, Login = loginKey };
                    return true;
                }
            }

            public bool IsCurrent(string account, string pinHash)
            {
                lock (_rows)
                    return Find(account)?.Hash == pinHash;
            }

            public bool Clear(string account)
            {
                lock (_rows)
                    return _rows.Remove(account);
            }

            public IReadOnlyList<KeyValuePair<string, bool>> StaffAccounts() => [];
        }

        /// <summary>What was said nearby.</summary>
        sealed class SaidLink(List<string> said) : IChatEngineLink
        {
            public void Start() { }
            public bool SendChatCommand(int characterId, string command) => true;

            public bool SendVicinity(int senderId, string? senderName, byte messageType, string text, IReadOnlyList<int> recipients)
            {
                said.Add(text);
                return true;
            }

            public bool SendAnonymousVicinity(string text, IReadOnlyList<int> recipients, byte[]? blob = null) => true;
            public bool SendOrganizationMessage(int organizationId, string text) => true;
            public void Dispose() { }
        }

        sealed class LineLogger : IZoneLogger
        {
            readonly List<string> _lines = [];

            public IReadOnlyList<string> Lines
            {
                get
                {
                    lock (_lines)
                        return _lines.ToArray();
                }
            }

            void Add(string line)
            {
                lock (_lines)
                    _lines.Add(line);
            }

            public void Debug(string message) => Add(message);
            public void Info(string message) => Add(message);
            public void Warn(string message) => Add(message);
            public void Error(string message) => Add(message);
            public void Error(Exception exception, string message) => Add(message + " " + exception);
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
