# Verification plan

> Sections below preserve the research history and contain removed fixtures and old blockers. The active code and current limits are in [ARCHITECTURE.md](ARCHITECTURE.md) and [KNOWN_LIMITATIONS.md](KNOWN_LIMITATIONS.md).

## Next integrated Bonham run

1. With CS2 closed, deploy the staged approach-order admission build using `scripts/Build-Local.ps1 -Deploy`. Launch the `2wtl - dev` playset and load the latest Bonham autosave. Do not overwrite the named `TWTL Traffic Test` save.
2. On the existing TWTL road, confirm the asphalt and one physical center lane. Check that one junction has a verified left exit, its exact inner ordinary left connector is gated, and the other center edge without a legal turn remains closed. Check the mod log for registration, route, safety, and exception messages.
3. Let traffic run long enough for new paths. Use the road path preview and actual moving cars to establish whether any car enters the center from the generated short connector and completes a legal left turn. A graph path or a car merely crossing the center at a junction is not a pass.
4. Observe that through, right-turn, roundabout, and overtaking traffic stays out. If two cars approach opposite ends, require a visible stop before overlapping occupancy and eventual progress. A queue, clipping, head-on contact, or an unplanned lateral entry fails the run.
5. Exit without saving. Report exact observed turns, invalid movements, queues, and log errors. The December 1 run of the previous deployed build showed a planned center-approach left turn but no captured moving center occupancy or completed turn. The staged approach-order build still needs this run.

## Shared-lane paint and junction queues

Start with the camera already over the Fawn Street approach to Fairview Street. Compare the first unobstructed view with the same view after zooming out until lane markings disappear and returning. Each side of the shared section should have one solid yellow line and one dashed yellow line. At the pocket the white boundary should have no parallel yellow stripe on the travel-lane side. Check for a single turn arrow in the pocket and no duplicate or left-turn arrow in the adjacent lane. Compare the rendering with the delayed `[TWTL-PAINT]` review. A count of matched decals alone cannot establish that the originals left the screen.

1. In Oakdale, inspect both ends of Orchard Street at the junction with Cypress. Check the stop lines, white pocket boundaries and yellow tapers at street level and from above. Pan away and return after other paint providers have finished. Confirm each approach with an exclusive center turn keeps its through and near-side directions. Check that manual Traffic turns retain their arrows.
2. On Fawn Street at 1×, observe two vehicles using the same junction pocket while the first waits. Check the follower advances when there is room, brakes clear of the leader and follows it through the junction. Repeat at the opposite end and with a long truck. A route preview alone does not confirm admission.
3. Check an opposing approach, a driveway movement, a full pocket and an unknown onward route. Overlapping movements must wait. Look for clipping, stalls, an entry from the wrong travel lane and stranded trailers. Exit without saving.

## Replacing a marked road

1. On a disposable city, place two adjoining six-lane Road Builder sections with shared centers of 4 m and 3 m. Wait for both sets of markings and turn connections to appear.
2. At 1×, use the eyedropper on the 3 m design and replace the 4 m section. Wait for the road to rebuild. Reverse the change and repeat the cycle.
3. Verify the new center width, lines and arrows on each pass. Pan away and return. Check for stale stripes, duplicate arrows, errors and a crash during or after replacement.
4. When instrumenting the test, capture the original marking entities before replacement. After each rebuild confirm that the old entities have gone and that neither the lane nor the static object search tree still indexes them. Record UI and programmatic replacement tests separately.

## Automated core tests

Run `dotnet run --project tests/Twtl.Core.Tests -c Release` for the offline suite. It includes regression cases for overlapping connector removals, reverse-cubic geometry, a seeded 500-request reservation exercise and 40 combinations of lane counts and traffic handedness. Run `dotnet run --project tests/Twtl.Core.Tests -c Release -- --experiment` for the reservation example. It checks touching boundaries, invalid numbers/settings, ordinary-lane classification, obstructions, paint/trams, unknown/failed runtime evidence, turn intent, LHT/property exits, planned distance, valid-turn recovery, conflict separation, body/braking padding, deterministic ordering, duplicate requests, expiry, route cancellation, occupied safety holds, deletion/reset, stale revisions, transition overlap and predicted acceleration/deceleration/stable gaps.

