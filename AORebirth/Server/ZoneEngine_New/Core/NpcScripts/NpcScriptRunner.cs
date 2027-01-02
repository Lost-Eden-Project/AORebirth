namespace ZoneEngine_New.Core.NpcScripts;

using System;
using System.Collections.Generic;
using System.Globalization;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using MsgVector3 = LostEden.Protocol.GameData.Vector3;
using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// One NPC's execution of a <see cref="NpcScriptProgram"/>. Advanced from <see cref="NpcCharacter.Tick"/>, so it
/// only runs while the NPC's cell ticks; a waiting runner costs one compare per tick. Triggers arrive through
/// <see cref="Raise"/> from the engine's existing hooks and start their handler on the next tick, never inside the
/// hook. Everything runs on the playfield thread. An NPC may run more than one program: the first runner is its own
/// binding's, the <see cref="Next"/> ones are feature overlays (<see cref="ScriptBindingTarget.Feature"/>); every
/// entry point forwards along that chain.
/// </summary>
public sealed class NpcScriptRunner
{
    /// <summary>Instant ops one tick may run before yielding, so a bad loop in data costs a bounded slice.</summary>
    public const int OpBudget = 32;

    /// <summary>Live NPCs one runner may own at once (<see cref="ScriptOpCode.SpawnNpc"/>).</summary>
    public const int MaxOwnedNpcs = 16;

    /// <summary>
    /// SpawnNpc generations: a spawn point's NPC may spawn adds (depth 1) that spawn adds (depth 2) that spawn adds
    /// (depth 3), no further. Independent spawns count too, so a program that spawns itself still stops.
    /// </summary>
    public const int MaxSpawnDepth = 3;

    /// <summary>
    /// Handler starts one runner holds waiting (AddDied events, HealthBelow thresholds and Timer beats that fell while
    /// another handler ran); more are dropped with a warning.
    /// </summary>
    public const int MaxPendingStarts = 32;

    /// <summary>
    /// UseItem functions one runner holds waiting to come due (Searing Flame Wearitem 268355 has 31); more are dropped
    /// with a warning.
    /// </summary>
    public const int MaxPendingItemFunctions = 64;

    const int ArrivePollMs = 250;
    const int BusyPollMs = 500;
    const int CastPollMs = 250;
    const int SayMinIntervalMs = 1000;

    /// <summary>Where a warped recipient lands: this far from the NPC's centre, on the side it came from.</summary>
    const double FeetOffsetMeters = 1.5;

    readonly NpcScriptProgram _program;
    readonly ScriptArgs _args;
    readonly NpcCharacter _npc;

    int _handler = -1;
    int _pc;
    long _wakeAtMs = long.MaxValue;
    WaitKind _waiting;
    int _waitWaypoint = -1;
    int _waypointCursor;
    bool _moveRun;
    bool _moveDirect;
    bool _moveInFight;
    Vector3? _moveDestination;

    // One level of suspension: an interrupting handler runs, then the suspended one resumes where it was. A second
    // interrupt while one handler is already suspended is deferred (the pending queue), never run over the first:
    // Suspend is only called with nothing suspended.
    int _suspendedHandler = -1;
    int _suspendedPc;
    WaitKind _suspendedWaiting;
    int _suspendedWaypoint;
    // What the suspended handler was waiting for, so it resumes with the same wait (team request #168): a Wait's due
    // time, and a WaitWave's own tag, deadline and cleared state, whatever the interrupting handler waits on.
    long _suspendedWakeAtMs;
    int _suspendedWaveTag;
    long _suspendedWaveDeadlineMs;
    bool _suspendedWaveCleared;
    int _suspendedWaveAfterClearMs;

    ulong _onceFired;
    ulong _healthFired;
    ulong _rng;
    long _lastSayMs;
    readonly long[]? _cooldownUntilMs;
    readonly long[]? _timerDueMs;
    long _timerWakeMs = long.MaxValue;
    readonly int[]? _vars;
    bool _budgetWarned;
    bool _noRouteWarned;
    bool _spawnWarned;
    bool _detached;

    // SpawnNpc: the live NPCs this runner owns, for the cap and for despawning them with the owner.
    List<NpcCharacter>? _owned;

    // Pending starts: handlers that came due while another handler ran, oldest first. Queued, not dropped, so a slot
    // that loses its add while another handler runs still respawns (AddDied, waiting out its DelayMs), a boss phase
    // crossed mid-action still comes (HealthBelow), a timed ability still fires its beat (Timer), and an interrupting
    // handler that found one already suspended still runs. One entry per HealthBelow or Timer handler: a beat that
    // falls while one is pending folds into it. AddDied entries are marked (Once, cooldown) when queued; the others
    // when they start. The epoch moves on at the owner's death, reset or despawn, which cuts every earlier add loose;
    // the second wake lets a queued entry come due during another handler's wait.
    List<PendingStart>? _pending;
    long _pendingWakeMs = long.MaxValue;
    int _ownerEpoch;
    bool _pendingWarned;

    // CastNano RandomNearby: the locality query's buffer, reused across casts.
    List<NpcCharacter>? _nearby;
    List<Player>? _nearbyPlayers;

    // CastNano with Warp: the cast whose landing moves its recipient to the NPC's feet.
    int _pendingWarpNano;
    Identity _pendingWarpTarget;

    // Target Playfield: the op's resolved nano ids, reused across casts.
    List<int>? _castNanos;

    // UseItem: the item functions still due, oldest use first, and the earliest due time (a wake of its own, so they
    // come due during any handler's wait or none). Dropped at the NPC's death and despawn.
    List<PendingItemFunction>? _itemFunctions;
    long _itemWakeMs = long.MaxValue;
    bool _itemFunctionsWarned;

    sealed class PendingItemFunction(ItemTemplate template, ItemSpell spell, long dueMs, int remaining, long intervalMs)
    {
        public ItemTemplate Template { get; } = template;

        public ItemSpell Spell { get; } = spell;

        public long DueMs { get; set; } = dueMs;

        public int Remaining { get; set; } = remaining;

        public long IntervalMs { get; } = intervalMs;
    }

    enum WaitKind : byte
    {
        None,
        Delay,
        Arrive,
        Cast,
        Wave
    }

    // WaitWave: the tag waited on, the deadline, and whether the clear's grace has started.
    int _waveTag = -1;
    long _waveDeadlineMs;
    bool _waveCleared;

    // The adds spawned with a tag, for WaitWave (whatever OwnerDespawnDelaySeconds says).
    List<(NpcCharacter Add, int Tag)>? _tagged;

    /// <param name="Marked">Once and the cooldown were latched when the entry was queued (AddDied); otherwise they are
    /// checked and latched when it starts.</param>
    readonly record struct PendingStart(long DueMs, int Handler, bool Marked);

