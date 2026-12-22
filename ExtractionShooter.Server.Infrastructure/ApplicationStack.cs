using Amazon.CDK;
using Amazon.CDK.AWS.AutoScaling;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.ElasticLoadBalancingV2;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.S3;
using Amazon.CDK.AWS.SQS;
using Constructs;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Metrics;
using HealthCheck = Amazon.CDK.AWS.ElasticLoadBalancingV2.HealthCheck;

namespace ExtractionShooter.Server.Infrastructure;

public class ApplicationStackProps : StackProps
{
    public required IVpc Vpc { get; init; }

    /// <summary>Subnets the instances run in: no internet route, AWS services through the network stack's VPC endpoints.</summary>
    public required SubnetSelection Subnets { get; init; }

    /// <summary>The database's security group: each service's instances are let in on the Postgres port.</summary>
    public required ISecurityGroup DatabaseSecurityGroup { get; init; }

    /// <summary>The database: each service's instances may log in (IAM authentication) as that service's role only.</summary>
    public required DatabaseInstance Database { get; init; }

    /// <summary>The interface endpoints' security group: each service's instances are let in on HTTPS.</summary>
    public required ISecurityGroup EndpointSecurityGroup { get; init; }

    /// <summary>The region's S3 prefix list, for HTTPS to S3 through the gateway endpoint.</summary>
    public required string S3PrefixListId { get; init; }

    /// <summary>The pipeline's artifacts bucket: each instance downloads its service's build from it at boot.</summary>
    public required IBucket ArtifactsBucket { get; init; }

    /// <summary>
    /// Which build the instances run: "latest" (the newest one the pipeline published) or a commit id, to rerun a past
    /// build. Only read at boot, so a new build reaches running instances on the next instance refresh or redeploy.
    /// </summary>
    public string BuildVersion { get; init; } = "latest";

    /// <summary>Port the Api listens on, on each instance (the ASP.NET image default is 8080).</summary>
    public int ApiPort { get; init; } = 8080;

    /// <summary>Path the ALB checks on each Api instance; must return 200.</summary>
    public string ApiHealthCheckPath { get; init; } = "/health";

    /// <summary>
    /// Whether the Api's Auto Scaling group also replaces instances that fail the ALB health check. Keep false until
    /// the Api is deployed on the instances, otherwise the group keeps replacing instances that have nothing to serve.
    /// </summary>
    public bool UseLoadBalancerHealthCheck { get; init; } = false;

    /// <summary>
    /// Instances each group starts with and never goes below: at least two, so losing a Spot instance never takes a service
    /// down. An Api instance (2 vCPUs) handles about 8k players at the CPU target. Five start a 50k player ramp far enough
    /// ahead that scaling, which takes about 5 minutes, keeps up.
    /// </summary>
    public int ApiMinInstances { get; init; } = 5;
    public int GameHostMinInstances { get; init; } = 2;

    /// <summary>
    /// Most instances each group may scale out to. At least 2, so rolling updates can keep one in service. The account's
    /// Spot vCPU limit (32 by default) applies to both groups together.
    /// </summary>
    public int ApiMaxInstances { get; init; } = 8;
    public int GameHostMaxInstances { get; init; } = 4;

    /// <summary>
    /// Instance size range for both groups. Spot capacity is picked from every type that fits.
    /// </summary>
    public int MinVCpus { get; init; } = 2;
    public int MaxVCpus { get; init; } = 4;
    public int MinMemoryMiB { get; init; } = 4096;

    /// <summary>Average CPU % each group scales out and in to hold.</summary>
    public int TargetCpuUtilization { get; init; } = 60;
}

/// <summary>
/// The compute and messaging: the Api behind an internet-facing ALB, the GameHost, each an Auto Scaling group of Spot
/// instances, and the create-match SQS queue between them. Each group only launches into
/// <see cref="ApplicationStackProps.Subnets"/>, so with a single-AZ network it never scales into the second AZ.
/// </summary>
public class ApplicationStack : Stack
{
    // The server looks queues up by name, so the queue is named from the server's own constant.
    private const string CreateMatchQueueName = CreateMatchMessage.Queue;
    private const string CreateMatchDeadLetterQueueName = $"{CreateMatchMessage.Queue}-dlq";
    private readonly ApplicationStackProps _props;

    /// <summary>The Api's public address: the ALB.</summary>
    public string BaseUrl { get; }

