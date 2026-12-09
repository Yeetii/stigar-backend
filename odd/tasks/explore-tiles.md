# Explore tiles — self-hosted Explorer / Squadrats grid
Branch: investigate/explore-tiles
Delivery strategy: ask-on-risk
Test runner: dotnet test

## Specs

S1: "just per user tiles with the same overlay that we have today but removing the dependency to statshunters."
Acceptance: the API returns a payload the existing overlay can consume without changing its tile-grid logic. No Statshunters dependency remains in the served data.

S2: "I want to calculate two zoom levels, z14 which replace the statshunters tiles. and z17 for "squadrats" sized small squares"
Acceptance: both zooms are computed per user. z14 uses standard Web-Mercator slippy indices (0..16383); z17 uses 0..131071. z14 cells are derived from z17 by parent shift (`x >> 3`, `y >> 3`), never by a second traversal.

S3: "frontend reads file like this" — pasted JSON contract with `tiles: [{ "x": 8833, "y": 4945 }]`, `square: { "x1": 8777, "y1": 4423, "x2": 8796, "y2": 4442 }`, `cluster: [{ "x": 8802, "y": 4437 }]`, `restCluster: [{ "x": 8833, "y": 4945 }]`.
Acceptance: `GET /explore/tiles/{userId}?zoom=14|17` returns exactly `{ tiles, square, cluster, restCluster }` with integer `x`/`y`. Default zoom 14. `square` is inclusive bounds of the largest fully-filled k×k block; `cluster` is the largest 4-connected component; `restCluster` is all other 4-connected components flattened. Assumptions: `zoom` query param selects the grid; empty input yields empty lists and zeroed square.

S4: "use the same heavy worker role"
Acceptance: no new worker role, container, or coverage allowlist. New queue constant `UserExploreTilesJobs = "userExploreTilesJobs"` in `QueueConfig` — sorts after `scrapeRace` so it is served last by `heavy` and cannot steal workers from existing queues. `QueueConfig.AllQueues` ordering test must still pass.

S5: "build it"
Acceptance: implementation, migration, tests, API docs. RED observed before implementation for each new rule; focused tests and full `dotnet test` green.

Agreed design contracts (shared by all work units):
- `explore_user_tiles (user_id TEXT, zoom SMALLINT, x INT, y INT, visits INT DEFAULT 1, first_activity_id TEXT, first_seen_at TIMESTAMPTZ, PRIMARY KEY (user_id, zoom, x, y))`
- `explore_activity_tiles (activity_id TEXT, zoom SMALLINT, keys BIGINT[], PRIMARY KEY (activity_id, zoom))` — packed `(x << zoom) | y`; z17 needs 34 bits so `BIGINT` is mandatory.
- `explore_tile_payload (user_id TEXT, zoom SMALLINT, payload JSONB, computed_at TIMESTAMPTZ, PRIMARY KEY (user_id, zoom))`
- `Stigar.Core.Models.Explore`: `ExplorePayload { List<ExploreTileDto> Tiles; ExploreSquareDto Square; List<ExploreTileDto> Cluster; List<ExploreTileDto> RestCluster; }`, `ExploreTileDto(int X, int Y)`, `ExploreSquareDto(int X1, int Y1, int X2, int Y2)`. Camel-case serialization yields the exact frontend keys.
- `Stigar.Core.Geo.ExploreTileCalculator`: `Pack(int x, int y, int zoom)`, `Unpack(long key, int zoom)`, `ComputePackedKeys(string? polyline, int zoom)`, `RollUpToZ14(IReadOnlyList<long> z17Keys)`. Uses `GeoSpatialFunctions.DecodePolyline` and a grid walk between consecutive points; split segments whose point-to-point distance exceeds a bounded threshold so paused-GPS straight lines are not traversed.
- `Stigar.Core.Geo.ExplorePayloadBuilder.Build(IEnumerable<(int x, int y)> tiles)` -> `ExplorePayload`.
- `Stigar.Core.Services.Postgres.IExploreTileRepository` with: `GetActivityKeysAsync(activityId, zoom, ct)`, `ReplaceActivityKeysAsync(activityId, userId, zoom, keys, ct)`, `IncrementVisitsAsync(userId, zoom, tiles, activityId, ct)`, `DecrementVisitsAsync(userId, zoom, tiles, ct)`, `GetUserTilesAsync(userId, zoom, ct)`, `UpsertPayloadAsync(userId, zoom, json, ct)`, `GetPayloadAsync(userId, zoom, ct)`. Visit updates use atomic SQL increments; tiles reaching zero visits are deleted.
- New derived stage: `JobEpochType.ActivityExploreTiles`, seed row, processing-status field, pending-activity SQL parameter. Fan-out in `QueueActivityJobs.Run`. Contract `IExploreTilesJob`, typed payload, enqueue helper, one `ExploreTilesWorker`. Payload rebuild runs inline in that worker after the tile diff (atomic writes make it idempotent). Backfill is an admin endpoint that bumps the epoch so the existing five-minute poll enqueues all activities. Exceptions rethrown for Hangfire retries. Idempotent per-activity writes via replace of the activity key row plus diff-based visit updates.
- Track decoding uses full `activities.polyline`, not `summary_polyline`. No Overpass or shard-store dependency.

