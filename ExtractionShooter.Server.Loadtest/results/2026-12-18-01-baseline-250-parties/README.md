# Baseline: 250 parties, local

First pass, before any queue worker improvements. Run on 2026-12-18.

## Setup

- Commit `af94235` plus uncommitted changes: tolerance ±350 up to 10s, ±700 up to 20s, unrestricted after;
  ticket score is the party's average loadout score.
- Queue worker: 1s tick, batch of 50, one candidate query per ticket.
- Api and GameHost: Debug builds (`dotnet run`), on the host. Postgres, ElasticMQ and k6 in Docker.
- Machine: 8 cores, 16 GB (Docker capped at 8 GB).
- Command:
  `docker compose run --rm --build -e PARTIES=250 -e RAMP=3m -e HOLD=10m -e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)" loadtest`
- Peak load: 250 parties ≈ 475 players, about 130 requests/s.

## Results

Time in queue (`matchmaking_wait`, 5,162 samples). Polled every 2s, so values are quantized to 2s steps.

| | Result | Target |
|---|---|---|
| p50 | 2.0s | |
| p95 | 4.0s | < 5s ✓ |
| p99 | 18.1s | < 15s ✗ |
| max | 3m 14s | |

Endpoint latency:

| Endpoint | avg | p95 | p99 |
|---|---|---|---|
| GET /match/status | 4.2ms | 11.2ms | 17.5ms |
| POST /match | 3.1ms | 5.5ms | 7.8ms |
| POST /stash | 3.1ms | 5.6ms | 9.5ms |
| POST /user | 5.3ms | 9.9ms | 16.0ms |
| GET /inbox | 2.2ms | 7.1ms | 13.6ms |
| GET /stash | 1.5ms | 3.3ms | 7.9ms |
| All | 3.7ms | 10.3ms | 16.4ms |

0 failed requests (of 116,136), 0 match timeouts, 0 unexpected conflicts. `POST /inbox/claim` never called.

Resources: Api 26% CPU avg (55% max), 158 MB; GameHost 5% CPU; Postgres 9% CPU; k6 9% CPU. Queue depth: median
8 waiting tickets, max 16; about 210 tickets in a match at peak.

## Notes

- p99 lines up with the 20s unrestricted step: about 1% of parties are too far from the rest to match earlier.
- The 3m 14s outlier is most likely the candidate query returning the lowest-scored tickets, not the closest ones.

## Files

- `k6-summary.txt`: k6's end-of-run output.
- `queue-depth.log`: every ~12s, `queued|matched` ticket counts.
- `resource-usage.log`: `docker stats` per container, then `ps` CPU% and RSS (KB) for the Api and GameHost.
