#!/usr/bin/env python3
"""Guarded inventory, dry run and deletion of stranded Hangfire job records in Redis.

Modes:
  inventory  SCAN the keyspace and tally key families (read-only)
  dryrun     evaluate the deletion predicate over a list of job ids (read-only)
  delete     delete the three keys of each job that satisfies the predicate (writes)
  verify     same predicate as dryrun, intended after delete

Every candidate is re-checked and (in delete mode) removed inside one atomic Lua
script, so a job that became live after the census is skipped, never deleted.
"""
import collections
import gzip
import itertools
import json
import os
import re
import subprocess
import sys
import time
import traceback

CONTAINER = 'peakshunters-redis-1'
PREFIX = '{hangfire}:'
ALLOWED_QUEUES = [
    'calculatevisitedpathsjobs',
    'calculatevisitedareasjobs',
    'enrichadminboundaryjobs',
    'calculatesummitsjobs',
]
# Hangfire index containers that may reference a job id. Name -> skip reason.
INDEX_MEMBERS = [
    ('scheduled:jobs', 'scheduled'),
    ('retries:jobs', 'retry_jobs'),
    ('retries', 'retry'),
    ('processing', 'processing'),
    ('succeeded', 'succeeded'),
    ('failed', 'failed'),
    ('deleted', 'deleted'),
    ('scheduled', 'scheduled_flat'),
]
JOB_ID = re.compile(r'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
UUID = re.compile(r'[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}')

BATCH = 250
GUARD_EVERY_BATCHES = 2
NORMAL_SLEEP = 0.1
SAVE_SLEEP = 0.25
PAUSE_BELOW_MIB = 600
PAUSE_STALL_PERCENT = 20
ABORT_BELOW_MIB = 350
SWAP_ABORT_BELOW_MIB = 250
MAX_PAUSE_SECONDS = 900

SNAPSHOT_SECTIONS = {
    'keyspace': ['db0'],
    'memory': ['used_memory', 'used_memory_rss', 'used_memory_peak', 'maxmemory', 'mem_fragmentation_ratio'],
    'persistence': [
        'loading', 'aof_enabled', 'aof_current_size', 'aof_base_size', 'aof_rewrites',
        'aof_rewrite_in_progress', 'aof_rewrite_scheduled', 'rdb_bgsave_in_progress',
        'rdb_changes_since_last_save', 'rdb_saves', 'rdb_last_bgsave_status', 'rdb_last_cow_size',
    ],
    'stats': ['total_commands_processed', 'expired_keys', 'evicted_keys', 'latest_fork_usec'],
    'clients': ['connected_clients'],
}
SIZE_COMMAND = {'list': 'LLEN', 'hash': 'HLEN', 'set': 'SCARD', 'zset': 'ZCARD', 'string': 'STRLEN'}


class Abort(Exception):
    pass


class RedisError(str):
    pass


def log(message):
    print(time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()), message, file=sys.stderr, flush=True)


def parse(line):
    if line.startswith('error:'):
        return RedisError(line[len('error:'):].strip().strip('"').strip())
    try:
        return json.loads(line)
    except ValueError:
        # redis-cli --json still prints bare integers as plain text.
        return line.rstrip('\r\n')


def scalar(reply):
    return reply[-1] if isinstance(reply, list) and reply else reply


class Redis:
    def __init__(self):
        self.process = subprocess.Popen(
            ['docker', 'exec', '-i', CONTAINER, 'redis-cli', '--json'],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, bufsize=1)

    def command(self, command):
        self.process.stdin.write(command + '\n')
        self.process.stdin.flush()
        line = self.process.stdout.readline()
        if not line:
            raise Abort('redis-cli closed the connection while running ' + command[:60])
        return parse(line)

    def pipeline(self, commands):
        self.process.stdin.write('\n'.join(commands) + '\n')
        self.process.stdin.flush()
        replies = []
        for command in commands:
            line = self.process.stdout.readline()
            if not line:
                raise Abort('redis-cli closed the connection during a batch that started with ' + command[:60])
            replies.append(parse(line))
        return replies

    def info(self, section):
        # INFO is printed as raw multi-line text even in --json mode, so it gets its own call.
        output = subprocess.check_output(
            ['docker', 'exec', CONTAINER, 'redis-cli', '--raw', 'INFO', section], text=True)
        result = {}
        for line in output.splitlines():
            if line and not line.startswith('#') and ':' in line:
                key, value = line.split(':', 1)
                result[key] = value
        return result


