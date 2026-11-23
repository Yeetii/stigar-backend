#!/usr/bin/env bash
set -euo pipefail

# Guards the shared-build contract between the deploy workflow and the image
# Dockerfiles. There is no other automated check that a workflow edit keeps the
# prebuilt publish context in sync with the Dockerfiles' target names.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/../.." && pwd)"
WORKFLOW="${ROOT_DIR}/.github/workflows/selfhosted-deploy.yml"
PUBLISH="${ROOT_DIR}/deploy/scripts/publish-images.sh"

status=0
fail() { echo "FAIL: $*" >&2; status=1; }
require() {
    grep -qF -- "$1" "$2" || fail "$3"
}

[[ -x "${PUBLISH}" ]] || fail "publish-images.sh is missing or not executable"

require 'name: stigar-image-context' "${WORKFLOW}" "workflow must use the named prebuilt artifact"
require 'path: image-context/' "${WORKFLOW}" "upload must use path: image-context/"
grep -qE '^[[:space:]]+path: image-context$' "${WORKFLOW}" \
    || fail "download must use path: image-context"
require 'context: image-context/${{ matrix.name }}' "${WORKFLOW}" "image builds must use the per-image prebuilt context"
require 'target: prebuilt' "${WORKFLOW}" "image builds must target the prebuilt stage"
require 'FullyQualifiedName!~Stigar.Core.Tests.Postgres' "${WORKFLOW}" "verify must exclude the PostGIS collection"
require 'FullyQualifiedName~Stigar.Core.Tests.Postgres' "${WORKFLOW}" "db-tests must run the PostGIS collection"
require "needs['db-tests'].result == 'success'" "${WORKFLOW}" "deploy must wait for the PostGIS tests"

guards="$(grep -cF "github.event_name == 'workflow_dispatch' && inputs.image_tag != ''" "${WORKFLOW}" || true)"
[[ "${guards}" -eq 3 ]] || fail "expected 3 workflow_dispatch guards (publish, upload, build), found ${guards}"

# Selective builds: only images whose source changed may be published/built.
require 'dorny/paths-filter' "${WORKFLOW}" "workflow must detect which images changed"
require 'Stigar.Core/**' "${WORKFLOW}" "shared Core changes must mark every image changed"
require "needs.changes.outputs.any == 'true'" "${WORKFLOW}" "publish and build must be gated on detected changes"
require "steps.image.outputs.changed == 'true'" "${WORKFLOW}" "image build must be gated on that image's change state"
require 'docker pull "${IMAGE}:latest"' "${WORKFLOW}" "unchanged images must be retagged, not rebuilt"
require 'docker push "${IMAGE}:${TAG}"' "${WORKFLOW}" "unchanged images must carry the new commit tag"

filter_core="$(sed -n '/filters: |/,/      - name:/p' "${WORKFLOW}" | grep -cF 'Stigar.Core/**' || true)"
[[ "${filter_core}" -eq 3 ]] || fail "all three filters must list Stigar.Core/** (found ${filter_core})"
require 'Stigar.Workers/**' "${WORKFLOW}" "workers filter must target Stigar.Workers/**"
require 'Stigar.Workers.Pmtiles/**' "${WORKFLOW}" "pmtiles filter must target Stigar.Workers.Pmtiles/**"
[[ "$(grep -cF "needs.changes.outputs.any == 'true'" "${WORKFLOW}" || true)" -eq 3 ]] \
    || fail "publish, upload and build must all gate on detected changes"
require "steps.image.outputs.changed != 'true'" "${WORKFLOW}" "retag gate must complement the build gate"
require 'publish-images.sh image-context ${{ needs.changes.outputs.images }}' "${WORKFLOW}" "publish must get the detected image list"
require 'only the images whose source changed' "${ROOT_DIR}/deploy/README.md" "README must document selective rebuilds"

for dockerfile in "${ROOT_DIR}/deploy/docker/plain-host.Dockerfile" \
                  "${ROOT_DIR}/Stigar.Workers.Pmtiles/Dockerfile"; do
    name="${dockerfile##*/}"
    last_from="$(grep -E '^FROM ' "${dockerfile}" | tail -n1)"
    [[ "${last_from}" == *' AS final' ]] \
        || fail "${name}: last stage must be final so local source builds stay the default (got: ${last_from})"
    grep -qE '^FROM runtime-base AS prebuilt$' "${dockerfile}" \
        || fail "${name}: prebuilt stage must derive from runtime-base"
    if grep -qE '^FROM build AS prebuilt$' "${dockerfile}"; then
        fail "${name}: prebuilt must not depend on the SDK build stage"
    fi
done

require 'publish Stigar.Api api' "${PUBLISH}" "api must be published"
require 'publish Stigar.Workers workers' "${PUBLISH}" "workers must be published"
require 'publish Stigar.Workers.Pmtiles pmtiles' "${PUBLISH}" "pmtiles must be published"
require 'OUTPUT_DIR}/workers/peaks.json' "${PUBLISH}" "workers publish context must include peaks.json"
require 'images=(api workers pmtiles)' "${PUBLISH}" "publish script must default to all three images"
require 'case "${name}" in' "${PUBLISH}" "publish script must publish only the requested images"

if [[ "${status}" -eq 0 ]]; then
    echo "Build pipeline OK: only changed images are published and built; shared changes rebuild all; unchanged images are retagged; PostGIS tests gate separately; local source builds remain the default."
fi
exit "${status}"
