namespace ZoneEngine_New.Core.Mobs
{
    /// <summary>
    /// Behaviour switches a mob hash lists in <c>MonsterCombatRules.json</c> ("NEBG": { "Features": ["Guard"] }).
    /// </summary>
    public enum NpcFeature
    {
        /// <summary>Cannot be attacked and gets no combat brain (never aggroes or fights back).</summary>
        NoCombat,

        /// <summary>
        /// Stands where it spawned: never paths, wanders or chases, and fights from there (NpcCharacter.IsImmobile),
        /// even though its MonsterData body can move. For stationary bosses whose body record is a mobile one.
        /// </summary>
        NoMove,

        Wander,

        /// <summary>
        /// Defends players: attacks any NPC within its aggro range (ProximityRangeOutdoors/Indoors) that is fighting a
        /// player or a player's pet. Otherwise an ordinary NPC (it can be attacked, and fights back). Which NPC families an
        /// NPC attacks on its own is MonsterCombatRules.json "Hates". Its kill gives no XP (regular or alien), as
        /// <see cref="NoXp"/>, but still moves faction.
        /// </summary>
        Guard,

        /// <summary>
        /// Its corpse lasts 30 minutes instead of the usual 3 (<see cref="Entities.Corpse"/>). Set on its own for a
        /// template whose Flags has the boss bit (NpcTemplateCatalog), and can be listed for any other hash.
        /// </summary>
        Boss,

        /// <summary>
        /// Answers its kind's calls for help (Gameplay.json socialAggro) even when it has no aggressiveness of its own
        /// (BreedHostility 0). Without it, only aggressive NPCs and guards join a fight they were not part of.
        /// </summary>
        Social,

        /// <summary>
        /// Pulls players to it in a fight: runs the NpcScripts program bound to this feature
        /// (<c>GameData/NpcScripts/Summoner.json</c>, a CastNano on a random hostile beyond its minimum distance with
        /// a warp to the NPC's feet) beside whatever program the NPC's own binding gives it. The feature only names
        /// the NPC; the nano, cadence and distance are the script's.
        /// </summary>
        Summoner,

        /// <summary>
        /// Leaves an Exit Device where it dies: runs the NpcScripts program bound to this feature
        /// (<c>GameData/NpcScripts/Mothership_ExitDevice.json</c>) beside whatever program the NPC's own binding gives it.
        /// The feature only names the NPC; the item and its lifetime are the script's.
        /// </summary>
        SpawnsExitDevice,

        /// <summary>
        /// Leaves an Exit Portal where it dies: runs the NpcScripts program bound to this feature
        /// (<c>GameData/NpcScripts/Mission_ExitPortal.json</c>) beside whatever program the NPC's own binding gives it.
        /// Given to a mission's objective NPC by its objective block (Dungeons/Objectives.json "Features": the Rubi-Ka
        /// terminal missions' boss), so the same template elsewhere leaves none. The item and its lifetime are the script's.
        /// </summary>
        SpawnsExitPortal,

        /// <summary>
        /// Its kill gives no XP at all: no regular kill XP, not even the grey 1 XP, and no alien XP
        /// (<see cref="Entities.Character"/> kill rewards). Loot, quest kill credit and the rest of the kill are unchanged.
        /// Pets never give kill XP, with or without it.
        /// </summary>
        NoXp,

        /// <summary>
        /// Its friendly nanos (heals and buffs) go only on the NPC that spawned it (a Regeneration Conduit healing
        /// Master of Biological Metamorphoses): never on itself or any other NPC. With that NPC dead or gone it casts
        /// none of them. Hostile nanos and summons are unchanged.
        /// </summary>
        HealsSpawner,

        /// <summary>
        /// Attacks players on sight whatever their side: its own Side (a Clan or Omni soldier, a Neutral civilian) does
        /// not choose whom it goes for, and a guard's opposing-faction rule does not apply. It still needs aggressiveness
        /// of its own (BreedHostility above 0), and <see cref="Passive"/> wins over it. Listed for a hash, or for every
        /// monster of a dungeon population (Dungeons/Population.json "Features": Rubi-Ka mission humanoids).
        /// </summary>
        AggroesAllSides,

        /// <summary>
        /// Never starts a fight with a player: no aggro on sight from its own aggressiveness (BreedHostility) or, as a
        /// guard, from the opposing-faction rule (an Omni guard that leaves Clans alone). It still fights back when
        /// attacked and answers its kind's calls for help, and a guard still defends players against NPCs and attacks
        /// the families it Hates.
        /// </summary>
        Passive,

