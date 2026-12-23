# Infrastructure

AWS CDK app (C#) for the cloud infrastructure: one environment, as three stacks deployed in this order and torn down
after each load test run, a stack for the k6 machine that comes and goes with them, plus a monitoring stack and a build pipeline stack that stay. Resource names start with `extraction-shooter`.

| Stack | What it creates |
|---|---|
| `ExtractionShooter-Network` (`NetworkStack`) | VPC (`10.0.0.0/16`) across two AZs, with a public, an application and a database `/20` subnet in each. No NAT gateway: VPC endpoints for S3, SQS, SSM, Secrets Manager and CloudWatch metrics instead. |
| `ExtractionShooter-Database` (`DatabaseStack`) | RDS for PostgreSQL 17.9 (`db.m8g.xlarge`, 50 GiB gp3, encrypted) in the database subnets. The services log in with IAM authentication, no passwords; the admin's password is generated into Secrets Manager (`extraction-shooter/postgres`). Performance Insights is on. No backups, and deleted without a snapshot on teardown. |
| `ExtractionShooter-Application` (`ApplicationStack`) | Two Auto Scaling groups of Spot instances in the application subnets, scaling on average CPU: the **Api** (5 to 8 instances), behind an internet-facing ALB (HTTP on 80) in the public subnets, and the **GameHost** (2 to 4). The `create-match` SQS queue between them, with `create-match-dlq` after 5 failed receives. |
| `ExtractionShooter-LoadTest` (`LoadTestStack`) | The k6 machine: one on-demand `r7a.xlarge` in its own VPC, so it reaches the Api through the ALB's public address like a player does. See [Running a load test](#running-a-load-test). |
| `ExtractionShooter-BuildPipeline` (`BuildPipelineStack`) | The build pipeline: GitHub (CodeConnections) → CodeBuild → the artifacts S3 bucket, which the instances boot from. **Never torn down** (termination protection is on). See [Deployment](#deployment). |
| `ExtractionShooter-Monitoring` (`MonitoringStack`) | The `extraction-shooter-loadtest` CloudWatch dashboard. **Never torn down** (termination protection is on): it references nothing in the other stacks and shows any run by its time range. See [Load test metrics](#load-test-metrics). |

**Single AZ.** By default (`NetworkStackProps.SingleAz`) the instances, the database and the VPC endpoints all run in
the first AZ, for the lowest latency between them; load tests are short enough that an AZ outage just means a
rerun. The second AZ's subnets still exist, because the ALB and the RDS subnet group both require subnets in two
AZs; they hold nothing and cost nothing. The Auto Scaling group is only given the first AZ's subnet, so it can't
scale into the second. Turn `SingleAz` off for prod.

**No internet for the servers.** Only the public subnets (the ALB) have an internet route. The application subnets
reach AWS through VPC endpoints: S3 (gateway, free: also serves the Amazon Linux 2023 package repos), SQS, and SSM (`ssm`, `ssmmessages`, for Session Manager) and Secrets Manager (the database setup function). Interface endpoints are billed per hour
per AZ, so they're only in the AZs the instances use. Anything else the servers call needs its own endpoint, e.g.
CloudWatch Logs (`logs`) or CodeDeploy (`codedeploy`, `codedeploy-commands-secure`). Nothing outside AWS is
reachable: Microsoft's package feed included, so publish the Api self-contained or install .NET from the Amazon Linux
repos.

**Instances.** Spot only, for both groups. Any 5th-generation or newer, non-burstable x86_64 type with 2–4 vCPUs and at
least 4 GiB is a candidate (`price-capacity-optimized`). Amazon Linux 2023, IMDSv2 only, no SSH: connect with SSM
Session Manager.

**Apps.** Each instance's boot script (user data) downloads its service's build from the artifacts bucket and runs it
as a systemd service (`extraction-shooter-api`, `extraction-shooter-gamehost`) as an unprivileged user, configured
by environment variables in `/etc/extraction-shooter/`: `Production`, the database endpoint and user with IAM
authentication, `Metrics:Enabled`, and the port. Logs: `journalctl -u extraction-shooter-api` through
Session Manager; the boot script's in `/var/log/cloud-init-output.log`.

**Queue names.** The server looks queues up by name, so this project references `ExtractionShooter.Server` and names
the queues from `CreateMatchMessage.Queue`: `create-match` and `create-match-dlq`, as in local dev.

**GameHost scaling.** Scales on CPU for now. Scaling on queue depth won't work yet: each GameHost takes every message
it receives and deletes it once the match starts, so the queue never backs up, however busy the hosts are.

## Access

Each service gets only what its code does. If the code starts doing something new (another queue, another AWS
service, another table or statement), widen the matching place below, or it fails with "access denied" or
"permission denied".

**IAM.** One role per service:

| | Api | GameHost |
|---|---|---|
| SQS `create-match` | `GetQueueUrl`, `SendMessage` (also covers `SendMessageBatch`) | `GetQueueUrl`, `ReceiveMessage`, `DeleteMessage` |
| RDS | `rds-db:connect` as database user `api` | `rds-db:connect` as database user `gamehost` |
| CloudWatch | `PutMetricData` to the `ExtractionShooter` namespace only | same |
| S3 artifacts bucket | `GetObject` on its own builds only (`latest/api.tar.gz`, `builds/api/*`) | same, for `gamehost` |
| SSM | `AmazonSSMManagedInstanceCore` (Session Manager) | same |

Neither can read the admin secret or log in as the other's database user. The SSM managed policy is the only AWS-managed (and broader) policy; it's what
Session Manager needs.

**Postgres.** Each service logs in as its own role (`api`, `gamehost`) with RDS IAM authentication: no password
exists. The app signs a 15-minute login token with its instance role's temporary credentials whenever it opens a
connection (`Postgres:UseIamAuthentication`, see `GameServiceSetup`). Each role is granted only the tables and
statements its service runs: see `roles.sql`, which explains each grant. The database stack's deploy applies it after `init.sql`: see [Database setup](#database-setup).

**Security groups.** Stateful: replies to traffic that was let in go back out with no outbound rule.

| Group | Inbound | Outbound |
|---|---|---|
| ALB | 80 from the k6 instance's public address only, added by the load test stack | 8080 to Api instances |
| Api instances | 8080 from the ALB | 5432 to the database, 443 to the VPC endpoints, 443 to S3 (prefix list) |
| GameHost instances | nothing | 5432 to the database, 443 to the VPC endpoints, 443 to S3 (prefix list) |
| Database | 5432 from Api and GameHost instances, and the database setup function | nothing |
| Database setup function | nothing | 5432 to the database, 443 to the VPC endpoints |
| VPC endpoints | 443 from Api and GameHost instances, and the database setup function | nothing |

The S3 prefix list ID is looked up at deploy time by a small custom resource in the network stack (CloudFormation
can't look it up itself).

Settings (sizes, ports, scaling) are on each stack's props class.

## Database setup

Deploying the database stack also applies `init.sql` and `roles.sql`, as the admin: a Lambda function inside the
VPC (`extraction-shooter-database-setup`; its code and both scripts are in `ExtractionShooter.Server.Lambda/DatabaseSetup`) runs once the database is up. The
stack only completes once that worked, so the servers never boot against an empty database. Both scripts run in one
transaction: if one fails, nothing is applied and the deploy fails with the error. Logs: CloudWatch
`/extraction-shooter/database-setup`.

The scripts only create, so they can't update a database that's already set up. If you change one while an environment
is up, deploying the database stack fails and says so: destroy the environment and deploy it again.

## Prerequisites

- **Node.js 18 or newer.** The CDK CLI and the jsii runtime behind the C# library need it.
- **AWS credentials** for the target account (e.g. `aws configure` or `AWS_PROFILE`).
- **Bootstrap**, once per account and region: `npx aws-cdk@2 bootstrap`.

## Commands

Run from this folder.

```sh
npx aws-cdk@2 synth                      # print the CloudFormation templates
npx aws-cdk@2 diff --all                 # compare with what's deployed
npx aws-cdk@2 deploy --all               # deploy every stack, in dependency order (the monitoring and pipeline stacks are no-ops once they exist)

# Tear the environment down after a run (stops the ALB, RDS, instance and endpoint charges). Not --all: the
# monitoring and pipeline stacks are protected and would make it fail.
npx aws-cdk@2 destroy ExtractionShooter-LoadTest ExtractionShooter-Application ExtractionShooter-Database ExtractionShooter-Network
```

Cross-stack values use `Fn::GetStackOutput` (the `defaultCrossStackReferences: weak` flag), not exports, so changing
a stack's outputs never blocks a deploy. The flip side is that CloudFormation won't stop a stack being destroyed while
another still uses it: destroy the environment stacks and the load test stack together, as above, which goes in reverse dependency order.

## Deployment

The pipeline (`BuildPipelineStack`) builds the latest `master` when it's started, at the start of a run, before deploying
the environment; pushes don't start it. To start it by hand: CodePipeline console, `extraction-shooter`, "Release
change", or:

```sh
aws codepipeline start-pipeline-execution --name extraction-shooter
```

1. **Source:** the repository through a CodeConnections GitHub connection. No GitHub token is stored anywhere.
2. **Build** (CodeBuild, `extraction-shooter-build`): a self-contained `linux-x64` publish of the Api and the GameHost
   (the instances need no .NET runtime, and have no internet to fetch one), each packed with a `version.txt` holding
   the commit. Uploaded to the artifacts bucket as `builds/{service}/{commit}.tar.gz`, then
   copied to `latest/{service}.tar.gz`. A failed build never reaches `latest/`.

Instances only read the build **at boot**, so:

- Build **before** deploying the environment; new instances (scale-out, Spot replacements) boot with whatever is
  `latest` then.
- To get a new build onto a running environment, start an instance refresh on each Auto Scaling group.
- To rerun a past build: `npx aws-cdk@2 deploy ExtractionShooter-Application -c buildVersion=<commit>`. Builds are
  kept 90 days.

**Once, after the pipeline stack's first deploy:** finish the GitHub connection. Console: Developer Tools → Settings →
Connections → `extraction-shooter-github` → "Update pending connection", and install the AWS Connector GitHub app
on the repository only. Until then the source stage fails.

**Cost:** CodePipeline V2 bills per action-minute ($0.002) and CodeBuild per build-minute (small, about $0.005), so
a few cents per build; nothing while idle. CodePipeline also runs once by itself when the pipeline is first created
(it fails at the source stage until the connection is finished, which is harmless). Build logs: CloudWatch `/extraction-shooter/build`, kept a month.

## Running a load test

Deploy the environment, then `ExtractionShooter-LoadTest`. Its `Connect` output is the command that opens a shell on the
k6 machine (needs the Session Manager plugin). The `loadtest` command exists once its boot script is done, about a
minute after the deploy. Arguments go to k6; see the Loadtest project's README for the settings.

```sh
loadtest -e PARTIES=1500 -e RAMP=5m -e HOLD=10m    # ~2,800 players
loadtest -e PARTIES=3000 -e RAMP=5m -e HOLD=10m    # ~5,700 players
loadtest -e PARTIES=5500 -e RAMP=10m -e HOLD=15m   # ~10,400 players
loadtest -e PARTIES=10600 -e RAMP=15m -e HOLD=3h   # ~20,100 players
loadtest -e PARTIES=26300 -e RAMP=25m -e HOLD=2h   # ~50,000 players
loadtest -e PARTIES=26300 -e RAMP=12m -e HOLD=20m -e PEAK_PARTIES=31500 -e PEAK_HOLD=95m   # 50k, then 60k
loadtest                          # follow a run that's already going
sudo systemctl stop loadtest      # stop it early; still saves the results so far
```

Work up to the full size, so that if something breaks it's clear roughly where. Keep the ramp long: CPU scaling takes
minutes to react.

The k6 machine is on-demand, because losing it ends the run. `Spot = true` in `LoadTestStackProps` costs about a fifth, for
short runs that can be repeated.

The run carries on if the session drops. When it ends, `k6-summary.txt` and `k6-output.txt` are uploaded to
`loadtest-results/{start time}/` in the artifacts bucket, which survives the teardown.

k6 doesn't hold the results in memory: its measurements are uploaded to `loadtest-raw/{start time}/` every 5 minutes while
it runs, and summarized at the end. The bucket deletes them after 3 days. If the machine is lost during a run, summarize
what was uploaded from the Loadtest folder:

```sh
aws s3 sync s3://<bucket>/loadtest-raw/<start time> raw
k6 inspect scenario.js > options.json
python3 ec2/summarize.py raw options.json
```

Check the k6 machine's memory with many players (`free -m`): about 0.6 MiB per party. Check its CPU (EC2 console, `extraction-shooter-loadtest`, Monitoring): near 100% means the
results measured k6, not the servers.

The scripts are uploaded when the stack is deployed, so deploy it again after changing them: that replaces the instance.

The ALB only accepts traffic from the k6 machine, so nothing else can use up the servers during a run. That also means
nobody can reach the Api without the load test stack, your browser included: try it from the k6 machine
(`curl "$(grep -oP 'BASE_URL=\K.*' /etc/loadtest.env)/health"`). If the instance is ever stopped and started, its address
changes and it's locked out: destroy and deploy the load test stack.

## Load test metrics

The `extraction-shooter-loadtest` dashboard. Set its time range to the run: the top row is totals and percentiles over
the whole range, the rest is per minute.

| Metric | Source |
|---|---|
| Api requests | ALB `RequestCount` |
| Api request latency p95 / p99 | ALB `TargetResponseTime`: from the ALB sending the request to the Api until the response. No internet time; k6's summary has the client-side view. |
| 5xx count and rate | ALB `HTTPCode_Target_5XX_Count` (the Api returned one) plus `HTTPCode_ELB_5XX_Count` (the ALB did: no healthy instance, a Spot instance gone mid-request, a timeout), over `RequestCount`. The ALB only publishes these in minutes that had one, so no data means none. |
| Queue time p95 / p99 (and p50 per minute) | Custom metric `ExtractionShooter/QueueTime`: per matched party, recorded by the Api's queue worker (`MetricsService`), sent once a minute. Parties that timed out after 30s aren't in it. |
| Matches simulated (total and per minute) | Custom metric `ExtractionShooter/MatchesSimulated`: counted by each GameHost when a match has been played to the end and its results saved, sent once a minute. |
| CPU of the Api, GameHost and database; instances in service; database connections | EC2, Auto Scaling and RDS, by resource name. The k6 machine's CPU isn't here: check it in the EC2 console. |
| Matches waiting for a GameHost | SQS `create-match` backlog, and its dead-letter queue. |
| Concurrent players | k6's summary (`players`). |

The ALB's metrics are found by search (its metric dimension changes on every deploy), so the dashboard needs no
changes between runs. The search and `RUNNING_SUM` expressions can't be checked without AWS: check the dashboard on
the first deploy.

The servers only send custom metrics with `Metrics:Enabled=true` (off by default, so local dev sends nothing).

### Cost

Every resource is tagged `CostScope`: `project` for the three environment stacks (what running the game at scale
costs), `monitoring` for the dashboard and the CloudWatch metrics endpoint, and `loadtest` for the k6 machine. The cost to report is `CostScope = project`.

1. **Once:** after the first deploy, activate `CostScope` in the Billing console (Cost allocation tags). It shows up
   there up to a day after the first tagged resource exists, and only counts costs from activation on, so activate
   it before the first real run.
2. **After a run:** Cost Explorer has the day's costs about 24 hours later. Filtered to the project, by service:

   ```sh
   aws ce get-cost-and-usage --time-period Start=YYYY-MM-DD,End=YYYY-MM-DD --granularity DAILY \
     --metrics UnblendedCost --filter '{"Tags":{"Key":"CostScope","Values":["project"]}}' \
     --group-by Type=DIMENSION,Key=SERVICE
   ```

   (`End` is exclusive. Each Cost Explorer API call costs $0.01.) Daily granularity is enough with one run per day;
   with several, take the run's share from its hours.

Costs that can't carry a tag, like the CloudWatch API calls, are left out, which is what you want: they're
monitoring.

## What survives teardown

Each environment is fully torn down between runs, including the database (no snapshot, no backups). Afterwards:

- **CloudWatch metrics stay**, queryable by the deleted resources' names: ALB `TargetResponseTime` (p95/p99),
  request counts and 5xx counts, RDS CPU, connections and read/write latency, EC2 and Auto Scaling metrics.
  CloudWatch keeps 1-minute data for 15 days, 5-minute data for 63 days, and hourly data for 15 months.
- **Performance Insights doesn't**: its history is deleted with the database instance. Look at it, or export it,
  before tearing down.
- **The k6 results** (client-side p95/p99) stay in the artifacts bucket, under `loadtest-results/`.

## Not done yet

- **`UseLoadBalancerHealthCheck`** is still `false`: turn it on once a deploy has shown the Api passing the ALB's
  health checks, so the group replaces instances whose app is down.
- **Database TLS** is `SSL Mode=Require`: encrypted, but the server's certificate isn't checked. `VerifyFull` would,
  once the RDS CA bundle is shipped with the build.
- **HTTPS** needs a domain and an ACM certificate on the listener.
