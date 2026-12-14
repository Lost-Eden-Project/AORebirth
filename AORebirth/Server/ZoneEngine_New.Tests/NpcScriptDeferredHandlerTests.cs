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

            // The interrupter ends: the suspended handler resumes where it was (its wait is over with the interruption,
            // as a suspended wait always was) and runs to its end.
            rig.Advance(1300);
            Assert.AreEqual(1, rig.Var(TimerDoneVar), "the interrupted handler resumed and finished");
            Assert.IsNull(rig.Runner.CurrentTrigger);

            rig.Runner.Raise(NpcScriptTrigger.HealthBelow, 30);
            rig.Advance(500);
            Assert.AreEqual(1, rig.Var(PhaseVar), "still once per life");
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
