# Architecture and invariants

This page describes the active code as of 2026-12-01. The original specification is the requirements source; [known limitations](KNOWN_LIMITATIONS.md) distinguish assembly compatibility from demonstrated traffic behavior.

## Boundaries

`src/Twtl.Core` is a netstandard2.0 library of engine-independent road validation, turn policy, geometry, reservations, gap advice, and transition calculations. `src/Twtl.Mod` is the net48 CS2 adapter. It references the installed CS2 1.7.0f1 and Road Builder 0.8.0.0 assemblies through the official local build imports. The adapter does not call every core planning class yet. The core's `VALID` result is not a game traffic permission.

```mermaid
flowchart LR
  RB[Road Builder road configuration] --> Prefab[TurnLanePrefabSystem]
  Prefab --> Lane[Native two-way center lane and asphalt]
  Lane --> Path[TurnLanePathSystem: route graph and junction gates]
  Path --> Control[TurnLaneControlSystem: car admission and claims]
  Native[CS2 navigation and movement] --> Control
  Control --> Native
```

No Harmony patch, replacement navigation system, or overlapping road network is used. The production code has no research checkbox or one-shot traffic probe. Old prefab names and the five-lane road ID remain for saved-city compatibility.

## Road Builder section

`TurnLanePrefabSystem` registers one selectable 3 m section. It combines the installed `Invisible Car Twoway Section 3`, a zero-width non-road separator, and visual asphalt cloned from `Car Drive Section 3`. The separator prevents Road Builder from merging the center with a neighboring master lane; the visual asphalt has no `NetPieceLanes`, so it cannot add a second drivable path. The system also registers a five-lane road with two ordinary car lanes on each side, outer sidewalks, zoning, and utility add-ons. Saved IDs remain unchanged.

The physical center must have one direct two-way car lane and one path graph edge with both directions. The section's current asphalt does not provide North American yellow solid/broken lines or turn arrows. Surface rendering and graph ownership were observed in Bonham; changed prefab visuals and custom layouts need live rechecking.

## Eligibility and route graph

`TurnLanePathSystem` runs after native lane data refresh and before graph modification processing. A center becomes a controlled candidate only when its Road Builder configuration is a plain road with exactly one shared section in the middle, at least one direct `Car Drive Section 3` lane on each side, matching lane directions, and optional outer `Sidewalk With Parking 6` sections. Unequal lane counts on the two sides are allowed. The five-lane saved ID receives no exemption from this validation. Other experimental centers are fully blocked in native pathfinding. This is a deliberately narrow compatibility gate, not full physical validation of all Road Builder options.

For a candidate, the system closes center-to-junction links except native left-turn exits for the city's traffic handedness. A junction link ending at another drivable shared center is not an exit. If needed, it derives a center exit from an existing legal ordinary left turn, copying that turn's destination and traffic data, except when the destination is another shared center. It creates a short directed entry from the inner ordinary approach lane to a point in the center roughly 18 m before the permitted junction. For building access it finds a building-owned native parking lane with a road connection on the same edge, checks that the destination is left of one travel direction, then generates a 15–25 m approach and a matching exit. Pieces without a qualified junction or building exit remain closed. The center is speed-capped to 8.33 m/s and marked `ForbidPassing`.

The direct ordinary left-turn connector is closed only when it starts on the entry's exact source lane and native path queries prove a same-destination path through the generated entry, center, and left exit. Those path lengths must fit the source, entry, center, and exit geometry, so a long detour cannot justify closing the ordinary turn. Cars with the newly closed connector still ahead in their native path are marked `Obsolete` for native replanning; cars already in that turn are left alone. If the route later disappears, the system reopens only closures carrying its ownership marker. Generated entries and exits are deduplicated or retired after a road rebuild. Their save/load and regeneration behavior remain unverified in a moving city.

## Car admission and conflict claims

`TurnLaneControlSystem` runs after native `CarNavigationSystem` and before `CarMoveSystem`. It reads a car's upcoming `CarNavigationLane` buffer. A center route is eligible only when it uses this mod's directed entry and leaves within 50 m for a native left-junction exit or a generated building exit followed immediately by its exact parking lane. A car already occupying the entry keeps that proof after the entry drops out of its lookahead. Distant routes wait until the car reaches the 50 m decision zone. Ordinary preceding road edges retain their native speed even if the center appears in route lookahead; otherwise a car can stop before reaching the actual entry and block through traffic. An invalid property route also leaves ordinary traffic at native speed; once a car commits to the generated entry, its path is marked obsolete for native replanning. Cars on an eligible approach receive either a zero requested maximum speed for a conflicting claim or a cap of 8.33 m/s when admitted. Cars already in the center receive the same cap. The controller does not teleport a car.

Claims are stored per physical center entity as intervals in metres, padded by 35 m. Nonoverlapping turns can coexist. Actual center occupants are reconciled each update; an occupant without a usable navigation route holds the whole edge. Waiting claims are rebuilt each update: cars already on or changing to the generated entry take priority, then nearer eligible approaches win conflicting intervals. Center occupants retain their claims until exit or despawn. This is a conservative admission layer, not native `LaneOverlap` or `LaneReservation` integration. Physical stopping, opposing traffic, building exits, and actual turn use still need live verification. A valid turn denied by a conflicting claim may queue.

## Lifecycle and performance

The path system scans all lanes on city load and when junction or parking lanes regenerate; otherwise it reacts to changed lanes. It also retires generated property links when their parking target disappears. The controller scans car entities each simulation update and uses managed dictionaries. Large-city overhead has not been measured, and this code is not Burst compiled. The current prototype belongs in the disposable Bonham test city until real turns, braking, opposing cars, road edits, and save/load are demonstrated.

Build with [LOCAL_BUILD.md](LOCAL_BUILD.md). The official installed-assembly C# build and Unity IL/Burst postprocessing currently pass with zero warnings and errors. A clean build proves API compatibility, not traffic safety or full specification completion.