    public NpcScriptRunner(NpcScriptProgram program, ScriptArgs args, NpcCharacter npc)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(npc);
        _program = program;
        _args = args;
        _npc = npc;
        _rng = unchecked(0x9E3779B97F4A7C15UL ^ ((ulong)(uint)npc.Identity.Instance << 17) ^ (ulong)Environment.TickCount64);
        if (_rng == 0)
            _rng = 1;
        if (program.HasCooldowns)
            _cooldownUntilMs = new long[program.Handlers.Length];
        if (program.VarCount > 0)
            _vars = new int[program.VarCount];
        if (program.HasTimers)
        {
            _timerDueMs = new long[program.Handlers.Length];
            long now = Now();
            for (int i = 0; i < program.Handlers.Length; i++)
            {
                ScriptHandler handler = program.Handlers[i];
                if (handler.Trigger == NpcScriptTrigger.Timer)
                    _timerDueMs[i] = now + NextInt(handler.Filter, handler.Filter2);
            }

            ArmTimerWake();
            ArmIdleWake(now);
        }
    }

    public NpcScriptProgram Program => _program;

    /// <summary>The next program this NPC runs (a feature overlay), or null.</summary>
    public NpcScriptRunner? Next { get; private set; }

    /// <summary>Links <paramref name="runner"/> after the last runner of this chain.</summary>
    public void Append(NpcScriptRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        NpcScriptRunner last = this;
        while (last.Next != null)
            last = last.Next;
        last.Next = runner;
    }

    /// <summary>True when any program in the chain has a handler for <paramref name="trigger"/>.</summary>
    public bool Subscribes(NpcScriptTrigger trigger)
    {
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
        {
            if (runner._program.Subscribes(trigger))
                return true;
        }

        return false;
    }

    // Diagnostics (debug MCP).
    public string? CurrentTrigger => _handler >= 0 ? _program.Handlers[_handler].Trigger.ToString() : null;

    bool InDeathHandler => _handler >= 0 && _program.Handlers[_handler].Trigger == NpcScriptTrigger.Death;

    /// <summary>Program ids along the chain, comma separated.</summary>
    public string ProgramIds
    {
        get
        {
            string ids = _program.Id;
            for (NpcScriptRunner? overlay = Next; overlay != null; overlay = overlay.Next)
                ids += ", " + overlay._program.Id;
            return ids;
        }
    }

    public int ProgramCounter => _pc;

    public string WaitState => _waiting.ToString();

    public long WakeAtMs => _wakeAtMs;

    static long Now() => Environment.TickCount64;

    // ----------------------------------------------------------------------------------------------------------------
    // Triggers
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A trigger from a hook, to every program in the chain. One mask test when a program has no handler for it. The
    /// chosen handler starts on the NPC's next tick.
    /// </summary>
    public void Raise(NpcScriptTrigger trigger, int arg = 0)
    {
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
            runner.RaiseOwn(trigger, arg);
    }

    void RaiseOwn(NpcScriptTrigger trigger, int arg)
    {
        if (_detached)
            return;

        // The owner is gone for its adds whether or not a handler listens; what waited on this life (adds' deaths, a
        // phase, a beat) waits no more.
        if (trigger is NpcScriptTrigger.Death or NpcScriptTrigger.Reset)
        {
            ReleaseOwned(Now());
            CancelPending(Now());
        }

        // A dead NPC's used item does nothing more: the napalm's pulses stop with it.
        if (trigger == NpcScriptTrigger.Death)
            CancelItemFunctions();

        // A new fight gets its phases back, whether or not a handler listens for the reset itself.
        if (trigger == NpcScriptTrigger.Reset)
            _healthFired = 0;

        if (!_program.Subscribes(trigger))
            return;

        long now = Now();
        ScriptHandler[] handlers = _program.Handlers;
        for (int i = 0; i < handlers.Length; i++)
        {
            ScriptHandler handler = handlers[i];
            if (handler.Trigger != trigger)
                continue;
            if (!FilterMatches(handler, i, trigger, arg))
                continue;
            if (handler.Once && (_onceFired & (1UL << (i & 63))) != 0)
                continue;
            if (_cooldownUntilMs != null && _cooldownUntilMs[i] > now)
                continue;

            if (_handler >= 0 && (!handler.Interrupts || _suspendedHandler >= 0))
            {
                // Busy. A health threshold stays armed and its handler starts when the runner is free (team request
                // #112: a phase crossed mid-action is not lost); an interrupting handler that finds one already
                // suspended waits the same way rather than running over it. Any other trigger is dropped, as before.
                if (trigger == NpcScriptTrigger.HealthBelow || handler.Interrupts)
                    Defer(i, now);
                return;
            }

            // The threshold is spent by its roll, so ChancePercent is one roll per life, not one per hit.
            MarkHealthFired(trigger, i);
            if (handler.ChancePercent < 100 && NextInt(0, 99) >= handler.ChancePercent)
                continue;

            if (_handler >= 0)
                Suspend();

            DropPending(i);
            Start(i, now);
            return;
        }
    }

    bool FilterMatches(ScriptHandler handler, int index, NpcScriptTrigger trigger, int arg)
    {
        switch (trigger)
        {
            case NpcScriptTrigger.HealthBelow:
                // arg is the health percent after the hit; each threshold fires once per life (reset on Reset), and
                // counts as fired only when its handler gets to start (MarkHealthFired), not when it is crossed.
                return arg <= handler.Filter && (_healthFired & (1UL << (index & 63))) == 0;
            case NpcScriptTrigger.Arrived:
            case NpcScriptTrigger.Stuck:
                return handler.Filter < 0 || handler.Filter == arg;
            case NpcScriptTrigger.NanoEnded:
            case NpcScriptTrigger.Dialog:
            case NpcScriptTrigger.Signal:
            case NpcScriptTrigger.NpcSay:
                return handler.Filter == 0 || handler.Filter == arg;
            default:
                return true;
        }
    }

    /// <param name="mark">Latch Once and start the cooldown; false when that already happened at queue time.</param>
    void Start(int handlerIndex, long now, bool mark = true)
    {
        if (mark)
            MarkFired(handlerIndex, now);
        _handler = handlerIndex;
        _pc = _program.Handlers[handlerIndex].Start;
        _waiting = WaitKind.None;
        _waitWaypoint = -1;
        _wakeAtMs = now;
    }

    void MarkFired(int handlerIndex, long now)
    {
        ScriptHandler handler = _program.Handlers[handlerIndex];
        if (handler.Once)
            _onceFired |= 1UL << (handlerIndex & 63);
        if (_cooldownUntilMs != null && handler.CooldownMs > 0)
            _cooldownUntilMs[handlerIndex] = now + handler.CooldownMs;
    }

    void MarkHealthFired(NpcScriptTrigger trigger, int handlerIndex)
    {
        if (trigger == NpcScriptTrigger.HealthBelow)
            _healthFired |= 1UL << (handlerIndex & 63);
    }

    /// <summary>The running handler steps aside for an interrupting one. Only with nothing suspended already.</summary>
    void Suspend()
    {
        _suspendedHandler = _handler;
        _suspendedPc = _pc;
        _suspendedWaiting = _waiting;
        _suspendedWaypoint = _waitWaypoint;
        _suspendedWakeAtMs = _wakeAtMs;
        _suspendedWaveTag = _waveTag;
        _suspendedWaveDeadlineMs = _waveDeadlineMs;
        _suspendedWaveCleared = _waveCleared;
        _suspendedWaveAfterClearMs = _waveAfterClearMs;
        if (_waiting == WaitKind.Arrive)
            _npc.Brain?.ScriptReleaseMovement();
        _handler = -1;
        _waiting = WaitKind.None;
    }

    void EndHandler(long now)
    {
        _handler = -1;
        _waiting = WaitKind.None;
        _waitWaypoint = -1;
        if (_suspendedHandler >= 0)
        {
            _handler = _suspendedHandler;
            _pc = _suspendedPc;
            _waiting = _suspendedWaiting;
            _waitWaypoint = _suspendedWaypoint;
            _suspendedHandler = -1;
            // A walk that was cut short is re-issued from the same op.
            if (_waiting == WaitKind.Arrive)
            {
                _waiting = WaitKind.None;
                _pc--;
            }

            // A Wait ends when it was due, or at once if that passed during the interruption. A WaitWave takes back
            // its own state and polls now: its deadline and grace are absolute times, so they too run on as they were.
            _wakeAtMs = now;
            if (_waiting == WaitKind.Delay)
            {
                _wakeAtMs = Math.Max(now, _suspendedWakeAtMs);
            }
            else if (_waiting == WaitKind.Wave)
            {
                _waveTag = _suspendedWaveTag;
                _waveDeadlineMs = _suspendedWaveDeadlineMs;
                _waveCleared = _suspendedWaveCleared;
                _waveAfterClearMs = _suspendedWaveAfterClearMs;
            }

            ArmPendingWake(now);
            return;
        }

        ArmIdleWake(now);
    }

    /// <summary>Nothing runs: the next wake is the queue's (timers have a wake of their own, <see cref="_timerWakeMs"/>).</summary>
    void ArmIdleWake(long now)
    {
        _wakeAtMs = long.MaxValue;
        ArmPendingWake(now);
    }

    /// <summary>The earliest Timer due time; never when the program has no timers.</summary>
    void ArmTimerWake()
    {
        _timerWakeMs = long.MaxValue;
        if (_timerDueMs == null)
            return;
        for (int i = 0; i < _timerDueMs.Length; i++)
        {
            if (_program.Handlers[i].Trigger == NpcScriptTrigger.Timer && _timerDueMs[i] < _timerWakeMs)
                _timerWakeMs = _timerDueMs[i];
        }
    }

    /// <summary>
    /// Every Timer that has come due: its period re-arms from now whatever happens to this beat. The beat starts its
    /// handler at once when the runner is free, breaks in when the handler Interrupts (one level, as a raised trigger
    /// does), and otherwise waits in the pending queue for the runner (team request #140: Keeper of Tortured Souls'
    /// 15 s ability fell due while its 3 s one ran and never came). A beat that falls while one of the same handler is
    /// already pending folds into it: beats do not stack up.
    /// </summary>
    void TryStartDueTimer(long now)
    {
        if (_timerDueMs == null)
            return;
        for (int i = 0; i < _timerDueMs.Length; i++)
        {
            ScriptHandler handler = _program.Handlers[i];
            if (handler.Trigger != NpcScriptTrigger.Timer || _timerDueMs[i] > now)
                continue;
            _timerDueMs[i] = now + NextInt(handler.Filter, handler.Filter2);
            if (_handler >= 0 && (!handler.Interrupts || _suspendedHandler >= 0))
            {
                Defer(i, now);
                continue;
            }

            if (handler.ChancePercent < 100 && NextInt(0, 99) >= handler.ChancePercent)
                continue;
            if (_handler >= 0)
                Suspend();
            DropPending(i);
            Start(i, now);
        }

        ArmTimerWake();
    }

    /// <summary>The NPC left the world: drop the movement lease, let the adds go and go quiet, along the chain.</summary>
    public void OnDespawn()
    {
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
            runner.OnDespawnOwn();
    }

    void OnDespawnOwn()
    {
        if (_detached)
            return;

        _detached = true;
        ReleaseOwned(Now());
        _ownerEpoch++;
        _pending?.Clear();
        _pendingWakeMs = long.MaxValue;
        CancelItemFunctions();
        ClearPendingWarp();
        _handler = -1;
        _suspendedHandler = -1;
        _waiting = WaitKind.None;
        _wakeAtMs = long.MaxValue;
        _timerWakeMs = long.MaxValue;
        _npc.Brain?.ScriptReleaseMovement();
    }

    /// <summary>
    /// A nano the NPC cast has landed on <paramref name="recipient"/> (<see cref="NanoRuntime"/>). A CastNano that
    /// asked for a warp moves the recipient to the NPC's feet now, after the buff is on it.
    /// </summary>
    public void OnCastLanded(int nanoId, Character recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
        {
            if (runner._detached || runner._pendingWarpNano != nanoId || !runner._pendingWarpTarget.Equals(recipient.Identity))
                continue;
            runner.ClearPendingWarp();
            runner.WarpToFeet(recipient);
        }
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Tick
    // ----------------------------------------------------------------------------------------------------------------

    public void Tick(long nowMs)
    {
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
            runner.TickOwn(nowMs);
    }

    void TickOwn(long nowMs)
    {
        if ((nowMs < _wakeAtMs && nowMs < _pendingWakeMs && nowMs < _itemWakeMs && nowMs < _timerWakeMs) || _detached)
            return;

        if (nowMs >= _itemWakeMs)
        {
            RunDueItemFunctions(nowMs);
            // Woken only for the item, or the item ended the NPC: the handler's own wait goes on.
            if (_detached || (nowMs < _wakeAtMs && nowMs < _pendingWakeMs && nowMs < _timerWakeMs))
                return;
        }

        // What waited for the runner goes first (oldest first), then the beats that fall now; while a handler runs,
        // each either breaks in (Interrupts) or joins the queue.
        if (nowMs >= _pendingWakeMs)
            TryStartDuePending(nowMs);
        if (nowMs >= _timerWakeMs)
            TryStartDueTimer(nowMs);

        if (_handler < 0)
        {
            ArmIdleWake(nowMs);
            return;
        }

        // Woken only for the queue or a timer, and nothing of this handler's: its own wait goes on.
        if (nowMs < _wakeAtMs)
            return;

        if (_waiting == WaitKind.Arrive && !PollArrival(nowMs))
            return;

        if (_waiting == WaitKind.Wave && !PollWave(nowMs))
            return;

        if (_waiting == WaitKind.Cast)
        {
            if (_npc.IsCastingNano && !_npc.IsDead)
            {
                _wakeAtMs = nowMs + CastPollMs;
                return;
            }

            // The cast is over; a landing already warped, anything else (resisted, interrupted) warps nobody.
            ClearPendingWarp();
        }

        _waiting = WaitKind.None;
        Execute(nowMs);
    }

    /// <summary>True when the walk is over (arrived, stuck, or the NPC cannot walk) and ops may continue.</summary>
    bool PollArrival(long now)
    {
        NpcBrain? brain = _npc.Brain;
        if (brain == null || _npc.IsDead)
            return true;

        // The walk is over before the trigger is raised: an interrupting Arrived handler then suspends a handler
        // that is past its MoveTo, so resuming does not walk to the same waypoint again.
        switch (brain.ConsumeScriptMoveResult())
        {
            case ScriptMoveResult.Arrived:
                _waiting = WaitKind.None;
                _moveDestination = null;
                _wakeAtMs = now;
                Raise(NpcScriptTrigger.Arrived, _waitWaypoint);
                return true;
            case ScriptMoveResult.NoRoute:
                WarnNoRoute();
                goto case ScriptMoveResult.Stuck;
            case ScriptMoveResult.Stuck:
                _waiting = WaitKind.None;
                _moveDestination = null;
                _wakeAtMs = now;
                Raise(NpcScriptTrigger.Stuck, _waitWaypoint);
                return true;
        }

        // Near the end of a leg that the next op walks on from: the program goes on now, so that leg chains onto this
        // one and the NPC passes the point instead of braking to a stop and waiting out a poll and a think.
        if (_moveDestination is not null && brain.ScriptMoveNearEnd && NextOpWalks())
        {
            _waiting = WaitKind.None;
            _moveDestination = null;
            _wakeAtMs = now;
            Raise(NpcScriptTrigger.Arrived, _waitWaypoint);
            return true;
        }

        if (brain.ScriptHoldsMovement)
        {
            _wakeAtMs = now + ArrivePollMs;
            return false;
        }

        // The brain dropped the lease for a fight or a leash. Wait it out, then ask for the walk again. A walk that goes
        // on in a fight (InFight) waits out only a leash or a calm.
        if (_moveInFight ? !brain.CanScriptWalkInFight : brain.IsBusy)
        {
            _wakeAtMs = now + BusyPollMs;
            return false;
        }

        if (_moveDestination is Vector3 destination)
        {
            brain.ScriptMoveTo(destination, _moveRun, _moveDirect, _moveInFight);
            _wakeAtMs = now + ArrivePollMs;
            return false;
        }

        return true;
    }

    /// <summary>
    /// A walk point the NPC has no navmesh route to is a data problem (the point is off this NPC's island): say which
    /// program, NPC and point once, as the op-budget warning does, so the script can be fixed (or the leg made Direct).
    /// </summary>
    void WarnNoRoute()
    {
        if (_noRouteWarned)
            return;

        _noRouteWarned = true;
        _npc.Playfield?.GetService<Logging.IZoneLogger>()?.Warn(
            "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " (" + _npc.Identity.Instance
            + ") has no navmesh route from " + Point(_npc.Position) + " to "
            + (_moveDestination is Vector3 point ? Point(point) : "?") + "; the walk ends as Stuck");

        static string Point(Vector3 p) => string.Create(CultureInfo.InvariantCulture, $"[{p.x:0.##}, {p.y:0.##}, {p.z:0.##}]");
    }

    /// <summary>The op the running handler executes next is a walk (through any Gotos, as a patrol loop jumps back).</summary>
    bool NextOpWalks()
    {
        if (_handler < 0)
            return false;

        ScriptOp[] ops = _program.Ops;
        ScriptHandler handler = _program.Handlers[_handler];
        int pc = _pc;
        for (int hops = 0; hops < 4; hops++)
        {
            if (pc < handler.Start || pc >= handler.End)
                return false;

            ScriptOp op = ops[pc];
            if (op.Code != ScriptOpCode.Goto)
                return op.Code == ScriptOpCode.MoveTo;
            pc = op.A;
        }

        return false;
    }

    /// <summary>
    /// <paramref name="ms"/> at the playfield's <see cref="AcgDungeonPlayfield.ScriptTimePercent"/> (a dungeon
    /// a GM runs faster); as written everywhere else.
    /// </summary>
    long Scaled(long ms)
        => _npc.Playfield is AcgDungeonPlayfield { ScriptTimePercent: not 100 and var percent }
            ? Math.Max(1, ms * percent / 100) : ms;

    void Execute(long now)
    {
        ScriptOp[] ops = _program.Ops;
        int budget = OpBudget;
        while (_handler >= 0)
        {
            if (budget-- <= 0)
            {
                if (!_budgetWarned)
                {
                    _budgetWarned = true;
                    _npc.Playfield?.GetService<Logging.IZoneLogger>()?.Warn(
                        "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " hit the op budget; yielding");
                }

                _wakeAtMs = now + ArrivePollMs;
                return;
            }

            ScriptHandler handler = _program.Handlers[_handler];
            if (_pc < handler.Start || _pc >= handler.End)
            {
                EndHandler(now);
                return;
            }

            ScriptOp op = ops[_pc++];
            switch (op.Code)
            {
                case ScriptOpCode.End:
                    EndHandler(now);
                    return;

                case ScriptOpCode.Wait:
                    _waiting = WaitKind.Delay;
                    _wakeAtMs = now + Scaled(NextInt(op.A, op.B));
                    return;

                case ScriptOpCode.MoveTo:
                    if (BeginMove(op, now))
                        return;
                    break;

                case ScriptOpCode.Emote:
                    DoEmote(op);
                    if (op.B > 0)
                    {
                        _waiting = WaitKind.Delay;
                        _wakeAtMs = now + op.B;
                        return;
                    }

                    break;

                case ScriptOpCode.Say:
                    DoSay(op, now);
                    break;

                case ScriptOpCode.SpawnWorldItem:
                    DoSpawnWorldItem(op);
                    break;

                case ScriptOpCode.Gfx:
                    DoGfx(op);
                    break;

                case ScriptOpCode.GfxEffect:
                    DoGfxEffect(IntValue(op.A));
                    break;

                case ScriptOpCode.SpawnNpc:
                    DoSpawnNpc(op, now);
                    break;

                case ScriptOpCode.Signal:
                    DoSignal(op);
                    break;

                case ScriptOpCode.OpenRaidShip:
                    DoOpenRaidShip(op);
                    break;

                case ScriptOpCode.CloseRaidShip:
                    if (_npc.Playfield is Playfield shipPlayfield)
                        shipPlayfield.GetService<Cities.CityRaidShipService>()?.Close(shipPlayfield.Identity.Instance,
                            "closed by " + (_npc.SpawnHash ?? _npc.Name) + " " + _npc.Identity.Instance + (_npc.IsDead ? " at its death" : string.Empty));
                    break;

                case ScriptOpCode.Aggro:
                    DoAggro(op);
                    break;

                case ScriptOpCode.AttackNpc:
                    DoAttackNpc(op);
                    break;

                case ScriptOpCode.CompleteQuest:
                    DoCompleteQuest(op);
                    break;

                case ScriptOpCode.RemoveNano:
                    DoRemoveNano(op);
                    break;

                case ScriptOpCode.ApplyFlagNano:
                    DoApplyFlagNano(op);
                    break;

                case ScriptOpCode.UseItem:
                    DoUseItem(op, now);
                    break;

                case ScriptOpCode.SendScript:
                    DoSendScript(op);
                    break;

                case ScriptOpCode.DrainController:
                    _npc.Playfield?.GetService<Cities.CityService>()?.DrainNear(_npc.Playfield, _npc, op.A, op.B / 1000f);
                    break;

                case ScriptOpCode.SummonPet:
                    DoSummonPet(op);
                    break;

                case ScriptOpCode.WaitWave:
                    _waiting = WaitKind.Wave;
                    _waveTag = op.A;
                    _waveDeadlineMs = now + Scaled(op.B);
                    _waveCleared = false;
                    _waveAfterClearMs = (int)Scaled(op.C);
                    _wakeAtMs = now;
                    return;

                case ScriptOpCode.CastNano:
                    if (BeginCast(op, now))
                        return;
                    break;

                case ScriptOpCode.Despawn:
                    _handler = -1;
                    _suspendedHandler = -1;
                    _wakeAtMs = long.MaxValue;
                    _npc.Brain?.ScriptReleaseMovement();
                    _npc.DespawnAsDeath();
                    return;

                case ScriptOpCode.SetStat:
                    _npc.Stats.Set((CharacterStat)op.A, op.B, StatDetail.Base, dirty: true);
                    if (op.C != 0)
                        ShowSetStat((CharacterStat)op.A, op.B);
                    break;

                case ScriptOpCode.SetVar:
                    if (_vars != null && op.A < _vars.Length)
                        _vars[op.A] = op.B;
                    break;

                case ScriptOpCode.AddVar:
                    if (_vars != null && op.A < _vars.Length)
                        _vars[op.A] += op.B;
                    break;

                case ScriptOpCode.If:
                    if (Evaluate(op))
                        _pc = op.D;
                    break;

                case ScriptOpCode.Goto:
                    _pc = op.A;
                    break;

                case ScriptOpCode.Random:
                    _pc = _program.Jumps[op.B + PickBlock(op)];
                    break;

                case ScriptOpCode.Restart:
                {
                    _suspendedHandler = -1;
                    _npc.Brain?.ScriptReleaseMovement();
                    _handler = -1;
                    int target = FirstHandler((NpcScriptTrigger)op.A);
                    if (target < 0)
                    {
                        ArmIdleWake(now);
                        return;
                    }

                    Start(target, now);
                    break;
                }

                case ScriptOpCode.ReleaseMovement:
                    _moveDestination = null;
                    _npc.Brain?.ScriptReleaseMovement();
                    break;

                case ScriptOpCode.SetHome:
                    if (_npc.Brain is { } homeBrain && TryResolvePoint(op, out Vector3 newHome, out _))
                        homeBrain.SetHome(newHome);
                    break;

                case ScriptOpCode.Teleport:
                    DoTeleport(op);
                    break;
            }
        }
    }

    int FirstHandler(NpcScriptTrigger trigger)
    {
        ScriptHandler[] handlers = _program.Handlers;
        for (int i = 0; i < handlers.Length; i++)
        {
            if (handlers[i].Trigger == trigger)
                return i;
        }

        return -1;
    }

    bool Evaluate(ScriptOp op)
    {
        switch ((ScriptPredicate)op.A)
        {
            case ScriptPredicate.VarEquals: return Var(op.B) == op.C;
            case ScriptPredicate.VarNotEquals: return Var(op.B) != op.C;
            case ScriptPredicate.VarLessThan: return Var(op.B) < op.C;
            case ScriptPredicate.VarGreaterThan: return Var(op.B) > op.C;
            case ScriptPredicate.HealthBelow: return HealthPercent() < op.B;
            case ScriptPredicate.HasTarget: return (_npc.FightingTarget.Instance != 0) == (op.B != 0);
            case ScriptPredicate.Chance: return NextInt(0, 99) < op.B;
            case ScriptPredicate.GroupSizeAtLeast:
                return RaidGroup(op.C).Members >= op.B;
            case ScriptPredicate.PlayerWithin:
                return PlayerWithin(op.B);
            case ScriptPredicate.RoomItemSpawns:
                return _npc.RoomItemSpawns != null;
            case ScriptPredicate.ControllerChargeBelow:
                return _npc.Playfield?.GetService<Cities.CityService>()?.ChargeNear(_npc.Playfield, _npc) is float charge
                    && charge * 100f < op.B;
            default: return false;
        }
    }

    /// <summary>Variable <paramref name="slot"/> of this program; 0 when it was never set.</summary>
    internal int ReadVar(int slot) => slot < 0 ? 0 : Var(slot);

    int Var(int slot) => _vars != null && slot < _vars.Length ? _vars[slot] : 0;

    /// <summary>Height within which If PlayerWithin counts a player: one storey, never the next floor of a dungeon.</summary>
    internal const float PlayerWithinHeight = 20f;

    List<Player>? _playersNear;

    bool PlayerWithin(int metres)
    {
        if (_npc.Playfield is not ZoneEngine_New.Core.Playfield.Playfield playfield)
            return false;
        _playersNear ??= new List<Player>();
        playfield.GetRequiredService<DynelRegistry>().CopyPlayers(_playersNear);
        double range2 = metres * (double)metres;
        bool found = false;
        foreach (Player player in _playersNear)
        {
            if (player.IsDead || Math.Abs(player.Position.yf - _npc.Position.yf) > PlayerWithinHeight)
                continue;
            double dx = player.Position.xf - _npc.Position.xf, dz = player.Position.zf - _npc.Position.zf;
            if (dx * dx + dz * dz <= range2)
            {
                found = true;
                break;
            }
        }
        _playersNear.Clear();
        return found;
    }

    int HealthPercent()
    {
        int max = _npc.Stats.GetOrZero(CharacterStat.MaxHealth);
        if (max <= 0)
            return 100;
        return (int)Math.Clamp(_npc.Stats.GetOrZero(CharacterStat.Health) * 100L / max, 0, 100);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Verbs
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>Starts a walk and returns true when the op blocks; false when the NPC cannot walk and ops go on.</summary>
    bool BeginMove(ScriptOp op, long now)
    {
        NpcBrain? brain = _npc.Brain;
        if (brain == null || _npc.IsDead || _npc.IsImmobile)
            return false;

        if (!TryResolvePoint(op, out Vector3 target, out int waypoint))
            return false;

        _moveDestination = target;
        _moveRun = (op.C & 1) != 0;
        _moveDirect = (op.C & 2) != 0;
        _moveInFight = (op.C & 4) != 0;
        _waitWaypoint = waypoint;
        _waiting = WaitKind.Arrive;
        _wakeAtMs = now + ArrivePollMs;
        if (_moveInFight ? brain.CanScriptWalkInFight : !brain.IsBusy)
            brain.ScriptMoveTo(target, _moveRun, _moveDirect, _moveInFight);
        return true;
    }

    /// <summary>The point a MoveTo / SetHome op names through its D kind; false when it names nothing usable.</summary>
    bool TryResolvePoint(ScriptOp op, out Vector3 point, out int waypoint)
    {
        point = default!;
        waypoint = -1;
        Vector3? destination;
        switch (op.D)
        {
            case 5:
                destination = _npc.Playfield?.GetService<Cities.CityService>()?.ControllerNear(_npc.Playfield, _npc);
                break;
            case 4:
                destination = _npc.Position;
                break;
            case 3:
                destination = _npc.Brain?.Home;
                break;
            case 2:
            {
                Vector3[]? route = ParamVectors(op.A);
                if (route == null || route.Length == 0)
                    return false;
                waypoint = _waypointCursor % route.Length;
                _waypointCursor = (waypoint + 1) % route.Length;
                destination = route[waypoint];
                break;
            }

            case 1:
            {
                Vector3[]? route = ParamVectors(op.A);
                if (route == null || op.B >= route.Length)
                    return false;
                waypoint = op.B;
                destination = route[op.B];
                break;
            }

            default:
                destination = op.A < _program.Vectors.Length ? _program.Vectors[op.A] : null;
                break;
        }

        if (destination is not Vector3 target)
            return false;

        point = target;
        return true;
    }

    Vector3[]? ParamVectors(int reference)
    {
        if (!ScriptOp.IsParam(reference))
            return null;
        int slot = ScriptOp.ParamSlot(reference);
        return slot < _args.Vectors.Length ? _args.Vectors[slot] : null;
    }

    int IntValue(int reference)
    {
        if (!ScriptOp.IsParam(reference))
            return reference;
        int slot = ScriptOp.ParamSlot(reference);
        return slot < _args.Ints.Length ? _args.Ints[slot] : 0;
    }

    string? StringValue(int reference)
    {
        if (ScriptOp.IsParam(reference))
        {
            int slot = ScriptOp.ParamSlot(reference);
            return slot < _args.Strings.Length ? _args.Strings[slot] : null;
        }

        return reference >= 0 && reference < _program.Strings.Length ? _program.Strings[reference] : null;
    }

    Vector3? VectorValue(int reference)
    {
        if (reference == ScriptOp.None)
            return null;
        if (ScriptOp.IsParam(reference))
        {
            Vector3[]? vectors = ParamVectors(reference);
            return vectors is { Length: > 0 } ? vectors[0] : null;
        }

        return reference < _program.Vectors.Length ? _program.Vectors[reference] : null;
    }

    void DoEmote(ScriptOp op)
    {
        int anim = IntValue(op.A);
        if (anim < NpcScriptCompiler.MinSocialAnim || anim > NpcScriptCompiler.MaxSocialAnim || _npc.IsDead)
            return;

        // The same command a player's emote is relayed with: the client acts on CommandState 1 and treats any ref
        // that is not its own as foreign, so every receiver plays it.
        _npc.Cell?.Announce(new SocialActionCmdMessage
        {
            Identity = _npc.Identity,
            Verification = 1,
            Command = 0,
            Action = (SocialAction)anim
        });
    }

    void DoSay(ScriptOp op, long now)
    {
        if (now - _lastSayMs < SayMinIntervalMs)
            return;
        string? text = StringValue(op.A);
        if (string.IsNullOrEmpty(text))
            return;
        _lastSayMs = now;
        _npc.Playfield?.GetService<VicinityChatRelay>()?.Speak(_npc, text, (ChatMessageType)op.B);
    }

    /// <summary>
    /// <see cref="ScriptOpCode.Teleport"/>: the NPC is set down at the point on the floor, as a returning pet is, and its
    /// observers told where it stands. Hate, fighting target and the fight go on from there; with SetHome its home moves
    /// to the landing so the leash measures from it. A rooted or immobile NPC moves too: the script places it.
    /// </summary>
    void DoTeleport(ScriptOp op)
    {
        if (_npc.Brain is not { } brain || _npc.IsDead || !TryResolvePoint(op, out Vector3 to, out _))
            return;

        brain.WarpTo(to);
        if ((op.C & NpcScriptCompiler.TeleportSetHome) != 0)
            brain.SetHome(_npc.Position);
    }

    void DoSpawnWorldItem(ScriptOp op)
    {
        if (_npc.IsReturnedObjective)
            return;
        // A Death handler runs on the corpse-to-be, so it may still drop an item where the NPC fell; any other
        // handler stops littering once the NPC is dead.
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || (_npc.IsDead && !InDeathHandler))
            return;
        // At is a world position, unmoved by where the NPC stands, faces or teleports, and the item faces the world's
        // own way. An offset is in the NPC's own frame: x to its right, y up, z ahead, so [1, 0, 0] lands at its right
        // side whichever way it faces.
        bool absolute = (op.D & NpcScriptCompiler.WorldItemAt) != 0;
        Vector3 at = _npc.Position;
        Quaternion facing = _npc.Rotation;
        if (VectorValue(op.B) is Vector3 place)
        {
            if (absolute)
            {
                at = new Vector3(place.x, place.y, place.z);
                facing = new Quaternion(0, 0, 0, 1);
            }
            else
            {
                var turned = (Vector3)_npc.Rotation.RotateVector3(place);
                at = new Vector3(at.x + turned.x, at.y + turned.y, at.z + turned.z);
            }
        }
        else if (absolute)
        {
            // An At param the binding left unset names no place: nothing is laid rather than one at the NPC's feet.
            return;
        }

        string? hash = StringValue(op.A);
        if (string.IsNullOrEmpty(hash))
            return;
        HashItemMinter? minter = playfield.GetService<HashItemMinter>();
        SpawnService? spawns = playfield.GetService<SpawnService>();
        if (minter == null || spawns == null || !minter.TryMint(hash, Math.Max(1, op.C), ItemSource.Other, out Item item))
            return;

        // A collision item (Alien Mine 287850) fires its OnEnter on whoever steps onto it, as a placed one does.
        spawns.SpawnScriptedItem(item, at, facing, TimeSpan.FromSeconds(op.D & ~NpcScriptCompiler.WorldItemFlags),
            whileInside: (op.D & NpcScriptCompiler.WorldItemWhileInside) != 0);
    }

    /// <summary>
    /// <see cref="ScriptOpCode.OpenRaidShip"/>: the city raid ship of this director's raid group, its door at the offset
    /// in the NPC's frame (or at the NPC).
    /// </summary>
    void DoOpenRaidShip(ScriptOp op)
    {
        // A program runs on its NPC's playfield tick, so a director with no playfield has left it: nothing to open on.
        Playfield? playfield = _npc.Playfield;
        if (playfield == null)
            return;
        string? mission = StringValue(op.A);
        if (string.IsNullOrEmpty(mission))
        {
            playfield.GetService<Logging.IZoneLogger>()?.Warn("City raid ship not opened director=" + _npc.Identity.Instance
                + ": program '" + _program.Id + "' names no mission");
            return;
        }

        Vector3 at = _npc.Position;
        if (VectorValue(op.B) is Vector3 offset)
        {
            var turned = (Vector3)_npc.Rotation.RotateVector3(offset);
            at = new Vector3(at.x + turned.x, at.y + turned.y, at.z + turned.z);
        }

        if (playfield.GetService<Cities.CityService>() is not { } cities)
        {
            playfield.GetService<Logging.IZoneLogger>()?.Warn("City raid ship not opened director=" + _npc.Identity.Instance
                + " playfield=" + playfield.Identity.Instance + ": the playfield has no city service");
            return;
        }

        cities.OpenRaidShip(_npc, at, mission, TimeSpan.FromSeconds(op.C), op.D);
    }

    /// <summary>The Set function type (0xCF22): the effect identity type of a SetStat Show.</summary>
    const int SetFunctionType = 53026;

    /// <summary>The GfxEffect function type (0xCF26): the effect identity type of a GfxEffect op.</summary>
    const int GfxEffectFunctionType = 53030;

    /// <summary>Effect instances for SetStat Show and GfxEffect, unique per process as retail's are.</summary>
    static int _setEffectInstance;

    /// <summary>GfxEffect: plays <paramref name="gfx"/> on the NPC for its observers as a SpellList GfxEffect function effect.</summary>
    void DoGfxEffect(int gfx)
    {
        if (gfx <= 0 || _npc.Cell == null)
            return;

        _npc.Cell.Announce(new SpellListMessage
        {
            Identity = _npc.Identity,
            Spells = [Effect(SpellFunction.GfxEffect, (SpellPropertyOperator.Value, gfx))],
            Source = Identity.None,
            Unknown1 = _npc.Identity,
            Name = string.Empty
        });
    }

    /// <summary>
    /// SetStat Show: tells the NPC's observers the stat changed the way retail does for a Fresh Recruit hatching (a
    /// SpellList Set function effect on it), so the client applies it at once: Scale grows the model. The stat itself is
    /// already set, so later spawn packets carry the new value.
    /// </summary>
    void ShowSetStat(CharacterStat stat, int value)
    {
        if (_npc.Cell == null)
            return;

        _npc.Cell.Announce(new SpellListMessage
        {
            Identity = _npc.Identity,
            Spells = [Effect(SpellFunction.Set, (SpellPropertyOperator.Stat, (int)stat), (SpellPropertyOperator.Value, value))],
            Source = Identity.None,
            Unknown1 = _npc.Identity,
            Name = string.Empty
        });
    }

    /// <summary>
    /// One spell of a SpellList as retail sends these effects (Fresh Recruit hatch, capture 2026-11-09): the function,
    /// a fresh instance, no criteria, the common Duration 1, then the arguments given; every other argument 0.
    /// </summary>
    static SpellData Effect(SpellFunction function, params (SpellPropertyOperator Property, int Value)[] arguments)
    {
        var spell = new SpellData { Function = function, Unknown1 = System.Threading.Interlocked.Increment(ref _setEffectInstance), Version = SpellFormats.Version };
        spell.Properties[SpellPropertyOperator.Duration] = 1;
        foreach ((SpellPropertyOperator property, int value) in arguments)
            spell.Properties[property] = value;
        return spell;
    }

    void DoGfx(ScriptOp op)
    {
        int gfx = IntValue(op.A);
        if (gfx <= 0 || gfx == GfxTriggerMessage.NoGfx || _npc.Cell == null)
            return;

        var message = new GfxTriggerMessage { Identity = _npc.Identity, GfxId = gfx };
        Vector3 position = _npc.Position;
        switch ((GfxAnchor)op.B)
        {
            case GfxAnchor.AtPosition:
                if (VectorValue(op.C) is not Vector3 at)
                    return;
                message.Type = GfxTriggerMessage.TypeAtPosition;
                message.Position = ToMsg(at);
                break;
            case GfxAnchor.AtOffset:
                if (VectorValue(op.C) is not Vector3 offset)
                    return;
                message.Type = GfxTriggerMessage.TypeAtPosition;
                message.Position = new MsgVector3((float)(position.x + offset.x), (float)(position.y + offset.y), (float)(position.z + offset.z));
                break;
            case GfxAnchor.Between:
                if (VectorValue(op.C) is not Vector3 from || VectorValue(op.D) is not Vector3 to)
                    return;
                message.Type = GfxTriggerMessage.TypeBetweenPositions;
                message.Position = ToMsg(from);
                message.Position2 = ToMsg(to);
                break;
            case GfxAnchor.OnSelfAtPosition:
                if (VectorValue(op.C) is not Vector3 bound)
                    return;
                message.Type = GfxTriggerMessage.TypeOnCharacterAtPosition;
                message.Target = _npc.Identity;
                message.Position = ToMsg(bound);
                break;
            default:
                message.Type = GfxTriggerMessage.TypeOnCharacter;
                message.Target = _npc.Identity;
                message.Extra = 0;
                break;
        }

        _npc.Cell.Announce(message);
    }

    static MsgVector3 ToMsg(Vector3 v) => new((float)v.x, (float)v.y, (float)v.z);

    // ----------------------------------------------------------------------------------------------------------------
    // SpawnNpc
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Spawns the op's NPCs around the centre (the NPC's position, an offset in its frame, or a world position): one,
    /// or Count of them evenly on a circle of Radius. Each is owned by this runner: capped at
    /// <see cref="MaxOwnedNpcs"/> live, given the spec's lifetime, and despawned after the owner's death, reset or
    /// despawn unless the spec leaves it independent. With JoinFight the add starts on the owner's current target.
    /// From a Death handler the owner is already dead: an independent spawn is unaffected, a linked one starts its
    /// owner-despawn delay at once (0 = gone next tick), and none reports AddDied to the dead owner.
    /// </summary>
    static int s_nextScriptId = 3000;

    /// <summary><see cref="ScriptOpCode.SendScript"/>.</summary>
    void DoSendScript(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        string? template = op.A >= 0 && op.A < _program.Strings.Length ? _program.Strings[op.A] : null;
        if (playfield == null || string.IsNullOrEmpty(template))
            return;

        Vector3 at = _npc.Position;
        if (op.D != ScriptOp.None && VectorValue(op.D) is Vector3 offset)
        {
            var turned = (Vector3)_npc.Rotation.RotateVector3(offset);
            at = new Vector3(at.x + turned.x, at.y + turned.y, at.z + turned.z);
        }

        string text = template
            .Replace("{X}", at.xf.ToString("F6", System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{Y}", at.yf.ToString("F6", System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{Z}", at.zf.ToString("F6", System.Globalization.CultureInfo.InvariantCulture));
        string district = op.C >= 0 && op.C < _program.Strings.Length ? _program.Strings[op.C] : string.Empty;
        int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var message = new LostEden.Protocol.Messages.N3Messages.ScriptMessage
        {
            Identity = new LostEden.Protocol.GameData.Identity
            {
                Type = LostEden.Protocol.GameData.IdentityType.Playfield2, Instance = playfield.PlaceId
            },
            Id = System.Threading.Interlocked.Increment(ref s_nextScriptId),
            Kind = op.B & 7,
            Script = text,
            Start = now,
            Duration = op.B >> 3,
            SentAt = now,
            DistrictName = district,
            X = (int)at.xf,
            Z = (int)at.zf,
        };
        var players = new List<Player>();
        playfield.GetRequiredService<DynelRegistry>().CopyPlayers(players);
        foreach (Player player in players)
            player.Session?.Send(message);
    }

    int _waveAfterClearMs;

    /// <summary><see cref="ScriptOpCode.WaitWave"/>'s poll: true when the wait is over.</summary>
    bool PollWave(long now)
    {
        if (now >= _waveDeadlineMs)
            return true;
        if (!_waveCleared)
        {
            bool alive = false;
            if (_tagged != null)
            {
                for (int i = _tagged.Count - 1; i >= 0; i--)
                {
                    (NpcCharacter add, int tag) = _tagged[i];
                    if (add.IsDead || add.Playfield == null)
                    {
                        _tagged.RemoveAt(i);
                        continue;
                    }
                    if (tag == _waveTag)
                        alive = true;
                }
            }

            if (alive)
            {
                _wakeAtMs = now + ArrivePollMs;
                return false;
            }

            _waveCleared = true;
            _waveDeadlineMs = Math.Min(_waveDeadlineMs, now + _waveAfterClearMs);
            if (now >= _waveDeadlineMs)
                return true;
        }

        _wakeAtMs = _waveDeadlineMs;
        return false;
    }

    /// <summary>The raid group this NPC's raid counts; nobody when it runs no raid.</summary>
    Cities.RaidGroupLevels RaidGroup(float range, List<(int Id, int Level)>? levels = null)
    {
        levels?.Clear();
        return _npc.Playfield?.GetService<Cities.CityService>()?.RaidGroup(_npc, range, levels) ?? default;
    }

    /// <summary>Members' levels for LevelFromGroup Member, reused across spawns.</summary>
    List<(int Id, int Level)>? _memberLevels;

    /// <summary>Spawns one SpawnNpc op makes: <see cref="SpawnNpcSpec.Count"/> plus one per <see cref="SpawnNpcSpec.PerMember"/> members.</summary>
    internal static int SpawnCount(in SpawnNpcSpec spec, int members)
        => spec.Count + (spec.PerMember > 0 ? members / spec.PerMember : 0);

    /// <summary>
    /// The hash and level of spawn <paramref name="index"/> of one SpawnNpc op. <paramref name="hashPick"/> picks among
    /// <see cref="SpawnNpcSpec.Hashes"/> (taken modulo their count); <paramref name="spreadRoll"/> (0..1) places a
    /// SpreadPercent level within its range. A LevelFromGroup Member spawn takes member <paramref name="index"/>'s level,
    /// wrapping over <paramref name="members"/>, so an op of one spawn per member gives every member one. Level null: the
    /// op names none (the template's own, or the runner's Level / LevelPercent).
    /// </summary>
    internal static (string Hash, int? Level) PlanSpawn(in SpawnNpcSpec spec, string hash, int index, Cities.RaidGroupLevels group,
        IReadOnlyList<(int Id, int Level)>? members, int hashPick, double spreadRoll)
    {
        if (spec.Hashes is { Length: > 0 } hashes)
            hash = hashes[(int)((uint)hashPick % (uint)hashes.Length)];
        if (!spec.LevelFromGroup)
            return (hash, null);

        int? memberLevel = spec.LevelPerMember && members is { Count: > 0 }
            ? members[(int)((uint)index % (uint)members.Count)].Level
            : null;
        return (hash, GroupSpawnLevel(spec, group, memberLevel, spreadRoll));
    }

    /// <summary>
    /// A LevelFromGroup spawn's level. The base is the group's highest, <paramref name="memberLevel"/> (Use Member) or the
    /// average (Use Average); AddTitleLevels adds every member's title level; OffsetPercent then Offset adjust it;
    /// SpreadPercent rolls it evenly within that percent either way (<paramref name="spreadRoll"/>, 0..1, picks the whole
    /// level); FloorPercentOfHighest keeps it at least that percent of the highest; Min..Max clamps it, and is Min with
    /// nobody in the group. Every step before the spread is unrounded; each rounding takes halves up.
    /// </summary>
    internal static int GroupSpawnLevel(in SpawnNpcSpec spec, Cities.RaidGroupLevels group, int? memberLevel, double spreadRoll)
    {
        if (group.Members <= 0)
            return spec.LevelMin;

        double level = spec.LevelPerMember ? memberLevel ?? group.Highest
            : spec.LevelAverage ? (double)group.LevelSum / group.Members
            : group.Highest;
        if (spec.LevelAddTitleLevels)
            level += group.TitleLevelSum;
        level = level * (1 + (spec.LevelOffsetPercent / 100.0)) + spec.LevelOffset;

        int result;
        if (spec.LevelSpreadPercent > 0)
        {
            int low = RoundLevel(level * (1 - (spec.LevelSpreadPercent / 100.0)));
            int high = RoundLevel(level * (1 + (spec.LevelSpreadPercent / 100.0)));
            int pick = (int)(Math.Clamp(spreadRoll, 0, 1) * (high - low + 1));
            result = Math.Min(high, low + pick);
        }
        else
        {
            result = RoundLevel(level);
        }

        if (spec.LevelFloorPercentOfHighest > 0)
            result = Math.Max(result, RoundLevel(group.Highest * (spec.LevelFloorPercentOfHighest / 100.0)));
        return Math.Clamp(result, spec.LevelMin, spec.LevelMax);
    }

    static int RoundLevel(double level)
        => (int)Math.Clamp(Math.Round(level, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);

    /// <summary><see cref="ScriptOpCode.SummonPet"/>.</summary>
    void DoSummonPet(ScriptOp op)
    {
        string? hash = op.A >= 0 && op.A < _program.Strings.Length ? _program.Strings[op.A] : null;
        if (string.IsNullOrEmpty(hash) || _npc.IsDead || _npc.Playfield?.GetService<Pets.PetService>() is not { } pets)
            return;
        int level = op.D == 1 ? _npc.Stats.GetOrOne(CharacterStat.Level) + IntValue(op.B) : IntValue(op.B);
        if (level <= 0)
            level = 1;
        for (int i = 0; i < op.C; i++)
            pets.Summon(_npc, hash, level, 0, replaceSameSlot: false);
    }

    void DoSpawnNpc(ScriptOp op, long now)
    {
        Playfield? playfield = _npc.Playfield;
        bool ownerDead = _npc.IsDead;
        if (playfield == null || (ownerDead && !InDeathHandler))
            return;

        // A room-frame item ladder's NPC is as many generations deep as its ladder is long; its own adds count from it.
        if (_npc.ScriptSpawnDepth >= MaxSpawnDepth && _npc.RoomItemSpawns == null)
        {
            WarnSpawnOnce("is " + MaxSpawnDepth + " SpawnNpc generations deep; its SpawnNpc is ignored");
            return;
        }

        string? hash = StringValue(op.A);
        if (string.IsNullOrEmpty(hash) || op.C < 0 || op.C >= _program.Spawns.Length)
            return;

        SpawnNpcSpec spec = _program.Spawns[op.C];
        PruneOwned();
        List<(int Id, int Level)>? memberLevels = spec.LevelPerMember ? _memberLevels ??= new List<(int Id, int Level)>() : null;
        Cities.RaidGroupLevels group = spec.PerMember > 0 || spec.LevelFromGroup ? RaidGroup(spec.GroupRange, memberLevels) : default;
        int count = SpawnCount(spec, group.Members);
        if (count <= 0)
            return; // One per member, and nobody counts.
        int wanted = Math.Min(count, _program.MaxOwned - (_owned?.Count ?? 0));
        if (wanted <= 0)
        {
            WarnSpawnOnce("owns " + _program.MaxOwned + " live NPCs; its SpawnNpc is ignored until some die");
            return;
        }

        SpawnService? spawns = playfield.GetService<SpawnService>();
        int? fixedLevel = spec.Level > 0 ? spec.Level : null;
        if (spec.LevelPercent > 0)
            fixedLevel = Math.Max(1, (int)Math.Round(_npc.Stats.GetOrOne(CharacterStat.Level) * spec.LevelPercent / 100.0, MidpointRounding.AwayFromZero));
        IGameData gameData = playfield.GetRequiredService<IGameData>();
        if (spawns == null)
            return;

        // Each spawn's hash and level (a raid wave: one add per member at their level, of a random type); the template
        // is resolved again only when they change from the previous spawn's.
        string? resolvedHash = null;
        int? resolvedLevel = null;
        MobTemplate template = default!;

        Vector3 centre = _npc.Position;
        if (VectorValue(op.B) is Vector3 vector)
        {
            if (spec.Absolute)
            {
                centre = vector;
            }
            else
            {
                var turned = (Vector3)_npc.Rotation.RotateVector3(vector);
                centre = new Vector3(centre.x + turned.x, centre.y + turned.y, centre.z + turned.z);
            }
        }

        // A point derived from the owner (an Offset, a Radius ring) must be one the owner could walk to, or the add
        // stands in a pillar or a wall (team request #145). An authored At is placed as written. Nothing without a
        // navmesh, or when the owner itself stands off the mesh (a boss behind a desk): then the point is kept as before.
        AORebirth.World.Pathfinding.NavMeshPathfinder? finder = null;
        if (!spec.Absolute && (VectorValue(op.B) is not null || count > 1) && playfield.Pathfinder is { } mesh
            && mesh.TrySnap(new System.Numerics.Vector3(_npc.Position.xf, _npc.Position.yf, _npc.Position.zf), out _))
            finder = mesh;

        Character? enemy = spec.JoinFight ? _npc.Brain?.ResolveCurrentTarget() : null;
        // A random start angle, so two circles from the same op do not stack their adds on the same spots.
        double phase = NextInt(0, 359) * Math.PI / 180.0;
        for (int i = 0; i < wanted; i++)
        {
            Vector3 at = centre;
            if (count > 1)
            {
                double angle = phase + (Math.PI * 2.0 * i / count);
                at = new Vector3(centre.x + (spec.Radius * Math.Cos(angle)), centre.y, centre.z + (spec.Radius * Math.Sin(angle)));
            }

            if (finder != null)
                at = ReachableFromOwner(finder, _npc.Position, at);

            int hashPick = spec.Hashes is { Length: > 1 } choices ? NextInt(0, choices.Length - 1) : 0;
            double spreadRoll = spec.LevelSpreadPercent > 0 ? NextInt(0, 999_999) / 1_000_000.0 : 0;
            (string spawnHash, int? planned) = PlanSpawn(spec, hash, i, group, memberLevels, hashPick, spreadRoll);
            int? level = planned ?? fixedLevel;
            if (resolvedHash == null || !string.Equals(resolvedHash, spawnHash, StringComparison.Ordinal) || resolvedLevel != level)
            {
                if (!gameData.TryResolveMobTemplate(spawnHash, level, out template) || !NpcTemplateValidation.CanSpawn(template))
                    return;
                resolvedHash = spawnHash;
                resolvedLevel = level;
            }

            NpcCharacter add;
            try
            {
                bool serverOnly = spec.ServerOnly;
                int aggressiveness = spec.Aggressiveness;
                RoomItemSpawns? room = spec.RoomItemSpawns
                    ? new RoomItemSpawns(2.0 * Math.Atan2(_npc.Rotation.yf, _npc.Rotation.wf), Math.Max(0, aggressiveness),
                        new HashSet<int>(spec.SkipItems ?? []))
                    : null;
                Vector3 origin = at;
                add = spawns.SpawnMob(template, at, _npc.Rotation, level, SpawnSource.Script, spawnHash: spawnHash,
                    configure: serverOnly || aggressiveness >= 0 || room != null
                        ? npc =>
                        {
                            if (serverOnly)
                                npc.ServerOnly = true;
                            if (aggressiveness >= 0)
                                npc.Stats.Set(CharacterStat.BreedHostility, aggressiveness);
                            if (room != null)
                            {
                                npc.RoomItemSpawns = room;
                                npc.ItemSpawnOrigin = origin;
                            }
                        }
                        : null);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                WarnSpawnOnce("cannot spawn '" + spawnHash + "': " + exception.Message);
                return;
            }

            add.ScriptOwner = _npc;
            add.ScriptSpawnDepth = _npc.ScriptSpawnDepth + 1;
            add.DeathSpawnDepth = _npc.DeathSpawnDepth;
            if (_npc.IsDead)
                add.StandsInFor(_npc);
            if (spec.Tag >= 0)
                (_tagged ??= new List<(NpcCharacter, int)>()).Add((add, spec.Tag));
            if (spec.LifetimeSeconds > 0)
                add.DespawnAtMs = now + (spec.LifetimeSeconds * 1000L);
            if (spec.OwnerDespawnDelaySeconds >= 0)
            {
                add.OwnerDespawnDelayMs = spec.OwnerDespawnDelaySeconds * 1000;
                (_owned ??= new List<NpcCharacter>()).Add(add);

                // The owner's death already released its adds; this one's delay runs from now.
                if (ownerDead)
                {
                    long releaseAt = now + add.OwnerDespawnDelayMs;
                    if (add.DespawnAtMs == 0 || releaseAt < add.DespawnAtMs)
                        add.DespawnAtMs = releaseAt;
                }
            }

            if (!ownerDead && _program.Subscribes(NpcScriptTrigger.AddDied))
                add.ScriptLink = new NpcScriptAddLink(this, spec.Tag, _ownerEpoch);

            if (spec.AttackOwner)
                GoFor(add, _npc);
            else if (enemy != null)
                add.Brain?.AddThreat(enemy.Identity, NpcAiRules.ProximityHate);
        }
    }

    /// <summary>
    /// Where a SpawnNpc add derived from its owner's position lands: <paramref name="wanted"/> when the owner could walk
    /// there (one reachability query, the usual case). Otherwise the point is inside a pillar or a wall, past a ledge or
    /// on an island, and the add goes to the nearest mesh point to it that the owner reaches, else to the mesh point
    /// halfway back to the owner, else to the owner's own feet. <see cref="Playfield.SnapNpcSpawn"/> still puts its feet
    /// on the floor.
    /// </summary>
    internal static Vector3 ReachableFromOwner(AORebirth.World.Pathfinding.NavMeshPathfinder finder, Vector3 owner, Vector3 wanted)
    {
        var start = new System.Numerics.Vector3(owner.xf, owner.yf, owner.zf);
        var end = new System.Numerics.Vector3(wanted.xf, wanted.yf, wanted.zf);
        if (finder.TryCanReach(start, end))
            return wanted;

        if (finder.TrySnap(end, out System.Numerics.Vector3 snapped) && finder.TryCanReach(start, snapped))
            return new Vector3(snapped.X, snapped.Y, snapped.Z);

        System.Numerics.Vector3 halfway = (start + end) * 0.5f;
        if (finder.TrySnap(halfway, out snapped) && finder.TryCanReach(start, snapped))
            return new Vector3(snapped.X, snapped.Y, snapped.Z);

        return new Vector3(owner.x, owner.y, owner.z);
    }

    /// <summary>
    /// SpawnNpc AttackOwner: the add takes <paramref name="owner"/> as its first hate and target, as an NPC told to fight
    /// one (NpcFightSelected) does. The owner fights back as against any attacker (NpcCharacter.OnDamaged). Nothing when
    /// the owner is dead or the add may not attack it (an unattackable owner, a pet).
    /// </summary>
    static void GoFor(NpcCharacter add, NpcCharacter owner)
        => GoFor(add, owner, NpcAiRules.ProximityHate);

    /// <summary>
    /// <paramref name="npc"/> takes <paramref name="threat"/> from <paramref name="target"/> and attacks it. One already
    /// in a fight is not torn off its target here: its brain turns at its next aggro decision, by threat.
    /// </summary>
    static void GoFor(NpcCharacter npc, NpcCharacter target, float threat)
    {
        if (target.IsDead || npc.Brain is not { } brain || !ReferenceEquals(npc.Playfield, target.Playfield)
            || !ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(npc, target))
            return;

        // A leashing or pacified NPC takes no threat, and so starts no fight.
        brain.AddThreatFrom(target, threat);
        if (brain.Hate.Contains(target.Identity) && npc.FightingTarget.Instance == 0)
            npc.StartFighting(target.Identity, 0);
    }

    /// <summary>Drops owned NPCs that have died or left the world.</summary>
    void PruneOwned()
    {
        if (_owned == null)
            return;
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            NpcCharacter owned = _owned[i];
            if (owned.IsDead || owned.Playfield == null)
                _owned.RemoveAt(i);
        }
    }

    /// <summary>
    /// A GM ends what this NPC runs (<c>.city raid stop</c>): every live add it owns, along the chain, leaves on its next
    /// tick whatever its DespawnWithOwner delay, as a GM despawn (no corpse, loot or XP). The number of adds let go.
    /// </summary>
    public int ReleaseOwnedNow()
    {
        int released = 0;
        long now = Now();
        for (NpcScriptRunner? runner = this; runner != null; runner = runner.Next)
            released += runner.ReleaseOwned(now, immediate: true);
        return released;
    }

    /// <summary>The owner died, reset or despawned: each live add despawns after its own delay (0 = next tick), or at
    /// once when <paramref name="immediate"/>. The number of live adds let go.</summary>
    int ReleaseOwned(long now, bool immediate = false)
    {
        if (_owned == null || _owned.Count == 0)
            return 0;
        int released = 0;
        for (int i = 0; i < _owned.Count; i++)
        {
            NpcCharacter owned = _owned[i];
            if (owned.IsDead || owned.Playfield == null || owned.OwnerDespawnDelayMs < 0)
                continue;
            released++;
            long at = now + (immediate ? 0 : owned.OwnerDespawnDelayMs);
            if (owned.DespawnAtMs == 0 || at < owned.DespawnAtMs)
                owned.DespawnAtMs = at;
        }

        _owned.Clear();
        return released;
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Pending starts (AddDied events, deferred HealthBelow thresholds, Timer beats and interrupts)
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// One of this runner's adds was killed (<see cref="NpcCharacter.OnDeath"/>; a despawn never comes here). While
    /// the owner lives and the add is from its current life, the first matching AddDied handler (by priority, passing
    /// Once, CooldownMs and ChancePercent) is queued to start after its DelayMs. Raised on this runner only: tags are
    /// program-local.
    /// </summary>
    public void OnAddKilled(NpcScriptAddLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (_detached || _npc.IsDead || _npc.Playfield == null || link.Epoch != _ownerEpoch
            || !_program.Subscribes(NpcScriptTrigger.AddDied))
            return;

        long now = Now();
        ScriptHandler[] handlers = _program.Handlers;
        for (int i = 0; i < handlers.Length; i++)
        {
            ScriptHandler handler = handlers[i];
            if (handler.Trigger != NpcScriptTrigger.AddDied || (handler.Filter >= 0 && handler.Filter != link.Tag))
                continue;
            if (handler.Once && (_onceFired & (1UL << (i & 63))) != 0)
                continue;
            if (_cooldownUntilMs != null && _cooldownUntilMs[i] > now)
                continue;
            if (handler.ChancePercent < 100 && NextInt(0, 99) >= handler.ChancePercent)
                continue;

            // Each add's death is its own event, so AddDied entries never fold; Once and the cooldown latch now.
            if (!Enqueue(new PendingStart(now + Scaled(handler.Filter2), i, Marked: true)))
                return;
            MarkFired(i, now);
            return;
        }
    }

    /// <summary>
    /// A handler that is due now but finds the runner busy waits for it: one entry per handler (a second beat or
    /// crossing of the same handler folds into the one pending). Once, the cooldown and ChancePercent are judged when
    /// it starts, so a chance is rolled only for a start that can happen.
    /// </summary>
    void Defer(int handlerIndex, long now)
    {
        if (_pending != null)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Handler == handlerIndex && !_pending[i].Marked)
                    return;
            }
        }

        Enqueue(new PendingStart(now, handlerIndex, Marked: false));
    }

    /// <summary>A handler starts now: an entry of its own waiting for the runner would run it again, so it goes.</summary>
    void DropPending(int handlerIndex)
    {
        if (_pending == null)
            return;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            if (_pending[i].Handler == handlerIndex && !_pending[i].Marked)
                _pending.RemoveAt(i);
        }
    }

    bool Enqueue(PendingStart entry)
    {
        _pending ??= new List<PendingStart>();
        if (_pending.Count >= MaxPendingStarts)
        {
            if (!_pendingWarned)
            {
                _pendingWarned = true;
                _npc.Playfield?.GetService<Logging.IZoneLogger>()?.Warn(
                    "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " has " + MaxPendingStarts
                    + " handler starts waiting; further ones are dropped");
            }

            return false;
        }

        _pending.Add(entry);
        if (entry.DueMs < _pendingWakeMs)
            _pendingWakeMs = entry.DueMs;
        return true;
    }

    /// <summary>
    /// Starts the oldest due entry that can start: any when no handler runs; one whose handler Interrupts by
    /// suspending the running one (one level, never over another AddDied for an AddDied). The rest wait for the
    /// running handler to end, which re-arms the queue. An entry whose Once, cooldown or chance refuses it at start is
    /// dropped and the next is tried.
    /// </summary>
    void TryStartDuePending(long now)
    {
        _pendingWakeMs = long.MaxValue;
        List<PendingStart>? queue = _pending;
        if (queue == null || queue.Count == 0)
            return;

        ScriptHandler[] handlers = _program.Handlers;
        while (true)
        {
            int pick = -1;
            long next = long.MaxValue;
            for (int i = 0; i < queue.Count; i++)
            {
                long due = queue[i].DueMs;
                if (due <= now)
                {
                    if (pick < 0 && CanStartNow(queue[i].Handler))
                        pick = i;
                }
                else if (due < next)
                {
                    next = due;
                }
            }

            if (pick < 0)
            {
                _pendingWakeMs = next;
                return;
            }

            PendingStart entry = queue[pick];
            queue.RemoveAt(pick);
            int handlerIndex = entry.Handler;
            if (!entry.Marked)
            {
                ScriptHandler handler = handlers[handlerIndex];
                if (handler.Once && (_onceFired & (1UL << (handlerIndex & 63))) != 0)
                    continue;
                if (_cooldownUntilMs != null && _cooldownUntilMs[handlerIndex] > now)
                    continue;
                MarkHealthFired(handler.Trigger, handlerIndex);
                if (handler.ChancePercent < 100 && NextInt(0, 99) >= handler.ChancePercent)
                    continue;
            }

            if (_handler >= 0)
                Suspend();
            Start(handlerIndex, now, mark: !entry.Marked);
            return;
        }
    }

    bool CanStartNow(int handlerIndex)
    {
        if (_handler < 0)
            return true;
        ScriptHandler[] handlers = _program.Handlers;
        if (!handlers[handlerIndex].Interrupts || _suspendedHandler >= 0)
            return false;
        return handlers[handlerIndex].Trigger != NpcScriptTrigger.AddDied || handlers[_handler].Trigger != NpcScriptTrigger.AddDied;
    }

    /// <summary>The queue's next wake: its earliest entry, no earlier than now; never when it is empty.</summary>
    void ArmPendingWake(long now)
    {
        _pendingWakeMs = long.MaxValue;
        List<PendingStart>? queue = _pending;
        if (queue == null)
            return;
        for (int i = 0; i < queue.Count; i++)
        {
            if (queue[i].DueMs < _pendingWakeMs)
                _pendingWakeMs = queue[i].DueMs;
        }

        if (_pendingWakeMs < now)
            _pendingWakeMs = now;
    }

    /// <summary>
    /// The owner died or reset: earlier adds no longer report, every pending start (AddDied events, deferred phases
    /// and beats) is dropped and a running (or suspended) AddDied handler ends where it is.
    /// </summary>
    void CancelPending(long now)
    {
        _ownerEpoch++;
        _pending?.Clear();
        _pendingWakeMs = long.MaxValue;
        if (!_program.Subscribes(NpcScriptTrigger.AddDied))
            return;

        ScriptHandler[] handlers = _program.Handlers;
        if (_suspendedHandler >= 0 && handlers[_suspendedHandler].Trigger == NpcScriptTrigger.AddDied)
            _suspendedHandler = -1;
        if (_handler < 0 || handlers[_handler].Trigger != NpcScriptTrigger.AddDied)
            return;

        if (_waiting == WaitKind.Arrive)
        {
            _moveDestination = null;
            _npc.Brain?.ScriptReleaseMovement();
        }
        else if (_waiting == WaitKind.Cast)
        {
            ClearPendingWarp();
        }

        EndHandler(now);
    }

    void WarnSpawnOnce(string what)
    {
        if (_spawnWarned)
            return;
        _spawnWarned = true;
        _npc.Playfield?.GetService<Logging.IZoneLogger>()?.Warn(
            "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " " + what);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // CastNano
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the op's cast through <see cref="NanoRuntime.TryStartCast"/> (requirements, cost, recharge and target
    /// legality as for any caster). True when the op blocks for the cast bar; false when nothing was started, or the
    /// nano was instant and has already resolved, so ops go on.
    /// </summary>
    bool BeginCast(ScriptOp op, long now)
    {
        if (_npc.IsDead || _npc.Playfield == null)
            return false;

        int[]? list = (op.D & NpcScriptCompiler.CastNanoList) != 0 ? _program.NanoLists[op.A] : null;
        bool noNanoCost = (op.D & NpcScriptCompiler.CastNoNanoCost) != 0;
        if ((NpcScriptTarget)op.B == NpcScriptTarget.Playfield)
            return BeginPlayfieldCast(list, op.A, noNanoCost, now);

        int nanoId = IntValue(list == null ? op.A : list[NextInt(0, list.Length - 1)]);
        Character? recipient = (NpcScriptTarget)op.B == NpcScriptTarget.RandomNearby
            ? PickRandomNearby(op.C, op.D >> NpcScriptCompiler.CastHashListShift)
            : PickTarget((NpcScriptTarget)op.B, op.C, toBePulled: (op.D & NpcScriptCompiler.CastWarpToSelf) != 0);
        if (nanoId <= 0 || recipient == null)
            return false;

        // Armed before the cast: an instant nano lands inside TryStartCast and warps from there.
        if ((op.D & NpcScriptCompiler.CastWarpToSelf) != 0)
        {
            _pendingWarpNano = nanoId;
            _pendingWarpTarget = recipient.Identity;
        }

        NanoCastRefusal refusal = NanoRuntime.TryStartCast(_npc, nanoId, recipient.Identity, DateTime.UtcNow, noNanoCost);
        if (refusal != NanoCastRefusal.None)
        {
            ClearPendingWarp();
            Utility.LogUtil.Debug(
                Utility.DebugInfoDetail.Engine,
                "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " could not cast " + nanoId + ": " + refusal);
            return false;
        }

        if (!_npc.IsCastingNano)
        {
            ClearPendingWarp();
            return false;
        }

        _waiting = WaitKind.Cast;
        _wakeAtMs = now + CastPollMs;
        return true;
    }

    /// <summary>
    /// Target Playfield: one cast bar on the NPC (<see cref="NanoRuntime.TryStartPlayfieldCast"/>) that lands on every
    /// living player on its playfield, each picking from <paramref name="list"/> on its own. Blocks as a cast does.
    /// </summary>
    bool BeginPlayfieldCast(int[]? list, int nanoRef, bool noNanoCost, long now)
    {
        List<int> nanos = _castNanos ??= new List<int>(4);
        nanos.Clear();
        if (list == null)
        {
            nanos.Add(IntValue(nanoRef));
        }
        else
        {
            for (int i = 0; i < list.Length; i++)
                nanos.Add(IntValue(list[i]));
        }

        NanoCastRefusal refusal = NanoRuntime.TryStartPlayfieldCast(_npc, nanos, DateTime.UtcNow, noNanoCost);
        if (refusal != NanoCastRefusal.None)
        {
            Utility.LogUtil.Debug(
                Utility.DebugInfoDetail.Engine,
                "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " could not cast on the playfield: " + refusal);
            return false;
        }

        if (!_npc.IsCastingNano)
            return false;

        _waiting = WaitKind.Cast;
        _wakeAtMs = now + CastPollMs;
        return true;
    }

    /// <param name="toBePulled">The pick is moved to this NPC: a random hostile is one on its own floor.</param>
    Character? PickTarget(NpcScriptTarget picker, int minDistance, bool toBePulled = false)
    {
        switch (picker)
        {
            case NpcScriptTarget.Self:
                return _npc;
            case NpcScriptTarget.Target:
                return _npc.Brain?.ResolveCurrentTarget();
            default:
                return PickRandomHostile(minDistance, toBePulled);
        }
    }

    /// <summary>
    /// A random player on the hate list that the NPC may attack, at least <paramref name="minDistance"/> metres
    /// away (edge to edge). Reservoir pick over the list, no allocation. Pets and other NPCs are never picked.
    /// </summary>
    Character? PickRandomHostile(int minDistance, bool sameFloor)
    {
        NpcBrain? brain = _npc.Brain;
        Playfield? playfield = _npc.Playfield;
        if (brain == null || playfield == null || brain.Hate.IsEmpty)
            return null;

        DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
        Character? chosen = null;
        int eligible = 0;
        foreach (HateEntry entry in brain.Hate.Entries)
        {
            if (!registry.TryGet(entry.Identity, out Dynel? dynel) || dynel is not Player player || player.IsDead)
                continue;
            if (!ReferenceEquals(player.Playfield, playfield) || !CombatRules.CanAttack(_npc, player))
                continue;
            if (minDistance > 0 && _npc.GetEdgeDistanceTo(player) < minDistance)
                continue;
            if (sameFloor && !IsOnMyFloor(player))
                continue;

            eligible++;
            if (NextInt(0, eligible - 1) == 0)
                chosen = player;
        }

        return chosen;
    }

    /// <summary>
    /// A random living NPC near this one (the locality cell and its neighbours, <see cref="PlayfieldLocality"/>),
    /// other than this NPC and never a player's pet, within <paramref name="maxDistance"/> metres (edge to edge) and
    /// spawned with one of the hashes in <see cref="NpcScriptProgram.HashLists"/>[hashList - 1]. Reservoir pick over a
    /// reused buffer.
    /// </summary>
    NpcCharacter? PickRandomNearby(int maxDistance, int hashList)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || hashList <= 0 || hashList > _program.HashLists.Length)
            return null;

        string[] hashes = _program.HashLists[hashList - 1];
        List<NpcCharacter> nearby = _nearby ??= new List<NpcCharacter>();
        playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_npc, maxDistance, nearby);
        NpcCharacter? chosen = null;
        int eligible = 0;
        for (int i = 0; i < nearby.Count; i++)
        {
            NpcCharacter other = nearby[i];
            if (ReferenceEquals(other, _npc) || other.IsDead || other.Pet != null || Array.IndexOf(hashes, other.SpawnHash) < 0)
                continue;
            if (_npc.GetEdgeDistanceTo(other) > maxDistance)
                continue;

            eligible++;
            if (NextInt(0, eligible - 1) == 0)
                chosen = other;
        }

        nearby.Clear();
        return chosen;
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Signal
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Raises Signal event C on the op's receivers: living NPCs from the locality query (the cell ring grows with the
    /// radius, <see cref="PlayfieldLocality"/>) other than this one and never a player's pet, within B metres edge to
    /// edge, whose spawn hash or template hash is in the op's hash list. Each receiver's chain picks its handler as for
    /// any trigger and starts it on its own next tick, so nothing runs inside this op and two NPCs signalling each
    /// other cannot recurse. A Death handler may signal; any other handler stops once the NPC is dead.
    /// </summary>
    void DoSignal(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || (_npc.IsDead && !InDeathHandler) || op.A < 0 || op.A >= _program.HashLists.Length)
            return;

        string[] hashes = _program.HashLists[op.A];
        List<NpcCharacter> nearby = _nearby ??= new List<NpcCharacter>();
        playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_npc, op.B, nearby);
        for (int i = 0; i < nearby.Count; i++)
        {
            NpcCharacter other = nearby[i];
            if (ReferenceEquals(other, _npc) || other.IsDead || other.Pet != null || other.Scripts == null)
                continue;
            if (Array.IndexOf(hashes, other.SpawnHash) < 0 && Array.IndexOf(hashes, other.MobTemplate?.Hash) < 0)
                continue;
            if (_npc.GetEdgeDistanceTo(other) > op.B)
                continue;

            other.SignalSender = _npc;
            other.Scripts.Raise(NpcScriptTrigger.Signal, op.C);
        }

        nearby.Clear();
    }

    // ----------------------------------------------------------------------------------------------------------------
    // AttackNpc
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// How far an AttackNpc target's threat goes over everyone else's: more than one proximity aggro, so players the NPC
    /// notices in the same moment do not take it off the target just by standing nearer.
    /// </summary>
    const float AttackNpcThreatLead = 2f * NpcAiRules.ProximityHate;

    /// <summary>
    /// The NPC attacks the op's nearest target, picked as <see cref="DoSignal"/> picks its receivers (the target needs no
    /// script) among those it may attack. The target becomes its highest threat and the fight is an ordinary one from
    /// there: whoever then out-threatens the target takes the NPC over, and the target fights back when hit.
    /// </summary>
    void DoAttackNpc(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || _npc.IsDead || _npc.Brain is not { } brain || op.A < 0 || op.A >= _program.HashLists.Length)
            return;

        string[] hashes = _program.HashLists[op.A];
        List<NpcCharacter> nearby = _nearby ??= new List<NpcCharacter>();
        playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_npc, op.B, nearby);
        NpcCharacter? target = null;
        double nearest = op.B;
        for (int i = 0; i < nearby.Count; i++)
        {
            NpcCharacter other = nearby[i];
            if (ReferenceEquals(other, _npc) || other.IsDead || other.Pet != null)
                continue;
            if (Array.IndexOf(hashes, other.SpawnHash) < 0 && Array.IndexOf(hashes, other.MobTemplate?.Hash) < 0)
                continue;
            double distance = _npc.GetEdgeDistanceTo(other);
            if (distance > nearest || !ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(_npc, other))
                continue;

            target = other;
            nearest = distance;
        }

        nearby.Clear();
        if (target == null)
            return;

        float top = 0f;
        foreach (HateEntry entry in brain.Hate.Entries)
            top = Math.Max(top, entry.Threat);
        GoFor(_npc, target, top - brain.Hate.ThreatOf(target.Identity) + AttackNpcThreatLead);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Aggro
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <see cref="ScriptOpCode.Aggro"/>: every living player within B metres that the NPC may attack takes proximity
    /// hate, and the target A picks takes the lead over every threat already there and is attacked (as
    /// <see cref="DoAttackNpc"/> leads). The fight is an ordinary one from there. The players come from the locality
    /// query, so another playfield instance's players are never reached.
    /// </summary>
    void DoAggro(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || _npc.IsDead || _npc.Brain is not { } brain)
            return;

        var mode = (NpcScriptAggroTarget)op.A;
        int radius = op.B;
        Character? target = mode == NpcScriptAggroTarget.OwnerTarget ? OwnerFightingTarget(playfield, radius) : null;
        Player? picked = null;
        double nearest = double.MaxValue;
        int eligible = 0;

        List<Player> players = _nearbyPlayers ??= new List<Player>();
        playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_npc, radius, players);
        for (int i = 0; i < players.Count; i++)
        {
            Player player = players[i];
            if (player.IsDead || !ReferenceEquals(player.Playfield, playfield))
                continue;
            double distance = _npc.GetEdgeDistanceTo(player);
            if (distance > radius || !CombatRules.CanAttack(_npc, player))
                continue;

            brain.AddThreatFrom(player, NpcAiRules.ProximityHate);
            eligible++;
            if (mode == NpcScriptAggroTarget.RandomHostile)
            {
                if (NextInt(0, eligible - 1) == 0)
                    picked = player;
            }
            else if (distance < nearest)
            {
                picked = player;
                nearest = distance;
            }
        }

        players.Clear();
        target ??= picked;
        if (target == null)
            return;

        float top = 0f;
        foreach (HateEntry entry in brain.Hate.Entries)
            top = Math.Max(top, entry.Threat);
        brain.AddThreatFrom(target, top - brain.Hate.ThreatOf(target.Identity) + AttackNpcThreatLead);
        if (brain.Hate.Contains(target.Identity) && _npc.FightingTarget.Instance == 0)
            _npc.StartFighting(target.Identity, 0);
    }

    /// <summary>
    /// The living character the NPC's owner is fighting (<see cref="NpcCharacter.ScriptOwner"/>, else
    /// <see cref="NpcCharacter.ItemSpawner"/>, else <see cref="NpcCharacter.SignalSender"/>), when this NPC may attack it
    /// and it is within <paramref name="radius"/> metres; otherwise null.
    /// </summary>
    Character? OwnerFightingTarget(Playfield playfield, int radius)
    {
        NpcCharacter? owner = _npc.ScriptOwner ?? _npc.ItemSpawner ?? _npc.SignalSender;
        if (owner == null || owner.IsDead || !ReferenceEquals(owner.Playfield, playfield) || owner.FightingTarget.Instance == 0)
            return null;
        if (!playfield.GetRequiredService<DynelRegistry>().TryGet(owner.FightingTarget, out Dynel? dynel)
            || dynel is not Character target || target.IsDead || ReferenceEquals(target, _npc)
            || !ReferenceEquals(target.Playfield, playfield) || _npc.GetEdgeDistanceTo(target) > radius
            || !CombatRules.CanAttack(_npc, target))
            return null;
        return target;
    }

    /// <summary>
    /// Completes the op's Quests.json step, as an NPC turn-in does (<see cref="Quests.QuestService.TryComplete"/>:
    /// reward, mission bit, NextStep), for every living player from the locality query within B metres edge to edge
    /// who holds it active; anyone else is left alone. The locality query is this playfield instance's own, so another
    /// instance's players are never reached. A Death handler may complete; any other handler stops once the NPC is dead.
    /// </summary>
    /// <summary>
    /// <see cref="ScriptOpCode.RemoveNano"/>: strips nano A from the NPC, its fighting target or every player on its
    /// playfield instance, or the character it was spawned on. A recipient without the entry is left alone.
    /// </summary>
    void DoRemoveNano(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        int nanoId = IntValue(op.A);
        if (playfield == null || nanoId <= 0)
            return;

        switch ((NpcScriptTarget)op.B)
        {
            case NpcScriptTarget.Self:
                NanoRuntime.StripBuff(_npc, nanoId);
                return;

            case NpcScriptTarget.Target:
                if (_npc.Brain?.ResolveCurrentTarget() is Character target && ReferenceEquals(target.Playfield, playfield))
                    NanoRuntime.StripBuff(target, nanoId);
                return;

            case NpcScriptTarget.Playfield:
                foreach (Player player in playfield.GetRequiredService<DynelRegistry>().PlayerEntities())
                {
                    if (ReferenceEquals(player.Playfield, playfield))
                        NanoRuntime.StripBuff(player, nanoId);
                }

                return;

            case NpcScriptTarget.SpawnedOn:
                if (_npc.SpawnedOn != Identity.None
                    && playfield.GetRequiredService<DynelRegistry>().TryGet(_npc.SpawnedOn, out Dynel? inside)
                    && inside is Character held && ReferenceEquals(held.Playfield, playfield))
                    NanoRuntime.StripBuff(held, nanoId);
                return;
        }
    }

    /// <summary><see cref="ScriptOpCode.ApplyFlagNano"/>: a respawned NPC wears its nano for what is left of its flag.</summary>
    void DoApplyFlagNano(ScriptOp op)
    {
        if (_npc.Playfield is not Playfield playfield || _program.Strings[op.B] is not string name
            || playfield.GetService<NpcFlagService>()?.EndOf(_npc, name) is not DateTime end)
            return;

        NanoRuntime.TryApplyUntil(_npc, IntValue(op.A), end, playfield.GetRequiredService<IItemBuilder>(),
            playfield.GetRequiredService<Data.IInventoryRepository>(), DateTime.UtcNow);
    }

    /// <summary>
    /// <see cref="ScriptOpCode.UseItem"/>: queues item template A's OnUse functions to run from and on the NPC. TickCount
    /// 1 runs once, TickInterval centiseconds from now; a higher TickCount runs now and then every TickInterval (with no
    /// interval, once now). Nothing runs inside the op: the functions come due on the runner's own wake, so one that
    /// ends the NPC never does so in the middle of a handler.
    /// </summary>
    void DoUseItem(ScriptOp op, long now)
    {
        Playfield? playfield = _npc.Playfield;
        int itemId = IntValue(op.A);
        if (playfield == null || _npc.IsDead || itemId <= 0)
            return;

        ItemTemplate template = playfield.GetRequiredService<IItemBuilder>().CreateTemplate(itemId, itemId, quality: 1);
        if (template.Id != itemId
            || !template.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells) || spells.Count == 0)
        {
            Utility.LogUtil.Debug(
                Utility.DebugInfoDetail.Engine,
                "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " could not use item " + itemId
                    + ": no template or no OnUse functions");
            return;
        }

        List<PendingItemFunction> pending = _itemFunctions ??= new List<PendingItemFunction>(spells.Count);
        for (int i = 0; i < spells.Count; i++)
        {
            if (pending.Count >= MaxPendingItemFunctions)
            {
                if (!_itemFunctionsWarned)
                {
                    _itemFunctionsWarned = true;
                    playfield.GetService<Logging.IZoneLogger>()?.Warn(
                        "NpcScripts: program '" + _program.Id + "' on " + _npc.Name + " holds " + MaxPendingItemFunctions
                            + " item functions; item " + itemId + "'s others are dropped");
                }

                break;
            }

            ItemSpell spell = spells[i];
            long intervalMs = spell.TickInterval * 10L;
            bool repeats = spell.TickCount > 1 && intervalMs > 0;
            pending.Add(new PendingItemFunction(
                template,
                spell,
                repeats ? now : now + intervalMs,
                repeats ? spell.TickCount : 1,
                intervalMs));
        }

        ArmItemWake();
    }

    /// <summary>Runs the queued UseItem functions due by <paramref name="now"/>, in the order they were queued.</summary>
    void RunDueItemFunctions(long now)
    {
        List<PendingItemFunction>? pending = _itemFunctions;
        _itemWakeMs = long.MaxValue;
        if (pending == null)
            return;

        if (_npc.IsDead || _npc.Playfield is not { } playfield)
        {
            CancelItemFunctions();
            return;
        }

        IItemBuilder items = playfield.GetRequiredService<IItemBuilder>();
        IInventoryRepository inventory = playfield.GetRequiredService<IInventoryRepository>();
        // A function that kills or despawns the NPC cancels the queue (the field no longer holds this list); the walk stops.
        for (int i = 0; i < pending.Count && ReferenceEquals(_itemFunctions, pending); i++)
        {
            PendingItemFunction function = pending[i];
            while (function.Remaining > 0 && function.DueMs <= now && ReferenceEquals(_itemFunctions, pending))
            {
                function.Remaining--;
                function.DueMs += function.IntervalMs;
                RunItemFunction(function, items, inventory);
            }
        }

        if (!ReferenceEquals(_itemFunctions, pending))
            return;

        pending.RemoveAll(static function => function.Remaining <= 0);
        ArmItemWake();
    }

    /// <summary>
    /// One UseItem function from and on the NPC, as an item use runs it: a CastNano lands its nano as the item's
    /// (<see cref="NanoRuntime.TryApplyImmediate"/>, CastNanoSpell and FinishNanoCasting to the NPC's observers).
    /// </summary>
    void RunItemFunction(PendingItemFunction function, IItemBuilder items, IInventoryRepository inventory)
    {
        ItemSpell spell = function.Spell;
        if (!spell.MeetsRequirements(_npc.Stats))
            return;

        using (Metrics.TickStallWatch.Enter("script.useitem", function.Template.Id))
            ItemUseFunctions.TryExecute(function.Template.Id, _npc, _npc, spell, inventory, items, sourceTemplate: function.Template);
    }

    void ArmItemWake()
    {
        _itemWakeMs = long.MaxValue;
        List<PendingItemFunction>? pending = _itemFunctions;
        if (pending == null)
            return;

        for (int i = 0; i < pending.Count; i++)
        {
            if (pending[i].Remaining > 0 && pending[i].DueMs < _itemWakeMs)
                _itemWakeMs = pending[i].DueMs;
        }
    }

    /// <summary>Drops every UseItem function still due.</summary>
    void CancelItemFunctions()
    {
        _itemFunctions = null;
        _itemWakeMs = long.MaxValue;
    }

    void DoCompleteQuest(ScriptOp op)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || (_npc.IsDead && !InDeathHandler) || op.A < 0 || op.A >= _program.Strings.Length
            || playfield.GetService<Quests.QuestService>() is not Quests.QuestService quests)
            return;

        string hash = _program.Strings[op.A];
        List<Player> nearby = _nearbyPlayers ??= new List<Player>();
        playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_npc, op.B, nearby);
        for (int i = 0; i < nearby.Count; i++)
        {
            Player player = nearby[i];
            if (player.IsDead || !ReferenceEquals(player.Playfield, playfield) || _npc.GetEdgeDistanceTo(player) > op.B)
                continue;
            if (!quests.GetLog(player).TryFind(hash, out Quests.PlayerQuest? held) || !held.IsActive)
                continue;

            quests.TryComplete(player, hash, out _);
        }

        nearby.Clear();
    }

    void ClearPendingWarp()
    {
        _pendingWarpNano = 0;
        _pendingWarpTarget = Identity.None;
    }

    /// <summary>
    /// Moves <paramref name="recipient"/> to the NPC's feet: <see cref="FeetOffsetMeters"/> from its centre on the side
    /// the recipient came from (ahead of the NPC when they overlap). A player goes as a lift lands it
    /// (<see cref="Player.TeleportWithinPlayfield"/>) and its living pets are set down with it, as the Abmouth capture
    /// of 2026-07-20 shows (N3Teleport for the player, SetPos for both pets); an NPC recipient is warped on the floor.
    /// </summary>
    void WarpToFeet(Character recipient)
    {
        Playfield? playfield = _npc.Playfield;
        if (playfield == null || _npc.IsDead || recipient.IsDead || ReferenceEquals(recipient, _npc)
            || !ReferenceEquals(recipient.Playfield, playfield) || !IsOnMyFloor(recipient))
            return;

        Vector3 at = _npc.Position;
        Vector3 from = recipient.Position;
        double dx = from.x - at.x;
        double dz = from.z - at.z;
        double length = Math.Sqrt((dx * dx) + (dz * dz));
        Vector3 landing;
        if (length > 0.01)
        {
            landing = new Vector3(at.x + (dx / length * FeetOffsetMeters), at.y, at.z + (dz / length * FeetOffsetMeters));
        }
        else
        {
            var ahead = (Vector3)_npc.Rotation.RotateVector3(new Vector3(0, 0, FeetOffsetMeters));
            landing = new Vector3(at.x + ahead.x, at.y, at.z + ahead.z);
        }

        // The side the recipient came from can be the wall the NPC stands at: then right where the NPC stands.
        if (!IsOpenGround(recipient, landing))
            landing = new Vector3(at.x, at.y, at.z);

        switch (recipient)
        {
            case Player player:
                player.TeleportWithinPlayfield(landing);
                foreach (NpcCharacter pet in player.OwnedPets.All)
                {
                    if (!pet.IsDead && ReferenceEquals(pet.Playfield, playfield))
                        pet.Brain?.WarpTo(landing);
                }

                break;
            case NpcCharacter npc:
                npc.Brain?.WarpTo(landing);
                break;
        }
    }

    /// <summary>
    /// Not on another floor of a stacked dungeon (<see cref="AcgDungeonPlayfield.FloorBands"/>). True wherever floors do
    /// not stack, or a height is in no floor's storey. rubi-ka.org bug #506: the Master of Silence pulled players who had
    /// taken the lift down back up to him.
    /// </summary>
    bool IsOnMyFloor(Character other)
        => _npc.Playfield is not AcgDungeonPlayfield { FloorBands: { } bands }
            || !bands.TryGetFloor(_npc.Position.yf, out int mine)
            || !bands.TryGetFloor(other.Position.yf, out int theirs)
            || mine == theirs;

    /// <summary>
    /// A step from the NPC to <paramref name="at"/> crosses no wall or closed door and ends on walkable floor. An NPC
    /// that stands off the navmesh itself (a boss on its dais) says nothing about the floor beside it.
    /// </summary>
    bool IsOpenGround(Character recipient, Vector3 at)
    {
        if (!_npc.HasLineOfSightTo(recipient, at))
            return false;

        return _npc.Playfield?.Pathfinder is not { } finder
            || !finder.IsDestinationOnMesh(Point(_npc.Position)) || finder.IsDestinationOnMesh(Point(at));

        static System.Numerics.Vector3 Point(Vector3 v) => new((float)v.x, (float)v.y, (float)v.z);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Random
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>xorshift64*: cheap, allocation-free, per NPC.</summary>
    ulong NextRaw()
    {
        ulong x = _rng;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _rng = x;
        return x * 0x2545F4914F6CDD1DUL;
    }

    /// <summary>A <see cref="ScriptOpCode.Random"/> block index: even when C is 0, else by the running weight totals.</summary>
    int PickBlock(ScriptOp op)
    {
        if (op.C <= 0)
            return NextInt(0, op.A - 1);

        int roll = NextInt(0, op.C - 1);
        int[] jumps = _program.Jumps;
        int totals = op.B + op.A;
        for (int i = 0; i < op.A - 1; i++)
        {
            if (roll < jumps[totals + i])
                return i;
        }

        return op.A - 1;
    }

    /// <summary>Uniform in [min, max].</summary>
    int NextInt(int min, int max)
    {
        if (max <= min)
            return min;
        ulong range = (ulong)((long)max - min + 1);
        return min + (int)(NextRaw() % range);
    }
}
