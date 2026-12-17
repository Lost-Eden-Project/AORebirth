namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Text.Json;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.NpcScripts;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Handlers that come due while another handler runs wait for the runner instead of being lost: a HealthBelow
    /// threshold crossed mid-action (team request #112) and a Timer beat that fell during another handler (team request
    /// #140, Keeper of Tortured Souls' 15 s ability under its 3 s one). Handlers of equal trigger and priority keep
    /// their file order. Each handler counts its runs in a script var the test reads back.
    /// </summary>
    [TestClass]
    public sealed class NpcScriptDeferredHandlerTests
    {
        const int TimerVar = 0;
        const int PhaseVar = 1;
        const int TimerDoneVar = 2;

        [TestMethod]
        public void AHealthThresholdCrossedWhileAnotherHandlerRunsStartsWhenThatHandlerEndsAndFiresOncePerLife()
        {
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "AddVar": { "Var": 0, "Value": 1 } }, { "Wait": 5000 }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "HealthBelow", "Percent": 50, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } } ] } ]
                """);
            rig.Jump(60100);
            Assert.AreEqual(1, rig.Var(TimerVar), "the timer handler started and is in its 5 s wait");
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger);

            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Advance(2000);
            Assert.AreEqual(0, rig.Var(PhaseVar), "without Interrupts the phase does not break into the running handler");
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger);

            // The wait ends with no further hit: the phase comes on its own.
            rig.Advance(3300);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "the timer handler finished its wait");
            Assert.AreEqual(1, rig.Var(PhaseVar), "the deferred phase ran once the runner was free, with no further raise");

            // Once per life: a lower hit does not run it again...
            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 30);
            rig.Advance(500);
            Assert.AreEqual(1, rig.Var(PhaseVar));

            // ...until Reset re-arms it.
            rig.Runner.Raise(NpcScriptTrigger.Reset);
            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Advance(500);
            Assert.AreEqual(2, rig.Var(PhaseVar), "Reset re-arms the threshold");
        }

        [TestMethod]
        public void AHealthThresholdDeferredAndThenResetOrDeathNeverRuns()
        {
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "Wait": 5000 } ] },
                  { "On": "HealthBelow", "Percent": 50, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } } ] } ]
                """);
            rig.Jump(60100);
            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Runner.Raise(NpcScriptTrigger.Reset);
            rig.Advance(6000);
            Assert.AreEqual(0, rig.Var(PhaseVar), "the fight ended before the phase could start: it is dropped with the reset");

            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Advance(500);
            Assert.AreEqual(1, rig.Var(PhaseVar), "the reset re-armed it for the next fight");
        }

        [TestMethod]
        public void AnInterruptingHealthThresholdStillBreaksInAtOnceAndTheSuspendedHandlerResumes()
        {
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "AddVar": { "Var": 0, "Value": 1 } }, { "Wait": 5000 }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "HealthBelow", "Percent": 50, "Interrupts": true, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "Wait": 1000 } ] } ]
                """);
            rig.Jump(60100);
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger);

            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Advance(100);
            Assert.AreEqual(1, rig.Var(PhaseVar), "Interrupts: the phase breaks in at once");
            Assert.AreEqual("HealthBelow", rig.Runner.CurrentTrigger);

            // The interrupter ends: the suspended handler resumes where it was, in its 5 s wait, which still ends when it
            // was due (team request #168), and then runs to its end.
            rig.Advance(1300);
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger, "the interrupted handler resumed");
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "and its wait was not cut short by the interruption");
            rig.Advance(3800);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "the interrupted handler finished at its wait's due time");
            Assert.IsNull(rig.Runner.CurrentTrigger);

            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 30);
            rig.Advance(500);
            Assert.AreEqual(1, rig.Var(PhaseVar), "still once per life");
        }

        [TestMethod]
        public void AWaitInterruptedByAnInterruptingHandlerEndsAtItsOriginalDueTime()
        {
            // Team request #168: the interrupted handler's next op ran as soon as the interrupter ended.
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "AddVar": { "Var": 0, "Value": 1 } }, { "Wait": 10000 }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "Signal", "Interrupts": true, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "Wait": 1000 } ] } ]
                """);
            rig.Jump(60100);
            Assert.AreEqual(1, rig.Var(TimerVar), "the main handler is in its 10 s wait, due 10 s from now");

            rig.Advance(2000);
            rig.Runner.Raise(NpcScriptTrigger.Signal, 1);
            rig.Advance(100);
            Assert.AreEqual(1, rig.Var(PhaseVar), "the interrupting handler broke in");
            Assert.AreEqual("Signal", rig.Runner.CurrentTrigger);

            rig.Advance(1400);
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger, "the interrupter ended and the main handler resumed");
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "the main handler's next op did not run when the interrupter ended");

            // 3.5 s into the wait: the rest of it (6.5 s) still holds, and the op after it runs at the original due time.
            rig.Advance(6400);
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "still inside the original 10 s");
            rig.Advance(200);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "the op after the wait ran at the original due time");
            Assert.IsNull(rig.Runner.CurrentTrigger);
        }

        [TestMethod]
        public void AWaitWhoseDueTimePassedDuringTheInterruptionGoesOnAtOnceWhenTheInterrupterEnds()
        {
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "Wait": 2000 }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "HealthBelow", "Percent": 50, "Interrupts": true, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "Wait": 5000 } ] } ]
                """);
            rig.Jump(60100);
            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 40);
            rig.Advance(4900);
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "the interrupter holds the runner past the main wait's due time");
            Assert.AreEqual("HealthBelow", rig.Runner.CurrentTrigger);

            rig.Advance(300);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "the main handler went on at once: its wait had already run out");
            Assert.IsNull(rig.Runner.CurrentTrigger);
        }

        [TestMethod]
        public void AWaitWaveInterruptedByAHandlerWaitingOnAnotherTagKeepsItsOwnTagDeadlineAndClearedState()
        {
            // Main waits on tag A (an add is alive on it); the interrupter waits on tag B, which has nobody, so its wave
            // clears at once. The main wave must still wait for A, not take B's cleared state as its own.
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "AddVar": { "Var": 0, "Value": 1 } }, { "WaitWave": { "Tag": "A", "MaxMs": 30000, "AfterClearMs": 0 } }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "Signal", "Interrupts": true, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "WaitWave": { "Tag": "B", "MaxMs": 5000, "AfterClearMs": 1000 } } ] } ]
                """);
            NpcCharacter add = rig.AddTagged(tag: 0);
            rig.Jump(60100);
            Assert.AreEqual(1, rig.Var(TimerVar));
            Assert.AreEqual("Wave", rig.Runner.WaitState, "the main handler waits on tag A");

            rig.Advance(1000);
            rig.Runner.Raise(NpcScriptTrigger.Signal, 1);
            rig.Advance(100);
            Assert.AreEqual(1, rig.Var(PhaseVar), "the interrupter broke in");

            rig.Advance(1900);
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger, "the interrupter's B wave cleared and its grace ran out: the main handler resumed");
            Assert.AreEqual("Wave", rig.Runner.WaitState, "back in its own A wave");
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "A's add is alive: B's cleared wave did not end the main wave");

            rig.Advance(5000);
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "still waiting on A");

            add.Playfield = null;
            rig.Advance(400);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "A's add gone: the main wave cleared on its own tag");
            Assert.IsNull(rig.Runner.CurrentTrigger);
        }

        [TestMethod]
        public void AWaitWaveInterruptedKeepsItsDeadline()
        {
            // The wave's MaxMs is an absolute deadline: the interruption neither extends nor ends it.
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 60000, "Do": [ { "WaitWave": { "Tag": "A", "MaxMs": 10000 } }, { "AddVar": { "Var": 2, "Value": 1 } } ] },
                  { "On": "Signal", "Interrupts": true, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "WaitWave": { "Tag": "B", "MaxMs": 60000, "AfterClearMs": 2000 } } ] } ]
                """);
            rig.AddTagged(tag: 0);
            rig.Jump(60100);
            rig.Advance(1000);
            rig.Runner.Raise(NpcScriptTrigger.Signal, 1);
            rig.Advance(2500);
            Assert.AreEqual("Timer", rig.Runner.CurrentTrigger);
            Assert.AreEqual(0, rig.Var(TimerDoneVar));

            rig.Advance(6300);
            Assert.AreEqual(0, rig.Var(TimerDoneVar), "inside A's 10 s deadline with its add alive");
            rig.Advance(500);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "A's deadline came when it was due (within a poll), not at the resume");
        }

        [TestMethod]
        public void ATimerBeatUnderAnotherTimersHandlerIsDeferredNotLostAndNeverStacks()
        {
            // The Keeper: a 3 s ability and a 15 s one. Every 15 s beat falls on a 3 s beat (file order starts the 3 s
            // handler first), and the 15 s handler holds the runner for 10 s, over three 3 s beats.
            using var rig = new Rig("""
                [ { "On": "Timer", "EveryMs": 3000, "Do": [ { "AddVar": { "Var": 0, "Value": 1 } }, { "Wait": 500 } ] },
                  { "On": "Timer", "EveryMs": 15000, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } }, { "Wait": 10000 }, { "AddVar": { "Var": 2, "Value": 1 } } ] } ]
                """);
            int shortTimer = Array.FindIndex(rig.Program.Handlers, handler => handler.Filter == 3000);
            Assert.AreEqual(0, shortTimer, "file order: the 3 s handler is first");

            int mostPending = 0;
            // 164 s: the tenth 15 s beat (150 s) has started late and finished its 10 s wait; the eleventh (165 s) has not come.
            rig.Advance(164_000, () => mostPending = Math.Max(mostPending, rig.PendingCount(shortTimer)));

            Assert.AreEqual(10, rig.Var(PhaseVar), "every 15 s beat (15, 30, .. 150 s) ran its handler: none was lost under the 3 s handler or on a shared tick");
            Assert.AreEqual(10, rig.Var(TimerDoneVar), "and each ran to its end");
            Assert.IsTrue(rig.Var(TimerVar) > 0, "the 3 s handler runs too");
            Assert.IsTrue(rig.Var(TimerVar) < 54, "the 3 s beats that fell during the 15 s handler's 10 s wait folded into one pending start, not " + rig.Var(TimerVar) + " runs");
            Assert.AreEqual(1, mostPending, "never more than one pending beat per Timer handler");
        }

        [TestMethod]
        public void HandlersOfEqualTriggerAndPriorityKeepTheirFileOrder()
        {
            foreach (int count in new[] { 3, 20 })
            {
                var json = new StringBuilder("[");
                for (int i = 0; i < count; i++)
                    json.Append(i == 0 ? string.Empty : ",").Append("""{ "On": "Signal", "Do": [ { "AddVar": { "Var": """).Append(i % NpcScriptProgram.MaxVars).Append(""", "Value": 1 } } ] }""");
                json.Append(']');
                NpcScriptProgram program = Rig.Compile(json.ToString());
                Assert.AreEqual(count, program.Handlers.Length);
                for (int i = 1; i < count; i++)
                    Assert.IsTrue(program.Handlers[i - 1].Start < program.Handlers[i].Start, count + " handlers: handler " + i + " left its file order");
            }

            // Priority still wins over file order, and a different trigger still groups.
            NpcScriptProgram prioritised = Rig.Compile("""
                [ { "On": "Signal", "Do": [ { "AddVar": { "Var": 0, "Value": 1 } } ] },
                  { "On": "Signal", "Priority": 5, "Do": [ { "AddVar": { "Var": 1, "Value": 1 } } ] },
                  { "On": "Signal", "Do": [ { "AddVar": { "Var": 2, "Value": 1 } } ] } ]
                """);
            Assert.AreEqual(5, prioritised.Handlers[0].Priority);
            Assert.IsTrue(prioritised.Handlers[1].Start < prioritised.Handlers[2].Start, "the two priority-0 handlers keep their order after the priority-5 one");
        }

        /// <summary>An NPC running one program on a bare playfield, ticked on a clock the test moves.</summary>
        sealed class Rig : IDisposable
        {
            const int PlayfieldId = 4475;
            static readonly FieldInfo VarsField = typeof(NpcScriptRunner).GetField("_vars", BindingFlags.Instance | BindingFlags.NonPublic)!;
            static readonly FieldInfo PendingField = typeof(NpcScriptRunner).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
            static readonly FieldInfo TaggedField = typeof(NpcScriptRunner).GetField("_tagged", BindingFlags.Instance | BindingFlags.NonPublic)!;

            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            long _nowMs;

            internal Rig(string handlers)
            {
                _services = new ServiceCollection()
                    .AddSingleton(new DynelRegistry())
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new GameplaySettings())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);

                Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7001 }, new StubItemBuilder())
                {
                    Name = "Keeper",
                    Playfield = _playfield,
                    Attackable = true,
                    Position = new Vector3(0, 0, 0)
                };
                Npc.Stats.Set(CharacterStat.Level, 200);
                Npc.Stats.Set(CharacterStat.MaxHealth, 100000);
                Npc.Stats.Set(CharacterStat.Health, 100000);

                Program = Compile(handlers);
                // The runner arms its timers on the real clock; the rig's clock starts there and runs ahead of it.
                _nowMs = Environment.TickCount64;
                Runner = new NpcScriptRunner(Program, ScriptArgs.Empty, Npc);
                Npc.AttachScript(Runner);
            }

            internal NpcCharacter Npc { get; }

            internal NpcScriptProgram Program { get; }

            internal NpcScriptRunner Runner { get; }

            internal static NpcScriptProgram Compile(string handlers)
            {
                string json = """{ "Id": "Test_Deferred", "Handlers": """ + handlers + " }";
                using JsonDocument document = JsonDocument.Parse(json);
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(NpcScriptAggroTests.TemplatesOnlyGameData.Create(_ => false))
                    .CompileProgram("Test_Deferred.json", document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));
                return program;
            }

            internal int Var(int slot) => ((int[])VarsField.GetValue(Runner)!)[slot];

            /// <summary>An alive add on <paramref name="tag"/> (the tag's id: its order of first use in the program), as
            /// a SpawnNpc with that Tag leaves it.</summary>
            internal NpcCharacter AddTagged(int tag)
            {
                var add = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7100 + tag }, new StubItemBuilder())
                {
                    Name = "Add",
                    Playfield = _playfield,
                    Attackable = true,
                    Position = new Vector3(5, 0, 5)
                };
                add.Stats.Set(CharacterStat.Level, 200);
                add.Stats.Set(CharacterStat.MaxHealth, 1000);
                add.Stats.Set(CharacterStat.Health, 1000);
                Assert.IsFalse(add.IsDead);
                var tagged = (List<(NpcCharacter, int)>?)TaggedField.GetValue(Runner) ?? new List<(NpcCharacter, int)>();
                tagged.Add((add, tag));
                TaggedField.SetValue(Runner, tagged);
                return add;
            }

            /// <summary>Pending starts waiting for <paramref name="handler"/>.</summary>
            internal int PendingCount(int handler)
            {
                if (PendingField.GetValue(Runner) is not IList pending)
                    return 0;
                int count = 0;
                foreach (object entry in pending)
                {
                    if ((int)entry.GetType().GetProperty("Handler")!.GetValue(entry)! == handler)
                        count++;
                }

                return count;
            }

            /// <summary>Moves the clock straight to <paramref name="ms"/> from the start and ticks once.</summary>
            internal void Jump(int ms)
            {
                _nowMs += ms;
                Runner.Tick(_nowMs);
            }

            /// <summary>Moves the clock on and ticks the runner every 100 ms, as the NPC's cell does.</summary>
            internal void Advance(int ms, Action? afterEachTick = null)
            {
                long end = _nowMs + ms;
                while (_nowMs < end)
                {
                    _nowMs = Math.Min(end, _nowMs + 100);
                    Runner.Tick(_nowMs);
                    afterEachTick?.Invoke();
                }
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            public void Dispose() => _services.Dispose();
        }
    }
}
