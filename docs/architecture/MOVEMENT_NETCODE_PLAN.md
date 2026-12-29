# Movement netcode plan

Status: server and protocol built 2026-12-28 for phases 0 to 6, described in [MOVEMENT_NETCODE.md](MOVEMENT_NETCODE.md).
Open: the client's half, and phase 7 (removing the old path).
Changed 2026-12-29 (Delmus): no shadow period. `Authoritative` is the default from the first client on, `Shadow` stays as a
measuring tool, and GMs are checked like players. This replaces the shadow phases planned below.
Scope: how movement is simulated, sent, checked and shown. That covers ZoneEngine_New, LostEden.Protocol, N3Lite and the
Lost Eden client. Out of scope: gameplay balance, seamless zones, chat, persistence, and every non-movement message.

## Summary

Today the client decides where it is and the server guesses whether that is plausible. The plan turns this around: the
client sends its **inputs**, the server runs them through the same N3Lite simulation, and the client predicts the result
so its own character still responds instantly. Other characters are drawn from timed server snapshots.

This is realistic for us because client and server already share the movement simulation. Most teams have to build that
part first.

The work is eight phases (0 to 7). Each one can ship alone and be switched off. The new authority runs in **shadow mode** on live
traffic before it is allowed to move anyone, because the main risk is client and server collision not matching.

### Decisions (Delmus, 2026-12-28)

| # | Question | Decision |
|---|---|---|
| 1 | Who owns a player's position? | The server, **as long as high-latency players still get a good experience**. See "High-latency players". |
| 2 | May stock AO clients still play? | No. Support is dropped, so no bridge between old and new clients is built. |
| 3 | May the zone open a UDP port? | Yes, with automatic fallback to TCP. |
| 4 | What matters most? | No rubberbanding or desync for honest players, and no room for movement cheats. |

## Where we are

### Measured on Lost Eden, 2026-12-28

Read-only log and socket samples. The logs cover about 7.5 hours; 62 players were online when the sockets were sampled.

| What | Value |
|---|---|
| Round trip time | median 159 ms, 90th percentile 220 ms, 95th 302 ms (65 connections) |
| Connections with TCP retransmits | 17 of 65 |
| Traffic to a client, 60 s sample | median 2.5 kbit/s, highest 24 kbit/s |
| Pull-backs for "moved while standing" | **769, across 122 characters** |
| Pull-backs for speed or distance | 35, across at most 14 characters |
| Connections that hit the inbound packet limit | 13 times, 7 characters, 1 disconnected |

Three conclusions:

- **Latency is high and will stay high.** One server location serves the world. Prediction and lag compensation matter
  more here than on a game with regional servers.
- **Most pull-backs come from the server losing track of a client, not from speed checks.** Each one is a hard snap on
  the player's screen.
- **Many of them hit honest players who just zoned in.** Counting repeats once, 139 of 360 came within 10 seconds of
  arriving, at the same few landing spots. At one spot in playfield 4582, 33 different characters had all moved in the
  same direction by 0.6 to 2 m or more, before the server knew they were moving. What starts that movement is not proven
  yet.

### How it works now

| Area | Today | Consequence |
|---|---|---|
| Own movement | The client sends `CharDCMove` on key changes, on every frame of a mouse turn, and every 5 s otherwise | The server must accept up to 6 s of banked travel |
| Validation | Budgets and special cases in `CharacterMotor` (speed, height, floors, rooms, idle, late placement, unseen moves) | Each new exploit adds a rule, and each rule can hit honest players |
| Correction | An in-place teleport | A visible snap; nothing is replayed |
| Other players | Snap to each packet, then run the full simulation until the next one | Overshoot on stops and turns; every client simulates everyone |
| NPCs | Waypoint paths with no start time or speed | NPCs trail the server by the latency; a speed mismatch becomes drift |
| Timing | No tick number, no sequence, no clock sync | Nobody can say *when* a position was true |
| Time step | Variable on both sides (frame time, server tick time) | The two simulations cannot agree exactly |
| Transport | One TCP stream, Nagle on at both ends, a zlib flush per message | One lost packet delays everything behind it |
| Fan-out | Serialized, compressed and sent once per recipient, at full rate to everyone in range | Cost grows with the square of the crowd |
| Combat checks | Always the server's current positions | At 160 ms, a melee chaser is behind the target they see |