The model experiment submits three requests to a single physical corridor: forward `[50,80]`, backward `[180,150]` and backward `[90,60]`. With 4 m vehicles, 2 m/s entry speed, 4 m/s² braking, 1.5 s reaction and 2 m standstill clearance, the first protected interval is `[46,87.5]` and the second `[142.5,184]`. Both are granted; the third conflicts and is rejected. The printed timing includes first-call JIT and is not game overhead.

These tests do not create Unity entities, call native navigation or validate a Road Builder road. Never map a model PASS directly to an in-game acceptance PASS.

## Milestone 1 local gate

Follow LOCAL_BUILD.md. Preserve actual compiler output and `[API]` audit. Verify no registration by default, then opt in and verify the explicitly CLOSED entry appears. Inspect that it has no drivable car/track lanes and that original lane prefabs are unchanged. Test late prefab discovery, both traffic handedness settings, research toggle semantics and Road Builder regeneration. If validation cannot run before generation, keep live traffic unavailable and document the missing callback. The 1.6.4f1 clean-playset test has passed opted-in discovery, picker search, closed-section insertion, Road Builder config persistence, placed-owner native capture and same-process local save/load of an isolated closed road. Restart, removal, moving-car and native opposing-lane gates remain open (LOCAL_VERIFICATION.md).

## Milestone 2 native opposing-lane experiment — GEOMETRY CAPTURED; TRAFFIC NOT TESTED

The optional `TWTL NATIVE TWO-WAY UNSAFE TEST 3m` fixture generator compiles against installed CS2 1.6.4f1 and Road Builder 0.8.0.0. It copies the installed native section's piece references only after checking that every lane-bearing piece contains exactly the verified 3 m two-way car lane. It is disabled by default. Live registration and picker visibility passed. `TWTL NATIVE UNSAFE TEST ROAD - DISCONNECTED ONLY`, a preconfigured Road Builder prefab with two ordinary car sections and the native section between them, was placed on an isolated road in a disposable city. The selected owner generated two consecutive `CarLaneFlags.Twoway` edge lanes, not a pair of opposing overlaid curves. A second live capture found exact path-node identity and zero endpoint gap at their join. Later captures showed the center lane is a `SlaveLane` grouped with an ordinary lane under a graph-owning `MasterLane` whose car flags omit `Twoway`; its graph edge is forward only. Installed pathfinding jobs skip direct slave edges and add a backward edge flag only for a graph-owning `Twoway` car lane. A second default-off median-flag fixture was placed disconnected in a disposable city. Its `18:15:59` capture found the same center/ordinary slave group and forward-only master edge, so the median flag did not resolve this grouping. Neither fixture has established bidirectional routing. Do not connect either road to traffic or save it into a valued city. Turn-only restrictions and conflict controls remain required.

The disconnected-only `TWTL SEPARATOR GRAPH TEST - DISCONNECTED ONLY` uses a lane-free, zero-width virtual `BlockTraffic` piece after the center section. Installed `NetCompositionHelpers.AddCompositionLanes` forms a master/slave group from adjacent road lanes sharing direction and starts a new group at a `BlockTraffic` piece. The first live activation found no suitable native piece in `Road Median 0` and refused registration. The revised fixture passed the official build, registered, and was placed disconnected in a disposable RHT city. Its `18:34:36` selected-road capture found three direct car lanes, no master/slave grouping, and a center `Twoway` primary path edge with both `Forward` and `Backward` flags. Graph separation passes for this isolated sample. Do not connect it to traffic: the `BlockTraffic` flag may prevent lateral entry and there are still no turn-only or opposing-car safeguards. The next gate is to verify native lateral connections and turn entry before any controlled car trial.

