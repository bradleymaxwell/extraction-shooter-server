# Burst: 10k tickets in one tick, local

Part of the final local gate before cloud testing. Run on 2026-12-19. Checks the worker at its 10k-ticket cap,
which k6 can't keep queued on one machine.

## Setup

- Same build as the soak (`2026-12-19-02`): Release Api and GameHost, on the host; Postgres and ElasticMQ in Docker.
- The queue was emptied, then `seed-burst.sql` inserted 10,000 tickets (20,107 players) in one statement, so a
  single tick sees all of them. Party sizes 1–3 at random, scores `random() * random() * 1600` (skewed low like
  real scores), join times spread over the previous 30s.

## Results

The single tick (`api-ticks.log`):

| Tickets | Matches | Tickets matched | Build matches | Mark (one UPDATE) | Publish (168 SQS batches) | Total |
|---|---|---|---|---|---|---|
| 10,000 | 1,677 | 9,998 | 2.1ms | 41.5ms | 1,065ms | **1.11s** |

- Under the 2s budget. Publishing is 96% of the tick.
- GameHost: all 1,677 matches started and finished within ~30s, with no crashes or errors. Memory peaked at 254 MB.
  Every matched ticket was deleted at match end.
- No duplicates: 1,677 published, 1,677 started, no ticket in two matches, no match started twice.
- Dead-letter queue empty.
- 2 tickets left queued: a trio at 1256 and a duo at 1587. That's 5 players, one short of a match, which is expected.

## Notes

- Publishing goes to local ElasticMQ, so this says nothing about real SQS latency or throttling. Publish time is the
  number to watch in the cloud.
- The tick holds the queue-processing lock and its row locks for the whole publish (about 1s here). That's fine at
  a 0.5s interval, but if publishing to real SQS takes much longer, the next tick waits.
