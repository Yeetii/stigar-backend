# Local development

This is a hermetic local environment: the .NET hosts run on your machine and only
Postgres and Redis run in containers. It does not use the deployed stack's images,
secrets, data directories, network or public endpoints. Nothing here is shared
with the self-hosted deployment described in [`deploy/README.md`](../deploy/README.md).

## Prerequisites

- .NET 10 SDK
- Docker Engine + Compose plugin, with the daemon running

## Quickstart

From the repository root:

```bash
./dev.sh init   # creates .dev/.env (dummy values) and local data directories
./dev.sh up     # starts Postgres + Redis in containers
./dev.sh api    # runs Stigar.Api at http://localhost:7071
```

In another terminal, run a worker if you need queue processing:

```bash
./dev.sh worker                    # WORKER_ROLE=schedule
WORKER_ROLE=heavy ./dev.sh worker  # or the heavy queue consumers
```

Stop the backing services with `./dev.sh down`. Run the test suite with
`./dev.sh test`.

## Mock data

`./dev.sh seed` loads a deterministic dataset into the local Postgres and race-data
directory. It is idempotent — every row has a fixed `mock-` prefixed id and is
inserted with `ON CONFLICT DO NOTHING`, so re-running leaves local edits alone.
Seeding is separate from `up` so you can start with an empty database when you
need to test that path.

| Item | Value |
| --- | --- |
| User id | `mock-user` |
| Session cookie | `session=11111111-1111-1111-1111-111111111111` |
| Activities | `mock-activity-1` (Run), `-2` (TrailRun), `-3` (BackcountrySki) |
| Peaks | `mock-peak-1`, `mock-peak-2`, `mock-peak-3` |
| Protected area | `mock-area-1` |
| Admin boundary | `mock-boundary-1` |
| Peak group | `11111111-1111-1111-1111-222222222222` |
| Race organizer | `mock-trails.local` |

Activities have real encoded polylines, so the GeoJSON endpoints return
`LineString` features rather than failing. The dataset also fills summits,
visited tiles/areas and user-sync settings, so the aggregate endpoints are
non-empty.

```bash
# Authenticated request with the fixed session
curl -b 'session=11111111-1111-1111-1111-111111111111' \
  http://127.0.0.1:7071/api/user

# GeoJSON activities, peaks, protected areas and boundaries
curl -b 'session=11111111-1111-1111-1111-111111111111' \
  http://127.0.0.1:7071/api/activities
curl http://127.0.0.1:7071/api/peaks/2253/1204
curl http://127.0.0.1:7071/api/protectedAreas/2252/1205
curl http://127.0.0.1:7071/api/boundaries/2253/1204

# Admin endpoints use the placeholder AdminApiKey from .dev/.env
curl -H 'x-admin-key: local-dev-placeholder' \
  http://127.0.0.1:7071/api/manage/races/organizers
```

The race organizer fixture is copied to
`.dev/data/races/mock-trails.local/organizer.json`; the file-system store picks it
up without a restart. To start completely clean, run `./dev.sh down` and delete
`.dev/data`, then `./dev.sh up && ./dev.sh seed`.

## What runs where

| Component | Where | Endpoint / location |
| --- | --- | --- |
| `Stigar.Api` | native `dotnet run` | `http://localhost:7071` (loopback) |
| `Stigar.Workers` | native `dotnet run` | no HTTP; `WORKER_ROLE` selects `schedule` or `heavy` |
| Postgres + PostGIS | container | `127.0.0.1:5432` |
| Redis (Hangfire) | container | `127.0.0.1:6379` |
| Race data | local directory | `.dev/data/races` |
| Highway shards | local directory | `.dev/data/shards` |
| Container data | local directories | `.dev/data/postgres`, `.dev/data/redis` |
| Local config | gitignored file | `.dev/.env` |

The containers are defined in [`docker-compose.dev.yml`](../docker-compose.dev.yml)
under the Compose project name `stigar-dev`, so they cannot collide with the
deployment's `peakshunters` project. The database schema is created from
`deploy/init-db` the first time the empty local data directory is initialised.

## Configuration and secrets

[`dev-config.example`](../dev-config.example) is the tracked template. `./dev.sh init`
copies it to `.dev/.env` with mode 600; the whole `.dev/` directory is gitignored.
Shipped values are placeholders for `StravaClientSecret`, `stravaVerifyToken`,
`AdminApiKey` and the Mistral settings — the hosts boot with them, but provider
calls will fail until you put your own test credentials in `.dev/.env`.

The file-system stores are forced to local paths by `dev.sh` (and by the VS Code
launch configurations), because `dotnet run` uses each project directory as its
content root and relative paths would otherwise resolve inconsistently.

## Isolation guard

`./dev.sh up`, `api` and `worker` refuse to start when `.dev/.env` or the dev
compose file contains a deployed-stack path, a GHCR reference, a tailnet URL or
an unfilled `REPLACE` placeholder. They also require both connection strings to
use `localhost`. This keeps a copy/paste from accidentally pointing local dev at
server resources.

No application images are built or pulled locally: there is no `build:` section
in `docker-compose.dev.yml`. Workers are opt-in and only talk to the loopback
Redis and Postgres started by `./dev.sh up`.

## Editor and API client

`.vscode/launch.json` has **Local: API**, **Local: Worker (schedule)** and
**Local: Worker (heavy)** configurations that load `.dev/.env` and set the local
store paths. The `.vscode/tasks.json` build task builds the whole solution.

`bruno/environments/local.bru` points at `http://localhost:7071`. Note that the
older `admin/functions/*` requests in the Bruno collection target the removed
Azure Functions host; those endpoints now live in Hangfire and the admin routes
of the API host.

## Notes

- The PMTiles builder is not part of the default local loop. Run it explicitly
  with `dotnet run --project Stigar.Workers.Pmtiles` once you need tile output.
- Workers run with `DOTNET_ENVIRONMENT=Production`, matching the deployed hosts.
  Under `Development`, .NET validates DI scopes and the Workers host currently
  fails on pre-existing singleton registrations that consume scoped services
  (`StravaActivitiesFetcher`, `StravaActivityFetcher`, `SummitsWorker`,
  `VisitedAreasWorker`, `VisitedPathsWorker`). The API host is unaffected and
  runs in `Development`.
- External providers (Strava, Mistral, Overpass) are third-party services and are
  not blocked by the isolation guard. Local calls to them need real test
  credentials; they do not touch the deployed stack.
- To start from a clean slate, stop the containers with `./dev.sh down` and
  delete `.dev/data`. `.dev/.env` is kept so your local settings survive.
