# Measurements

This page reports numbers from real runs against a real Redis, not numbers guessed from theory. Every default that claims to be "measured" elsewhere in this documentation links back to a table on this page. You can rerun the whole page yourself. Docker must be running.

```bash
for i in 1 2 3; do dotnet run -c Release --project benchmarks/ResilientRateLimiting.Measurements -- footprint-redis; done
for i in 1 2 3; do dotnet run -c Release --project benchmarks/ResilientRateLimiting.Measurements -- footprint-memory; done
dotnet run -c Release --project benchmarks/ResilientRateLimiting.Measurements -- roundtrip
```

Each command prints a small machine table, then a result table. The tables below are the numbers this page reports.

## Memory per partition

A **partition** (see the glossary at `01-concepts.md#glossary`) is one key that the rate limiter tracks separately — for example, one customer or one API key. Each partition holds its own `ResilientRateLimiter` state: a primary limiter, a local fallback limiter, and a small amount of book-keeping. If that per-partition cost is too high, a service with many active partitions can run out of memory. This is why `StoreHealthOptions.MaxWarmPartitions` exists: above that many live partitions, the library releases warm fallback state early to cap total memory.

Machine used for the runs on this page:

| Field | Value |
|---|---|
| Date | 2026-09-24 |
| OS | Microsoft Windows 10.0.26200 |
| Runtime | .NET 10.0.12 |
| Logical processors | 20 |
| GC | workstation |
| Redis | redis:7-alpine in a local Docker container |

Result (median of three separate process runs, each with 10,000 partitions, one request per partition):

| Primary | Fallback | Partitions | Bytes per partition after creation (median) | Bytes per partition after one request each (median) |
|---|---|---|---|---|
| RedisSlidingWindowRateLimiter | FixedWindowRateLimiter | 10,000 | 1,023 | 1,027 |
| FixedWindowRateLimiter (in memory) | FixedWindowRateLimiter | 10,000 | 936 | 936 |

**Measured**: about 1 KB per partition. So 10,000 warm partitions use about 10 MB — small enough to keep on one process. This is why `MaxWarmPartitions` defaults to 10,000: a service that stays at or below that count never needs to think about this number.

Two things to read honestly into this table. First, the primary limiter here is `RedisSlidingWindowRateLimiter` (or, for the in-memory row, a `FixedWindowRateLimiter` standing in for it) and the fallback is a `FixedWindowRateLimiter`. A fixed-window fallback is the cheap case: it only needs to remember a count and a window start. A sliding-window or token-bucket fallback needs to remember more (a timestamp per recent permit, or a fractional balance), so it costs more per partition. That cost was not measured here. Second, both rows measure the same shape of workload — one request per partition — so this table is about the cost of holding a partition open, not about throughput.

Why a console program instead of BenchmarkDotNet: BenchmarkDotNet's memory diagnoser reports bytes *allocated* per operation, which is not the same as bytes *kept alive* per partition, and xUnit runs test classes in parallel with a runner that allocates on the same process heap, which would pollute a heap-size measurement taken during a test run. A single console process per scenario, with `GC.GetTotalMemory(true)` read before and after building all 10,000 partitions, measures only what is kept alive, undisturbed by a parallel test runner.

## Store round trip

A **round trip** is the time from calling `AcquireAsync` to getting the lease back, including the time spent waiting on the store (Redis). This section measures that time so `StoreHealthOptions.StoreTimeout` can be set from real numbers instead of a guess.

Result (5,000 samples after a 500-call warm-up, single process, same machine as above):

| Call | Samples | p50 ms | p90 ms | p99 ms | p99.9 ms | max ms |
|---|---|---|---|---|---|---|
| Redis PING (network floor) | 5,000 | 0.38 | 0.55 | 1.10 | 3.47 | 6.44 |
| RedisSlidingWindowRateLimiter alone | 5,000 | 0.41 | 0.52 | 0.80 | 3.60 | 5.07 |
| ResilientRateLimiter, default StoreTimeout | 5,000 | 0.42 | 0.54 | 0.87 | 3.13 | 5.08 |

