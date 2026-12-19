# Scale: 1,000 and 1,500 parties, local

Part of the final local gate before cloud testing. Run on 2026-12-19. The aim was to find which component breaks
first.

## Setup

- Same build as the soak (`2026-12-19-02`): Release Api and GameHost, on the host; Postgres, ElasticMQ and k6 in
  Docker. Fresh Api and GameHost for each run. Kept awake with `caffeinate`.
- Command, with `PARTIES` 1000 then 1500:
  `docker compose run --rm --build -e PARTIES=<n> -e RAMP=2m -e HOLD=5m -e K6_SUMMARY_TREND_STATS="avg,min,med,max,p(90),p(95),p(99)" loadtest`
- The k6 summaries here have the per-second progress lines removed.

## Results

| | 1,000 parties (~1,900 players) | 1,500 parties (~2,800 players) |
|---|---|---|
| Requests/s (avg over run) | 418 | 497 |
| Failed requests | 0 | 4 (`POST /user`: `dial: i/o timeout`) |
| All endpoints p95 / p99 | 2.9ms / 7.4ms | 2.9ms / 7.2ms |
| Server-side wait p50 / p95 / p99 | 0.30s / 0.85s / 2.7s | 0.28s / 0.72s / 1.8s |
| Waits > 20s / > 60s / max | 14 / 1 / 86s | 20 / 4 / 119s |
| Queue tick p50 / p99 / max | 4.0ms / 9.1ms / 118ms | 4.4ms / 10.5ms / 112ms |
| Max queued tickets / in a match | 24 / 891 | 31 / 1,314 |
| Duplicate matches | 0 (2,018 published = started) | 0 (2,908 published = started) |
| Api CPU avg / max, RSS max | 53% / 95%, 304 MB | 56% / 141%, 328 MB |
| GameHost CPU avg / max, RSS max | 10% / 19%, 249 MB | 12% / 33%, 244 MB |
| Postgres CPU avg / max | 13% / 26% | 15% / 40% |
| k6 CPU avg / max | 13% / 47% | 16% / 148% |
| Match timeouts | 2 | 3 |

(Process CPU is % of one core; the machine has 8.)

## Notes

- **Nothing broke.** Latency, tick time and errors look the same at 1,500 parties as at 500. The Api averages
  about half a core. The limit is further out than this machine can test with k6 on the same box, so finding it
  belongs in the cloud.
- **More players means a shorter tail.** p99 went from 4.5s (500, soak) to 2.7s (1,000) to 1.8s (1,500): more
  high-score parties are queued at once to match with each other. Every wait over 30s was still a high-score
  ticket (≥ 1,330).
- **All 5 timeouts are stragglers at the end of the run:** solos left queued once the other parties stopped
  queueing. At the end of the 1,500 run: scores 1500, 820 and 1010, 3 players in total. They can never fill a match,
  and there's no way for a party to leave the queue.
- **The 4 failed requests** are `dial: i/o timeout` from k6 to `host.docker.internal`, all within 2s near the start
  of the 1,500 run. The Api logged nothing, so they most likely never reached it: Docker Desktop's host networking,
  the same as the single failure in `2026-12-19-01`. Worth checking it doesn't happen in the cloud, where k6
  doesn't go through Docker Desktop.