def meminfo():
    result = {}
    with open('/proc/meminfo') as handle:
        for line in handle:
            key, value = line.split(':', 1)
            result[key] = int(value.split()[0])
    return result


def memory_stall_percent():
    """Recent share of time some task was stalled on memory (PSI), or 0 when unavailable."""
    try:
        with open('/proc/pressure/memory') as handle:
            for line in handle:
                if line.startswith('some '):
                    for field in line.split():
                        if field.startswith('avg10='):
                            return float(field[len('avg10='):])
    except (OSError, ValueError):
        pass
    return 0.0


def snapshot(redis):
    result = {'utc': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}
    for section, keys in SNAPSHOT_SECTIONS.items():
        info = redis.info(section)
        for key in keys:
            if key in info:
                result[key] = info[key]
    memory = meminfo()
    result['host_mem_available_mib'] = memory['MemAvailable'] // 1024
    result['host_swap_free_mib'] = memory['SwapFree'] // 1024
    result['host_memory_stall_percent'] = memory_stall_percent()
    return result


def family(key):
    if key.startswith(PREFIX + 'job:'):
        return 'job:' + UUID.sub('<uuid>', key[len(PREFIX) + 4:])
    rest = UUID.sub('<uuid>', key[len(PREFIX):])
    return 'other:' + re.sub(r'\d+', '<n>', rest)


def inventory(redis):
    before = snapshot(redis)
    families = collections.Counter()
    samples = collections.defaultdict(list)
    cursor, pages, returned = '0', 0, 0
    started = time.time()
    while True:
        reply = redis.command('SCAN %s COUNT 3000' % cursor)
        if not (isinstance(reply, list) and len(reply) == 2 and isinstance(reply[1], list)):
            raise Abort('unexpected SCAN reply: ' + repr(reply)[:200])
        cursor, keys = str(reply[0]), reply[1]
        pages += 1
        returned += len(keys)
        for key in keys:
            name = family(key)
            families[name] += 1
            if name.startswith('other:') and len(samples[name]) < 2:
                samples[name].append(key)
        if pages % 200 == 0:
            log('inventory pages=%d keys=%d' % (pages, returned))
        if cursor == '0':
            break
    non_job = {}
    for name, count in families.most_common():
        if not name.startswith('other:') or not samples[name]:
            continue
        key = samples[name][0]
        kind = scalar(redis.command('TYPE ' + key))
        entry = {'count': count, 'type': kind, 'sample': key[:140]}
        if kind in SIZE_COMMAND:
            entry['sample_size'] = scalar(redis.command('%s %s' % (SIZE_COMMAND[kind], key)))
        entry['sample_pttl_ms'] = scalar(redis.command('PTTL ' + key))
        non_job[name] = entry
    elapsed = time.time() - started
    log('inventory finished pages=%d keys=%d in %.0fs' % (pages, returned, elapsed))
    return {
        'before': before,
        'scan': {'pages': pages, 'keys_returned_including_repeats': returned, 'elapsed_seconds': round(elapsed)},
        'job_key_families': {name: count for name, count in families.items() if name.startswith('job:')},
        'non_job_key_families': non_job,
        'after': snapshot(redis),
    }


def index_checks(redis):
    """One Lua guard line per existing index container that could reference a job."""
    lines = []
    for name, reason in INDEX_MEMBERS:
        key = PREFIX + name
        kind = scalar(redis.command('TYPE ' + key))
        if kind == 'none':
            continue
        if kind == 'list':
            test = "redis.call('LPOS', '%s', id)" % key
        elif kind == 'zset':
            test = "redis.call('ZSCORE', '%s', id)" % key
        elif kind == 'set':
            test = "redis.call('SISMEMBER', '%s', id) == 1" % key
        elif kind == 'hash':
            test = "redis.call('HEXISTS', '%s', id) == 1" % key
        else:
            raise Abort('index %s has unexpected type %s' % (name, kind))
        lines.append("if %s then return {0, '%s'} end" % (test, reason))
        log('guarding index %s (%s)' % (key, kind))
    return lines


