# In-memory matching: 500 parties, local

First run after the queue worker rework. Run on 2026-12-19.

## Setup

- Commit `af94235` plus uncommitted changes. The difference from the baseline is the queue worker:
  - One query loads up to the 10k oldest queued tickets. Matches are built in memory (`MatchService.AssembleMatches`):
    the oldest ticket anchors each match and takes the unmatched tickets closest to it by score, as long as every
    ticket accepts the spread.
  - All matched tickets are marked in one transaction. Messages go out with `SendMessageBatch`. The tickets of any
    match SQS rejects are put back before the commit.
  - 0.5s tick (baseline: 1s).
- Tolerance is unchanged: ±350 up to 10s, ±700 up to 20s, any spread after that. Ticket score is the party's
  average loadout score.
- Api and GameHost: Debug builds (`dotnet run`), on the host. Postgres, ElasticMQ and k6 in Docker.
- Machine: 8 cores, 16 GB (Docker capped at 8 GB).
- Command:
  `docker compose run --rm --build -e PARTIES=500 -e RAMP=3m -e HOLD=10m -e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)" loadtest`
- Peak load: 500 parties ≈ 940 players, about 205 requests/s.

## Results

Time in queue, as seen by k6 (`matchmaking_wait`, 10,471 samples; polled every 2s):

| | This run | Baseline (250) | Target |
|---|---|---|---|
| p50 | 2.0s | 2.0s | |
| p95 | 2.0s | 4.0s | < 5s ✓ |
| p99 | 8.0s | 18.1s | < 15s ✓ |
| max | 1m 58s | 3m 14s | |

Time in queue, measured on the server (`matched_at - joined_at`, every ticket, `server-waits.csv`):

| p50 | p90 | p95 | p99 | p99.9 | max |
|---|---|---|---|---|---|
| 0.33s | 0.86s | 1.15s | 6.6s | 41s | 117s |

Tickets that waited over 5s: 129; over 20s: 39; over 60s: 3.

Endpoint latency: all p95 ≤ 12.3ms, overall p99 13.4ms (see `k6-summary.txt`).

Failures:
- 3 match timeouts. All three are parties that queued during the 1m ramp-down: a solo at 1580, a solo at 1430 and a
  duo at 120. That's 4 players in total, so no match was possible. This is an artifact of the ramp-down (the 10-party
  smoke test showed the same), not a ticket lost by the worker.
- 1 failed `POST /user` at 15:37:51: `dial: i/o timeout` from k6 to `host.docker.internal`, near the peak of the
  ramp. The Api logged no error, so it most likely never reached the Api (Docker Desktop networking or the listen
  backlog).

Resources: Api 35% CPU avg (76% max), 265 MB max; GameHost 7% CPU, 136 MB; Postgres 10.5% avg (27% max); k6 11%.
Queue depth: avg 7 waiting tickets, max 17; about 420–450 tickets in a match at peak.

## Notes

- The tail is the high-score parties. The 12 slowest tickets all scored 990–1580, against a median of 180 and a p95
  of 660. After 20s they accept any spread, but the new tickets near them still only accept ±350, so they can only
  match with other tickets that have also waited.
- The rare wait spikes line up with this: the oldest queued ticket reached 105s once (15:37–15:38) and otherwise
  sat around 30–60s.

## Files

- `k6-summary.txt`: k6's end-of-run output.
- `server-waits.csv`: every matched ticket's server-side wait and loadout score.
- `queue-depth.log`: every ~12s, `queued|matched|oldest queued age (s)`.
- `resource-usage.log`: `docker stats` per container, then `ps` CPU% and RSS (KB) for the Api and GameHost.
