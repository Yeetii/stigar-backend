#!/usr/bin/env bash
# Runtime regression probes for selective container builds (S1, S2).
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/../.." && pwd)"
PUBLISH="${ROOT_DIR}/deploy/scripts/publish-images.sh"
WORKFLOW="${ROOT_DIR}/.github/workflows/selfhosted-deploy.yml"
WORK="$(mktemp -d)"; trap 'rm -rf "${WORK}"' EXIT
status=0; fail(){ echo "FAIL: $*" >&2; status=1; }

mkdir -p "${WORK}/bin"
cat > "${WORK}/bin/dotnet" <<'EOS2'
#!/usr/bin/env bash
echo "dotnet $*" >> "${STUB_LOG}"
out=""; prev=""
for a in "$@"; do [[ "${prev}" == "--output" ]] && out="$a"; prev="$a"; done
if [[ -n "${out}" ]]; then mkdir -p "${out}"; printf stub > "${out}/app.dll"; fi
exit 0
EOS2
chmod +x "${WORK}/bin/dotnet"
export PATH="${WORK}/bin:${PATH}" STUB_LOG="${WORK}/dotnet.log"
projects(){ grep -oE 'Stigar[A-Za-z.]+\.csproj' "${STUB_LOG}" | sort -u | tr '\n' ' '; }
: > "${STUB_LOG}"; "${PUBLISH}" "${WORK}/all" >/dev/null
[[ "$(projects)" == "Stigar.Api.csproj Stigar.Workers.Pmtiles.csproj Stigar.Workers.csproj " ]] || fail "default must publish all three"
[[ -f "${WORK}/all/workers/peaks.json" ]] || fail "workers context missing peaks.json"
: > "${STUB_LOG}"; "${PUBLISH}" "${WORK}/two" api workers >/dev/null
[[ "$(projects)" == "Stigar.Api.csproj Stigar.Workers.csproj " ]] || fail "api workers must publish only those two"
[[ ! -e "${WORK}/two/pmtiles" ]] || fail "api workers must not create pmtiles context"
: > "${STUB_LOG}"; "${PUBLISH}" "${WORK}/pm" pmtiles >/dev/null
[[ "$(projects)" == "Stigar.Workers.Pmtiles.csproj " ]] || fail "pmtiles must publish only pmtiles"
set +e; err="$("${PUBLISH}" "${WORK}/bad" bogus 2>&1)"; rc=$?; set -e
[[ "${rc}" -eq 2 && "${err}" == "Unknown image: bogus" ]] || fail "unknown image must exit 2 with exact text (got ${rc}: ${err})"

F_API=""; F_WORKERS=""; F_PMTILES=""; key=""
re_key="^[[:space:]]{12}(api|workers|pmtiles):[[:space:]]*$"
re_pat="^[[:space:]]*-[[:space:]]+'([^']+)'[[:space:]]*$"
while IFS= read -r line; do
  if [[ "${line}" =~ $re_key ]]; then key="${BASH_REMATCH[1]}"; continue; fi
  if [[ "${line}" =~ $re_pat ]]; then
    found="${BASH_REMATCH[1]}"
    case "${key}" in api) F_API+=" ${found}" ;; workers) F_WORKERS+=" ${found}" ;; pmtiles) F_PMTILES+=" ${found}" ;; esac
  fi
done < <(sed -n '/filters: |/,/      - name:/p' "${WORKFLOW}")
selects(){
  local path="$1" img pats pat pre out=""
  for img in api workers pmtiles; do
    case "${img}" in api) pats="${F_API}" ;; workers) pats="${F_WORKERS}" ;; pmtiles) pats="${F_PMTILES}" ;; esac
    set -f
    for pat in ${pats}; do
      if [[ "${pat}" == */'**' ]]; then pre="${pat%'/**'}"
        if [[ "${path}" == "${pre}" || "${path}" == "${pre}/"* ]]; then out+=" ${img}"; break; fi
      elif [[ "${path}" == "${pat}" ]]; then out+=" ${img}"; break; fi
    done
    set +f
  done
  printf '%s' "${out# }"
}
check(){ local p="$1" e="$2" a; a="$(selects "${p}")"; [[ "${a}" == "${e}" ]] || fail "${p}: expected '${e}', got '${a}'"; }
check 'Stigar.Api/Foo.cs' 'api'
check 'Stigar.Workers/Foo.cs' 'workers'
check 'Stigar.Workers.Pmtiles/Foo.cs' 'pmtiles'
check 'Stigar.Core/Foo.cs' 'api workers pmtiles'
check 'Directory.Build.props' 'api workers pmtiles'
check 'deploy/scripts/deploy.sh' 'api workers pmtiles'
check '.github/workflows/selfhosted-deploy.yml' 'api workers pmtiles'

[[ "${status}" -eq 0 ]] && echo "Selective builds OK: per-project publish/path selection, unknown-image rejection, shared-input fan-out."
exit "${status}"
