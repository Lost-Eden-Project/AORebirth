# Dojo

Runs gameplay scenarios on real playfields with the real zone engine. The playfield is built by
`PlayfieldManager` from the runtime GameData and runs on its own heartbeat. Only the network and persistence
are replaced: players have no client, and nothing is saved.

Build it with `dotnet build Tools/Dojo/Dojo.csproj`. The build copies into `Built/Debug/ZoneEngine_New`, so
stop the engines first if ZoneEngine_New has changed. Point the dojo at the private GameData:

```cmd
set AO_REBIRTH_GAMEDATA_PATH=C:\Dev\AORebirth-Scripts\GameData
Tools\Dojo\bin\Debug\net10.0\Dojo.exe camps 4543
Tools\Dojo\bin\Debug\net10.0\Dojo.exe pull 4543 --at 835.6,1409.5 --trials 20 --verbose
Tools\Dojo\bin\Debug\net10.0\Dojo.exe run Tools\Dojo\Scenarios\pull-camp-4543.json
Tools\Dojo\bin\Debug\net10.0\Dojo.exe swings 4331 --at 197,111 --mob THBA --mob-level 300 --seconds 30
```

Gameplay.json is the file the engine would load. Use `--gameplay <file>` to try a changed copy without
touching the shipped one.

## wave

Runs one `SpawnNpc` wave of an `NpcScripts` encounter and reports what it costs the tick: tick times, path searches
and the slowest ticks. `--players` fight it (all on every add's hate list), standing or circling at `--speed` m/s.

```cmd
Tools\Dojo\bin\Debug\net10.0\Dojo.exe wave 4336 --script Alappaa_SheilaMarlene --tag wave5 --players 6
```

## camps

Lists a playfield's spawn points that call for help (AssistanceRadius above 0), with the most other points
within their call radius first. Use it to find a camp to pull.

## pull

Pulls the camp nearest `--at` in each listed way, `--trials` times each. Before every trial the camp respawns
(as `.npc respawn` does) and a new puller is created, so no hate or cooldown carries over. A hidden observer
stands at the camp, so the spawn system fills its cells as it does for a player nearby.

| Pull | What the puller does |
| --- | --- |
| `face` | Walks in from its start, 0.5 m at a time, and every nearby NPC runs its proximity check at each step, nearest first, until one notices. |
| `face-camp` | Face pulls, backs off to its start, lets the engine's AI bring the mob, then lands the first hit there. |
| `debuff` | From `--pull-range` m away, a hostile nano's threat with no damage. |
| `taunt` | From `--pull-range` m away, the Aggression Enhancer (item 83920) runs its real OnUse, TauntNpc. |
| `hit` | From `--pull-range` m away, a first damage hit. |

By default the puller starts `--approach` m out, on the side of the mob away from its pack. Set `--from` to
choose the spot. The puller's level is the mob's level unless `--level` is given, and its side is `--side`
(neutral by default).

The report shows, for each pull:

- how many trials landed;
- how often a different mob from the one nearest the camp noticed first (face pulls);
- the pack size: same side and clan within `--camp-radius`;
- the call radius the caller used;
- how many NPCs joined.

`--verbose` prints every trial: who joined, how far each was from the caller, and how far the caller's own
kind stood.

## pets / aggro

`pets [--name text] [--profession 12]` lists the summon nanos and items: id, pet level, pet hash, profession.

`aggro <pf> --at x,z --pet-nano id` measures pet tanking. Each fight is a fresh copy of the mob (the spawn
point nearest `--at`, or `--mob HASH --mob-level N`), an owner `--owner-range` m back and the real summoned pet
sent at it. Every fight runs at once for `--seconds` (real time, default 120), one per value of
`--aggressiveness` (pet trimmers) and `--owner` style (`idle`; `heal`, the pet every `--heal-every` s for
`--heal-amount`, with the engine's heal threat; `nuke`, `--nuke-damage` every `--nuke-every` s), `--fights`
times each, laid out `--spacing` m apart. The mob cannot die and a pet about to die is topped up (counted), so
every fight runs its full length. Wild NPCs near the arenas are cleared.

The report gives, per group: the share of the fight the mob targeted the owner and the pet, the damage each took,
owner and pet aggro spells (per minute, average, median, longest), switches per minute, time to the first owner
aggro and the end threat. `--verbose` prints each fight's timeline, one letter a second (`O` owner, `p` pet).
The dojo owner has no armour or evades, so the owner's damage share reads high; the target share is the number
to tune on.

## swings

`swings <pf> --at x,z --mob HASH [--mob-level N] [--mob-init N] [--level 220] [--seconds 40]` shows how a
mob's attack bars interleave. A fresh copy of the mob is spawned at `--at` with a tank it cannot kill in its
melee range; the tank hits it once a second so the fight holds. The report lists every weapon the mob armed
(item, SAW tag, range, the item's attack and recharge delays, the base and effective phase lengths after
initiative and AggDef), then each swing's time, the gap since the previous swing, a 250 ms timeline and the
gap distribution. `--mob-init` sets the mob's three initiative skills when the loaded template's differ from
the live ones. `--verbose` samples every half second what could be holding the bars: cast, stun, calm,
target, distance, line of sight, AggDef and each bar's state (`a` charging, `F` full, `r` recharging; `+` could
hit now).

Retail reference (Beast capture 2026-12-11, 258 swings): monster weapons swing strictly in turn, one attack
phase apart, never two at once; after the last weapon the next swing waits the attack phase plus the 1 s
recharge. That is the engine's model, so a burst of simultaneous hits in this report is a defect.

## nanos

`nanos --ids 1,2,3 [--stats 118,119,120]` names nanos and lists their functions (strain, stacking order,
duration), optionally only the functions on the given stats. Use it to read a capture's cast list, for example
to find the initiative debuffs a raid kept on a boss.

## Scenarios

`run <file>` takes the pull options as JSON, with the same names as above (`Playfield`, `At`, `From`,
`Pulls`, `Trials`, `Level`, `Side`, `Gameplay`, `CampRadius`, `Approach`, `PullRange`, `ChaseSeconds`). A
relative `Gameplay` path is resolved from the scenario's own folder.

## Limits

- NPC scripts, quests, Knubot, cities and modules are not loaded, so scripted NPCs stand idle.
- A face pull's proximity checks run every 0.5 m, so a mob notices at the very edge of its range. That is
  the careful puller, not someone running through a camp.
- The taunt runs the item's functions directly. Use range and the use checks are not applied, and neither is
  the time it takes to use the item.
- Spawn rolls and scatter use the engine's shared random, so a run cannot be replayed exactly. Use more
  trials instead.
