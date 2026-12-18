# Peakshunters Redis cleanup: stranded Hangfire jobs — 2026-12-17

Authorized by the owner after the read-only census. Executed over Tailscale SSH as `erik` on `m920s`. All times UTC.

## Outcome

| Measure | Before (23:18:55) | After (23:42:22) |
| --- | --- | --- |
| Redis keys | 4,455,899 | 248,773 |
| Redis used memory | 2.32 GB | 0.55 GB |
| Append-only file | 1.29 GB | 1.57 GB |
| Host memory available | 1,829 MiB | 2,100 MiB |
| Host swap free | 2,074 MiB | 2,424 MiB |

- **Deleted:** 1,402,420 stranded jobs, three keys each. Visited paths 642,603; visited areas 476,398; admin-boundary enrichment 218,079; summits 65,340.
- **Run:** 5,801 batches over 23 min 27 s. No memory guard tripped. Redis kept taking its periodic snapshots (5 before the run, 26 after).
- **Workers:** no fatal error logged by the schedule or heavy worker from the start of the run through verification.

## Why these records were safe to remove

- Each was marked `Enqueued` but was in no queue list, so no worker could ever fetch it, and its keys had no expiry.
- The records were left behind by the admin queue-wipe endpoint, which deleted queue lists directly (owner confirmed using it on hundreds of thousands of duplicate jobs). That endpoint now refuses with `409` (commit `d6c998d`, not yet deployed).
- The work is re-created automatically: `QueueActivityJobs.PollAndQueueAsync` and `OsmFeaturesChangeTrigger` re-enqueue anything whose stage epoch is behind. All four queues were empty before and after the run.

## What was run

`cleanup.py` (in this folder) evaluated every one of the 1,450,040 job ids from the census. Each candidate was checked and removed inside one atomic Lua script, so a job that had become live would have been skipped:

1. job key exists, and its `State` is `Enqueued`;
2. its `Queue` is one of the four allowed queues;
3. it is not in that queue's list or fetched list, and not in the retries, processing, succeeded or failed indexes.

Only then were `job`, `job:state` and `job:history` deleted. A dry run with the same script (no delete) matched 1,402,420. The live run had a ceiling of 1,407,420 deletions, ran at a quarter speed while a background save was in progress, and would have paused below 600 MiB available memory or on memory stalls, and stopped below 350 MiB or 250 MiB free swap.

## Verification

- **Second pass after the run (23:42:56–23:44:17):** 0 jobs still match the rule; 1,402,420 census ids are gone; 47,620 other census jobs still exist (scheduled, failed, processing, succeeded).
- **Cross-check against the census:** the set of deleted ids equals the census's stranded set exactly, with no extra deletions and no leftovers (`delete-matched-ids.txt.gz`).
- **Remaining keyspace (248,797 keys):** about 143,000 job keys for 47,808 real jobs; 98,592 Hangfire console keys, most of which expire with their jobs; 6,345 geocoding cache keys; 326 audit entries; 65 statistics keys; 30 index, queue, lock and server keys.
- **Not guarded, and why it did not matter:** Hangfire's schedule index is named `schedule`, not the name in the guard list. It held one member, and scheduled jobs were excluded by the `Enqueued` state check regardless.

## Expectation to be aware of

Redis's used memory fell by 1.77 GB, but its resident size did not: it is now 1.63 GiB resident with a fragmentation ratio of 3.18 (allocator active 2.09 GB, allocated 0.55 GB). After a deletion this large the surviving keys are scattered through the same allocator pages, so the memory stays with Redis until the heap is compacted. The host gained only about 270 MiB of available memory. A restart or Redis active defragmentation is needed to return about 1 GB (an estimate based on the 0.55 GB now allocated).

## Host events during this work

- **22:07–22:08:** the owner ran `sudo apt upgrade`, which upgraded `docker-ce`, `containerd.io` and Tailscale and restarted the Docker daemon. All containers restarted and the workers crash-looped on the `LOADING` bug again until Redis finished loading.
- **About 22:55:** the host hard-reset. The journal ends at 22:54:13 with no shutdown sequence and journald reports an unclean shutdown. No cause is logged. Nothing was running from this session at the time; the last command was the read-only dry run, which ended at 22:52:05. This is the second unexplained reset of the day after the 19:09 one, which booted with the clock at 2017-01-01.

## Not done

- No compaction of the Redis heap, no append-only file rewrite, no restart, no configuration change.
- No deployment. The worker-startup fix (`d6c998d`) is on `fix/hangfire-redis-recovery`.
- Hardware investigation of the two resets.

The dry-run and pre-deletion inventory outputs were lost with the RAM-backed `/tmp` in the 22:55 reset; their counts are recorded above. On Dec 18 the follow-up compaction was applied: `BGREWRITEAOF` shrank the AOF to 266 MB (the old base still contained the deleted dataset and had rebuilt the 2 GB peak on restart), and active defragmentation brought resident memory from 2.0 GB to 840 MB with no worker errors.

## Files

- `README.md`: this report.
- `cleanup.py`: the script that was run (inventory, dry run, guarded delete, verify).
- `delete.json`, `verify.json`: live-run and post-run results.

Removed as not needed later: the full deleted-id list and post-run key inventory (27 MB and 3.9 MB; the deleted set equals the census stranded set exactly), the run log (superseded by `delete.json`), and the 40 MB census CSV (the deleted data is gone; see `../hangfire-job-census-2026-12-17.md`).
