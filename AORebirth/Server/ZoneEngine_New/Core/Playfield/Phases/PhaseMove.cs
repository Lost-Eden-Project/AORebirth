namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Modules;
    using ZoneEngine_New.Core.Playfield.Locality;

    /// <summary>
    /// Moves a few players, with their pets, their dropped items and the remains only they have a claim on, from one phase
    /// of a playfield to another, to the spot they stand on, without a loading screen: their clients only see the others
    /// around them go and come. The same objects move; nothing is saved, loaded or built again, so there is no second copy
    /// of anything at any time.
    /// <para>
    /// It starts on the source's tick, when everyone is free (<see cref="PhaseEligibility"/>). Their clients' messages are
    /// held from there on and the departure is queued behind what was already waiting, so everything sent before it is done
    /// before it. The departure takes everyone off the source and makes the destination their playfield in one go, with the
    /// arrival already first in line there; the arrival, on the destination's tick, registers them and lets the held
    /// messages go. In between no tick owns them (<see cref="Character.IsPhasing"/>). Neither tick ever waits for the other.
    /// </para>
    /// <para>
    /// Only the departure can be called off; once everyone has left, they arrive, even in a playfield that is closing
    /// (<see cref="OnClosing"/>), which then saves and logs them out like everybody else on it.
    /// </para>
    /// </summary>
    internal sealed class PhaseMove
    {
        enum Stage { Waiting, Left, Done }

        readonly object _sync = new();
        readonly Playfield _source;
        readonly Playfield _destination;
        readonly IReadOnlyList<Player> _players;
        readonly IZoneLogger _logger;
        readonly Action<PhaseMove, string?>? _finished;
        Stage _stage;
        List<Dynel> _group = new();
        List<(Player Recipient, ulong Source)> _kept = new();

        /// <summary>What was killed around them where they come from, and what of a kind they killed anywhere on the playfield.</summary>
        readonly Dictionary<string, DateTime> _deaths = new(StringComparer.Ordinal);

        /// <summary>Everyone is the destination's: whatever fails after that, they arrive.</summary>
        bool _handedOver;

        PhaseMove(Playfield source, Playfield destination, IReadOnlyList<Player> players, IZoneLogger logger,
            Action<PhaseMove, string?>? finished)
        {
            _source = source;
            _destination = destination;
            _players = players;
            _logger = logger;
            _finished = finished;
        }

        internal Playfield Source => _source;

        internal Playfield Destination => _destination;

        internal IReadOnlyList<Player> Players => _players;

        /// <summary>
        /// Starts moving <paramref name="players"/> from <paramref name="source"/>, on its tick. Returns what keeps them
        /// there, or null when the move has begun. <paramref name="finished"/> is then called once, with null when they
        /// arrived and the reason when they did not leave after all, on whichever tick that was; it must not take a lock
        /// that is held while this is called.
        /// </summary>
        internal static string? TryBegin(Playfield source, Playfield destination, IReadOnlyList<Player> players,
            DateTime nowUtc, IZoneLogger logger, Action<PhaseMove, string?>? finished = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentNullException.ThrowIfNull(players);
            source.RequireTick();
            if (ReferenceEquals(source, destination) || source.PlaceId != destination.PlaceId || source.ResourceId != destination.ResourceId)
                throw new ArgumentException("Players are only moved between phases of one playfield.", nameof(destination));
            if (players.Count == 0)
                return "nobody to move";

            // Everyone is asked, so that everyone's wait runs at the same time.
            string? busy = null;
            foreach (Player player in players)
            {
                string? why = ReferenceEquals(player.Playfield, source) ? PhaseEligibility.WhyNot(player, players, nowUtc) : "not here";
                busy ??= why;
            }

            if (busy != null)
                return busy;
            if (PhaseEligibility.CollectBelongings(source, players, nowUtc, new List<Dynel>()) is { } holds)
                return holds;

            var move = new PhaseMove(source, destination, players, logger, finished);
            if (!source.TryJoin(move))
                return "the playfield is closing";
            if (!destination.TryJoin(move))
            {
                source.Forget(move);
                return "the other phase is closing";
            }

            foreach (Player player in players)
                player.Phase.HoldInput();
            // Behind everything these players' clients sent before.
            if (!source.Post(move.Depart))
                move.CallOff("the playfield is closing");
            return null;
        }

        void Depart()
        {
            _source.RequireTick();
            string? calledOff;
            lock (_sync)
            {
                if (_stage != Stage.Waiting)
                    return;
                try
                {
                    calledOff = Leave();
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Phase move failed in playfield " + _source.Identity.Instance.ToString(CultureInfo.InvariantCulture));
                    calledOff = _handedOver ? null : "failed";
                }

                if (calledOff == null)
                    _stage = Stage.Left;
            }

            if (calledOff != null)
                CallOff(calledOff);
        }

        /// <summary>Everyone leaves together or nobody does. Returns why not.</summary>
        string? Leave()
        {
            DateTime now = DateTime.UtcNow;
            foreach (Player player in _players)
            {
                if (!ReferenceEquals(player.Playfield, _source))
                    return "left";
                if (PhaseEligibility.WhatHolds(player, _players, now) is { } why)
                    return why;
            }

            var belongings = new List<Dynel>();
            if (PhaseEligibility.CollectBelongings(_source, _players, now, belongings) is { } holds)
                return holds;

            // Pets first, as on a zone change: whoever sees them arrive sees the pet's owner right after.
            var group = new List<Dynel>(belongings);
            foreach (Player player in _players)
                group.AddRange(player.OwnedPets.All);
            group.AddRange(_players);
            bool ComesAlong(Identity identity)
            {
                foreach (Dynel dynel in group)
                    if (dynel.Identity == identity)
                        return true;
                return false;
            }

            DynelRegistry registry = _source.GetRequiredService<DynelRegistry>();
            PlayfieldLocality locality = _source.GetRequiredService<PlayfieldLocality>();
            WorldSimulation.PlayfieldWorldSimulation? world = _source.WorldAccess.Instance;

            _deaths.Clear();
            _source.GetService<HashSpawnSystem>()?.CollectAround(_players, _deaths);
            _source.GetService<PlayfieldManager>()?.Phases?.CollectKills(_players, _source.PlaceId, _deaths);

            // Up to here nothing has changed. What follows is this playfield's own bookkeeping, undone by PutBack.
            try
            {
                foreach (Player player in _players)
                    ModuleHooks.PlayerLeaving(_source, player);
                foreach (Dynel dynel in group)
                {
                    if (dynel is not Character character)
                        continue;
                    _source.SettleRebase(character);
                    if (character is NpcCharacter pet)
                    {
                        pet.Pet?.ChangePhase(ComesAlong);
                        pet.Brain?.DropEngagement();
                    }
                }

                foreach (Player player in _players)
                {
                    player.CallOffAttack();
                    if (player.Target.Instance != 0 && !ComesAlong(player.Target))
                        player.SetTarget(Identity.None);
                    foreach (Identity known in player.Inventory.KnownLootIdentities())
                        if (!ComesAlong(known) && registry.TryGet(known, out Dynel? loot) && loot is LootableDynel lootable)
                            lootable.ReleaseClientHandle(player);
                }

                foreach (Dynel dynel in group)
                    (dynel as LootableDynel)?.ReleaseClientHandlesExcept(ComesAlong);

                foreach (Dynel dynel in group)
                    if (dynel is Character character)
                        character.IsPhasing = true;
                _kept = locality.DepartTogether(group);
                foreach (Dynel dynel in group)
                    registry.UnregisterExact(dynel);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Phase move could not leave playfield " + _source.Identity.Instance.ToString(CultureInfo.InvariantCulture)
                    + "; everyone stays");
                PutBack(group);
                return "failed";
            }

            _group = group;
            // First in line there before anyone can find the players there.
            if (!_destination.Post(Arrive) && !_destination.IsDisposed)
            {
                PutBack(group);
                return "the other phase takes no one";
            }

            // The change of hands: from here on work for them from any thread queues over there, behind the arrival. A
            // destination that began to close meanwhile still takes them in (OnClosing waits for this method).
            _handedOver = true;
            foreach (Dynel dynel in group)
                dynel.Playfield = _destination;

            foreach (Dynel dynel in group)
            {
                if (dynel is Player player)
                {
                    world?.DropCharacterTriggerMemory(player.Identity.Instance);
                    ModuleHooks.PlayerLeft(_source, player);
                }
                else if (dynel is NpcCharacter pet)
                    ModuleHooks.NpcDespawned(_source, pet);
            }

            return null;
        }

        /// <summary>The departure broke off half way: whatever had gone is registered here again, and everyone is shown anew.</summary>
        void PutBack(List<Dynel> group)
        {
            DynelRegistry registry = _source.GetRequiredService<DynelRegistry>();
            foreach (Dynel dynel in group)
            {
                dynel.Playfield = _source;
                registry.Register(dynel);
                if (dynel is Character character)
                    character.IsPhasing = false;
            }

            _source.GetRequiredService<PlayfieldLocality>().ArriveTogether(group, _kept);
        }

        void Arrive()
        {
            lock (_sync)
            {
                if (_stage != Stage.Left)
                    return;
                _stage = Stage.Done;
                DynelRegistry registry = _destination.GetRequiredService<DynelRegistry>();
                try
                {
                    Enter(registry);
                }
                catch (Exception exception)
                {
                    // They belong here now, whatever went wrong: registered and saved, and their clients load in again.
                    _logger.Error(exception, "Phase move failed on arrival in playfield "
                        + _destination.Identity.Instance.ToString(CultureInfo.InvariantCulture));
                    Recover(registry);
                }
            }

            Finish(null);
        }

        void Enter(DynelRegistry registry)
        {
            DateTime now = DateTime.UtcNow;
            try
            {
                _destination.GetService<HashSpawnSystem>()?.TakeDeaths(_deaths);
            }
            catch (Exception exception)
            {
                // They arrive all the same, and find alive what they killed.
                _logger.Error(exception, "Deaths could not be carried into phase " + _destination.Identity.Instance.ToString(CultureInfo.InvariantCulture));
            }

            foreach (Dynel dynel in _group)
                registry.Register(dynel);

            WorldSimulation.PlayfieldWorldSimulation? world = _destination.WorldAccess.Instance;
            foreach (Dynel dynel in _group)
            {
                if (dynel is not Character character)
                    continue;
                character.Motor.CarryTo(_source, _destination);
                if (character is not Player player)
                    continue;
                player.Logger = _destination.PlayerLogger;
                // The pads and borders the player stands in were entered in the other phase.
                world?.LandCharacter(player.Identity.Instance, player.Position);
                BankAccess.CarryTo(player, _destination);
                player.ContinueMovementOn(_destination);
                player.Phase.StartProtection(now);
                player.Phase.FreeSinceUtc = null;
            }

            foreach (Dynel dynel in _group)
                if (dynel is Character character)
                    character.IsPhasing = false;

            // The doors first: the characters behind them come next.
            foreach (Player player in _players)
                if (player.Session is { } session)
                    world?.Doors.SendStates(session);
            _destination.GetRequiredService<PlayfieldLocality>().ArriveTogether(_group, _kept);

            foreach (Dynel dynel in _group)
            {
                if (dynel is Player player)
                    ModuleHooks.PlayerEntered(_destination, player);
                else if (dynel is NpcCharacter pet)
                    ModuleHooks.NpcSpawned(_destination, pet);
            }

            _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Phase move from {0} to {1}: players={2} with={3}", _source.Identity.Instance, _destination.Identity.Instance,
                string.Join(',', System.Linq.Enumerable.Select(_players, player => player.Identity.Instance)), _group.Count - _players.Count));
        }

        void Recover(DynelRegistry registry)
        {
            foreach (Dynel dynel in _group)
            {
                registry.Register(dynel);
                if (dynel is Character character)
                    character.IsPhasing = false;
            }

            SpawnService spawn = _destination.GetRequiredService<SpawnService>();
            foreach (Player player in _players)
            {
                try
                {
                    spawn.LogoutPlayer(player);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Logout after a failed phase move failed for character "
                        + player.Identity.Instance.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        /// <summary>
        /// <paramref name="closing"/>, under its tick lock, is going away. Whoever has left for it arrives, to be logged out
        /// with the rest; whoever has not left does not.
        /// </summary>
        internal void OnClosing(Playfield closing)
        {
            // Looked at and called off in one: between the two the departure would find the destination closed, go there all
            // the same, and nobody would take them in.
            bool left;
            lock (_sync)
            {
                left = _stage == Stage.Left;
                if (_stage == Stage.Waiting)
                    _stage = Stage.Done;
                else if (!left)
                    return;
            }

            if (!left)
                Finish("a phase is closing");
            else if (ReferenceEquals(closing, _destination))
                Arrive();
        }

        void CallOff(string why)
        {
            lock (_sync)
            {
                if (_stage != Stage.Waiting)
                    return;
                _stage = Stage.Done;
            }

            Finish(why);
        }

        void Finish(string? why)
        {
            _source.Forget(this);
            _destination.Forget(this);
            foreach (Player player in _players)
                player.Phase.ReleaseInput();
            _finished?.Invoke(this, why);
        }
    }
}
