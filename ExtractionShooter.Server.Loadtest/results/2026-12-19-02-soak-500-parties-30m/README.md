# Soak: 500 parties for 30 minutes, local

Part of the final local gate before cloud testing. Run on 2026-12-19.

## Setup

- Commit `af94235` plus uncommitted changes: in-memory queue worker (see `2026-12-19-01`), plus per-tick timing logs.
  k6 parties stop queueing once the ramp-down starts.
- Tolerance unchanged: ±350 up to 10s, ±700 up to 20s, any spread after that. The slow-tail fix is **not** in.
- Api and GameHost: **Release** builds (`dotnet run -c Release`), on the host. Postgres, ElasticMQ and k6 in Docker.
- Machine: 8 cores, 16 GB (Docker capped at 8 GB).
- Command:
  `docker compose run --rm --build -e PARTIES=500 -e RAMP=3m -e HOLD=30m -e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)" loadtest`
- About 940 players at peak, 265 requests/s on average, 605k requests in total.

## Results

Time in queue, measured on the server (`server-waits.csv`, 27,077 tickets):

| p50 | p90 | p95 | p99 | p99.9 | max |
|---|---|---|---|---|---|
| 0.32s | 0.83s | 1.06s | 4.5s | 60s | 398s |

k6 `matchmaking_wait`: p95 2.0s, p99 6.0s, max 3m 20s.

| Check | Result |
|---|---|
| p95 < 5s / p99 < 15s | ✓ / ✓ |
| Failed requests | 0 of 604,962 |
| Match timeouts | **6** ✗ (see notes) |
| Unexpected conflicts | **2** ✗: knock-on effects of the timeouts |
| Duplicate matches | 0: 5,296 published, 5,296 started, no ticket in two matches |
| Dead-letter queue | empty |
| Api / GameHost errors | none |
| Queue tick time | p50 4.5ms, p99 17ms, max 275ms (the first, cold, tick) |
| GameHost memory | 60 MB → max 134 MB → 51 MB at the end: no growth |
| Api memory | 135 MB after 45 min (sampler missed the Api process this run, so no history) |
| Postgres CPU | 11% avg, 24% max |

## Notes

- **The slow-tail problem is the only failure, and over a long run it's significant.** All 28 tickets that waited
  over 60s scored ≥ 1000 (median score is ~180). Tickets scoring ≥ 1000 are 0.8% of tickets; their median wait
  was 7.3s, against 0.32s overall. For 117 of the 182 samples (~64% of the run), some ticket had been waiting over
  60s.
- 2 of the 6 timeouts are high-score parties that waited over 5 minutes during the hold. The other 4 are the parties
  still queued when queueing stopped: 4 tickets, 5 players (scores 1840, 1510, 1050, 370), one short of a match.
  Two of those were stuck high-score tickets anyway.
- The 2 unexpected conflicts are k6 following up a timed-out party: it moves on while the party is still queued,
  so its next `POST /match` gets a 409.

## Follow-up

Designers are fine with outlier parties staying queued rather than widening other players' matches, so the long
waits above are accepted. The k6 scenario was changed after this run: `match_timeouts` now only counts parties stuck
*in a match* for over 4 minutes, and time in the queue has no limit. Under the new definition, this run's 6 timeouts
and 2 conflicts wouldn't have happened.

## Files

- `k6-summary.txt`, `server-waits.csv`, `queue-depth.log` (`queued|matched|oldest queued age (s)`), `resource-usage.log`.
