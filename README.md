# Two-Way Turn Lane (TWTL)

A Cities: Skylines II Road Builder add-on under active development. The goal is a single physical center lane that drivers from either direction use for legal left turns.

## Using the lane

Enable Road Builder and Two-Way Turn Lane in the same playset. Open a standard asphalt road in Road Builder, search the vehicle lanes for **TWTL**, and drag **Two-Way Turn Lane (TWTL)** between the opposing car lanes. Use one shared 3 m lane. For example, try two backward car lanes, the shared lane, and two forward car lanes. Keep sidewalks, parking and bike lanes on the outside.

The controller checks the generated road, including Road Builder lane groups. Unequal numbers of car lanes on the two sides are allowed. A one-way road, a second shared lane or an intervening raised divider cannot provide the required approaches. The controller also checks each segment for usable turns. The mod no longer creates a complete test road. The internal section key is preserved for existing designs.

## Development status

The previous five-lane trial recorded driveway arrivals, merges and junction turns. The selectable lane and its updated entrance curve still need live testing in a copy of a city. Center markings, tram crossings, left-hand traffic and reload behavior remain open.

## Build

Run `scripts/Build-Local.ps1` with the installed Cities II toolchain and Road Builder. It stages the mod and its icon under `artifacts/local-mods/TwoWayTurnLane`. Use `-Deploy` only with the game closed. Deployment does not delete saved road configurations.

The [original specification](docs/ORIGINAL_SPECIFICATION.md) remains the requirements. The [known limitations](docs/KNOWN_LIMITATIONS.md) record the remaining work. The older [implementation report](docs/IMPLEMENTATION_REPORT.md) and [local verification](docs/LOCAL_VERIFICATION.md) preserve research history, including options and probes removed from the current build.

Game binaries and local builds are excluded from GitHub. The existing [MIT licence](LICENSE) is retained.
