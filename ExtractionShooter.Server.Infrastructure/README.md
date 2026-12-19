# Infrastructure

AWS CDK app (C#) for the cloud infrastructure: one environment, as three stacks deployed in this order. Resource names
start with `extraction-shooter`.

| Stack | What it creates |
|---|---|
| `ExtractionShooter-Network` (`NetworkStack`) | VPC (`10.0.0.0/16`) across two AZs, with a public, an application and a database `/20` subnet in each. No NAT gateway: VPC endpoints for S3, SQS, Secrets Manager and SSM instead. |
| `ExtractionShooter-Database` (`DatabaseStack`) | RDS for PostgreSQL 17.9 (`db.m7g.large`, 20 GiB gp3, encrypted) in the database subnets. Credentials are generated into Secrets Manager (`extraction-shooter/postgres`). Performance Insights is on. No backups, and deleted without a snapshot on teardown. |
| `ExtractionShooter-Application` (`ApplicationStack`) | Two Auto Scaling groups of Spot instances in the application subnets, each starting at 1 (max 4) and scaling on average CPU: the **Api**, behind an internet-facing ALB (HTTP on 80) in the public subnets, and the **GameHost**. The `create-match` SQS queue between them, with `create-match-dlq` after 5 failed receives. |

**Single AZ.** By default (`NetworkStackProps.SingleAz`) the instances, the database and the VPC endpoints all run in
the first AZ, for the lowest latency between them; load tests are short enough that an AZ outage just means a
rerun. The second AZ's subnets still exist, because the ALB and the RDS subnet group both require subnets in two
AZs; they hold nothing and cost nothing. The Auto Scaling group is only given the first AZ's subnet, so it can't
scale into the second. Turn `SingleAz` off for prod.

**No internet for the servers.** Only the public subnets (the ALB) have an internet route. The application subnets
reach AWS through VPC endpoints: S3 (gateway, free: also serves the Amazon Linux 2023 package repos), SQS, Secrets
Manager, and SSM (`ssm`, `ssmmessages`, `ec2messages`, for Session Manager). Interface endpoints are billed per hour
per AZ, so they're only in the AZs the instances use. Anything else the servers call needs its own endpoint, e.g.
CloudWatch Logs (`logs`) or CodeDeploy (`codedeploy`, `codedeploy-commands-secure`). Nothing outside AWS is
reachable: Microsoft's package feed included, so publish the Api self-contained or install .NET from the Amazon Linux
repos.

**Instances.** Spot only, for both groups. Any current-generation, non-burstable x86_64 type with 2–4 vCPUs and at
least 4 GiB is a candidate (`price-capacity-optimized`). Amazon Linux 2023, IMDSv2 only, no SSH: connect with SSM
Session Manager. Both may read the database secret; the Api may send to `create-match`, the GameHost may receive
from and delete from it.

**Queue names.** The server looks queues up by name, so this project references `ExtractionShooter.Server` and names
the queues from `CreateMatchMessage.Queue`: `create-match` and `create-match-dlq`, as in local dev.

**GameHost scaling.** Scales on CPU for now. Scaling on queue depth won't work yet: each GameHost takes every message
it receives and deletes it once the match starts, so the queue never backs up, however busy the hosts are.

**Security groups.** The internet reaches only the ALB. Api instances accept only the app port (8080) from the ALB;
GameHost instances accept nothing. The database accepts only Postgres (5432) from the Api and GameHost instances.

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
npx aws-cdk@2 deploy --all               # deploy all three stacks, in dependency order
npx aws-cdk@2 destroy --all              # tear everything down (stops the ALB, RDS and endpoint charges)
```

Cross-stack values use `Fn::GetStackOutput` (the `defaultCrossStackReferences: weak` flag), not exports, so changing
a stack's outputs never blocks a deploy. The flip side is that CloudFormation won't stop a stack being destroyed while
another still uses it: destroy with `--all`, which goes in reverse dependency order.

## What survives teardown

Each environment is fully torn down between runs, including the database (no snapshot, no backups). Afterwards:

- **CloudWatch metrics stay**, queryable by the deleted resources' names: ALB `TargetResponseTime` (p95/p99),
  request counts and 5xx counts, RDS CPU, connections and read/write latency, EC2 and Auto Scaling metrics.
  CloudWatch keeps 1-minute data for 15 days, 5-minute data for 63 days, and hourly data for 15 months.
- **Performance Insights doesn't**: its history is deleted with the database instance. Look at it, or export it,
  before tearing down.
- **The k6 summary** (client-side p95/p99) is wherever k6 ran.

## Not done yet

- **Nothing runs on the instances.** Deploying the Api and GameHost is the next step. Until then the ALB health checks fail, so
  `UseLoadBalancerHealthCheck` stays `false` to stop the group replacing instances for it.
- **The Api needs a `/health` endpoint** returning 200. It also calls `UseHttpsRedirection()`, which would redirect
  the ALB's plain-HTTP requests, health checks included.
- **The schema** (`db/init.sql`) isn't applied to the RDS database.
- **HTTPS** needs a domain and an ACM certificate on the listener.
