# Peakshunters Hangfire job census — 2026-12-17

Read-only Redis census collected over Tailscale SSH from `m920s`, 22:18:24–22:25:04 UTC. The row-level CSV that accompanied this report was removed after the cleanup it informed was completed and verified (see `2026-12-17-redis-cleanup/README.md`).

## Summary

- Redis 7.4.12. `SCAN {hangfire}:job:*`, COUNT hint 3000; 4,350,098 keys returned over 1,483 pages; 1,450,041 unique job IDs after deduplication.
- States: Enqueued 1,405,502; Succeeded 42,987; Scheduled 1,443; Failed 95; Processing 2; unknown 12.
- Enqueued jobs recorded in job hashes but absent from their recorded queue list: visited paths 642,603; visited areas 476,398; admin-boundary enrichment 218,079; summits 65,340. ScrapeRace 3,069 and explore tiles 13 were present in queue lists at collection time.
- Enqueued, Scheduled, Failed and Processing records sampled/reported with persistent base/state/history keys; Succeeded keys are generally expiring. This is diagnostic, not authority to delete or transition jobs.
- Redis settings captured at scan start: `maxmemory=0`, `maxmemory-policy=noeviction`, AOF enabled, rewrite threshold 100%, minimum rewrite size 64 MiB, `aof_rewrites=0`.
- At scan start/end: Redis used memory approximately 2.09G/2.11G; AOF approximately 1.20/1.22 GB with a 1.15 GB base. These differed from earlier point-in-time measurements and should be treated as separate snapshots.

## Method and limitations

The collector used incremental Redis `SCAN`, not `KEYS`, with duplicate job IDs deduplicated in a temporary SQLite database. It read job state, queue, creation timestamp, job type, key existence/TTL and queue-list membership. Invocation data and arguments were deliberately omitted. Queue lists were read once, while the job scan and metadata reads took several minutes. Redis `SCAN` is not a snapshot: jobs may be enqueued, processed, transitioned or expire during collection. A missing queue membership is therefore a strong census finding, but this report is not a deletion/recovery allowlist. Verify candidates against a consistent offline copy and Hangfire semantics before any repair.
