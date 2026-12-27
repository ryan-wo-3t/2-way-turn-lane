# Architecture and invariants

This page describes the active code as of 2026-12-26. See [known limitations](KNOWN_LIMITATIONS.md) for what has been verified in the game.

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

Road Builder keeps the original section key for compatibility with saved designs. The palette uses the localized name **Two-Way Turn Lane (TWTL)** and a dedicated icon. The mod does not register complete roads.

## Road Builder section

`TurnLanePrefabSystem` registers one selectable 3 m section during Road Builder's section discovery. It combines the installed `Invisible Car Twoway Section 3`, a zero-width non-road separator and visual asphalt from `Car Drive Section 3`. The separator keeps the shared lane independent. The visual asphalt has no lane components.

The physical center must have one direct two-way car lane and one path graph edge with both directions. The section's current asphalt does not provide North American yellow solid/broken lines or turn arrows. Surface rendering and graph ownership were observed in Bonham; changed prefab visuals and custom layouts need live rechecking.

## Eligibility and route graph

`TurnLanePathSystem` reads the generated road sections after Road Builder resolves lane groups and options. Standard asphalt roads need one shared lane between opposing ordinary car lanes. The validator allows unequal lane counts, ignores the center's inherited inversion flag and skips Road Builder's zero-width placeholder median. Direction checks use the prefab's canonical order before the game mirrors it for left-hand traffic. A raised median or unresolved tram crossing between the approaches blocks activation. Sidewalks and other outer features can vary independently.

For a candidate, the system closes center-to-junction links except native left-turn exits for the city's traffic handedness. A junction link ending at another drivable shared center is not an exit. If needed, it derives a center exit from an existing legal ordinary left turn, copying that turn's destination and traffic data, except when the destination is another shared center. It creates a short directed entry from the inner ordinary approach lane to a point in the center roughly 18 m before the permitted junction. For building access it finds a building-owned native parking lane with a road connection on the same edge, checks that the destination is left of one travel direction, then generates a 15–25 m approach and a matching exit. Pieces without a qualified junction or building exit remain closed. The center is speed-capped to 8.33 m/s and marked `ForbidPassing`.

The direct ordinary left-turn connector is closed only when it starts on the entry's exact source lane and native path queries prove a same-destination path through the generated entry, center, and left exit. Those path lengths must fit the source, entry, center, and exit geometry, so a long detour cannot justify closing the ordinary turn. Cars with the newly closed connector still ahead in their native path are marked `Obsolete` for native replanning; cars already in that turn are left alone. If the route later disappears, the system reopens only closures carrying its ownership marker. Generated entries and exits are deduplicated or retired after a road rebuild. Their save/load and regeneration behavior remain unverified in a moving city.

### Junction protection and driveway routes

On roads with junction entries, the path system calculates one native blockage in the largest unused span of each center lane. The calculation protects both active junction approaches and all generated property movements, including a 2 m allowance before quantization. If no gap fits, no new blockage is added. The system records the interval it owns. Generated car links and controlled centers explicitly forbid bicycles. The source prefab and the Traffic mod's overlay remain unchanged.

`DrivewayRoutingSystem` runs before native car navigation. It searches up to 14 unconsumed path steps per car in changed chunks for a matching driveway. It checks the street lane attached to the native side connection, allowing physical lanes in its group and one continuous split on the same edge. The property side can contain building-owned internal roads. A public road before the parking stop or an ambiguous connection disqualifies the edit.

For a crossing turn, the system preserves the property end of the native connection and inserts a curved entry, a directed 6–15 m center span and a curved exit. Arrivals rejoin the original driveway. Departures rejoin the original street. The center-facing ends of departure connectors use private nodes so ordinary path searches cannot use them as a shortcut. Native graph checks cover both outer connections of a departure. The mod checks the intervening span and inserts it only for a matching trip. Live navigation across these private nodes still needs verification. Direct parking access without a side connector remains inbound only.

The edit preserves the current lane, consumed steps, active navigation buffer and original destination. Native route cost estimates are not recomputed. A rejected edit leaves the native path intact.

The endpoint trial gives the property-facing quarter of the native turn its own short lane. It shares the original building node, follows the same curve and keeps the original access restrictions. The connector at the other end uses an explicit node. Leaving the corresponding field of `LaneConnection` empty prevents a native graph refresh from replacing that node with a mid-lane link. The routing system substitutes this piece only for a complete, unconsumed driveway step. The original turn stays available for other trips. The mod excludes these generated pieces from driveway discovery and retires them with their connectors.

## Car admission and conflict claims

For an inbound driveway turn, the approach trial identifies the car lane nearest the center among the physical lanes in the same group. The controller can insert one zero-length `GroupTarget` before the entry in the active navigation buffer. This asks native navigation to choose the inside lane. The game still controls lateral motion. The controller skips a full buffer, an existing target, a fixed approach or an incomplete driveway movement. The approach must have at least 12 m available. Once on that road the vehicle also needs at least 1.5 seconds at its current speed. The hint does not change the road geometry, grant a claim or command a stop.

`TurnLaneControlSystem` runs after native `CarNavigationSystem` and before `CarMoveSystem`. It checks the upcoming `CarNavigationLane` buffer and measures the 50 m decision zone to the entry connector. A junction entry must travel toward its own endpoint. Each driveway entry must match its exit and intended continuation. Departures check crossing traffic before leaving the property and the receiving lane before merging. Arrivals check crossing traffic from the center. These checks use lane object positions and speeds. Invalid routes can trigger native replanning. Only physical occupancy of a generated entry allows an invalid-route hold. Valid approaches can still wait for conflicting claims. Admitted cars and center occupants receive an 8.33 m/s cap.

Claims are stored per physical center entity as intervals in metres, padded by 35 m. Nonoverlapping turns can coexist. Actual center occupants are reconciled each update; an occupant without a usable navigation route holds the whole edge. Waiting claims are rebuilt each update: cars already on or changing to the generated entry take priority, then nearer eligible approaches win conflicting intervals. Center occupants retain their claims until exit or despawn. This is a conservative admission layer, not native `LaneOverlap` or `LaneReservation` integration. Physical stopping, opposing traffic, building exits, and actual turn use still need live verification. A valid turn denied by a conflicting claim may queue.

## Lifecycle and performance

The path system checks all center endpoints on each relevant network refresh. It processes all lanes on city load and when junction or parking lanes regenerate. Other changes use the changed-lane set. It builds the parking index once, on demand, when processing the first drivable center in that pass. Connector retirement, direct-turn restoration and experimental-lane closures still run when there are no centers.

After a completed scan finds no drivable centers in the current city, the controller clears stale claims and skips both vehicle arrays. A city change, incomplete scan or pending graph retry keeps normal control available. Any detected drivable center counts, even if closed to new traffic. With centers present the controller still scans cars each simulation update using managed dictionaries. Use a disposable city for development builds. See [traffic observation checks](TEST_PLAN.md#traffic-observation-checks).

The follow-up build uses the full endpoint pass to record center lane entities and their owning edges. The controller can reject other lane identities before doing component lookups. Side connections are filtered by edge before looking up ownership chains. Only nodes targeted by those connections require building ownership checks. Direct parking links also require a matching edge. These changes reduce the work per rebuild. They still enumerate lane chunks and parking lanes and do not change the invalidation frequency. Live performance and connector parity need verification.

Build with [LOCAL_BUILD.md](LOCAL_BUILD.md). The official installed-assembly C# build and Unity IL/Burst postprocessing currently pass with zero warnings and errors. A clean build proves API compatibility, not traffic safety or full specification completion.
