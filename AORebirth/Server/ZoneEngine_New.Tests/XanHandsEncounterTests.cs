namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using System.Text.Json;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.NpcScripts;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Xan 12-man (6015): the Left Hand fights alone until it is half dead, then the Right Hand wakes, and the Right
    /// Hand's half wakes the Deranged Xan. After a wipe both Hands stayed awake and went for the raid together from the
    /// first second of the next pull. The runtime scripts run here on simulated time.
    /// </summary>
    [TestClass]
    public sealed class XanHandsEncounterTests
    {
        [TestMethod]
        public void TheRightHandSleepsUntilTheLeftHandIsHalfDead()
        {
            using var fight = new Fight();
            Assert.IsTrue(Fight.Asleep(fight.Right));
            fight.HealthOf(fight.Left, 60);
            fight.Wait(20_000);
            Assert.IsTrue(Fight.Asleep(fight.Right));
            fight.HealthOf(fight.Left, 54);
            fight.Wait(8_000);
            Assert.IsFalse(Fight.Asleep(fight.Right));
            Assert.IsTrue(Fight.Asleep(fight.Xan));
        }

        [TestMethod]
        public void AfterAWipeTheNextPullStartsFromTheBeginning()
        {
            using var fight = new Fight();
            for (int pull = 1; pull <= 3; pull++)
            {
                fight.HealthOf(fight.Left, 40);
                fight.Wait(8_000);
                Assert.IsFalse(Fight.Asleep(fight.Right), "pull " + pull + ": the Right Hand joins at the Left Hand's half");
                fight.HealthOf(fight.Right, 40);
                fight.Wait(35_000);
                Assert.IsFalse(Fight.Asleep(fight.Xan), "pull " + pull + ": the Deranged Xan joins at the Right Hand's half");

                fight.Wipe();

                Assert.IsTrue(Fight.Asleep(fight.Right), "wipe " + pull + ": the Right Hand sleeps again");
                Assert.IsTrue(Fight.Asleep(fight.Xan), "wipe " + pull + ": so does the Deranged Xan");
                Assert.IsFalse(Fight.Asleep(fight.Left), "The Left Hand is the one to pull.");
                fight.Wait(60_000);
                Assert.IsTrue(Fight.Asleep(fight.Right), "Nothing wakes it while the Left Hand is at full health.");
                Assert.IsTrue(Fight.Asleep(fight.Xan));
            }
        }

        /// <summary>Nobody could wake a Hand that went back to sleep after its waker's death: the raid would be stuck.</summary>
        [TestMethod]
        public void AWipeAfterAWakersDeathLeavesTheNextBossAwake()
        {
            using var fight = new Fight();
            fight.HealthOf(fight.Left, 40);
            fight.Wait(8_000);
            fight.Left.OnDeath();
            fight.Wait(1_000);
            fight.Right.OnReset();
            fight.Wait(5_000);
            Assert.IsFalse(Fight.Asleep(fight.Right));

            fight.HealthOf(fight.Right, 40);
            fight.Wait(35_000);
            fight.Right.OnDeath();
            fight.Wait(1_000);
            fight.Xan.OnReset();
            fight.Wait(5_000);
            Assert.IsFalse(Fight.Asleep(fight.Xan));
        }

        [TestMethod]
        public void ALeftHandKilledBetweenTwoBeatsStillWakesTheRightHand()
        {
            using var fight = new Fight();
            fight.HealthOf(fight.Left, 60);
            fight.Left.OnDeath();
            fight.Wait(5_000);
            Assert.IsFalse(Fight.Asleep(fight.Right));
        }

        [TestMethod]
        public void ARightHandThatResetsAloneIsCalledBackWhileTheLeftHandIsLow()
        {
            using var fight = new Fight();
            fight.HealthOf(fight.Left, 40);
            fight.Wait(8_000);
            fight.Right.OnReset();
            fight.Wait(200);
            Assert.IsTrue(Fight.Asleep(fight.Right));
            fight.Wait(8_000);
            Assert.IsFalse(Fight.Asleep(fight.Right));
        }

        [TestMethod]
        public void AWipeWhileTheNextBossIsStillWakingPutsItBackToSleep()
        {
            using var fight = new Fight();
            fight.HealthOf(fight.Left, 40);
            fight.Wait(2_500);
            Assert.IsTrue(Fight.Asleep(fight.Right), "called, not yet up");
            fight.HealthOf(fight.Left, 100);
            fight.Left.OnReset();
            fight.Wait(20_000);
            Assert.IsTrue(Fight.Asleep(fight.Right));
            fight.HealthOf(fight.Left, 40);
            fight.Wait(8_000);
            Assert.IsFalse(Fight.Asleep(fight.Right));
        }

        /// <summary>For the compiler: every NPC and item hash exists (these are Lost Eden overlay entries).</summary>
        public class EveryHashGameData : DispatchProxy
        {
            internal static IGameData Create() => Create<IGameData, EveryHashGameData>();

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                nameof(IGameData.HasMobTemplate) or nameof(IGameData.CanResolveMobHash) or nameof(IGameData.CanResolveItemHash) => true,
                "get_" + nameof(IGameData.RootPath) => Path.GetTempPath(),
                _ => throw new NotSupportedException("The script compiler asked for IGameData." + targetMethod?.Name),
            };
        }

        sealed class Fight : IDisposable
        {
            readonly RealDataZone _zone = new(6015);
            readonly List<NpcScriptRunner> _runners = new();
            long _now = Environment.TickCount64;

            internal Fight()
            {
                Xan = Boss("XABO", "Xan12_DerangedXan", new Vector3(100, 35, 90));
                Left = Boss("LHOI", "Xan12_LeftHand", new Vector3(110, 29.03, 65));
                Right = Boss("RHOR", "Xan12_RightHand", new Vector3(90, 29.03, 65));
                Wait(3_000);
            }

            internal NpcCharacter Left { get; }

            internal NpcCharacter Right { get; }

            internal NpcCharacter Xan { get; }

            /// <summary>Nobody can attack it and it notices nobody.</summary>
            internal static bool Asleep(NpcCharacter npc)
                => npc.BodyCantBeAttacked && npc.Stats.GetOrZero(CharacterStat.BreedHostility) == 0;

            internal void HealthOf(NpcCharacter npc, int percent)
                => npc.Stats.Set(CharacterStat.Health, npc.Stats.GetOrZero(CharacterStat.MaxHealth) / 100 * percent);

            /// <summary>Everyone is dead: each boss that fought resets, once as it turns home and once on arrival.</summary>
            internal void Wipe()
            {
                foreach (NpcCharacter npc in new[] { Left, Right, Xan, Right, Left, Xan })
                {
                    npc.OnReset();
                    Wait(1_000);
                }
            }

            internal void Wait(int milliseconds)
            {
                for (int passed = 0; passed < milliseconds; passed += 100)
                {
                    _now += 100;
                    foreach (NpcScriptRunner runner in _runners)
                        runner.Tick(_now);
                }
            }

            /// <summary>Any runtime NPC's body will do (the Hands' own templates are Lost Eden overlays): the script is what runs.</summary>
            NpcCharacter Boss(string hash, string script, Vector3 at)
            {
                string file = GameDataPaths.ResolveFile(GameDataPaths.ResolveRuntimeRoot(), "NpcScripts/" + script + ".json");
                if (!File.Exists(file))
                    Assert.Inconclusive("The runtime GameData has no " + script + " (set AO_REBIRTH_GAMEDATA_PATH).");
                NpcCharacter npc = _zone.Npc("CNUN", 80, at);
                npc.SpawnHash = hash;
                npc.Stats.Set(CharacterStat.BreedHostility, 0);
                npc.Stats.Set(CharacterStat.MaxHealth, 100_000);
                npc.Stats.Set(CharacterStat.Health, 100_000);
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(EveryHashGameData.Create())
                    .CompileProgram(script + ".json", document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));
                var runner = new NpcScriptRunner(program, ScriptArgs.Empty, npc);
                npc.AttachScript(runner);
                _runners.Add(runner);
                runner.Raise(NpcScriptTrigger.Spawned);
                return npc;
            }

            public void Dispose() => _zone.Dispose();
        }
    }
}