### Why tuning the current design is not enough

`CharDCMove` says where the client *claims* to be. It carries no tick and no input history, so the server can only judge
whether a claim is believable. Tighter limits produce more false pull-backs, looser ones allow more cheating. The missing
information has to be added to the protocol. Everything that does not need replacing is kept: N3Lite, the 32 Hz playfield
tick, the cell grid, the visible sets, the TCP stream and the module API.

## Target design

```
 CLIENT                                             ZONE
 input -> command #n -> predict (N3Lite) -> draw
             |                                       
             +---- commands n-7..n ----------------> check credit -> step N3Lite -> true state
                                                          |
 compare with my state at #n <--- ack #n / correction ----+
   match: nothing                                         |
   differs: restore, replay n+1.., ease the picture       |
                                                          |
 other characters <------ timed snapshots, NPC paths -----+   (visible set, by priority)
   drawn about 125 ms in the past, between two known points
```

### 1. One fixed movement tick

- Movement steps at **32 Hz (31.25 ms)** on both sides. That matches the playfield tick, and 1/32 is exact in a float.
- The client collects frame time into whole ticks. Between ticks it draws a partial step that it then discards, so a
  144 Hz screen stays smooth without extra input delay.
- The server steps a player **once per command**, not once per server tick. A garbage collection pause then delays
  commands but cannot change where they lead.
- Jump height and speed stop depending on frame rate.

### 2. Commands

Each command holds a number, the held keys, the heading (and pitch when flying), and any mode change such as walk, sit
or crawl, so a mode change lands on an exact tick.

- Sent 16 times a second, and at once when a key changes. While nothing changes, twice a second.
- Each packet repeats the commands not yet acknowledged, up to 8. A lost packet needs no resend.
- The packet also says where the client thinks the newest command took it. The server compares that with its own result
  (see "Small differences are hidden, not given away") and records the difference for the divergence statistics.

### 3. Server authority

- **Time credit** replaces the travel budget. A player earns one command per 31.25 ms of server time and can bank up to
  the stall allowance (see "High-latency players"). A faster client clock earns nothing. The client follows the server's
  clock, so honest clock drift does not build up.
- A silent player's body stands where it is and can be attacked. In the air, or under fear or knockback, the server steps
  it anyway after 0.5 s, so nobody can hang in the air or avoid a fall by going silent.
- **Placement numbers.** Every teleport, lift, zone landing or correction raises a counter that commands must carry.
  Commands from before a teleport are dropped by number. This replaces the late-placement heuristics.
- **Movement values come from the server:** speed per mode, jump height, rooted, may fly. They take effect at a stated
  command, and the client replays from there. The client no longer derives its speed from stats.
- **Server-driven movement** (fear, mind control, scripted walks) switches prediction off. The client draws its own
  character like any other until control returns.
- `/follow` becomes an input helper on the client, so the server sees ordinary commands.

### 4. Prediction and reconciliation

- The client keeps 2 s of commands and resulting states.
- On a mismatch it restores the server's state, replays the newer commands silently, and eases the drawn character over
  about 100 ms. It snaps only on a teleport or an error above 3 m.
- Differences under 5 cm are ignored. N3Lite's own golden tests already allow 1 mm between platforms.
- **Small differences are hidden, not given away.** The server's result is always the truth. Below 0.5 m the client moves
  the drawn character towards it over about half a second of movement, which players should not notice. A cheater gains
  nothing from it, because the server never takes over the client's position.
- When unacknowledged commands reach the stall allowance, the client stops its own character and shows a connection
  warning. It does not run on and then rewind.

### 5. Movement and actions in the right order

Casting and item use stay on TCP, and movement will later use UDP. A "stop" could then arrive after the cast that needs
it, and the cast would be refused for moving.

