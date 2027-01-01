# Zone module API

ZoneEngine_New loads external modules: trusted .NET assemblies that run in the zone process. A module builds
against `AORebirth.Modules.Abstractions` (`AORebirth/Libraries/Source/AORebirth.Modules.Abstractions`). That
assembly is the whole contract. It holds primitives, strings and small records only, and no ZoneEngine type.

The current version is **1.28**.

## Loading

`Config/Modules.json` sits beside the GameData tree, or beside the process:

```json
{
  "Enabled": ["KnubotDevelopment"],
  "Required": [],
  "Directory": "Modules",
  "Capabilities": { "KnubotDevelopment": ["read-world", "refresh-npc", "send-messages"] }
}
```

- Each module lives in `Modules/<Id>/`, with a `module.json` file (`Id`, `Assembly`, `Version`). It loads into its
  own load context, and the Abstractions assembly is shared.
- Every public `IZoneModule` gets `Initialize(IZoneModuleContext)` at startup and `Shutdown()` at exit.
- There is no hot reload and no unloading.
- If a module fails to load, it is skipped and logged. If the module is also listed in `Required`, zone startup fails.

## Versioning

- The major version of the Abstractions `AssemblyVersion` is the contract. The engine refuses a module built
  against a different major version.
- Minor versions only add members: no member is renamed or removed. A 1.1 module therefore loads unchanged on a
  1.2 engine.
- A module built against 1.2 that uses 1.2 members needs a 1.2 engine.

