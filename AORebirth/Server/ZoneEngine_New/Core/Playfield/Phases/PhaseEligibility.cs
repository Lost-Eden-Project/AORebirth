namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Generic;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Loot;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Trade;

    /// <summary>
    /// Whether a player can be moved to another phase right now without losing anything or getting out of anything. All of
    /// it is read on the playfield's own tick.
    /// </summary>
    internal static class PhaseEligibility
    {
        /// <summary>How long a player has to have been free before they are moved: a fight is rarely over the moment it stops.</summary>
        internal static readonly TimeSpan FreeFor = TimeSpan.FromSeconds(4);

        /// <summary>
        /// EXPLOIT guard: how long after a fight with another player nobody is moved. Joining a team in the other phase would
        /// otherwise be the way out of every one.
        /// </summary>
        internal static readonly TimeSpan AfterPlayerFight = TimeSpan.FromSeconds(60);

        /// <summary>
        /// How long players wait for what they called, or what came because of a kill. Not for ever: some of it stays for good.
        /// </summary>
        internal static readonly TimeSpan CalledFor = TimeSpan.FromMinutes(5);

        /// <summary>
        /// What keeps <paramref name="player"/> here, in a word for the log; null when nothing does and nothing has for
        /// <see cref="FreeFor"/>. Called about once a second while a move is wanted.
        /// </summary>
        internal static string? WhyNot(Player player, IReadOnlyCollection<Player> group, DateTime nowUtc)
        {
            string? busy = WhatHolds(player, group, nowUtc);
            if (busy != null)
            {
                player.Phase.FreeSinceUtc = null;
                return busy;
            }

            DateTime since = player.Phase.FreeSinceUtc ??= nowUtc;
            return nowUtc - since < FreeFor ? "was busy a moment ago" : null;
        }

        /// <summary>The same without the wait: asked again the moment the move leaves.</summary>
        internal static string? WhatHolds(Player player, IReadOnlyCollection<Player> group, DateTime nowUtc)
        {
            if (player.Playfield is not { } playfield)
                return "on no playfield";
            playfield.RequireTick();
            if (player.Session is not { } session || session.State != SessionState.InPlay || !ReferenceEquals(session.Player, player)
                || player.ConnectionPhase != PlayerConnectionPhase.Online)
                return "not connected";
            if (player.ZoneReconnectPending || !player.AcceptsClientMoves(nowUtc))
                return "loading";
            if (session.IsTransferring || player.IsLeavingPlayfield
                || playfield.GetService<PlayfieldManager>()?.HasPendingMove(player.Identity.Instance) == true)
                return "changing playfield";
            if (player.IsPersistenceQuarantined)
                return "quarantined";
            if (player.IsDead || player.IsRespawnPending)
                return "dead";
            if (player.IsSelfTerminating)
                return "terminating";
            if (player.IsOrPetInCombat)
                return "fighting";
            if (nowUtc - player.LastPlayerFightUtc < AfterPlayerFight || player.IsFightingPlayer(nowUtc))
                return "fought a player";
            if (player.IsCastingNano)
                return "casting";
            if (player.IsAiControlled || player.IsStunned || player.IsRooted)
                return "not in control";
            if (player.Motor.IsFalling || player.Motor.IsKnockedBack)
                return "in the air";
            if (player.Motor.FollowTarget is Player ahead && !Contains(group, ahead))
                return "following someone";

            int characterId = player.Identity.Instance;
            if (playfield.GetService<ItemUseService>()?.HasPending(characterId) == true
                || playfield.GetService<InventoryMoveService>()?.HasPending(characterId) == true)
                return "using an item";
            if (playfield.GetService<TradeService>()?.TryGetSession(player, out _) == true)
                return "trading";
            if (playfield.IsInConversation(player))
                return "talking";
            // What is still being written may say where it happened when it is done; there is no hurry.
            if (player.Lane.HasQueuedWork || player.Lane.ParkedOn != null)
                return "being saved";

            LootRollService? rolls = playfield.GetService<LootRollService>();
            if (rolls?.IsRolling(characterId) == true)
                return "rolling for loot";
            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            foreach (LostEden.Protocol.GameData.Identity loot in player.Inventory.KnownLootIdentities())
            {
                if (registry.TryGet(loot, out Dynel? dynel) && dynel is LootableDynel lootable && lootable.OpenerIdentity == player.Identity)
                    return "looting";
            }

            foreach (NpcCharacter pet in player.OwnedPets.All)
            {
                // A charm holds only where it was cast, and is not ended for a move nobody asked for.
                if (pet.Pet is not { IsCharmed: false } || pet.IsDead || !ReferenceEquals(pet.Playfield, playfield))
                    return "a pet can't come";
                if (pet.IsCastingNano)
                    return "a pet is casting";
            }

            return null;
        }

        /// <summary>
        /// The remains and dropped items <paramref name="group"/> takes along. Remains come when one of the group has a claim
        /// on them and nobody who stays behind sees them or has one; while they are still reserved for the group and can't
        /// come, or are open or rolled for, the group waits. A dropped item only its owner can pick up always comes. It also
        /// waits a while for what is there because of them: what one of their items brought, or whom they see that was called
        /// for a time or by a death. Returns what they wait for, or null.
        /// </summary>
        internal static string? CollectBelongings(Playfield playfield, IReadOnlyCollection<Player> group, DateTime nowUtc, List<Dynel> belongings)
        {
            playfield.RequireTick();
            PlayfieldLocality locality = playfield.GetRequiredService<PlayfieldLocality>();
            LootRollService? rolls = playfield.GetService<LootRollService>();
            List<Player>? staying = null;
            foreach (Dynel dynel in playfield.GetRequiredService<DynelRegistry>().Dynels())
            {
                if (dynel is WorldItem item)
                {
                    if (item.Owner.Instance != 0 && !item.IsExpired(nowUtc) && ContainsId(group, item.Owner.Instance))
                        belongings.Add(item);
                    continue;
                }

                if (dynel is NpcCharacter { IsDead: false, PetOwner: null } npc)
                {
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(npc.SpawnedAt) < CalledFor
                        && (ContainsId(group, npc.SpawnedOn.Instance) || (npc.SpawnSource == SpawnSource.Script
                            && (npc.DespawnAtMs != 0 || IsCalledByDeath(npc)) && IsSeenBy(npc, group, locality))))
                        return "has called someone";
                    continue;
                }

                // The body has not become the remains yet.
                if (dynel is NpcCharacter { IsDead: true } dying)
                {
                    if (dying.TryGetLootWinner(out LostEden.Protocol.GameData.Identity winner) && ContainsId(group, winner.Instance))
                        return "has remains to loot";
                    continue;
                }

                if (dynel is not Corpse corpse || corpse.IsExpired || !IsClaimed(corpse, group))
                    continue;

                bool comes = !corpse.IsOpen && rolls?.IsRolledFor(corpse) != true;
                if (comes)
                {
                    staying ??= Others(playfield, group);
                    foreach (Player other in staying)
                    {
                        if (!locality.IsVisibleTo(corpse, other) && !corpse.IsClaimedBy(other))
                            continue;
                        comes = false;
                        break;
                    }
                }

                if (comes)
                    belongings.Add(corpse);
                else if (corpse.IsHeldForWinner(nowUtc))
                    return "has remains to loot";
            }

            return null;
        }

        /// <summary>It came because another was killed, or was called by one that did.</summary>
        static bool IsCalledByDeath(NpcCharacter npc)
        {
            NpcCharacter? owner = npc.ScriptOwner;
            for (int depth = 0; owner != null && depth < 8; depth++, owner = owner.ScriptOwner)
                if (owner.IsDead)
                    return true;
            return false;
        }

        static bool IsSeenBy(NpcCharacter npc, IReadOnlyCollection<Player> group, PlayfieldLocality locality)
        {
            foreach (Player player in group)
                if (locality.IsVisibleTo(npc, player))
                    return true;
            return false;
        }

        static List<Player> Others(Playfield playfield, IReadOnlyCollection<Player> group)
        {
            var others = new List<Player>();
            foreach (Player player in playfield.GetRequiredService<DynelRegistry>().PlayerEntities())
                if (!Contains(group, player))
                    others.Add(player);
            return others;
        }

        static bool IsClaimed(Corpse corpse, IReadOnlyCollection<Player> group)
        {
            foreach (Player player in group)
                if (corpse.IsClaimedBy(player))
                    return true;
            return false;
        }

        static bool Contains(IReadOnlyCollection<Player> group, Player player)
        {
            foreach (Player member in group)
                if (ReferenceEquals(member, player))
                    return true;
            return false;
        }

        static bool ContainsId(IReadOnlyCollection<Player> group, int characterId)
        {
            foreach (Player member in group)
                if (member.Identity.Instance == characterId)
                    return true;
            return false;
        }
    }
}
