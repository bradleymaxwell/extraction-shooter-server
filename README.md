# Extraction Shooter Server

The backend for a PvP extraction shooter, built to answer one question: **how many players can I support, and how
cheaply?**

I built the matchmaking and match simulation in C#, the AWS infrastructure as code, and a load test that plays the game
like real clients. Then I scaled it up from my laptop to 60,000 simulated players in the cloud.

| Result of the final run | |
|---|---|
| Peak concurrent players | **59,884** (simulated) |
| Requests | **62,169,918, with 0 failed** |
| Matches simulated | **1,063,475** |
| Time to find a match | 0.3 s (p95), 0.45 s (p99) |
| Run time | 2h 13m, including 1h 35m at 60k |
| Hosting cost | **£1.96** for the whole run ([what's included](#what-it-cost)) |

*p95 means 95% of requests or players had this time or better; p99 is the same for 99%.*

**Built with:** C# / .NET 8, PostgreSQL, AWS (EC2 Spot, RDS, SQS, ALB, CloudWatch, S3), AWS CDK / CloudFormation, k6, Docker

**Contents:** [The game](#the-game) · [Goals](#goals) · [Out of scope](#out-of-scope) ·
[Code architecture](#code-architecture) · [Infrastructure](#infrastructure) · [Metrics](#metrics) ·
[The runs](#the-runs-from-laptop-to-60k) · [Cost](#what-it-cost) · [What I learned](#what-i-learned) ·
[Run it locally](#run-it-locally)

## The game

In an extraction shooter, players take their own gear into a match, fight and loot, and only keep what they carry if they
get out in time. Each player here repeats this loop:

1. **Queue.** Equip the best gear in their stash and queue in a team of 1 to 3.
2. **Match.** Get grouped with teams of similar average gear score, 6 to 12 players per match.
3. **Play.** A 30-second match runs on the server: teams loot, fight and try to extract.
4. **Settle.** Players who extract keep their loot. Players who die lose the gear they had equipped.

There's no game client. Matches are simulated on the server with random outcomes, so the project can focus on the
backend: matchmaking, player inventories, and running thousands of matches at once.

## Goals

- **Prove a high player count, sustained.** Hold the load for a long time, not just touch it for a moment.
- **Keep it cheap.** Find out what each part really costs, and pick the architecture with that in mind.
- **Stay fast and correct.** Quick matchmaking, no failed requests, and no player ever in two matches or losing items to
  a race condition.
- **Make it repeatable.** Build the whole environment from code, test it, and delete it afterwards.

## Out of scope

I left these out on purpose, to keep the focus on scale and cost. A live game would need them.

| Left out | Why, and what it means |
|---|---|
| Real-time gameplay (movement, shooting, player input) | Matches are simulated, so a game host does far less work per match than a real one would. |
| Accounts, login and party invites | The server trusts the user IDs it's sent to make the load test scenario script easier to write. |
| High availability | The servers and database run in one availability zone, with no database backups. Fine for a test that can be rerun. |
| HTTPS and a domain | The load balancer only accepts traffic from the load test machine. |
| Real internet traffic | The load came from inside AWS. Real players would add outbound data charges. |

## Code architecture

Two services share one core library, and communicate through a queue:

```mermaid
flowchart LR
    P[Players] -->|HTTP| A[Api]
    A -->|stash and queue tickets| DB[(PostgreSQL)]
    A -->|one message per match| Q[[SQS queue]]
    Q --> G[GameHost]
    G -->|match results| DB
```

- **Api** handles player requests (stash, equipping, queueing, match status). A background worker in it also builds the
  matches, every half second.
- **GameHost** takes each new match off the queue, simulates it, and saves the results.

They're separate so that each can scale on its own, and so that a burst of new matches waits in the queue instead of
overloading the hosts.

| Project | What it does |
|---|---|
| `ExtractionShooter.Server` | Core library: matchmaking, stash, inbox, items, database access, metrics |
| `ExtractionShooter.Server.Api` | HTTP API and the matchmaking worker |
| `ExtractionShooter.Server.GameHost` | Runs the match simulations |
| `ExtractionShooter.Server.Lambda` | Creates the database tables and permissions on deploy |
| `ExtractionShooter.Server.Infrastructure` | All AWS infrastructure, as C# CDK code |
| `ExtractionShooter.Server.Loadtest` | The k6 load test and its results |

### Design decisions worth a look

- **Matchmaking runs in memory.** Each pass loads up to 10,000 waiting teams with one SQL query, sorts them by gear score,
  and starts with whoever has waited longest. Teams accept a wider range of scores the longer they wait, and leave the
  queue after 30 seconds. In a local test, grouping 10,000 teams took about 2 ms.
- **Only one Api builds matches at a time.** Every Api instance runs the worker, but a PostgreSQL advisory lock lets one
  through per pass. If that instance dies, another takes over, with no leader election to manage.
- **A match is never half-created.** Teams are marked as matched, the messages are sent, and only then is the
  transaction committed. If SQS rejects a match, its teams go back in the queue.
- **The database enforces the rules.** A player can only be on one ticket, because their ID is the primary key. Item
  changes at the end of a match happen in one transaction.
- **Crashed hosts don't trap players.** If a GameHost dies mid-match, a cleanup job frees its players after 2 minutes.

Main code: [`MatchService`](ExtractionShooter.Server/Services/Matches/MatchService.cs) (matchmaking) and
[`MatchSimulator`](ExtractionShooter.Server.GameHost/Simulations/MatchSimulator.cs) (the match itself).

## Infrastructure

This is the setup that handled 60k players, in AWS's Stockholm region. The database is a single `db.m8g.xlarge` (4 vCPUs,
16 GB).

```mermaid
flowchart LR
    K6[k6 load test machine] -->|HTTP| ALB[Load balancer]
    subgraph VPC[Private servers, no internet access]
        API[Api: 5 Spot servers]
        GH[GameHost: 2 Spot servers]
        RDS[(PostgreSQL on RDS)]
    end
    ALB --> API
    API --> RDS
    API --> SQS[[SQS queue]]
    SQS --> GH
    GH --> RDS
```

| Choice | Why |
|---|---|
| **Spot servers** for the Api and GameHost | Spare AWS capacity at a large discount. AWS can take a server back at any time, so both services are built to be replaced. |
| **Auto Scaling** on CPU | Adds Api and GameHost servers as load grows (up to 8 and 4), and replaces lost ones. |
| **PostgreSQL on RDS**, not on-demand DynamoDB | Billed by time, not per read and write. This workload does a lot of both, and needs transactions. |
| **No NAT gateway** | The servers have no internet access. They reach AWS services through private VPC endpoints instead. |
| **No stored database passwords for the services** | Each one logs in with short-lived IAM credentials, and only has access to the tables it uses. |

### Built and deleted with CloudFormation

All of it is defined in C# with the **AWS CDK**, which generates **CloudFormation** templates. It's split into stacks
(groups of resources that are deployed together), so the expensive parts only exist during a test:

| Stack | Contents | Lifetime |
|---|---|---|
| Network | Private network, subnets, VPC endpoints | Per test |
| Database | PostgreSQL, and a Lambda function that creates the tables | Per test |
| Application | Load balancer, servers, SQS queue | Per test |
| LoadTest | The k6 machine, in its own network | Per test |
| BuildPipeline | Builds the code from GitHub and stores it for the servers to download | Permanent |
| Monitoring | CloudWatch dashboard | Permanent |

A test goes: **build → deploy → ramp up → hold → save the results → delete**. Nothing is set up by hand between runs.

Full details, including permissions, security groups and commands, are in the
[infrastructure README](ExtractionShooter.Server.Infrastructure/README.md).

## Metrics

I measured from both sides, because a server can look healthy while its players are waiting.

| What | Measured by |
|---|---|
| Requests, failures and latency, as a player sees them | **k6** |
| Requests, errors and latency, at the servers | **Load balancer** metrics in CloudWatch |
| Time to find a match, and matches completed | **Custom metrics** sent by the services to CloudWatch |
| CPU, database connections, queue backlog | **CloudWatch** |
| Cost | **AWS Cost Explorer**, with resources tagged as project, load test, monitoring or pipeline |

Two examples of why that mattered:

- **The two request counts agree.** In the final run k6 counted 62,169,918 and the load balancer 62,169,919. The extra one
  was a manual health check.
- **The two latencies didn't.** At 60k the servers reported a p95 of about 5.5 ms, but k6 measured 31 ms. The k6 figure is
  the one I report.

k6 streams its raw measurements to S3 during the run and summarizes them at the end, so long tests don't run out of
memory, and losing the machine doesn't lose the data already uploaded.

## The runs, from laptop to 60k

Each step had to pass before I moved on to the next.

### 1. Local: make it correct

Everything ran on one laptop, with PostgreSQL, a stand-in for SQS (ElasticMQ) and k6 in Docker.

| Run | Players | What it showed |
|---|---|---|
| [Baseline](ExtractionShooter.Server.Loadtest/results/2026-12-18-01-baseline-250-parties/README.md) | ~475 | Matchmaking was too slow for the unluckiest players: p99 of 18 s, against a 15 s target. |
| [In-memory matchmaking](ExtractionShooter.Server.Loadtest/results/2026-12-19-01-in-memory-matching-500-parties/README.md) | ~940 | After a rewrite, p99 fell to 8 s with twice the players. |
| [30-minute soak](ExtractionShooter.Server.Loadtest/results/2026-12-19-02-soak-500-parties-30m/README.md) | ~940 | No memory growth, and 0 of 604,962 requests failed. A few very high-geared teams waited minutes, which led to the 30-second queue limit. |
| [Burst](ExtractionShooter.Server.Loadtest/results/2026-12-19-03-burst-10k-tickets/README.md) | ~20,100 queued at once | 10,000 teams matched in a single 1.1 s pass. |
| [Failure injection](ExtractionShooter.Server.Loadtest/results/2026-12-19-04-failure-injection-250-parties/README.md) | ~475 | I stopped the queue, killed a GameHost and added a second Api mid-run. No failed requests and no duplicate matches. |
| [Scale](ExtractionShooter.Server.Loadtest/results/2026-12-19-05-scale-1000-and-1500-parties/README.md) | ~1,900, then ~2,800 | Nothing in the server broke. Four requests timed out before reaching it, most likely in Docker's networking. The limit was beyond what one laptop could test. |

### 2. Cloud: make it big

| Run | Players | At full load | Requests | Failed | Latency p95 / p99 |
|---|---|---|---|---|---|
| Smoke test | 21 | 80 s | 332 | 0 | 20 / 49 ms |
| Same size as local | 2,890 | 15 min | 419,969 | 0 | 6.1 / 7.7 ms |
| 10k | 10,527 | 30 min | 3,151,132 | 0 | 5.2 / 6.0 ms |
| 20k | 20,085 | 2h 38m | 28,596,567 | 0 | 5.7 / 6.8 ms |
| **50k, then 60k** | **59,884** | **20 min at 50k, 1h 35m at 60k** | **62,169,918** | **0** | **5.6 / 8.6 ms at 50k, 31 / 109 ms at 60k** |

- **Between 20k and 50k** I moved the database to a newer generation at the same price, which did the same work with about
  40% less CPU, and raised the minimum number of Api servers from 2 to 5.
- **Two 50k attempts were cut short** when AWS reclaimed the k6 machine, which was on Spot too. I moved k6 to a
  regular server, because losing it ends the test. The game servers stayed on Spot.
- **During the final run** AWS Auto Scaling replaced one of the Api servers, and no requests failed.

**Where the limit is:** 50k ran smoothly. At 60k everything still worked, but the slowest requests got slower. The database
was the busiest part, at about 69% CPU, against 56% for the Api servers and 18% for the GameHosts. I'd expect it to be
the first thing to run out, at roughly 65–70k players.

## What it cost

Hosting the final run cost **£1.96** ($2.55), about the price of a medium McDonald's fries.

| | Cost |
|---|---|
| Database | £0.61 |
| Load balancer | £0.36 |
| SQS queue | £0.34 |
| Data transfer | £0.31 |
| VPC endpoints | £0.14 |
| Api servers (5) | £0.13 |
| GameHost servers (2) | £0.05 |
| Public IP addresses | £0.02 |
| **Total** | **£1.96** |

**How I worked it out:** AWS reports costs per day, so I calculated this run's share from the billed prices, its exact
run time and its measured usage. It leaves out setup and teardown, the k6
machine (another £0.87), monitoring and the build pipeline.

## Run it locally

You need Docker and the .NET 8 SDK.

```sh
docker compose up -d                                        # PostgreSQL and the local queue
dotnet run --project ExtractionShooter.Server.Api           # in one terminal
dotnet run --project ExtractionShooter.Server.GameHost      # in another

# A small load test: 10 teams, about 19 players
docker compose run --rm --build -e PARTIES=10 -e RAMP=10s -e HOLD=2m loadtest
```

More: [load test settings](ExtractionShooter.Server.Loadtest/README.md) ·
[deploying to AWS](ExtractionShooter.Server.Infrastructure/README.md)
