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

`TurnLanePrefabSystem` registers a Road Builder lane group with 3 m and 4 m variants. The default keeps the original saved section key. It combines the installed `Invisible Car Twoway Section 3`, a zero-width non-road separator and visual asphalt from `Car Drive Section 3`. The wide variant clones the lane and its carrier pieces and uses the surface of `Highway Drive Section 4`. The visible mesh must match the section width through the junction. The separator keeps the shared lane independent. The visual asphalt has no lane components.

The physical center must have one direct two-way car lane and one path graph edge with both directions. The paint preview draws separate surface meshes along the center curves. It reuses each mesh until the curve, driving side or active approach changes. On roads with standard marked drive sections on both sides, the game supplies the solid yellow stripes. The mod adds inner dashes and covers the same-direction stripe in a turn pocket with white. On the two measured King Street sections the native stripe centers are approximately 0.34 m beyond the lane edges. The inner dashes run 0.40 m inside those stripes. The white surface excludes road decals to prevent the yellow stripe from projecting through it. Other layouts use a complete pair of solid and broken lines. A generated intersection approach replaces the shared markings over its transition length with one turn arrow, yellow beside opposing traffic and white beside same-direction traffic. The treatment mirrors in left-hand traffic. The design follows [B.C. pavement marking manual, section 7.9 and Figure 7.32](https://www2.gov.bc.ca/assets/gov/driving-and-transportation/transportation-infrastructure/engineering-standards-and-guidelines/traffic-engineering-and-safety/traffic-engineering/traffic-signs-and-pavement-markings/manual_signs_pavement_marking.pdf#page=218) with spacing adapted to individual game segments. Verify alignment on hills and curves, shader availability and overlap with other paint providers in game.

The renderer draws turn arrows on the same surface mesh as the stripes. The shared pair faces inward with 2 m between heads. Stock turn decals loaded but failed to render on standalone Unity meshes. No game assets are packaged.

After the graph verifies all matching turns on an approach, the paint system queues just the affected centers for a second pass. This gives the game time to create its direction decals. The pass checks the road owner, direction, distance to the junction and driving side. It temporarily clears the render mask on redundant square-turn decals, draws remaining straight or opposite-turn movements and restores the original mask when the paint is removed. This pass leaves the sign prefabs and routing graph intact.

The renderer applies one LOD cutoff to the entire pattern. It samples the median minimum LOD of mesh prefabs named for road or lane markings once per city. Without matches it uses a 0.18 m line width as the fallback detail limit. At the game's reference resolution, the pattern disappears when the 0.18 m dashes become narrower than a quarter pixel or the sampled cutoff is reached, whichever comes first. The extra limit keeps surface geometry from leaving bright spots after nearby decals fade. Check other graphics presets separately.

## Eligibility and route graph

`TurnLanePathSystem` reads the generated road sections after Road Builder resolves lane groups and options. Standard asphalt roads need one shared lane between opposing ordinary car lanes. The validator allows unequal lane counts, ignores the center's inherited inversion flag and skips Road Builder's zero-width placeholder median. Direction checks use the prefab's canonical order before the game mirrors it for left-hand traffic. A raised median or unresolved tram crossing between the approaches blocks activation. Sidewalks and other outer features can vary independently.

For a candidate, the system closes center-to-junction links except native left-turn exits for the city's traffic handedness. A junction link ending at another drivable shared center is not an exit. If needed, it derives a center exit from an existing legal ordinary left turn, copying that turn's destination and traffic data, except when the destination is another shared center. It creates a short directed entry from the inner ordinary approach lane to a point in the center roughly 18 m before the permitted junction. For building access it finds a building-owned native parking lane with a road connection on the same edge, checks that the destination is left of one travel direction, then generates a 15–25 m approach and a matching exit. Pieces without a qualified junction or building exit remain closed. The center is speed-capped to 8.33 m/s and marked `ForbidPassing`.

The mod considers direct left turns from the entry source and its physical lanes. It checks for a native path through the generated entry, center and left exit to the same receiving road. A different destination lane on that road is acceptable. Explicit Traffic edits and existing restrictions are left alone. Those path lengths must fit the source, entry, center, and exit geometry, so a long detour cannot justify closing the ordinary turn. Cars with the newly closed connector still ahead in their native path are marked `Obsolete` for native replanning; cars already in that turn are left alone. If the route later disappears, the system reopens only closures carrying its ownership marker. Generated entries and exits are deduplicated or retired after a road rebuild. Their save/load and regeneration behavior remain unverified in a moving city.

### Junction protection and driveway routes

The road position of each lane endpoint identifies the junction, including on reversed roads. An internal seam has no junction. When a full, forbidden closure survives a reload without a mod marker, the mod checks for a replacement route and invalidates stale plans once. It does not take ownership of the closure. A manual Traffic edit on a physical lane protects its routing group.

The game saves the blockage interval on a shared lane independently of the mod's ownership marker. An inbound or departing vehicle can use a disjoint interval in either direction. A turn touching either boundary is blocked. This check does not remove or move the blockage.

On roads with junction entries, the path system calculates one native blockage in the largest unused span of each center lane. The calculation protects both active junction approaches and all generated property movements, including a 2 m allowance before quantization. If no gap fits, no new blockage is added. The system records the interval it owns. Generated car links and controlled centers explicitly forbid bicycles.

`TrafficConnectors` binds the public ECS types from Traffic 0.2.14.2 only when that assembly is loaded. It matches temporary Lane Connector handles by junction, road and lane index. Only the source handle for a shared lane is exposed. The adapter reads Traffic's modified connections so a manually disconnected center exit is not synthesized from an adjacent turn. Traffic retains ownership of its saved connections. The routing rules also apply without Traffic.

`DrivewayRoutingSystem` runs before native car navigation. It searches up to 14 unconsumed path steps per car in changed chunks for a matching driveway. It checks the street lane attached to the native side connection, allowing physical lanes in its group and one continuous split on the same edge. The property side can contain building-owned internal roads. A public road before the parking stop or an ambiguous connection disqualifies the edit.

For a crossing turn, the system preserves the property end of the native connection and inserts a curved entry, a directed 6–15 m center span and a curved exit. All driveway entries end at private nodes to prevent routes doubling back to the junction. The controller verifies the source-to-entry and exit-to-destination links, plus the center-to-exit leg for arrivals. Departures also have a private exit from the center. The mod inserts the intervening span only for a matching trip. Direct parking access without a side connector remains inbound only.

Generated connectors carry the native lane object and overlap buffers, reservation component and update frame. Adding these components does not establish that all crossing overlaps have been populated. Verify vehicle membership, following distances and crossing behavior in game.

The edit preserves the current lane, consumed steps, active navigation buffer and original destination. Native route cost estimates are not recomputed. A rejected edit leaves the native path intact.

The endpoint trial gives the property-facing quarter of the native turn its own short lane. It shares the original building node, follows the same curve and keeps the original access restrictions. The connector at the other end uses an explicit node. Leaving the corresponding field of `LaneConnection` empty prevents a native graph refresh from replacing that node with a mid-lane link. The routing system substitutes this piece only for a complete, unconsumed driveway step. The original turn stays available for other trips. The mod excludes these generated pieces from driveway discovery and retires them with their connectors.

## Car admission and conflict claims

For an inbound driveway turn, the approach trial identifies the car lane nearest the center among the physical lanes in the same group. The controller can insert one zero-length `GroupTarget` before the entry in the active navigation buffer. This asks native navigation to choose the inside lane. The game still controls lateral motion. The controller skips a full buffer, an existing target, a fixed approach or an incomplete driveway movement. The approach must have at least 12 m available. Once on that road the vehicle also needs at least 1.5 seconds at its current speed. The hint does not change the road geometry, grant a claim or command a stop.

`TurnLaneControlSystem` runs after native `CarNavigationSystem` and before `CarMoveSystem`. It checks the upcoming `CarNavigationLane` buffer and measures the 50 m decision zone to the entry connector. A junction entry must travel toward its own endpoint. Each driveway entry must match its exit and intended continuation. Departures check crossing traffic before leaving the property and the receiving lane before merging. Arrivals check crossing traffic from the center. These checks use lane object positions and speeds. Invalid routes can trigger native replanning. Only physical occupancy of a generated entry allows an invalid-route hold. Valid approaches can still wait for conflicting claims. Admitted cars and center occupants receive an 8.33 m/s cap.

Claims are stored per physical center entity as intervals in metres, padded by 35 m. Nonoverlapping turns can coexist. Actual center occupants are reconciled each update; an occupant without a usable navigation route holds the whole edge. Waiting claims are rebuilt each update: cars already on or changing to the generated entry take priority, then nearer eligible approaches win conflicting intervals. Center occupants retain their claims until exit or despawn. This is a conservative admission layer, not native `LaneOverlap` or `LaneReservation` integration. Physical stopping, opposing traffic, building exits, and actual turn use still need live verification. A valid turn denied by a conflicting claim may queue.

## Lifecycle and performance

The path system snapshots shared edges, lane endpoints, junctions, access nodes and parking links. City loads, pending graph retries, removed centers or destinations and relevant structural changes trigger a full refresh. A pathfinding update to an existing center can use the changed-lane set. Unrelated junction changes and availability updates to unchanged parking links skip the rebuild. A refresh still checks all center endpoints and builds the parking index on demand for the first affected center. Connector retirement and direct-turn restoration run even when the last center disappears.

After a completed scan finds no drivable centers in the current city, the controller clears stale claims and skips both vehicle arrays. A city change, incomplete scan or pending graph retry keeps normal control available. Any detected drivable center counts, even if closed to new traffic. With centers present the controller still scans cars each simulation update using managed dictionaries. Use a disposable city for development builds. See [traffic observation checks](TEST_PLAN.md#traffic-observation-checks).

The optional observation window reports filter time separately. Graph time includes parking time. Compare graph passes, full passes and index builds per second alongside controller scans and frame rate. Check that editing a connected property, removing a shared segment and changing an intersection refresh the affected routes.

## Opposing driveway turns

An inbound center occupant can be waiting for the same vehicle that its claim is stopping on the road. For staggered opposing driveways the mod shortens the center run to as little as 6 m, preserving the taper and exit. Recovery requires an overlapping occupied claim, an opposing occupant yielding at a driveway, the same pair and entry for 120 consecutive control updates, both speeds below 0.15 m/s and an uncommitted building approach within 12 m of its entry. The vehicles must be within 30 m. A trailer or queued vehicle may be the first reported obstacle. The controller requests a native replan for the road vehicle once. The routing system then leaves that vehicle's native turn to the affected driveway alone until it leaves the approach. A replan can use a direct driveway turn. The game chooses the replacement path. The controller retains all gap checks and speed limits. This does not address arbitrary multi-vehicle gridlock.

Build with [LOCAL_BUILD.md](LOCAL_BUILD.md). The official installed-assembly C# build and Unity IL/Burst postprocessing currently pass with zero warnings and errors. A clean build proves API compatibility, not traffic safety or full specification completion.
