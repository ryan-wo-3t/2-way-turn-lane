# Two-Way Turn Lane (TWTL)

A Cities: Skylines II Road Builder add-on under active development. The goal is a single physical center lane that drivers from either direction use for legal left turns.

## Using the lane

Enable Road Builder and Two-Way Turn Lane in the same playset. Open a standard asphalt road in Road Builder, search the vehicle lanes for **TWTL**, and drag **Two-Way Turn Lane (TWTL)** between the opposing car lanes. Select **Lane Width** on the new lane to choose **3 m** (default) or **4 m**. Keep sidewalks, parking and bike lanes on the outside.

Earlier designs reference the original 3 m section directly. To change one of those designs, make a copy and replace its center section with a new TWTL from the palette. Widening it adds a metre to the road.

The controller checks the generated road, including Road Builder lane groups. Unequal numbers of car lanes on the two sides are allowed. A one-way road, a second shared lane or an intervening raised divider cannot provide the required approaches. The controller also checks each segment for usable turns. The mod no longer creates a complete test road. The internal section key is preserved for existing designs.

## Development status

Use a test save. Earlier trials recorded driveway arrivals, merges and junction turns. The width selector, surface paint, vehicle occupancy and intersection restrictions need live verification. Optional support for Traffic 0.2.14.2 exposes an outgoing Lane Connector handle for the center. Turns from an intersection into the shared lane are prohibited. Tram crossings, left-hand traffic and reload behavior remain open.

## Build

Run `scripts/Build-Local.ps1` with the installed Cities II toolchain and Road Builder. It stages the mod and its icon under `artifacts/local-mods/TwoWayTurnLane`. Use `-Deploy` only with the game closed. Deployment does not delete saved road configurations.

The [original specification](docs/ORIGINAL_SPECIFICATION.md) remains the requirements. The [known limitations](docs/KNOWN_LIMITATIONS.md) record the remaining work. The older [implementation report](docs/IMPLEMENTATION_REPORT.md) and [local verification](docs/LOCAL_VERIFICATION.md) preserve research history, including options and probes removed from the current build.

Game binaries and local builds are excluded from GitHub. The existing [MIT licence](LICENSE) is retained.
