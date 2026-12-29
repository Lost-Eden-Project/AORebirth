# Movement netcode

How a player's movement is simulated, sent, checked and shown for clients that speak the movement messages. The reasons
and the measurements behind it are in [MOVEMENT_NETCODE_PLAN.md](MOVEMENT_NETCODE_PLAN.md).

In one sentence: the client sends its **keys**, numbered, 32 to a second; client and server step the same N3Lite body
with them; the client shows its own step at once and is only put right when the two bodies differ.

A client that never says it speaks these messages moves as before, by `CharDCMove`. Nothing changes for it.

## Code

| Where | What |
|---|---|
| `LostEden.Protocol.Extensions/MovementMessages.cs` | The messages |
| `LostEden.Protocol.Extensions/Netcode/` | What client and server share: commands, body state, `MovementPredictor`, `CommandPacer`, `PositionSmoother`, `SnapshotBuffer`, `ServerClock`, the datagram codec |
| `Core/Movement/Net/MovementBody.cs` | One command on an N3Lite body. The client uses a copy of this file as it is |
| `Core/Movement/CharacterMotor.Commands.cs` | The server's own step: the same order, with the server's refusals |
| `Core/Movement/Net/MovementLink.cs` | One client's movement: takes commands, gives them time, sends states |
| `Core/Movement/Net/PlayfieldMovement.cs`, `SnapshotViewer.cs` | Snapshots and NPC paths of one playfield |
| `Core/Movement/Net/MovementService.cs` | Hello, modes, links, the server's clock |
| `Core/Movement/Net/LagCompensation.cs`, `PositionHistory.cs` | Attacks judged by what the attacker saw |
| `Core/Movement/Net/MovementDatagramHost.cs` | UDP |
| `Core/Movement/Net/ShadowBody.cs` | Shadow mode's second body |
| `Core/Movement/Net/MovementMetrics.cs`, `MovementReport.cs` | What `.movement` and the debug tools show |

## Messages

| Message | Way | What it says |
|---|---|---|
| `ClientHello` | client, after every FullCharacter | version 2: the client has everything below; UDP is up to it |
| `MovementSetup` | server | the mode, the rates, the server's clock, the UDP port and key |
| `MovementCommands` | client, 16 a second and at once on a change | every command not yet acknowledged, where the last one left the client's body, clocks |
| `MovementState` | server | the player's whole body after a command: placed, corrected, changed, speed changed, server moves, player moves |
| `MovementSnapshot` | server, up to 16 a second | the last command taken and the characters around that moved |
| `NpcPath` | server | an NPC's whole path, its speed and when it set out |

A setup is a new beginning. The client makes a new `MovementPredictor`, its commands count from 1 again, and nothing is
stepped before the state that follows it.

## The step

One command is one step of 31.25 ms, in this order, the same on both sides:

1. The heading, already rounded as it goes over the wire.
2. The change of posture, if the command carries one the body takes (`MovementBody.TakesAction`): not to sneak, which has
   its own request, and neither a take-off in flight nor a landing without one.
3. The keys that differ from those of the last command the body took.
4. The jump.
5. The body's step. It is left out when the body is at rest.
6. Into deep water and out of it, the change to swimming and back.

Commands hold the keys that **are** down, not what changed, so a lost packet cannot leave a key stuck.

The world stops a step in three ways: the surface the body collides with; a locked, closed door or the playfield's edge,
which undo the way there, while a body in the air still rises or falls; and a hole in the collision, over which a falling body keeps its height.

A rooted, stunned or dead character is **held**. Both sides then take its commands without the movement keys and the
jump. The client still sends them as pressed, so a key held through a root runs on when it ends, on both sides at the
same command.

## When the client is told

The client never waits: it steps each command when it makes it and keeps it until the server has taken it. The server
sends a state only when the client cannot have foreseen what happened:

