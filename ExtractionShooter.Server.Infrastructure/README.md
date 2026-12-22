# Infrastructure

AWS CDK app (C#) for the cloud infrastructure: one environment, as three stacks deployed in this order and torn down
after each load test run, plus a monitoring stack and a build pipeline stack that stay. Resource names start with `extraction-shooter`.

| Stack | What it creates |
|---|---|
| `ExtractionShooter-Network` (`NetworkStack`) | VPC (`10.0.0.0/16`) across two AZs, with a public, an application and a database `/20` subnet in each. No NAT gateway: VPC endpoints for S3, SQS, SSM and CloudWatch metrics instead. |
| `ExtractionShooter-Database` (`DatabaseStack`) | RDS for PostgreSQL 17.9 (`db.m7g.large`, 20 GiB gp3, encrypted) in the database subnets. The services log in with IAM authentication, no passwords; the admin's password is generated into Secrets Manager (`extraction-shooter/postgres`). Performance Insights is on. No backups, and deleted without a snapshot on teardown. |
| `ExtractionShooter-Application` (`ApplicationStack`) | Two Auto Scaling groups of Spot instances in the application subnets, each starting at 1 (max 4) and scaling on average CPU: the **Api**, behind an internet-facing ALB (HTTP on 80) in the public subnets, and the **GameHost**. The `create-match` SQS queue between them, with `create-match-dlq` after 5 failed receives. |
| `ExtractionShooter-BuildPipeline` (`BuildPipelineStack`) | The build pipeline: GitHub (CodeConnections) → CodeBuild → the artifacts S3 bucket, which the instances boot from. **Never torn down** (termination protection is on). See [Deployment](#deployment). |
| `ExtractionShooter-Monitoring` (`MonitoringStack`) | The `extraction-shooter-loadtest` CloudWatch dashboard. **Never torn down** (termination protection is on): it references nothing in the other stacks and shows any run by its time range. See [Load test metrics](#load-test-metrics). |

**Single AZ.** By default (`NetworkStackProps.SingleAz`) the instances, the database and the VPC endpoints all run in
the first AZ, for the lowest latency between them; load tests are short enough that an AZ outage just means a
rerun. The second AZ's subnets still exist, because the ALB and the RDS subnet group both require subnets in two
AZs; they hold nothing and cost nothing. The Auto Scaling group is only given the first AZ's subnet, so it can't
scale into the second. Turn `SingleAz` off for prod.

**No internet for the servers.** Only the public subnets (the ALB) have an internet route. The application subnets
reach AWS through VPC endpoints: S3 (gateway, free: also serves the Amazon Linux 2023 package repos), SQS, and SSM (`ssm`, `ssmmessages`, `ec2messages`, for Session Manager). Interface endpoints are billed per hour
per AZ, so they're only in the AZs the instances use. Anything else the servers call needs its own endpoint, e.g.
CloudWatch Logs (`logs`) or CodeDeploy (`codedeploy`, `codedeploy-commands-secure`). Nothing outside AWS is
reachable: Microsoft's package feed included, so publish the Api self-contained or install .NET from the Amazon Linux
repos.

**Instances.** Spot only, for both groups. Any current-generation, non-burstable x86_64 type with 2–4 vCPUs and at
least 4 GiB is a candidate (`price-capacity-optimized`). Amazon Linux 2023, IMDSv2 only, no SSH: connect with SSM
Session Manager.

**Apps.** Each instance's boot script (user data) downloads its service's build from the artifacts bucket and runs it
as a systemd service (`extraction-shooter-api`, `extraction-shooter-gamehost`) as an unprivileged user, configured
by environment variables in `/etc/extraction-shooter/`: `Production`, the database endpoint and user with IAM
authentication, and for the Api the port and `Metrics:Enabled`. Logs: `journalctl -u extraction-shooter-api` through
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
| CloudWatch | `PutMetricData` to the `ExtractionShooter` namespace only | none |
| S3 artifacts bucket | `GetObject` on its own builds only (`latest/api.tar.gz`, `builds/api/*`) | same, for `gamehost` |
| SSM | `AmazonSSMManagedInstanceCore` (Session Manager) | same |

Neither can read the admin secret or log in as the other's database user. The SSM managed policy is the only AWS-managed (and broader) policy; it's what
Session Manager needs.

**Postgres.** Each service logs in as its own role (`api`, `gamehost`) with RDS IAM authentication: no password
exists. The app signs a 15-minute login token with its instance role's temporary credentials whenever it opens a
connection (`Postgres:UseIamAuthentication`, see `GameServiceSetup`). Each role is granted only the tables and
statements its service runs: see `db/roles.sql`, which explains each grant. Run it once as the admin after `init.sql`.

**Security groups.** Stateful: replies to traffic that was let in go back out with no outbound rule.

| Group | Inbound | Outbound |
|---|---|---|
| ALB | 80 from anywhere | 8080 to Api instances |
| Api instances | 8080 from the ALB | 5432 to the database, 443 to the VPC endpoints, 443 to S3 (prefix list) |
| GameHost instances | nothing | 5432 to the database, 443 to the VPC endpoints, 443 to S3 (prefix list) |
| Database | 5432 from Api and GameHost instances | nothing |
| VPC endpoints | 443 from Api and GameHost instances | nothing |

The S3 prefix list ID is looked up at deploy time by a small custom resource in the network stack (CloudFormation
can't look it up itself).

Settings (sizes, ports, scaling) are on each stack's props class.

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
npx aws-cdk@2 destroy ExtractionShooter-Application ExtractionShooter-Database ExtractionShooter-Network
```

Cross-stack values use `Fn::GetStackOutput` (the `defaultCrossStackReferences: weak` flag), not exports, so changing
a stack's outputs never blocks a deploy. The flip side is that CloudFormation won't stop a stack being destroyed while
another still uses it: destroy all three environment stacks together, as above, which goes in reverse dependency order.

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
   the commit; the Api's also has `db/`. Uploaded to the artifacts bucket as `builds/{service}/{commit}.tar.gz`, then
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

## Load test metrics

The `extraction-shooter-loadtest` dashboard. Set its time range to the run: the top row is totals and percentiles over
the whole range, the rest is per minute.

| Metric | Source |
|---|---|
| Api requests | ALB `RequestCount` |
| Api request latency p95 / p99 | ALB `TargetResponseTime`: from the ALB sending the request to the Api until the response. No internet time; k6's summary has the client-side view. |
| 5xx count and rate | ALB `HTTPCode_Target_5XX_Count` (the Api returned one) plus `HTTPCode_ELB_5XX_Count` (the ALB did: no healthy instance, a Spot instance gone mid-request, a timeout), over `RequestCount`. The ALB only publishes these in minutes that had one, so no data means none. |
| Queue time p95 / p99 (and p50 per minute) | Custom metric `ExtractionShooter/QueueTime`: per matched party, recorded by the Api's queue worker (`MetricsService`), sent once a minute. Parties that timed out after 30s aren't in it. |

The ALB's metrics are found by search (its metric dimension changes on every deploy), so the dashboard needs no
changes between runs. The search and `RUNNING_SUM` expressions can't be checked without AWS: check the dashboard on
the first deploy.

The Api only sends queue times with `Metrics:Enabled=true` (off by default, so local dev sends nothing).

### Cost

Every resource is tagged `CostScope`: `project` for the three environment stacks (what running the game at scale
costs), `monitoring` for the dashboard and the CloudWatch metrics endpoint, and `loadtest` for the k6 host when it
exists. The cost to report is `CostScope = project`.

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
- **The k6 summary** (client-side p95/p99) is wherever k6 ran.

## Not done yet

- **`UseLoadBalancerHealthCheck`** is still `false`: turn it on once a deploy has shown the Api passing the ALB's
  health checks, so the group replaces instances whose app is down.
- **The schema and roles** (`db/init.sql`, `db/roles.sql`) aren't applied to the RDS database. RDS is only reachable
  from inside the VPC, so this needs running from there, with the admin password.
- **Database TLS** is `SSL Mode=Require`: encrypted, but the server's certificate isn't checked. `VerifyFull` would,
  once the RDS CA bundle is shipped with the build.
- **HTTPS** needs a domain and an ACM certificate on the listener.