The fourth default-off experiment is `TWTL VIRTUAL-LANE GRAPH TEST - DISCONNECTED ONLY`. Installed `TempLaneGroup.IsCompatible` only groups two adjacent lanes if both have `LaneFlags.Road` and matching `Invert` flags. A zero-width custom lane with no car, pedestrian, track, parking or pathfind component is appended after the native center pieces. The `18:51:00` live capture in a disposable RHT city found three direct, ungrouped car lanes; the center had `Twoway` and both `Forward`/`Backward` path-edge flags, while ordinary lanes were forward only. All three car lanes had carriageway group 0. The virtual lane had no `CarLane` data. The `19:04:48` capture of another isolated placement found that the center lane also had `ForbidPassing`, zero overlap records, and native node connections at a junction with a second fixture edge. Some center-touching node lanes had `UTurnLeft`, `Unsafe`, or `Twoway`. This passes the isolated graph-ownership and candidate junction-connection checks without `BlockTraffic`; it does not verify lateral entry, turn-only routing or opposing-vehicle safeguards. No connected car trial is permitted yet.

The `19:19:33` live Road Builder configuration capture in a separate disposable RHT city mapped the virtual-lane fixture's three sections into the core validator and returned `configurationStatus=Valid`. This is physical section-order validation only. Installed `CarLaneSpeedIterator.CheckCurrentLane` contains a native `Oncoming` branch for opposite-direction occupants of the same lane; no live opposing occupants or braking outcome have been observed. The new `[ONCOMING]` one-shot capture counts forward/reverse `LaneObject` entries on selected native two-way lanes, with bounded details. A later controlled car trial must correlate those entries with actual braking and separation; counts alone cannot pass acceptance IDs 5–9.

The selected-road diagnostic now also maps a narrowly recognized Road Builder cross-section to the tested core validator: exact `Car Drive Section 3` travel sections and the virtual-lane test section only. It reports unknown sections or lane groups without a validation result. A valid cross-section result is configuration evidence only; runtime access, routing, conflict handling and traffic activation remain separate. Verify its output in a disposable RHT and LHT city before using it to inform a future generation-time adapter.

The next read-only build captures up to 64 generated sub-lanes on each node at the selected road edge's endpoints, their car flags and direct path-edge flags, and exact path-node matches to the center lane. Build compatibility passed against the installed 1.6.4f1 assemblies. Test it first with the road disconnected, then with ordinary roads connected only inside a separate, unpopulated network. The test network must remain disconnected from the starter road and contain no vehicle sources. A matching path node is only structural evidence; before a car trial, confirm an actual legal entry route and enforce turn-only and opposing-occupancy safety.

1. Create a disposable level straight 200 m road, with normal travel each way and one 3 m physical middle corridor. No junction transitions, trams or destinations yet. Separately construct 3-, 4- and 5-lane layouts; later rotate/curve the road and reverse its segment orientation.
2. With traffic disconnected, inspect whether the native section generates one bidirectional lane or two directional logical lanes, and confirm actual graph connectivity, geometry, lane flags and continuity. The installed generation path suggests one `CarLaneFlags.Twoway` edge lane presented at both ends, but runtime evidence is still required. If a two-logical-lane variant is later tested, confirm two distinct logical entities and reciprocal geometry. Log owner and lane generations/revisions. Never use overlapping full road networks.
3. Capture reciprocal `LaneOverlap` intervals, flags, native reservation priorities and actual lane objects. Establish normalized/quantized parameter mapping to physical metres and whether native overlap generation covers the full collinear corridor.
4. Only after an entry/route gate is verified, admit one vehicle at a time toward an eligible planned exit, then two vehicles on separate portions. Record paths, object positions, target/max speeds, braking points, blocker identities and clearance. Repeat with conflicting simultaneous entries, unequal lengths/speeds and a stationary occupant. The current fixture has **no** such gate and is not ready for car trials.
5. Require physical body separation, braking before collision, no pass-through, no head-on deadlock and successful legal exits. An overlap buffer or correctly rendered road alone is not success. Pause and close admissions on an invariant failure.
6. With entries closed again, upgrade, split, merge and delete segments; rebuild and compare entity/overlap mappings. Repeat save/load with active occupancy. Verify old logical lanes cannot retain route paths after invalidation.

