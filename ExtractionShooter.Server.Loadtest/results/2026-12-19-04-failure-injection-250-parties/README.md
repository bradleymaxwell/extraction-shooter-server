# Failure injection: 250 parties, local

Part of the final local gate before cloud testing. Run on 2026-12-19.

## Setup

- Same build as the soak (`2026-12-19-02`): Release Api and GameHost, on the host; Postgres, ElasticMQ and k6 in
  Docker. Per-match publish logs (Debug) were on for the duplicate checks.
- Command: `docker compose run --rm --build -e PARTIES=250 -e RAMP=1m -e HOLD=12m -e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)" loadtest`
- What was injected (`events.log`; times are from k6 start):

| When | What |
|---|---|
| +3m | `docker compose stop elasticmq`, restarted 30s later |
| +6m | `kill -9` the GameHost, restarted 10s later |
| +8m | Second Api started on port 5012, running alongside the first to the end |

- A first attempt was thrown away: the Mac went into idle sleep partway through. This run was kept awake with
  `caffeinate`.

## Results

All k6 thresholds passed: 0 failed requests (of 117,001), 0 match timeouts, 0 unexpected conflicts.

| Check | Result |
|---|---|
| Duplicate matches | None: 933 published, 933 started, no ticket in two matches, no match started twice |
| ElasticMQ outage | 1,787 publish attempts failed over the 30s. Every affected match's tickets went back in the queue, and within ~5s of ElasticMQ returning, the 244 queued tickets were matched. No message lost. |
| GameHost killed | 44 running matches (241 players) lost with it. The stale-ticket cleanup freed them ~2 min after their matches started (131 + 110 tickets, one batch from each Api), and they queued again. `match_cycle` p95 2m 0s comes from this. |
| Two Api instances | Both took the lock in turn (536 and 176 ticks that made matches). No duplicates. Both ran the stale cleanup; harmless. |
| Errors | Only the expected ones: SQS connection refused/reset in the Api during the outage, and 6 receive errors in the GameHost. |

Server-side queue time (`server-waits.csv`): p50 0.36s, p95 18s, p99 38s, max 218s. The tail here is the outage
itself (every party queued during it waited ≥ 30s), plus the known high-score tail.

## Notes

- **Wave effect after the outage.** When ElasticMQ came back, all 250 parties were matched in the same tick, so from
  then on they finished and requeued in waves: queue depth swings between ~2 and ~18. Parties queueing between
  waves found few others to match with, which is behind the ~103s waits of some low-score tickets. A real player
  base wouldn't line up like this.
- **A GameHost crash loses its matches until the stale cleanup runs.** The GameHost deletes the SQS message as soon
  as a simulation starts, so a crash can't be retried from the queue. Recovery relies on the 2-minute stale cleanup,
  as designed.
- **Log volume during an SQS outage.** `SqsService` logs one error, with its exception, per failed batch. At 10k
  tickets per tick that's up to ~170 errors per tick, two ticks a second. Worth summarising per tick before going
  to the cloud.

## Files

- `events.log`, `k6-summary.txt`, `server-waits.csv`, `queue-depth.log`, `resource-usage.log` (has both Api and both
  GameHost processes).
