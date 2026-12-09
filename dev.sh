#!/usr/bin/env bash
# Entry point for the local development environment.
# The .NET hosts run on this machine; only Postgres and Redis run in containers.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

ENV_FILE="$ROOT/.dev/.env"
COMPOSE_FILE="$ROOT/docker-compose.dev.yml"
FORBIDDEN='(/opt/stacks/strava|/opt/data/strava|ghcr\.io|\.ts\.net|REPLACE)'

init() {
  mkdir -p "$ROOT/.dev/data/races" "$ROOT/.dev/data/shards" \
           "$ROOT/.dev/data/postgres" "$ROOT/.dev/data/redis"
  if [[ -f "$ENV_FILE" ]]; then
    echo "$ENV_FILE already exists; leaving it untouched."
    return
  fi
  cp "$ROOT/dev-config.example" "$ENV_FILE"
  chmod 600 "$ENV_FILE"
  echo "Created $ENV_FILE from dev-config.example."
}

# Fail closed if local configuration ever points at a deployed stack.
assert_isolated() {
  if [[ ! -f "$ENV_FILE" ]]; then
    echo "Missing $ENV_FILE. Run ./dev.sh init first." >&2
    exit 1
  fi
  if grep -nE "$FORBIDDEN" "$ENV_FILE" "$COMPOSE_FILE"; then
    echo "Refusing to start: local config references a deployed stack or an unfilled placeholder." >&2
    exit 1
  fi
  if ! grep -qE '^PostgresConnectionString="Host=localhost' "$ENV_FILE" ||
     ! grep -qE '^RedisConnectionString="localhost:' "$ENV_FILE"; then
    echo "Refusing to start: backing-service connection strings must use localhost." >&2
    exit 1
  fi
}

load_env() {
  set -a
  # shellcheck disable=SC1090
  . "$ENV_FILE"
  set +a

  # Absolute paths: `dotnet run` uses each project directory as its content root.
  export OrganizerStore__Provider=FileSystem
  export OrganizerStore__RaceDataDir="$ROOT/.dev/data/races"
  export ShardStore__Provider=FileSystem
  export ShardStore__RootDir="$ROOT/.dev/data/shards"
}

case "${1:-help}" in
  init)
    init
    ;;
  up)
    assert_isolated
    docker compose -f "$COMPOSE_FILE" up -d --wait
    ;;
  down)
    docker compose -f "$COMPOSE_FILE" down
    ;;
  api)
    assert_isolated
    load_env
    exec dotnet run --project Stigar.Api
    ;;
  worker)
    assert_isolated
    load_env
    # The Workers host has pre-existing singleton registrations that consume
    # scoped services. Development-time scope validation rejects them, while
    # the deployed hosts (which run in Production) do not check this. Match the
    # deployed environment so local workers can boot.
    export DOTNET_ENVIRONMENT=Production
    export ASPNETCORE_ENVIRONMENT=Production
    export WORKER_ROLE="${WORKER_ROLE:-schedule}"
    exec dotnet run --project Stigar.Workers
    ;;
  seed)
    assert_isolated
    if [[ -z "$(docker compose -f "$COMPOSE_FILE" ps -q postgres)" ]]; then
      echo "Postgres is not running. Run ./dev.sh up first." >&2
      exit 1
    fi
    docker compose -f "$COMPOSE_FILE" exec -T postgres \
      psql -U strava -d strava -v ON_ERROR_STOP=1 -f - < "$ROOT/dev-seed.sql"
    mkdir -p "$ROOT/.dev/data/races/mock-trails.local"
    cp "$ROOT/dev-seed-organizer.json" "$ROOT/.dev/data/races/mock-trails.local/organizer.json"
    echo "Mock data seeded. Session cookie: session=11111111-1111-1111-1111-111111111111"
    ;;
  test)
    dotnet test strava.sln
    ;;
  help|*)
    cat <<'USAGE'
Local development environment

  ./dev.sh init     create .dev/.env (dummy values) and local data directories
  ./dev.sh up       start Postgres + Redis in containers (loopback ports only)
  ./dev.sh down     stop and remove the containers
  ./dev.sh api      run Stigar.Api on http://localhost:7071
  ./dev.sh worker   run Stigar.Workers (WORKER_ROLE=schedule by default)
  ./dev.sh seed     load deterministic mock data into the local stores
  ./dev.sh test     run the full .NET test suite

Run `init` and `up` once, then `api` / `worker` in separate terminals.
VS Code users can use the "Local: ..." launch configurations instead.
USAGE
    ;;
esac