Before an action, the client sends a small **move fence** on TCP carrying its unacknowledged commands. The server runs
those first, then the action. Copies arriving later over UDP are dropped by number, so nothing waits and nothing runs
twice.

### 6. Other players: snapshots

- The server sends quantized states stamped with the server tick. The client draws them about 125 ms in the past, between
  two known points, and adapts that delay to measured jitter.
- With no newer data it continues along the last velocity for at most 250 ms, then stops.
- One entry is about 16 bytes: id, position to 1 cm, heading, velocity, mode and key flags. `CharDCMove` is 70 bytes.
- Clients stop running collision for other players.

### 7. NPCs: timed paths

- Paths stay. An NPC path is about one message a second, far cheaper than snapshots.
- Each path gains a start tick, a speed and a start state, so the client plays it on the server's timeline.
- A small position check once a second removes leftover drift. Knockbacks and fears use snapshots.

### 8. Interest, priority and budget

- Send to the **visible set**, not to the cell ring. Hidden and sneaking characters then cannot leak through movement.
- Leaving sight needs one cell more distance than entering, so pacing on a cell border stops respawning a whole row.
- Each viewer has a budget, starting at **128 kbit/s**. Every entry gains priority as it waits. Your target, team and
  attackers come first, then nearby characters, then the rest.
- Each character is encoded once per tick and the bytes are copied to each viewer.

Estimate for 200 players in one spot: about 940 entries per second per viewer. That is 20 important characters at 16 Hz
and the other 179 at about 3.5 Hz, for roughly 26 Mbit/s in total. Today the same crowd at 5 moves a second needs about
199,000 separate serialize, compress and send operations per second.

### 9. Transport

- TCP stays for everything reliable. Only movement moves to **UDP**, and the same messages run over TCP when UDP is
  blocked.
