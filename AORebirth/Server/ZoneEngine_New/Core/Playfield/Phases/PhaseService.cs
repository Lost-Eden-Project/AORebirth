namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Crowded playfields in phases (PlayfieldRules.json <see cref="PlayfieldSplitRule"/>): the same playfield running more
    /// than once, each with its own players and monsters. Phase 1 is the playfield itself; further ones (<see cref="PhaseIds"/>)
    /// come when it is full and go when it empties. For a client they are all the same playfield, so its player can be moved
    /// between them without a loading screen (<see cref="PhaseMove"/>).
    /// <para>
    /// Where an arrival goes (<see cref="Route"/>): to their team, else back to the phase they were in a moment ago, else to
    /// the fullest phase with room. Who is moved, once a second (<see cref="Tick"/>): team members to their team; whoever is
    /// in a phase that is being closed; whoever is too many. Nobody is moved while they are doing something
    /// (<see cref="PhaseEligibility"/>), and only to where nothing waits to attack them and the place is as it is around
    /// them now: what they saw dead is dead there, what stands stands there, and nobody is fighting it.
    /// </para>
    /// <para>
    /// EXPLOIT guard: what is one of a kind on the playfield can be killed once in its respawn time by a player, however
    /// many phases there are. Whoever fought it (<see cref="NoteKill"/>) finds it dead wherever they go, and does not go
    /// where it can't be, because somebody else is at it (<see cref="HashSpawnSystem.Compare"/>).
    /// </para>
    /// <para>
    /// What is decided here is decided from who is on which playfield at the moment, so a zone swap, a relog or a failed
    /// move leaves nothing to put right.
    /// </para>
    /// </summary>
    internal sealed class PhaseService : IDisposable
    {
        internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);

        /// <summary>A further phase is built ahead of need once every open one is this full.</summary>
        const double BuildAheadAt = 0.9;

        /// <summary>How long somebody who was sent to a phase counts there before they have arrived.</summary>
        static readonly TimeSpan SeatTime = TimeSpan.FromSeconds(60);

        /// <summary>EXPLOIT guard: for this long whoever comes back goes to the phase they left, so zoning is no way to change it.</summary>
        internal static readonly TimeSpan ReturnTime = TimeSpan.FromMinutes(10);

        /// <summary>Two phases have to be quiet for this long before they merge, and the one that closes this old.</summary>
        internal static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan OldEnough = TimeSpan.FromMinutes(10);

        /// <summary>How long a place is kept warm before somebody is moved there, so that it is populated.</summary>
        internal static readonly TimeSpan WarmTime = TimeSpan.FromSeconds(2);

        /// <summary>A team move goes through after this long even with something hostile near: they asked for it.</summary>
        internal static readonly TimeSpan TeamWait = TimeSpan.FromSeconds(20);

        /// <summary>After this long those of a group who are free go without the others.</summary>
        internal static readonly TimeSpan GroupWait = TimeSpan.FromMinutes(2);

        /// <summary>How near something hostile may not be where somebody is put, in metres.</summary>
        const float ClearRadius = 25f;

        /// <summary>
        /// EXPLOIT guard: joining a team is a way to change phase at will. Each character has this many such moves, and one
        /// more after each <see cref="TeamMoveEvery"/>; a relog does not refill them.
        /// </summary>
        internal const int TeamMoves = 2;
        internal static readonly TimeSpan TeamMoveEvery = TimeSpan.FromMinutes(10);

        static readonly TimeSpan BuildRetry = TimeSpan.FromMinutes(5);

        /// <summary>
        /// EXPLOIT guard: after this long a phase that somebody does not leave holds nothing up any more: other phases merge,
        /// and the bosses in it go elsewhere.
        /// </summary>
        internal static readonly TimeSpan ClosingTime = TimeSpan.FromMinutes(10);

        enum Reason { Team, Closing, Crowded }

        /// <summary>One phase as it is this moment.</summary>
        sealed class Phase
        {
            internal required Playfield Playfield { get; init; }
            internal required int Number { get; init; }
            internal List<Player> Players { get; } = new();
            /// <summary>Players in it, those on their way to it included; those without a connection not.</summary>
            internal int Count { get; set; }
            internal bool Closing { get; set; }
            internal int Id => Playfield.Identity.Instance;
        }

        /// <summary>Some players wait to be moved together. Looked after on both phases' ticks in turn.</summary>
        sealed class Waiting
        {
            internal required Playfield Source { get; init; }
            internal required Playfield Destination { get; init; }
            internal required Reason Reason { get; set; }
            internal required DateTime SinceUtc { get; init; }
            internal volatile Player[] Players = [];
            internal volatile bool Moving;
            /// <summary>Nothing hostile is near where they would stand.</summary>
            internal volatile bool Clear;
            /// <summary>The place looks the same there; else what differs, for staff.</summary>
            internal volatile bool Same;
            internal volatile string? Differs;
            /// <summary>Something of a kind they killed could be killed again there.</summary>
            internal volatile bool Again;
            /// <summary>What of a kind they killed is dead there by now, with the time it is due.</summary>
            internal volatile Dictionary<string, DateTime>? Taken;
            /// <summary>Whose team move is counted already. Under the lock.</summary>
            internal readonly HashSet<int> Counted = [];
            /// <summary>The phase they are in has been closing for <see cref="ClosingTime"/>.</summary>
            internal volatile bool Late;
            internal volatile string? Why;
            internal long WarmSinceTicks;
            internal bool Wanted;
            internal bool Told;
            internal bool ToldWhy;
        }

        readonly PlayfieldManager _manager;
        readonly PlayfieldRuleCatalog? _rules;
        readonly IZoneLogger _logger;
        readonly Func<int, string?> _unsplittable;
        readonly Timer? _timer;
        int _ticking;

        // Guards what follows. Never held while a playfield tick is waited for, and no callback runs under it.
        readonly Lock _sync = new();
        readonly Dictionary<int, (int Phase, DateTime UntilUtc)> _seats = new();
        readonly Dictionary<(int Character, int Place), (int Phase, DateTime SeenUtc, DateTime SinceUtc)> _seen = new();
        readonly Dictionary<int, (double Left, DateTime AtUtc)> _teamMoves = new();

        /// <summary>What of a kind each character killed on a playfield that may split: by spawn point, when it is due and in which phase.</summary>
        readonly Dictionary<(int Character, int Place), Dictionary<string, (DateTime DueUtc, int Phase)>> _kills = new();
        readonly Dictionary<int, int> _closing = new();
        readonly Dictionary<int, DateTime> _closingSince = new();
        readonly Dictionary<int, DateTime> _quietSince = new();
        readonly Dictionary<int, DateTime> _bornUtc = new();
        readonly Dictionary<int, DateTime> _buildAfter = new();
        readonly Dictionary<int, Waiting> _waiting = new();
        readonly Dictionary<int, string?> _unsplittableCache = new();

        /// <summary>Playfields with a further phase loaded or being built.</summary>
        readonly ConcurrentDictionary<int, byte> _split = new();
        readonly ConcurrentDictionary<int, int> _scatter = new();
        readonly ConcurrentDictionary<int, byte> _building = new();
        readonly ConcurrentDictionary<int, int> _counts = new();
        readonly ConcurrentDictionary<int, byte> _spare = new();

        /// <summary>Who was moved within the last <see cref="ReturnTime"/>; they are not moved again to make room.</summary>
        readonly ConcurrentDictionary<int, DateTime> _movedUtc = new();

        /// <param name="unsplittable">Why a playfield can't be split whatever its rule says; null when it can.</param>
        /// <param name="runTimer">Tests call <see cref="Tick"/> themselves.</param>
        internal PhaseService(PlayfieldManager manager, PlayfieldRuleCatalog? rules, IZoneLogger logger,
            Func<int, string?>? unsplittable = null, bool runTimer = true)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            _rules = rules;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _unsplittable = unsplittable ?? (_ => null);
            if (runTimer)
                _timer = new Timer(_ => Tick(DateTime.UtcNow), null, TickEvery, TickEvery);
        }

        /// <summary>The bosses and other long respawns all phases of a playfield have between them.</summary>
        internal SharedRespawns Respawns { get; } = new();

        /// <summary>The stock a shop has in every phase.</summary>
        internal SharedShopStock ShopStock { get; } = new();

        /// <summary>This instance is handing its playfields to another (a zone swap): nobody is moved and nothing built meanwhile.</summary>
        internal bool Paused { get; set; }

        public void Dispose() => _timer?.Dispose();

        /// <summary>The split rule in force on <paramref name="place"/>; null when it is not to be split.</summary>
        PlayfieldSplitRule? RuleOf(int place)
        {
            if (_rules == null || !_rules.TryGet(place, out PlayfieldRule rule) || rule.Split is not { } split)
                return null;
            lock (_sync)
            {
                if (!_unsplittableCache.TryGetValue(place, out string? why))
                {
                    _unsplittableCache[place] = why = _unsplittable(place);
                    if (why != null)
                        _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                            "PlayfieldRules.json: Split on playfield {0} is ignored: {1}", place, why));
                }

                return why == null ? split : null;
            }
        }

        // ------------------------------------------------------------------ where an arrival goes

        /// <summary>
        /// The phase of <paramref name="playfieldId"/> the character should arrive in. Any id that is not a split
        /// playfield's own, a further phase's included, comes back as it is. Never one that is not loaded, except the
        /// playfield itself. From any thread.
        /// </summary>
        internal int Route(int playfieldId, int characterId, Player? player = null)
        {
            if (playfieldId is <= 0 or > 0xFFFF || !_split.ContainsKey(playfieldId))
                return playfieldId;
            if (player?.Playfield is { } here && here.PlaceId == playfieldId)
                return here.Identity.Instance;
            PlayfieldSplitRule? rule = RuleOf(playfieldId);
            if (rule == null)
                return playfieldId;

            DateTime now = DateTime.UtcNow;
            TeamSnapshot? team = _manager.Teams.GetTeamOf(characterId);
            List<Phase> phases = Look(playfieldId, now);
            if (phases.Count == 0)
                return playfieldId;

            Phase? chosen = null;
            lock (_sync)
            {
                int sentTo = _seats.Remove(characterId, out var seat) && seat.UntilUtc > now ? seat.Phase : 0;
                Phase? left = _seen.TryGetValue((characterId, playfieldId), out var last) && now - last.SeenUtc < ReturnTime
                    ? phases.Find(phase => phase.Id == last.Phase)
                    : null;
                if (team != null && TeamPhase(team, phases, characterId, now) is { } with
                    && (team.IsRaid || with.Count < rule.At + rule.TeamRoom))
                {
                    // EXPLOIT guard: zoning out and in again is one of the team moves too, or a teammate in each phase
                    // would be a door between them.
                    bool isMove = left is { Closing: false } && left != with && sentTo != with.Id;
                    // What they killed might be alive there: first to where they were, and from there as anybody is moved.
                    if (!isMove || (TeamMovesLeft(characterId, now) >= 1 && !HasKilledElsewhere(characterId, playfieldId, with.Id, now)))
                        chosen = with;
                    if (isMove && chosen != null)
                        CountTeamMove(characterId, now);
                }

                if (chosen == null && left is { Closing: false } && left.Count < rule.At + rule.TeamRoom)
                    chosen = left;
                chosen ??= Fullest(phases, phase => !phase.Closing && phase.Count < rule.At);
                // Rather one that was about to close than one more.
                if (chosen == null && Fullest(phases, phase => phase.Closing && phase.Count < rule.At) is { } reopened)
                {
                    Reopen(reopened);
                    chosen = reopened;
                }

                // The playfield itself is not loaded: it is empty.
                int id = chosen?.Id ?? (phases[0].Number != 1 ? playfieldId
                    : (phases.Where(phase => !phase.Closing).MinBy(phase => phase.Count) ?? phases[0]).Id);
                // EXPLOIT guard: what they killed might be alive there, with somebody at it. Where they were it is dead,
                // closing or full as that may be, and from there they are moved as anybody is.
                if (HasKilledElsewhere(characterId, playfieldId, id, now)
                    && (left ?? phases.Find(phase => HasKilledIn(characterId, playfieldId, phase.Id, now))) is { } back)
                    id = back.Id;
                _seats[characterId] = (id, now + SeatTime);
                return id;
            }
        }

        /// <summary>Where the team is: where its leader is, else most of it, on the way there included. Under the lock.</summary>
        Phase? TeamPhase(TeamSnapshot team, List<Phase> phases, int except, DateTime now)
        {
            Phase? most = null;
            int mostMembers = 0;
            foreach (Phase phase in phases)
            {
                int members = 0;
                foreach (int id in team.MemberIds)
                {
                    if (id == except || !IsIn(phase, id, now))
                        continue;
                    if (id == team.LeaderId)
                        return Open(phase, phases);
                    members++;
                }

                if (members > mostMembers)
                    (most, mostMembers) = (phase, members);
            }

            return most == null ? null : Open(most, phases);
        }

        bool IsIn(Phase phase, int characterId, DateTime now)
        {
            foreach (Player player in phase.Players)
                if (player.Identity.Instance == characterId)
                    return true;
            return _seats.TryGetValue(characterId, out var seat) && seat.Phase == phase.Id && seat.UntilUtc > now;
        }

        /// <summary>The phase itself, or the one it is being closed into.</summary>
        Phase Open(Phase phase, List<Phase> phases)
            => phase.Closing && _closing.TryGetValue(phase.Id, out int into) && phases.Find(other => other.Id == into) is { } target
                ? target
                : phase;

        static Phase? Fullest(List<Phase> phases, Func<Phase, bool> where)
        {
            Phase? fullest = null;
            foreach (Phase phase in phases)
                if (where(phase) && (fullest == null || phase.Count > fullest.Count))
                    fullest = phase;
            return fullest;
        }

        /// <summary>The loaded phases of <paramref name="place"/>, by number, with who is in each.</summary>
        List<Phase> Look(int place, DateTime now)
            => Look(now, _manager.SnapshotPlayfields(), _manager.SnapshotPlayers(), only: place).GetValueOrDefault(place) ?? [];

        Dictionary<int, List<Phase>> Look(DateTime now, IReadOnlyList<Playfield> playfields, IReadOnlyList<Player> players, int only = 0)
        {
            var places = new Dictionary<int, List<Phase>>();
            var byPlayfield = new Dictionary<Playfield, Phase>(ReferenceEqualityComparer.Instance);
            foreach (Playfield playfield in playfields)
            {
                int id = playfield.Identity.Instance;
                int place = PhaseIds.PlaceOf(id);
                if (place > 0xFFFF || (only != 0 && place != only))
                    continue;
                var phase = new Phase { Playfield = playfield, Number = PhaseIds.NumberOf(id) };
                if (!places.TryGetValue(place, out List<Phase>? phases))
                    places[place] = phases = new List<Phase>();
                phases.Add(phase);
                byPlayfield[playfield] = phase;
            }

            var present = new HashSet<int>();
            foreach (Player player in players)
            {
                if (player.Playfield is not { } at || !byPlayfield.TryGetValue(at, out Phase? phase))
                    continue;
                phase.Players.Add(player);
                if (player.ConnectionPhase == PlayerConnectionPhase.LinkDead)
                    continue;
                phase.Count++;
                present.Add(player.Identity.Instance);
            }

            lock (_sync)
            {
                foreach ((int characterId, (int phaseId, DateTime until)) in _seats)
                {
                    if (until <= now || present.Contains(characterId) || !places.TryGetValue(PhaseIds.PlaceOf(phaseId), out List<Phase>? phases))
                        continue;
                    if (phases.Find(phase => phase.Id == phaseId) is { } expected)
                        expected.Count++;
                }

                foreach (List<Phase> phases in places.Values)
                {
                    phases.Sort((a, b) => a.Number.CompareTo(b.Number));
                    foreach (Phase phase in phases)
                        phase.Closing = _closing.ContainsKey(phase.Id);
                }
            }

            return places;
        }

        // ------------------------------------------------------------------ what other parts of the server ask

        /// <summary>Players counted in the phase at the last <see cref="Tick"/>.</summary>
        internal int PlayersIn(Playfield playfield) => _counts.GetValueOrDefault(playfield.Identity.Instance, 1);

        /// <summary>The playfield is in several phases, or will be when it is crowded.</summary>
        internal bool MaySplit(Playfield playfield) => !IsOnlyPhase(playfield) || RuleOf(playfield.PlaceId) != null;

        /// <summary>
        /// Whether <paramref name="player"/> may be summoned to <paramref name="destination"/>. EXPLOIT guard: a summon from
        /// one phase to another is one of the team moves, and no way out of a fight with a player either, or a teammate in
        /// each phase would be a door between them. Counts it; the summon must follow. On the player's tick.
        /// </summary>
        internal bool AllowSummon(Player player, Playfield destination)
        {
            int place = destination.PlaceId, characterId = player.Identity.Instance;
            if (!_split.ContainsKey(place) || player.Playfield is not { } here)
                return true;
            DateTime now = DateTime.UtcNow;
            int from = 0;
            if (here.PlaceId == place)
                from = here.Identity.Instance;
            else
                lock (_sync)
                    if (_seen.TryGetValue((characterId, place), out var last) && now - last.SeenUtc < ReturnTime)
                        from = last.Phase;
            if (from == 0 || from == destination.Identity.Instance || !_manager.TryGet(from, out _))
                return true;
            if (now - player.LastPlayerFightUtc < PhaseEligibility.AfterPlayerFight)
                return false;
            lock (_sync)
            {
                if (HasKilledElsewhere(characterId, place, destination.Identity.Instance, now))
                    return false;
                if (_closing.ContainsKey(from))
                    return true;
                if (TeamMovesLeft(characterId, now) < 1)
                    return false;
                CountTeamMove(characterId, now);
                return true;
            }
        }

        // ------------------------------------------------------------------ what can be killed once

        /// <summary>
        /// <paramref name="characters"/> killed what is one of a kind, in <paramref name="playfield"/>, at the spawn point
        /// <paramref name="key"/>: until <paramref name="dueUtc"/> it is dead for them in every phase. Kept over a relog.
        /// </summary>
        internal void NoteKill(Playfield playfield, string key, DateTime dueUtc, IEnumerable<int> characters)
        {
            lock (_sync)
            {
                foreach (int character in characters)
                {
                    if (!_kills.TryGetValue((character, playfield.PlaceId), out var kills))
                        _kills[(character, playfield.PlaceId)] = kills = new(StringComparer.Ordinal);
                    // EXPLOIT guard: looting somebody else's older kill does not shorten their own.
                    if (!kills.TryGetValue(key, out var before) || before.DueUtc < dueUtc)
                        kills[key] = (dueUtc, playfield.Identity.Instance);
                }
            }
        }

        /// <summary>It is back before its time: nobody's kill counts any more.</summary>
        internal void ForgetKill(int place, string key)
        {
            lock (_sync)
                foreach ((var who, var kills) in _kills)
                    if (who.Place == place)
                        kills.Remove(key);
        }

        /// <summary>Adds to <paramref name="deaths"/> what of a kind the players killed on <paramref name="place"/> and is not due yet.</summary>
        internal void CollectKills(IEnumerable<Player> players, int place, Dictionary<string, DateTime> deaths)
        {
            DateTime now = DateTime.UtcNow;
            lock (_sync)
                foreach (Player player in players)
                    if (_kills.TryGetValue((player.Identity.Instance, place), out var kills))
                        foreach ((string key, (DateTime due, _)) in kills)
                            if (due > now && (!deaths.TryGetValue(key, out DateTime other) || other < due))
                                deaths[key] = due;
        }

        /// <summary>The character killed something of a kind in another phase than <paramref name="phase"/>, and it is not due yet. Under the lock.</summary>
        bool HasKilledElsewhere(int characterId, int place, int phase, DateTime now)
        {
            if (_kills.TryGetValue((characterId, place), out var kills))
                foreach ((DateTime due, int where) in kills.Values)
                    if (due > now && where != phase)
                        return true;
            return false;
        }

        /// <summary>The character killed something of a kind in <paramref name="phase"/>, and it is not due yet. Under the lock.</summary>
        bool HasKilledIn(int characterId, int place, int phase, DateTime now)
        {
            if (_kills.TryGetValue((characterId, place), out var kills))
                foreach ((DateTime due, int where) in kills.Values)
                    if (due > now && where == phase)
                        return true;
            return false;
        }

        /// <summary>All they killed is dead in <paramref name="phase"/> too, where they are now. Under the lock.</summary>
        void KillsHoldIn(int characterId, int place, int phase)
        {
            if (!_kills.TryGetValue((characterId, place), out var kills))
                return;
            foreach (string key in kills.Keys.ToArray())
                kills[key] = (kills[key].DueUtc, phase);
        }

        /// <summary>
        /// Somebody is about to be placed on <paramref name="playfield"/> who comes from outside: what of a kind they killed
        /// in another phase, gone by now as a rule, is dead here too. On its tick.
        /// </summary>
        internal void BeforeArrival(Playfield playfield, int characterId)
        {
            Dictionary<string, DateTime>? deaths = null;
            DateTime now = DateTime.UtcNow;
            lock (_sync)
            {
                if (_kills.TryGetValue((characterId, playfield.PlaceId), out var kills))
                    foreach ((string key, (DateTime due, int where)) in kills)
                        if (due > now && where != playfield.Identity.Instance)
                            (deaths ??= new(StringComparer.Ordinal))[key] = due;
            }

            if (deaths == null)
                return;
            try
            {
                if (playfield.GetService<HashSpawnSystem>() is not { } spawns)
                    return;
                spawns.TakeDeaths(deaths);
                if (!spawns.Compare(deaths, new HashSet<string>(), deaths).Again)
                    lock (_sync)
                        KillsHoldIn(characterId, playfield.PlaceId, playfield.Identity.Instance);
            }
            catch (Exception exception)
            {
                // They arrive all the same.
                _logger.Error(exception, "Deaths could not be carried into playfield " + playfield.Identity.Instance.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>No other phase of the playfield is loaded or on its way.</summary>
        internal bool IsOnlyPhase(Playfield playfield) => !_split.ContainsKey(playfield.PlaceId);

        /// <summary>
        /// The idle sweep leaves it alone: the playfield itself while it has further phases, and the empty phase that is
        /// kept ready for the next arrival.
        /// </summary>
        internal bool Keeps(Playfield playfield)
            => playfield.IsFurtherPhase ? _spare.ContainsKey(playfield.Identity.Instance) : _split.ContainsKey(playfield.Identity.Instance);

        /// <summary>
        /// A further phase of <paramref name="place"/> is about to be built, off every tick: from here on the long respawns
        /// are shared, by the playfield itself too if it is running.
        /// </summary>
        internal void BeforeBuild(int place)
        {
            _split.TryAdd(place, 0);
            Respawns.Begin(place, RuleOf(place)?.SharedRespawnSeconds ?? new PlayfieldSplitRule { At = PlayfieldSplitRule.MostPlayers }.SharedRespawnSeconds);
            if (!_manager.TryGet(place, out Playfield? itself) || itself == null || itself.IsDisposed)
                return;
            var shares = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool queued = itself.Post(() =>
            {
                try
                {
                    itself.GetService<HashSpawnSystem>()?.ShareOnce(Respawns);
                    shares.TrySetResult();
                }
                catch (Exception exception)
                {
                    shares.TrySetException(exception);
                }
            });
            if (queued && !shares.Task.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Playfield " + place.ToString(CultureInfo.InvariantCulture) + " did not answer; no further phase of it is built.");
        }

        /// <summary>
        /// Shuffles a district's spawn points over its locations: another way each time the playfield is loaded, but the same
        /// in all phases that exist together. Who is moved finds the same monsters in the same places.
        /// </summary>
        internal Random ScatterOf(Playfield playfield, int district)
        {
            int place = playfield.PlaceId;
            int seed = !playfield.IsFurtherPhase && !_split.ContainsKey(place)
                ? _scatter.AddOrUpdate(place, _ => playfield.ScatterSeed, (_, _) => playfield.ScatterSeed)
                : _scatter.GetOrAdd(place, _ => playfield.ScatterSeed);
            return new Random(HashCode.Combine(seed, district));
        }

        /// <summary>
        /// <paramref name="created"/> was published a moment ago and has not ticked. When a further phase was begun while it
        /// was being built, neither knew of the other (<see cref="BeforeBuild"/> looks for a published one): it shares
        /// before anything spawns in it.
        /// </summary>
        internal void ShareFromFirstTick(Playfield created)
        {
            if (!created.IsFurtherPhase && Respawns.IsShared(created.PlaceId))
                created.Post(() => created.GetService<HashSpawnSystem>()?.ShareOnce(Respawns));
        }

        // ------------------------------------------------------------------ once a second

        internal void Tick(DateTime now)
        {
            if (Interlocked.Exchange(ref _ticking, 1) != 0)
                return;
            try
            {
                if (_split.IsEmpty && _rules?.SplitPlayfields.Count is null or 0)
                    return;
                Work(now);
            }
            catch (ObjectDisposedException)
            {
                // The server is stopping.
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Playfield phases failed.");
            }
            finally
            {
                Volatile.Write(ref _ticking, 0);
            }
        }

        void Work(DateTime now)
        {
            // Before the snapshot: a phase that is done meanwhile is in neither.
            var building = new HashSet<int>(_building.Keys);
            Dictionary<int, List<Phase>> places = Look(now, _manager.SnapshotPlayfields(), _manager.SnapshotPlayers());
            foreach (int place in _split.Keys)
                if (!building.Contains(place) && !_building.ContainsKey(place) && (!places.TryGetValue(place, out List<Phase>? loaded) || loaded.TrueForAll(phase => phase.Number == 1)))
                    _split.TryRemove(place, out _);

            lock (_sync)
            {
                foreach (Waiting waiting in _waiting.Values)
                    waiting.Wanted = false;
            }

            foreach ((int place, List<Phase> phases) in places)
            {
                PlayfieldSplitRule? rule = RuleOf(place);
                bool split = phases.Exists(phase => phase.Number > 1);
                if (split)
                    _split.TryAdd(place, 0);
                if (rule == null && !split)
                    continue;

                foreach (Phase phase in phases)
                    _counts[phase.Id] = phase.Count;
                Remember(place, phases, now);
                if (Paused)
                    continue;
                if (split)
                {
                    Merge(place, rule, phases, now);
                    WantTeamsTogether(rule, phases, now);
                    WantClosed(phases, now);
                    if (rule != null)
                        WantLessCrowded(rule, phases, now);
                }

                if (rule != null)
                    BuildAhead(place, rule, phases, now);
            }

            Forget(places, now);
            List<Waiting> next;
            lock (_sync)
            {
                foreach ((int characterId, Waiting waiting) in _waiting)
                    if (!waiting.Wanted && !waiting.Moving)
                        _waiting.Remove(characterId);
                next = _waiting.Values.Distinct().Where(waiting => !waiting.Moving).ToList();
            }

            foreach (Waiting waiting in next)
                waiting.Source.Post(() => Advance(waiting));
        }

        /// <summary>Who is where, for when they come back.</summary>
        void Remember(int place, List<Phase> phases, DateTime now)
        {
            lock (_sync)
            {
                foreach (Phase phase in phases)
                {
                    _bornUtc.TryAdd(phase.Id, now);
                    foreach (Player player in phase.Players)
                    {
                        int id = player.Identity.Instance;
                        DateTime since = _seen.TryGetValue((id, place), out var before) && before.Phase == phase.Id ? before.SinceUtc : now;
                        _seen[(id, place)] = (phase.Id, now, since);
                        if (_seats.TryGetValue(id, out var seat) && seat.Phase == phase.Id)
                            _seats.Remove(id);
                    }
                }
            }
        }

        void Forget(Dictionary<int, List<Phase>> places, DateTime now)
        {
            var loaded = new HashSet<int>();
            foreach (List<Phase> phases in places.Values)
                foreach (Phase phase in phases)
                    loaded.Add(phase.Id);
            foreach (int id in _counts.Keys)
                if (!loaded.Contains(id))
                    _counts.TryRemove(id, out _);
            foreach ((int id, DateTime at) in _movedUtc)
                if (now - at >= ReturnTime)
                    _movedUtc.TryRemove(id, out _);
            lock (_sync)
            {
                foreach ((int id, (_, DateTime until)) in _seats)
                    if (until <= now)
                        _seats.Remove(id);
                foreach ((var who, var seen) in _seen)
                    if (now - seen.SeenUtc >= ReturnTime)
                        _seen.Remove(who);
                foreach ((int id, var moves) in _teamMoves)
                    if (now - moves.AtUtc >= TeamMoveEvery * TeamMoves)
                        _teamMoves.Remove(id);
                foreach ((var who, var kills) in _kills)
                {
                    // The next phase with the same number is another one, and knows nothing of it.
                    foreach (string key in kills.Keys.ToArray())
                        if (kills[key].DueUtc <= now)
                            kills.Remove(key);
                        else if (!loaded.Contains(kills[key].Phase))
                            kills[key] = (kills[key].DueUtc, 0);
                    if (kills.Count == 0)
                        _kills.Remove(who);
                }

                foreach (int id in _closing.Keys)
                    if (!loaded.Contains(id))
                        _closing.Remove(id);
                foreach (int id in _closingSince.Keys)
                    if (!_closing.ContainsKey(id))
                        _closingSince.Remove(id);
                foreach (int id in _quietSince.Keys)
                    if (!loaded.Contains(id))
                        _quietSince.Remove(id);
                foreach (int id in _bornUtc.Keys)
                    if (!loaded.Contains(id))
                        _bornUtc.Remove(id);
            }
        }

        // ------------------------------------------------------------------ closing and opening phases

        void Merge(int place, PlayfieldSplitRule? rule, List<Phase> phases, DateTime now)
        {
            lock (_sync)
            {
                if (rule == null)
                {
                    // No longer split: everyone to the playfield itself.
                    if (phases[0].Number != 1)
                    {
                        Build(place, 1, now);
                        return;
                    }

                    foreach (Phase phase in phases)
                        if (phase.Number > 1)
                            Close(phase, phases[0], now);
                    SomeCloseInTime(phases, now);
                    return;
                }

                // The one a closing phase goes to is gone or closing itself.
                foreach (Phase phase in phases)
                {
                    if (!phase.Closing || !_closing.TryGetValue(phase.Id, out int into) || phases.Find(other => other.Id == into) is { Closing: false })
                        continue;
                    if (Fullest(phases, other => other != phase && !other.Closing && other.Count + phase.Count <= rule.At) is { } another)
                        _closing[phase.Id] = another.Id;
                    else
                        Reopen(phase);
                }

                if (phases.Exists(phase => phase.Closing))
                {
                    if (phases.TrueForAll(phase => phase.Closing || phase.Count >= rule.At)
                        && Fullest(phases, phase => phase.Closing) is { } needed)
                    {
                        Reopen(needed);
                        return;
                    }

                    if (SomeCloseInTime(phases, now))
                        return;
                }

                // The newest first, one at a time, and never phase 1.
                if (phases.FindLast(phase => !phase.Closing) is not { Number: > 1 } last)
                    return;
                bool spare = last.Count == 0 && phases.TrueForAll(phase => phase == last || phase.Closing || IsNearlyFull(phase, rule));
                if (spare)
                    _spare[last.Id] = 0;
                else
                    _spare.TryRemove(last.Id, out _);
                Phase? target = spare ? null : Fullest(phases, phase => phase != last && !phase.Closing && phase.Count + last.Count <= rule.MergeAtOrDefault);
                if (target == null)
                {
                    _quietSince.Remove(last.Id);
                    return;
                }

                DateTime since = _quietSince[last.Id] = _quietSince.GetValueOrDefault(last.Id, now);
                if (now - since >= QuietFor && now - _bornUtc.GetValueOrDefault(last.Id, now) >= OldEnough)
                    Close(last, target, now);
            }
        }

        /// <summary>Whether a closing phase still has time to empty. Those that had their time give up what is shared. Under the lock.</summary>
        bool SomeCloseInTime(List<Phase> phases, DateTime now)
        {
            bool inTime = false;
            foreach (Phase phase in phases)
            {
                if (!phase.Closing)
                    continue;
                if (now - _closingSince.GetValueOrDefault(phase.Id, now) < ClosingTime)
                    inTime = true;
                else
                {
                    Playfield late = phase.Playfield;
                    late.Post(() => late.GetService<HashSpawnSystem>()?.GiveUpStanding());
                }
            }

            return inTime;
        }

        static bool IsNearlyFull(Phase phase, PlayfieldSplitRule rule) => phase.Count >= (int)Math.Ceiling(rule.At * BuildAheadAt);

        void Close(Phase phase, Phase into, DateTime now)
        {
            if (phase.Closing)
                return;
            phase.Closing = true;
            _closing[phase.Id] = into.Id;
            _closingSince[phase.Id] = now;
            _spare.TryRemove(phase.Id, out _);
            SetClosing(phase, true);
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Phase {0} closes: its {1} player(s) go to {2}", phase.Id, phase.Count, into.Id));
        }

        void Reopen(Phase phase)
        {
            phase.Closing = false;
            _closing.Remove(phase.Id);
            _closingSince.Remove(phase.Id);
            _quietSince.Remove(phase.Id);
            SetClosing(phase, false);
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Phase {0} stays open", phase.Id));
        }

        static void SetClosing(Phase phase, bool closing)
        {
            Playfield playfield = phase.Playfield;
            playfield.Post(() => playfield.GetService<HashSpawnSystem>()?.SetClosing(closing));
        }

        void BuildAhead(int place, PlayfieldSplitRule rule, List<Phase> phases, DateTime now)
        {
            // A phase that closes can open again at once; nothing more is built while there is one.
            if (phases.Exists(phase => phase.Closing || !IsNearlyFull(phase, rule)) || phases.Count >= rule.Max)
                return;
            int number = 1;
            while (phases.Exists(phase => phase.Number == number))
                number++;
            lock (_sync)
                Build(place, number, now);
        }

        /// <summary>Under the lock.</summary>
        void Build(int place, int number, DateTime now)
        {
            if (_buildAfter.TryGetValue(place, out DateTime after) && now < after)
                return;
            if (!PhaseIds.TryCreate(place, number, out int id) || !_building.TryAdd(place, 0))
                return;
            _split.TryAdd(place, 0);
            _manager.BuildInBackground(id).ContinueWith(build =>
            {
                if (!build.IsCompletedSuccessfully)
                {
                    lock (_sync)
                        _buildAfter[place] = DateTime.UtcNow + BuildRetry;
                    _logger.Error(build.Exception?.GetBaseException() ?? new OperationCanceledException(), string.Format(CultureInfo.InvariantCulture,
                        "Phase {0} of playfield {1} could not be built; the playfield stays as it is for now", number, place));
                }

                _building.TryRemove(place, out _);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        // ------------------------------------------------------------------ who should be somewhere else

        void WantTeamsTogether(PlayfieldSplitRule? rule, List<Phase> phases, DateTime now)
        {
            var teams = new Dictionary<int, TeamSnapshot>();
            foreach (Phase phase in phases)
                foreach (Player player in phase.Players)
                    if (_manager.Teams.GetTeam(player) is { } team)
                        teams.TryAdd(team.TeamId, team);
            foreach (TeamSnapshot team in teams.Values)
            {
                Phase? target;
                lock (_sync)
                    target = TeamPhase(team, phases, except: 0, now);
                if (target == null)
                    continue;
                var apart = new List<(Phase From, List<Player> Members)>();
                int here = 0, away = 0;
                foreach (Phase phase in phases)
                {
                    List<Player> members = phase.Players.FindAll(player => team.MemberIds.Contains(player.Identity.Instance));
                    if (phase == target)
                        here = members.Count;
                    else if (members.Count > 0)
                    {
                        away += members.Count;
                        apart.Add((phase, members));
                    }
                }

                if (away == 0)
                    continue;
                // No room for those who are missing: the whole team to where there is, if there is.
                if (rule != null && !team.IsRaid && target.Count + away > rule.At + rule.TeamRoom
                    && Fullest(phases, phase => phase != target && !phase.Closing && phase.Count + here + away <= rule.At) is { } roomier)
                {
                    apart.RemoveAll(part => part.From == roomier);
                    apart.Add((target, target.Players.FindAll(player => team.MemberIds.Contains(player.Identity.Instance))));
                    target = roomier;
                }

                foreach ((Phase from, List<Player> members) in apart)
                    Want(from, target, members, Reason.Team, now);
            }
        }

        void WantClosed(List<Phase> phases, DateTime now)
        {
            foreach (Phase phase in phases)
            {
                if (!phase.Closing)
                    continue;
                int into;
                bool late;
                lock (_sync)
                {
                    into = _closing.GetValueOrDefault(phase.Id);
                    late = now - _closingSince.GetValueOrDefault(phase.Id, now) >= ClosingTime;
                }

                if (phases.Find(other => other.Id == into) is not { } target)
                    continue;
                foreach (List<Player> group in Groups(phase).Select(group => group.Players))
                    Want(phase, target, group, Reason.Closing, now, late);
            }
        }

        void WantLessCrowded(PlayfieldSplitRule rule, List<Phase> phases, DateTime now)
        {
            foreach (Phase crowded in phases)
            {
                int most = rule.At + rule.TeamRoom;
                if (crowded.Closing || crowded.Count <= most)
                    continue;
                // Back to At, the last to come first, whoever is alone before a team. A raid stays whole and where it is.
                int tooMany = crowded.Count - rule.At;
                IEnumerable<(List<Player> Players, bool Raid)> groups = Groups(crowded).Where(group => !group.Raid)
                    .OrderBy(group => group.Players.Count > 1).ThenByDescending(group => Since(group.Players[0]));
                foreach ((List<Player> players, _) in groups)
                {
                    if (tooMany <= 0)
                        break;
                    if (players.Count > tooMany || (players.Exists(player => now - Since(player) < ReturnTime && _movedUtc.ContainsKey(player.Identity.Instance))))
                        continue;
                    if (Fullest(phases, phase => phase != crowded && !phase.Closing && phase.Count + players.Count <= rule.At) is not { } target)
                        break;
                    Want(crowded, target, players, Reason.Crowded, now);
                    target.Count += players.Count;
                    tooMany -= players.Count;
                }
            }
        }

        DateTime Since(Player player)
        {
            lock (_sync)
                return _seen.TryGetValue((player.Identity.Instance, player.Playfield?.PlaceId ?? 0), out var seen) ? seen.SinceUtc : DateTime.MinValue;
        }

        /// <summary>The phase's players, those of one team together.</summary>
        List<(List<Player> Players, bool Raid)> Groups(Phase phase)
        {
            var groups = new List<(List<Player>, bool)>();
            var byTeam = new Dictionary<int, List<Player>>();
            foreach (Player player in phase.Players)
            {
                if (_manager.Teams.GetTeam(player) is not { } team)
                    groups.Add(([player], false));
                else if (byTeam.TryGetValue(team.TeamId, out List<Player>? members))
                    members.Add(player);
                else
                    groups.Add((byTeam[team.TeamId] = [player], team.IsRaid));
            }

            return groups;
        }

        void Want(Phase from, Phase to, List<Player> players, Reason reason, DateTime now, bool late = false)
        {
            if (from == to || players.Count == 0 || !IsUsable(from.Playfield) || !IsUsable(to.Playfield))
                return;
            lock (_sync)
            {
                if (reason == Reason.Team)
                    players = players.FindAll(player => TeamMovesLeft(player.Identity.Instance, now) >= (IsCounted(player) ? 0 : 1));
                // Somebody already on their way somewhere is left alone until they are there. The first wish counts:
                // a team member in a phase that closes goes to the team.
                players = players.FindAll(player => !_waiting.TryGetValue(player.Identity.Instance, out Waiting? other) || (!other.Moving && !other.Wanted));
                if (players.Count == 0)
                    return;
                Waiting? waiting = null;
                foreach (Player player in players)
                {
                    if (_waiting.TryGetValue(player.Identity.Instance, out Waiting? before) && !before.Wanted && !before.Moving
                        && ReferenceEquals(before.Source, from.Playfield) && ReferenceEquals(before.Destination, to.Playfield))
                    {
                        waiting = before;
                        break;
                    }
                }

                waiting ??= new Waiting { Source = from.Playfield, Destination = to.Playfield, Reason = reason, SinceUtc = now };
                waiting.Reason = reason;
                waiting.Late = late;
                waiting.Players = [.. players];
                waiting.Wanted = true;
                foreach (Player player in players)
                    _waiting[player.Identity.Instance] = waiting;
            }

            bool IsCounted(Player player) => _waiting.TryGetValue(player.Identity.Instance, out Waiting? before)
                && ReferenceEquals(before.Destination, to.Playfield) && before.Counted.Contains(player.Identity.Instance);
        }

        bool IsUsable(Playfield playfield) => !playfield.IsDisposed && !_manager.IsReloading(playfield.Identity.Instance)
            && _manager.TryGet(playfield.Identity.Instance, out Playfield? current) && ReferenceEquals(current, playfield);

        double TeamMovesLeft(int characterId, DateTime now)
            => _teamMoves.TryGetValue(characterId, out var moves)
                ? Math.Min(TeamMoves, moves.Left + ((now - moves.AtUtc) / TeamMoveEvery))
                : TeamMoves;

        void CountTeamMove(int characterId, DateTime now) => _teamMoves[characterId] = (TeamMovesLeft(characterId, now) - 1, now);

        // ------------------------------------------------------------------ the move, on the ticks of both phases

        /// <summary>On the source's tick, once a second for as long as the move is wanted.</summary>
        void Advance(Waiting waiting)
        {
            if (waiting.Moving || Paused || !IsUsable(waiting.Source) || !IsUsable(waiting.Destination))
                return;
            DateTime now = DateTime.UtcNow;
            Player[] players = [.. waiting.Players.Where(player => ReferenceEquals(player.Playfield, waiting.Source))];
            if (players.Length == 0)
                return;
            TimeSpan waited = now - waiting.SinceUtc;
            Player[] free = Free(players, now, out string? busy);
            waiting.Why = busy;
            if (waiting.Reason == Reason.Team && waited > TimeSpan.FromSeconds(5) && !waiting.Told)
            {
                waiting.Told = true;
                foreach (Player player in players)
                    Tell(player, "Your team is in another instance of this playfield. You will be moved to them as soon as you are free.");
            }

            if (free.Length == 0 || (free.Length < players.Length && waited < GroupWait))
            {
                Volatile.Write(ref waiting.WarmSinceTicks, 0);
                return;
            }

            long warmSince = Volatile.Read(ref waiting.WarmSinceTicks);
            bool warm = warmSince != 0 && now - new DateTime(warmSince, DateTimeKind.Utc) >= WarmTime;
            // A phase that should be empty by now goes on closing even where not everything is the same.
            bool ready = !waiting.Again && ((waiting.Clear && (waiting.Same || waiting.Late)) || (waiting.Reason == Reason.Team && waited >= TeamWait));
            // EXPLOIT guard: what they killed is dead there first, and then they come. Looked at now and taken away on
            // arrival, somebody could have stepped up to it in between.
            var kills = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            CollectKills(free, waiting.Source.PlaceId, kills);
            bool take = false;
            if (warm && ready && kills.Count > 0)
            {
                Dictionary<string, DateTime>? taken = waiting.Taken;
                foreach ((string key, DateTime due) in kills)
                    take |= taken == null || !taken.TryGetValue(key, out DateTime until) || until < due;
            }

            if (warm && !ready)
            {
                waiting.Why = waiting.Again ? "something they killed can be killed again there" : waiting.Clear ? "it is not the same there (" + waiting.Differs + ")" : "something hostile is there";
                if (waiting is { Again: true, Reason: Reason.Team, ToldWhy: false })
                {
                    waiting.ToldWhy = true;
                    foreach (Player player in free)
                        Tell(player, "Something you killed here can still be killed where your team is. You will be moved to them when it is dead there too, or when it is back here.");
                }
            }

            if (warm && ready && !take)
            {
                waiting.Moving = true;
                string? why = PhaseMove.TryBegin(waiting.Source, waiting.Destination, free, now, _logger,
                    (move, calledOff) => Finished(waiting, move, calledOff));
                if (why == null)
                    return;
                waiting.Why = why;
                waiting.Moving = false;
            }

            // What is looked at from here on is what their clients show them at this moment.
            var positions = new Vector3[free.Length];
            for (int i = 0; i < free.Length; i++)
                positions[i] = new Vector3(free[i].Position.x, free[i].Position.y, free[i].Position.z);
            var deaths = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var standing = new HashSet<string>(StringComparer.Ordinal);
            waiting.Source.GetService<HashSpawnSystem>()?.CollectAround(free, deaths, standing);
            CollectKills(free, waiting.Source.PlaceId, deaths);
            waiting.Destination.Post(() => MakeReady(waiting, free, positions, deaths, standing, kills, take));
        }

        /// <summary>Those who can go now, without anyone who waits on one who can't.</summary>
        static Player[] Free(Player[] players, DateTime now, out string? busy)
        {
            busy = null;
            Player[] free = players;
            while (true)
            {
                var still = new List<Player>(free.Length);
                foreach (Player player in free)
                {
                    string? why = PhaseEligibility.WhyNot(player, free, now);
                    if (why == null)
                        still.Add(player);
                    else
                        busy ??= why;
                }

                if (still.Count == free.Length || still.Count == 0)
                    return [.. still];
                free = [.. still];
            }
        }

        /// <summary>On the destination's tick: the place wakes up, and is looked over.</summary>
        void MakeReady(Waiting waiting, Player[] players, Vector3[] positions, Dictionary<string, DateTime> deaths, HashSet<string> standing,
            Dictionary<string, DateTime> kills, bool take)
        {
            Playfield playfield = waiting.Destination;
            if (playfield.GetService<PlayfieldLocality>() is not { } locality)
                return;
            bool clear = true;
            HashSpawnSystem? spawns = playfield.GetService<HashSpawnSystem>();
            var near = new List<NpcCharacter>();
            for (int i = 0; i < positions.Length; i++)
            {
                locality.WarmFor(positions[i], 3);
                if (!clear)
                    continue;
                near.Clear();
                locality.CollectNear(positions[i], ClearRadius, near);
                foreach (NpcCharacter npc in near)
                {
                    if (IsThreat(npc, players[i], positions[i]) && spawns?.GoesWith(npc, deaths) != true)
                    {
                        clear = false;
                        break;
                    }
                }
            }

            (string? differs, bool again) = spawns?.Compare(deaths, standing, kills) ?? default;
            if (take && !again)
            {
                spawns?.TakeDeaths(kills);
                waiting.Taken = kills;
                // EXPLOIT guard: whoever calls it off now has used the move all the same, or they could take the bosses
                // away here as often as they like.
                if (waiting.Reason == Reason.Team)
                {
                    DateTime now = DateTime.UtcNow;
                    lock (_sync)
                    {
                        foreach (Player player in players)
                        {
                            CountTeamMove(player.Identity.Instance, now);
                            waiting.Counted.Add(player.Identity.Instance);
                        }
                    }
                }
            }

            (waiting.Differs, waiting.Clear, waiting.Same, waiting.Again) = (differs, clear, differs == null, again);
            Interlocked.CompareExchange(ref waiting.WarmSinceTicks, DateTime.UtcNow.Ticks, 0);
        }

        static bool IsThreat(NpcCharacter npc, Player player, Vector3 position)
        {
            if (npc.IsDead || npc.PetOwner != null || npc.HasFeature(NpcFeature.Passive) || npc.HasFeature(NpcFeature.NoFightBack)
                || !NpcAiRules.IsProximityHostile(npc.Stats.GetOrZero(CharacterStat.BreedHostility))
                || !npc.Attackable)
                return false;
            double dx = npc.Position.x - position.x, dy = npc.Position.y - position.y, dz = npc.Position.z - position.z;
            return (dx * dx) + (dy * dy) + (dz * dz) <= ClearRadius * ClearRadius;
        }

        /// <summary>On either tick, when the move is over or was called off.</summary>
        void Finished(Waiting waiting, PhaseMove move, string? calledOff)
        {
            DateTime now = DateTime.UtcNow;
            lock (_sync)
            {
                foreach (Player player in move.Players)
                {
                    int id = player.Identity.Instance;
                    if (calledOff == null)
                    {
                        _movedUtc[id] = now;
                        _seen[(id, waiting.Destination.PlaceId)] = (waiting.Destination.Identity.Instance, now, now);
                        KillsHoldIn(id, waiting.Destination.PlaceId, waiting.Destination.Identity.Instance);
                        if (waiting.Reason == Reason.Team && !waiting.Counted.Contains(id))
                            CountTeamMove(id, now);
                    }
                }

                foreach (Player player in waiting.Players)
                    if (_waiting.TryGetValue(player.Identity.Instance, out Waiting? still) && ReferenceEquals(still, waiting))
                        _waiting.Remove(player.Identity.Instance);
            }

            waiting.Why = calledOff;
            waiting.Moving = false;
        }

        static void Tell(Player player, string text)
            => player.Session?.Send(new ChatTextMessage { Identity = player.Identity, Text = text, Unknown1 = 0, Unknown2 = 0 });

        // ------------------------------------------------------------------ staff

        /// <summary>One line per phase of the playfield, for staff.</summary>
        internal IReadOnlyList<string> Describe(int place)
        {
            DateTime now = DateTime.UtcNow;
            List<Phase> phases = Look(place, now);
            PlayfieldSplitRule? rule = RuleOf(place);
            var lines = new List<string>
            {
                rule == null
                    ? "Playfield " + place.ToString(CultureInfo.InvariantCulture) + " is not split."
                    : string.Format(CultureInfo.InvariantCulture, "Playfield {0}: split at {1} players, at most {2} phases, merged at {3}.",
                        place, rule.At, rule.Max, rule.MergeAtOrDefault)
            };
            foreach (Phase phase in phases)
            {
                int linkDead = phase.Players.Count(player => player.ConnectionPhase == PlayerConnectionPhase.LinkDead);
                lines.Add(string.Format(CultureInfo.InvariantCulture, "  {0}: {1} player(s){2}{3} (id {4})", phase.Number, phase.Count,
                    linkDead > 0 ? " and " + linkDead + " without a connection" : string.Empty, phase.Closing ? ", closing" : string.Empty, phase.Id));
            }

            lock (_sync)
            {
                foreach (Waiting waiting in _waiting.Values.Distinct().Where(waiting => waiting.Source.PlaceId == place))
                    lines.Add(string.Format(CultureInfo.InvariantCulture, "  waiting to go from {0} to {1} ({2}): {3}{4}",
                        PhaseIds.NumberOf(waiting.Source.Identity.Instance), PhaseIds.NumberOf(waiting.Destination.Identity.Instance), waiting.Reason,
                        string.Join(", ", waiting.Players.Select(player => player.Name)), waiting.Why == null ? string.Empty : ": " + waiting.Why));
            }

            return lines;
        }

        /// <summary>
        /// Staff: moves <paramref name="player"/> to phase <paramref name="number"/> of the playfield they are on, as anybody
        /// is moved. Returns why not, or null. On the player's tick.
        /// </summary>
        internal string? MoveStaff(Player player, int number)
        {
            if (player.Playfield is not { } here)
                return "You are on no playfield.";
            if (number == PhaseIds.NumberOf(here.Identity.Instance))
                return "You are in phase " + number.ToString(CultureInfo.InvariantCulture) + " already.";
            if (!PhaseIds.TryCreate(here.PlaceId, number, out int id) || !_manager.TryGet(id, out Playfield? there) || there == null
                || !IsUsable(there) || !IsUsable(here))
                return "There is no phase " + number.ToString(CultureInfo.InvariantCulture) + " of this playfield.";
            return PhaseMove.TryBegin(here, there, [player], DateTime.UtcNow, _logger, (move, calledOff) =>
            {
                if (calledOff == null)
                {
                    lock (_sync)
                        _seen[(player.Identity.Instance, there.PlaceId)] = (id, DateTime.UtcNow, DateTime.UtcNow);
                }
            }) is { } why ? "Not now: " + why + "." : null;
        }
    }
}