| Version | Added |
|---|---|
| 1.0 | `Log`, `Events` (`NpcKilled`, `PlayerDied`), `GetConfig<T>`, `RegisterConnectionFilter` |
| 1.1 | `Knubot` (check, reload and override folder for Knubot scripts) |
| 1.2 | `World`, `Actions`, lifecycle events, capabilities, `RegisterGmCommand` |
| 1.3 | `GameData` (reloadable GameData and the override folder), `Actions.RespawnNpc`, the `gamedata-reload` and `respawn-npc` capabilities |
| 1.4 | `RegisterHandoffHook` (admit or refuse login handoffs to this zone) |
| 1.5 | `RegisterMessageObserver`, `World.Session`, `Actions.Operations` and `Actions.Invoke` (named operations), module.json `Operations`, the `observe-messages` and `read-sessions` capabilities |
| 1.6 | `Clock` and a timestamp on every event; action, cooldown, movement-correction, item-move, chat and combat events; `RegisterVisibilityObserver`; `World.Cooldowns` and `World.MessageCounts`; `MessageSubscription.AllTypes`; more on `NpcSpawned`, `NpcInfo` and `PlayerInfo`; the `observe-actions`, `observe-visibility`, `observe-chat` and `read-chat-text` capabilities |
| 1.7 | `PlayerInfo.TeamId`, `TeamLeader` and `OrgId`; the `server.shutdown` and `server.shutdown-abort` operations |
| 1.8 | Account sanctions: the `account.suspend` and `account.unban` operations, `account.ban` recorded as a sanction, `Actions.AccountSanctions`, the `read-sanctions` capability |
| 1.9 | `PlayerMovementCorrected` adds `Distance`, `Allowed`, `MaxSpeed`, `SinceLastAccepted` and `RefusedMoves`, and the `Height` reason; the `Speed` and `Bounds` reasons are raised |
| 1.10 | `RegisterMissionRollHook` (mission terminal offers and accepts), the `roll-missions` capability |
| 1.11 | `MissionKind.ReturnItem`; `MissionDungeon` names a GameData `Missions/Missions.json` mission (`Mission`) instead of carrying styles, floors, population and loot (the only 1.x change that removed members; MissionModule was its only consumer) |
| 1.12 | `RegisterMessageHandler` (inbound N3 types the engine does not read), `Actions.SendMessage` (a module's own N3 message), the `player.purchase` and `player.stat-add` operations, `Events.MissionCompleted`; the `handle-messages` and `send-raw-messages` capabilities |
| 1.13 | `RegisterReloadable` and `IModuleReloadable` (a module's own data, reloadable as `<module id>/<name>` beside the GameData catalogs) |
| 1.14 | `Database` (`IModuleDatabase`): a module's own `mod_<id>_*` tables, created by migrations it ships and DatabaseMigrationTool applies; the `database` capability; module.json `Capabilities` (what the module cannot load without) |
| 1.15 | `MissionCompletedEvent.Mission`: the `Missions/Missions.json` mission a completed quest ran |
| 1.16 | `Events.PlayerStatChanged` (credits, experience, level, alien experience and alien level, with a `StatChangeReason`); `Events.GmCommandUsed`; `CombatResolvedEvent.AttackerOwner` and `TargetOwner` (a pet's owner); `ItemMovedEvent.Reason` |
| 1.17 | `StatChangeSource`; `PlayerStatChangedEvent.Source` and `ItemMovedEvent.Source`: who or what caused the change (the monster killed, the vendor, the other trader, the quest, the GM, the module) |
| 1.21 | The `player.announce` operation (chat line plus center-screen announcement) |
| 1.23 | `PlayerStatChanged` also reports shadow knowledge (`SK`, 573), the level-bar progress from level 200 on |
| 1.24 | `SessionInfo.ClientVersion`: the version string the character's client sent at login |
| 1.25 | `StaffRoles` (`IStaffRoles`): read and replace the GM role definitions, refresh an account's roles, list the GM commands and the other permissions; `ModuleGmCommand.Permissions`; the `read-gm-roles` and `manage-gm-roles` capabilities |
| 1.26 | `HealthResolved` and `AbsorbSpent` (every hit, miss, heal and spent absorb, see Health); `PlayerLeaving`; `PlayfieldPulse`; `World.ReadFighters`; `Actions.SendNow` |
| 1.27 | `TowerSites` (`ITowerSites`): the Notum Wars tower sites, their Control Towers and their timers; the `read-tower-sites` capability |
| 1.28 | `MissionRollRequest.TerminalKind`: whether the terminal is an individual or a team one |

## Context members

| Member | What it is |
|---|---|
| `ModuleId`, `ModuleDirectory`, `Log` | The module's identity, folder and prefixed logger. |
| `GetConfig<T>()` | Reads `Modules/<Id>/config.json`, or returns null when it is absent. |
| `RegisterConnectionFilter` | The byte filter for new zone connections. Only one module may register one. |
| `RegisterGmCommand` | Adds a `.name` GM command. Only during `Initialize` (see below). |
| `RegisterMessageObserver` | Watches N3 messages of the types it names (or all of them, 1.6), inbound, outbound or both. Only during `Initialize` (see below). |
| `RegisterVisibilityObserver` | Told when a client is told an entity exists and when it stops (1.6). Only during `Initialize` (see below). |
| `RegisterMissionRollHook` | Rolls mission terminal offers and decides what accepting one gives (1.10). Only during `Initialize`; only one module may register one (see Mission rolls). |
| `RegisterMessageHandler` | Handles inbound N3 messages of one type the engine has no reader for (1.12). Only during `Initialize`; one module per type (see Message handlers). |
| `RegisterReloadable` | Makes the module's own data reloadable while the zone runs, as `<module id>/<name>` (1.13). Only during `Initialize`; needs no capability (see GameData reloads). |
| `Database` | The module's own tables: `TablePrefix`, `Table(name)`, `OpenAsync()` (1.14, see Module database). |
| `StaffRoles` | The GM role definitions and what they can grant (1.25, see GM roles). |
| `TowerSites` | The Notum Wars tower sites, planet-wide (1.27, see Tower sites). |
| `Clock` | The clock every timestamp is on (1.6, see below). |
| `Events` | Gameplay events (see below). |
| `Knubot` | `Check(id, json)`, `Reload()`, `OverrideDirectory` (the `AO_REBIRTH_KNUBOT_PATH` folder). |
| `World` | Read-only snapshots: `Players()`, `Player(id)`, `Playfields()`, `Npcs(pf)`, `Npc(pf, instance)`, `Stat(entity, statId)`. `Session(characterId)` (1.5) reads the character's connection. `Cooldowns(characterId)` and `MessageCounts(sessionId)` (1.6). `ReadFighters(pf, list)` (1.26) reads a playfield's players live, only on its own tick. |
| `Actions` | `RefreshNpc(pf, instance)`, `SendSystemMessage(characterId, text)`, `SendFeedback(characterId, feedbackId)`, `RespawnNpc(pf, instance)`. From 1.5 also `Operations` and `Invoke(name, target, args)` (see below). From 1.8 `AccountSanctions(account, limit)` (see Account sanctions). `SendMessage` (1.12) and, on the player's own tick, `SendNow` (1.26) send a module's own message. |
| `GameData` | `OverrideDirectory` (the `AO_REBIRTH_GAMEDATA_OVERRIDE_PATH` folder), `Reloadable` (the names), `Reload(name)` (see below). |

`World` and `Actions` cover **this zone instance only**. A player or NPC on another instance is not found, and
actions on it return false.

## Events

| Event | Raised when |
|---|---|
| `NpcKilled` | An NPC died, after XP and quest credit. |
| `PlayerDied` | A player died. |
| `PlayerEnteredPlayfield` / `PlayerLeftPlayfield` | A player entered or left a playfield on this instance: login or logout, a zone change, or a move to or from another instance. |
| `PlayerLoggedIn` / `PlayerLoggedOut` | A character came into play from a login, or left play by logging out or a link-dead timeout. Zone changes do not raise these. |
| `NpcSpawned` / `NpcDespawned` | An NPC entered or left a playfield. |
| `KnubotChatOpened` | A player opened a Knubot chat (character, NPC instance, script id). |
| `PlayerActionAttempted` / `PlayerActionResolved` | A player's request to use something was decided, and how it ended (1.6, `observe-actions`; see below). |
| `CooldownStarted` / `CooldownEnded` | A lock was set on a player, or ran out or was cleared (1.6, `observe-actions`; see below). |
| `PlayerMovementCorrected` | The engine refused or rewrote a client position and pulled the client back (1.6; see Movement corrections). |
| `ItemMoved` | An item changed place: loot, pickup, trade, shop, bank, reward, creation, destruction (1.6). |
| `PlayerSpoke` | A player spoke in chat the zone handles (1.6, `observe-chat`; the text needs `read-chat-text`). |
| `CombatResolved` | A hit or miss involving at least one player was resolved (1.6). |
| `MissionCompleted` | A player completed a mission and its reward was committed (1.12; see Mission completion). |
| `PlayerStatChanged` | The stored credits, experience, level, alien experience, alien level or shadow knowledge of a player in play changed (1.16, SK from 1.23; see Audited stats). |
| `GmCommandUsed` | A character ran a GM command (1.16; see GM command audit). |
| `HealthResolved` | A hit, miss or heal between any two characters was resolved (1.26; see Health). |
| `AbsorbSpent` | A buff's absorb layer took damage (1.26; see Health). |
| `PlayerLeaving` | A player is about to leave a playfield, by zone change, move to another instance or logout (1.26). Their client still gets what `Actions.SendNow` sends it, ahead of the zone change. |
| `PlayfieldPulse` | About once a second on each playfield's tick (1.26), for work that belongs there. |

From 1.6 every event carries `Timestamp`, when the engine raised it on `Clock`. An event a client message caused
also carries `RequestTimestamp`: that message's `MessageSample.Timestamp`, so an observer can match the two exactly,
or 0 when no message caused it. `NpcSpawned` and `NpcDespawned` also carry `Position`, `Level` and `SpawnerId` (the
spawn point, stable across respawns and restarts, or 0).

## Threading

- **Event handlers run synchronously on the playfield tick.**
  - Keep them short, and never block (no I/O, waits or locks).
  - Event objects are built only when someone subscribes.
  - A handler that throws is logged; after 10 failures in a row it is unsubscribed.
  - A handler slower than 2 ms is reported.
- **`World` is safe from any thread.**
  - It returns immutable copies that never refer to live entities.
  - Values come from a snapshot each playfield publishes at the end of its tick, so they may be up to one tick stale.
  - A playfield publishes only for 30 s after someone reads it, so the view costs nothing when unused.
  - From a module thread, the first read of a playfield, or of a stat newly watched on an entity, can wait up to
    500 ms for the next tick.
  - From an event handler it never waits: it reads the current tick directly, or uses the last snapshot of another
    playfield.
- **`Actions` never run on the caller's thread.**
  - Each action is queued onto the target's playfield tick, and the returned task completes after it ran there.
  - The task is false when the target is gone, and also false after 10 s if the playfield was retired first.
  - Awaiting an action inside an event handler is pointless, because the action runs on a later tick.
- Module code never runs under an engine lock, except for event handlers, which are already on the tick.

## GM commands

During `Initialize`, a module calls `RegisterGmCommand(new ModuleGmCommand { Name, Usage, Summary, Execute })`.

- **How it runs:** the command runs exactly like a built-in one.
  - It can be typed in vicinity chat or relayed from the chat server.
  - It gets the same permission check (1.22): running `.name` needs `command.name` from one of the issuer's GM roles
    (`Config/GmRoles.json`). List it on the roles that should have it, or on the `everyone` role for every player.
    `RequiredGmLevel` is no longer used; it is kept so older modules load.
  - `-h` / `--help` opens its help popup.
- **Names:** 1–32 letters, digits, `-` or `_`, without the dot, compared ignoring case.
- **Clashes:**
  - A name another module already registered fails the second module's load.
  - A name a built-in command uses is checked when the zone builds its GM command dispatcher, before it accepts
    connections. That module is then shut down and unloaded with all its commands. If it is `Required`, zone
    startup fails.
- **`Execute`:** receives a `GmCommandInvocation`, with `CharacterId`, `PlayfieldId`, `GmLevel`, `Args`, `Target`,
  `Reply`, `ReplyError` and `ReplyUsage`, and (1.22) `HasPermission(permission)` for the module's own actions, e.g.
  `mymodule.reset`, granted by roles like any other permission.
  - It runs on the issuer's playfield tick, so it must be fast and never block. Hand slow work to another thread
    and answer with `Actions.SendSystemMessage`.
  - The invocation is valid only while the handler runs.
  - If the handler throws, the issuer sees "Command failed: …" and the exception is logged.

## GM roles

`StaffRoles` (1.25) works on the GM role definitions (`GmRoles.json`) while the zone runs. It is safe from any thread,
but not during `Initialize`: the services behind it do not exist yet.

- `Read()` returns `Version` (it changes whenever the definitions do) and `Json`, a `GmRoles.json` without comments.
- `Replace(json, expectedVersion, actor)` takes the whole content of a `GmRoles.json`. `actor` is for the log. The outcome is
  - `Replaced`: saved, and queued for everyone in play on this instance, who have it from their next tick. Other zone instances and chat follow within about two seconds.
  - `Rejected`: not valid; `Reason` says what is wrong.
  - `Stale`: `expectedVersion` is not the version in force. Null skips this check.
  - `Busy`: another engine is replacing them. `Failed`: they could not be saved.

  Unless it is `Replaced`, nothing changed.
- `Refresh(account)` does what `.role refresh` does, by login name, or for everyone in play with null.
- `Commands()` lists every GM command registered now, with the module that added it (null for a built-in).
- `Actions()` lists the permissions that are not a command's: the engine's, and those modules declare in
  `ModuleGmCommand.Permissions` (name and what it allows). Declaring one grants nothing.

**The engine checks only that definitions are valid.** Whoever calls `Replace` can give anyone every permission, so the
module must know who is asking and what they may change.

Zone, chat and login read the saved definitions from one file: `AO_REBIRTH_GMROLES_PATH`, else `gm-roles/GmRoles.json` in
the folder `AO_REBIRTH_SESSION_OWNERSHIP_DIR` names (on Windows, without either, `%LOCALAPPDATA%\AORebirth`). It wins over
the `Config/GmRoles.json` shipped with the build, which is only used until something is saved. To go back to the shipped
roles, stop the engines and delete the saved file. Keep it out of GameData: whoever can replace it is an administrator.

## Tower sites

`TowerSites.Read(playfieldId)` (1.27) returns every Notum Wars tower site, or one playfield's. It is safe from any thread,
but not during `Initialize`. It reads memory only, so an HTTP endpoint may call it on every request. Unlike `World` it covers
**every playfield**, whichever instance runs it; another instance's change is seen within about ten seconds.

- The snapshot has `LandControlEnabled` (false with no sites while land control is off, or for
  the first seconds of a zone start, before it has loaded) and `AsOfUtc`, the server's clock.
  Count timers down from `AsOfUtc`, not from the reader's own clock.
- A site has its playfield, number, name, QL range, centre, timing group and `Open` (false: switched off by the server).
- `ControlTower` is null unless a Control Tower stands. It has the QL and field type, the organization and side, its
  position, `OtherTowers`, `PlantedAtUtc`, `ShieldDown` and the gas: `GasPercent` (75, 25 or 5), `NextGasPercent` and
  `NextGasChangeUtc`. `AttackPenaltyUntilUtc` is set while the owners' own attack elsewhere holds the site at 25% or lower.
- `Vacancy` is set for a free site that was held before: when it was freed, and from when others and everyone may plant.

Who planted a tower is not included. Sides are 0 neutral, 1 clan, 2 omni.

## Capabilities

The `Capabilities` entry in Modules.json is optional.

- **A module with no entry** keeps 1.1 behaviour and may use everything.
- **A module with an entry** may use only what it lists. Any other member throws `UnauthorizedAccessException`, and
  the engine logs a warning the first time.
- **Unknown names** are ignored with a warning.
- **module.json `Capabilities` (1.14)** lists what the module cannot work without, for example
  `["read-sessions", "database"]`. Each must be a capability this engine knows and Modules.json grants, or the module
  does not load. The check runs before `Initialize`, so a module never has to probe for a grant (and must not call
  `World` during `Initialize`: the world view is not ready until the zone is built).

| Capability | Grants |
|---|---|
| `read-world` | every `World` member |
| `refresh-npc` | `Actions.RefreshNpc` |
| `send-messages` | `Actions.SendSystemMessage`, `Actions.SendFeedback` |
| `gamedata-reload` | `GameData.Reload` (reading `OverrideDirectory` and `Reloadable` needs nothing) |
| `respawn-npc` | `Actions.RespawnNpc` |
| `observe-messages` | `RegisterMessageObserver` (1.5) |
| `read-sessions` | `World.Session` (1.5), `World.MessageCounts` (1.6) |
| `observe-actions` | `PlayerActionAttempted`, `PlayerActionResolved`, `CooldownStarted`, `CooldownEnded`, `World.Cooldowns` (1.6) |
| `observe-visibility` | `RegisterVisibilityObserver` (1.6) |
| `observe-chat` | `PlayerSpoke` without the text (1.6) |
| `read-chat-text` | the text of `PlayerSpoke` (1.6) |
| `read-sanctions` | `Actions.AccountSanctions` (1.8) |
| `roll-missions` | `RegisterMissionRollHook` (1.10) |
| `handle-messages` | `RegisterMessageHandler` (1.12) |
| `send-raw-messages` | `Actions.SendMessage` (1.12), `Actions.SendNow` (1.26) |
| `database` | `Database.OpenAsync`, and shipping migrations at all (1.14) |
| `read-gm-roles` | `StaffRoles.Read`, `Commands` and `Actions` (1.25) |
| `manage-gm-roles` | `StaffRoles.Replace` and `Refresh` (1.25) |
| `read-tower-sites` | `TowerSites.Read` (1.27) |
| an operation's name | `Actions.Invoke` of that operation (1.5), for example `player.teleport` |

The operations that replace older actions are also granted by the older name: `refresh-npc` grants `npc.refresh`,
`respawn-npc` grants `npc.respawn`, and `send-messages` grants `player.message`, `player.announce` (1.21) and `player.feedback`.

## Knubot reloads

The client learns whether an NPC talks through Knubot (`HasKnubotData`) only when the NPC enters its view.

After `Knubot.Reload()`, or any other catalog reload, every playfield does the following on its own tick:
- It compares each spawned NPC against the old and new scripts.
- When an NPC gained a script, everyone who sees it gets `HasKnubotData = 1`.
- When an NPC lost one, they get an explicit `0`.

Chats that are already open keep the script they started with. `Actions.RefreshNpc` sends the same refresh for one
NPC on demand.

## GameData reloads

Most GameData loads once at startup. A module can reload the catalogs below while the zone runs.

**The override folder.** The `AO_REBIRTH_GAMEDATA_OVERRIDE_PATH` environment variable names a writable folder laid
over GameData. A file at a relative path in it replaces the shipped file at the same relative path, for example
`<override>/MonsterCombatRules.json`. With the variable unset, or the file absent there, the shipped file is used.
For the NpcScripts folder this works per file: an override script replaces the shipped script with the same path, and
one only in the override folder is added. `AO_REBIRTH_KNUBOT_PATH` is separate and keeps its own merge rules.

**What a reload does.** `GameData.Reload(name)` reads the named catalog's files again on a worker thread, never on a
playfield tick, and swaps the result in whole. A lookup sees the old data or the new, never a mix.
- A file that fails to read or parse keeps the old data. The result has `Ok = false` and the error in `Problems`.
- An unknown name returns `Ok = false` with a problem; it does not throw.
- One reload runs at a time.

**What it reaches.** A reload changes what the next lookup sees. Anything already spawned keeps its state until it
respawns. `Actions.RespawnNpc(pf, instance)` removes an NPC as if it died (no corpse, loot or XP) and spawns its spawn
point again at once, skipping the respawn timer and chance, from the current catalogs. Every NPC of that spawn point
respawns together. It returns false, and leaves the NPC in place, when the NPC has no spawn point that respawns:
GM-spawned NPCs, pets, content placements, quest objectives and one-shot points. GMs have the same as `.npc respawn`
on the selected NPC.

| Name | Reads | Notes |
|---|---|---|
| `MonsterCombatRules` | `MonsterCombatRules.json` | Features, hates and pets. |
| `NpcTemplates` | `NpcTemplates.json` | |
| `NpcScripts` | `NpcScripts/` | A running script keeps its program until the NPC respawns. A file with a problem is left out and listed, as at startup. |
| `ItemTemplates` | `ItemTemplates.json` | Items already minted or spawned keep their template. Reloads `Knubot` too, because Knubot item conditions resolve hashes when the scripts load. |
| `Knubot` | `Knubot/` plus `AO_REBIRTH_KNUBOT_PATH` | Same as `Knubot.Reload()`. |

**Module data (1.13).** A module registers its own files with `RegisterReloadable(IModuleReloadable)` during
`Initialize`. Each is listed after the catalogs above as `<module id>/<name>` (for example `MissionModule/IccShop`)
and reloads through every path a catalog does: `GameData.Reload`, the debug tools' `gamedata_reload`. The name is
1-32 letters, digits, '-' or '_', unique within the module; a module name always holds the '/', so it never shadows a
catalog. `Reload()` runs on a worker, one reload at a time, while the module's handlers keep running: it reads the
files from the module folder again and swaps an immutable result in with one reference write, or keeps the old data
and returns `Ok = false` with the reason. A module that fails to load or start takes its reloadables with it.

Everything else stays load-once, including WaterExits, PetTypes, items.dat, playfield data, navmeshes, dungeon
generation, Gameplay.json and Config.

**Instances.** Each zone instance holds its own catalogs. A module running on every instance reloads on every
instance; nothing coordinates reloads across instances.

## Message observers

`RegisterMessageObserver(observer, new MessageSubscription { MessageTypes = [...], Directions = ... })` watches N3
messages on this instance's connections (1.5). `MessageTypes` holds N3 message type ids; `AORebirth.Modules.Network.MessageTypes`
names the common ones. Observers only watch: every message is handled exactly as it would be without one.

- **Where they run.**
  - Inbound: on the connection's receive thread, in wire order, once the session is in play, before the message is
    queued for the playfield.
  - Outbound: on the connection's send thread, in wire order, just before the message is written.
  - Never on a playfield tick, never under an engine lock.
- **What an observer gets.** `OnMessage(in MessageSample sample)`, valid only during the call:
  - `SessionId` (the same id as `World.Session`), `CharacterId` (0 before one is bound), `Direction`, `MessageType`;
  - `Timestamp`: `Stopwatch.GetTimestamp()` when the bytes were read from the socket (inbound) or written (outbound);
  - `Body`: the plaintext message, header included (outbound: before compression);
  - `Fields`: the message's fields by name (below).
- **Cost.** A message type nobody subscribed to costs one dictionary lookup. An outbound message's fields are parsed
  back from its bytes only when an observer reads one.
- **Failures.** `OnMessage` must not block or allocate. One that throws is logged; after 10 failures in a row it is
  removed. One slower than 2 ms is reported, at most once a minute.
- **Logging.** Each subscription is logged at startup with its directions and types.
- **Every type (1.6).** `AllTypes = true` observes every message; `MessageTypes` is then ignored. It costs a call per
  message, so its subscription is logged as a warning. It is for tools that need everything (a packet logger,
  protocol research).
- **Counts (1.6).** `World.MessageCounts(sessionId)` (`read-sessions`) returns how many messages of each N3 type the
  connection received and sent since it opened. The engine counts every message anyway, so a module can fingerprint a
  client without observing every message. Live counters, never a snapshot; null when the connection is not on this
  instance.

### Fields

`Fields.TryGetInt / TryGetFloat / TryGetIdentity / TryGetString(name, out value)` read a property path of the engine's
parsed message: `MoveType`, `Coordinates.X`, `Target[0].Instance`. An enum reads as its integer, an identity as an
`EntityRef`. A name the message lacks, an index past the end, or a value of another kind gives false; a module treats
that as "not available". A path through a base type is read on the runtime type (`FollowTarget`'s `Info`).

These names are guaranteed (ZoneEngine_New.Tests `ModuleMessageApiTests` locks them):

| Message | Names |
|---|---|
| `CharDCMove` | `Identity`, `MoveType`, `Position.X`, `Position.Y`, `Position.Z`, `Heading.X`, `Heading.Y`, `Heading.Z`, `Heading.W`, `DeltaTime`, `Unknown2`, `Unknown3` (1.12; the earlier `Coordinates.*`, `Unknown1`, `AuxA` and `AuxB` still resolve to these, `AuxA`/`AuxB` now as ints) |
| `Attack` | `Identity`, `Target`, `Action` |
| `StopFight` | `Identity`, `Unknown1` |
| `CastNanoSpell` | `Identity`, `NanoId`, `Target`, `Caster` |
| `CharacterAction` | `Identity`, `Action`, `Target`, `Parameter1`, `Parameter2` |
| `GenericCmd` | `Identity`, `Action`, `Count`, `User`, `Target`, `Source` (1.12; the earlier `Target[0]` still resolves to `Target`) |
| `LookAt` | `Identity`, `Target` |
| `FollowTarget` | `Identity`, `Type`, `Unknown1` (the move type), `Info.Target`, `Info.Unknown1`..`Info.Unknown4` (only a follow of a target), `Info.Waypoints[n].X` (only an NPC path) (1.12; the earlier `Info.MoveType` still resolves to `Unknown1`; a stop is a target follow with move type 21, so `Info.Flag` is gone) |
| `CharSecSpecAttack` | `Identity`, `Target`, `Stat` (1.6) |
| `GenericCmd` (1.6) | `Temp1` (the accept or deny reply) |
| `Feedback` | `Identity`, `MessageId` (1.6) |
| `ChatText` | `Identity`, `Text` (1.6) |

Other names usually work too, but may change with the engine's message types.

## Sessions

`World.Session(characterId)` (1.5, `read-sessions`) returns the character's connection on this instance, or null when it
is not in play here or is link-dead: `SessionId`, `CharacterId`, `AccountName`, `RemoteAddress` and `ConnectedAtUtc`.
A zone change opens a new connection, so `SessionId` and `ConnectedAtUtc` change with it. It reads the live session,
never a snapshot, so it never waits. It needs its own capability because it carries the account and IP address.

## Operations

`Actions.Invoke(name, target, args)` (1.5) runs a named operation the engine registers; `Actions.Operations` lists them,
with their target kind, parameters, the capability they need and whether this module is granted it. New operations are
engine additions and don't change the module API.

- **Where they run.** Player and NPC operations on the target's playfield tick, account operations on a worker thread.
  The task completes after the operation ran.
- **Results.** `Invoke` never throws for an unknown name, a wrong target or bad arguments; the result's `Code` says why:
  `unknown_operation`, `bad_target`, `bad_args`, `not_here` (not on this instance or not in play) or `failed`. It throws
  `UnauthorizedAccessException` when the module is not granted the operation.
- **Arguments.** `OperationArgs.Of(("x", 1.0f), ...)` holds int, float, bool and string values. A float parameter also
  takes an int.
- **Declaring them.** module.json may list `"Operations": ["player.kick", ...]`. A listed operation this engine does not
  offer, or that Modules.json does not grant, fails that module's load (the zone's, when it is `Required`).
- **Logging.** Every invoke is logged with the module, operation, target, arguments and result.

| Operation | Target | Arguments | What it does |
|---|---|---|---|
| `npc.refresh` | NPC | | As `RefreshNpc`. |
| `npc.respawn` | NPC | | As `RespawnNpc`. |
| `player.message` | character | `text` | As `SendSystemMessage`. |
| `player.announce` | character | `text` | The text as a system chat line and in the center-screen announcement window, as the shutdown countdown shows its lines (1.21). A host older than 1.21 answers `unknown_operation`; fall back to `player.message`. Granted by its name or by `send-messages`. |
| `player.feedback` | character | `id` | As `SendFeedback`. |
| `player.teleport` | character | `playfield`, `x`, `y`, `z` | Within the character's playfield, a soft teleport as `.tp` does. To another playfield, the normal playfield transfer (to another instance too), with no exit-proxy return. An unknown playfield is `bad_args`. |
| `player.kick` | character | `reason` (optional) | Logs the character out as a client logout does, with the normal logout save. |
| `account.ban` | account | `reason` (optional) | Bans the account permanently. From 1.8 this is a sanction row (see Account sanctions) instead of `login.Flags`, and the account's characters in play are removed. |
| `account.suspend` | account | `seconds` (60 to ten years), `reason` (optional) | Suspends the account for that long; it ends by itself. The account's characters in play are removed (1.8). |
| `account.unban` | account | `reason` (optional) | Lifts every active suspension and ban, and a pre-1.8 `login.Flags` ban. Fails when there is none (1.8). |
| `server.shutdown` | none | `seconds` (1 to 86400), `message` (optional), `reason` (optional) | Shuts this zone instance down the normal way (players saved) after a countdown, as `.shutdown` does: every online player is told at the start and at the usual checkpoints (1 hour ... 1 second), with `message` after each line. Scheduling again replaces the countdown (1.7). |
| `server.shutdown-abort` | none | `reason` (optional) | Cancels a scheduled shutdown and tells online players; fails when none is scheduled (1.7). |
| `player.purchase` | character | `anchorType`, `anchor`, `lowId`, `highId`, `quality`, `stat`, `price`; optional `anchorTemplates` | Sells the player one item (`lowId`/`highId` at `quality`) for `price` of the stat `stat`, at the dynel `anchorType`:`anchor` (a terminal, or an NPC that is not a pet, on the player's playfield within reach; never a player). With `anchorTemplates` (comma-separated item template ids) the anchor must be a terminal made from one of them. The engine checks the anchor and reach, that no trade or shop window is open, uniqueness and room, then saves the item and the new balance in one transaction before applying either. The balance is the stat's base value; a bonus on the currency is never spendable. Refusals: `not_at_anchor`, `insufficient`, `no_room`, `unique_held`, `busy` (`PurchaseCodes`), else `failed`. What is for sale and at what price is the module's (1.12). |
| `player.stat-add` | character | `stat`, `amount` | Adds `amount` (negative takes away) to the base value of the player's stat, kept at 0 or more (cash within its limit), sends it to the client and stores it right after through the write-behind lane, ahead of any logout, zone change, trade or mission save. The result's message is the new value (1.12). |

## Account sanctions

Suspensions and bans live in `account_sanctions` (1.8). A row blocks the account while it is not lifted and has not ended; a ban has no end.

- **Where they apply:** LoginEngine and the account broker refuse a sanctioned account, and the zone refuses its handoff ticket.
- **Characters in play:** issuing one removes the account's characters on this instance at once (they are told why). Every instance also checks its players once a minute, so a sanction issued on another instance, or written to the database directly, removes them within a minute.
- **Issuer:** a row records who issued it: `gm:Name` for a GM command, `module:Id` for a module (set by the engine, not by the module).
- **GM command:** `.account info <target>`, `.account suspend <target> <duration> [reason]` and `.account history <target>` (level 100), `.account ban <target> [reason]` and `.account unban <target> [reason]` (level 1000). A target is an account or character name, or `account:NAME` / `char:NAME`. Durations combine s, m, h, d and w, such as `1d12h`.
- **`Actions.AccountSanctions(account, limit)`:** the account's rows, newest first, as `AccountSanctionInfo` (times UTC, `EndsAtUtc` null for a ban, `Active`). Needs `read-sanctions`.

## Clock and timestamps

`Clock` (1.6) is `Stopwatch.GetTimestamp()`, the clock `MessageSample.Timestamp` and every event's `Timestamp` use.
`Now` and `Frequency` give the current tick and ticks per second, so an interval is a subtraction divided by
`Frequency`. `ToUtc` and `FromUtc` convert through one offset taken when the zone started: they agree with each other
but drift from wall time by the system clock's adjustments, so use them for intervals, not calendar dates.

## Actions and cooldowns

`PlayerActionAttempted` and `PlayerActionResolved` (1.6, `observe-actions`) report every request a player makes to use
something: an item (`ItemUse`, `ItemUseOn`), a nano (`NanoCast`), a special attack, a perk, or the start of a fight
(`FightStart`). They are raised where the engine decides, so they report what the engine did, not what the client asked.

- **Attempted** is raised once per request: `Started` (runs now), `Queued` (behind the use queue or a cast) or
  `Refused`, with an `ActionRefusal` (`Cooldown`, `Busy`, `QueueFull`, `Requirements`, `Resources`, `Target`, `Range`,
  `LineOfSight`, `State`, `Other`). A `Cooldown` refusal names the lock (`Cooldown`) and how long it still had (`ReadyIn`).
  A request the engine drops without deciding (a malformed message) raises nothing.
- **Resolved** is raised once for every `Started` or `Queued` request, when it ends: `Executed`, `Interrupted`,
  `Missed`, `Resisted`, `Failed` (refused when it came to run) or `Cancelled` (replaced, or the player left first).
- `AbilityId` is the item's template id, the nano id, the special's stat id or the perk id; `Item` carries the item.
  `Detail` is the engine's own reason for logs, not a stable contract.
- Auto-attack swings are the server's own timer, not requests; they appear in `CombatResolved`.

`CooldownStarted` and `CooldownEnded` (1.6, `observe-actions`) report locks on players: `SkillLock` (by skill stat),
`NanoRecharge` (caster-wide), `NanoLine` (by strain) and `PerkLock` (by perk).

- **Started** fires when a lock is set, with the server's `Duration` after modifiers, the `Deadline` on `Clock`, the
  action that caused it, and `ClientDuration`: what the client was told, or null when it is told nothing. The client is
  told the unmodified length of a skill lock, so the two can differ.
- **Ended** fires on the tick that clears it, `Expired` or `Cleared` early (a reset, a GM, death rules). For a lock with
  an "available" message (SpecialAvailable, PerkAvailable) it fires on the tick that sends it, with `ClientNotified`.
- Locks restored at login or a zone change raise no `Started`; `World.Cooldowns(characterId)` lists every running
  lock, those included. It follows the snapshot rules of `Stat`.

## Visibility

`RegisterVisibilityObserver(observer, new VisibilitySubscription { EntityTypes = [...] })` (1.6, `observe-visibility`)
is told when the server tells a client that an entity exists, and when it stops: the moment a player could first have
seen something, which is not the entity's spawn. An empty `EntityTypes` means NPCs only.

- **Where it runs.** On the playfield tick, where the engine adds an entity to or removes it from a player's
  interest set, as the spawn or despawn message is queued to that client.
- **What it gets.** `OnVisibility(in VisibilitySample sample)`: `CharacterId` (whose client), `PlayfieldId`, `Entity`,
  `Visible`, `Reason` (`Spawned`, `EnteredRange`, `PlayerArrived`, `Despawned`, `LeftRange`, `PlayerLeft`) and
  `Timestamp`.
- **Cost.** It is the highest-volume hook, so it is an observer with a struct sample rather than an event. With no
  observer it costs one field read. `OnVisibility` must not block or allocate; failures and slow calls are handled as
  for message observers.

## Movement corrections

`PlayerMovementCorrected` (1.6) reports each pull-back, so an anti-cheat module can count violations. `Reason` says
why:

- `Speed`: the move was farther than the character's travel budget allowed. The client was pulled back.
- `Jump`: the move was farther than even a full budget allows, a teleport-style hop. The client was pulled back.
- `Rooted`: the character is rooted or stunned and its client drifted. The client was pulled back.
- `Bounds`: the position was outside the playfield. The move was refused but the client is **not** pulled back.
- `Height` (1.9): the position was higher above the floor than a jump, a fall or a slope explains. The client was
  pulled back.

The engine judges client moves against a travel budget. Travel is earned at the character's top speed (5% tolerance)
for the real time that passes, and each accepted move spends its XZ distance from the last accepted position. At most
6 s of travel is banked while moving (a running or following client reports only about every 5 s), and 1 s while
standing. Sending packets faster earns nothing. GMs are not judged and raise no `Speed` or `Jump`.

Height is judged too. A position on a floor the server knows is always fine. Off the floor, it may be no higher than
the jump height plus 3 m above the floor under it, or above where the character last stood. After 3 s of airtime the
allowance above the takeoff point shrinks at 2 m/s, so a client cannot walk on air off a ledge. Not judged: GMs,
flyers and characters that may fly (a flight effect where flying is allowed), swimmers, and positions with no
collision under them at all.

From 1.9 the event also carries the measurements:

- `Distance`: the XZ metres the move covered. For `Height`, how high above the floor under it the position was.
- `Allowed`: the metres it could have covered, or for `Height` how high it could have been. `Distance - Allowed` is
  the size of the violation.
- `MaxSpeed`: the top speed in m/s the move was judged against. While the character may fly (a running flight effect
  where flying is allowed) it is at least the flight speed, as the client can switch itself into flight.
- `SinceLastAccepted`: the seconds since the engine last accepted a position from this client.
- `RefusedMoves` (`Speed`, `Jump` and `Height`): how many moves were refused since the previous such event, this one
  included.

Pull-backs and their events come at most twice a second per player, so use `RefusedMoves` to count refused moves.
A single `Speed` after lag, a zone landing or a long fall can be legitimate; a hack shows as repeated corrections.
`Bounds` can also appear at a zone edge while the client zones. To act on a player, use the `player.kick`,
`player.teleport`, `account.suspend` or `account.ban` operations.

## Item moves

`ItemMoved` (1.6) reports every item changing place for a player, so loot, pickups, trades, shops, the bank and
rewards look the same: `Item`, `Count`, `From` and `To` (an `ItemPlace`: the kind, and its owner or container such as
the corpse, the shop NPC or the other trader). `From None` means created (a reward, a GM spawn) and `To Destroyed`
deleted or consumed. Rearranging slots within one place of one character is not raised. From 1.16 `Reason` (a
`StatChangeReason`) is `Gm` for anything a GM command moves and `Module` for a module operation; `Quest`, `Daily`,
`Tradeskill` and `Dialogue` for items those create; otherwise `Other`, where `From` and `To` tell the story. From 1.17
`Source` (a `StatChangeSource`, see Audit sources) names who was on the other side, resolved as the item moved: the GM or
module under those reasons, else what the engine path names (the reward, the shop's vendor, a Need or Greed corpse), else
the owner of a `Corpse`, `Shop`, `Trade` or `World` place in `From` (or else `To`). For corpse loot that is who died,
with their template hash, name and level, even after the corpse or NPC is gone.

## Chat

`PlayerSpoke` (1.6, `observe-chat`) reports chat the zone handles: the channel (`Vicinity`, `Say`, `Shout`, `Whisper`,
`Emote`, `Team`, `Other`) and the text's `Length`. `Text` is filled only for a module that also has `read-chat-text`,
because chat is personal. Tells and channels go through the chat server and are not seen here.

## Combat

`CombatResolved` (1.6) reports every resolved hit or miss with at least one player as attacker or target: `Attacker`,
`Target`, `Source` (`AutoAttack`, `Special`, `Nano`, `Item`, `Perk`, `Pet`, `Environment`), `SourceId`, `Result`
(`Hit`, `Critical`, `Miss`, `Evaded`, `Resisted`, `Blocked`), `Amount` (after absorbs) and `DamageType`. Fights
between NPCs are left out to keep the volume down. From 1.16 `AttackerOwner` and `TargetOwner` name the player who
owns a pet attacker or target (empty otherwise), so a pet's damage counts toward its owner.

## Health (1.26)

`HealthResolved` is raised once for every hit, miss and heal between any two characters, creatures among themselves
too, after the health changed and before a killing hit's death is handled. It is a struct: raising it allocates nothing.

- **Who.** `Actor` and `Target` with their owners (pets), names and levels. A nano's tick names its caster, also after
  that character left the playfield. Damage nobody did has an empty `Actor`.
- **What.** `Kind`, `Source` and `SourceId`: `Weapon` (low item id, 0 unarmed; `Slot` as AttackInfo has it), `Special`
  (stat id), `Nano` (its landing) and `NanoOverTime` (its later ticks), `Perk` (the action's item id, with the nanos it
  casts and their ticks), `Proc` (the nano, else the weapon), `Item`, `Reflect`, `DamageShield`, `Other`. `DamageType` is
  the AC stat.
- **How much.** `Amount` is the health really taken or given back; `Over` the overkill or overheal; `Absorbed` what
  absorb layers and the nano shield took, `Reflected` what reflect turned away. A miss, a resist, a hit wholly absorbed
  and a heal on a full target are all raised, with `Amount` 0.
- **Returned damage** is the reflector's own event, `Reflect` and `DamageShield` apart, against whoever hit.
- Passive regeneration, respawns and other resets of health raise nothing. A perk's or proc's nano restored at login
  ticks as `NanoOverTime`, and the caster of a restored nano who is not here has no name.

`AbsorbSpent` names the buff, its caster and the amount, once for each buff that gave, before the hit's `HealthResolved`.
`CombatResolved` is unchanged.

## Audited stats (1.16)

`PlayerStatChanged` reports every change to the stored value of a player's `Cash` (61), `XP` (52), `Level` (54),
`AlienXP` (40), `AlienLevel` (169) and, from 1.23, `SK` (573), whatever path changed it: `CharacterId`, `PlayfieldId`, `Stat`, `Before`,
`After`, `Delta`, `Reason`, `Timestamp` and `RequestTimestamp`. It is raised on the player's playfield tick as the value
changes, so a module can keep running totals (credits gained per hour, experience per kill) and compare them with
`CombatResolved` (damage done, largest hit), `ItemMoved` and `MissionCompleted` to flag a character for review. Loading a
character raises nothing, and a buff never changes a stored value. From level 200 a character's `XP` stops moving and its
level bar is `SK` (shadow knowledge), so a kill, quest or daily reward past 200 raises an `SK` change, not an `XP` one; at
the 220 cap neither moves.

`Reason` (`StatChangeReason`) says what the engine was doing: `Kill`, `Quest`, `Daily`, `Tradeskill`, `Lockpick`,
`Trade`, `Shop`, `Dialogue`, `Loot`, `OrgBank`, `Fee`, `Death`, `Gm` or `Module`. A GM command or a module operation
stays the reason for everything it causes, so a GM-given level or a module payout never reads as earned. `Other` is a
path the engine does not label; for an audit it is the one worth a second look. The event needs no capability.

### Audit sources (1.17)

`Source` (`StatChangeSource`) says who or what caused the change, filled by the engine as it happens: `Entity` (the
dynel on the other side), `TemplateId` (a terminal's item template id), `Hash` (an NPC's template hash, the key of
`NpcSpawnEvent.NpcHash`, or a vending terminal's vendor template hash), `Name`, `Level`, `DetailId` and `Detail`. Unused
fields are empty (0 or ""; strings are never null) and `IsEmpty` is true when none is set. Per reason:

| Reason | Source |
| --- | --- |
| `Kill` | The NPC killed (`Entity`, `Hash`, `Name`, `Level`). `DetailId` 0 when the player's team share was credited to them, else the teammate it was credited to (the team's highest damager). |
| `Quest` | `Name` the quest's title, `Detail` its quest id. |
| `Daily` | `DetailId` the reward item id; `Name` its name for the daily login reward. |
| `Tradeskill` | `DetailId` the result item id, `Name` its name, `Detail` `source+target` item ids. |
| `Lockpick` | The door (`Entity`, `Level` its lock difficulty). |
| `Trade` | The other player. |
| `Shop` | The vendor NPC, or the vending terminal when no NPC runs it (`Hash` its vendor template hash); `TemplateId` the terminal's item template id, `DetailId` its vendor id. |
| `Dialogue` | The NPC talked to. |
| `Loot` | Who died (`Entity`, `Hash`, `Name`, `Level`, captured at death), `DetailId` the corpse. |
| `OrgBank` | `DetailId` the org id, `Name` its name. |
| `Fee` | `TemplateId` the save terminal's item template id, `Name` its name. |
| `Death` | The killer when known. |
| `Gm` | The GM (`Entity`, `Name`, `Level`), `Detail` the command name, `DetailId` the GM level it ran at. |
| `Module` | `Name` the module id, `Detail` the operation name. |
| `Other` | Empty. |

A GM command or module operation keeps its own source for everything it causes, so a GM's `.set cash` on another player
carries the GM's character in `Source.Entity` and joins `GmCommandUsed` without guessing.

## GM command audit (1.16)

`GmCommandUsed` is raised after every GM command a character runs, whether typed in vicinity chat or relayed from a chat
channel or tell: `CharacterId` (the issuer), `PlayfieldId` (where it was issued), `Command` (without the '.'), `Args`
(as typed, split on whitespace), `GmLevel`, `Permission` and `Roles` (1.22; `RequiredGmLevel` is 0 since), `Target` (what the issuer had selected, which most
commands act on; empty for nothing or themselves), `Outcome`, `Timestamp` and `RequestTimestamp`. `Outcome` is
always `Executed` (the command ran; it may still have answered with its usage). Unknown command names, help requests,
refusals for a missing permission and commands that threw raise nothing.
What the command changed shows in the other events with reason `Gm` (`PlayerStatChanged`), so a module can tie a GM's
`.set cash` to the credits it gave. The event needs no capability.

## World additions (1.6)

- `PlayerInfo` adds `InCombat`, `IsSitting` and `IsMoving` (from the motor).
- `NpcInfo` adds `SpawnedAt` (on `Clock`) and `Hostile` (attacks players on sight).
- `MessageTypes` adds `CharSecSpecAttack`, `Feedback`, `ChatText`, `SpecialAttackInfo`, `MissedAttackInfo` and
  `TemplateAction`.

## World additions (1.7)

- `PlayerInfo` adds `TeamId` (0 when not in a team), `TeamLeader` and `OrgId` (0 when not in an organization).
  Two players share a `TeamId` exactly when they are in the same team; it is stable while that team exists, and a
  team re-formed later gets a new one. Same snapshot rules as the other fields (`read-world`, up to one tick stale).
  There is no team-change event: compare `TeamId` between snapshots.
- `server.shutdown` and `server.shutdown-abort` drive the engine's own timed shutdown (the `.shutdown` GM command), so a
  module's countdown and a GM's are the same one: either can replace or cancel the other. Each needs its own name as a
  capability. They shut down this zone instance only.

## Mission rolls (1.10)

Mission terminals are run by the module that registers an `IMissionRollHook` (`AORebirth.Modules.Missions`). Without
one, a terminal answers "This mission terminal is out of service." Both methods run on the player's playfield tick and
must return quickly. A hook that throws refuses that roll or accept.

- **`Roll(MissionRollRequest)`** gets the roller (character, level, profession, breed, side, team), the terminal
  (1.28: `TerminalKind`, `Individual`, `Team` or `Unknown`) and its playfield, the difficulty slider as sent and the six sliders as -100 to 100. It returns
  `MissionRollResult.Of(offers, message?)` (at most 5 are shown) or `MissionRollResult.Refuse(message)`.
- **A `MissionOffer`** is both what the window shows and the mission accepting it gives: a generated quest with its
  own ACG dungeon, the same inputs as a Quests.json quest's `Dungeon` (`Kind`, `Title`, `Description`, `Quality`,
  `Credits`, `Experience` (or `ExperienceByLevel`: XP by the holder's current level, which the offer, each team holder's journal and the payout use), `RewardItems` by item hash, `IconId`, `Team`, `LifetimeHours`, `Objective` hashes and
  `Dungeon`: entrance playfield and instance, floors, style, population, level spreads, tokens, chests, mob loot).
  Before it is shown the engine checks it, picks its entrance when none is named and resolves the reward item ids;
  accepting uses that same entrance and those items. An unusable offer is left out with a warning naming its `Key`.
- **`Accept(MissionAcceptRequest)`** is called only for an offer this hook made to that player, still offered, with
  the player at the terminal. The request carries the offer as shown. It returns a `MissionAcceptDecision`:
  `GiveOffered()`, `Give(otherMission)`, `GiveQuest(hash, quality?)` (a Quests.json quest), `Handled()` (the module
  did it itself) or `Refuse(message)`. Every decision takes an optional chat message.
- An offer is used once: after any decision except `Refuse`, or a give that fails (full inventory, no dungeon), it is
  gone. The next roll replaces the player's offers.

```csharp
public sealed class Missions : IZoneModule, IMissionRollHook
{
    public void Initialize(IZoneModuleContext context) => context.RegisterMissionRollHook(this);
    public void Shutdown() { }

    public MissionRollResult Roll(MissionRollRequest request) => MissionRollResult.Of(new[]
    {
        new MissionOffer
        {
            Key = "kill-1", Kind = MissionKind.KillPerson, Title = "Clear the outpost",
            Description = "Terminate the leader.", Quality = Math.Min(request.Level, 250), Credits = 500 * request.Level,
            Experience = 1000 * request.Level, Dungeon = new MissionDungeon { Playfield = 505 }
        }
    });

    public MissionAcceptDecision Accept(MissionAcceptRequest request) => MissionAcceptDecision.GiveOffered();
}
```

## Message handlers (1.12)

A server with a client of its own can add messages of its own. `RegisterMessageHandler(messageType, handler)`
(`handle-messages`) makes the module the reader of one inbound N3 type: a type the engine has no reader for (a type
in the engine's `N3MessageType` is refused), and that no other module took.

- **Where it runs.** `Handle(in ModuleMessage)` on the player's playfield tick, once the session is in play, in wire
  order with the player's other messages. It must return quickly and not block; an operation it invokes runs on the
  tick after it returns, so it awaits the task from a continuation, never inline.
- **What it gets.** `SessionId`, `CharacterId`, `PlayfieldId`, `MessageType`, the N3 header's `Identity` (as the client
  wrote it; the engine does not check it), `Timestamp` (when the bytes were read) and `Body`: the bytes after the N3
  header, as the message's wire layout lays them out, big-endian. Valid only during the call.
- **Failures.** A handler that throws is logged; after ten failures in a row it is removed and the type is dropped.
  One slower than 2 ms is reported, at most once a minute.
- **Observers and counts** see the message like any other: `MessageCounts` counts it, an `AllTypes` observer gets it.

`Actions.SendMessage(characterId, messageType, body)` (`send-raw-messages`) sends the character an N3 message of a
module's own type: the engine writes the packet header and the N3 header (the type, the character's identity, the byte
1) and appends `body` as given, at most 8163 bytes. False when the character is not in play on this instance. It is
queued for the player's tick; `Actions.SendNow` (1.26) sends the same at once, in order with what the engine sends, and
works only on the tick of the playfield the character is on.

The engine reads neither message; the client library that defines them is the layout's authority (Lost Eden's are in
`LostEden.Protocol.Extensions`).

## Mission completion (1.12)

`Events.MissionCompleted` is raised on the player's playfield tick after a mission's reward is committed and paid:
`CharacterId`, `PlayfieldId`, `QuestId`, `Generated` (a terminal mission or a Quests.json dungeon quest), `Mission`
(the `Missions/Missions.json` mission it ran, empty without a dungeon; 1.15), `Title`,
`Quality` (0 for an ordinary quest), `Killed`/`Total` (a generated mission's dungeon kill share; 0/0 when unknown),
`Credits` and `Experience` the engine paid after any completion split, `RewardWon` (the reward roll; null without one)
and `Timestamp`. What a module pays on top (Lost Eden's ICC Commendations, through `player.stat-add`) is its own and
is saved with the character's next save, as experience is.

## Module database (1.14)

A module may own tables in the server database. It never touches the engine's tables (characters, items, accounts and
the rest change only through `Actions`); its own are named `mod_<module id in lower case>_<name>`, for example
`mod_missionmodule_icc_purchases`.

- **Ids:** only a module whose id is a letter followed by letters and digits (at most 32) may own tables, so no two
  modules' prefixes overlap.
- **Migrations:** the module ships `Modules/<Id>/Migrations/NNNN_lower_case_name.sql`, applied in file-name order.
  The zone never runs them. DatabaseMigrationTool does, with the server's own migrations and under the same backup,
  engines-stopped and schema-lock rules: `status`, `validate`, `plan` and `migrate` take `--modules <Modules folder>`
  (`Run-DatabaseMigration.bat` passes its `Modules` folder). Each applied migration is recorded in
  `module_schema_migrations` (module id, file name, SHA-256 of the script with LF line endings).
- **What a migration may do:** `CREATE`/`ALTER`/`DROP`/`TRUNCATE TABLE`, `CREATE`/`DROP INDEX`, `INSERT`, `REPLACE`,
  `UPDATE` and `DELETE`, each on the module's own tables only. Table names are lower case (MySQL table names are
  case-sensitive on Linux). Foreign keys may reference only the module's tables, and named constraints start with the
  prefix (constraint names are unique across the database). The tool refuses the whole run when any statement does
  anything else: qualified `db.table` names, `SELECT`, `JOIN`, `CREATE TABLE ... LIKE`, temporary tables, views,
  routines, triggers, events, grants, users, locks, files, `SET` or executable `/*! */` comments. Write identifiers
  that are SQL keywords in backticks. A migration that only changes rows runs in one transaction with its ledger row;
  one with DDL cannot, because MySQL commits each DDL statement.
- **Never edit an applied migration.** Ship the next number instead.
- **At load:** a module that ships migrations needs the `database` capability. All of its migrations must be applied
  with the hashes recorded, in order, and no applied migration may be missing from the module. Otherwise the module
  does not load (zone startup fails when it is `Required`), and the log says which.
- **At run time:** `Database.OpenAsync()` returns an open `DbConnection` from the module's own pool (at most 8
  connections). Use it with ADO.NET and parameters, and dispose it. It throws on a playfield tick: event, GM command
  and message handlers hand database work to another thread. `Database.Table(name)` gives the full table name.