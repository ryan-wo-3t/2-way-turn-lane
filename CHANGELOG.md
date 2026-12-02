# Changelog

## Unreleased development — 2026-12-01

- Add dynamic building parking access turns for eligible middle road pieces, including shorter approaches where the edge length requires them. Compile and deploy against installed CS2 1.6.4f1; live traffic behavior awaits testing.
- Add asphalt to the native shared section without creating another drivable lane.
- Add short center entries and verified left-junction exits; replace an ordinary left turn only when its exact source has a native graph route through the center.
- Add route-aware spatial claims, occupancy reconciliation, approach speed control, and conservative handling of conflicting claims.
- Prioritize committed entries and the nearest waiting car when assigning center-lane claims, preventing a rear claimant from blocking the front of a queue.
- Keep cars on preceding ordinary road edges moving when the center appears only in route lookahead. A crowded Bonham retest showed the eastbound queue clearing after this fix.
- Admit simple symmetric Road Builder layouts and close incompatible saved layouts, including edits to the legacy five-lane road.
- Compile and postprocess against installed CS2 1.6.4f1 and Road Builder 0.8.0.0 with zero warnings and errors. Actual center turns and opposing-car behavior are still unverified; no public release is ready.

## Windows continuation — 2026-11-10

- Verify the installed CS2 1.6.4f1 / Road Builder 0.8.0.0 build and official IL/Burst processing.
- Add reproducible local build and metadata inspection scripts; fix shell-length handling and postprocess-before-staging order.
- Check prefab registration success, isolate inherited Road Builder metadata and acknowledge catalogue discovery.
- Add reverse-corridor geometry/reciprocal overlap diagnostics and bounded native upcoming-route/blocker captures.
- Add four geometry regression cases; 36 core tests pass locally.

## 0.1.0 — unreleased research foundation, 2026-11-06

- Add the independent road eligibility, route intent, reservation, merge advice and transition planning implementation.
- Add a closed non-drivable Road Builder research section and bounded read-only diagnostics.
- Add core tests, an offline conflict experiment, CI, source provenance, local build and in-game verification protocols.
- Preserve the repository's original MIT licence.

At this foundation revision, shared-lane driving, actual routing restrictions, opposing logical lanes, vanilla braking integration and generated intersection transitions were not implemented. No release has been published.