Requests not answered by the store at the default `StoreTimeout` (warm-up included): 0 of 5,500.

**Measured**, with an important caveat: this was measured against Redis in a local Docker container, so there is almost no network between the process and the store — the "Redis PING" row above is close to the practical floor for this setup. A managed Redis in the same cloud region usually adds about 1–3 ms at p50 (not measured here, since it needs a live cloud resource). Across regions — calling a store in a different part of the world — it is tens of milliseconds.

This matters for `StoreTimeout`. The default, 20 ms, is a **starting point**, not a measured production value: it is well above the local p99 measured here (well under 1 ms), but a production deployment sits on different hardware, a different network path, and a different Redis tier. The right way to pick `StoreTimeout` is to measure your own p99 round trip in your production environment and set `StoreTimeout` to about five times that — high enough that ordinary latency spikes do not get treated as a store failure, low enough that a genuinely slow or down store is still noticed quickly.

One more measured number, because a fast timeout is only as accurate as the timer under it. A 20 ms `Task.Delay` does not always come back in 20 ms: on Windows, without raising the OS timer resolution, sleeps and delays are rounded up to the system timer's tick. Folklore quotes 15.6 ms as the tick size, so a 20 ms delay would be expected to complete after one or two ticks — around 16–31 ms. Rather than repeat that number, this was checked directly: a 20-line script (`Task.Delay(TimeSpan.FromMilliseconds(20))`, 200 times, in the session scratchpad, not part of this repository) measured a median of 31.82 ms and a maximum of 35.98 ms on this machine. So the folklore figure is roughly right in shape but the actual median was higher than 15.6 ms alone would suggest. Practically: on Windows, a `StoreTimeout` near the 20 ms default can itself be inflated by 10–15 ms of pure timer rounding, on top of the real network wait — one more reason to measure your own environment (which may well be Linux in production, where timer resolution is finer) rather than trust either the default or this note.

## RedisRateLimiting alone while Redis is unreachable

This section answers one question for `01-concepts.md#which-limiter-should-i-use`: what does a plain `RedisRateLimiting` limiter, with no `ResilientRateLimiting` around it, do when Redis cannot be reached?

Setup (2026-09-24, same machine as above): a small script outside this repository (a .NET 10 file-based app in the session scratchpad), `RedisRateLimiting` 1.2.1, StackExchange.Redis 2.9.11 with its default settings, one `RedisSlidingWindowRateLimiter` (limit 100 per minute), three timed `AcquireAsync(1)` calls per case.

- **Case A, Redis down from the start:** the connection string points at a port where nothing listens, with `abortConnect=false` so the program can start.
- **Case B, Redis stops while in use:** a `redis:7-alpine` container answers three calls normally (6 ms, then 0 ms, 0 ms), then the container is stopped with `docker stop`, and three more calls follow.

| Case | Call | Time until the call ended | Result |
|---|---|---|---|
| A | 1 | 6,013 ms | `StackExchange.Redis.RedisConnectionException` |
| A | 2 | 5,996 ms | `RedisConnectionException` |
| A | 3 | 4,999 ms | `RedisConnectionException` |
| B, after stop | 1 | 5,804 ms | `RedisConnectionException` |
| B, after stop | 2 | 4,989 ms | `RedisConnectionException` |
| B, after stop | 3 | 5,002 ms | `RedisConnectionException` |

The exception message was "The message timed out in the backlog attempting to send because no connection became available (5000ms)". No call returned a lease.

