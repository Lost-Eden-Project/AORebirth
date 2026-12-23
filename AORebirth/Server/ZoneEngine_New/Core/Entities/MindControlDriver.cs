namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;

    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// What a player does while Mind Control (53232: Warped Mind 288050, Harvested Mind 284263) runs on it. As retail
    /// (captures 2026-12-05 Control Leech and 2026-12-20 Father Time): StopFight, then an Attack on a teammate, whom it runs
    /// after (FollowTarget), hits with its weapons and casts its own hostile nanos on, about one every 5 s; its pets attack
    /// the same teammate. With no teammate in sight it stands idle until one is. Only the nano's end stops it, with a
    /// StopFight.
    /// <para>
    /// EXPLOIT guard: the server alone picks the target. <see cref="Helpers.CombatRules.CanAttack"/> lets a controlled
    /// player attack <see cref="Target"/> and nobody else, and the player's own attack, special, perk, cast, stop and pet
    /// orders are refused meanwhile, so control is never a way to choose which teammate gets hurt.
    /// </para>
    /// </summary>
    public sealed class MindControlDriver
    {
        /// <summary>How far a controlled player looks for a teammate to attack.</summary>
        public const float SightRange = 40f;

        static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(0.5);
        static readonly TimeSpan RepathInterval = TimeSpan.FromSeconds(1.5);

        /// <summary>Retail's forced casts start 1 to 3 s in and come about 5 s apart.</summary>
        static readonly TimeSpan FirstCastDelay = TimeSpan.FromSeconds(1.5);
        static readonly TimeSpan CastInterval = TimeSpan.FromSeconds(5);
        static readonly TimeSpan CastRetryInterval = TimeSpan.FromSeconds(1);

        /// <summary>A teammate that moved less than this since the last path needs no new one.</summary>
        const double RepathMeters = 1.0;

        /// <summary>How many nanos deep a forced cast's children are checked.</summary>
        const int ChildDepth = 3;

        readonly Player _player;
        readonly List<Player> _nearby = new();

        /// <summary>The player's nanos a forced cast may use, read once per control (each read builds its template).</summary>
        readonly List<NanoSpell> _nanos = new();

        bool _running;
        bool _pathing;
        Vector3? _pathedTo;
        DateTime _nextLookUtc;
        DateTime _nextPathUtc;
        DateTime _nextCastUtc;

        internal MindControlDriver(Player player) => _player = player;

        /// <summary>The teammate being attacked; <see cref="Identity.None"/> when idle or not controlled.</summary>
        public Identity Target { get; private set; } = Identity.None;

        /// <summary>
        /// EXPLOIT guard: true while something the player asked for itself runs (an item, a perk queued before the control).
        /// <see cref="Helpers.CombatRules.CanAttack"/> refuses the teammate to it: only the forced attack may hurt them.
        /// </summary>
        internal bool OwnOrderRunning { get; private set; }

        internal bool RunOwnOrder(Func<bool> order)
        {
            bool outer = OwnOrderRunning;
            OwnOrderRunning = true;
            try
            {
                return order();
            }
            finally
            {
                OwnOrderRunning = outer;
            }
        }

        internal void Tick(DateTime nowUtc)
        {
            if (!_player.IsMindControlled || _player.IsDead)
            {
                if (_running)
                    End();
                return;
            }

            if (!_running)
            {
                _running = true;
                _nextLookUtc = nowUtc;
                _nextCastUtc = nowUtc + FirstCastDelay;
                CollectNanos();
                // The player was running (or on a /follow) when it landed: its client's stop is no longer heard.
                bool following = _player.Motor.FollowTarget != null;
                _player.Motor.EndFollow();
                if (_player.Motor.StopForRoot() || following)
                    NpcFollowTarget.AnnounceStop(_player, _player.Position);
            }

            Player? target = ResolveTarget();
            if (target == null)
            {
                Release();
                if (nowUtc < _nextLookUtc)
                    return;
                _nextLookUtc = nowUtc + LookInterval;
                target = FindTeammate(nowUtc);
                if (target == null)
                    return;
                Target = target.Identity;
            }

            // Also after anything that cleared the fight (a zone change, a target that died and came back).
            if (_player.FightingTarget != Target)
            {
                _player.StartFighting(Target, 0);
                // Refused (combat restricted) it is asked again next tick: that must not lift the re-path throttle.
                if (_player.FightingTarget == Target)
                    _nextPathUtc = nowUtc;
            }

            _player.Playfield?.GetService<PetService>()?.AttackForMindControl(_player, Target);

            Approach(target, nowUtc);
            if (nowUtc >= _nextCastUtc)
                _nextCastUtc = nowUtc + (TryCast(target, nowUtc) ? CastInterval : CastRetryInterval);
        }

        /// <summary>The chosen teammate while still here, alive and a teammate. Lost sight does not lose it: it is chased.</summary>
        Player? ResolveTarget()
        {
            if (Target.Instance == 0 || _player.Playfield is not { } playfield
                || !playfield.GetRequiredService<DynelRegistry>().TryGet(Target, out Dynel? dynel)
                || dynel is not Player target)
                return null;
            return IsEligible(target, DateTime.UtcNow) ? target : null;
        }

        /// <summary>The nearest teammate in sight.</summary>
        Player? FindTeammate(DateTime nowUtc)
        {
            if (_player.Playfield is not { } playfield || _player.InZoneInGrace(nowUtc))
                return null;

            playfield.GetRequiredService<PlayfieldLocality>().CollectNearby(_player, SightRange, _nearby);
            Player? nearest = null;
            double nearestDistance = SightRange;
            for (int i = 0; i < _nearby.Count; i++)
            {
                Player candidate = _nearby[i];
                if (!IsEligible(candidate, nowUtc))
                    continue;
                double distance = _player.GetEdgeDistanceTo(candidate);
                if (distance > nearestDistance || !_player.HasLineOfSightTo(candidate))
                    continue;
                nearest = candidate;
                nearestDistance = distance;
            }

            _nearby.Clear();
            return nearest;
        }

        bool IsEligible(Player candidate, DateTime nowUtc)
            => !ReferenceEquals(candidate, _player) && !candidate.IsDead
                && ReferenceEquals(candidate.Playfield, _player.Playfield)
                && !candidate.HiddenFromPlayers && !candidate.InZoneInGrace(nowUtc)
                && (candidate.ActionRestrictionFlags & Helpers.ActionRestrictionFlags.CantBeAttacked) == 0
                && _player.Playfield?.GetService<TeamService>()?.AreTeammates(_player, candidate) == true;

        /// <summary>
        /// Runs at the target until a weapon reaches it and it is in sight: a gun shoots from where it stands, a blade
        /// closes in. Rooted, stunned or casting it stays put.
        /// </summary>
        void Approach(Player target, DateTime nowUtc)
        {
            if (_player.IsRooted || _player.IsCastingNano
                || (_player.GetEdgeDistanceTo(target) <= WeaponReach() && _player.HasLineOfSightTo(target)))
            {
                StopRunning();
                return;
            }

            if (nowUtc < _nextPathUtc)
                return;
            if (_pathing && _player.Motor.HasPath && _pathedTo is { } last && Flat(last, target.Position) < RepathMeters)
                return;

            _nextPathUtc = nowUtc + RepathInterval;
            Vector3 at = target.Position;
            _pathedTo = new Vector3(at.x, at.y, at.z);
            _pathing = true;
            _player.Motor.NavigateTo(_pathedTo);

            MsgVector3[] ahead = _player.Motor.CopyRemainingWaypoints();
            var waypoints = new List<Vector3>(ahead.Length);
            foreach (MsgVector3 point in ahead)
                waypoints.Add(new Vector3(point.X, point.Y, point.Z));
            NpcFollowTarget.AnnounceCoordinatePath(_player, _player.Position, waypoints);
        }

        double WeaponReach()
        {
            double reach = 0;
            foreach (CharacterWeapon weapon in _player.Weapons.Values)
            {
                if (weapon != null)
                    reach = Math.Max(reach, weapon.GetAttackRange());
            }

            return reach > 0 ? reach : CharacterWeapon.DefaultMeleeAttackRange;
        }

        void StopRunning()
        {
            if (!_pathing)
                return;
            _pathing = false;
            _pathedTo = null;
            _player.Motor.ClearPath();
            NpcFollowTarget.AnnounceStop(_player, _player.Position);
        }

        /// <summary>One of the player's own hostile nanos on the target, a random one that can be cast now.</summary>
        bool TryCast(Player target, DateTime nowUtc)
        {
            if (_nanos.Count == 0 || _player.IsCastingNano || _player.IsStunned || _player.IsInNanoRecharge(nowUtc)
                || !_player.HasLineOfSightTo(target))
                return false;

            int start = Random.Shared.Next(_nanos.Count);
            for (int i = 0; i < _nanos.Count; i++)
            {
                NanoSpell spell = _nanos[(start + i) % _nanos.Count];
                if (NanoRuntime.CanPlayerStartCast(_player, spell, target, nowUtc))
                    return NanoRuntime.TryStartCast(_player, spell.Id, target.Identity, nowUtc) == NanoCastRefusal.None;
            }

            return false;
        }

        void CollectNanos()
        {
            _nanos.Clear();
            foreach (int nanoId in _player.UploadedNanoIds)
            {
                if (NanoRuntime.TryGetSpell(_player, nanoId, out NanoSpell? spell)
                    && spell!.IsHostile && !spell.IsSelfOnly && !BringsSomething(spell, ChildDepth))
                    _nanos.Add(spell);
            }
        }

        /// <summary>
        /// EXPLOIT guard: a forced cast never makes items or creatures, nor passes control on, itself or through a nano it
        /// casts (<paramref name="depth"/> levels down).
        /// </summary>
        bool BringsSomething(NanoSpell spell, int depth)
        {
            foreach (List<ItemSpell> functions in spell.SpellList.Values)
            {
                foreach (ItemSpell function in functions)
                {
                    if ((FunctionType)function.FunctionType is FunctionType.SpawnMonster2 or FunctionType.SpawnMonsterRot
                        or FunctionType.SpawnItem or FunctionType.SummonPet or FunctionType.MindControl)
                        return true;
                    if (depth > 0 && CastsNano((FunctionType)function.FunctionType)
                        && function.TryReadInt(0, out int childId) && childId > 0 && childId != spell.Id
                        && NanoRuntime.TryGetSpell(_player, childId, out NanoSpell? child)
                        && BringsSomething(child!, depth - 1))
                        return true;
                }
            }

            return false;
        }

        static bool CastsNano(FunctionType function)
            => function is FunctionType.CastNano or FunctionType.CastNanoIfPossible
                or FunctionType.CastNanoIfPossibleOnFightTarget or FunctionType.AreaCastNano
                or FunctionType.TeamCastNano or FunctionType.PlayfieldNano or FunctionType.CastOnPets;

        /// <summary>The target is gone: the fight with it ends, for the pets too, until another teammate is in sight.</summary>
        void Release()
        {
            StopRunning();
            if (Target.Instance == 0)
                return;

            Identity released = Target;
            Target = Identity.None;
            _player.Playfield?.GetService<PetService>()?.EndMindControlAttack(_player, released);
            if (_player.FightingTarget.Instance == 0)
                return;
            _player.SetFightingTarget(Identity.None);
            _player.Cell?.Announce(new StopFightMessage { Identity = _player.Identity, Unknown1 = 1 });
        }

        void End()
        {
            _running = false;
            _nanos.Clear();
            // A nano still being cast at the teammate would only be refused as it lands.
            if (Target.Instance != 0 && _player.PendingCast is { } cast && cast.Target == Target)
                NanoRuntime.InterruptCast(_player);
            Release();
            _player.Motor.EndMindControl();
        }

        static double Flat(Vector3 from, Vector3 to)
        {
            double dx = from.x - to.x;
            double dz = from.z - to.z;
            return Math.Sqrt((dx * dx) + (dz * dz));
        }
    }
}
