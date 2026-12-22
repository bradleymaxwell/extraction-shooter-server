# Load test

A k6 script that plays the game like real clients. Each virtual user is one party (40% solo, 30% duo, 30% trio)
that loops:

1. every player, at the same time: claim the best inbox items that fit, then equip the best item per slot type;
2. the leader queues the party once everyone is ready;
3. the leader checks `GET /match/status` every 2s until they're matched, waits out the 30s match, then checks again until
   it has settled. If the server times the party out of the queue instead (not matched within 30s), they go again.

The status checks are only there because the party can't claim, equip or queue again until the match has settled. Players
make no other requests during a match, so requests/s is low for the number of players.

Once the ramp-down starts, parties finish the match they're in but don't queue again: the last few parties left
wouldn't have enough players to fill a match.

## Running locally

Needs Postgres and ElasticMQ (`docker compose up -d`), the Api on port 5011 and the GameHost running.

```sh
docker compose run --rm --build loadtest
# smaller run:
docker compose run --rm --build -e PARTIES=10 -e RAMP=10s -e HOLD=2m loadtest
```

To run it in AWS, see "Running a load test" in the Infrastructure project's README.

| Env var | Default | |
|---|---|---|
| `BASE_URL` | `http://host.docker.internal:5011` (compose) | Api to hit |
| `PARTIES` | `50` | Virtual users (parties) at peak |
| `RAMP` | `2m` | Time to ramp up to `PARTIES` |
| `HOLD` | `10m` | Time at peak |

Players = `PARTIES` x 1.9 on average, so 10,000 players is about 5,300 parties.

Runs up to 2026-12-19 checked the status every 2s for the whole match, and a party's players got ready one after another, so
their request rates aren't comparable with later runs at the same `PARTIES`.

Custom metrics: `matchmaking_wait` (queued → in a match), `match_cycle` (queued → free again), `items_claimed`,
`equips`, `players` (created; every party plays for the whole test, so this is the CCU at full size), `match_timeouts` (in a match for over 4 min, i.e. never freed), `queue_timeouts` (left the queue unmatched after 30s), `unexpected_conflicts`. HTTP metrics are tagged per endpoint with `name`.