def build_script(redis, delete):
    lines = [
        "local job = KEYS[1]",
        "local id = ARGV[1]",
        "local prefix = ARGV[2]",
        "if redis.call('EXISTS', job) == 0 then return {0, 'missing'} end",
        "if redis.call('HGET', job, 'State') ~= 'Enqueued' then return {0, 'state'} end",
        "local q = redis.call('HGET', job, 'Queue')",
        "local allowed = false",
        "for i = 3, #ARGV do if ARGV[i] == q then allowed = true end end",
        "if not allowed then return {0, 'queue'} end",
        "local list = prefix .. 'queue:' .. q",
        "if redis.call('EXISTS', list) == 1 and redis.call('LPOS', list, id) then return {0, 'queued'} end",
        "if redis.call('EXISTS', list .. ':fetched') == 1 and redis.call('LPOS', list .. ':fetched', id) then return {0, 'fetched'} end",
    ]
    lines += index_checks(redis)
    if delete:
        lines.append("redis.call('DEL', job, job .. ':state', job .. ':history')")
    lines.append("return {1, q}")
    return ' '.join(lines)


def load_ids(path):
    opener = gzip.open if path.endswith('.gz') else open
    with opener(path, 'rt') as handle:
        for line in handle:
            job_id = line.strip()
            if JOB_ID.match(job_id):
                yield job_id


def load_script(redis, script):
    sha = redis.command('SCRIPT LOAD "' + script + '"')
    if not isinstance(sha, str) or not re.fullmatch(r'[0-9a-f]{40}', sha):
        raise Abort('unexpected SCRIPT LOAD reply: ' + repr(sha)[:200])
    return sha


def safety_state(redis, pause):
    persistence = redis.info('persistence')
    if persistence.get('loading') == '1':
        raise Abort('Redis is loading its dataset; stopping so the run can be resumed after it is ready')
    if persistence.get('aof_rewrite_in_progress') == '1' or persistence.get('rdb_bgsave_in_progress') == '1':
        return 'save_running'
    memory = meminfo()
    available, swap_free = memory['MemAvailable'] // 1024, memory['SwapFree'] // 1024
    if available < ABORT_BELOW_MIB or swap_free < SWAP_ABORT_BELOW_MIB:
        raise Abort('host memory guard tripped: MemAvailable=%dMiB SwapFree=%dMiB' % (available, swap_free))
    if available < PAUSE_BELOW_MIB or memory_stall_percent() > PAUSE_STALL_PERCENT:
        waited = 0
        while True:
            stall = memory_stall_percent()
            if available >= PAUSE_BELOW_MIB and stall <= PAUSE_STALL_PERCENT:
                break
            if waited >= MAX_PAUSE_SECONDS:
                raise Abort('host memory stayed constrained for %ds: MemAvailable=%dMiB stall=%.0f%%' % (waited, available, stall))
            log('pausing: MemAvailable=%dMiB stall=%.0f%%' % (available, stall))
            time.sleep(5)
            waited += 5
            memory = meminfo()
            available, swap_free = memory['MemAvailable'] // 1024, memory['SwapFree'] // 1024
            if available < ABORT_BELOW_MIB or swap_free < SWAP_ABORT_BELOW_MIB:
                raise Abort('host memory guard tripped: MemAvailable=%dMiB SwapFree=%dMiB' % (available, swap_free))
        pause['memory'] += waited
    return 'ok'