Select Approach A only if native braking/reservations and route restrictions satisfy these observations. If A is inadequate, record the exact counterexample, then connect the custom interval manager through a verified pre-navigation entry/speed interface. Do not jump to replacing navigation. If no safe interface exists, remain closed and report that blocker; no engine limitation is confirmed yet.

## In-game acceptance ledger

Every scenario below remains **NOT RUN** unless explicitly updated with live evidence. The Windows continuation now has a real compiled/postprocessed 1.6.4f1 build; a verified drivable fixture remains unavailable. These are release gates, not unit-test results. See LOCAL_VERIFICATION.md for narrower build and load evidence.

| ID | Required in-game scenario | Current blocker |
| --- | --- | --- |
| 1 | RHT eastbound eligible left turn | Routing/native adapter |
| 2 | RHT westbound eligible left turn | Routing/native adapter |
| 3 | Asymmetric road turns | Game fixture |
| 4 | LHT corresponding right turns | Game fixture |
| 5 | Opposing use of separate portions | Native conflict experiment |
| 6 | No conflicting unsafe occupancy | Native conflict experiment |
| 7 | Native braking/yield before conflicts | Native conflict experiment |
| 8 | Simultaneous requests remain safe | Entry enforcement adapter |
| 9 | Vehicles never clip through each other | Native conflict experiment |
| 10 | Through traffic cannot route into corridor | Pathfinding restriction |
| 11 | Overtaking cannot use corridor | Pathfinding restriction |
| 12 | Legitimate turns enter from both directions | Route intent extraction |
| 13 | Property exit/merge movements work | Roadside connection extraction |
| 14 | Missed/invalid turn safe recovery | Native recovery adapter |
| 15 | Reachable forward gap and bounded acceleration | Native merge adapter |
| 16 | Reachable rear gap and bounded deceleration | Native merge adapter |
| 17 | No gap yields/stops | Native merge adapter |
| 18 | No indefinite normal-speed waiting in corridor | Native recovery adapter |
| 19 | No unstable gap oscillation in changing traffic | Runtime merge observations |
| 20 | Three drivable lane layout | Drivable prefab fixture |
| 21 | Four drivable lane asymmetric layout | Drivable prefab fixture |
| 22 | Five drivable lane layout | Drivable prefab fixture |
| 23 | Larger compatible layouts | Drivable prefab fixture |
| 24 | Road Builder custom lane selection | Closed research section is picker-selectable, but functional drivable TWLTL selection remains unavailable |
| 25 | Upgrades/configuration edits clean state | Native lifecycle adapter |
| 26 | Raised median prevents activation | Automatic classification/hook |
| 27 | Physical barrier prevents activation | Automatic classification/hook |
| 28 | Painted markings remain eligible | Automatic classification/hook |
| 29 | Verified crossable trams remain eligible | Tram topology/conflict experiment |
| 30 | Impassable tram arrangements rejected | Automatic classification/hook |
| 31 | Invalid layout never activates unsafe traffic | Live activation gate (unavailable) |
| 32 | Bidirectional operation ends before junction | Geometry/connection generation |
| 33 | Correct dedicated turn approach | Geometry/connection generation |
| 34 | Short segment fallback is valid | Game geometry verification |
| 35 | Signals/priorities/crossings preserved | Native junction tests |
| 36 | Road deletion cleans live transient state | Native lifecycle adapter |
| 37 | Edits rebuild correct lane relationships | Native lifecycle adapter |
| 38 | Save/load reconciles interrupted occupancy | Native lifecycle adapter |
| 39 | Disabling mod does not corrupt road data | Disposable-save removal tests |
| 40 | Unrelated roads behave normally | Runtime regression test |
| 41 | Many shared roads within measured budget | Functional adapter/benchmark city |
| 42 | Reproducible performance measurements | Functional adapter/benchmark city |
| 43 | Debug disabled has minimal measured overhead | Functional adapter/benchmark city |