- after its command the client's body was more than 5 cm away (`Corrected`);
- the character was put somewhere (`Placed`): commands made before it are dropped on both sides;
- something on the server changed the body or its speed (`Changed`, `ValuesChanged`), or refused a change of posture the
  client had made;
- the server moves the character itself for a while (`ServerMoves`, `PlayerMoves`): fear, mind control, /follow.

The client puts its body into that state and steps the commands after it again, in the same frame. What is left of the
difference is glided over (`PositionSmoother`): up to half a metre over half a second, up to three metres in a tenth.

States always go by TCP, so they arrive, and by UDP as well where there is one. While a state is on its way the server
does not compare positions: the client's are from before it. A snapshot names the newest state, and the client gives up no
command before it has applied that state.

## Time

Every command costs its 31.25 ms of real time. Time that passes is credited, so commands held up by the network are made
up the moment they arrive, without a correction.

- The credit is at most **2 seconds**, and **half a second** while the player fights another player or is held in place.
  A fight begins with a hostile action or damage, either way round, a pet's included, and counts for ten seconds.
- No credit is earned while the client loads or while the server moves the character.
- Up to 8 commands ahead of time wait. The snapshots say how many do, and the client's `CommandPacer` makes its ticks
  1% longer until none are left. Beyond 8 the oldest are left out whole. The keys come with every later command; if a jump
  or a change of posture was among them, the client gets a state.
- A falling character falls in real time. When its client's commands are half a second behind, the server steps it without
  them, whatever else the client sends, and tells the client with a state when it has landed or its commands go on.

## Other characters

A viewer gets one snapshot each 62.5 ms with the characters that changed: every time within 25 m, every second time
within 60 m, every fourth beyond. One that comes to rest is repeated a few times, against loss, and then not at all.
Each connection has a budget (`snapshotKbitPerSecond`); past it the characters that waited longest go first.

Every entry is complete in itself and carries the time the character stood there, worked out from its own command count.
The client draws everyone 125 ms in the past, between two known places, and carries them on for 250 ms when news is
late.

NPCs are sent as paths. The client walks its own body along the path from the time the NPC set out, so it is where the
server has it even when the message came late. One entry a second checks it. A change of speed on the way sends the path
again.

Viewers without snapshots see players that send commands by the stock moves the server makes for them: of every key only
the last word in a tick.

## Attacks

A player's weapon, special, nano or perk that is out of range now still counts when the target was in range where the
player's client was **drawing** it: at most 300 ms ago and 3 m away. It only ever adds to what is in reach now, and only
for players whose client draws snapshots. NPCs get none.

## Old and new clients together

Which movement a player gets is settled for each connection by the version in its `ClientHello`. A client of version 1,
or of a version the server does not know, moves by `CharDCMove` and its checks, and sees everyone by stock moves. A client
of version 2 sees everyone in snapshots, players with old clients too. A server without this netcode takes no notice of
the version, and the client then stays with the old movement because no `MovementSetup` comes.

`.movement mode legacy all` puts every client back on the old movement until the zone restarts, `"mode": "Legacy"` in
Gameplay.json for good.

As long as old clients may play, anyone can choose the old movement by saying version 1. Its checks have to stay as they
are until it is taken out. After that a client below version 2 is refused.

`MovementHello` says the same as version 2. Only the client's first test builds send it; it goes, with its handler, once
they have changed over, and before any release.

## UDP

`udpPort` 0 means none. With a port, the setup carries a random connection number and key over TCP, and every datagram is
sealed with it (ChaCha20-Poly1305) and counted. A datagram with a wrong seal or an old count gets no answer. UDP is used
for a client only while it is heard from there; when it falls silent for three seconds everything goes by TCP again.

