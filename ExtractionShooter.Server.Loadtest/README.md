# Load test

A k6 script that plays the game like real clients. Each virtual user is one party (40% solo, 30% duo, 30% trio)
that loops:

1. claim the best inbox items that fit, then equip the best item per slot type (for each member);
2. queue together;
3. poll `GET /match/status` until the match has settled, or until the server times the party out of the queue
   (not matched within 30s), then go again.

Once the ramp-down starts, parties finish the match they're in but don't queue again: the last few parties left
wouldn't have enough players to fill a match.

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
`equips`, `match_timeouts` (in a match for over 4 min, i.e. never freed), `queue_timeouts` (left the queue unmatched after 30s), `unexpected_conflicts`. HTTP metrics are tagged per endpoint with `name`.