## Extended physical and compatibility matrix

Test raised/flat/painted/tram-separated strips on each side, crossings with and without barriers, short curved segments, slopes and junction prohibited turns. Lack of buildings is not an invalidity. Verify actual car/tram/pedestrian conflicts independently; do not globally suppress collision systems.

After the baseline, test one optional mod at a time: Traffic, Network Tools, Access Anarchy, Collision Be Gone, Road Construction Events and Curbside. Record exact revisions/settings and repeat the failure-sensitive gates. Collision suppression must not silently bypass the activation gate. Respect user signals, lane connectors and road edits. Finally test the combined playset; independent source review does not establish combined compatibility.

## Performance protocol

### Traffic observation checks

The optional launch argument `--twtl-observe` enables local aggregate records tagged `[TWTL-OBS]` in `Logs/TwoWayTurnLane.log` on a build with this feature. Remove the argument and restart for normal play. Observation adds no vehicle commands. Normal turn control still operates on roads with shared centers.

For a single launch through a launcher, put the exact text `TWTL-OBS-ONCE` in `ModsSettings/TwoWayTurnLane/observe-next-launch.txt` under the game's user data directory. The mod consumes this request at startup. Check for the observation enabled message before testing.

The observer reports aggregate counts every 30 seconds on the next simulation update. Pausing may delay a report. The observer no longer reads a sample of unrelated cars' navigation buffers.

- `scans` and `skipped` count active and idle controller updates. `controllerMs` is cumulative time in active updates and `maxControllerMs` is the slowest one. Divide by scans only when nonzero.
- `indexes`, `parkingMs` and `maxParkingMs` describe parking index builds separately. These exclude the rest of network refresh work.
- `cars` counts all cars matching the controller query, including cars on ordinary roads.
- The controller counts all supported centers. `allowedTicks` and `heldTicks` count decisions, so waiting vehicles can count repeatedly. `entered` counts transitions from an existing admission into the center. `foundInside` counts occupants discovered without an admission. `junctionExits` and `propertyExits` count observed transitions onto qualifying junction and generated property connectors. A vehicle can traverse a short connector between observations. These counters cannot establish arrival at a destination.
- In the follow-up build, `noAccess` counts center evaluations with no indexed parking or inbound side connection. `outside` counts candidates outside the permitted distance or segment range, `tooShort` counts short centers or approaches, `noSource` counts missing eligible inner lanes and `geometry` counts invalid offsets, tangents or curves. `connected` counts successful connector evaluations, including reused connections. These are repeated checks across refreshes, not counts of distinct driveways or cars.

For a single-site comparison, first confirm zero active centers in a settled baseline window. Use a separately named test save. Upgrade only the short approach to the intended turn with the V3 five-lane sidewalk road. Leave the downstream segment and opposite approach alone. At 1× allow routes to update and compare multiple windows. Verify ordinary traffic still flows and inspect the exit visually. If other shared centers are active the aggregate counters cannot distinguish sites.

Use a disposable save. Check an ordinary city after load, add the first supported road, edit a junction, remove the last supported road, then switch cities. In a settled city without centers, expect skipped updates, zero scans and zero parking indexes. Adding a center must resume scans before cars use the lane. Removing it must retire generated links and restore gated turns. Check that an unrelated lane edit never suppresses control of an existing center elsewhere. Compare identical scenes with observation off to measure its overhead.

With two active roads, compare `graphPasses` with `fullPasses` during a pathfinding-only update. The changed center should refresh without a full pass. Check that the other road keeps its connectors and paint. Replace a 4 m center with a 3 m center, then remove it. Both edits should cause a full pass. Verify the remaining road still accepts turns.

### Invalid junction entries