## Tasks

T1 (S1-S3): schema migration + `IExploreTileRepository`/implementation + DI registration + PostGIS tests | route: delegated | status: complete | commit: a4b6817
T2 (S2-S3): `ExploreTileCalculator`, `ExplorePayloadBuilder`, models + unit tests | route: delegated | status: complete | commit: f6e484b
T3 (S2,S4,S5): queue constant, epoch plumbing, fan-out, worker + inline payload rebuild + worker tests | route: delegated | status: complete | commit: 7b7cb26
T4 (S3,S5): `/explore/tiles/{userId}` endpoint, DTO serialization, API.md docs + endpoint tests | route: delegated | status: complete | commit: 2782edc
T5 (S1-S5): seam check, focused + full test suite, feature close | route: inline | status: complete | commit: none (verification only)

## Log

L1: Investigate how implementing our own explore tiles (statshunters or squadrats) would work. What data model would be best. Would probably run off its own activity worker.

L2: just per user tiles with the same overlay that we have today but removing the dependency to statshunters. I want to calculate two zoom levels, z14 which replace the statshunters tiles. and z17 for "squadrats" sized small squares

L3: 2026-12-04 — User pasted the Statshunters JSON the overlay reads. Verified coordinates are z14 slippy indices (8833,4945 -> 14.08E 57.88N; 2587,5577 -> -123.16W 49.71N), not z17. Payload carries derived `square`, `cluster`, `restCluster` in addition to `tiles`, so the backend must compute and cache those, not just counts. Interpretation of `restCluster` as the non-largest connected components is an assumption to confirm.

L4: 2026-12-09 — User: "use the same heavy worker role". Overrides earlier dedicated-role recommendation. QueueConfig.AllQueues is alphabetically sorted and heavy consumes it directly, so queue name is priority; choose a name sorting after `scrapeRace`.

L5: 2026-12-09 — User: "build it". Implementation authorized.

L6: 2026-12-09 — Repo rebased onto origin/main 553e435 before implementation. Work units T1/T2 are disjoint (Postgres vs Geo), T3/T4 disjoint (Workers vs Api) after their interfaces exist. Parent owns git and commits. Risk line: none beyond additive schema/API and idempotent writes covered by tests; auto-added queue preserves existing queue order.

L7: 2026-12-09 — T1/T2 complete. RED observed for both (CS0246/CS0234 before implementation). T1: 11/11 repository tests plus 372/372 Core suite; committed a4b6817. T2: 25/25 calculator+builder tests; committed f6e484b. Parent restored the solution (restore exit 0) and verified `dotnet build strava.sln --no-restore` succeeds with 0 warnings / 0 errors. Parent spot-checked the sparse maximal-square DP ordering (x-then-y makes left/up/diagonal predecessors available) and the migration's fresh-install path (all init-db/*.sql run via docker-entrypoint-initdb.d, migrate.sh applies 02-09); corrected a stale migration comment. `explore_activity_tiles.user_id` is an accepted addition to the agreed column list, needed for backfill/delete queries. Next: T3/T4 in parallel.

L8: 2026-12-09 — Design simplification within authorized scope: payload rebuild runs inline in the per-activity worker instead of a separate coalesced job; backfill is achieved by bumping the new epoch via an admin endpoint, which makes the existing five-minute poll enqueue every activity. Avoids extra job plumbing and guarantees the cache is refreshed after each tile diff.

L9: 2026-12-09 — T3/T4 complete and committed (7b7cb26, 2782edc). T3 RED observed (queue-order test failed at 11/12 before the constant existed; focused Explore filter 12/12 after). T4 justified proportionate exception: no API integration test project exists within its surfaces; the exact camelCase JSON shape is pinned by ExplorePayloadBuilderTests.Build_ShouldSerializeExactFrontendCamelCaseShape. Two integration fixes applied by the parent: T4's routes were missing the mandatory /api/ prefix (PlainHostTests now green); T3's follow-up (PostgisFixture epoch seed + JobEpochService pending counts) landed inline after the worker session hit a provider usage limit — both fixes are inside those units' surfaces. Final verification: build 0 errors; Stigar.Core.Tests 373/373; Stigar.Workers.Tests 432/432; Stigar.Workers.Pmtiles.Tests 32/32. Explore tiles reuse the ExcludedFromAreas sport filter (physical presence), pinned by ShouldQueueExploreTiles_UsesVisitedAreasExclusions_NotVisitedPathsExclusions.
