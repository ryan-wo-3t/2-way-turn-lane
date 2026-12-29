# Road Builder integration

## Integration review for the 3 m and 4 m lane

Road Builder already [supports lane groups supplied by other mods](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/README.md#making-custom-lanes). The current add-on uses that interface. A built-in TWTL would also need an owner for traffic control, road edits and rendering throughout the life of a city.

| Evidence | Scope |
| --- | --- |
| Staged TWTL assembly | References Road Builder 0.8.2.0, matching the installed DLL. |
| [Upstream source at ceae1d9](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/RoadBuilder/RoadBuilder.csproj#L6-L10) | TWTL compiled and passed Unity postprocessing against the [0.8.1.0 reference assembly](LOCAL_BUILD.md#checking-the-public-road-builder-api) with zero warnings and errors. Runtime behavior remains untested on this revision. |
| Earlier checkout at 5f4b1ab | 0.8.0. Kept below for reproducing the original research. |

[TurnLanePrefabSystem](../src/Twtl.Mod/RoadBuilderIntegration/TurnLanePrefabSystem.cs) registers two sections and one width option. Road Builder [discovers new prefabs and links sections by group name](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/RoadBuilder/Systems/RoadBuilderNetSectionsSystem.cs#L39-L146). Keep the group name `TWTL Shared Turn Lane`, option `Lane Width`, values `3m` and `4m`, and both section names stable. Older roads reference `TWTL VIRTUAL-LANE GRAPH TEST 3m` directly. A built-in implementation would need to avoid duplicate registration when the add-on is present.

[Mod.cs](../src/Twtl.Mod/Mod.cs) schedules the path system around graph updates, driveway routing before navigation, and admission control before movement. It also schedules paint updates and excludes temporary markings during serialization. A palette-only port would expose a two-way car lane without the turn restrictions. Keep lane availability tied to the controller. Before proposing a built-in version, agree with the maintainers on who owns those systems and how existing roads migrate. The current source review found no missing Road Builder API for the width picker.

### What belongs in Road Builder

The smallest useful upstream change would let a lane provider explain an invalid placement in the road editor. For example, a 3 m lane can be a valid asset even when the player places it between two lanes going the same way. Road Builder's [lane setup validator](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/RoadBuilder/Utilities/LaneSetupValidator.cs#L48-L76) inspects a section or group. TWTL's [road validator](../src/Twtl.Core/RoadValidation.cs) checks the ordered cross-section. Keep the latter check at runtime even if the editor can warn players earlier.

The [configuration update event](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/RoadBuilder/Systems/RoadBuilderSystem.cs#L448-L455) supplies no placed road or lane identities. It cannot by itself tell TWTL which connectors to retire after an edit. Keep graph updates, conflict checks and vehicle control in the add-on unless the maintainers agree to own them.

### Remaining live checks

Compare the installed and staged builds in the same city at 1× after warm-up. Check [paint, queues and road replacements](TEST_PLAN.md#shared-lane-paint-and-junction-queues), inspect actual driveway entries and merges, and compare [controller and graph timings](TEST_PLAN.md#traffic-observation-checks). Test removing the add-on and reloading on a disposable save. Offline tests cannot establish any of these live results.

## Historical research

The remaining notes describe earlier experiments. See [architecture](ARCHITECTURE.md) and [known limitations](KNOWN_LIMITATIONS.md) for current behavior.

## Upstream checks, 2026-12-01

- The [Road Builder README](https://github.com/JadHajjar/RoadBuilder-CSII#good-to-know) says saved custom lanes are identified by prefab and option names, and an even lane count receives a built-in empty median. This supports retaining the old TWTL section name for Bonham and excluding even-count layouts from the current narrow adapter. It does not prove the runtime graph or traffic rules.
- The [Traffic mod README](https://github.com/Margera/Traffic-cs#compatibility-with-other-modifications) reports that selecting a road in Road Builder resets Traffic's custom priorities and lane connections. This is a possible interaction for any future Traffic compatibility work; TWTL has not been tested with that mod.

Inspected revision: [5f4b1ab5d1a5ce4f8d05e4fc89c354f3a1d53485](https://github.com/JadHajjar/RoadBuilder-CSII/commit/5f4b1ab5d1a5ce4f8d05e4fc89c354f3a1d53485), project version 0.8.0. No Road Builder code is modified or forked.

## Confirmed in source

- `RoadBuilder.Domain.Components.Prefabs.RoadBuilderLaneInfo : Game.Prefabs.ComponentBase` has `RoadCategory RequireAll`, `RequireAny`, `RequireNone`, `bool NoDirection`, `bool Median`, thumbnail fields and fluent setup methods. `NoDirection` hides a UI direction selector; it does not implement physical bidirectional traffic.
- `RoadBuilderLaneGroup` has `LaneGroupPrefab? GroupPrefab` and `LaneOptionCombination[]? Combination`.
- `RoadBuilder.Domain.Prefabs.LaneGroupPrefab : PrefabBase` has public `RoadBuilderLaneOption[]? Options`. Its `LinkedSections` collection and built-in ownership flag are internal.
- `RoadBuilderLaneOption` has public `Type`, `Name`, `DefaultValue`, `IgnoreForSimilarDuplicate`, `Options`. Variant combinations use `OptionName` and `Value`. The README specifies a Two-way variant value other than `0`; that option selects a prefab variant, not a conflict-management implementation.
- `RoadBuilderNetSectionsSystem` discovers Created prefab entities, populates public `NetSections`, `NetPieces`, `NetLanes`, `LaneGroups`, links groups and emits `SectionsAdded`. `RefreshCustomContent()` relinks and emits a refresh after setup.
- `RoadBuilderNetSectionsUISystem` lists standalone net sections carrying lane info, hides linked variants and filters categories. No general cross-section validation callback was identified in the inspected discovery/UI files.
- `NetworkConfigExtensionsUtil.FindLanes<TLane>(NetSectionPrefab)` is a public helper that checks only unconditional pieces and does not traverse subsections. It is insufficient to establish zero vehicle lanes in every variant. `CreateAndAddEmptyPieces` removes `NetPieceLanes` from cloned pieces; the generated `RB Empty Section 3` is therefore a candidate non-drivable template, checked again before cloning.
- In Road Builder 0.8.0, `NetworkPrefabGenerationUtil` uses `RoadConfig.Addons` to add `UndergroundNetSections`, `WaterPipeConnection`, `ElectricityConnection` and a zoning block. Its underground generator looks up `Sewage Pipe Section 1.5`, `Pipeline Spacing Section 1`, `Ground Cable Section 1`, `Water Pipe Section 1`, and `Stormwater Pipe Section 1.5`. The opt-in virtual-lane helper verifies these section keys before requesting the add-ons. This only verifies the source and build path; actual service continuity in a placed road remains untested.

The source evidence is indexed in [RESEARCH.md](RESEARCH.md) and `research-sources.json`. The closed section's registration, catalogue discovery, picker appearance, placement, placed-owner inspection and same-process local save/load were verified in CS2 1.6.4f1. Drivable lane topology and restart/removal behavior remain unverified.

## Implemented experiment

After explicit opt-in, `ResearchLaneSystem` waits until `RoadBuilderGenerationDataSystem.RoadGenerationData` and its empty template exist. It rejects templates with any subsection, missing pieces or any `NetPieceLanes` component (including conditional pieces), creates a fresh `NetSectionPrefab` under a unique `TWTL` name, copies only the validated empty-piece array, sets standalone lane metadata and registers it with `PrefabSystem.AddPrefab`. Road Builder owns subsequent discovery and list refresh. It references the empty pieces without mutating them or any existing road. The system runs before `PrefabSystem` in MainLoop so newly created prefab entities can be processed in the same frame.

The section appears by prefab name as **TWTL Research Corridor CLOSED 3m**. It is plain non-drivable surface, not a rendered TWLTL or an actual turning lane. The first 1.6.4f1 live picker test did not list it: Unity JSON emitted errors serializing the original cloned Road Builder component's `RoadCategory` enum. The fresh-prefab fix subsequently passed live catalogue discovery, picker search and placement between opposing car-lane groups in a clean two-mod playset. Road Builder persisted the seven-section road config and widened the road from 24 m to 27 m. A placed 27 m road and its 30 native sub-lanes remained inspectable after same-process local save/load. Road Builder emitted an earlier startup warning that the custom section could not be found; its load-order implications are unresolved. The default opt-in is off.

Only plain-road categories are exposed for this closed experiment. This is not a statement that functional TWLTL should exclude compatible trams, asymmetric roads or even lane counts. Core validation explicitly permits asymmetric counts and treats crossable trams as WARNING pending actual tests.

## Smallest possible upstream enhancements

No upstream enhancement is needed for basic custom section listing. Before exposing a drivable TWLTL, ask whether Road Builder can provide:

1. A public per-configuration validator returning Valid/Warning/Invalid plus a reason, called before generation and visible in the existing lane/options UI.
2. A post-generation event giving configuration identity, placed owner entities and the regenerated lane map/revision, plus deletion/world-reset notifications.

These are proposed interfaces, not asserted existing APIs. They would allow pre-generation eligibility and reliable revalidation without patching Road Builder's editor. They do not solve route intent, entry gating or opposing-lane braking. Do not implement a fork until maintainers assess these narrow additions and existing events are examined further.

The next physical experiment needs verified `NetPieceLanes`/lane-generation signatures from real game assemblies, one corridor with two opposite logical lanes, and native overlap/pathfinding observations. Creating such lanes from guessed fields or merely setting `NoDirection` would not satisfy the specification.