An address is sent nothing but small pongs, four a second at most, until a ping from there names the token of the pong
that went to it. That is how a client begins, and how it moves over when its router gives it another address
(`MovementDatagramPings` does the client's half). Nobody can have the server send snapshots to somebody else.

The key travels over the zone's TCP connection. On a server without connection encryption, whoever can read that
connection can read the key as well. That gives no more than reading and changing the TCP connection already does.

One process can use a port. Zones run in several processes on one machine need a port each.

## Modes

| Mode | Who decides where the player is |
|---|---|
| `Legacy` | the client, as before |
| `Shadow` | the client, as before. The server steps the client's commands on a second body and only measures how far the two are apart |
| `Authoritative` | the server, from the commands |

In `Shadow` the client runs its fixed ticks and its predictor as in `Authoritative` and still sends `CharDCMove`. Its body
goes its own way: a state brings it new movement values only, unless it was placed. The two are not compared for two
seconds after the server did something to the character, because the client hears of that later than the shadow.

`Authoritative` is the default. A client that does not say it speaks the movement messages still moves as in `Legacy`,
whatever the mode, until such clients are no longer let in.

GMs get no exception in any mode: a GM's moves are checked and corrected like a player's, so what a GM feels while testing is
what players feel. Teleports by command (`.tp`, `.quests tp`) are placements by the server and work as ever.

The mode is set in `Gameplay.json` for the server and for single playfields. A developer changes it while people play:

- `.movement` shows a playfield's connections, corrections and round trips.
- `.movement mode <legacy|shadow|authoritative|default> [here|all|playfield]` changes it until the next restart.
- `.movement reset` starts the counters again.

The debug server has the same as `movement_status`, `movement_mode` and `movement_reset`. A playfield without collision
stays in `Legacy`, because there the server's body could not stand on anything.

```json
"movement": {
  "mode": "Authoritative",
  "playfields": { "4582": "Shadow" },
  "snapshots": true,
  "timedNpcPaths": true,
  "udpPort": 0,
  "udpAdvertisedPort": 0,
  "lagCompensationMs": 300,
  "snapshotKbitPerSecond": 128
}
```

## What a modified client can try

| Attempt | Why it gains nothing |
|---|---|
| Name a position | Positions are only compared, never taken |
| Send commands faster | Each costs real time; the rest are left out, in `Shadow` too, and tell others nothing |
| Hold commands back, then send them at once | At most 2 s of its own running, 1 s from a stand, half a second in a fight between players |
| Run between two ticks and shoot | Time run in one go keeps weapons and casts back for as long |
| Hang in the air by sending little or nothing, or by a /follow begun and ended | It falls in real time, and that time is spent |
| Hang on a locked door or the playfield's edge | They stop the way there, not the fall |
| Climb by landing or taking off again and again | A mode is left only by a body that is in it; only one not in flight takes off, and only one on the ground or in the water is lifted by it |
| Save up time while rooted, loading or following | Half a second, none and none |
| Repeat, skip or replay numbers | A number counts once, and a skipped one is no step. A body is never taken to be more than 250 ms old |
| Send commands from before a teleport | They name an older placement and are dropped |
| Hide a movement in the action | Only changes of posture are taken; sneak only by its own request |
| Move while rooted | Held commands have no movement keys |
| Say it sees an old world | The look back is at most 300 ms and 3 m |
| Switch between the ways to move, or reconnect without a hello | Neither leaves a travel allowance or a height, and hellos are limited |
| Send datagrams for someone else | They need that player's key and a fresh count |
| Name somebody else's address as its own | It gets pongs until it answers with their token |

`MovementNetcodeExploitTests` tries each of these.

## Tests

`MovementNetcodeRig.cs` runs real clients and the real server code against each other over a made-up network with delay,
jitter, loss and silence. `MovementNetcodeTests` plays wildly on it and expects no correction at all;
`MovementSnapshotTests` compares what is drawn with what happened.

## Not done here

- Characters at the edge of view appear and disappear by the same rule as before. The plan's wider margin for leaving is
  not built.
- The old way stays until no client uses it.
