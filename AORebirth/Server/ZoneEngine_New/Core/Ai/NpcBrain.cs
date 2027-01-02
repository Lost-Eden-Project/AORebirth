namespace ZoneEngine_New.Core.Ai
{
    using System;
    using System.Collections.Generic;

    using GroveGames.BehaviourTree.Collections;
    using GroveGames.BehaviourTree.Nodes;

    using AORebirth.World.Pathfinding;

    using LostEden.Protocol.GameData;
    using ZoneEngine_New.Core.Helpers;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Playfield;

    using Vector3 = AORebirth.Core.Vector.Vector3;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;

    /// <summary>How a scripted walk ended, read once by the program's runner.</summary>
    public enum ScriptMoveResult
    {
        None = 0,
        Arrived = 1,
        Stuck = 2,
        Interrupted = 3,

        /// <summary>No navmesh route reaches the point from where the NPC stands; the program sees Stuck.</summary>
        NoRoute = 4
    }

    public sealed class NpcBrain
    {
        readonly GroveGames.BehaviourTree.BehaviourTree _tree;
        readonly NpcNanoCaster _nanos;
        readonly List<Vector3> _pathScratch = new(2);
        readonly List<Vector3> _routeScratch = new(8);
        readonly List<System.Numerics.Vector3> _reachPathScratch = new(8);
        readonly List<System.Numerics.Vector3> _planScratch = new(8);
        Identity _currentTarget = Identity.None;
        bool _leashing;
        bool _treeResetPending;
        bool _followAnnounced;
        Vector3 _segmentDestination = new(0, 0, 0);
        Vector3 _segmentEnd = new(0, 0, 0);
        DateTime _segmentPlannedUtc;
        bool _segmentReachesDestination;
        Vector3 _progressAnchor = new(0, 0, 0);
        Identity _reachCacheId = Identity.None;
        Vector3 _reachCacheStart = new(0, 0, 0);
        Vector3 _reachCachePos = new(0, 0, 0);
        DateTime _reachCacheUtc;
        bool _reachCacheResult;

        // Each cached reach answer lives for its own jittered time and target movement (mean unchanged), so a pack
        // that aggroed on the same tick spreads its re-checks over many ticks instead of searching in one burst.
        double _reachCacheSeconds = NpcFollowTarget.PathReplanSeconds;
        float _reachCacheMeters = NpcFollowTarget.MinAnnounceDeltaMeters;
        const double ReachCacheJitter = 0.25;
        DateTime _lastChanceUtc;

        /// <summary>Whose chance <see cref="_lastChanceUtc"/> records: the grace belongs to that target alone.</summary>
        Identity _lastChanceTarget = Identity.None;
        int _stuckWarps;
        bool _evading;

        /// <summary>Set when a hate target's reach map was too large; the next leash check resets the NPC.</summary>
        bool _resetForUnreachable;

        // A direct drop attempt at a lower target the navmesh cannot reach (NpcAiRules.DropAttempt*): who it is for,
        // when it began, the lowest height reached and when, and targets a failed attempt has put on cooldown.
        Identity _dropTarget = Identity.None;
        DateTime _dropStartedUtc;
        Vector3 _dropProgressPos = new(0, 0, 0);
        readonly Dictionary<Identity, DateTime> _dropDeniedUntilUtc = new();
        bool _returningHome;
        bool _returnFailed;

        NpcBrain(NpcCharacter npc, Vector3? home, NpcAiProfile profile)
        {
            Npc = npc;
            Home = home;
            Hate = new HateList();
            PatrolEnabled = profile.PatrolEnabled;
            PatrolWaypoints = Array.Empty<Vector3>();

            var blackboard = new Blackboard();
            _tree = new NpcBehaviourTree(new BehaviourRoot(blackboard), this, profile);
            _tree.SetupTree();
            _tree.Enable();
            _nanos = new NpcNanoCaster(this);
            _isEngageable = IsEngageable;
            _keepsFromReset = KeepsFromReset;
            _isInReach = IsInReach;
            _thinkElapsed = ThinkPhase(npc);
            if (npc.Playfield?.GetService<GameData.IGameData>()?.RootPath is string root && root.Length > 0)
                _petSummons = NpcPetSummons.TryCreate(npc, root);
        }

        /// <summary>Combat pets from GameData MonsterCombatRules.json; null for NPCs without a pet rule.</summary>
        readonly NpcPetSummons? _petSummons;

        // The fight AggDef (Gameplay.json monsterAggDef): whether the NPC's slider carries a fight value right now in
        // place of its template's, that template value (read before the first write), the value last written, the rule
        // read once from the playfield, and the target the level term follows with how long it has been held.
        bool _fightAggDefSet;
        int _restingAggDef;
        int _fightAggDef;
        bool _fightAggDefRuleLookedUp;
        ZoneEngine_New.Core.Configuration.GameplayMonsterAggDef? _fightAggDefRule;
        Identity _fightAggDefTop = Identity.None;
        double _fightAggDefTopHeldSeconds;

        /// <summary>
        /// The agg/def the fight has set on the NPC's slider (<see cref="RefreshFightAggDef"/>), or null while its
        /// template's slider stands: out of a fight, a pet, or no monsterAggDef rule. Boosts its weapon skill (Gameplay.json
        /// monsterAttack).
        /// </summary>
        public int? FightAggDef => _fightAggDefSet ? _fightAggDef : null;

        /// <summary>A summoned pet's brain: the pet tree instead of the roaming-NPC one, and no home to leash to.</summary>
        NpcBrain(NpcCharacter npc, Pets.PetController pet)
        {
            Npc = npc;
            Home = null;
            Hate = new HateList();
            PatrolWaypoints = Array.Empty<Vector3>();
            Pet = pet;

            var blackboard = new Blackboard();
            _tree = new PetBehaviourTree(new BehaviourRoot(blackboard), this);
            _tree.SetupTree();
            _tree.Enable();
            _nanos = new NpcNanoCaster(this);
            _isEngageable = IsEngageable;
            _keepsFromReset = KeepsFromReset;
            _isInReach = IsInReach;
            _thinkElapsed = ThinkPhase(npc);
        }

        /// <summary>The engage test, created once: passing the method group allocated a delegate on every call.</summary>
        readonly Func<Identity, bool> _isEngageable;

        /// <summary>The leash's test while more than the engageable count, created once like <see cref="_isEngageable"/>.</summary>
        readonly Func<Identity, bool> _keepsFromReset;

        /// <summary>Time gathered since the last think; the brain thinks once it reaches the think interval.</summary>
        double _thinkElapsed;

        /// <summary>Counts thinks; engage answers are kept for the think that computed them.</summary>
        long _thinkSerial;

        long _engageSerial = -1;
        readonly Dictionary<ulong, bool> _engageByTarget = new();
        readonly List<Player> _nearbyPlayers = new();

        /// <summary>A start offset spread over the interval, so brains that spawn together do not think in the same tick.</summary>
        static double ThinkPhase(NpcCharacter npc)
            => (npc.Identity.Instance % 997) / 997.0 * NpcAiRules.BrainThinkSeconds;

        /// <summary>The pet state when this is a summoned pet's brain.</summary>
        public Pets.PetController? Pet { get; }

        public static NpcBrain CreatePet(NpcCharacter npc, Pets.PetController pet)
        {
            ArgumentNullException.ThrowIfNull(npc);
            ArgumentNullException.ThrowIfNull(pet);
            var brain = new NpcBrain(npc, pet);
            npc.AttachBrain(brain);
            return brain;
        }

        public NpcCharacter Npc { get; }

        public Vector3? Home { get; private set; }

        public bool HasHome => Home is not null;

        /// <summary>
        /// Where the running program last sent this NPC. While set, the distance leash measures from here rather than
        /// from <see cref="Home"/>: a scripted march may legitimately go farther from the spawn than the leash range.
        /// Cleared when the program gives movement back or re-posts the NPC with <see cref="SetHome"/>.
        /// </summary>
        public Vector3? ScriptedAnchor => _scriptedAnchor;

        /// <summary>The patrol waypoint the NPC is walking to (PatrolNode), null when it is not patrolling.</summary>
        internal Vector3? PatrolAnchor { get; set; }

        /// <summary>
        /// Where the distance leash measures from: the point a program or patrol is walking the NPC to while that
        /// walk is under way, else <see cref="Home"/>. A route longer than the leash range is then not a leash.
        /// </summary>
        public Vector3? LeashAnchor => _scriptedAnchor ?? (PatrolEnabled ? PatrolAnchor : null) ?? Home;

        /// <summary>A program re-posts the NPC: leash, return and wander anchor at <paramref name="home"/> from now on.</summary>
        internal void SetHome(Vector3 home)
        {
            ArgumentNullException.ThrowIfNull(home);
            Home = new Vector3(home.x, home.y, home.z);
            _scriptedAnchor = null;
            _returningHome = false;
            _returnFailed = false;
        }

        // Wandering (district spawns): strolls at walking pace to random navmesh points within the radius of Home,
        // pausing between them. Combat, leash and evade always run.
        float _wanderRadius;
        double _wanderMinPauseSeconds;
        double _wanderMaxPauseSeconds;
        Vector3? _wanderDestination;
        DateTime _wanderPauseUntilUtc;
        bool _wanderedThisThink;

        public bool WanderEnabled => _wanderRadius > 0f && HasHome && Pet == null && !Npc.IsImmobile;

        /// <summary>
        /// Makes this NPC wander within <paramref name="radius"/> of <paramref name="anchor"/>, which also becomes its
        /// home for leashing. The first stroll starts after a random pause so a freshly spawned group does not set off
        /// together.
        /// </summary>
        public void EnableWander(Vector3 anchor, float radius, double minPauseSeconds, double maxPauseSeconds)
        {
            if (Pet != null || radius <= 0f || Npc.IsImmobile)
                return;

            Home = new Vector3(anchor.x, anchor.y, anchor.z);
            _wanderRadius = radius;
            _wanderMinPauseSeconds = Math.Max(0, minPauseSeconds);
            _wanderMaxPauseSeconds = Math.Max(_wanderMinPauseSeconds, maxPauseSeconds);
            _wanderDestination = null;
            _wanderPauseUntilUtc = DateTime.UtcNow.AddSeconds(NextWanderPause());
        }

        double NextWanderPause()
            => _wanderMinPauseSeconds + Random.Shared.NextDouble() * (_wanderMaxPauseSeconds - _wanderMinPauseSeconds);

        /// <summary>
        /// One wander think: stand out the pause, then walk to a random reachable point near home, then pause again.
        /// Always running: wandering is the NPC's idle activity.
        /// </summary>
        internal void TickWander()
        {
            _wanderedThisThink = true;
            DateTime now = DateTime.UtcNow;
            if (_wanderDestination is not Vector3 destination)
            {
                if (now < _wanderPauseUntilUtc)
                    return;
                if (!TryPickWanderPoint(out destination))
                {
                    _wanderPauseUntilUtc = now.AddSeconds(NextWanderPause());
                    return;
                }

                _wanderDestination = destination;
            }

            if (NpcAiRules.IsNearby(Npc.Position, destination, NpcAiRules.ArriveHomeMeters)
                || (!Npc.Motor.HasPath && _followAnnounced && _segmentReachesDestination && HasReachedSegmentEnd()))
            {
                EndStroll(now);
                return;
            }

            if (Npc.Motor.State != Movement.MovementState.Walk)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToWalk);
            PathTo(destination);
        }

        void EndStroll(DateTime now)
        {
            _wanderDestination = null;
            _wanderPauseUntilUtc = now.AddSeconds(NextWanderPause());
            StopPathing();
        }

        bool TryPickWanderPoint(out Vector3 destination)
        {
            destination = default!;
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder == null || Home is not Vector3 home)
                return false;

            var centre = new System.Numerics.Vector3((float)home.x, (float)home.y, (float)home.z);
            if (!finder.TryFindRandomPointWithin(centre, _wanderRadius, Random.Shared, out System.Numerics.Vector3 point))
                return false;

            destination = new Vector3(point.X, point.Y, point.Z);
            return true;
        }

        /// <summary>
        /// Anything but a stroll moves at running pace: drops the stroll in progress and leaves walk. Called before the
        /// tree when the NPC is busy (hate, leash, evade) and after it when another branch took over.
        /// </summary>
        void StopWandering()
        {
            if (!WanderEnabled)
                return;

            if (_wanderDestination is not null)
            {
                _wanderDestination = null;
                _wanderPauseUntilUtc = DateTime.UtcNow.AddSeconds(NextWanderPause());
            }

            if (Npc.Motor.State == Movement.MovementState.Walk)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
        }

        // Scripted movement (NpcScripts): a program holds the movement lease while it walks the NPC somewhere. The
        // tree's scripted-move branch sits after leash and combat, so a fight or a leash takes the lease away; the
        // runner sees Interrupted and asks again once the NPC is free. The brain stays the only writer of the motor.
        Vector3? _scriptedDestination;
        bool _scriptedRun;
        bool _scriptedDirect;
        bool _scriptedInFight;
        bool _inFightTreeResetPending;
        Vector3? _scriptedAnchor;
        ScriptMoveResult _scriptedResult;

        /// <summary>
        /// Since when the held scripted walk has planned no route (default while it has one). Diagnostics and tests.
        /// </summary>
        internal DateTime ScriptNoRouteSinceUtc { get; set; }

        /// <summary>The last route <see cref="PathTo(Vector3, float?)"/> planned ended under the NPC: nothing to walk.</summary>
        bool _lastPlanRouteless;

        /// <summary>Where a chained leg's route passes first: the end of the leg it took over from.</summary>
        Vector3? _scriptedVia;

        public bool ScriptHoldsMovement => _scriptedDestination is not null;

        /// <summary>The held scripted walk goes straight to its point instead of along the navmesh.</summary>
        public bool ScriptMovesDirect => _scriptedDirect && _scriptedDestination is not null;

        /// <summary>
        /// The held scripted walk goes on while the NPC has hate (InFight): it runs the route instead of chasing or
        /// hitting its target, still takes damage, threat and nanos, and waits out roots. A leash, an evade or a calm
        /// still ends it; the brain takes the fight back when the walk ends.
        /// </summary>
        public bool ScriptWalksInFight => _scriptedInFight && _scriptedDestination is not null;

        /// <summary>An InFight walk may hold the movement lease now: nothing but a leash, an evade, a calm or fear stops one.</summary>
        public bool CanScriptWalkInFight => !_leashing && !_evading && !Npc.IsPacified && !Npc.IsFeared;

        /// <summary>
        /// Running straight at a lower, otherwise unreachable target to drop off this ledge
        /// (<see cref="NpcAiRules.DropAttemptMinDescentMeters"/>). Routes are the straight line while it lasts.
        /// </summary>
        public bool DropAttemptActive => _dropTarget.Instance != 0;

        /// <summary>Diagnostics and tests: when the current drop attempt last lost height.</summary>
        internal DateTime DropProgressUtc { get; set; }

        /// <summary>
        /// The held leg is on its last segment, inside the distance where a following segment is planned (before the
        /// body brakes into the end). A program that walks on from here chains its next leg onto this one, so the NPC
        /// passes through the point instead of stopping at it.
        /// </summary>
        public bool ScriptMoveNearEnd =>
            _scriptedDestination is not null && _followAnnounced && _segmentReachesDestination && Npc.Motor.HasPath
            && Npc.Motor.RemainingPathMeters() <= ReplanRemainingMeters();

        /// <summary>
        /// Walk (or run) to <paramref name="destination"/>; the result is read with <see cref="ConsumeScriptMoveResult"/>.
        /// <paramref name="direct"/> skips the navmesh and walks the straight line: a script's bridge across a gap
        /// the mesh does not cover (a ramp too steep to bake, between two islands).
        /// </summary>
        public void ScriptMoveTo(Vector3 destination, bool run, bool direct = false, bool inFight = false)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (Npc.IsImmobile || Pet != null)
            {
                _scriptedResult = ScriptMoveResult.Arrived;
                return;
            }

            // A leg asked for near the end of the one still held chains onto it: the body keeps its path (no stop is
            // sent, no brake) and the new route runs through the old end, so the waypoint is passed, not cut. Any other
            // leg is fresh: whatever path the body last finished (an earlier leg, a chase) must not count as this
            // one's arrival, so the segment flags and any leftover motor path go first.
            if (ScriptMoveNearEnd)
            {
                _scriptedVia = new Vector3(_segmentEnd.x, _segmentEnd.y, _segmentEnd.z);
                _segmentReachesDestination = false;
            }
            else
            {
                _scriptedVia = null;
                StopPathing();
            }

            // Plan the leg on this tick's think (the program runs before the brain) rather than up to a think later.
            _thinkElapsed = Math.Max(_thinkElapsed, NpcAiRules.BrainThinkSeconds);
            // A shared script destination is spread per NPC so a group does not pile onto one point. A direct leg is
            // an exact off-mesh bridge (a ramp) and is walked as given.
            _scriptedDestination = direct
                ? new Vector3(destination.x, destination.y, destination.z)
                : SpreadOnMesh(destination);
            _scriptedRun = run;
            _scriptedDirect = direct;
            _scriptedInFight = inFight;
            // The root Selector resumes a Running branch (a chase) without re-checking the branches before it, so the
            // fight must be started over for an InFight walk to take the NPC off its target on this think.
            _inFightTreeResetPending = inFight;
            _scriptedAnchor = _scriptedDestination;
            _scriptedResult = ScriptMoveResult.None;
            ScriptNoRouteSinceUtc = default;
            _lastPlanRouteless = false;
        }

        /// <summary>
        /// This NPC's spread of a script destination, or the destination itself when the spread falls off the mesh (past a
        /// plateau edge, in a wall): no route ends there, so the NPC would stand where it is for good.
        /// </summary>
        Vector3 SpreadOnMesh(Vector3 destination)
        {
            Vector3 spread = NpcSpread.Destination(Npc, destination);
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder != null
                && !finder.IsDestinationOnMesh(new System.Numerics.Vector3((float)spread.x, (float)spread.y, (float)spread.z)))
                return new Vector3(destination.x, destination.y, destination.z);
            return spread;
        }

        /// <summary>The program gives movement back to patrol / wander / idle.</summary>
        public void ScriptReleaseMovement()
        {
            _scriptedAnchor = null;
            _scriptedVia = null;
            if (_scriptedDestination is null)
                return;

            _scriptedDestination = null;
            StopPathing();
            if (Npc.Motor.State == Movement.MovementState.Walk)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
        }

        public ScriptMoveResult ConsumeScriptMoveResult()
        {
            ScriptMoveResult result = _scriptedResult;
            _scriptedResult = ScriptMoveResult.None;
            return result;
        }

        /// <summary>One scripted-move think: arrive, or keep pathing at the requested pace.</summary>
        internal void TickScriptedMove()
        {
            if (_scriptedDestination is not Vector3 destination)
                return;

            if (NpcAiRules.IsNearby(Npc.Position, destination, NpcAiRules.ArriveHomeMeters)
                || (!Npc.Motor.HasPath && _followAnnounced && _segmentReachesDestination && HasReachedSegmentEnd()))
            {
                _scriptedDestination = null;
                _scriptedVia = null;
                _scriptedResult = ScriptMoveResult.Arrived;
                StopPathing();
                // The walk is over: back to running pace, as every other end of a scripted walk does. A later walk leg
                // switches to walk again on its own think; a chase after arrival runs.
                if (Npc.Motor.State == Movement.MovementState.Walk)
                    Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
                return;
            }

            // An InFight walk does not swing at its target on the way.
            if (_scriptedInFight && Npc.FightingTarget.Instance != 0)
                StopFighting();

            if (_scriptedRun)
            {
                if (Npc.Motor.State == Movement.MovementState.Walk)
                    Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
            }
            else if (Npc.Motor.State != Movement.MovementState.Walk)
            {
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToWalk);
            }

            PathTo(destination);
            WatchScriptedNoRoute();
        }

        /// <summary>
        /// A scripted walk whose point no route reaches plans nothing: no path is set or announced, so the stuck clock
        /// (<see cref="IsStuck"/>) never runs and the program would wait on it for good. After
        /// <see cref="NpcAiRules.ScriptNoRouteGiveUpSeconds"/> without a route the walk ends as
        /// <see cref="ScriptMoveResult.NoRoute"/>, which the program reads as Stuck. Rooted, the NPC is only held up.
        /// </summary>
        void WatchScriptedNoRoute()
        {
            if (_scriptedDestination is null || Npc.Motor.HasPath || !_lastPlanRouteless || Npc.IsRooted)
            {
                ScriptNoRouteSinceUtc = default;
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (ScriptNoRouteSinceUtc == default)
            {
                ScriptNoRouteSinceUtc = now;
                return;
            }

            if ((now - ScriptNoRouteSinceUtc).TotalSeconds < NpcAiRules.ScriptNoRouteGiveUpSeconds)
                return;

            ScriptNoRouteSinceUtc = default;
            _scriptedDestination = null;
            _scriptedVia = null;
            _scriptedResult = ScriptMoveResult.NoRoute;
            if (Npc.Motor.State == Movement.MovementState.Walk)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
        }

        /// <summary>Hate, leash or evade took over: the lease is gone; the runner re-requests the walk when free.</summary>
        void InterruptScriptedMovement()
        {
            if (_scriptedDestination is null)
                return;

            _scriptedDestination = null;
            _scriptedVia = null;
            _scriptedResult = ScriptMoveResult.Interrupted;
            if (Npc.Motor.State == Movement.MovementState.Walk)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
        }

        /// <summary>
        /// Fear or a knockback took the body: whatever the NPC was walking to ends here, so the brain plans afresh once it is
        /// over.
        /// </summary>
        internal void YieldBody()
        {
            _wanderedThisThink = false;
            StopWandering();
            InterruptScriptedMovement();
            LeavePatrolPace();
            ClearDropAttempt();
            StopPathing();
        }

        public HateList Hate { get; }

        public bool PatrolEnabled { get; set; }

        public IReadOnlyList<Vector3> PatrolWaypoints { get; set; }

        /// <summary>The patrol runs between its waypoints (Movement.Patrol.Run); without it the NPC walks.</summary>
        public bool PatrolRun { get; set; }

        /// <summary>
        /// The waypoint the patrol is heading for. Kept on the brain, not in PatrolNode: the node ends every think so
        /// the root re-checks leash and combat, and starts the route over only on a tree reset.
        /// </summary>
        internal int PatrolIndex { get; private set; }

        /// <summary>
        /// Movement.Patrol.StandSeconds: seconds the NPC stands at each waypoint before walking the next leg, one per
        /// waypoint; null (or a shorter list) walks straight on. Live stock patrols stand a fixed time per route point
        /// (South of Elysium Callous Mortiigs, 11-30 s at the route ends, the same every lap).
        /// </summary>
        public IReadOnlyList<double>? PatrolStandSeconds { get; set; }

        /// <summary>Think time left standing at the waypoint just reached; 0 when the patrol is walking.</summary>
        internal double PatrolStandRemaining => _patrolStandRemaining;

        bool _patrolledThisThink;
        bool _patrolWalking;
        double _patrolStandRemaining;
        Vector3? _patrolStandAt;

        /// <summary>
        /// One patrol think: head for the current waypoint at the patrol's pace, and on arrival stand there for its
        /// StandSeconds, if any, then head for the next one. False when there is no route.
        /// </summary>
        internal bool TickPatrol(double deltaTime)
        {
            IReadOnlyList<Vector3> points = PatrolWaypoints;
            if (points.Count == 0)
            {
                PatrolAnchor = null;
                _patrolStandRemaining = 0;
                return false;
            }

            _patrolledThisThink = true;
            if (PatrolIndex >= points.Count)
                PatrolIndex = 0;

            // Standing at the waypoint it reached: the leash measures from there and the next leg waits. The cursor
            // already points at the next waypoint, so a stand another branch interrupted (a fight, a leash, a chat)
            // walks straight on when the patrol picks up again.
            if (_patrolStandRemaining > 0)
            {
                _patrolStandRemaining -= deltaTime;
                if (_patrolStandRemaining > 0)
                {
                    PatrolAnchor = _patrolStandAt;
                    StopPathing();
                    return true;
                }

                _patrolStandRemaining = 0;
            }

            // Each NPC walks the route shifted by its own stable offset (NpcSpread), so a shared route does not stack.
            Vector3 dest = NpcSpread.Destination(Npc, points[PatrolIndex]);
            if (NpcAiRules.IsNearby(Npc.Position, dest, NpcAiRules.ArriveHomeMeters))
            {
                int reached = PatrolIndex;
                // A program bound to this NPC may act at the waypoint (NpcScripts Arrived).
                Npc.Scripts?.Raise(NpcScripts.NpcScriptTrigger.Arrived, reached);
                PatrolIndex = (PatrolIndex + 1) % points.Count;

                IReadOnlyList<double>? stand = PatrolStandSeconds;
                if (stand != null && reached < stand.Count && stand[reached] > 0)
                {
                    _patrolStandRemaining = stand[reached];
                    _patrolStandAt = dest;
                    PatrolAnchor = dest;
                    StopPathing();
                    return true;
                }

                dest = NpcSpread.Destination(Npc, points[PatrolIndex]);
            }

            _patrolWalking = !PatrolRun;
            if (PatrolRun)
            {
                if (Npc.Motor.State == Movement.MovementState.Walk)
                    Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
            }
            else if (Npc.Motor.State != Movement.MovementState.Walk)
            {
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToWalk);
            }

            // The leash measures from this waypoint while the patrol walks to it (LeashAnchor).
            PatrolAnchor = dest;
            PathTo(dest);
            return true;
        }

        /// <summary>
        /// Another branch took over from a walking patrol (a fight, a leash, a chat): back to running pace, unless a
        /// scripted walk or a stroll set the walk this think.
        /// </summary>
        void LeavePatrolPace()
        {
            if (!_patrolWalking)
                return;

            _patrolWalking = false;
            if (Npc.Motor.State == Movement.MovementState.Walk && !ScriptHoldsMovement && !_wanderedThisThink)
                Npc.Motor.ApplyAction(Movement.MovementAction.SwitchToRun);
        }

        // Conversations (Knubot): while a player has a chat open with the NPC it stops what it was walking and stands,
        // and for a moment after the last chat closes, so the player is not left behind. Leash and combat come before
        // the hold in the tree, so an attack still ends it. Live (Lolly the Reet and three other patrollers, 2026-10):
        // no FollowTarget for the whole chat, the route picked up again 1-3 s after the close, and no turn or re-spawn.
        // Chats normally open and close on the NPC's own playfield tick, but a stale chat left behind by a zoning
        // player is closed from the playfield the player clicked in next, so the set is guarded. The think's read of
        // the count stays lock-free.
        readonly HashSet<int> _talkers = new();
        DateTime _conversationHoldUntilUtc;

        public bool IsHeldByConversation => _talkers.Count > 0
            || (_conversationHoldUntilUtc != default && DateTime.UtcNow < _conversationHoldUntilUtc);

        /// <summary>A chat with <paramref name="talker"/> opened: the NPC stops on its next think.</summary>
        public void BeginConversation(Character talker)
        {
            ArgumentNullException.ThrowIfNull(talker);
            if (Pet != null)
                return;

            lock (_talkers)
                _talkers.Add(talker.Identity.Instance);
        }

        /// <summary>The chat with <paramref name="talker"/> closed; the NPC lingers a moment after the last one.</summary>
        public void EndConversation(Character talker)
        {
            ArgumentNullException.ThrowIfNull(talker);
            lock (_talkers)
            {
                if (_talkers.Remove(talker.Identity.Instance) && _talkers.Count == 0)
                    _conversationHoldUntilUtc = DateTime.UtcNow.AddSeconds(NpcAiRules.ConversationLingerSeconds);
            }
        }

        /// <summary>One held think: stand still where the chat found it.</summary>
        internal void TickConversationHold() => StopPathing();

        /// <summary>When the pathing NPC last made <see cref="NpcFollowTarget.PathStuckProgressMeters"/> of progress.</summary>
        internal DateTime ProgressSinceUtc { get; set; }

        public bool IsBusy => !Hate.IsEmpty || _leashing || Npc.IsFeared || Npc.FightingTarget.Instance != 0;

        /// <summary>
        /// Leashing home. Latched from the moment the leash starts until the reset at home: hate is
        /// cleared and HP restored up front, attacks miss, hostile nanos do not land and no threat is taken.
        /// </summary>
        public bool IsEvading => _evading;

        /// <summary>Diagnostics (debug MCP get_npc_brain): the brain committed to leashing home on its last think.</summary>
        public bool IsLeashing => _leashing;

        /// <summary>Diagnostics: the target the combat branch last selected.</summary>
        public Identity CurrentTarget => _currentTarget;

        /// <summary>Diagnostics: when the brain last thought; stale means its cell is not ticking.</summary>
        public DateTime LastThinkUtc { get; private set; }

        public static NpcBrain Create(NpcCharacter npc, Vector3? home = null, NpcAiProfile? profile = null)
        {
            ArgumentNullException.ThrowIfNull(npc);
            var brain = new NpcBrain(npc, home, profile ?? NpcAiProfiles.Default);
            npc.AttachBrain(brain);
            return brain;
        }

        public void Tick(double deltaTime)
        {
            if (Npc.IsDead)
            {
                DropFightAggDef();
                return;
            }

            // Think on the brain's own cadence with the time gathered since its last think; movement and combat
            // swings keep running every tick in the character.
            _thinkElapsed += deltaTime;
            if (_thinkElapsed < NpcAiRules.BrainThinkSeconds)
                return;
            deltaTime = _thinkElapsed;
            _thinkElapsed = 0;
            _thinkSerial++;
            _aggroHoldSeconds -= deltaTime;
            LastThinkUtc = DateTime.UtcNow;

            if (_treeResetPending)
            {
                _treeResetPending = false;
                _tree.Reset();
                // After a reset the patrol starts its route over, as it did when the node held the cursor.
                PatrolIndex = 0;
                PatrolAnchor = null;
                _patrolStandRemaining = 0;
            }

            // Feared, FearDriver runs the body; knocked back, its flight does. The hate list waits, so the fight goes on where it left off. EXPLOIT guard:
            // it cannot go looking, so nobody counts as lost from sight meanwhile; else it evaded after the fear, healed.
            if (Npc.IsFeared || Npc.Motor.IsKnockedBack)
            {
                if (!Hate.IsEmpty)
                    Hate.MarkAllSeen(LastThinkUtc);
                return;
            }

            // Pacified or disabled (a turret jammed mid-fight): no aggression. Drop whatever hate or fight got in and stand down.
            if ((Npc.IsPacified || (Pet == null && Npc.IsDisabled)) && (!Hate.IsEmpty || Npc.FightingTarget.Instance != 0))
            {
                ClearHate();
                StopFighting();
                StopPathing();
            }

            TickStallWatch.Stage("brain.scan", Npc.Identity.Instance);
            // A pet picks its fights from its owner, never from who happens to walk by.
            if (Pet == null)
                ScanProximity();

            // Before the casting check: a cast roots the NPC but does not hold back its pets.
            _petSummons?.Tick(Npc.FightingTarget.Instance != 0 && !_evading, DateTime.UtcNow);

            // Channelling a cast roots the caster (pets too): no chasing or following until the cast ends.
            if (Npc.IsCastingNano)
            {
                StopPathing();
                return;
            }

            // Calmed (Pacify, e.g. 155577): stands where it is until the effect ends. No patrol, stroll, scripted walk
            // or walk home; each picks up again on the first think after the calm expires.
            if (Npc.IsPacified)
            {
                StopWandering();
                InterruptScriptedMovement();
                StopPathing();
                _nanos.Tick(DateTime.UtcNow);
                if (Npc.IsCastingNano)
                    StopPathing();
                return;
            }

            // The tree's root Selector resumes a Running branch (a chase still short of its target) without going back to
            // the leash check before it, so a monster chased a player who outran it far past its leash range and turned
            // home only once it caught up and hit them. Check the leash every think while there is a fight; when it
            // fires mid-chase, start the tree over so the leash branch takes over on this think. A pet's tree has no
            // leash branch.
            if (Pet == null && !_leashing && !Hate.IsEmpty && ShouldLeash())
                _tree.Reset();

            // A wanderer drops its stroll and runs as soon as it has anything to fight or flee.
            _wanderedThisThink = false;
            _patrolledThisThink = false;
            if (!Hate.IsEmpty || _leashing || _evading)
            {
                StopWandering();
                if (!ScriptWalksInFight || _leashing || _evading)
                    InterruptScriptedMovement();
                LeavePatrolPace();
            }

            if (_inFightTreeResetPending)
            {
                _inFightTreeResetPending = false;
                if (ScriptWalksInFight)
                    _tree.Reset();
            }

            TickStallWatch.Stage("brain.tree", Npc.Identity.Instance);
            _tree.Tick((float)deltaTime);

            // After the tree has chosen whom to fight: targets who died, zoned or were calmed off the list, and the
            // target just taken or held, move the slider within a think.
            TrackFightAggDefTop(deltaTime);
            RefreshFightAggDef();
            if (!_wanderedThisThink)
                StopWandering();
            if (!_patrolledThisThink)
            {
                LeavePatrolPace();
                _patrolStandRemaining = 0;
            }
            TickStallWatch.Stage("brain.nanos", Npc.Identity.Instance);
            // An InFight walk does not stop to cast at its fight either (a cast roots the caster); a program's own
            // CastNano still runs.
            if (!ScriptWalksInFight || Hate.IsEmpty)
                _nanos.Tick(DateTime.UtcNow);

            // A cast begun this think (a pet heal in the tree, or the nano caster) stops it where it stands.
            if (Npc.IsCastingNano)
                StopPathing();
        }

        /// <summary>
        /// <paramref name="fromDamage"/> is false for threat alone (a debuff, a hostile nano, a heal): see
        /// <see cref="AddThreat(Identity, float, ZoneEngine_New.Core.Configuration.SocialCall)"/>.
        /// </summary>
        public void AddThreat(Identity identity, float amount, bool fromDamage = false)
            => AddThreat(identity, amount, fromDamage ? ZoneEngine_New.Core.Configuration.SocialCall.Damage
                : ZoneEngine_New.Core.Configuration.SocialCall.Threat);

        /// <summary>
        /// Threat from an act as loud as <paramref name="call"/>. A new attacker's call for help carries that act's share
        /// of the radius (Gameplay.json socialAggro); a later, louder act calls again at its own. However the acts come,
        /// the call has reached the loudest of them.
        /// </summary>
        public void AddThreat(Identity identity, float amount, ZoneEngine_New.Core.Configuration.SocialCall call)
        {
            // Pacified NPCs keep no hate, and a NoFightBack NPC (a Punching Bag) never does: no fight, no call for help.
            if (_evading || Npc.IsPacified || NeverFights || SparesAsPlayer(identity))
                return;
            bool newAttacker = !Hate.Contains(identity);
            AddHate(identity, amount);
            // A taunt is "come and fight me": the taunter becomes the target when there is none, so it is judged at the
            // current target's engage range (the leash range) rather than the 30 m a quietly noticed enemy gets. A taunt
            // from 38 m used to be put on the list and dropped again in the same think as nobody engageable.
            if (call == ZoneEngine_New.Core.Configuration.SocialCall.Taunt && _currentTarget.Instance == 0)
                _currentTarget = identity;
            if (newAttacker)
            {
                RecordCall(identity, call);
                CallForHelp(identity, call);
            }
            else if (_quietCalls.TryGetValue(identity, out ZoneEngine_New.Core.Configuration.SocialCall loudest)
                     && SocialRules() is { } rules && rules.CallPercent(call) > rules.CallPercent(loudest))
            {
                RecordCall(identity, call);
                CallForHelp(identity, call);
            }
        }

        /// <summary>
        /// MonsterCombatRules.json <see cref="Mobs.NpcFeature.NoPlayerCombat"/>: a player or a player's pet never goes on
        /// this NPC's hate list, whatever put the threat there.
        /// </summary>
        bool SparesAsPlayer(Identity identity)
            => Npc.HasFeature(Mobs.NpcFeature.NoPlayerCombat)
                && Resolve(identity) is Player or NpcCharacter { PetOwner: Player };

        ZoneEngine_New.Core.Configuration.GameplaySocialAggro? SocialRules()
            => Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.SocialAggro;

        /// <summary>
        /// The attacker's loudest act so far, by the share of the radius it calls with (socialAggro: a face pull may call
        /// further than a debuff). An act that calls the whole radius, as damage does, keeps no entry.
        /// </summary>
        void RecordCall(Identity identity, ZoneEngine_New.Core.Configuration.SocialCall call)
        {
            if (SocialRules() is not { } rules || rules.CallPercent(call) >= 100f)
                _quietCalls.Remove(identity);
            else
                _quietCalls[identity] = call;
        }

        /// <summary>
        /// Attackers whose call for help so far carried less than the whole radius, by their loudest act; a louder act
        /// calls again. One on the hate list without an entry has already called the whole radius, or joined through
        /// another NPC's call.
        /// </summary>
        readonly Dictionary<Identity, ZoneEngine_New.Core.Configuration.SocialCall> _quietCalls = new();

        /// <summary>
        /// Puts <paramref name="identity"/> on the hate list. The first hate starts the NPC's fight, whoever started it
        /// (an attack on it, its own proximity aggro, a call for help), so its scripts' CombatStart runs.
        /// </summary>
        void AddHate(Identity identity, float amount)
        {
            bool firstHate = Hate.IsEmpty;
            Hate.Add(identity, amount);
            if (firstHate)
                Npc.Scripts?.Raise(NpcScripts.NpcScriptTrigger.CombatStart);
            // Another target joining the fight moves the slider at once, not on the next think.
            RefreshFightAggDef();
        }

        /// <summary>
        /// Sets the NPC's agg/def slider from its fight (Gameplay.json monsterAggDef, <see
        /// cref="Configuration.GameplayMonsterAggDef"/>): a step for every live target on its hate list, players' pets
        /// and other NPCs included, and a step for every level it has over the target it is on, held between the
        /// rule's min and max; the template's slider plays no part while it fights and is back once nobody is left
        /// (Reimagine's live measurements, 2026-12-10). The level term waits for the target to settle (<see
        /// cref="TrackFightAggDefTop"/>) and is dropped while a pet flicker has the NPC on the pet's owner. Writing the
        /// stat refreshes the weapon clocks and the hit curve through the character's stat hook.
        /// </summary>
        void RefreshFightAggDef()
        {
            if (Pet != null || (!_fightAggDefSet && Hate.IsEmpty))
                return;
            if (FightAggDefRule() is not { } rule)
                return;
            int targets = Hate.IsEmpty ? 0 : LiveTargetsOnHateList();
            if (targets == 0)
            {
                DropFightAggDef();
                return;
            }

            int value = rule.For(targets, SettledTopLevelGap(rule));
            if (_fightAggDefSet && value == _fightAggDef)
                return;
            if (!_fightAggDefSet)
                _restingAggDef = Npc.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base);
            _fightAggDefSet = true;
            _fightAggDef = value;
            Npc.Stats.Set(CharacterStat.AggDef, value, StatDetail.Base, dirty: true);
        }

        /// <summary>Puts the slider back where the template left it: the fight is over (reset, death, calm).</summary>
        void DropFightAggDef()
        {
            _fightAggDefTop = Identity.None;
            _fightAggDefTopHeldSeconds = 0;
            if (!_fightAggDefSet)
                return;
            _fightAggDefSet = false;
            Npc.Stats.Set(CharacterStat.AggDef, _restingAggDef, StatDetail.Base, dirty: true);
        }

        /// <summary>
        /// Follows the target the level term uses: how long the NPC has held its current target, restarted at 0 on
        /// every swap. Called once a think, after the tree has chosen.
        /// </summary>
        void TrackFightAggDefTop(double deltaTime)
        {
            if (_currentTarget != _fightAggDefTop)
            {
                _fightAggDefTop = _currentTarget;
                _fightAggDefTopHeldSeconds = 0;
                return;
            }

            _fightAggDefTopHeldSeconds += deltaTime;
        }

        /// <summary>
        /// The NPC's level over the target it is on, for the level term; null with no clear top of the hate list: no
        /// target, one held for less than the rule's settle time, one the pet flicker put it on, or one gone from the
        /// playfield.
        /// </summary>
        int? SettledTopLevelGap(ZoneEngine_New.Core.Configuration.GameplayMonsterAggDef rule)
        {
            if (_flickeredFromPet || _currentTarget.Instance == 0 || _currentTarget != _fightAggDefTop
                || _fightAggDefTopHeldSeconds < rule.TopTargetSettleSeconds)
                return null;
            if (Npc.Playfield?.GetService<DynelRegistry>() is not DynelRegistry registry
                || !registry.TryGet(_currentTarget, out Dynel? dynel) || dynel is not Character { IsDead: false } top)
                return null;
            return Npc.Stats.GetOrZero(CharacterStat.Level) - top.Stats.GetOrZero(CharacterStat.Level);
        }

        /// <summary>
        /// Live targets on the hate list: players, their pets and other NPCs still on the playfield; corpses, hidden GMs
        /// and NPCs leashing home do not count. Does not touch the list.
        /// </summary>
        int LiveTargetsOnHateList()
        {
            if (Npc.Playfield?.GetService<DynelRegistry>() is not DynelRegistry registry)
                return 0;
            int targets = 0;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (registry.TryGet(entry.Identity, out Dynel? dynel) && dynel is Character { IsDead: false } target
                    && target is not Player { HiddenFromPlayers: true } && target is not NpcCharacter { IsEvading: true })
                    targets++;
            }

            return targets;
        }

        /// <summary>The playfield's monsterAggDef rule, read once the NPC is on a playfield; null with none or turned off.</summary>
        ZoneEngine_New.Core.Configuration.GameplayMonsterAggDef? FightAggDefRule()
        {
            if (_fightAggDefRuleLookedUp)
                return _fightAggDefRule;
            if (Npc.Playfield is not Playfield playfield)
                return null;
            _fightAggDefRuleLookedUp = true;
            ZoneEngine_New.Core.Configuration.GameplayMonsterAggDef? rule
                = playfield.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.MonsterAggDef;
            _fightAggDefRule = rule is { Enabled: true } ? rule : null;
            return _fightAggDefRule;
        }

        /// <summary>
        /// Threat from <paramref name="source"/>'s own act. A player's pet also puts its owner on the list (Gameplay.json
        /// pets): the owner earns the configured share of the pet's threat, and at least the proximity minimum the first
        /// time, so the owner is the NPC's next target once the pet is dead, dismissed or out of reach.
        /// </summary>
        public void AddThreatFrom(Character source, float amount, bool fromDamage = false)
            => AddThreatFrom(source, amount, fromDamage ? ZoneEngine_New.Core.Configuration.SocialCall.Damage
                : ZoneEngine_New.Core.Configuration.SocialCall.Threat);

        /// <inheritdoc cref="AddThreatFrom(Character, float, bool)"/>
        public void AddThreatFrom(Character source, float amount, ZoneEngine_New.Core.Configuration.SocialCall call)
        {
            ArgumentNullException.ThrowIfNull(source);
            AddThreat(source.Identity, amount, call);

            if (source is not NpcCharacter { PetOwner: Player owner } || owner.IsDead
                || Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.Pets is not { } rules)
                return;

            float share = amount * rules.OwnerThreatSharePercent / 100f;
            if (rules.OwnerAlwaysOnHateList && !Hate.Contains(owner.Identity))
                share = Math.Max(share, NpcAiRules.ProximityHate);
            if (share > 0f)
                AddThreat(owner.Identity, share, call);
        }

        /// <summary>
        /// Social aggro (Gameplay.json socialAggro): NPCs of its kind within this NPC's spawn point AssistanceRadius join
        /// the fight against <paramref name="attacker"/>, nearest first. Runs once per new attacker, and again for each
        /// louder act; <paramref name="call"/> scales the radius (socialAggro.proximityRadiusPercent and the rest).
        /// </summary>
        void CallForHelp(Identity attacker, ZoneEngine_New.Core.Configuration.SocialCall call = ZoneEngine_New.Core.Configuration.SocialCall.Damage)
        {
            if (Pet != null || !Npc.Attackable || Npc.Playfield is not ZoneEngine_New.Core.Playfield.Playfield playfield)
                return;
            if (playfield.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.SocialAggro is not { Enabled: true, SearchRadius: > 0 } rules)
                return;
            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(attacker, out Dynel? found)
                || found is not Character enemy || enemy.IsDead)
                return;

            int side = Npc.Stats.GetOrZero(CharacterStat.Side);
            int clan = Npc.Stats.GetOrZero(CharacterStat.Clan);
            bool npcAttacker = enemy is NpcCharacter { PetOwner: null };
            // A guard's call reaches every guard of its side (socialAggro.guardDefaultRadius), whoever the attacker is: a
            // player of their own side that turns on one guard has the rest on it, not just the one it hit.
            bool guardCall = Npc.MobTemplate?.Has(Mobs.NpcFeature.Guard) == true;
            // The caller's spawn point AssistanceRadius is how far its call carries: a boss with a wide radius pulls in
            // its retinue, but a retinue mob with a short one does not reach the boss beside it.
            int callRadius = SpawnAssistanceRadius();
            // A mission dungeon's population scales how far the call carries (its HelpRangePercent).
            float helpScale = playfield is ZoneEngine_New.Core.Playfield.AcgDungeonPlayfield dungeon ? dungeon.HelpRangeScale : 1f;
            playfield.GetRequiredService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>().CollectNearby(Npc,
                rules.SearchRadius * Math.Max(1f, helpScale), _nearbyNpcs);
            _helpers.Clear();
            for (int i = 0; i < _nearbyNpcs.Count; i++)
            {
                NpcCharacter other = _nearbyNpcs[i];
                if (ReferenceEquals(other, Npc) || other.IsDead || !other.Attackable || other.Brain is not NpcBrain brain
                    || brain.Pet != null || brain._evading || other.IsPacified || brain.NeverFights || brain.Hate.Contains(attacker))
                    continue;
                bool guards = guardCall && other.MobTemplate?.Has(Mobs.NpcFeature.Guard) == true;
                // A mob with no aggressiveness (BreedHostility 0) only fights what attacks it, unless it is Social; a
                // guard still answers a fellow guard's call.
                if (!guards && !NpcAiRules.IsProximityHostile(other.Stats.GetOrZero(CharacterStat.BreedHostility))
                    && other.MobTemplate?.Has(Mobs.NpcFeature.Social) != true)
                    continue;
                if (other.Stats.GetOrZero(CharacterStat.Side) != side
                    || (rules.SameClanOnly && !guards && other.Stats.GetOrZero(CharacterStat.Clan) != clan))
                    continue;

                // Centre to centre: two big bodies standing apart are not "close" because their edges nearly touch, so
                // a call carries the same metres whatever the size of the mobs in the camp.
                double distance = Npc.Distance3D(other);
                if (distance > rules.RadiusFor(callRadius, npcAttacker, guards, call, _spawnedFromDistrict) * helpScale
                    || !ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(other, enemy))
                    continue;
                if (rules.RequireLineOfSight && !other.HasLineOfSightTo(Npc))
                    continue;

                _helpers.Add((distance, brain));
            }

            _nearbyNpcs.Clear();
            _helpers.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            int count = rules.MaxHelpers > 0 ? Math.Min(rules.MaxHelpers, _helpers.Count) : _helpers.Count;
            for (int i = 0; i < count; i++)
                _helpers[i].Brain.JoinFight(attacker, rules.Chain);
            _helpers.Clear();
        }

        /// <summary>
        /// This NPC's spawn point AssistanceRadius (Playfields/{id}/Spawns.json), 0 without one, and whether the point
        /// came from the playfield's Districts.json (<see cref="_spawnedFromDistrict"/>). Looked up on first use, once
        /// the spawn system has bound the NPC to its point; the point never changes for this NPC.
        /// </summary>
        int SpawnAssistanceRadius()
        {
            if (_spawnAssistanceRadius is int known)
                return known;

            int radius = 0;
            if (Npc.Playfield?.GetService<HashSpawnSystem>() is HashSpawnSystem spawns
                && spawns.TryGetSpawnPoint(Npc, out HashSpawnPoint point))
            {
                radius = System.Math.Max(0, point.Source.AssistanceRadius);
                _spawnedFromDistrict = point.FromDistrictsFile;
            }

            _spawnAssistanceRadius = radius;
            return radius;
        }

        int? _spawnAssistanceRadius;

        /// <summary>Spawned from Districts.json: its call carries socialAggro.districtDefaultRadius (team request 147).</summary>
        bool _spawnedFromDistrict;

        /// <summary>
        /// MonsterCombatRules.json <see cref="Mobs.NpcFeature.NoFightBack"/>: attackable, but nobody ever goes on its
        /// hate list, so it never fights (a Punching Bag). So is a disabled one (a jammed turret). Pets fight for their owner and are never this.
        /// </summary>
        bool NeverFights => Pet == null && (Npc.HasFeature(Mobs.NpcFeature.NoFightBack) || Npc.IsDisabled);

        /// <summary>Answers a call for help: <paramref name="attacker"/> goes on the hate list with the proximity threat.</summary>
        void JoinFight(Identity attacker, bool chain)
        {
            if (_evading || Npc.IsPacified || NeverFights || Hate.Contains(attacker))
                return;

            AddHate(attacker, NpcAiRules.ProximityHate);
            if (chain)
                CallForHelp(attacker);
        }

        readonly List<NpcCharacter> _nearbyNpcs = new();

        readonly List<(double Distance, NpcBrain Brain)> _helpers = new();

        public void ClearHate()
        {
            Hate.Clear();
            DropFightAggDef();
            _quietCalls.Clear();
            _currentTarget = Identity.None;
            _aggroHoldSeconds = 0;
            _flickeredFromPet = false;
            _approachTarget = Identity.None;
            _engageTarget = Identity.None;
            _lastChanceUtc = default;
            _lastChanceTarget = Identity.None;
            _displaced.Clear();
        }

        public void OnOwnerDied()
        {
            _tree.Disable();
            _leashing = false;
            StopPathing();
            ClearHate();
        }

        public void ScanProximity()
        {
            if (!Npc.Attackable || Npc.Playfield == null || _evading || Npc.IsPacified || NeverFights)
                return;

            bool hostile = NpcAiRules.IsProximityHostile(Npc.Stats.GetOrZero(CharacterStat.BreedHostility));
            bool guard = Npc.MobTemplate?.Has(Mobs.NpcFeature.Guard) == true;
            IReadOnlySet<int>? hated = HatedFamilies();
            bool factionMember = KillFactionRules() != null;
            if (!hostile && !guard && hated == null && !factionMember)
                return;

            // Only this NPC's cell and the cells touching it (wider only for an aggro range longer than a cell). The same
            // range is how far it notices players, defends them as a guard, and spots NPCs it hates.
            var locality = Npc.Playfield.GetRequiredService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>();
            float range = ProximityRange();
            if ((hostile || guard || factionMember) && !Npc.HasFeature(Mobs.NpcFeature.Passive))
            {
                locality.CollectNearby(Npc, range, _nearbyPlayers);
                for (int i = 0; i < _nearbyPlayers.Count; i++)
                    TryProximityAggro(_nearbyPlayers[i]);
                _nearbyPlayers.Clear();
            }

            // A mission dungeon's NPCs are one population: none defends a player against another (a guard-flagged
            // mission mob would turn on the objective) or attacks a family it hates.
            if ((guard || hated != null) && Npc.Playfield is not ZoneEngine_New.Core.Playfield.AcgDungeonPlayfield)
            {
                // Its own list: answering a call for help below collects into _nearbyNpcs.
                locality.CollectNearby(Npc, range, _scanNpcs);
                for (int i = 0; i < _scanNpcs.Count; i++)
                    TryNpcAggro(_scanNpcs[i], range, guard, hated);
                _scanNpcs.Clear();
            }
        }

        /// <summary>
        /// The NPC families this NPC attacks on sight (GameData MonsterCombatRules.json "Hates", by its spawn hash or
        /// its template's); null when none. Looked up once.
        /// </summary>
        IReadOnlySet<int>? HatedFamilies()
        {
            if (_hatedLookedUp)
                return _hated;
            _hatedLookedUp = true;
            if (Pet == null && Npc.Playfield?.GetService<GameData.IGameData>()?.RootPath is string root && root.Length > 0)
            {
                var catalog = Mobs.MonsterCombatRulesCatalog.For(root);
                if (catalog.TryGet(Npc.SpawnHash, out Mobs.MonsterCombatRules rules) && rules.HatedFamilies is { } bySpawn)
                    _hated = bySpawn;
                else if (catalog.TryGet(Npc.MobTemplate?.Hash, out rules))
                    _hated = rules.HatedFamilies;
            }

            return _hated;
        }

        IReadOnlySet<int>? _hated;
        bool _hatedLookedUp;

        /// <summary>
        /// This NPC lets the player pass: they are of a sex it leaves alone, or wear an item it does (GameData
        /// MonsterCombatRules.json "IgnoresSexes" and "IgnoresWearers", each by its spawn hash or its template's). The
        /// lists are looked up once.
        /// </summary>
        bool LetsPass(Player player)
        {
            if (!_ignoredLookedUp)
            {
                _ignoredLookedUp = true;
                if (Pet == null && Npc.Playfield?.GetService<GameData.IGameData>()?.RootPath is string root && root.Length > 0)
                {
                    var catalog = Mobs.MonsterCombatRulesCatalog.For(root);
                    if (catalog.TryGet(Npc.SpawnHash, out Mobs.MonsterCombatRules rules) && rules.IgnoresWearers is { Length: > 0 } bySpawn)
                        _ignoredItems = bySpawn;
                    else if (catalog.TryGet(Npc.MobTemplate?.Hash, out rules) && rules.IgnoresWearers is { Length: > 0 } byTemplate)
                        _ignoredItems = byTemplate;
                    if (catalog.TryGet(Npc.SpawnHash, out rules) && rules.IgnoresSexes is { Length: > 0 } sexesBySpawn)
                        _ignoredSexes = sexesBySpawn;
                    else if (catalog.TryGet(Npc.MobTemplate?.Hash, out rules) && rules.IgnoresSexes is { Length: > 0 } sexesByTemplate)
                        _ignoredSexes = sexesByTemplate;
                }
            }

            if (_ignoredSexes is { } sexes
                && Array.IndexOf(sexes, (Gender)player.Stats.GetOrZero(CharacterStat.Sex, StatDetail.Base)) >= 0)
                return true;

            int[]? items = _ignoredItems;
            if (items == null)
                return false;
            for (int i = 0; i < items.Length; i++)
            {
                if (player.Inventory.IsEquipped(items[i], wieldedOnly: false))
                    return true;
            }

            return false;
        }

        int[]? _ignoredItems;
        Gender[]? _ignoredSexes;
        bool _ignoredLookedUp;

        /// <summary>The NPC this one was fighting started resetting and nobody else is left: reset as well.</summary>
        bool _resetForTargetReset;
        readonly List<NpcCharacter> _scanNpcs = new();

        /// <summary>
        /// Unprovoked aggro on another NPC: a guard on one fighting a player or a player's pet (never on another guard),
        /// and any NPC on one of a family it hates. Same terms as a player: in range, in sight, reachable. Players' pets are never targets.
        /// </summary>
        void TryNpcAggro(NpcCharacter other, float range, bool guard, IReadOnlySet<int>? hated)
        {
            if (ReferenceEquals(other, Npc) || other.IsDead || other.IsEvading || other.PetOwner != null
                || Hate.Contains(other.Identity))
                return;

            // A guard never defends a player against another guard (one of the other faction on sight of them).
            bool defend = guard && other.MobTemplate?.Has(Mobs.NpcFeature.Guard) != true && IsFightingAPlayer(other);
            bool hates = hated != null && hated.Contains(other.Stats.GetOrZero(CharacterStat.NPCFamily));
            if (!defend && !hates)
                return;
            if (!ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(Npc, other) || Npc.GetEdgeDistanceTo(other) > range)
                return;
            if (!Npc.HasLineOfSightTo(other) || !HasChance(other))
                return;

            AddHate(other.Identity, NpcAiRules.ProximityHate);
            CallForHelp(other.Identity);
        }

        /// <summary>The NPC is attacking a player or a player's pet.</summary>
        bool IsFightingAPlayer(NpcCharacter other)
        {
            Identity target = other.FightingTarget;
            if (target.Instance == 0 || Npc.Playfield == null
                || !Npc.Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel))
                return false;
            return dynel is Player { IsDead: false } || dynel is NpcCharacter { PetOwner: Player, IsDead: false };
        }

        /// <summary>
        /// Adds 1 hate when the player is nearby, in line of sight and not already listed, and either BreedHostility &gt; 0
        /// or this NPC is a guard and the player is of the opposing faction (a Clan guard on an Omni, an Omni guard on a
        /// Clan). A guard leaves a player who is pvping alone.
        /// </summary>
        public void TryProximityAggro(Character player)
        {
            if (player == null || !player.IsPlayer || player.IsDead || player is Player { HiddenFromPlayers: true })
                return;
            if (player is Player zoning && zoning.InZoneInGrace(DateTime.UtcNow))
                return;
            // Passive: never starts a fight with a player, whatever its aggressiveness, guard faction or AggroesAllSides.
            // NoFightBack: never fights at all.
            if (!Npc.Attackable || _evading || Npc.IsPacified || NeverFights || Npc.HasFeature(Mobs.NpcFeature.Passive)
                || Npc.HasFeature(Mobs.NpcFeature.NoPlayerCombat))
                return;
            bool hostile = NpcAiRules.IsProximityHostile(Npc.Stats.GetOrZero(CharacterStat.BreedHostility));
            bool guard = Npc.MobTemplate?.Has(Mobs.NpcFeature.Guard) == true;
            // Kill faction (Gameplay.json factions.hostileAt): a monster of a faction attacks a player that faction
            // dislikes ("Disliked by" or worse), whatever its own hostility or Side. Gray still holds it back below.
            bool factionHostile = !hostile && player is Player && FactionDislikes(player);
            if (!hostile && !guard && !factionHostile)
                return;
            if (Hate.Contains(player.Identity))
                return;
            // AggroesAllSides (Rubi-Ka mission humanoids, through their population): a hostile NPC attacks every player,
            // whatever Side its template carries (a Clan or Omni soldier, a Neutral civilian).
            bool sideBlind = (hostile && Npc.HasFeature(Mobs.NpcFeature.AggroesAllSides)) || factionHostile;
            if (!sideBlind)
            {
                int npcSide = Npc.Stats.GetOrZero(CharacterStat.Side);
                int playerSide = player.Stats.GetOrZero(CharacterStat.Side);
                if (!NpcAiRules.SideAllowsProximityAggro(npcSide, playerSide))
                    return;
                // A guard that is not hostile on its own only goes for the opposing faction.
                if (!hostile && !NpcAiRules.IsOpposingFaction(npcSide, playerSide))
                    return;
            }
            if (guard && IsPvping(player))
                return;
            // A sneaker whose Concealment beats this NPC's Perception goes unnoticed.
            if (player.Motor.State == Movement.MovementState.Sneak && !ZoneEngine_New.Core.Helpers.SpecialAttacks.CanSee(Npc, player))
                return;
            // A "gray" NPC (more levels below the player than their Xp.json XPKillRange: its kill is worth no more than
            // 1 XP, and the client shows it gray) never starts a fight; the team level range is wider and does not decide
            // it (team request #187). It still fights back when attacked. An Aggressive NPC starts it anyway.
            if (!Npc.HasFeature(Mobs.NpcFeature.Aggressive)
                && Npc.Playfield?.GetService<GameData.IGameData>() is { } gameData
                && Character.IsGreyFor(player, Npc.Stats.GetOrOne(CharacterStat.Level), gameData))
                return;
            float range = ProximityRange();
            if (Npc.GetEdgeDistanceTo(player) > range)
                return;
            // MonsterCombatRules.json "IgnoresWearers" and "IgnoresSexes": a player wearing one of these items (a clearance
            // card), or of one of these sexes, is let be.
            if (player is Player passer && LetsPass(passer))
                return;
            // Unprovoked aggro needs sight. Once the player is on the hate list, chasing around walls is fine.
            if (!Npc.HasLineOfSightTo(player))
                return;
            if (!HasChance(player))
                return;
            if (!WithinProximityWalk(player, range))
                return;

            // Proximity aggro is the quietest pull: its call for help carries socialAggro.proximityRadiusPercent, and the
            // player's first taunt or damage on this NPC calls again at its own radius from where the NPC then stands.
            AddHate(player.Identity, NpcAiRules.ProximityHate);
            RecordCall(player.Identity, ZoneEngine_New.Core.Configuration.SocialCall.Proximity);
            CallForHelp(player.Identity, ZoneEngine_New.Core.Configuration.SocialCall.Proximity);
        }

        /// <summary>Gameplay.json factions when this NPC belongs to a faction (carries a factions.stats negative); null otherwise.</summary>
        ZoneEngine_New.Core.Configuration.GameplayFactions? KillFactionRules()
        {
            var rules = Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.Factions;
            return rules != null && ZoneEngine_New.Core.Factions.KillFaction.BelongsToFaction(rules, Npc) ? rules : null;
        }

        /// <summary>This NPC's faction dislikes <paramref name="player"/> enough to attack on sight (factions.hostileAt).</summary>
        bool FactionDislikes(Character player)
        {
            var rules = Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.Factions;
            return rules != null && ZoneEngine_New.Core.Factions.KillFaction.IsHostileTo(rules, Npc, player);
        }

        /// <summary>
        /// The player is pvping: PvP flagged (the attacker flag or a tower flag), or fighting or being fought by another
        /// player or a player's pet.
        /// </summary>
        bool IsPvping(Character player)
        {
            if (player is Player flagged && ZoneEngine_New.Core.Helpers.CombatRules.IsPvpEnabled(flagged))
                return true;
            Identity target = player.FightingTarget;
            if (target.Instance != 0 && Npc.Playfield != null
                && Npc.Playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel)
                && dynel is Character { IsDead: false } opponent && IsPlayerSide(opponent))
                return true;
            foreach (Character attacker in player.Attackers)
            {
                if (!attacker.IsDead && IsPlayerSide(attacker))
                    return true;
            }

            return false;
        }

        static bool IsPlayerSide(Character character)
            => character is Player || character is NpcCharacter { PetOwner: Player };

        /// <summary>
        /// This NPC's unprovoked aggro range on its playfield: the indoor or outdoor proximity stat (no metadata counts as
        /// indoor, as elsewhere in the zone engine), scaled by Gameplay.json proximityAggro, and in a mission dungeon by its
        /// population's AggroRangePercent.
        /// </summary>
        float ProximityRange()
        {
            var playfield = Npc.Playfield;
            bool indoor = playfield?.MetaData?.IsIndoor ?? true;
            var rules = playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.ProximityAggro;
            float range = NpcAiRules.ProximityAggroRangeFor(Npc.Stats, indoor, rules);
            return playfield is ZoneEngine_New.Core.Playfield.AcgDungeonPlayfield dungeon ? range * dungeon.AggroRangeScale : range;
        }

        /// <summary>
        /// The walk to <paramref name="player"/> is short enough for unprovoked aggro: at most proximityAggro.maxWalkFactor
        /// times the aggro <paramref name="range"/> (Gameplay.json), measured along the navmesh by the target's shared reach
        /// map. Seeing a player on a bridge overhead is not enough when the way up is far round. True when the walk is not
        /// known (no navmesh, off the mesh) or the check is off.
        /// </summary>
        bool WithinProximityWalk(Character player, float range)
        {
            float factor = Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.ProximityAggro.MaxWalkFactor ?? 0f;
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (factor <= 0f || finder == null)
                return true;

            Vector3 feet = HeightfieldOrSelf(Npc.Position);
            ReachMap map = Npc.Playfield!.GetRequiredService<ReachMaps>().Get(player, finder, HeightfieldOrSelf(player.Position));
            var start = new System.Numerics.Vector3((float)feet.x, (float)feet.y, (float)feet.z);
            return !finder.TryGetWalkDistance(map, start, out float walk)
                || walk <= (range + Npc.GetCollisionRadius() + player.GetCollisionRadius()) * factor;
        }

        /// <summary>This NPC's Gameplay.json leash range on its playfield: indoor or outdoor (no metadata counts as indoor).</summary>
        float LeashRange() => LeashRules().RangeFor(Npc.Playfield?.MetaData?.IsIndoor ?? true);

        ZoneEngine_New.Core.Configuration.GameplayLeash LeashRules()
            => Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.Leash
                ?? ZoneEngine_New.Core.Configuration.GameplayLeash.Default;

        /// <summary>
        /// This NPC has not seen <paramref name="target"/>, a hated enemy, for leash.outOfSightSeconds (Gameplay.json)
        /// and it is further than outOfSightCloseRange: the NPC gives up on it. A route can still lead to a player who
        /// has run round many corners into a far part of a dungeon; without this the NPC followed it all the way. A
        /// sighting, or the enemy coming close, starts the count again. Pets keep to their owner's fight. A rooted or
        /// stunned NPC cannot go looking, so while it is held the count does not run (bug #841: a rooted RK mission boss
        /// out of sight evaded, shed the root and healed); it starts once the NPC can move again.
        /// </summary>
        bool LostFromSight(Character target)
        {
            if (Pet != null || HasStickyAggro || !Hate.Contains(target.Identity))
                return false;
            ZoneEngine_New.Core.Configuration.GameplayLeash rules = LeashRules();
            if (rules.OutOfSightSeconds <= 0f)
                return false;

            DateTime now = DateTime.UtcNow;
            if (Npc.IsRooted || Npc.GetEdgeDistanceTo(target) <= rules.OutOfSightCloseRange || Npc.HasLineOfSightTo(target))
            {
                Hate.MarkSeen(target.Identity, now);
                return false;
            }

            return (now - Hate.LastSeenUtc(target.Identity)).TotalSeconds >= rules.OutOfSightSeconds;
        }

        public bool ShouldLeash()
        {
            TickStallWatch.Stage("brain.leash", Npc.Identity.Instance);
            // A guard assigned to a fixed post returns when its fight ends, even if its last target was already
            // removed from hate. Patrols, wanderers and scripted movement retain their own idle destinations.
            bool guardAwayFromPost = Hate.IsEmpty && HasHome
                && Npc.MobTemplate?.Has(Mobs.NpcFeature.Guard) == true
                && !PatrolEnabled && !WanderEnabled && !ScriptHoldsMovement && !HasArrivedHome();
            // A target whose reach map was too costly to build means this fight cannot be judged: reset now rather
            // than search again (and stop players standing out of reach from farming a stuck mob).
            // StickyAggro: no distance leash while anyone is still hated; once the list is empty it walks home as usual.
            Vector3? anchor = HasStickyAggro && !Hate.IsEmpty ? null : DistanceLeashAnchor();
            SettleDisplaced();
            bool leash = _evading || (_resetForUnreachable && !HoldsFight) || (_resetForTargetReset && Hate.IsEmpty)
                || guardAwayFromPost
                || NpcAiRules.ShouldLeash(Hate, anchor, Npc.Position, LeashRange(),
                    _displaced.Count == 0 && !HoldsFight ? _isEngageable : _keepsFromReset);
            _resetForUnreachable = false;
            _resetForTargetReset = false;
            if (leash)
                BeginEvade();
            _leashing = leash;
            return leash;
        }

        /// <summary>
        /// Where this think's distance leash measures from. A scripted march or a patrol leashes from the point it is
        /// walking to (<see cref="LeashAnchor"/>), but that point may lie past the leash range from where the walk
        /// starts, and a reset puts the NPC back at <see cref="Home"/> rather than on its route. So: with nobody to
        /// fight, the walk is no leash at all; in a fight, the nearer of the walk point and home counts. Measuring from
        /// the walk point alone reset an NPC every think at its spawn, so it never walked on and healed off any damage
        /// before it fought back.
        /// </summary>
        Vector3? DistanceLeashAnchor()
        {
            Vector3? walk = _scriptedAnchor ?? (PatrolEnabled ? PatrolAnchor : null);
            if (walk is null)
                return Home;
            if (Hate.IsEmpty)
                return null;
            if (Home is not Vector3 home)
                return walk;

            return Vector3.Abs(Npc.Position - home) < Vector3.Abs(Npc.Position - walk) ? home : walk;
        }

        /// <summary>
        /// Commits to the leash. Clearing hate here, not on arrival, stops the leash condition flipping back
        /// to combat on the way home; healing and stripping what others cast on it means nothing done to the
        /// NPC before or during the return sticks, so running it home cannot be used to whittle it down.
        /// Buffs the NPC or its own items put on itself stay.
        /// </summary>
        /// <summary>
        /// Resets this NPC as a leash does, without waiting for the leash to decide it: it heals, sheds what others
        /// cast on it and walks home (a charm that ended with nobody left to fight).
        /// </summary>
        internal void Evade()
        {
            BeginEvade();
            _leashing = true;
        }

        void BeginEvade()
        {
            if (_evading)
                return;

            _evading = true;
            ClearHate();
            StopFighting();
            StopPathing();
            Nanos.NanoRuntime.StripForeignBuffs(Npc);
            Npc.OnReset();
        }

        public bool HasNearbyHate()
        {
            TickStallWatch.Stage("brain.hate", Npc.Identity.Instance);
            return NpcAiRules.TryHighestNearby(Hate, _isEngageable, out _, out _);
        }

        public bool TrySelectHighestThreat()
        {
            TickStallWatch.Stage("brain.select", Npc.Identity.Instance);
            ZoneEngine_New.Core.Configuration.GameplaySettings? settings
                = Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>();
            ZoneEngine_New.Core.Configuration.GameplayThreat? threat = Pet == null ? settings?.Threat : null;

            // Rooted, or a body that cannot move (NoMove): only those it can hit from where it stands count while there
            // are any (Gameplay.json threat.immobileFightsInReach). With nobody in reach it keeps the plain choice.
            Func<Identity, bool> candidate = _isEngageable;
            Identity identity;
            float top;
            if (threat is { ImmobileFightsInReach: true } && (Npc.IsImmobile || Npc.IsRooted)
                && NpcAiRules.TryHighestNearby(Hate, _isInReach, out identity, out top))
                candidate = _isInReach;
            else if (!NpcAiRules.TryHighestNearby(Hate, _isEngageable, out identity, out top))
            {
                _currentTarget = Identity.None;
                return false;
            }

            bool boss = threat != null && Npc.HasFeature(Mobs.NpcFeature.Boss);

            // A nearly dead player in a boss's reach holds its aggro on every think until healed (threat.bossLowHealthPercent).
            if (boss && TryLowHealthLock(threat!.BossLowHealthPercent, out Identity locked))
            {
                _currentTarget = locked;
                _aggroHoldSeconds = settings!.AggroIntervalSeconds;
                return true;
            }

            // Aggro is decided on its own interval (Gameplay.json aggroIntervalSeconds): until the next decision the NPC
            // stays on a target that is still on its hate list and in reach, whoever has passed it since.
            if (_aggroHoldSeconds > 0 && _currentTarget.Instance != 0
                && Hate.Contains(_currentTarget) && candidate(_currentTarget))
                return true;

            _aggroHoldSeconds = settings?.AggroIntervalSeconds ?? 0;
            if (boss && TrySittingFlicker(threat!.BossSittingAggroPercent, out Identity sitter))
            {
                _currentTarget = sitter;
                return true;
            }

            _currentTarget = PetOwnerAggro(BreakThreatTie(identity, top, candidate), top, settings?.Pets, candidate);
            return true;
        }

        /// <summary>
        /// The player on the hate list below <paramref name="percent"/> of MaxHealth that this NPC can hit now (attack
        /// range and line of sight); the highest threat of several. False with none, or <paramref name="percent"/> 0.
        /// </summary>
        bool TryLowHealthLock(float percent, out Identity locked)
        {
            locked = Identity.None;
            if (percent <= 0)
                return false;

            float best = float.MinValue;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (entry.Threat <= best || Resolve(entry.Identity) is not Player player || player.IsDead)
                    continue;
                long max = Math.Max(1, player.Stats.GetOrZero(CharacterStat.MaxHealth));
                long health = Math.Max(0, player.Stats.GetOrZero(CharacterStat.Health));
                if (health * 100 >= percent * max || !_isInReach(entry.Identity))
                    continue;

                locked = entry.Identity;
                best = entry.Threat;
            }

            return locked.Instance != 0;
        }

        /// <summary>
        /// The boss sitting flicker (threat.bossSittingAggroPercent): with a player on the hate list sitting where the
        /// boss can hit them now, one roll per aggro decision turns the boss on them (the highest threat of several)
        /// until the next decision. No sitter, no roll.
        /// </summary>
        bool TrySittingFlicker(double percent, out Identity sitter)
        {
            sitter = Identity.None;
            if (percent <= 0)
                return false;

            float best = float.MinValue;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (entry.Threat <= best || Resolve(entry.Identity) is not Player player || player.IsDead
                    || player.Stats.GetOrZero(CharacterStat.CurrentMovementMode) != (int)MovementState.Sit
                    || !_isInReach(entry.Identity))
                    continue;

                sitter = entry.Identity;
                best = entry.Threat;
            }

            return sitter.Instance != 0 && AggroRandom.NextDouble() * 100 < percent;
        }

        /// <summary>Engageable, and this NPC can hit it from where it stands now (attack range and line of sight).</summary>
        bool IsInReach(Identity identity)
            => _isEngageable(identity) && Resolve(identity) is Character target && CanAttackNow(target);

        /// <summary>The in-reach test, created once like <see cref="_isEngageable"/>.</summary>
        readonly Func<Identity, bool> _isInReach;

        /// <summary>Seconds until this NPC next decides who to attack; at or below 0 the next selection decides.</summary>
        double _aggroHoldSeconds;

        /// <summary>Rolls the pet/owner aggro flicker. Replaced in tests for a fixed roll.</summary>
        internal Random AggroRandom { get; set; } = Random.Shared;

        /// <summary>
        /// The pet flicker (Gameplay.json pets.ownerAggroChance): when the top threat is a player's pet, each aggro
        /// decision rolls whether the NPC attacks the pet or the next highest threat in reach (the owner, or whoever
        /// else has passed them). The chance falls with the pet's Aggressiveness and is cut beyond
        /// pets.ownerAggroFarRange. The NPC only switches to one it can see; failing that it stays on its current one
        /// of the two. With no player's pet on top there is no flicker: plain threat order.
        /// </summary>
        Identity PetOwnerAggro(Identity top, float topThreat, ZoneEngine_New.Core.Configuration.GameplayPets? rules, Func<Identity, bool> candidate)
        {
            if (rules?.OwnerAggroChance is not { } chance
                || Resolve(top) is not NpcCharacter { PetOwner: Player owner } pet
                || !TryNextBelowPet(pet.Identity, owner.Identity, candidate, out Character? second))
            {
                _flickeredFromPet = false;
                return top;
            }

            // On the second by the last flicker: how long the NPC stays is their own threat against the pet's
            // (pets.ownerAggroStayPercent). One who has done nothing loses it after this one decision; one who has
            // nuked up to the pet's threat keeps it. No new flicker roll on the way back.
            if (_flickeredFromPet && _currentTarget == second.Identity)
            {
                double ratio = topThreat > 0f ? Math.Clamp(Hate.ThreatOf(second.Identity) / topThreat, 0f, 1f) : 0;
                if (AggroRandom.NextDouble() * 100 < ratio * rules.OwnerAggroStayPercent)
                    return second.Identity;
                _flickeredFromPet = false;
                return top;
            }

            double percent = chance.PercentFor(pet.Stats.GetOrZero(CharacterStat.Aggressiveness));
            if (Npc.Distance3D(second) > rules.OwnerAggroFarRange)
                percent *= rules.OwnerAggroFarChancePercent / 100.0;
            Character wanted = AggroRandom.NextDouble() * 100 < percent ? second : pet;
            if (wanted.Identity == _currentTarget || Npc.HasLineOfSightTo(wanted))
            {
                _flickeredFromPet = ReferenceEquals(wanted, second);
                return wanted.Identity;
            }

            _flickeredFromPet = _currentTarget == second.Identity;
            return _flickeredFromPet ? second.Identity : top;
        }

        /// <summary>
        /// The highest threat below the pet that this NPC could fight: the one a pet flicker turns it on. The pet's
        /// owner wins a tie (both on only the proximity minimum).
        /// </summary>
        bool TryNextBelowPet(Identity pet, Identity owner, Func<Identity, bool> candidate,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Character? second)
        {
            second = null;
            float best = float.MinValue;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (entry.Identity == pet || entry.Threat < best
                    || (entry.Threat == best && entry.Identity != owner)
                    || !candidate(entry.Identity) || Resolve(entry.Identity) is not Character enemy)
                    continue;

                second = enemy;
                best = entry.Threat;
            }

            return second != null;
        }

        /// <summary>The current target came from a pet flicker roll, not from threat; see <see cref="PetOwnerAggro"/>.</summary>
        bool _flickeredFromPet;

        /// <summary>
        /// Several enemies on the same top threat (a pack that only has proximity hate on everyone) are not an even
        /// choice: one the NPC can hit now beats one it has to walk to, the one it is already fighting beats a
        /// switch, and otherwise the nearest wins. Picking by hate-list order sent a scout running back and forth at a
        /// guard on a raised deck it could never reach while others stood inside it.
        /// </summary>
        Identity BreakThreatTie(Identity first, float top, Func<Identity, bool> candidate)
        {
            Identity best = first;
            int bestRank = int.MaxValue;
            double bestDistance = double.MaxValue;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (entry.Threat < top || !candidate(entry.Identity) || Resolve(entry.Identity) is not Character enemy)
                    continue;

                int rank = CanAttackNow(enemy) ? 0 : entry.Identity == _currentTarget ? 1 : 2;
                double distance = Npc.GetEdgeDistanceTo(enemy);
                if (rank < bestRank || (rank == bestRank && distance < bestDistance))
                {
                    best = entry.Identity;
                    bestRank = rank;
                    bestDistance = distance;
                }
            }

            return best;
        }

        public Character? ResolveCurrentTarget() => Resolve(_currentTarget);

        // The bearing this NPC approaches its target from, fixed when the target is taken so the approach point does
        // not swing round as the NPC closes in (NpcSpread).
        Identity _approachTarget = Identity.None;
        double _approachAngle;

        // Set once the NPC is close enough to make the final step straight at the target; kept for that target, so
        // the destination does not flip between the spread point and the target as the distance wobbles.
        bool _approachDirect;

        /// <summary>
        /// Where to walk to fight <paramref name="target"/>: inside the shortest weapon's reach, fanned across an arc
        /// by this NPC's identity so a pack does not stack on the target (best effort; see <see cref="NpcSpread"/>).
        /// Pets keep their own formation.
        /// </summary>
        public Vector3 ApproachPoint(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            // Where the target stands, or comes down from a jump: an approach point at the top of a hop is off the
            // mesh and would send the whole pack straight at the target for the rest of the fight.
            Vector3 feet = target.Motor.ChaseFeet();
            if (Pet != null)
                return feet;

            if (_approachTarget != target.Identity)
            {
                _approachTarget = target.Identity;
                _approachAngle = NpcSpread.Bearing(feet, Npc.Position);
                _approachDirect = false;
            }

            if (_approachDirect)
                return feet;

            double shortest = double.MaxValue;
            foreach (CharacterWeapon? weapon in Npc.Weapons.Values)
            {
                if (weapon != null)
                    shortest = Math.Min(shortest, weapon.GetAttackRange());
            }

            if (shortest == double.MaxValue)
                shortest = CharacterWeapon.DefaultMeleeAttackRange;
            double reach = Npc.GetCollisionRadius() + target.GetCollisionRadius()
                + (Math.Min(shortest, NpcSpread.ApproachReachCap) * NpcSpread.ApproachReachFactor);
            Vector3 point = NpcSpread.ApproachPoint(Npc, feet, _approachAngle, reach);

            // The spread point beside a target in a corner or at a ledge can fall in the wall or off the edge. No route
            // ends there (EndOffMesh), and the route's straight-line fallback ran the NPC into the wall and off the
            // drop; close in on the target itself instead, which the reach check already found a path to.
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder != null
                && !finder.IsDestinationOnMesh(new System.Numerics.Vector3((float)point.x, (float)point.y, (float)point.z)))
            {
                _approachDirect = true;
                return feet;
            }

            // Only called while out of reach. A spread point this close to the NPC is a step the planner treats as
            // "already there" (PathEndsUnderNpc) and never walks, leaving the NPC a few decimetres short of its swing
            // for ever (a 2 m scout weapon at 2.3 m edge distance). Close in on the target itself instead.
            double dx = point.x - Npc.Position.x;
            double dz = point.z - Npc.Position.z;
            double minStep = NpcAiRules.PathEndGiveUpMeters * 2.0;
            // Close to the spread point, or already inside the ring it sits on: walking to it would only step
            // sideways or back out. Close in on the target itself from here on.
            double tx = feet.x - Npc.Position.x;
            double tz = feet.z - Npc.Position.z;
            if ((dx * dx) + (dz * dz) < minStep * minStep || (tx * tx) + (tz * tz) <= reach * reach)
            {
                _approachDirect = true;
                return feet;
            }

            return point;
        }

        public bool HasArrivedHome()
            => !HasHome || NpcAiRules.IsNearby(Npc.Position, Home, NpcAiRules.ArriveHomeMeters);

        public bool HasChance(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (CanAttackNow(target))
                return true;
            // No LOS is fine while the chase path still has travel left. That path is the chase of the current
            // target, so it says nothing about anyone else on the hate list.
            // Give up only with no path, or already on the last point.
            if (target.Identity == _currentTarget && HasUnfinishedPath())
                return true;
            if (CanPathTo(target))
                return true;
            // StickyAggro on a body that cannot move: an enemy hiding out of its sight is still in the fight (it waits for
            // them). One in sight but out of every weapon's reach is not: that is someone fighting it from safety, and
            // while anyone hated does that, a hider does not hold the NPC either (one hides, another shoots, and the
            // NPC never resets).
            // HoldsFight needs none of this: its fight holds anyway (KeepsFromReset), and it goes for whoever it can reach.
            return HasStickyAggro && !HoldsFight && Npc.IsImmobile && !Npc.HasLineOfSightTo(target) && !FoughtFromSafety();
        }

        /// <summary>
        /// Some enemy on the hate list stands in this NPC's sight but out of every weapon's reach. Worked out once per
        /// think: every hidden enemy's engage check asks it.
        /// </summary>
        bool FoughtFromSafety()
        {
            if (_fromSafetySerial == _thinkSerial)
                return _fromSafety;

            bool found = false;
            foreach (HateEntry entry in Hate.Entries)
            {
                if (Resolve(entry.Identity) is Character enemy && !IsInAttackRange(enemy) && Npc.HasLineOfSightTo(enemy))
                {
                    found = true;
                    break;
                }
            }

            _fromSafetySerial = _thinkSerial;
            _fromSafety = found;
            return found;
        }

        long _fromSafetySerial = -1;
        bool _fromSafety;

        /// <summary>
        /// MonsterCombatRules.json <see cref="Mobs.NpcFeature.StickyAggro"/>: losing sight of a hated enemy, or distance,
        /// never ends the fight. Pets keep to their owner's fight.
        /// </summary>
        bool HasStickyAggro => HoldsFight || (Pet == null && Npc.HasFeature(Mobs.NpcFeature.StickyAggro));

        /// <summary>
        /// MonsterCombatRules.json <see cref="Mobs.NpcFeature.HoldsFight"/>: a hated player who is alive on the playfield
        /// keeps it from resetting, wherever they are.
        /// </summary>
        bool HoldsFight => Pet == null && Npc.HasFeature(Mobs.NpcFeature.HoldsFight);

        /// <summary>A <see cref="Mobs.NpcFeature.HoldsFight"/> NPC with its fight still on: it does not heal by itself.</summary>
        internal bool IsHoldingFight => !_evading && !Hate.IsEmpty && HoldsFight;

        public bool HasChanceWithGrace(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (HasChance(target))
            {
                _lastChanceUtc = DateTime.UtcNow;
                _lastChanceTarget = target.Identity;
                return true;
            }

            // The grace covers a brief loss of the target that last had a chance (a corner, a replan). It used to be
            // shared by the whole hate list, so an adjacent enemy kept refreshing it and an unreachable top-threat
            // target stayed "engageable" for ever: the NPC stood still out of reach while being beaten on.
            return target.Identity == _lastChanceTarget
                && NpcAiRules.IsWithinNoChanceGrace(_lastChanceUtc, DateTime.UtcNow);
        }

        public bool HasUnfinishedPath()
        {
            if (!Npc.Motor.HasPath)
                return false;

            MsgVector3[] remaining = Npc.Motor.CopyRemainingWaypoints();
            if (remaining.Length == 0)
                return false;

            MsgVector3 last = remaining[remaining.Length - 1];
            return !PathEndsUnderNpc(
                new System.Numerics.Vector3((float)Npc.Position.x, (float)Npc.Position.y, (float)Npc.Position.z),
                new System.Numerics.Vector3(last.X, last.Y, last.Z));
        }

        /// <summary>A factor in [1 - jitter, 1 + jitter], mean 1.</summary>
        static double Jitter() => 1.0 + ReachCacheJitter * (2.0 * Random.Shared.NextDouble() - 1.0);

        public bool CanPathTo(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            // An immobile NPC only ever has the targets it can hit from where it stands (HasChance: CanAttackNow).
            if (Npc.IsImmobile)
                return false;
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder == null)
                return true;

            DateTime now = DateTime.UtcNow;
            // A jumping target is judged where it comes down: the top of each hop is off the mesh, and a whole train
            // found its kiter unreachable at every jump and stalled together.
            Vector3 targetFeet = target.Motor.ChaseFeet();
            Vector3 cachedEnd = HeightfieldOrSelf(targetFeet);
            bool attempting = _dropTarget == target.Identity;
            if (!attempting
                && _reachCacheId == target.Identity
                && (now - _reachCacheUtc).TotalSeconds < _reachCacheSeconds
                && Vector3.Abs(cachedEnd - _reachCachePos) < _reachCacheMeters)
            {
                PathDiag.CacheHit(PathDiag.Reach);
                return _reachCacheResult;
            }

            Vector3 startPos = HeightfieldOrSelf(Npc.Position);
            Vector3 endPos = cachedEnd;
            var start = new System.Numerics.Vector3((float)startPos.x, (float)startPos.y, (float)startPos.z);
            var end = new System.Numerics.Vector3((float)endPos.x, (float)endPos.y, (float)endPos.z);

            // One shared map per target answers every NPC asking about it (no per-NPC search). Off-mesh starts stay
            // movable so holes and future off-mesh links are not a wall. A route that ends under the NPC is not a
            // chase chance once the target is also out of attack range: they cannot get closer. In-range fight-back
            // is decided by HasChance before this runs.
            ReachMap map = Npc.Playfield!.GetRequiredService<ReachMaps>().Get(target, finder, endPos);
            ReachAnswer answer = finder.Reaches(map, start);
            if (answer == ReachAnswer.Reachable && map.Kind == ReachMapKind.Flooded && PathEndsUnderNpc(start, map.EndPoint))
                answer = ReachAnswer.Unreachable;
            // Walking there is not enough: from the closest point the route gets to, some weapon must reach the
            // target. A guard posted on a deck 3 m above the plaza is "reachable" to the foot of the deck, where a
            // 2 m weapon never connects, and the NPC would run about beneath it for ever.
            if (answer == ReachAnswer.Reachable && map.Kind == ReachMapKind.Flooded && !CanHitFrom(map.EndPoint, target, targetFeet))
                answer = ReachAnswer.Unreachable;
            if (answer == ReachAnswer.TooLarge && (Hate.Contains(target.Identity) || Npc.FightingTarget == target.Identity))
                _resetForUnreachable = true;
            bool reachable = answer == ReachAnswer.Reachable;

            // No route, but the target is below: an island the bake could not link. Run straight at it off the edge once,
            // and judge by what the body does: it lands somewhere that reaches (chase on from there), keeps sliding
            // (carry on), or stalls (give up, and do not try this target again for a while).
            if (attempting)
            {
                if (reachable)
                    EndDropAttempt();
                else if (DropAttemptProgresses(now))
                    reachable = true;
                else
                    FailDropAttempt(now);
            }
            else if (!reachable && CanStartDropAttempt(target, start, end, answer, finder, now))
            {
                BeginDropAttempt(target, now);
                reachable = true;
            }

            _reachCacheId = target.Identity;
            _reachCacheStart = new Vector3(startPos.x, startPos.y, startPos.z);
            _reachCachePos = new Vector3(endPos.x, endPos.y, endPos.z);
            _reachCacheUtc = now;
            _reachCacheResult = reachable;
            _reachCacheSeconds = NpcFollowTarget.PathReplanSeconds * Jitter();
            _reachCacheMeters = (float)(NpcFollowTarget.MinAnnounceDeltaMeters * Jitter());
            return reachable;
        }

        /// <summary>Standing at <paramref name="at"/>, some weapon of this NPC would reach <paramref name="target"/> (edge to edge, 3D).</summary>
        /// <summary>
        /// Whether an unreachable <paramref name="target"/> is worth one direct drop: the NPC stands on the mesh, the
        /// target is engaged, at least <see cref="NpcAiRules.DropAttemptMinDescentMeters"/> lower, in the NPC's line of
        /// sight and within its leash range, and no attempt at it failed lately. A target the flood could not judge at
        /// all, or whose map was too large, is not a drop case.
        /// </summary>
        bool CanStartDropAttempt(Character target, System.Numerics.Vector3 start, System.Numerics.Vector3 end, ReachAnswer answer, NavMeshPathfinder finder, DateTime now)
        {
            if (answer != ReachAnswer.Unreachable || Npc.IsRooted)
                return false;
            if (!Hate.Contains(target.Identity) && Npc.FightingTarget != target.Identity)
                return false;
            if (_dropDeniedUntilUtc.TryGetValue(target.Identity, out DateTime until) && now < until)
                return false;
            if (start.Y - end.Y < NpcAiRules.DropAttemptMinDescentMeters)
                return false;
            if (Npc.GetEdgeDistanceTo(target) > LeashRange() || !Npc.HasLineOfSightTo(target))
                return false;
            return finder.TrySnap(start, out _);
        }

        void BeginDropAttempt(Character target, DateTime now)
        {
            _dropTarget = target.Identity;
            _dropStartedUtc = now;
            DropProgressUtc = now;
            _dropProgressPos = new Vector3(Npc.Position.x, Npc.Position.y, Npc.Position.z);
            // Whatever the body was walking is replaced by the straight line on the next PathTo.
            StopPathing();
        }

        /// <summary>
        /// True while the attempt is still worth continuing: the body keeps moving (across the ledge to its edge, then
        /// down) and it has not run too long.
        /// </summary>
        bool DropAttemptProgresses(DateTime now)
        {
            if ((now - _dropStartedUtc).TotalSeconds > NpcAiRules.DropAttemptMaxSeconds)
                return false;
            if (Vector3.Abs(Npc.Position - _dropProgressPos) >= NpcAiRules.DropAttemptProgressMeters)
            {
                _dropProgressPos = new Vector3(Npc.Position.x, Npc.Position.y, Npc.Position.z);
                DropProgressUtc = now;
            }

            return (now - DropProgressUtc).TotalSeconds < NpcAiRules.DropAttemptStallSeconds;
        }

        /// <summary>The body landed somewhere the target is reachable from: back to navmesh routes from the next PathTo.</summary>
        void EndDropAttempt()
        {
            ClearDropAttempt();
            StopPathing();
        }

        void FailDropAttempt(DateTime now)
        {
            if (_dropDeniedUntilUtc.Count >= 16)
                _dropDeniedUntilUtc.Clear();
            _dropDeniedUntilUtc[_dropTarget] = now.AddSeconds(NpcAiRules.DropAttemptCooldownSeconds);
            ClearDropAttempt();
        }

        void ClearDropAttempt()
        {
            _dropTarget = Identity.None;
        }

        /// <summary>Standing at <paramref name="at"/>, some weapon would reach <paramref name="target"/> once it stands at <paramref name="targetFeet"/>.</summary>
        bool CanHitFrom(System.Numerics.Vector3 at, Character target, Vector3 targetFeet)
        {
            double longest = 0;
            foreach (CharacterWeapon? weapon in Npc.Weapons.Values)
            {
                if (weapon != null)
                    longest = Math.Max(longest, weapon.GetAttackRange());
            }

            if (longest <= 0)
                longest = CharacterWeapon.DefaultMeleeAttackRange;

            double dx = targetFeet.x - at.X;
            double dy = targetFeet.y - at.Y;
            double dz = targetFeet.z - at.Z;
            double edge = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) - Npc.GetCollisionRadius() - target.GetCollisionRadius();
            if (edge > longest)
                return false;

            // In range is not enough either: a swing needs sight (CanAttackNow). Below the rim of a raised deck the
            // NPC is close enough but never sees the guard on it, and stood there for ever, neither hitting nor
            // giving up. Same eye height as Dynel.HasLineOfSightTo.
            WorldSimulation.PlayfieldWorldSimulation? world = Npc.Playfield?.WorldAccess.Instance;
            if (world == null)
                return true;
            const float eye = Movement.MovementConfig.LineOfSightEyeHeight;
            return world.HasLineOfSight(at.X, at.Y + eye, at.Z,
                (float)targetFeet.x, (float)targetFeet.y + eye, (float)targetFeet.z);
        }

        public bool IsInAttackRange(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            // Match the swing check: a weapon only swings inside its own range, so stopping the
            // chase inside a longer range leaves a short-reach NPC standing out of reach.
            double edge = Npc.GetEdgeDistanceTo(target);
            bool armed = false;
            foreach (CharacterWeapon? weapon in Npc.Weapons.Values)
            {
                if (weapon == null)
                    continue;
                armed = true;
                if (edge <= weapon.GetAttackRange())
                    return true;
            }

            return !armed && edge <= CharacterWeapon.DefaultMeleeAttackRange;
        }

        public bool CanAttackNow(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            return IsInAttackRange(target) && Npc.HasLineOfSightTo(target);
        }

        /// <summary>Base time an NPC holds and fires before each step closer.</summary>
        public const double AdvanceDelaySeconds = 4.0;

        /// <summary>Per-NPC spread of <see cref="AdvanceDelaySeconds"/> (from its identity), so a pack does not step in together.</summary>
        public const double AdvanceDelayJitterSeconds = 3.0;

        /// <summary>Longest a step closer lasts before the NPC holds and fires again while something still reaches.</summary>
        public const double AdvanceStepSeconds = 3.0;

        /// <summary>
        /// The farthest an NPC settles from its target (edge to edge), whatever its weapons' reach: even a rifle mob
        /// closes to this. Its shortest weapon's reach when that is less. NPCs want to fight up close, within 5 m.
        /// </summary>
        public const double MaxFightDistanceMeters = 5.0;

        // When the current target came into reach of a weapon this time (the hold/step cycle runs from there).
        Identity _engageTarget = Identity.None;
        DateTime _engageSinceUtc;

        /// <summary>The target left every weapon's reach: the next time it is in reach starts with a hold.</summary>
        public void ResetFightDistance() => _engageTarget = Identity.None;

        /// <summary>
        /// The chase may stop here. The NPC settles within its shortest weapon's reach, and never farther than
        /// <see cref="MaxFightDistanceMeters"/>. Getting there alternates: hold and fire for
        /// <see cref="AdvanceDelaySeconds"/> (plus its own jitter), then step closer for at most
        /// <see cref="AdvanceStepSeconds"/>, and repeat. A target that backs off to stay in reach of a long weapon
        /// therefore keeps getting shot instead of keeping the NPC running (ranged weapons do not fire on the move);
        /// only a target out of every weapon's reach gets an uninterrupted chase. An NPC that cannot walk, or has no
        /// route closer, holds where it is.
        /// </summary>
        public bool HoldsFightDistance(Character target)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (Pet != null || Npc.IsImmobile || Npc.IsRooted)
                return true;

            double shortest = double.MaxValue;
            foreach (CharacterWeapon? weapon in Npc.Weapons.Values)
            {
                if (weapon != null)
                    shortest = Math.Min(shortest, weapon.GetAttackRange());
            }

            double settle = Math.Min(shortest == double.MaxValue ? CharacterWeapon.DefaultMeleeAttackRange : shortest, MaxFightDistanceMeters);
            if (Npc.GetEdgeDistanceTo(target) <= settle)
                return true;

            DateTime now = DateTime.UtcNow;
            if (_engageTarget != target.Identity)
            {
                _engageTarget = target.Identity;
                _engageSinceUtc = now;
            }

            double hold = AdvanceDelaySeconds + ((NpcSpread.Unit(Npc) - 0.5) * AdvanceDelayJitterSeconds);
            double phase = (now - _engageSinceUtc).TotalSeconds % (hold + AdvanceStepSeconds);
            if (phase < hold)
                return true;

            return !CanPathTo(target);
        }

        /// <summary>
        /// Keeps a segment of <see cref="NpcFollowTarget.PathLookaheadSeconds"/> of travel ahead of the NPC
        /// along the route to <paramref name="destination"/>. A running segment is replaced once
        /// <see cref="NpcFollowTarget.PathReplanSeconds"/> of it has been travelled, so its end is never reached
        /// mid-route. The last segment, which ends at the destination, is only replaced when the destination
        /// moves. An NPC that stops making progress for
        /// <see cref="NpcFollowTarget.PathStuckWarpSeconds"/> is warped one replan interval along its path.
        /// </summary>
        public void PathTo(Vector3 destination) => PathTo(destination, null);

        /// <summary>
        /// <see cref="PathTo(Vector3)"/> for a destination that keeps moving (a pet following its owner): a path
        /// that already heads there is only replaced once the destination drifts <paramref name="replanDeltaMeters"/>
        /// from it, or its end is nearly reached, so the NPC neither re-announces its path constantly nor brakes
        /// at an end that is already stale.
        /// </summary>
        public void PathTo(Vector3 destination, float? replanDeltaMeters)
        {
            _replanDeltaMeters = replanDeltaMeters ?? NpcFollowTarget.MinAnnounceDeltaMeters;
            // Rooted, or a body that cannot move at all: settle where it stands; the stuck clock restarts once a root
            // is gone.
            if (Npc.IsRooted || Npc.IsImmobile)
            {
                StopPathing();
                return;
            }

            destination = HeightfieldOrSelf(destination);
            DateTime now = DateTime.UtcNow;
            bool active = Npc.Motor.HasPath;
            // The motor drops a segment the body stopped on (wall, arrive-halt) short of its end. Replanning
            // that from scratch every tick re-announces it every tick and never lets the stuck clock run.
            // A segment that ends within give-up reach of the NPC counts as reached even if the body never moved
            // (a step it cannot climb drops the path at once). Planning again from the same spot is the same attempt:
            // it waits the replan interval and keeps the stuck clock, rather than re-announcing the identical path
            // every think forever.
            bool continuing = active
                || (_followAnnounced && (!HasReachedSegmentEnd() || IsAtSegmentStart()));
            if (continuing)
            {
                if (IsStuck(now))
                {
                    // A drop attempt that stopped moving is over; it is never warped along its line, which would
                    // teleport the NPC down to the target.
                    if (DropAttemptActive)
                    {
                        FailDropAttempt(now);
                        StopPathing();
                        return;
                    }

                    // Warping ahead did not help: the body cannot follow this route (e.g. navmesh over
                    // collision it cannot climb). Evade rather than stand there taking hits; if it is
                    // the walk home that is stuck, give up on walking and let the caller snap home.
                    if (_stuckWarps >= NpcAiRules.MaxStuckWarps)
                    {
                        // A scripted walk that cannot go on reports Stuck to its program; nothing to evade from.
                        if (_scriptedDestination is not null)
                        {
                            _stuckWarps = 0;
                            _scriptedDestination = null;
                            _scriptedVia = null;
                            _scriptedResult = ScriptMoveResult.Stuck;
                            StopPathing();
                            return;
                        }

                        // A stroll that cannot go on is just given up; nothing is wrong enough to evade.
                        if (_wanderDestination is not null)
                        {
                            _stuckWarps = 0;
                            EndStroll(now);
                            return;
                        }

                        // A pet that cannot walk on rejoins its owner (a player's pet) rather than evading.
                        if (Pet != null)
                        {
                            Pet.WarpRequested = true;
                            StopPathing();
                            _stuckWarps = 0;
                            return;
                        }

                        if (_returningHome)
                        {
                            _returnFailed = true;
                            StopPathing();
                        }
                        else if (IsHoldingFight)
                        {
                            // HoldsFight: stuck is no reason to reset; it stands and fights who it can reach.
                            StopPathing();
                            _stuckWarps = 0;
                        }
                        else
                        {
                            BeginEvade();
                        }

                        return;
                    }

                    WarpAlongPath(now);
                    _stuckWarps++;
                    active = false;
                }
                else if (active && !ShouldReplan(destination))
                    return;
                else if (!active && (now - _segmentPlannedUtc).TotalSeconds < NpcFollowTarget.PathReplanSeconds)
                    return;
            }

            PlanRoute(destination);
            Vector3 start = Npc.Position;
            Vector3 routeEnd = _routeScratch[_routeScratch.Count - 1];
            if (PathEndsUnderNpc(
                new System.Numerics.Vector3((float)start.x, (float)start.y, (float)start.z),
                new System.Numerics.Vector3((float)routeEnd.x, (float)routeEnd.y, (float)routeEnd.z)))
            {
                _lastPlanRouteless = true;
                return;
            }

            _lastPlanRouteless = false;

            // A direct scripted leg is one straight line with nothing to re-plan around: the whole leg goes out as one
            // segment (observers get the destination itself), not a lookahead's worth re-sent as the NPC walks.
            bool truncated;
            if (ScriptMovesDirect || DropAttemptActive)
            {
                _pathScratch.Clear();
                _pathScratch.AddRange(_routeScratch);
                truncated = false;
            }
            else
                truncated = TruncateByDistance(_routeScratch, SegmentLookaheadMeters(), _pathScratch);
            if (active)
                Npc.Motor.ReplacePath(_pathScratch);
            else
                Npc.Motor.SetPath(_pathScratch);
            if (!Npc.Motor.HasPath)
                return;

            // The chained leg's route now runs through the old end; later replans start from the body.
            _scriptedVia = null;
            if (!continuing)
                ResetProgress(now);
            Vector3 segmentEnd = _pathScratch[_pathScratch.Count - 1];
            _segmentEnd = new Vector3(segmentEnd.x, segmentEnd.y, segmentEnd.z);
            _segmentStart = new Vector3(start.x, start.y, start.z);
            _segmentPlannedUtc = now;
            _segmentDestination = new Vector3(destination.x, destination.y, destination.z);
            _segmentReachesDestination = !truncated;
            NpcFollowTarget.AnnounceCoordinatePath(Npc, start, _pathScratch);
            _followAnnounced = true;
        }

        /// <summary>Clears motor path and settles observers with a FollowTarget stop.</summary>
        public void StopPathing()
        {
            bool had = Npc.Motor.HasPath || _followAnnounced;
            Npc.Motor.ClearPath();
            if (!had)
                return;

            NpcFollowTarget.AnnounceStop(Npc, Npc.Position);
            _followAnnounced = false;
            ProgressSinceUtc = default;
        }

        /// <summary>
        /// Copies the leading <paramref name="meters"/> of <paramref name="path"/> (flat XZ distance) into
        /// <paramref name="into"/>, cutting the crossing leg with an interpolated point. A path shorter
        /// than that, or a non-positive limit, is copied whole. Returns true when the path was cut short.
        /// </summary>
        internal static bool TruncateByDistance(IReadOnlyList<Vector3> path, float meters, List<Vector3> into)
        {
            into.Clear();
            if (path == null || path.Count == 0)
                return false;

            into.Add(new Vector3(path[0].x, path[0].y, path[0].z));
            float along = 0f;
            for (int i = 1; i < path.Count; i++)
            {
                Vector3 from = path[i - 1];
                Vector3 to = path[i];
                double dx = to.x - from.x;
                double dz = to.z - from.z;
                float leg = (float)Math.Sqrt((dx * dx) + (dz * dz));
                if (meters <= 0f || along + leg <= meters)
                {
                    into.Add(new Vector3(to.x, to.y, to.z));
                    along += leg;
                    continue;
                }

                double t = leg > 0f ? (meters - along) / leg : 0.0;
                into.Add(new Vector3(
                    from.x + ((to.x - from.x) * t),
                    from.y + ((to.y - from.y) * t),
                    from.z + ((to.z - from.z) * t)));
                return true;
            }

            return false;
        }

        /// <summary>
        /// Flat XZ distance from <paramref name="path"/>[0] to the first vertex where the route
        /// turns more than <paramref name="maxTurnDegrees"/> past <paramref name="afterDistance"/>.
        /// Positive infinity when no such turn remains.
        /// </summary>
        internal static float DistanceUntilTurn(IReadOnlyList<Vector3> path, float maxTurnDegrees, float afterDistance = 0f)
        {
            if (path == null || path.Count < 3)
                return float.PositiveInfinity;

            double cosLimit = Math.Cos(maxTurnDegrees * (Math.PI / 180.0));
            float along = 0f;
            for (int i = 1; i < path.Count - 1; i++)
            {
                double ax = path[i].x - path[i - 1].x;
                double az = path[i].z - path[i - 1].z;
                double aLen = Math.Sqrt((ax * ax) + (az * az));
                along += (float)aLen;
                double bx = path[i + 1].x - path[i].x;
                double bz = path[i + 1].z - path[i].z;
                double bLen = Math.Sqrt((bx * bx) + (bz * bz));
                if (aLen < 1e-4 || bLen < 1e-4)
                    continue;

                double dot = ((ax * bx) + (az * bz)) / (aLen * bLen);
                if (dot < cosLimit && along > afterDistance)
                    return along;
            }

            return float.PositiveInfinity;
        }

        /// <summary>
        /// Flat XZ distance from <paramref name="path"/>[0] to the point nearest (<paramref name="x"/>, <paramref name="z"/>)
        /// within the first <paramref name="maxAlong"/> meters of the route. The body is behind the guide, so a later
        /// leg that folds back closer, on the far side of a wall, is never used. Nor is a short leg behind the body
        /// that happens to lie within a couple of meters of it.
        /// </summary>
        internal static float DistanceAlongPath(IReadOnlyList<Vector3> path, double x, double z, float maxAlong)
        {
            if (path == null || path.Count < 2)
                return 0f;

            float along = 0f;
            float best = 0f;
            double bestMiss = double.PositiveInfinity;
            for (int i = 1; i < path.Count && along <= maxAlong; i++)
            {
                double ax = path[i - 1].x;
                double az = path[i - 1].z;
                double dx = path[i].x - ax;
                double dz = path[i].z - az;
                double len2 = (dx * dx) + (dz * dz);
                float leg = (float)Math.Sqrt(len2);
                double t = 0.0;
                if (len2 > 1e-8)
                {
                    t = (((x - ax) * dx) + ((z - az) * dz)) / len2;
                    double tMax = leg > 0f ? Math.Min(1.0, (maxAlong - along) / leg) : 0.0;
                    t = Math.Clamp(t, 0.0, Math.Max(0.0, tMax));
                }

                double ex = x - (ax + (dx * t));
                double ez = z - (az + (dz * t));
                double miss = (ex * ex) + (ez * ez);
                if (miss < bestMiss)
                {
                    bestMiss = miss;
                    best = along + (float)(leg * t);
                }

                along += leg;
            }

            return best;
        }

        /// <summary>
        /// Holds <paramref name="guideDistance"/> at a sharp turn until the body is within
        /// <see cref="NpcFollowTarget.PathCornerReleaseMeters"/> of it.
        /// Releasing early lets the steer point run around the wall and pull the body back.
        /// Waiting for the body to pass it never ends: arrive steering slows the body as it nears the parked guide.
        /// </summary>
        internal static float ClampGuideDistance(float guideDistance, float bodyDistance, float cornerDistance)
        {
            if (float.IsInfinity(cornerDistance))
                return guideDistance;
            if (bodyDistance >= cornerDistance - NpcFollowTarget.PathCornerReleaseMeters)
                return guideDistance;
            return guideDistance > cornerDistance ? cornerDistance : guideDistance;
        }

        /// <summary>Where the current segment was planned from.</summary>
        Vector3 _segmentStart = new(0, 0, 0);

        /// <summary>The NPC still stands where its current segment started: it has not moved along it at all.</summary>
        bool IsAtSegmentStart()
        {
            double dx = Npc.Position.x - _segmentStart.x;
            double dz = Npc.Position.z - _segmentStart.z;
            return (dx * dx) + (dz * dz) <= SegmentStartToleranceMeters * SegmentStartToleranceMeters;
        }

        /// <summary>Movement smaller than this since a segment was planned is no movement at all.</summary>
        const double SegmentStartToleranceMeters = 0.25;

        bool HasReachedSegmentEnd()
            => PathEndsUnderNpc(
                new System.Numerics.Vector3((float)Npc.Position.x, (float)Npc.Position.y, (float)Npc.Position.z),
                new System.Numerics.Vector3((float)_segmentEnd.x, (float)_segmentEnd.y, (float)_segmentEnd.z));

        /// <summary>The end is this close: a moving destination is re-planned before the NPC brakes into it.</summary>
        const double NearSegmentEndMeters = 2.5;

        /// <summary>…as long as the destination has moved at least this much.</summary>
        const double NearEndReplanMeters = 1.0;

        float _replanDeltaMeters = NpcFollowTarget.MinAnnounceDeltaMeters;

        bool ShouldReplan(Vector3 destination)
        {
            if (_segmentReachesDestination)
            {
                double drift = Vector3.Abs(destination - _segmentDestination);
                if (drift >= _replanDeltaMeters)
                    return true;
                return _replanDeltaMeters > NpcFollowTarget.MinAnnounceDeltaMeters
                       && drift >= NearEndReplanMeters
                       && Npc.Motor.RemainingPathMeters() <= NearSegmentEndMeters;
            }

            return Npc.Motor.RemainingPathMeters() <= ReplanRemainingMeters();
        }

        /// <summary>Clearance kept between the guide's brake zone and the segment end when the next segment is planned.</summary>
        const float SegmentEndMarginMeters = 1f;

        /// <summary>
        /// Remaining path at which the next segment replaces the current one: the travel time left after a replan
        /// interval, but never inside the guide's brake zone. Running (≈6 m/s) is time-bound (3 m); walking (≈1.5 m/s)
        /// would replan 0.75 m from the end, after the guide had already started braking the body each segment.
        /// </summary>
        float ReplanRemainingMeters()
        {
            float velocity = Npc.Motor.Vehicle.MaxVel;
            float timed = (float)(velocity * (NpcFollowTarget.PathLookaheadSeconds - NpcFollowTarget.PathReplanSeconds));
            return MathF.Max(timed, Npc.Motor.SlowingDistance + SegmentEndMarginMeters);
        }

        /// <summary>
        /// Length of each planned segment: the lookahead's travel time, and at least a replan interval of travel past the
        /// replan point, so a slow NPC still covers a full interval before the next update.
        /// </summary>
        float SegmentLookaheadMeters()
        {
            float velocity = Npc.Motor.Vehicle.MaxVel;
            float timed = (float)(velocity * NpcFollowTarget.PathLookaheadSeconds);
            return MathF.Max(timed, ReplanRemainingMeters() + (float)(velocity * NpcFollowTarget.PathReplanSeconds));
        }

        /// <summary>The NPC has a path but has not made progress along it for the stuck time.</summary>
        public bool IsPathStalled() => Npc.Motor.HasPath && IsStuck(DateTime.UtcNow);

        bool IsStuck(DateTime now)
        {
            if (Vector3.Abs(Npc.Position - _progressAnchor) >= NpcFollowTarget.PathStuckProgressMeters)
            {
                ResetProgress(now);
                _stuckWarps = 0;
                return false;
            }

            return (now - ProgressSinceUtc).TotalSeconds >= NpcFollowTarget.PathStuckWarpSeconds;
        }

        void ResetProgress(DateTime now)
        {
            Vector3 position = Npc.Position;
            _progressAnchor = new Vector3(position.x, position.y, position.z);
            ProgressSinceUtc = now;
        }

        /// <summary>
        /// Stuck: place the NPC one replan interval along its current path and settle observers there.
        /// </summary>
        void WarpAlongPath(DateTime now)
        {
            Vector3 position = Npc.Position;
            _routeScratch.Clear();
            _routeScratch.Add(new Vector3(position.x, position.y, position.z));
            MsgVector3[] remaining = Npc.Motor.CopyRemainingWaypoints();
            for (int i = 0; i < remaining.Length; i++)
                _routeScratch.Add(new Vector3(remaining[i].X, remaining[i].Y, remaining[i].Z));

            float meters = (float)(Npc.Motor.Vehicle.MaxVel * NpcFollowTarget.PathReplanSeconds);
            TruncateByDistance(_routeScratch, meters, _pathScratch);
            Vector3 last = _pathScratch[_pathScratch.Count - 1];
            var target = new Vector3(last.x, last.y, last.z);

            Npc.Motor.ClearPath();
            Npc.Motor.Warp(target);
            NpcFollowTarget.AnnounceStop(Npc, target);
            ResetProgress(now);
        }

        /// <summary>
        /// Full route from the NPC's position to <paramref name="destination"/> into <see cref="_routeScratch"/>,
        /// starting with the current position.
        /// Reuses the <see cref="CanPathTo"/> path when it was planned from here to the same place. With no navmesh the
        /// route is a straight line; with one and no path found, the route is only the current position (no walk).
        /// </summary>
        void PlanRoute(Vector3 destination)
        {
            _routeScratch.Clear();
            Vector3 feet = Npc.Position;
            _routeScratch.Add(new Vector3(feet.x, feet.y, feet.z));
            // A chained script leg first finishes the leg it took over from, then plans on from that end.
            Vector3? via = _scriptedDestination is not null ? _scriptedVia : null;
            if (via is Vector3 through)
                _routeScratch.Add(new Vector3(through.x, through.y, through.z));

            // A direct scripted leg, or a drop attempt (straight at the target, off the ledge), is one straight line.
            if (ScriptMovesDirect || DropAttemptActive)
            {
                _routeScratch.Add(new Vector3(destination.x, destination.y, destination.z));
                return;
            }

            Vector3 startPos = HeightfieldOrSelf(via ?? feet);
            if (via is null
                && _reachPathScratch.Count > 0
                && Vector3.Abs(destination - _reachCachePos) < NpcFollowTarget.MinAnnounceDeltaMeters
                && Vector3.Abs(startPos - _reachCacheStart) < MovementConfig.PathArrivalRadius)
            {
                PathDiag.CacheHit(PathDiag.Route);
                AppendRoute(_reachPathScratch);
                return;
            }

            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder != null)
            {
                // With a navmesh, no route means no walk: a straight line ran NPCs into walls and off ledges.
                var start = new System.Numerics.Vector3((float)startPos.x, (float)startPos.y, (float)startPos.z);
                var end = new System.Numerics.Vector3((float)destination.x, (float)destination.y, (float)destination.z);
                if ((via is null ? TryFindRoute(finder, start, end) : PathDiag.TryFindPath(finder, start, end, _planScratch, PathDiag.Route))
                    && _planScratch.Count > 0
                    // The search may snap an off-mesh start onto another island; only a route that begins at the
                    // chained point carries on from it.
                    && (via is null || PathEndsUnderNpc(start, _planScratch[0])))
                {
                    AppendRoute(_planScratch);
                    return;
                }

                // No route on from the chained point (a direct bridge ends off the mesh): never keep the bare
                // body-to-point line, whose end would read as this leg's arrival. Plan from the body, as an unchained
                // leg does; failing that, the old leg runs out and the next think plans from where it ends.
                _routeScratch.RemoveRange(1, _routeScratch.Count - 1);
                if (via is not null)
                {
                    Vector3 feetPos = HeightfieldOrSelf(feet);
                    start = new System.Numerics.Vector3((float)feetPos.x, (float)feetPos.y, (float)feetPos.z);
                    if (TryFindRoute(finder, start, end) && _planScratch.Count > 0)
                        AppendRoute(_planScratch);
                }

                return;
            }

            // A playfield without a navmesh has nothing to route over: the straight line is all there is.
            _routeScratch.Add(new Vector3(destination.x, destination.y, destination.z));
        }

        System.Numerics.Vector3 _cappedStart;
        System.Numerics.Vector3 _cappedEnd;
        int _cappedSearches;

        /// <summary>When the next route search between the ends that ran to the search limit may run (default: any time).</summary>
        internal DateTime CappedRouteRetryUtc { get; set; }

        /// <summary>
        /// The route from the body into <see cref="_planScratch"/>. A search that ran to its limit found nothing at the
        /// highest price there is (about 7 ms), and running it again between the same places gives the same answer: one
        /// NPC with such a target did so on every think. It waits 1, 2, 4, then 8 seconds (2 at most in a fight), or until either end has moved
        /// <see cref="NpcAiRules.CappedRouteForgetMeters"/>. Any other failure is cheap and is tried again at once.
        /// </summary>
        bool TryFindRoute(NavMeshPathfinder finder, System.Numerics.Vector3 start, System.Numerics.Vector3 end)
        {
            DateTime now = DateTime.UtcNow;
            const float forget = NpcAiRules.CappedRouteForgetMeters * NpcAiRules.CappedRouteForgetMeters;
            bool samePlaces = _cappedSearches > 0
                && System.Numerics.Vector3.DistanceSquared(start, _cappedStart) < forget
                && System.Numerics.Vector3.DistanceSquared(end, _cappedEnd) < forget;
            // Whoever it fights may have stepped to where a route exists, or the fight began during a long wait.
            double maxWait = Hate.IsEmpty ? NpcAiRules.CappedRouteMaxWaitSeconds : NpcAiRules.CappedRouteMaxWaitInCombatSeconds;
            if (CappedRouteRetryUtc > now.AddSeconds(maxWait))
                CappedRouteRetryUtc = now.AddSeconds(maxWait);
            if (samePlaces && now < CappedRouteRetryUtc)
            {
                _planScratch.Clear();
                PathDiag.CacheHit(PathDiag.Route);
                return false;
            }

            if (PathDiag.TryFindPath(finder, start, end, _planScratch, PathDiag.Route))
            {
                _cappedSearches = 0;
                return true;
            }

            if (finder.LastOutcome != PathSearchOutcome.IterationCap)
            {
                _cappedSearches = 0;
                return false;
            }

            _cappedSearches = samePlaces ? _cappedSearches + 1 : 1;
            _cappedStart = start;
            _cappedEnd = end;
            CappedRouteRetryUtc = now.AddSeconds(Math.Min(maxWait, 1 << Math.Min(_cappedSearches - 1, 10)));
            return false;
        }

        void AppendRoute(List<System.Numerics.Vector3> points)
        {
            for (int i = 0; i < points.Count; i++)
                _routeScratch.Add(new Vector3(points[i].X, points[i].Y, points[i].Z));
        }

        public void StopFighting() => NpcAiCombat.AnnounceStopFight(Npc);

        /// <summary>
        /// Runs home along the navmesh. False when the NPC should snap home with <see cref="WarpHome"/>
        /// instead: there is no route home from here, or the walk made no progress through
        /// <see cref="NpcAiRules.MaxStuckWarps"/> stuck-warps.
        /// </summary>
        public bool ReturnHome()
        {
            if (!HasHome || _returnFailed)
                return false;

            // Rooted on the way home: wait it out instead of snapping home.
            if (Npc.IsRooted)
            {
                StopPathing();
                return true;
            }

            if (!_returningHome)
            {
                if (!CanWalkTo(Home!))
                    return false;
                _returningHome = true;
            }

            PathTo(Home!);
            return !_returnFailed && Npc.Motor.HasPath;
        }

        /// <summary>Places the NPC on its home spot. The following reset heals and clears hate.</summary>
        public void WarpHome()
        {
            if (!HasHome)
                return;

            Vector3 home = Home!;
            Npc.Motor.ClearPath();
            Npc.Motor.Warp(home);
            NpcFollowTarget.AnnounceStop(Npc, home);
            _followAnnounced = false;
            ProgressSinceUtc = default;
        }

        /// <summary>A heal order: casts a heal on <paramref name="target"/> now if one can land.</summary>
        internal HealOrderResult TryHeal(Character target) => _nanos.TryHeal(target, DateTime.UtcNow);

        /// <summary>Makes <paramref name="target"/> the one the chase and attack work on (a pet's chosen enemy).</summary>
        internal void SetCurrentTarget(Identity target) => _currentTarget = target;

        /// <summary>Places the NPC at <paramref name="position"/> on the floor and settles observers there.</summary>
        internal void WarpTo(Vector3 position)
        {
            Vector3 at = HeightfieldOrSelf(position);
            Npc.Motor.ClearPath();
            Npc.Motor.Warp(at);
            NpcFollowTarget.AnnounceStop(Npc, at);
            _followAnnounced = false;
            ProgressSinceUtc = default;
            _stuckWarps = 0;
        }

        /// <summary>
        /// The owner of this player's pet has just been moved within the playfield (a mission lift onto another floor):
        /// the pet comes along at once, to its formation spot at the owner's landing, as it does when the owner zones.
        /// A rooted or immobile pet (a tower) stays where it is, as <see cref="PetAi.ShouldRejoinOwner"/> keeps it.
        /// False when the pet stays.
        /// </summary>
        internal bool TravelWithOwner()
        {
            if (Pet is not { IsPlayerPet: true, IsAwaitingOwner: false } pet || Npc.IsDead || Npc.IsImmobile || Npc.IsRooted
                || Npc.Playfield == null || !ReferenceEquals(Npc.Playfield, pet.Owner.Playfield))
                return false;

            PetRejoinOwnerNode.Rejoin(this);
            return true;
        }

        /// <summary>A complete navmesh route from here ends at <paramref name="destination"/>. No navmesh: true.</summary>
        internal bool CanWalkTo(Vector3 destination)
        {
            NavMeshPathfinder? finder = Npc.Playfield?.Pathfinder;
            if (finder == null)
                return true;

            Vector3 from = HeightfieldOrSelf(Npc.Position);
            Vector3 to = HeightfieldOrSelf(destination);
            var start = new System.Numerics.Vector3((float)from.x, (float)from.y, (float)from.z);
            var end = new System.Numerics.Vector3((float)to.x, (float)to.y, (float)to.z);
            if (!finder.TrySnap(start, out _) || !PathDiag.TryFindPath(finder, start, end, _planScratch, PathDiag.Walk) || _planScratch.Count == 0)
                return false;

            return System.Numerics.Vector3.Distance(_planScratch[_planScratch.Count - 1], end) <= NpcAiRules.ArriveHomeMeters;
        }

        public void ResetOutOfCombat()
        {
            TickStallWatch.Stage("brain.reset", Npc.Identity.Instance);
            _leashing = false;
            _evading = false;
            _resetForUnreachable = false;
            _stuckWarps = 0;
            _returningHome = false;
            _returnFailed = false;
            _reachCacheId = Identity.None;
            _reachCacheResult = false;
            ClearDropAttempt();
            ClearHate();
            StopPathing();
            Npc.OnReset();

            // Resetting the tree from inside Evaluate rewinds the running Sequence child index, so
            // the sequence re-enters this node for the rest of the tick. Clear state before the
            // next tick instead.
            _treeResetPending = true;
        }

        /// <summary>
        /// The NPC stops doing what this brain had it doing, without a reset: its fight, route, hate and what it had
        /// judged about targets go, while its health, nano and buffs stay as they are (unlike
        /// <see cref="ResetOutOfCombat"/>). A pet zoning with its owner drops what referred to the world it leaves; a
        /// charm hands the NPC to another brain, and its own takes it back clean when the charm ends.
        /// </summary>
        internal void DropEngagement()
        {
            StopFighting();
            StopPathing();
            ClearHate();
            _leashing = false;
            _evading = false;
            _resetForUnreachable = false;
            _stuckWarps = 0;
            _returningHome = false;
            _returnFailed = false;
            _reachCacheId = Identity.None;
            _reachCacheResult = false;
            ClearDropAttempt();
            _engageByTarget.Clear();
            _nearbyPlayers.Clear();
            _nearbyNpcs.Clear();
            _helpers.Clear();
            _followAnnounced = false;
            ProgressSinceUtc = default;
            _treeResetPending = true;
        }

        Vector3 HeightfieldOrSelf(Vector3 position)
        {
            Playfield? playfield = Npc.Playfield;
            if (playfield != null && playfield.TrySnapFeetToFloor(position, out Vector3 floor))
                return floor;
            return position;
        }

        Character? Resolve(Identity identity)
        {
            if (identity.Instance == 0 || Npc.Playfield == null)
                return null;

            DynelRegistry registry = Npc.Playfield.GetRequiredService<DynelRegistry>();
            if (registry.TryGet(identity, out Dynel? dynel) && dynel is Character target && !target.IsDead)
            {
                if (target is not NpcCharacter { IsEvading: true } && target is not Player { HiddenFromPlayers: true })
                    return target;

                // An NPC that is resetting (leashing home) is out of the fight: let it go rather than chase it home.
                // A GM hidden with .visibility off is let go the same way.
                // With nobody else to fight, this NPC gives up too and resets on its next think.
                Hate.Remove(identity);
                if (_currentTarget == identity)
                    _currentTarget = Identity.None;
                if (Hate.IsEmpty)
                    _resetForTargetReset = true;
                return null;
            }

            Hate.Remove(identity);
            if (_currentTarget == identity)
                _currentTarget = Identity.None;
            return null;
        }

        /// <summary>
        /// Leash, hate and target choice all ask this of every hate entry in the same think; the answer cannot change
        /// within it, so it is worked out once per entry per think (line of sight and reach included).
        /// </summary>
        bool IsEngageable(Identity identity)
        {
            if (_engageSerial != _thinkSerial)
            {
                _engageByTarget.Clear();
                _engageSerial = _thinkSerial;
            }

            // The current target gets the longer, sticky engage range, so its answer is kept apart.
            ulong key = identity.Long() ^ (identity == _currentTarget ? 1UL << 63 : 0UL);
            if (_engageByTarget.TryGetValue(key, out bool known))
                return known;

            bool engageable = ComputeEngageable(identity);
            _engageByTarget[key] = engageable;
            return engageable;
        }

        bool ComputeEngageable(Identity identity)
        {
            Character? target = Resolve(identity);
            // An add on its list that a player then charmed is the players' side now (NoPlayerCombat): it is let go.
            return target != null
                && !SparesAsPlayer(identity)
                && (HasStickyAggro
                    || Npc.GetEdgeDistanceTo(target) <= NpcAiRules.EngageRange(identity == _currentTarget || OwnsCurrentPetTarget(identity), LeashRange()))
                && !LostFromSight(target)
                && HasChanceWithGrace(target);
        }

        /// <summary>
        /// Players this NPC teleported out of its own reach (MonsterCombatRules.json DisplacedGraceSeconds): when, and
        /// until when each keeps it from resetting. Only the leash asks: they are no target, so whoever is still in reach
        /// is fought meanwhile.
        /// </summary>
        readonly Dictionary<Identity, (DateTime SinceUtc, DateTime UntilUtc)> _displaced = new();

        internal Dictionary<Identity, (DateTime SinceUtc, DateTime UntilUtc)> Displaced => _displaced;

        /// <summary>
        /// Attacks this soon after the teleport do not end the wait: a swing already under way, or an auto attack the
        /// player has not had time to stop.
        /// </summary>
        internal const double DisplacedAttackLeewaySeconds = 3;

        /// <summary>
        /// Seconds <paramref name="player"/>, about to be teleported by this NPC, will keep it from resetting: 0 without a
        /// rule, or when the player is not in its reach now (someone fighting it from safety earns no wait by being
        /// moved). Read from the rules each time, so a reload counts for NPCs already in the world.
        /// </summary>
        internal double DisplacedGraceFor(Player player)
        {
            if (Pet != null || _evading || Npc.IsDead || !CanAttackNow(player)
                || Npc.Playfield?.GetService<GameData.IGameData>()?.RootPath is not { Length: > 0 } root)
                return 0;

            var catalog = Mobs.MonsterCombatRulesCatalog.For(root);
            double seconds = 0;
            if (catalog.TryGet(Npc.SpawnHash, out Mobs.MonsterCombatRules rules) && rules.DisplacedGraceSeconds > 0)
                seconds = rules.DisplacedGraceSeconds;
            else if (catalog.TryGet(Npc.MobTemplate?.Hash, out rules))
                seconds = rules.DisplacedGraceSeconds;
            return Math.Clamp(seconds, 0, Mobs.MonsterCombatRules.MaxDisplacedGraceSeconds);
        }

        /// <summary>This NPC has just teleported <paramref name="player"/>; <paramref name="graceSeconds"/> is from before the move.</summary>
        internal void MarkDisplaced(Player player, double graceSeconds)
        {
            if (graceSeconds <= 0 || !ReferenceEquals(player.Playfield, Npc.Playfield))
                return;

            DateTime now = DateTime.UtcNow;
            _displaced[player.Identity] = (now, now.AddSeconds(graceSeconds));
        }

        /// <summary>
        /// <paramref name="attacker"/> (or a player's pet, for its owner) made a fresh attack on this NPC. From out of
        /// reach it ends the owner's wait: a teleport is no licence to shoot it from the water.
        /// </summary>
        internal void NoteAttackBy(Character attacker)
        {
            if (_displaced.Count == 0)
                return;

            Character player = attacker is NpcCharacter { PetOwner: Player owner } ? owner : attacker;
            if (_displaced.TryGetValue(player.Identity, out (DateTime SinceUtc, DateTime UntilUtc) wait)
                && (DateTime.UtcNow - wait.SinceUtc).TotalSeconds >= DisplacedAttackLeewaySeconds
                && !IsInAttackRange(attacker))
                _displaced.Remove(player.Identity);
        }

        /// <summary>Ends the wait for everyone whose time is up or who is back in reach.</summary>
        void SettleDisplaced()
        {
            if (_displaced.Count == 0)
                return;

            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<Identity, (DateTime SinceUtc, DateTime UntilUtc)> wait in _displaced)
            {
                if (now >= wait.Value.UntilUtc || Resolve(wait.Key) is not Character player || CanAttackNow(player))
                    _displaced.Remove(wait.Key);
            }
        }

        /// <summary>
        /// The leash's test of a hated enemy: one it can fight, one it threw out of its own reach a moment ago, or for a
        /// HoldsFight NPC any living player. Who it attacks is decided by <see cref="IsEngageable"/> alone.
        /// </summary>
        bool KeepsFromReset(Identity identity)
            => _displaced.ContainsKey(identity) || IsEngageable(identity)
                || (HoldsFight && Resolve(identity) is Player && !SparesAsPlayer(identity));

        /// <summary>
        /// <paramref name="identity"/> is the owner of the pet this NPC is fighting (Gameplay.json pets
        /// ownerSharesPetEngageRange): the owner is in the fight and gets the pet's engage range.
        /// </summary>
        bool OwnsCurrentPetTarget(Identity identity)
        {
            if (_currentTarget.Instance == 0 || identity == _currentTarget)
                return false;
            if (Npc.Playfield?.GetService<ZoneEngine_New.Core.Configuration.GameplaySettings>()?.Pets is not { OwnerSharesPetEngageRange: true })
                return false;

            return Resolve(_currentTarget) is NpcCharacter { PetOwner: Player owner } && owner.Identity == identity;
        }

        internal static bool PathEndsUnderNpc(
            System.Numerics.Vector3 npc,
            IReadOnlyList<System.Numerics.Vector3> path)
        {
            if (path == null || path.Count == 0)
                return true;

            return PathEndsUnderNpc(npc, path[path.Count - 1]);
        }

        /// <summary>
        /// The route's last point is at the NPC's feet: close in XZ and on the same level. A target on the
        /// floor directly above or below is still reachable by the ramp or stairs the route takes.
        /// </summary>
        static bool PathEndsUnderNpc(System.Numerics.Vector3 npc, System.Numerics.Vector3 end)
        {
            float dx = end.X - npc.X;
            float dz = end.Z - npc.Z;
            float limit = NpcAiRules.PathEndGiveUpMeters;
            return (dx * dx) + (dz * dz) <= limit * limit
                && MathF.Abs(end.Y - npc.Y) <= NpcAiRules.PathEndGiveUpHeightMeters;
        }
    }
}