- A thin datagram layer of our own: sequence number, acknowledgements, round trip time, at most 1200 bytes, no
  fragmentation. Movement needs no reliable delivery, so a full library adds little.
  [LiteNetLib](https://www.nuget.org/packages/LiteNetLib/) is the fallback if NAT or packet-size handling grows.
- .NET 10's built-in QUIC is ruled out: its public API has no datagram support.
- The zone hands out a one-time token and keys over the existing TCP session. Every datagram is encrypted **and**
  authenticated, with a replay window. The present connection filter depends on byte order and cannot be reused as is.
- The zone sends nothing to an address that has not proved its token.

### 10. Lag compensation

- The server keeps one second of positions per character.
- When a player **starts** an attack, special or nano, range and line of sight pass if they hold now or at the moment the
  player saw. The rewind is capped at 300 ms **and** 3 m.
- NPC attacks, loot, trade, doors and zone lines always use current positions.

### 11. High-latency players

Latency alone never causes a correction. The client predicts, the server runs the same inputs a little later, and both
end in the same place at 50 ms or at 350 ms. Three situations need care:

| Situation | Handling |
|---|---|
| The connection stalls, then delivers everything at once | **Stall allowance:** up to 2 s of held-back commands are run in full, with collision. In a fight with other players it is 0.5 s, so a lag switch gains little. Both are settings. |
| The server stops the player (root, stun, slow, knockback) | The client has already run on for one round trip, about 2 m at 300 ms. It is eased back over 100 ms, not snapped. |
| A target has moved since the player saw it | Lag compensation (section 10), so players far away can still hit what they see |

- Corrections are tracked **separately for players above 200 ms**, so an average cannot hide them.
- A playfield only stays on server authority while that group gets fewer corrections than it gets today. Otherwise it goes
  back to shadow mode until the cause is fixed.
- Every feel test is also run at 300 ms with 5% loss.

### 12. What must stay instant

- The player's own character reacts on the next drawn frame at any latency: start, stop, turn, jump, strafe.
- Nothing about the player's own movement ever waits for the server, except being moved by it (teleport, root, fear).
- Measured in the client as input-to-motion time. A phase that makes it worse than today does not ship.

For comparison: WoW lets the client lead and the server mostly takes its position
([TrinityCore's movement handler](https://github.com/TrinityCore/TrinityCore/blob/master/src/server/game/Handlers/MovementHandler.cpp)).
Amazon describes New World as sending inputs to a server that decides. This plan keeps the second model's control and
hides small differences, so it should feel like the first.

### 13. Where the code lives

| Piece | Home |
|---|---|
| Fixed tick, save and restore of a body, silent replay | N3Lite and N3Lite.AORules |
| Command buffer, credit, reconciler, snapshot buffer | **New engine-free package beside N3Lite**, used by server, client, tests and bots |
| Message layouts | LostEden.Protocol.Extensions, ids from `0x4C454922` |
| Command intake, authority, snapshot building | ZoneEngine_New `Core/Movement` and `Core/Playfield/Locality` |
| Prediction, drawing, net graph | LostEden.Core |

The shared package matters most. It lets one test process run a real client and a real server over a simulated bad
connection.

Mirror, FishNet and Netcode for Entities are not used. They expect to own the server runtime, and ours is a plain .NET
server with its own tick and entities.

## Phases

Size is relative: S, M, L.

### Phase 0: measure, and fix what hurts now (S)

| Side | Work |
|---|---|
| Both | Turn Nagle off (`NoDelay`) |
| Server | Send everything queued with one compression flush instead of one per message |
| Server | Record round trip time (the client already echoes pings), bytes, queue depth, fan-out and corrections by reason |
| Client | Limit mouse-turn updates to 20 a second plus the final heading. Today it is one per frame, and a long turn above 100 fps outruns the server's limit (100 packets a second after a burst of 500). This is the likely cause of the packet-limit hits above |
| Both | Reproduce the zone-in pull-back at the 4582 and 570 landing spots with move logging on, fix it, and add a test that fails first |
| Server | Then trace the other 221 separate pull-backs. The most common is a periodic position update, typically 0.6 m off |

**Done when** corrections and latency are on a dashboard, no honest client reaches the packet limit, and
zoning in no longer causes pull-backs.

### Phase 1: fixed tick and replay (M)

- N3Lite: save and restore the full state of a body; step without raising events; the fixed-tick driver.
- Client: step its own body at 32 Hz with partial-step drawing.
- Server: step bodies in fixed ticks. Far-away NPCs that nobody can see keep their cheap large steps.
- Pin client and server to the same N3Lite build. They are versioned separately today.

**Done when** save, run, restore, replay gives the same result in every golden scenario, and running, jumping, swimming
and flying feel unchanged at 60 and 144 fps. The wire format does not change.

### Phase 2: commands in shadow mode (L)

- Add the protocol messages and a capability version in `ClientHello`, stored on the **session**.
- The client sends commands beside `CharDCMove`. The server steps a second, invisible body from them and records where
  it disagrees with the client. Players notice nothing.
- Build a divergence map by playfield and position, then fix the collision or rule differences it shows. Expected
  causes: rocks and props, locked doors, dungeon rooms, planted houses, water edges, speed from stats.

**Done when**, per playfield, at least 99.9% of commands agree within tolerance over a week of live play.

### Phase 3: server authority and reconciliation (L)

- Switch on per playfield: `Legacy`, `Shadow` or `Authoritative`, changeable at runtime.
- Time credit, placement numbers, server-sent movement values, move fence, server-driven movement.
- Start with one quiet outdoor playfield, then outdoor, then dungeons, then cities.
- The old path stays only as the fallback for a playfield that is switched back.

**Done when** visible corrections (over 0.5 m) are below 0.2 per player-hour. The rate today is roughly 1.7, assuming
62 players online throughout. Players above 200 ms must also do better than they do today.

### Phase 4: snapshots, NPC timelines and interest (L)

Independent of phase 3, so it can be built while phase 2 collects data.

- Snapshots, the interpolation buffer, timed NPC paths, the visible-set send path, the per-viewer budget.
- No bridge for stock clients (decision 2): the zone requires the matching client from this phase on.

**Done when** remote movement stays smooth at 200 ms with 5% loss in the simulator, and 200 bots in one spot keep the
movement part of the tick under 10 ms at the 99th percentile.

### Phase 5: UDP (M)

- Datagram layer, token handover, encryption, fallback to TCP, the port in the deployment.
- Reconnect on every zone change and zone swap, since each opens a new session.

**Done when** 5% loss no longer delays movement, and blocking UDP mid-session moves the player to TCP without a
disconnect.

### Phase 6: lag compensation (M)

- Position history and the capped rewind for player-started actions.

**Done when** a melee chaser at 200 ms can start attacks on a runner of equal speed that they see in range, and no test
gains more than the cap.

### Phase 7: remove the old path (S)

- Delete the `CharDCMove` movement path and its plausibility checks from server and client.
- Update the module API document.

## Exploit review

| Attack | Answer |
|---|---|
| Speed hack, fast clock | Credit is earned on server time only |
| Teleport, walking through walls or doors, air-walking | The server never takes a position from the client; its own collision decides |
| Lag switch: hold packets, then release | The body stands still and can be hit meanwhile. At most 0.5 s is honoured in a fight with players, 2 s elsewhere; the rest is dropped |
| Moving while appearing to stand, to cast or shoot | "Is moving" comes from the server's simulation |
| Replayed or duplicated commands | Each number runs once, and old placement numbers are dropped |
| Fence used to get extra movement | Fence commands spend the same credit |
| Faked latency to widen the rewind | Capped at 300 ms and 3 m |
| Asking for the old path to avoid checks | The server picks the path per playfield, never the client; the old checks stay until the path is deleted |
| Seeing hidden players in the traffic | Only the visible set is ever sent |
| Spoofed or flooded datagrams | Token, authentication, replay window, a limit per session, and no reply before proof |

Movement grants no items, credits or XP, so it opens no direct duplication path. The indirect ones are reach (loot,
trade, chests, zone lines) and action order through the fence. Both get tests in the phase that touches them.

## Testing

- **Simulated link:** client and server in one process with latency, jitter, loss, reordering and duplicates. It runs on a
  virtual clock, so a minute of play takes well under a second.
- **Convergence test:** random inputs over random bad links must always end with client and server in the same place.
- **Exploit tests:** one per row in the table above, each written to fail first.
- **Live-defect tests:** jump on slopes, lifts, locked doors, stun in mid-jump, water edges, landing after zoning.
- **Bots:** headless clients built on the shared package, for crowds of 50, 200 and 500.
- **In game:** a net graph with latency, loss, corrections and buffer depth, so a player report comes with numbers.

## Risks

| Risk | Handling |
|---|---|
| Client and server collision differ, so honest players get pulled back | Shadow mode, the divergence map, and rollout by playfield. **This decides the schedule.** |
| Movement feels different at a fixed tick | Phase 1 ships alone and is compared side by side |
| Remote bodies are drawn 125 ms late while attacks and deaths show at once | Check in phase 4; if visible, delay those events by the same amount |
| Anti-cheat module goes blind when `CharDCMove` stops | Publish equivalent samples and keep raising `PlayerMovementCorrected` |
| Traffic per player rises from about 2.5 to roughly 40 kbit/s in a normal scene | Budget per viewer; about 40 Mbit/s for 1000 players |
| A protocol version change cannot use the live zone swap | Put all message layouts into the phase 2 release so later phases can still swap |
| Two movement paths to maintain | Phase 7 deletes the old one |
| Other servers in the launcher (AO Rebirth) still speak the old protocol | They update in step, or the client keeps its old path for them |

## Still to check

- Whether body contacts (doors, other characters) push the client's own body. If so, the server must simulate them too.
- Which authenticated cipher works in the client's IL2CPP build. The fallback is the existing AES-CTR plus HMAC.
- The largest playfield, against the 10 km that 20-bit positions at 1 cm can cover.
- Whether nano range is checked again when the nano lands.

## References

- [Snapshot Interpolation](https://gafferongames.com/post/snapshot_interpolation) and
  [State Synchronization](https://gafferongames.com/post/state_synchronization/), Glenn Fiedler
- ['Overwatch' Gameplay Architecture and Netcode](https://gdcvault.com/play/1024001), Timothy Ford, GDC 2017
