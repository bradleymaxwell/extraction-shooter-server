# Load test

A k6 script that plays the game like real clients. Each virtual user is one party (40% solo, 30% duo, 30% trio)
that loops:

1. claim the best inbox items that fit, then equip the best item per slot type (for each member);
2. queue together;
3. poll `GET /match/status` until the match has settled, then go again.

## Running locally

Needs Postgres and ElasticMQ (`docker compose up -d`), the Api on port 5011 and the GameHost running.

```sh
docker compose run --rm --build loadtest
# smaller run:
docker compose run --rm --build -e PARTIES=10 -e RAMP=10s -e HOLD=2m loadtest
```

| Env var | Default | |
|---|---|---|
| `BASE_URL` | `http://host.docker.internal:5011` (compose) | Api to hit |
| `PARTIES` | `50` | Virtual users (parties) at peak |
| `RAMP` | `2m` | Time to ramp up to `PARTIES` |
| `HOLD` | `10m` | Time at peak |

Custom metrics: `matchmaking_wait` (queued → in a match), `match_cycle` (queued → free again), `items_claimed`,
`equips`, `match_timeouts`, `unexpected_conflicts`. HTTP metrics are tagged per endpoint with `name`.