        /// <summary>
        /// Always in the world, like a scripted NPC: its spawn point's cell stays Cold from playfield load (ticks once a
        /// second with no player near), so it spawns as soon as the playfield loads, without a player waking the cell,
        /// and is never despawned by a cell going to sleep. A living one keeps whatever cell it stands in Cold, so it
        /// keeps ticking (its nanos and buffs keep their timers) after it walks off its point. After a death it respawns
        /// on its own Spawns.json respawnTime and respawnChance, with no player needed. For world NPCs players wait on.
        /// </summary>
        Persistent,

        /// <summary>
        /// Fights although its template is blue-named: a blue name (Flags HasBlueName) otherwise makes an NPC
        /// <see cref="NoCombat"/> (NpcTemplateCatalog). With it the NPC keeps its blue name but can be attacked, gets a
        /// combat brain and fights like any other monster. An explicitly listed <see cref="NoCombat"/> still wins, and the
        /// unresolved placeholder stays NoCombat.
        /// </summary>
        Combat,

        /// <summary>
        /// Keeps the heading it spawned with: never turns in a fight to face its target (NpcCharacter.KeepsHeading).
        /// For towers and turrets whose script places things at offsets in their own frame (SpawnWorldItem, SpawnNpc
        /// Offset) and whose summons inherit their heading (SpawnMonster2), so those land in the same spots every time.
        /// Combine with <see cref="NoMove"/> for an NPC whose body can walk.
        /// </summary>
        NoRotate,

        /// <summary>
        /// Never gives up on an enemy it hates while that enemy can still be fought: losing sight of it (a pillar, a
        /// corner, a ramp) does not take it off the hate list, nor does distance from the NPC or from the NPC's home
        /// (Gameplay.json leash). The enemy leaves the hate list only by dying, leaving the playfield or going out of
        /// the fight (a GM hiding, a resetting NPC), and the NPC resets only once that list is empty. It chases a hated
        /// enemy it cannot see; with <see cref="NoMove"/> it waits for one hiding out of sight or in its reach. An enemy
        /// it can see but never reach or hit (standing out of reach, on a ledge the NPC cannot get to) still resets it,
        /// so it cannot be farmed from safety. For bosses whose fight runs round cover.
        /// </summary>
        StickyAggro,

        /// <summary>
        /// Attacks players on sight whatever their level: a "gray" NPC (below the player's LevelEligibility.json range)
        /// otherwise never starts a fight, and with this one it does. Every other proximity rule still applies: it needs
        /// aggressiveness of its own (BreedHostility above 0) or the guard rule, <see cref="Passive"/> wins over it, and
        /// a player wearing one of its MonsterCombatRules.json "IgnoresWearers" items (a clearance card) is still let be.
        /// For dungeons whose monsters guard the place from everyone (Foreman's).
        /// </summary>
        Aggressive,

        /// <summary>
        /// Can be attacked but never fights: nobody goes on its hate list, so it never attacks, turns to a target, casts
        /// a hostile nano, aggroes on sight, defends players as a guard, goes for a family it Hates, calls for help or
        /// answers a call. It still takes damage, dies, gives its kill rewards and respawns as usual. For training
        /// targets (Punching Bag). Unlike <see cref="NoCombat"/> it keeps its brain, and unlike <see cref="Passive"/> it
        /// does not fight back.
        /// </summary>
        NoFightBack,

        /// <summary>
        /// One of a city raid ship's crew: runs the NpcScripts program bound to this feature
        /// (<c>GameData/NpcScripts/RaidShip_Crew.json</c>, Zix brought into the fight) beside whatever program the NPC's
        /// own binding gives it. Given to a ship's population by its population block (Missions.json cityRaidShip
        /// "Features"), so the same templates elsewhere bring none.
        /// </summary>
        RaidShipCrew,

        /// <summary>
        /// Players and their pets cannot fight it, and it never fights them (CombatRules.CanAttack): no attack, hostile
        /// nano, taunt, special or area effect of theirs reaches it, and they never go on its hate list. Other NPCs fight
        /// it and it fights back as usual, unlike <see cref="NoCombat"/>, which its ambushers would leave alone too. For
        /// NPCs a team escorts through a fight (Alappaa's Sheila Marlene, bug 1378).
        /// </summary>
        NoPlayerCombat,

        /// <summary>
        /// Keeps its fight, and the damage it has taken, while any player on its hate list is alive on its playfield: out
        /// of its reach, out of its sight or far away, and whoever or whatever moved them there. It does not heal by
        /// itself meanwhile, and attacks whoever comes into its reach. It resets once no such player is left. Everything
        /// <see cref="StickyAggro"/> does, but a player shooting it from safety does not reset it either, so give it only
        /// to NPCs worth nothing by themselves (no loot, gone with their owner): Aune's Strange Xan Artifacts (team
        /// request 238).
        /// </summary>
        HoldsFight,
    }
}
