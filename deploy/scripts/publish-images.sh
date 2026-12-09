#!/usr/bin/env bash
set -euo pipefail

# Build the deploy images' publish output ONCE, so the deploy workflow can COPY
# compiled binaries into each runtime image instead of recompiling the same
# projects inside three separate Docker builds. Local `docker compose ... --build`
# is unaffected: it still uses the SDK build stages in the Dockerfiles.
#
# Usage: ./deploy/scripts/publish-images.sh [output-directory] [api|workers|pmtiles ...]
# With no image names, all three are published (the local/default behaviour).

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/../.." && pwd)"
OUTPUT_DIR="${1:-${ROOT_DIR}/image-context}"
shift || true

if (( $# > 0 )); then
    images=("$@")
else
    images=(api workers pmtiles)
fi

rm -rf "${OUTPUT_DIR}"
for name in "${images[@]}"; do
    mkdir -p "${OUTPUT_DIR}/${name}"
done

publish() {
    local project="$1" name="$2"
    echo "==> Publishing ${project} -> ${OUTPUT_DIR}/${name}"
    dotnet publish "${ROOT_DIR}/${project}/${project}.csproj" \
        --configuration Release \
        --output "${OUTPUT_DIR}/${name}"
}

for name in "${images[@]}"; do
    case "${name}" in
        api)
            publish Stigar.Api api
            ;;
        workers)
            publish Stigar.Workers workers
            # The workers image has always carried peaks.json (plain-host.Dockerfile
            # copies it for every role), but its csproj excludes it from publish output.
            cp "${ROOT_DIR}/Stigar.Api/peaks.json" "${OUTPUT_DIR}/workers/peaks.json"
            ;;
        pmtiles)
            publish Stigar.Workers.Pmtiles pmtiles
            ;;
        *)
            echo "Unknown image: ${name}" >&2
            exit 2
            ;;
    esac
done

echo "==> Prebuilt image contexts ready in ${OUTPUT_DIR}"
