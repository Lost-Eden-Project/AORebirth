namespace ZoneEngine_New.Core.Ai
{
    using System;
    using System.Collections.Generic;

    using GroveGames.BehaviourTree;
    using GroveGames.BehaviourTree.Nodes;
    using GroveGames.BehaviourTree.Nodes.Composites;
    using GroveGames.BehaviourTree.Nodes.Decorators;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A summoned pet's behaviour, most urgent first: leave when its owner is gone or its time is up; hold still while
    /// waiting for a logged-out owner; rejoin a
    /// player owner it is too far from (or cannot walk to); fight the enemy it has picked; hold still while
    /// told to wait; otherwise follow its owner in formation.
    /// </summary>
    sealed class PetBehaviourTree : BehaviourTree
    {
        readonly NpcBrain _brain;

        public PetBehaviourTree(IRoot root, NpcBrain brain)
            : base(root)
        {
            _brain = brain;
        }

        public override void SetupTree()
        {
            IParent root = Root.Selector("pet-root");
            root.Conditional(() => PetAi.ShouldLeave(_brain), "pet-should-leave").Attach(new PetLeaveNode(_brain));
            root.Conditional(() => _brain.Pet!.IsAwaitingOwner, "pet-awaiting-owner").Attach(new PetAwaitOwnerNode(_brain));
            root.Conditional(() => PetAi.ShouldRejoinOwner(_brain), "pet-should-rejoin").Attach(new PetRejoinOwnerNode(_brain));
            root.Attach(new PetTendNode(_brain));
            root.Conditional(() => PetAi.PickEnemy(_brain), "pet-has-enemy").Attach(new PetFightNode(_brain));
            root.Conditional(() => _brain.Pet!.Mode == PetMode.Wait, "pet-waiting").Attach(new PetWaitNode(_brain));
            root.Attach(new PetFollowNode(_brain));
        }
    }

    /// <summary>The decisions behind <see cref="PetBehaviourTree"/>.</summary>
    static class PetAi
    {
        /// <summary>A guarding pet does not go after enemies farther than this from its owner.</summary>
        public const double GuardRange = 30.0;

        /// <summary>A following pet sets off once it is this far from its formation spot.</summary>
        public const double FollowStartMeters = 2.5;

        /// <summary>…and settles once it is this close.</summary>
        public const double FollowStopMeters = 1.0;

        /// <summary>With no route to its owner, a pet this close (straight line) stays put instead of warping.</summary>
        public const double NoRouteWarpMeters = 5.0;

        /// <summary>The walking distance to the owner is measured again after this long…</summary>
        public const double OwnerDistanceSeconds = 1.0;

        /// <summary>…or once the pet or its owner has moved this far since.</summary>
        public const double OwnerDistanceMoveMeters = 3.0;

        /// <summary>A melee pet closes to this distance from its enemy, at its own spot around it.</summary>
        public const double AttackReach = 1.6;

        /// <summary>
        /// A heal pet on a heal order walks with the one it heals until it is this far from its owner (by the walk
        /// back), farther than <see cref="PetService.MaxPlayerPetDistance"/>; past it the order ends and the pet comes back.
        /// </summary>
        public const double HealLeashMeters = 70.0;

        [ThreadStatic]
        static List<System.Numerics.Vector3>? _routeScratch;

        /// <summary>Straight-line distance between two dynels' positions.</summary>
        public static double Distance(Dynel a, Dynel b) => Vector3.Abs(a.Position - b.Position);

        public static bool ShouldLeave(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            Character owner = pet.Owner;
            if (pet.HasExpired(DateTime.UtcNow))
                return true;
            // A logged-out owner's pet waits for it (PetService.AwaitOwnerReturn decides when it gives up).
            if (pet.IsAwaitingOwner)
                return false;
            // An NPC's pet goes with its dead owner; a player's waits for the player to come back.
            if (owner.IsDead && !pet.IsPlayerPet)
                return true;
            return owner.Playfield == null || !ReferenceEquals(owner.Playfield, brain.Npc.Playfield);
        }

        /// <summary>
        /// A player's pet rejoins its owner when it is more than <see cref="PetService.MaxPlayerPetDistance"/> away,
        /// when its walking got stuck, or when it is far behind and no route leads back. A waiting pet stays put
        /// unless it is too far away. An NPC's pet stays on the navmesh like any NPC. A rooted or immobile pet never
        /// rejoins.
        /// </summary>
        public static bool ShouldRejoinOwner(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            // An NPC's pet stays on the navmesh like any NPC; a rooted pet, or one that cannot move at all (a tower),
            // stays where it is however far its owner goes.
            if (!pet.IsPlayerPet || brain.Npc.IsImmobile || brain.Npc.IsRooted)
            {
                pet.WarpRequested = false;
                return false;
            }

            if (pet.WarpRequested)
                return true;

            // Too far to walk back, or no way to walk back at all (a waiting pet only on distance: it stays put).
            // A pet already at its owner's side is not warped over a route that just fails to reach an owner
            // standing on a ledge or an unmeshed spot.
            // A pet sent at a mob stays on it when its owner steps out of the room or behind a pillar, where the walk
            // back runs long or no route is found at all (bug #144): only the straight line past MaxPlayerPetDistance
            // brings an attacking pet back.
            // A guarding pet in a fight is held the same way: its enemy is near the owner, the pet beside it is not
            // pulled back over the walk.
            double straight = Distance(brain.Npc, pet.Owner);
            if (IsInFight(brain))
                return straight > PetService.MaxPlayerPetDistance;

            // A heal pet walking with the one it heals stays with them out to HealLeashMeters from its owner. No route
            // back counts as the straight line: an owner on a ledge or an unmeshed spot must not pull it off its charge.
            Character leader = Leader(brain);
            if (!ReferenceEquals(leader, pet.Owner))
            {
                double walk = OwnerDistance(brain, HealLeashMeters);
                if ((double.IsPositiveInfinity(walk) ? straight : walk) <= HealLeashMeters)
                    return false;

                // Past the leash: the order ends here, so the pet does not walk straight back out to its charge.
                pet.EndHeal();
                if (pet.Owner is Player owner)
                    Helpers.ClientFeedback.SendFormatted(
                        owner,
                        Helpers.ClientFeedback.PlainText,
                        $"Warning: {brain.Npc.Name} is out of range and stops healing {leader.Name} to return to you.");
                return true;
            }

            double distance = OwnerDistance(brain);
            return distance > PetService.MaxPlayerPetDistance
                   || (double.IsPositiveInfinity(distance) && pet.Mode != PetMode.Wait
                       && straight > NoRouteWarpMeters);
        }

        /// <summary>
        /// How far the pet has to walk to reach its owner: the navmesh route length, so a pet behind a wall or on
        /// another floor counts as far even when it is close in a straight line; +infinity when no route leads
        /// there. The straight line is a lower bound, so a pet already past <paramref name="limit"/> (by default
        /// <see cref="PetService.MaxPlayerPetDistance"/>) needs no route; otherwise the route is measured at most
        /// every <see cref="OwnerDistanceSeconds"/> (or once either has moved <see cref="OwnerDistanceMoveMeters"/>)
        /// and reused. Without a navmesh, or with either end off it, the straight line is all there is.
        /// </summary>
        public static double OwnerDistance(NpcBrain brain, double limit = PetService.MaxPlayerPetDistance)
        {
            PetController pet = brain.Pet!;
            NpcCharacter npc = brain.Npc;
            Character owner = pet.Owner;
            double straight = Distance(npc, owner);
            if (straight > limit)
                return straight;

            Playfield? playfield = npc.Playfield;
            AORebirth.World.Pathfinding.NavMeshPathfinder? finder = playfield?.Pathfinder;
            if (finder == null)
                return straight;

            DateTime now = DateTime.UtcNow;
            if (!double.IsNaN(pet.CachedOwnerDistance)
                && (now - pet.OwnerDistanceUtc).TotalSeconds < OwnerDistanceSeconds
                && pet.OwnerDistancePetAt is not null && Vector3.Abs(npc.Position - pet.OwnerDistancePetAt) < OwnerDistanceMoveMeters
                && pet.OwnerDistanceOwnerAt is not null && Vector3.Abs(owner.Position - pet.OwnerDistanceOwnerAt) < OwnerDistanceMoveMeters)
                return Math.Max(straight, pet.CachedOwnerDistance);

            double measured = MeasureWalk(playfield!, finder, npc.Position, owner.Position, straight);
            pet.CachedOwnerDistance = measured;
            pet.OwnerDistanceUtc = now;
            pet.OwnerDistancePetAt = new Vector3(npc.Position.x, npc.Position.y, npc.Position.z);
            pet.OwnerDistanceOwnerAt = new Vector3(owner.Position.x, owner.Position.y, owner.Position.z);
            return Math.Max(straight, measured);
        }

        /// <summary>Navmesh route length between two points; the straight line when either is off the navmesh.</summary>
        static double MeasureWalk(Playfield playfield, AORebirth.World.Pathfinding.NavMeshPathfinder finder,
            Vector3 from, Vector3 to, double straight)
        {
            System.Numerics.Vector3 start = OnFloor(playfield, from);
            System.Numerics.Vector3 end = OnFloor(playfield, to);
            if (!finder.TrySnap(start, out _) || !finder.TrySnap(end, out _))
                return straight;

            List<System.Numerics.Vector3> route = _routeScratch ??= new List<System.Numerics.Vector3>(16);
            if (!PathDiag.TryFindPath(finder, start, end, route, PathDiag.Pet) || route.Count == 0)
                return double.PositiveInfinity;

            // A route that stops short of the owner does not reach it.
            System.Numerics.Vector3 last = route[route.Count - 1];
            if (MathF.Abs(last.X - end.X) > 3f || MathF.Abs(last.Z - end.Z) > 3f)
                return double.PositiveInfinity;

            double length = System.Numerics.Vector3.Distance(start, route[0]);
            for (int i = 1; i < route.Count; i++)
                length += System.Numerics.Vector3.Distance(route[i - 1], route[i]);
            return length;
        }

        static System.Numerics.Vector3 OnFloor(Playfield playfield, Vector3 position)
        {
            Vector3 at = playfield.TrySnapFeetToFloor(position, out Vector3 floor) ? floor : position;
            return new System.Numerics.Vector3(at.xf, at.yf, at.zf);
        }

        /// <summary>
        /// Picks the pet's enemy for this tick and hands it to the brain. An attack order's target comes first
        /// while it lives. A guarding pet (and an NPC's pet) stays on an enemy it already fights, then takes its
        /// owner's opponent, then whoever is fighting its owner, then whoever is fighting it, all within
        /// <see cref="GuardRange"/> of the owner. A following pet, a waiting pet and a heal pet that was not
        /// ordered to attack stay out of it: follow means come along now, fight or no fight.
        /// </summary>
        public static bool PickEnemy(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            NpcCharacter npc = brain.Npc;
            Character? enemy = null;

            // Leashed to the owner. A pet in a fight (an attack order, or a guarding pet on an enemy still within
            // GuardRange of the owner) holds until the straight line passes MaxPlayerPetDistance, the same rule
            // ShouldRejoinOwner warps it by: it keeps fighting when its owner leaves the room or steps behind a pillar,
            // where the walk back runs long or finds no route at all (bug #144). A guarding pet used to be leashed by
            // its own walk back past GuardRange while it took enemies by their straight line to the owner, so beside a
            // mob its owner shot from 25-30 m it landed one hit, broke off, walked back and went again. A guarding pet
            // out of a fight takes no new enemy past GuardRange of the owner by the walk back, and heads back.
            bool leashed = IsInFight(brain)
                ? Distance(npc, pet.Owner) > PetService.MaxPlayerPetDistance
                : OwnerDistance(brain) > GuardRange;
            if (leashed)
            {
                // Tell the owner once, on the tick the pet breaks off a fight (bug #260). Afterwards the pet has no
                // target and no attack order, so later ticks out of range stay quiet.
                bool wasFighting = pet.Mode == PetMode.Attack || !brain.CurrentTarget.Equals(Identity.None);
                pet.EndAttack();
                brain.SetCurrentTarget(Identity.None);
                if (wasFighting && pet.Owner is Player owner)
                    Helpers.ClientFeedback.SendFormatted(
                        owner,
                        Helpers.ClientFeedback.PlainText,
                        $"Warning: {npc.Name} is out of range and is aborting combat to return to you.");
                return false;
            }

            // A social pet does not fight, even when something hits it.
            if (PetTypes.NeverFights(pet.Type))
            {
                pet.EndAttack();
                brain.SetCurrentTarget(Identity.None);
                return false;
            }

            if (pet.Mode == PetMode.Attack)
            {
                enemy = Resolve(npc, pet.AttackTarget, requireNearOwner: false);
                if (enemy == null)
                    pet.EndAttack();
            }

            if (enemy == null)
            {
                switch (pet.Mode)
                {
                    case PetMode.Guard:
                    case PetMode.Assist:
                        if (PetTypes.Slot(pet.Type) == PetTypes.Slot(PetTypes.Heal))
                            break;
                        enemy = Resolve(npc, npc.FightingTarget, requireNearOwner: true) is Character current
                            && IsEngaged(current, pet.Owner, npc)
                                ? current
                                : Resolve(npc, pet.Owner.FightingTarget, requireNearOwner: true)
                                  ?? Nearest(npc, pet.Owner.Attackers)
                                  ?? Nearest(npc, npc.Attackers);
                        break;
                    case PetMode.Follow:
                        // Told to follow: it breaks off any fight and comes along, even while something hits it.
                        break;
                }
            }

            if (enemy == null)
            {
                brain.SetCurrentTarget(Identity.None);
                return false;
            }

            brain.SetCurrentTarget(enemy.Identity);
            return true;
        }

        /// <summary>
        /// The pet is fighting: on an attack order, or guarding with an enemy picked last think that is still fair
        /// game and within <see cref="GuardRange"/> of its owner. Such a pet is held by the straight line to its owner,
        /// not the walk back (see <see cref="PickEnemy"/>).
        /// </summary>
        static bool IsInFight(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            if (pet.Mode == PetMode.Attack)
                return pet.AttackTarget != Identity.None;
            return pet.Mode is PetMode.Guard or PetMode.Assist
                   && !PetTypes.NeverFights(pet.Type)
                   && PetTypes.Slot(pet.Type) != PetTypes.Slot(PetTypes.Heal)
                   && Resolve(brain.Npc, brain.CurrentTarget, requireNearOwner: true) != null;
        }

        /// <summary>A pet heals its charge whenever it is below this percent: greedy, all the way to full.</summary>
        public const int TendBelowPercent = 100;

        /// <summary>
        /// Who the pet looks after: the character a heal order put it on while that one is still here, otherwise
        /// its owner if it is a heal pet. Other pets look after no one unless ordered to. An over-equipped pet heals
        /// no one: it only follows.
        /// </summary>
        public static Character? Charge(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            if (pet.IsOverEquipped)
                return null;

            bool healPet = PetTypes.Slot(pet.Type) == PetTypes.Slot(PetTypes.Heal);
            if (healPet && pet.Mode is PetMode.Follow or PetMode.Wait)
                return null;

            if (pet.HealTarget.Instance != 0)
            {
                // EXPLOIT guard: a charge who enters PvP after the order (or once the owner's flag has run out) is given up,
                // so it is neither healed unflagged nor a way to flag the owner. A new order heals it, and flags the owner.
                if (ResolveFriend(brain.Npc, pet.HealTarget) is Character ordered
                    && !(pet.Owner is Player owner && Helpers.PvpAttackerFlag.WouldFlagHelper(owner, ordered)))
                    return ordered;
                pet.EndHeal();
            }

            return healPet ? pet.Owner : null;
        }

        /// <summary>
        /// Who the pet walks with: a heal pet on a heal order walks with the one it heals (so a charge that moves on
        /// stays in reach of its heals), every other pet with its owner.
        /// </summary>
        public static Character Leader(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            if (pet.HealTarget.Instance == 0 || PetTypes.Slot(pet.Type) != PetTypes.Slot(PetTypes.Heal))
                return pet.Owner;
            return Charge(brain) ?? pet.Owner;
        }

        public static int HealthPercent(Character character)
        {
            int max = character.Stats.GetOrZero(CharacterStat.MaxHealth);
            return max <= 0 ? 100 : (int)(100L * Math.Max(0, character.Stats.GetOrZero(CharacterStat.Health)) / max);
        }

        public static Character? ResolveFriend(NpcCharacter pet, Identity identity)
        {
            if (identity.Instance == 0 || pet.Playfield == null)
                return null;
            return pet.Playfield.GetRequiredService<DynelRegistry>().TryGet(identity, out Dynel? dynel)
                   && dynel is Character character && !character.IsDead && ReferenceEquals(character.Playfield, pet.Playfield)
                ? character
                : null;
        }

        /// <summary>A formation spot this far off the navmesh is given up for the owner's own spot.</summary>
        public const float FollowSnapMeters = 1.5f;

        /// <summary>
        /// The pet's formation spot next to its owner, on the navmesh. A spot inside a wall or off a ledge would
        /// leave the pet unable to arrive, so it follows to its owner's own spot instead.
        /// </summary>
        public static Vector3 FollowPoint(NpcBrain brain) => FollowPoint(brain, 0, 0);

        /// <summary>The formation spot moved by (<paramref name="leadX"/>, <paramref name="leadZ"/>) before it is put on the navmesh.</summary>
        public static Vector3 FollowPoint(NpcBrain brain, double leadX, double leadZ)
            => FollowPoint(brain, brain.Pet!.Owner, leadX, leadZ);

        /// <summary>
        /// The formation spot beside <paramref name="leader"/>. Beside someone else's character the pet takes the slots
        /// after that character's own pets, so it does not stand on them.
        /// </summary>
        public static Vector3 FollowPoint(NpcBrain brain, Character leader, double leadX, double leadZ)
        {
            PetController pet = brain.Pet!;
            int index = pet.Owner.OwnedPets.FormationIndex(brain.Npc);
            if (!ReferenceEquals(leader, pet.Owner))
                index += leader.OwnedPets.Count;
            Vector3 formation = PetFormation.PointFor(leader, index);
            var spot = new Vector3(formation.x + leadX, formation.y, formation.z + leadZ);
            AORebirth.World.Pathfinding.NavMeshPathfinder? finder = brain.Npc.Playfield?.Pathfinder;
            if (finder == null)
                return spot;

            var wanted = new System.Numerics.Vector3(spot.xf, spot.yf, spot.zf);
            if (finder.TrySnap(wanted, out System.Numerics.Vector3 onMesh)
                && MathF.Abs(onMesh.X - wanted.X) <= FollowSnapMeters && MathF.Abs(onMesh.Z - wanted.Z) <= FollowSnapMeters
                && !(leadX == 0 && leadZ == 0 ? IsSpotCutOff(brain, finder, leader, onMesh) : pet.FollowSpotCutOff))
                return new Vector3(onMesh.X, onMesh.Y, onMesh.Z);

            Vector3 at = leader.Position;
            return finder.TrySnap(new System.Numerics.Vector3(at.xf, at.yf, at.zf), out System.Numerics.Vector3 leaderOnMesh)
                ? new Vector3(leaderOnMesh.X, leaderOnMesh.Y, leaderOnMesh.Z)
                : new Vector3(at.x, at.y, at.z);
        }

        /// <summary>A formation spot whose walk from the leader is longer than twice the straight line plus this is cut off.</summary>
        const double CutOffDetourMeters = 3.0;

        /// <summary>While the leader moves, whether its pet's spot is cut off is asked again no more often than this.</summary>
        const double CutOffRecheckSeconds = 0.5;

        /// <summary>With leader and spot where they were, the answer holds this long (a door may have opened or shut).</summary>
        const double CutOffKeepSeconds = 5.0;

        /// <summary>
        /// Whether a wall lies between <paramref name="leader"/> and its pet's formation spot: ground a metre away through
        /// the wall, a long way round on foot. After a mission lift, a heal pet put on such a spot was too far from its owner
        /// by the walk back, warped onto the same spot again and so never healed (bug #1015). The answer is kept while the
        /// leader stands still, and asked at most every <see cref="CutOffRecheckSeconds"/> while it moves.
        /// </summary>
        static bool IsSpotCutOff(NpcBrain brain, AORebirth.World.Pathfinding.NavMeshPathfinder finder, Character leader,
            System.Numerics.Vector3 spot)
        {
            PetController pet = brain.Pet!;
            Vector3 at = leader.Position;
            var from = new System.Numerics.Vector3(at.xf, at.yf, at.zf);
            DateTime now = DateTime.UtcNow;
            double age = (now - pet.FollowSpotUtc).TotalSeconds;
            float moved = MathF.Max(System.Numerics.Vector3.Distance(from, pet.FollowSpotLeaderAt),
                System.Numerics.Vector3.Distance(spot, pet.FollowSpotAt));
            if (age >= 0 && age < (moved < 0.3f ? CutOffKeepSeconds : CutOffRecheckSeconds))
                return pet.FollowSpotCutOff;

            var there = new Vector3(spot.X, spot.Y, spot.Z);
            double straight = Vector3.Abs(at - there);
            pet.FollowSpotCutOff = MeasureWalk(brain.Npc.Playfield!, finder, at, there, straight) > (straight * 2) + CutOffDetourMeters;
            pet.FollowSpotUtc = now;
            pet.FollowSpotLeaderAt = from;
            pet.FollowSpotAt = spot;
            return pet.FollowSpotCutOff;
        }

        /// <summary>
        /// Where the pet stands to fight <paramref name="enemy"/>: its own spot around it
        /// (<see cref="PetFormation.AttackPoint"/>), on the navmesh. That spot keeps the enemy's height, so beside an
        /// enemy on a slope it lies under the ground uphill (or above it downhill) and no route ends there: the pet
        /// stood still for ever. It is put on the ground under it; a spot that lands more than
        /// <see cref="FollowSnapMeters"/> aside (inside a wall, past a ledge) is given up for the enemy's own spot.
        /// </summary>
        public static Vector3 AttackSpot(NpcBrain brain, Character enemy, int index)
        {
            Vector3 spot = PetFormation.AttackPoint(brain.Npc, enemy, index, AttackReach);
            AORebirth.World.Pathfinding.NavMeshPathfinder? finder = brain.Npc.Playfield?.Pathfinder;
            if (finder == null)
                return spot;

            var wanted = new System.Numerics.Vector3(spot.xf, spot.yf, spot.zf);
            if (finder.IsDestinationOnMesh(wanted))
                return spot;

            if (finder.TrySnap(wanted, out System.Numerics.Vector3 onMesh)
                && MathF.Abs(onMesh.X - wanted.X) <= FollowSnapMeters && MathF.Abs(onMesh.Z - wanted.Z) <= FollowSnapMeters
                && finder.IsDestinationOnMesh(onMesh))
                return new Vector3(onMesh.X, onMesh.Y, onMesh.Z);

            Vector3 at = enemy.Position;
            return new Vector3(at.x, at.y, at.z);
        }

        /// <summary>Fighting the owner or the pet, or being fought by the owner.</summary>
        static bool IsEngaged(Character enemy, Character owner, NpcCharacter pet)
            => enemy.FightingTarget == owner.Identity || enemy.FightingTarget == pet.Identity
               || owner.FightingTarget == enemy.Identity;

        static Character? Nearest(NpcCharacter pet, IReadOnlyCollection<Character> candidates)
        {
            Character? best = null;
            double bestDistance = double.MaxValue;
            foreach (Character candidate in candidates)
            {
                if (!IsValidEnemy(pet, candidate, requireNearOwner: true))
                    continue;
                double distance = Distance(pet, candidate);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = candidate;
                }
            }

            return best;
        }

        static Character? Resolve(NpcCharacter pet, Identity identity, bool requireNearOwner)
        {
            if (identity.Instance == 0 || pet.Playfield == null)
                return null;
            if (!pet.Playfield.GetRequiredService<DynelRegistry>().TryGet(identity, out Dynel? dynel)
                || dynel is not Character character)
                return null;
            return IsValidEnemy(pet, character, requireNearOwner) ? character : null;
        }

        /// <summary>Alive, here, fair game for the pet, not running home, and (for a guard) near the owner.</summary>
        static bool IsValidEnemy(NpcCharacter pet, Character candidate, bool requireNearOwner)
        {
            if (candidate.IsDead || candidate.IsEvading || !ReferenceEquals(candidate.Playfield, pet.Playfield))
                return false;
            if (!Helpers.CombatRules.CanAttack(pet, candidate))
                return false;
            return !requireNearOwner || pet.Pet == null || Distance(candidate, pet.Pet.Owner) <= GuardRange;
        }

        public static void Forget(NpcCharacter pet)
        {
        }
    }

    sealed class PetLeaveNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetLeaveNode(NpcBrain brain)
            : base("pet-leave")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-leave", _brain.Npc.Identity.Instance);
            NpcCharacter pet = _brain.Npc;
            PetAi.Forget(pet);
            string reason = _brain.Pet!.HasExpired(DateTime.UtcNow) ? "expired" : "owner gone";
            pet.Playfield?.GetService<PetService>()?.Dismiss(pet, reason);
            return _nodeState = NodeState.Success;
        }
    }

    /// <summary>The owner logged out: the pet stands where it is, out of any fight, until the owner is back or it gives up.</summary>
    sealed class PetAwaitOwnerNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetAwaitOwnerNode(NpcBrain brain)
            : base("pet-await-owner")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-await-owner", _brain.Npc.Identity.Instance);
            _brain.StopFighting();
            _brain.StopPathing();
            return _nodeState = NodeState.Success;
        }
    }

    sealed class PetRejoinOwnerNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetRejoinOwnerNode(NpcBrain brain)
            : base("pet-rejoin-owner")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-rejoin", _brain.Npc.Identity.Instance);
            Rejoin(_brain);
            return _nodeState = NodeState.Success;
        }

        /// <summary>
        /// Puts the pet at its formation spot beside its owner: a waiting pet has left its post and follows from here on,
        /// and an attack order is over (the pet drops its target and goes back to what it did before).
        /// </summary>
        internal static void Rejoin(NpcBrain brain)
        {
            PetController pet = brain.Pet!;
            pet.WarpRequested = false;
            if (pet.Mode == PetMode.Wait)
                pet.Order(PetMode.Follow);
            if (pet.Mode == PetMode.Attack)
                pet.EndAttack();
            brain.SetCurrentTarget(LostEden.Protocol.GameData.Identity.None);

            brain.StopFighting();
            // The owner may have been moved since (a lift): whether its spot is cut off is asked afresh.
            pet.FollowSpotUtc = default;
            brain.WarpTo(PetAi.FollowPoint(brain));
        }
    }

    sealed class PetFightNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetFightNode(NpcBrain brain)
            : base("pet-fight")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-fight", _brain.Npc.Identity.Instance);
            NpcCharacter npc = _brain.Npc;
            Character? enemy = _brain.ResolveCurrentTarget();
            if (enemy == null)
                return _nodeState = NodeState.Failure;

            if (npc.FightingTarget != enemy.Identity)
                npc.StartFighting(enemy.Identity, 0);

            if (_brain.CanAttackNow(enemy))
            {
                _brain.StopPathing();
                return _nodeState = NodeState.Running;
            }

            // Each pet closes in at its own spot around the enemy, so several pets do not stack on one point.
            int index = _brain.Pet!.Owner.OwnedPets.FormationIndex(npc);
            _brain.PathTo(PetAi.AttackSpot(_brain, enemy, index));

            // No route to its spot: close in on the enemy itself instead of standing still.
            if (!npc.Motor.HasPath)
                _brain.PathTo(enemy.Position);
            return _nodeState = NodeState.Running;
        }
    }

    /// <summary>
    /// Keeps the pet's charge (<see cref="PetAi.Charge"/>) healed: when the charge is hurt and a heal can land,
    /// the pet casts it and that is its action this tick. Otherwise it carries on with everything else. A heal
    /// order whose target is out of heal range waits for it to come back in range; a heal pet walks with its heal
    /// target (<see cref="PetAi.Leader"/>), which is what brings it back.
    /// </summary>
    sealed class PetTendNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetTendNode(NpcBrain brain)
            : base("pet-tend")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-tend", _brain.Npc.Identity.Instance);
            PetController pet = _brain.Pet!;
            Character? charge = PetAi.Charge(_brain);
            if (charge == null || PetAi.HealthPercent(charge) >= PetAi.TendBelowPercent)
                return _nodeState = NodeState.Failure;

            switch (_brain.TryHeal(charge))
            {
                case HealOrderResult.Cast:
                    _brain.StopPathing();
                    return _nodeState = NodeState.Success;
                case HealOrderResult.NoHeal:
                    // No heal to give an ordered target: back to the owner and default duty.
                    if (!ReferenceEquals(charge, pet.Owner))
                        pet.EndHeal();
                    return _nodeState = NodeState.Failure;
                case HealOrderResult.OutOfRange:
                    // Out of range: the order stands and the pet heals again once its target is back in range (bug
                    // #464: one step out of range sent the pet back to healing its owner for good). A heal pet walks
                    // with its target (PetAi.Leader), which brings it back in range; it gives the order up past
                    // PetAi.HealLeashMeters from its owner (ShouldRejoinOwner). The order ends once the target has despawned from
                    // the owner (gone out of the owner's visibility), with the target (PetAi.Charge), or on the
                    // owner's next command.
                    if (!ReferenceEquals(charge, pet.Owner) && !OwnerStillSees(pet, charge))
                        pet.EndHeal();
                    return _nodeState = NodeState.Failure;
                case HealOrderResult.Blocked:
                    // In range but without sight of the target, or the heal cannot start yet: the order stands and the
                    // next tick tries again (bug #203: a heal pet forgot its target behind any corner).
                    return _nodeState = NodeState.Failure;
                default:
                    return _nodeState = NodeState.Failure;
            }
        }

        /// <summary>
        /// The heal target is still spawned on the owner's client. An NPC owner has no client view, so its pet keeps the
        /// order until the target is gone from the playfield.
        /// </summary>
        bool OwnerStillSees(PetController pet, Character target)
            => pet.Owner is not Player owner
                || _brain.Npc.Playfield?.GetService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>() is not { } locality
                || locality.IsVisibleTo(target, owner);
    }

    sealed class PetWaitNode : BehaviourNode
    {
        readonly NpcBrain _brain;

        public PetWaitNode(NpcBrain brain)
            : base("pet-wait")
        {
            _brain = brain;
        }

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-wait", _brain.Npc.Identity.Instance);
            _brain.StopFighting();
            Vector3? spot = _brain.Pet!.WaitPosition;
            // `is not null`: Vector3's != operator calls Equals on its left side and throws on a null spot (a pet put in
            // Wait with no position, as a swap's re-summon does), which failed the playfield's whole tick.
            if (spot is not null && Vector3.Abs(_brain.Npc.Position - spot) > PetAi.FollowStartMeters)
                _brain.PathTo(spot);
            else
                _brain.StopPathing();
            return _nodeState = NodeState.Success;
        }
    }

    sealed class PetFollowNode : BehaviourNode
    {
        readonly NpcBrain _brain;
        bool _moving;

        public PetFollowNode(NpcBrain brain)
            : base("pet-follow")
        {
            _brain = brain;
        }

        /// <summary>The owner counts as moving above this ground speed (m/s).</summary>
        const double OwnerMovingSpeed = 0.5;

        /// <summary>While the owner moves, the pet aims this far ahead of its spot (seconds of owner travel).</summary>
        const double LeadSeconds = 0.8;

        /// <summary>…and this much further when it has fallen behind, so it cuts in smoothly instead of trailing.</summary>
        const double CatchUpLeadSeconds = 0.5;

        /// <summary>Behind by more than this counts as having fallen behind.</summary>
        const double CatchUpMeters = 6.0;

        /// <summary>While leading, a path is only replaced once its destination drifts this far.</summary>
        const float DriftReplanMeters = 3.0f;

        public override NodeState Evaluate(float deltaTime)
        {
            TickStallWatch.Stage("node.pet-follow", _brain.Npc.Identity.Instance);
            _brain.StopFighting();
            // A heal pet on a heal order walks with the one it heals; every other pet with its owner.
            Character leader = PetAi.Leader(_brain);
            Vector3 spot = PetAi.FollowPoint(_brain, leader, 0, 0);
            double distance = Vector3.Abs(_brain.Npc.Position - spot);
            (double vx, double vz) = leader.OwnedPets.OwnerVelocity(leader);
            bool ownerMoving = Math.Sqrt((vx * vx) + (vz * vz)) >= OwnerMovingSpeed;

            // Set off once clearly out of place; settle only once the owner has stopped and the pet is at its spot.
            // Stopping while the owner is still moving would only mean setting off again a moment later.
            if (!_moving && (distance > PetAi.FollowStartMeters || (ownerMoving && distance > PetAi.FollowStopMeters)))
                _moving = true;
            else if (_moving && !ownerMoving && distance <= PetAi.FollowStopMeters)
                _moving = false;

            if (_moving)
            {
                if (ownerMoving)
                {
                    // Aim where the spot will be, so the path end stays ahead and the pet never brakes into a
                    // point the owner has already left; re-plan only when that aim drifts.
                    double lead = LeadSeconds + (distance > CatchUpMeters ? CatchUpLeadSeconds : 0);
                    _brain.PathTo(PetAi.FollowPoint(_brain, leader, vx * lead, vz * lead), DriftReplanMeters);
                }
                else
                {
                    _brain.PathTo(spot);
                }

                // No route to the spot itself: head for the leader instead of standing still.
                if (!_brain.Npc.Motor.HasPath && distance > PetAi.FollowStartMeters)
                    _brain.PathTo(leader.Position);
            }
            else
            {
                _brain.StopPathing();
            }
            return _nodeState = NodeState.Success;
        }

        public override void Reset() => _moving = false;
    }
}
