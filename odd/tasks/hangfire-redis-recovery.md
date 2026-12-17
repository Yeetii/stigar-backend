# Hangfire Redis recovery
Branch: `fix/hangfire-redis-recovery` | Delivery: ask-on-risk | Runner: `dotnet test` | Forecast: approximately 250 authored lines.

## Specs

S1. Prevent future stranded jobs: “fix the queue-wipe path so it cannot strand more jobs.” Preserve live jobs and keep existing authorization. Verify the endpoint does not drop the Redis queue list.
S2. Tolerate Redis reload on startup: “make worker startup wait and retry with backoff when Redis is loading.” Replay idempotent recurring registration only on transient failures and respect host cancellation.
S3. “Verify the stranded-job pattern against a consistent offline copy before proposing any cleanup.” Use an existing verified copy; do not create a production snapshot or trigger a rewrite without separate approval.

## Tasks

- T1 (S1) | inline, one guarded endpoint | complete | uncommitted
- T2 (S2) | inline, one shared retry behavior | complete | uncommitted
- T3 (S3) | inline read-only | waiting for verified offline evidence | no commit

## Log

L1: “Yes get on it”
L2: Incident constraint remains: “Do not delete Redis keys, enable eviction, restart services, or modify production configuration without first establishing the cause and explaining the proposed change. Preserve durable Hangfire job state.” No production mutation or deployment is in scope.
L3: 2026-12-17 - Disabled the destructive queue-list deletion endpoint with 409 Conflict; added tests and API documentation. Added HangfireStartupRetry with exponential backoff for Redis LOADING and applied it to worker polling, native recurring, and PMTiles recurring registration. No production deployment or Redis mutation performed.
L4: Verification: targeted registration/wipe tests 8/8, PMTiles targeted tests 4/4, non-Postgres solution tests 785/785. Postgres tests not rerun in this turn; prior environment lacked Docker.