    /// <summary>
    /// The ALB's. It allows no inbound traffic here: whatever should reach the Api adds itself (see
    /// <see cref="LoadTestStack"/>), so nothing else can use up the servers during a load test.
    /// </summary>
    public ISecurityGroup LoadBalancerSecurityGroup { get; }

    public ApplicationStack(Construct scope, string id, ApplicationStackProps props) : base(scope, id, props)
    {
        _props = props;

        // Queue: the Api publishes create-match messages, the GameHost fleet consumes them. A message that fails 5
        // times moves to the dead-letter queue.
        var createMatchDeadLetterQueue = new Queue(this, "CreateMatchDeadLetterQueue", new QueueProps
        {
            QueueName = CreateMatchDeadLetterQueueName,
            RetentionPeriod = Duration.Days(14)
        });
        
        var createMatchQueue = new Queue(this, "CreateMatchQueue", new QueueProps
        {
            QueueName = CreateMatchQueueName,
            DeadLetterQueue = new DeadLetterQueue { Queue = createMatchDeadLetterQueue, MaxReceiveCount = 5 }
        });

        // Api: behind the ALB, the only thing with a public address. Inbound is the app port from the ALB only (added
        // by AddTargets below); replies to the ALB go back out through connection tracking, so there is no outbound
        // rule to the ALB. It publishes create-match messages (SendMessageBatch is authorised by sqs:SendMessage).
        var api = CreateSpotGroup(
            "Api",
            "ExtractionShooter.Server.Api",
            new Dictionary<string, string>
            {
                ["ASPNETCORE_URLS"] = $"http://+:{props.ApiPort}"
            },
            props.ApiMinInstances,
            props.ApiMaxInstances,
            DatabaseStack.ApiUser,
            new PolicyStatement(new PolicyStatementProps
            {
                Actions = ["sqs:GetQueueUrl", "sqs:SendMessage"],
                Resources = [createMatchQueue.QueueArn]
            }),
            props.UseLoadBalancerHealthCheck
                ? HealthChecks.WithAdditionalChecks(new AdditionalHealthChecksOptions
                {
                    AdditionalTypes = [AdditionalHealthCheckType.ELB],
                    GracePeriod = Duration.Minutes(2)
                })
                : HealthChecks.Ec2(new Ec2HealthChecksOptions { GracePeriod = Duration.Minutes(2) }));

        var loadBalancer = new ApplicationLoadBalancer(this, "LoadBalancer", new ApplicationLoadBalancerProps
        {
            LoadBalancerName = "extraction-shooter-api",
            Vpc = props.Vpc,
            InternetFacing = true,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PUBLIC }
        });
        
        LoadBalancerSecurityGroup = loadBalancer.Connections.SecurityGroups[0];

        var listener = loadBalancer.AddListener("Http", new BaseApplicationListenerProps
        {
            Port = 80,
            // Not open to the internet: see LoadBalancerSecurityGroup. For real players, open it here.
            Open = false
        });
        
        // Also lets the ALB reach the Api instances on the app port.
        listener.AddTargets("Api", new AddApplicationTargetsProps
        {
            TargetGroupName = "extraction-shooter-api",
            Port = props.ApiPort,
            Protocol = ApplicationProtocol.HTTP,
            Targets = [api.Group],
            // Spot instances get a 2-minute interruption notice; drain well within it (default is 300s).
            DeregistrationDelay = Duration.Seconds(30),
            HealthCheck = new HealthCheck
            {
                Path = props.ApiHealthCheckPath,
                Interval = Duration.Seconds(15),
                HealthyThresholdCount = 2,
                UnhealthyThresholdCount = 3,
                HealthyHttpCodes = "200"
            }
        });

        // GameHost: no inbound traffic. It receives create-match messages, runs the matches, and deletes each message
        // once its match has started.
        var gameHost = CreateSpotGroup(
            "GameHost",
            "ExtractionShooter.Server.GameHost",
            new Dictionary<string, string>
            {
                // Only its /health endpoint listens, and only for checks from the instance itself.
                ["ASPNETCORE_URLS"] = "http://127.0.0.1:8080"
            },
            props.GameHostMinInstances,
            props.GameHostMaxInstances,
            DatabaseStack.GameHostUser,
            new PolicyStatement(new PolicyStatementProps
            {
                Actions = ["sqs:GetQueueUrl", "sqs:ReceiveMessage", "sqs:DeleteMessage"],
                Resources = [createMatchQueue.QueueArn]
            }),
            HealthChecks.Ec2(new Ec2HealthChecksOptions { GracePeriod = Duration.Minutes(2) }));

