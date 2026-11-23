Objective: publish and build only the container images whose source changed; shared input changes rebuild all three.
Branch: ci/selective-image-builds. Delivery: one work-unit commit (CI/deploy change reviewed alone).
Test runner: ./deploy/scripts/verify-build-pipeline.sh && ./deploy/scripts/verify-role-coverage.sh && ./deploy/scripts/test-selective-builds.sh

## Specs

S1. User request, verbatim: "only build the containers that have code changes". Scope: `.github/workflows/selfhosted-deploy.yml` and `deploy/scripts/publish-images.sh`. Acceptance: a change confined to one project's source publishes/builds only that image; a change to a shared input (`Stigar.Core/**`, `Directory.Build.props`, `deploy/**`, the workflow itself) rebuilds all three. Because `deploy/scripts/deploy.sh` runs `docker compose pull` with a single `IMAGE_TAG`, unchanged images must still be retagged from `latest` to the new commit SHA without a rebuild.

S2. Preserve the existing manual dispatch contract: `workflow_dispatch` with a non-empty `image_tag` publishes nothing, builds nothing and deploys the existing tag; with an empty `image_tag`, all three images are published and built.

S3. `deploy/scripts/verify-build-pipeline.sh` must stay green and must be extended to pin the selective-build contract so a later workflow edit cannot silently revert to building every image.

S4. `deploy/README.md` GitHub Actions description must state that only changed images are rebuilt.

## Tasks

T1 — S1-S4 — inline — status: done — commit: a3f7c17 — Risk: item 6 (CI/deploy). Added a `changes` job with per-image path filters (shared inputs fan out to all three), selective `publish-images.sh`, gated publish/build, and a `:latest` → `:sha` retag for unchanged images so `docker compose pull` still works. Added durable runtime probes and extended the pipeline verifier.

Risk: item 6 (CI/deploy) — the real GitHub Actions runtime (dorny action, docker build/push, GHCR, tailnet SSH deploy) cannot be exercised locally; mitigated with extracted-step execution, baseline comparisons, contract verifiers and a dedicated regression probe script. A one-off `workflow_dispatch` with a non-empty `image_tag` on GitHub is the recommended end-to-end smoke test.

## Log

L1: only build the containers that have code changes

L2 (2026-11-23): Exploration. Deploy workflow builds three images (api, workers, pmtiles) on every push to main; `Stigar.Core` is a shared ProjectReference of all three; `deploy.sh:39` does `docker compose pull` with one `IMAGE_TAG`, so unchanged images still need a tag for the new SHA. User selected the CI deploy workflow as the target (local tree is clean at main, so no local container had code changes to build).

L3 (2026-11-23): T1 test-first. RED: extended `verify-build-pipeline.sh` with six selective-build guards; seven failed before implementation. GREEN after implementation: pipeline verifier 0, role coverage 0, selective probes 0, `bash -n` clean, Ruby YAML parse clean. Functional probes with a stubbed `dotnet`: no args → all three contexts; `api workers` → exactly those two; `pmtiles` → one; unknown name → exit 2 with exact text; default output byte-for-byte unchanged from baseline. Route: inline (single understood work unit; no writer trigger).

L4 (2026-11-23): Independent verifier (gentle-ai-verify) — verdict met on S1-S4, zero blockers. It ran 7/7 path-filter simulations, executed the extracted workflow `select`/`image` steps for push and both dispatch branches, checked build/retag `if` complementarity, and confirmed baseline 56a12ef fails the durable probe (RED) while the candidate passes (GREEN). Two advisories closed: hardened `images=${images[*]}` to `${images[*]:-}` for bash 3.2 `set -u`, and committed the verifier's durable probe script plus stricter per-filter guards. Verifier scratch removed. Unverified: live GitHub Actions/GHCR/tailnet deploy.

L5 (2026-11-23): Native RDD review — assess reported high_risk / review_due; user granted consent for this candidate; START created lineage `review-da9d5c8bd32385dd` and froze the four lenses. Both attempts to launch the bound reviewer slots returned `opencode_review_transport_relay_refused (reason: provider_failed)` from the client runtime; a target-bound STATUS re-offered the same slots and the retry failed identically. Both subagents nevertheless completed late with **conflicting** review-risk JSON (one `findings: []`, one WARNING `R1-01` about retagging unchanged images from mutable `:latest`). Because no reviewer output was admitted by the bound transport and two disagreeing results exist for one slot, none was captured and nothing was acknowledged; no review authority was burned. Useful advisory from R1-01: the `:latest` → `:sha` retag relies on `concurrency: selfhosted-production` serializing workflow runs, so overlapping CI runs cannot move `:latest` mid-retag; an out-of-band manual push to `:latest` is not covered. Native review remains unresolved — needs a working reviewer transport or an explicit user decision to close without it. The tier verifier's independent verification is complete and unaffected.