def evaluate(redis, mode, ids_path, out_dir, max_delete):
    delete = mode == 'delete'
    script = build_script(redis, delete)
    sha = load_script(redis, script)
    args = ' '.join([PREFIX] + ALLOWED_QUEUES)
    reasons = collections.Counter()
    matched_by_queue = collections.Counter()
    other_queues = collections.Counter()
    examples = collections.defaultdict(list)
    pause = collections.Counter()
    state = 'ok'
    processed = batches = 0
    started = time.time()
    before = snapshot(redis)
    log('mode=%s batches of %d, allowed queues=%s' % (mode, BATCH, ','.join(ALLOWED_QUEUES)))

    def handle(reply, job_id):
        decision, detail = reply
        reasons[detail] += 1
        if decision == 1:
            matched_by_queue[detail] += 1
            return True
        if detail == 'queue':
            other_queues[scalar(redis.command('HGET %sjob:%s Queue' % (PREFIX, job_id)))] += 1
        if len(examples[detail]) < 3:
            examples[detail].append(job_id)
        return False

    deleted_log = gzip.open(os.path.join(out_dir, mode + '-matched-ids.txt.gz'), 'wt') if delete else None
    try:
        if deleted_log:
            deleted_log.write('# job ids whose three keys were deleted (mode=delete)\n')
        ids = load_ids(ids_path)
        while True:
            batch = list(itertools.islice(ids, BATCH))
            if not batch:
                break
            batches += 1
            if delete and batches % GUARD_EVERY_BATCHES == 1:
                state = safety_state(redis, pause)
            pending = batch
            for attempt in (0, 1):
                replies = redis.pipeline([
                    'EVALSHA %s 1 %sjob:%s %s %s' % (sha, PREFIX, job_id, job_id, args) for job_id in pending])
                retry = []
                for job_id, reply in zip(pending, replies):
                    if isinstance(reply, list) and len(reply) == 2 and reply[0] in (0, 1) and isinstance(reply[1], str):
                        if handle(reply, job_id) and deleted_log:
                            deleted_log.write(job_id + '\n')
                    elif isinstance(reply, RedisError) and reply.startswith('NOSCRIPT') and attempt == 0:
                        retry.append(job_id)
                    else:
                        raise Abort(('unexpected reply for job %s: %r' % (job_id, reply))[:300])
                if not retry:
                    break
                log('script cache was flushed (NOSCRIPT); reloading and retrying %d jobs' % len(retry))
                sha = load_script(redis, script)
                pending = retry
            processed += len(batch)
            if delete and max_delete is not None and sum(matched_by_queue.values()) > max_delete:
                raise Abort('deleted more than the approved ceiling of %d jobs' % max_delete)
            if processed % 25000 < len(batch):
                log('mode=%s processed=%d matched=%d elapsed=%.0fs state=%s' % (
                    mode, processed, sum(matched_by_queue.values()), time.time() - started, state))
            if delete:
                time.sleep(SAVE_SLEEP if state == 'save_running' else NORMAL_SLEEP)
        if deleted_log:
            deleted_log.close()
    except BaseException as error:
        if deleted_log and not deleted_log.closed:
            deleted_log.close()
        failure = type(error).__name__ + ': ' + str(error)
        log('STOPPED in mode=%s after %r' % (mode, failure))
        partial = {'failure': failure, 'processed': processed, 'reasons': dict(reasons),
                   'matched_by_queue': dict(matched_by_queue), 'elapsed_seconds': round(time.time() - started),
                   'before': before, 'at_stop': snapshot(redis)}
        with open(os.path.join(out_dir, mode + '-partial.json'), 'w') as handle:
            json.dump(partial, handle, indent=1, sort_keys=True)
        if isinstance(error, Abort):
            sys.exit(2)
        raise

    matched = sum(matched_by_queue.values())
    result = {
        'mode': mode,
        'delete': delete,
        'allowed_queues': ALLOWED_QUEUES,
        'processed': processed,
        'batches': batches,
        'matched': matched,
        'matched_by_queue': dict(matched_by_queue),
        'skipped_by_reason': {reason: count for reason, count in reasons.items() if reason not in ALLOWED_QUEUES},
        'skipped_other_queues': dict(other_queues),
        'examples_by_reason': {reason: ids for reason, ids in examples.items()},
        'pause_seconds': dict(pause),
        'elapsed_seconds': round(time.time() - started),
        'before': before,
        'after': snapshot(redis),
    }
    log('mode=%s finished processed=%d matched=%d in %.0fs' % (mode, processed, matched, result['elapsed_seconds']))
    return result


def main():
    if len(sys.argv) < 3:
        raise SystemExit(__doc__)
    mode, out_dir = sys.argv[1], sys.argv[2]
    ids_path = sys.argv[3] if len(sys.argv) > 3 else None
    max_delete = int(sys.argv[4]) if len(sys.argv) > 4 else None
    if mode not in ('inventory', 'dryrun', 'delete', 'verify'):
        raise SystemExit('unknown mode: ' + mode)
    if mode != 'inventory' and not ids_path:
        raise SystemExit('an ids file is required for mode ' + mode)
    os.makedirs(out_dir, exist_ok=True)
    lock = os.path.join(out_dir, 'run.lock')
    try:
        os.mkdir(lock)
    except FileExistsError:
        raise SystemExit('another run is active: ' + lock)
    with open(os.path.join(lock, 'pid'), 'w') as handle:
        handle.write(str(os.getpid()))
    try:
        redis = Redis()
        if mode == 'inventory':
            result = inventory(redis)
        else:
            result = evaluate(redis, mode, ids_path, out_dir, max_delete)
        json.dump(result, sys.stdout, indent=1, sort_keys=True)
        sys.stdout.flush()
    except SystemExit:
        raise
    except BaseException:
        traceback.print_exc()
        sys.exit(1)
    finally:
        os.remove(os.path.join(lock, 'pid'))
        os.rmdir(lock)


if __name__ == '__main__':
    main()