        BaseUrl = $"http://{loadBalancer.LoadBalancerDnsName}";
        _ = new CfnOutput(this, "LoadBalancerUrl", new CfnOutputProps
        {
            Description = "Base URL of the Api",
            Value = BaseUrl
        });
        _ = new CfnOutput(this, "ApiAutoScalingGroupName", new CfnOutputProps { Value = api.Group.AutoScalingGroupName });
        _ = new CfnOutput(this, "GameHostAutoScalingGroupName", new CfnOutputProps { Value = gameHost.Group.AutoScalingGroupName });
        _ = new CfnOutput(this, "CreateMatchQueueUrl", new CfnOutputProps { Value = createMatchQueue.QueueUrl });
    }

    private record SpotGroup(AutoScalingGroup Group, Role Role);

    /// <summary>
    /// An Auto Scaling group of Spot instances for one service, starting at <paramref name="minInstances"/> and scaling on CPU.
    /// </summary>
    /// <remarks>
    /// The instances' role can log in to the database as <paramref name="databaseUser"/> only (IAM authentication), do
    /// what <paramref name="queueAccess"/> allows, read its own service's builds, and use SSM (Session Manager). Their security group allows no inbound traffic, and outbound only Postgres
    /// to the database and HTTPS to the VPC endpoints and S3: security groups are stateful, so replies to traffic that
    /// was let in need no outbound rule.
    /// </remarks>
    private SpotGroup CreateSpotGroup(
        string service,
        string executable,
        Dictionary<string, string> environment,
        int minInstances,
        int maxInstances,
        string databaseUser,
        PolicyStatement queueAccess,
        HealthChecks healthChecks)
    {
        if (maxInstances < 2)
        {
            throw new ArgumentException($"{service}: max instances must be at least 2 so rolling updates can keep one instance in service.");
        }

        var resourceName = $"extraction-shooter-{service.ToLowerInvariant()}";

        // No SSH: connect with SSM Session Manager, which needs the SSM managed policy.
        var role = new Role(this, $"{service}InstanceRole", new RoleProps
        {
            RoleName = $"{resourceName}-instances",
            AssumedBy = new ServicePrincipal("ec2.amazonaws.com"),
            ManagedPolicies = [ManagedPolicy.FromAwsManagedPolicyName("AmazonSSMManagedInstanceCore")]
        });
        role.AddToPolicy(queueAccess);
        // rds-db:connect for this one database user: lets the instances sign login tokens for it, and no other user.
        _props.Database.GrantConnect(role, databaseUser);
        // Custom metrics (MetricsService), to their own namespace only. PutMetricData has no resource ARN to scope to.
        role.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["cloudwatch:PutMetricData"],
            Resources = ["*"],
            Conditions = new Dictionary<string, object>
            {
                ["StringEquals"] = new Dictionary<string, object> { ["cloudwatch:namespace"] = MetricsService.Namespace }
            }
        }));
        // Its own service's builds only, and nothing else in the bucket (not even listing it).
        var buildsKey = service.ToLowerInvariant();
        role.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["s3:GetObject"],
            Resources =
            [
                _props.ArtifactsBucket.ArnForObjects($"{BuildPipelineStack.LatestPrefix}/{buildsKey}.tar.gz"),
                _props.ArtifactsBucket.ArnForObjects($"{BuildPipelineStack.BuildsPrefix}/{buildsKey}/*")
            ]
        }));

        var securityGroup = new SecurityGroup(this, $"{service}SecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = $"{resourceName}-instances",
            Description = $"{service} instances",
            Vpc = _props.Vpc,
            AllowAllOutbound = false
        });
        securityGroup.AddEgressRule(Peer.SecurityGroupId(_props.DatabaseSecurityGroup.SecurityGroupId), Port.Tcp(DatabaseStack.Port), "Postgres");
        securityGroup.AddEgressRule(Peer.SecurityGroupId(_props.EndpointSecurityGroup.SecurityGroupId), Port.Tcp(443), "AWS APIs through the VPC endpoints");
        securityGroup.AddEgressRule(Peer.PrefixList(_props.S3PrefixListId), Port.Tcp(443), "S3 through the gateway endpoint (dnf repos, deployments)");

        // The matching inbound rules on the database and the endpoints. Created here, in this stack, because rules
        // created on their side would make those stacks depend on this one (a cycle).
        _ = new CfnSecurityGroupIngress(this, $"DatabaseFrom{service}", new CfnSecurityGroupIngressProps
        {
            GroupId = _props.DatabaseSecurityGroup.SecurityGroupId,
            SourceSecurityGroupId = securityGroup.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = DatabaseStack.Port,
            ToPort = DatabaseStack.Port,
            Description = $"Postgres from the {service} instances"
        });
        _ = new CfnSecurityGroupIngress(this, $"EndpointsFrom{service}", new CfnSecurityGroupIngressProps
        {
            GroupId = _props.EndpointSecurityGroup.SecurityGroupId,
            SourceSecurityGroupId = securityGroup.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = 443,
            ToPort = 443,
            Description = $"HTTPS from the {service} instances"
        });

        var launchTemplate = new LaunchTemplate(this, $"{service}LaunchTemplate", new LaunchTemplateProps
        {
            LaunchTemplateName = resourceName,
            MachineImage = MachineImage.LatestAmazonLinux2023(),
            UserData = CreateUserData(resourceName, buildsKey, executable, databaseUser, environment),
            Role = role,
            SecurityGroup = securityGroup,
            RequireImdsv2 = true,
            // CPU every minute instead of every 5, so scaling reacts in time.
            DetailedMonitoring = true,
            // Lets a container on the instance reach the metadata service (for its AWS credentials).
            HttpPutResponseHopLimit = 2
        });

        // Spot only. Desired capacity is left unset on purpose: it starts at the minimum, and setting it here would
        // reset whatever the scaling policy chose on every deploy.
        var group = new AutoScalingGroup(this, $"{service}AutoScalingGroup", new AutoScalingGroupProps
        {
            AutoScalingGroupName = resourceName,
            Vpc = _props.Vpc,
            VpcSubnets = _props.Subnets,
            MinCapacity = minInstances,
            MaxCapacity = maxInstances,
            MixedInstancesPolicy = new MixedInstancesPolicy
            {
                InstancesDistribution = new InstancesDistribution
                {
                    OnDemandBaseCapacity = 0,
                    OnDemandPercentageAboveBaseCapacity = 0,
                    SpotAllocationStrategy = SpotAllocationStrategy.PRICE_CAPACITY_OPTIMIZED
                },
                LaunchTemplate = launchTemplate,
                LaunchTemplateOverrides =
                [
                    // Attribute-based selection: every matching type is a Spot candidate, which keeps interruptions
                    // and "no capacity" failures rare (more so in a single AZ). The AMI's architecture (x86_64) narrows
                    // the types further.
                    new LaunchTemplateOverrides
                    {
                        InstanceRequirements = new CfnAutoScalingGroup.InstanceRequirementsProperty
                        {
                            VCpuCount = new CfnAutoScalingGroup.VCpuCountRequestProperty { Min = _props.MinVCpus, Max = _props.MaxVCpus },
                            MemoryMiB = new CfnAutoScalingGroup.MemoryMiBRequestProperty { Min = _props.MinMemoryMiB },
                            // Previous generations (m5, c5a, m6i) are often the cheapest Spot capacity.
                            InstanceGenerations = ["current", "previous"],
                            // Burstable (t-family) instances throttle once their CPU credits run out, which skews load tests.
                            BurstablePerformance = "excluded",
                            // Flex instances (c7i-flex, m7i-flex) aren't burstable by that definition but only sustain
                            // about 40% of their CPU, with the same effect. The 4th generation and older are much slower
                            // per vCPU.
                            ExcludedInstanceTypes = ["*flex*", "m4.*", "c4.*", "r4.*", "m3.*", "c3.*", "r3.*", "i2.*"]
                        }
                    }
                ]
            },
            // Replace a Spot instance as soon as AWS flags it at elevated risk of interruption, before the 2-minute notice.
            CapacityRebalance = true,
            HealthChecks = healthChecks,
            // Instance counts, for the dashboard. Free.
            GroupMetrics = [GroupMetrics.All()],
            UpdatePolicy = UpdatePolicy.RollingUpdate(new RollingUpdateOptions
            {
                MinInstancesInService = 1,
                MaxBatchSize = 1
            })
        });

        group.ScaleOnCpuUtilization($"{service}CpuScaling", new CpuUtilizationScalingProps
        {
            TargetUtilizationPercent = _props.TargetCpuUtilization
        });

        return new SpotGroup(group, role);
    }

    /// <summary>
    /// Boot script: downloads the service's build from the artifacts bucket (through the S3 gateway endpoint) and runs
    /// it as a systemd service, configured by environment variables. Logs: <c>journalctl -u {name}</c> through Session
    /// Manager; the boot script's own in <c>/var/log/cloud-init-output.log</c>.
    /// </summary>
    private UserData CreateUserData(
        string name,
        string buildsKey,
        string executable,
        string databaseUser,
        Dictionary<string, string> environment)
    {
        var key = _props.BuildVersion == "latest"
            ? $"{BuildPipelineStack.LatestPrefix}/{buildsKey}.tar.gz"
            : $"{BuildPipelineStack.BuildsPrefix}/{buildsKey}/{_props.BuildVersion}.tar.gz";
        var installDirectory = $"/opt/{name}";

        var settings = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["AWS_REGION"] = Region,
            // IAM authentication: no password, the app signs a short-lived token as this user (GameServiceSetup).
            // Require encrypts but doesn't check the server's certificate; VerifyFull needs the RDS CA bundle.
            // The pool is capped so that both groups at their maximum (12 instances) stay under the database's connection
            // limit, roughly 1,700 on a 16 GiB database, and on an 8 GiB one too (800).
            // No Reset On Close skips the DISCARD ALL before a pooled connection is reused, about 5% of the database's load
            // at 20k players. Safe while nothing leaves state on a connection: no temp tables, session settings or
            // session-level advisory locks (the matchmaking lock is transaction-scoped).
            ["ConnectionStrings__Postgres"] =
                $"Host={_props.Database.DbInstanceEndpointAddress};Port={DatabaseStack.Port};" +
                $"Database={DatabaseStack.DatabaseName};Username={databaseUser};SSL Mode=Require;Maximum Pool Size=60;No Reset On Close=true",
            ["Postgres__UseIamAuthentication"] = "true",
            // Queue times and match counts to CloudWatch, for the dashboard.
            ["Metrics__Enabled"] = "true"
        };
        foreach (var (variable, value) in environment)
        {
            settings[variable] = value;
        }

        var userData = UserData.ForLinux();
        userData.AddCommands(
            "set -euo pipefail",
            // .NET needs ICU, which the AMI may not have. From the AL2023 repos, through the S3 gateway endpoint.
            "dnf install -y libicu",
            "useradd --system --no-create-home --shell /sbin/nologin extraction-shooter",
            $"mkdir -p {installDirectory} /etc/extraction-shooter",
            $"aws s3 cp 's3://{_props.ArtifactsBucket.BucketName}/{key}' /tmp/build.tar.gz --region {Region}",
            $"tar -xzf /tmp/build.tar.gz -C {installDirectory}",
            "rm /tmp/build.tar.gz",
            $"echo \"Build: $(cat {installDirectory}/version.txt)\"",
            $"cat > /etc/extraction-shooter/{name}.env <<'EOF'\n" +
                string.Join("\n", settings.Select(setting => $"{setting.Key}={setting.Value}")) +
                "\nEOF",
            $"chmod 640 /etc/extraction-shooter/{name}.env",
            $"cat > /etc/systemd/system/{name}.service <<'EOF'\n" +
                "[Unit]\n" +
                $"Description={name}\n" +
                "After=network-online.target\n" +
                "Wants=network-online.target\n" +
                "\n" +
                "[Service]\n" +
                "User=extraction-shooter\n" +
                $"WorkingDirectory={installDirectory}\n" +
                $"ExecStart={installDirectory}/{executable}\n" +
                $"EnvironmentFile=/etc/extraction-shooter/{name}.env\n" +
                // A writable home for .NET's own files, owned by the service user.
                "StateDirectory=extraction-shooter\n" +
                "Environment=HOME=/var/lib/extraction-shooter\n" +
                "Restart=always\n" +
                "RestartSec=5\n" +
                // One socket per connection: the default 1024 would cap concurrent connections under load.
                "LimitNOFILE=65536\n" +
                // Within the 2-minute Spot interruption notice.
                "TimeoutStopSec=30\n" +
                "\n" +
                "[Install]\n" +
                "WantedBy=multi-user.target\n" +
                "EOF",
            "systemctl daemon-reload",
            $"systemctl enable --now {name}");
        return userData;
    }
}
