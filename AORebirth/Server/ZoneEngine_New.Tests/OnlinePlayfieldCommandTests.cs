namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;

    using AORebirth.Core.GameData;
    using AORebirth.Core.Security;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Commands;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// <c>.online playfield</c>: staff holding online.playfield get everyone online (hidden characters too) grouped under
    /// the name of the playfield they stand in; a player without it is refused and sees no one's whereabouts; plain
    /// <c>.online</c> is unchanged.
    /// </summary>
    [TestClass]
    public sealed class OnlinePlayfieldCommandTests
    {
        const int Omni1Trade = 565;
        const int Unnamed = 987654;

        [TestMethod]
        public void StaffSeeEveryoneGroupedUnderTheirPlayfieldsName()
        {
            DestinationsCatalog.Instance.ConfigureRoot(GameDataPaths.ResolveRuntimeRoot());
            string? tradeName = DestinationsCatalog.Instance.PlayfieldName(Omni1Trade);
            if (tradeName == null)
                Assert.Inconclusive("Playfield " + Omni1Trade + " has no Destinations.dat in this GameData.");

            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            Playfield trade = PlayfieldWithId(Omni1Trade);
            Playfield unnamed = PlayfieldWithId(Unnamed);
            Player gm = Player(70001, "Gmguy", trade, level: 220, Profession.Soldier);
            gm.Access = shipped.Resolve(["gamemaster"]);
            Player trader = Player(70002, "Tradealt", trade, level: 15, Profession.Trader);
            Player hidden = Player(70003, "Sneakygm", unnamed, level: 200, Profession.Agent);
            Player low = Player(70004, "Newbie", unnamed, level: 3, Profession.Doctor);
            hidden.HiddenFromPlayers = true;
            try
            {
                var command = new OnlineCommand(new Lazy<PlayfieldManager>(() => PlayfieldManagerWith(gm, trader, hidden, low)));
                var session = new RecordingZoneSession();
                new GmCommandDispatcher([command]).TryExecute(session, gm, "online", ["playfield"]);

                string text = string.Join("\n", Texts(session));
                StringAssert.Contains(text, "Players Online (4)", "Hidden characters are listed for staff.");
                string tradeHeading = tradeName + " (" + Omni1Trade + ")";
                string unnamedHeading = "Playfield " + Unnamed;
                Assert.IsTrue(text.Contains(tradeHeading, StringComparison.Ordinal), "Named playfield heading: " + text);
                Assert.IsTrue(text.Contains(unnamedHeading, StringComparison.Ordinal), "A playfield without a name falls back to its id: " + text);

                // Each player sits under its own playfield's heading, highest level first.
                string tradeBlock = Block(text, tradeHeading, unnamedHeading);
                string unnamedBlock = Block(text, unnamedHeading, tradeHeading);
                StringAssert.Contains(tradeBlock, "Gmguy");
                StringAssert.Contains(tradeBlock, "Tradealt");
                Assert.IsFalse(tradeBlock.Contains("Newbie", StringComparison.Ordinal) || tradeBlock.Contains("Sneakygm", StringComparison.Ordinal));
                StringAssert.Contains(unnamedBlock, "Sneakygm");
                StringAssert.Contains(unnamedBlock, "Newbie");
                Assert.IsTrue(unnamedBlock.IndexOf("Sneakygm", StringComparison.Ordinal) < unnamedBlock.IndexOf("Newbie", StringComparison.Ordinal),
                    "Highest level first.");
                StringAssert.Contains(tradeBlock, "Trader", "Each line names the profession.");
                StringAssert.Contains(tradeBlock, ".tp to Tradealt", "Staff with .tp get a [TP] link.");
                Assert.IsFalse(tradeBlock.Contains(".tp to Gmguy", StringComparison.Ordinal), "No link to oneself.");
            }
            finally
            {
                hidden.HiddenFromPlayers = false;
            }
        }

        [TestMethod]
        public void APlayerWithoutThePermissionIsRefusedAndSeesNoWhereabouts()
        {
            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            Playfield trade = PlayfieldWithId(Omni1Trade);
            Player player = Player(70011, "Plainplayer", trade, level: 50, Profession.Enforcer);
            player.Access = shipped.Resolve([]);
            Player other = Player(70012, "Someoneelse", PlayfieldWithId(Unnamed), level: 60, Profession.Fixer);
            var command = new OnlineCommand(new Lazy<PlayfieldManager>(() => PlayfieldManagerWith(player, other)));
            var session = new RecordingZoneSession();

            new GmCommandDispatcher([command]).TryExecute(session, player, "online", ["playfield"]);
            string text = string.Join("\n", Texts(session));
            StringAssert.Contains(text, OnlineCommand.PlayfieldPermission);
            Assert.IsFalse(text.Contains("Someoneelse", StringComparison.Ordinal), "No list at all: " + text);
            Assert.IsFalse(text.Contains(Unnamed.ToString(), StringComparison.Ordinal));

            // A refusal does not start the cooldown, and plain .online still works and shows no playfields.
            session.Sent.Clear();
            new GmCommandDispatcher([command]).TryExecute(session, player, "online", []);
            text = string.Join("\n", Texts(session));
            StringAssert.Contains(text, "Players Online (2)");
            StringAssert.Contains(text, "Someoneelse");
            Assert.IsFalse(text.Contains("Playfield " + Unnamed, StringComparison.Ordinal));
        }

        [TestMethod]
        public void AnUnknownArgumentShowsUsageInsteadOfAList()
        {
            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            Player gm = Player(70021, "Gmtwo", PlayfieldWithId(Omni1Trade), level: 100, Profession.Bureaucrat);
            gm.Access = shipped.Resolve(["gamemaster"]);
            var command = new OnlineCommand(new Lazy<PlayfieldManager>(() => PlayfieldManagerWith(gm)));
            var session = new RecordingZoneSession();

            new GmCommandDispatcher([command]).TryExecute(session, gm, "online", ["playfields", "now"]);
            string text = string.Join("\n", Texts(session));
            Assert.IsFalse(text.Contains("Players Online", StringComparison.Ordinal), text);
            StringAssert.Contains(text, "Invalid arguments");
        }

        [TestMethod]
        public void TheShippedStaffRolesHoldThePermissionAndEveryoneDoesNot()
        {
            StaffRoleCatalog shipped = StaffRoleCatalog.Load(ShippedRolesPath());
            Assert.IsFalse(shipped.Resolve([]).Has(OnlineCommand.PlayfieldPermission), "Players do not see where everyone is.");
            foreach (string role in new[] { "gamemaster", "senior_gm", "admin", "support", "moderator" })
                Assert.IsTrue(shipped.Resolve([role]).Has(OnlineCommand.PlayfieldPermission), role);
        }

        [TestMethod]
        public void PlayfieldNamesComeFromDestinationsDatAndAMissingFileHasNone()
        {
            var catalog = new DestinationsCatalog();
            Assert.IsNull(catalog.PlayfieldName(Omni1Trade), "No root configured: no name, no exception.");
            catalog.ConfigureRoot(GameDataPaths.ResolveRuntimeRoot());
            string? name = catalog.PlayfieldName(Omni1Trade);
            if (name == null)
                Assert.Inconclusive("Playfield " + Omni1Trade + " has no Destinations.dat in this GameData.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(name));
            Assert.IsFalse(name.Contains('\0'), "Trailing NULs are trimmed.");
            Assert.IsNull(catalog.PlayfieldName(Unnamed), "A generated playfield has no file and no name.");

            // The Playfields reload forgets it, so a re-pulled file is read again.
            catalog.ForgetAllExcept(new HashSet<int>());
            Assert.AreEqual(name, catalog.PlayfieldName(Omni1Trade));
        }

        static Player Player(int id, string name, Playfield playfield, int level, Profession profession)
        {
            Player player = TestWorld.CreatePlayer(id, name);
            player.Name = name;
            player.Playfield = playfield;
            player.Stats.Set(CharacterStat.Level, level);
            player.Stats.Set(CharacterStat.Profession, (int)profession);
            return player;
        }

        static Playfield PlayfieldWithId(int id)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(playfield, new Identity { Type = IdentityType.Playfield, Instance = id });
            return playfield;
        }

        static PlayfieldManager PlayfieldManagerWith(params Player[] players)
        {
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            typeof(PlayfieldManager).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, new Lock());
            typeof(PlayfieldManager).GetField("_playersByCharacterId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, players.ToDictionary(player => player.Identity.Instance));
            return manager;
        }

        /// <summary>The text from <paramref name="heading"/> up to <paramref name="otherHeading"/> when that follows it, else to the end.</summary>
        static string Block(string text, string heading, string otherHeading)
        {
            int start = text.IndexOf(heading, StringComparison.Ordinal);
            int end = text.IndexOf(otherHeading, start, StringComparison.Ordinal);
            return end < 0 ? text[start..] : text[start..end];
        }

        static IEnumerable<string> Texts(RecordingZoneSession session)
            => session.Sent.OfType<ChatTextMessage>().Select(message => message.Text ?? string.Empty);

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
    }
}
