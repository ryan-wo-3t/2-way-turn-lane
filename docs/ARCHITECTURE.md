# Architecture and invariants

See [known limitations](KNOWN_LIMITATIONS.md) for what has been verified in the game.

## Boundaries

`src/Twtl.Core` contains engine-independent rules for road validation, junctions, driveways, queueing and paint. The net48 CS2 adapter in `src/Twtl.Mod` owns the live lane graph and vehicle claims. It references CS2 and Road Builder through the official local build imports.

The early reservation simulator, gap predictor, route policies and reverse-curve model live in `tests/Twtl.Core.Tests/Models`. They run in offline experiments only. Their results do not establish how CS2 vehicles move.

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

The physical center has one direct two-way car lane and one path graph edge with both directions. For paint, the mod resolves installed North American line and arrow prefabs once per city. It creates curved marking lanes and stock direction objects before the game indexes them for rendering. Each prefab supplies its own material and level of detail. No game assets are packaged.

The shared section adapts [B.C. pavement marking manual, section 7.9 and Figure 7.32](https://www2.gov.bc.ca/assets/gov/driving-and-transportation/transportation-infrastructure/engineering-standards-and-guidelines/traffic-engineering-and-safety/traffic-engineering/traffic-signs-and-pavement-markings/manual_signs_pavement_marking.pdf#page=218). It pairs solid yellow boundaries with inner 3 m dashes and 6 m gaps. The arrow plan leaves 2 m between opposing heads. At a junction the default 30 m transition includes a 12 m hatched taper and an 18 m pocket with double yellow beside opposing traffic, white beside same-direction traffic and a single turn arrow. The treatment mirrors in left-hand traffic.

The paint system samples the road cross section with `NetUtils.TryGetSurfaceHeight`. When another provider supplies overlapping solid yellow lines, it temporarily clears the rendering masks of matching parallel lines on that edge. On approaches with verified exclusive turns it similarly suppresses redundant turn arrows, preserving straight and opposite-turn directions. The original masks are restored when the paint is removed. Generated markings are tagged for exclusion during serialization and rebuilt from the road on load.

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

For an inbound driveway, parking or junction turn, the connector starts on the closest eligible physical lane within the approach group. The path graph still uses the group. The controller requests the inside lane with a zero-length `GroupTarget` when the navigation buffer has room and at least 12 m of approach remain. Once the driver is on that road, the approach must also allow at least 1.5 seconds at the current speed. The game manages lateral movement.

Admission requires the vehicle to reach the inside lane before it commits to the entry. If the vehicle runs out of room while still outside, the controller requests a new route, clears the invalid turn and extends the current lane target beyond the branch using the game’s braking distance. This leaves the choice of a legal return route to native pathfinding.

For departures, the exit curve ends on the nearest eligible travel lane. Before native navigation chooses lanes or makes reservations, the routing system names that physical lane in the first street step. A blocked receiving span leaves the original driveway route intact. Admission checks that the planned exit still leads to the same physical lane.

In the center, the controller checks the join position and the gap in traffic, including vehicles on the preceding section. It requests a new route if the receiving lane within the group no longer matches or becomes blocked. On an unreserved forward step, the controller uses `FixedStart` to constrain the merge while allowing native lane changes farther down the street. Observation mode counts the first physical lane after each completed merge as `insideMerges` or `outsideMerges` when an inside lane is identified.

`TurnLaneControlSystem` runs after native `CarNavigationSystem` and before `CarMoveSystem`. It checks the upcoming `CarNavigationLane` buffer and measures the 50 m decision zone to the entry connector. A junction entry must travel toward its own endpoint. Each driveway entry must match its exit and intended continuation. Departures check crossing traffic before leaving the property and the receiving lane before merging. Arrivals check crossing traffic from the center. These checks use lane object positions and speeds. Invalid routes can trigger native replanning. Only physical occupancy of a generated entry allows an invalid-route hold. Valid approaches can still wait for conflicting claims. Admitted cars and center occupants receive an 8.33 m/s cap.

Claims are stored per physical center entity as intervals in metres, padded by 35 m. Nonoverlapping turns can coexist. Actual center occupants are reconciled each update; an occupant without a usable navigation route holds the whole edge. Waiting claims are rebuilt each update: cars already on or changing to the generated entry take priority, then nearer eligible approaches win conflicting intervals. Center occupants retain their claims until exit or despawn. This is a conservative admission layer, not native `LaneOverlap` or `LaneReservation` integration. Physical stopping, opposing traffic, building exits, and actual turn use still need live verification. A valid turn denied by a conflicting claim may queue.

## Lifecycle and performance

The path system indexes shared edges, lane endpoints and junctions in one pass over the road lanes. City loads, pending graph retries, removed centers or destinations and relevant structural changes trigger a full refresh. Connector retirement and direct-turn restoration run even when the last center disappears.

When only pathfinding data changes on known centers, the system revalidates those centers and reuses the existing endpoint index. A failed check triggers a full refresh. Unrelated junction changes and availability updates to unchanged parking links skip the rebuild. Both full and partial refreshes still build the parking index once if they have any centers to prepare.

After a completed scan finds no drivable centers in the current city, the controller clears stale claims and skips the vehicle scan. A city change, incomplete scan or pending graph retry keeps normal control available. Any detected drivable center counts, even if closed to new traffic. With centers present the controller scans vehicle chunks once per simulation update to collect occupants and approaching cars. It then reconciles occupants before granting new entries. See [traffic observation checks](TEST_PLAN.md#traffic-observation-checks).

The optional observation window reports filter time separately. Graph time includes parking time. Compare graph passes, full passes and index builds per second alongside controller scans and frame rate. Check that editing a connected property, removing a shared segment and changing an intersection refresh the affected routes.

## Opposing driveway turns

An inbound center occupant can be waiting for the same vehicle that its claim is stopping on the road. For staggered opposing driveways the mod shortens the center run to as little as 6 m, preserving the taper and exit. Recovery requires an overlapping occupied claim, an opposing occupant yielding at a driveway, the same pair and entry for 120 consecutive control updates, both speeds below 0.15 m/s and an uncommitted building approach within 12 m of its entry. The vehicles must be within 30 m. A trailer or queued vehicle may be the first reported obstacle. The controller requests a native replan for the road vehicle once. The routing system then leaves that vehicle's native turn to the affected driveway alone until it leaves the approach. A replan can use a direct driveway turn. The game chooses the replacement path. The controller retains all gap checks and speed limits. This does not address arbitrary multi-vehicle gridlock.

Build with [LOCAL_BUILD.md](LOCAL_BUILD.md). The official installed-assembly C# build and Unity IL/Burst postprocessing currently pass with zero warnings and errors. A clean build proves API compatibility, not traffic safety or full specification completion.