1. With observation enabled, follow a car that is already on a junction entry and has no verified turn out of the center. Check the selected car's lane and route. An `invalidEntryTicks` total alone cannot identify a single vehicle.
2. Expect one `[TWTL-RECOVERY] junctionEntry=Replan` after 64 continuous invalid updates, or immediately for a reversal. An outstanding path request must finish first.
3. A temporarily empty route on the same connector must preserve the retry count. Once navigation returns, expect one `ReacquireLane` if the entry remains invalid for 240 consecutive stopped updates. Check whether the car leaves the connector and resumes its trip. CS2 chooses the new route. A repeated request or a disappearing car is not evidence of a successful recovery.
4. Check a red light, a same-direction pocket queue, opposing traffic and a short driveway hold. None should trigger this recovery while the junction route is valid. Check the car behind the queue independently.

### Brookside regression

1. On a test copy, place the 184 m layout and check both short junction turns. Select the vehicle itself for route inspection. A route must not hook back through the center to the opposite intersection. Confirm that the vehicle moves, ordinary traffic does not clip through it and adjacent segments stay separate.
2. In observation mode, `TWTL-SELECTED` samples the selected car every two seconds during active control. Compare its current and changing lane roles, native lane object membership, actual and requested speeds, controller decision and upcoming route. Signed center distances follow curve coordinates. A missing lane object buffer gives unknown membership. These checks cannot establish geometric overlap on their own.
3. Compare fresh trips into an industrial driveway and a regular parking lot. Verify a protected left approach, the correct destination, unaffected right turns and through traffic. Record departing traffic separately. Check bicycle routing independently of the painted markings and tool overlay.
4. `directPlanChecks` and `otherApproachChecks` count repeated checks for indexed destinations. `unverified` counts failed graph or exit checks. `diverted` counts route changes. Confirm actual use with `entered`, `propertyExits` and visual inspection. Compare `routingMs`, `invalidEntryTicks` and `reverseReplans` when the preview flickers. Remove and rebuild the driveway, then reload to verify the junction restriction updates.

### Maple Lane driveway test

1. Use the Oakdale TWTL test copy. Place the section between Franklin and Bramblewood and run at 1×. Watch newly planned trips at the synthesis unit or refinery. Select a vehicle early enough to see its approach.
2. On an inbound left turn look for travel lane → entry → center → exit → driveway. Compare `directPlanChecks`, `diverted`, `propertyExits` and `propertyArrivals`. In the endpoint trial the last counter records arrival on the short driveway piece. Check visually that the car continues into the property.
3. On an outbound left turn check that the car yields to crossing traffic, uses a short stretch of center, waits for a gap if needed and merges in the correct direction. Compare `departureChecks`, `mergeRoutes`, `mergeExits` and `mergeArrivals`. The last counter requires observation on the receiving road. A stationary car after the gap clears needs investigation.
4. Check the opposite side of the street, right turns, through traffic and the short left onto Bramblewood. Watch for flickering routes, U-turns, clipping or queues. Compare `yieldTicks`, `spanRejected`, `throughRejected`, `unverified` and controller timing. Counts cover all active roads and a single trip can span several reporting windows. Confirm individual movements visually.

5. For the endpoint trial, each failed graph check increments one of `missingGraph`, `entryFailed`, `centerFailed` or `exitFailed`. Compare their sum with `unverified`. A partial native turn skipped before graph checks can increment `spanRejected`. Verify the original near-side turns still work and the driveway pieces disappear on a rebuild.

### Controlled comparisons

Use the same save, camera, simulation speed, population, game branch and playset. Compare mod disabled/enabled with diagnostics off, then capture explicitly. Include no eligible roads, 10/100/1000 corridors, congested approaches, opposing turns, trams and concurrent road edits. Warm up, record at least five equal simulation windows, report median/p95 controller time, request count, active/overdue holds, allocations, job stalls and frame/simulation throughput. Include core indexes and cleanup rates. Do not extrapolate the three-request offline cold timing to a city.

Store exact commands, compiler outputs, logs, screenshots/video, timestamps, versions and acceptance IDs. Do not publish saves or proprietary DLLs without appropriate permission. Return the native API review and experiment evidence for independent review before adding traffic actuation.