**Measured:** while Redis cannot be reached, every call waits about 5 seconds (the Redis client's default timeout) and then throws. Nothing remembers that Redis is down, so the next call waits again. This is the behaviour `ResilientRateLimiting` replaces with a short store timeout, a circuit breaker and a chosen outage behaviour.

## ResilientRateLimiting while Redis stops

This section answers the question the previous one leads to: with `ResilientRateLimiting` in front of the same kind of Redis limiter, and with the library's default settings, how long does a request wait when Redis stops?

Setup (2026-10-21, the same 20-processor machine as above): a small program outside this repository (a .NET 10 console app in the session scratchpad) that references this repository's `ResilientRateLimiting` project, `RedisRateLimiting` 1.2.1 and StackExchange.Redis 2.9.11 with its default settings.

- One `ResilientRateLimiter`: a `RedisSlidingWindowRateLimiter` (30 per 10 seconds) as the primary, a `FixedWindowRateLimiter` (10 per 10 seconds) as the local fallback, and `new StoreHealthOptions()` unchanged: `StoreTimeout` 20 ms, `FailuresBeforeOpen` 5, `BreakDuration` 5 seconds.
- A `redis:7-alpine` container (Redis 7.4.11) answers three calls. Then the program stops it with `docker stop -t 0` and times twenty more `AcquireAsync(1)` calls.
- Three runs on each operating system, each with a fresh container: Windows 10.0.26300 with .NET 10.0.13, and Ubuntu 24.04 in WSL 2 on the same machine with .NET 10.0.6.

| Operating system | Run | Calls 1, 2 and 3 after the stop | Longest of calls 4 to 20 |
|---|---|---|---|
| Windows | 1 | 29.3 ms, 30.2 ms, 21.1 ms | 0.9 ms |
| Windows | 2 | 34.7 ms, 41.6 ms, 33.8 ms | 1.1 ms |
| Windows | 3 | 38.8 ms, 23.9 ms, 27.5 ms | 0.9 ms |
| Linux (WSL 2) | 1 | 28.1 ms, 21.3 ms, 18.0 ms | 2.0 ms |
| Linux (WSL 2) | 2 | 23.6 ms, 20.7 ms, 22.0 ms | 1.2 ms |
| Linux (WSL 2) | 3 | 23.6 ms, 21.0 ms, 22.0 ms | 0.8 ms |

One more run on each system counted all twenty calls after the stop: every call returned a lease tagged `LocalFallback`, 7 allowed and 13 limited. The local budget of 10 had already counted the 3 calls Redis allowed before the stop, so 7 were left. No call threw.

**Measured:** when Redis stops, only the first three calls wait, for about the store timeout: 18 to 42 ms on Windows and Linux together, 28 ms at most on Linux. Every later call ends in about a millisecond or less. This page does not explain why the waits stop after exactly three calls; the circuit breaker opens only after five failures. Compare the previous section: without the library, every call waits about 5 seconds and then throws.

Why a 20 ms timeout can take 40 ms: the library ends its wait with a timer, and a timer wakes only when the operating system lets it. A bare `Task.Delay(TimeSpan.FromMilliseconds(20))`, 200 times in a row, on the same machine and day:

| Operating system | Median | 95th percentile | Longest |
|---|---|---|---|
| Windows | 28.1 ms | 35.3 ms | 38.6 ms |
| Linux (WSL 2), three runs | 20.6 to 20.7 ms | 30.8 to 30.9 ms | 31.7 to 32.1 ms |

On Linux, two of the three runs also had one delay that ended early (10.7 ms and 11.5 ms); this page does not explain why. The Windows result agrees with the note in [Store round trip](#store-round-trip). So the real wait is close to the `StoreTimeout`, not exactly it: usually longer by part of a timer tick, now and then a little shorter, and the difference is largest on Windows.

What these runs do not show: a Redis that stays reachable but answers slowly (here Redis was stopped), and a Redis in a cloud network.

## RedisRateLimiting and the Retry-After value

This section supports `01-concepts.md#retry-after`: does a healthy Redis limiter give a Retry-After value when it rejects?

Setup (2026-09-25, same machine, a script outside this repository): `RedisRateLimiting` 1.2.1 against a `redis:7-alpine` container. For each of `RedisFixedWindowRateLimiter`, `RedisSlidingWindowRateLimiter` and `RedisTokenBucketRateLimiter` with a limit of 1 and a 30-second window or refill period, two `AcquireAsync(1)` calls; the second is rejected. On the rejected lease, the script lists `MetadataNames` and also asks for each name directly with `TryGetMetadata`, because a lease can answer a name it does not list. Two runs, with Redis emptied between them, gave the same results.

| Limiter | Metadata names listed on the rejected lease | `TryGetMetadata("RATELIMIT_RETRYAFTER")` | Value under the standard `MetadataName.RetryAfter` |
|---|---|---|---|
| `RedisFixedWindowRateLimiter` | `RATELIMIT_LIMIT`, `RATELIMIT_REMAINING`, `RATELIMIT_RETRYAFTER` | an `int`, `30` (whole seconds) | none |
| `RedisSlidingWindowRateLimiter` | `RATELIMIT_LIMIT`, `RATELIMIT_REMAINING` | not found | none |
| `RedisTokenBucketRateLimiter` | `RATELIMIT_LIMIT`, `RATELIMIT_REMAINING` | an `int`, `30` (whole seconds; answered, but not listed) | none |

**Measured:** none of the three gives a value under the standard name. The fixed window and token bucket limiters give a retry value under their own name, `RATELIMIT_RETRYAFTER`. The token bucket answers that name without listing it in `MetadataNames`, so a check that only reads the list does not see it. The sliding window limiter gives no retry value at all. `ResilientRateLimiting` reads only the standard name, so a rejection by a healthy Redis carries no Retry-After from this library.

## Redis keys, their type and their expiry

This section supports [06-production.md](06-production.md#memory-in-redis) and [06-production.md](06-production.md#redis-eviction-and-the-silent-failure): what does `RedisRateLimiting` actually store per partition, and does it set an expiry?

Setup (2026-09-24, same machine, a script outside this repository): `RedisRateLimiting` 1.2.1 against a `redis:7-alpine` container, one `RedisSlidingWindowRateLimiter` and one `RedisFixedWindowRateLimiter`, both `PermitLimit = 5` and `Window = 30 s`, one `AcquireAsync(1)` call on each, then `KEYS *`, `TYPE`, `TTL` and, for the sorted set, `ZCARD` on every key found.

| Limiter | Keys | Redis type | Content after one allowed request | TTL |
|---|---|---|---|---|
| `RedisSlidingWindowRateLimiter` | `rl:sw:{key}` | sorted set | one entry (`ZCARD` = 1) | ~30 s (the window) |
| `RedisSlidingWindowRateLimiter` | `rl:sw:{key}:stats` | hash | `total_successful` = 1 | ~30 s |
| `RedisFixedWindowRateLimiter` | `rl:fw:{key}` | string | the count, as text (`"1"`) | ~30 s |
| `RedisFixedWindowRateLimiter` | `rl:fw:{key}:exp` | string | a stored expiry timestamp | ~30 s |

**Measured:** every key `RedisRateLimiting` writes carries a TTL close to the configured window; none is left to grow old forever. The sliding window keeps one sorted-set entry per allowed request (so its size is bounded by `PermitLimit`, not by how many requests were rejected), plus one small hash for its own bookkeeping. The fixed window keeps a single integer per partition. `{key}` above is the partition key wrapped in literal curly braces, which is a Redis cluster hash tag: it keeps both keys for one partition on the same cluster node.

## What was not measured

- Server GC (`ServerGarbageCollection` was off for every run on this page).
- Linux hosts, apart from the WSL 2 runs in [ResilientRateLimiting while Redis stops](#resilientratelimiting-while-redis-stops).
- A Redis that is slow but still reachable (only a stopped Redis was measured).
- TLS to a cloud-hosted Redis (all runs above used a local, unencrypted connection).
- Sliding-window and token-bucket fallback limiters (the memory table above used a fixed-window fallback only).

Next: `01-concepts.md`, which starts from the basic ideas — rate limiter, permit, lease, partition — that this page assumes.
