# Two-Way Turn Lane (TWTL)

A Cities: Skylines II Road Builder add-on under active development. The goal is a single physical center lane that drivers from either direction use for legal left turns.

## Current build

The mod registers a selectable Road Builder center section and a five-lane road. Their existing prefab names and road ID are retained so the Bonham test save can still resolve them. Simple symmetric custom Road Builder roads using the section and direct `Car Drive Section 3` lanes on both sides also enter the controlled path; unsupported layouts stay closed. The section has an independent two-way path edge and an asphalt surface. Center-to-junction connectors are closed except for native left-turn exits. The old middle blockage is removed only when it matches the interval this mod installed, and the center is capped at the specified 8.33 m/s speed limit.

A game-side controller checks a car's planned center-lane route before entry. It admits a short junction left turn or a building road connection geometrically left of travel, reserves its padded portion of the physical center edge, and caps speed through native `CarNavigation`. It reconciles existing center occupants, tracks route changes, and preserves admission while a car occupies the generated entry connector. On sufficiently long edges, the adapter creates a one-way entry from the inner ordinary lane approximately 30 m before a junction. If the game did not generate a center exit, it derives one from an existing legal left-turn connector. An ordinary direct left turn is closed only after native path queries confirm a same-destination route through the center. Bonham has shown a generated entry and one route-verified direct-turn replacement, but no observed center traffic or planned center route yet. Markings and dedicated left-turn arrows remain unfinished. Use only the disposable Bonham test city.

The old diagnostic checkboxes, isolated research roads, one-shot probes, and traffic sampler have been removed. The `TWTL_DRIVABLE_FIVE_LANE_SIDEWALK_TEST_ROAD_V3` ID stays for save compatibility; newly registered roads are named **TWTL Five Lane Road**. Existing saved Road Builder configurations retain their old display name.

## Build

Run `scripts/Build-Local.ps1` on the Windows machine with the official CS2 modding toolchain, installed game, and Road Builder. The current adapter compiled and completed the official Unity IL and Burst processing with zero warnings/errors against the installed CS2 1.6.4f1 and Road Builder 0.8.0.0 assemblies. This verifies assembly compatibility, not traffic behavior.

The [original specification](docs/ORIGINAL_SPECIFICATION.md) remains the requirements. The [known limitations](docs/KNOWN_LIMITATIONS.md) record the remaining work. The older [implementation report](docs/IMPLEMENTATION_REPORT.md) and [local verification](docs/LOCAL_VERIFICATION.md) preserve research history, including options and probes removed from the current build.

Game binaries and local builds are excluded from GitHub. The existing [MIT licence](LICENSE) is retained.
