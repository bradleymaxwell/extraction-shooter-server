using Amazon.CDK;
using Amazon.CDK.AWS.AutoScaling;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.ElasticLoadBalancingV2;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.SQS;
using Constructs;
using ExtractionShooter.Server.Services.Matches;
using HealthCheck = Amazon.CDK.AWS.ElasticLoadBalancingV2.HealthCheck;

namespace ExtractionShooter.Server.Infrastructure;

public class ApplicationStackProps : StackProps
{
    public required IVpc Vpc { get; init; }

    /// <summary>Subnets the instances run in: no internet route, AWS services through the network stack's VPC endpoints.</summary>
    public required SubnetSelection Subnets { get; init; }

    /// <summary>The database the Api and GameHost connect to; both may read its credentials.</summary>
    public required DatabaseInstance Database { get; init; }

    /// <summary>Port the Api listens on, on each instance (the ASP.NET image default is 8080).</summary>
    public int ApiPort { get; init; } = 8080;

    /// <summary>Path the ALB checks on each Api instance; must return 200.</summary>
    public string ApiHealthCheckPath { get; init; } = "/health";

    /// <summary>
    /// Whether the Api's Auto Scaling group also replaces instances that fail the ALB health check. Keep false until
    /// the Api is deployed on the instances, otherwise the group keeps replacing instances that have nothing to serve.
    /// </summary>
    public bool UseLoadBalancerHealthCheck { get; init; } = false;

    /// <summary>Most instances each group may scale out to. At least 2, so rolling updates can keep one in service.</summary>
    public int ApiMaxInstances { get; init; } = 4;
    public int GameHostMaxInstances { get; init; } = 4;

    /// <summary>
    /// Instance size range for both groups. Spot capacity is picked from every current-generation type that fits.
    /// </summary>
    public int MinVCpus { get; init; } = 2;
    public int MaxVCpus { get; init; } = 4;
    public int MinMemoryMiB { get; init; } = 4096;

    /// <summary>Average CPU % each group scales out and in to hold.</summary>
    public int TargetCpuUtilization { get; init; } = 60;
}

/// <summary>
/// The compute and messaging: the Api behind an internet-facing ALB, the GameHost, each an Auto Scaling group of Spot
/// instances starting at one, and the create-match SQS queue between them. Each group only launches into
/// <see cref="ApplicationStackProps.Subnets"/>, so with a single-AZ network it never scales into the second AZ.
/// </summary>
public class ApplicationStack : Stack
{
    // The server looks queues up by name, so the queue is named from the server's own constant.
    private const string CreateMatchQueueName = CreateMatchMessage.Queue;
    private const string CreateMatchDeadLetterQueueName = $"{CreateMatchMessage.Queue}-dlq";
    private readonly ApplicationStackProps _props;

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

        // Api: behind the ALB, the only thing the internet can reach.
        var api = CreateSpotGroup(
            "Api",
            props.ApiMaxInstances,
            props.UseLoadBalancerHealthCheck
                ? HealthChecks.WithAdditionalChecks(new AdditionalHealthChecksOptions
                {
                    AdditionalTypes = [AdditionalHealthCheckType.ELB],
                    GracePeriod = Duration.Minutes(2)
                })
                : HealthChecks.Ec2(new Ec2HealthChecksOptions { GracePeriod = Duration.Minutes(2) }));
        createMatchQueue.GrantSendMessages(api.Role);

        var loadBalancer = new ApplicationLoadBalancer(this, "LoadBalancer", new ApplicationLoadBalancerProps
        {
            LoadBalancerName = "extraction-shooter-api",
            Vpc = props.Vpc,
            InternetFacing = true,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PUBLIC }
        });
        
        var listener = loadBalancer.AddListener("Http", new BaseApplicationListenerProps
        {
            Port = 80,
            Open = true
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

        // GameHost: no inbound traffic, it pulls create-match messages and runs the matches.
        var gameHost = CreateSpotGroup(
            "GameHost",
            props.GameHostMaxInstances,
            HealthChecks.Ec2(new Ec2HealthChecksOptions { GracePeriod = Duration.Minutes(2) }));
        createMatchQueue.GrantConsumeMessages(gameHost.Role);

        _ = new CfnOutput(this, "LoadBalancerUrl", new CfnOutputProps
        {
            Description = "Base URL of the Api",
            Value = $"http://{loadBalancer.LoadBalancerDnsName}"
        });
        _ = new CfnOutput(this, "ApiAutoScalingGroupName", new CfnOutputProps { Value = api.Group.AutoScalingGroupName });
        _ = new CfnOutput(this, "GameHostAutoScalingGroupName", new CfnOutputProps { Value = gameHost.Group.AutoScalingGroupName });
        _ = new CfnOutput(this, "CreateMatchQueueUrl", new CfnOutputProps { Value = createMatchQueue.QueueUrl });
    }

    private record SpotGroup(AutoScalingGroup Group, Role Role);

    /// <summary>
    /// An Auto Scaling group of Spot instances for one service, starting at one instance and scaling on CPU. Its
    /// instances may connect to the database and read its credentials.
    /// </summary>
    private SpotGroup CreateSpotGroup(string service, int maxInstances, HealthChecks healthChecks)
    {
        if (maxInstances < 2)
        {
            throw new ArgumentException($"{service}: max instances must be at least 2 so rolling updates can keep one instance in service.");
        }

        var resourceName = $"extraction-shooter-{service.ToLowerInvariant()}";

        // No SSH: connect with SSM Session Manager.
        var role = new Role(this, $"{service}InstanceRole", new RoleProps
        {
            AssumedBy = new ServicePrincipal("ec2.amazonaws.com"),
            ManagedPolicies = [ManagedPolicy.FromAwsManagedPolicyName("AmazonSSMManagedInstanceCore")]
        });
        
        var securityGroup = new SecurityGroup(this, $"{service}SecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = $"{resourceName}-instances",
            Description = $"{service} instances",
            Vpc = _props.Vpc,
            AllowAllOutbound = true
        });
        
        var launchTemplate = new LaunchTemplate(this, $"{service}LaunchTemplate", new LaunchTemplateProps
        {
            LaunchTemplateName = resourceName,
            MachineImage = MachineImage.LatestAmazonLinux2023(),
            Role = role,
            SecurityGroup = securityGroup,
            RequireImdsv2 = true,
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
            MinCapacity = 1,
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
                            InstanceGenerations = ["current"],
                            // Burstable (t-family) instances throttle once their CPU credits run out, which skews load tests.
                            BurstablePerformance = "excluded"
                        }
                    }
                ]
            },
            // Replace a Spot instance as soon as AWS flags it at elevated risk of interruption, before the 2-minute notice.
            CapacityRebalance = true,
            HealthChecks = healthChecks,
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

        // Database: Postgres port from these instances, and read access to its generated credentials. The rule is
        // created here rather than with AllowDefaultPortFrom, which would put it in the database stack and make that
        // stack depend on this one (a cycle).
        _ = new CfnSecurityGroupIngress(this, $"DatabaseFrom{service}", new CfnSecurityGroupIngressProps
        {
            GroupId = _props.Database.Connections.SecurityGroups[0].SecurityGroupId,
            SourceSecurityGroupId = securityGroup.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = DatabaseStack.Port,
            ToPort = DatabaseStack.Port,
            Description = $"Postgres from the {service} instances"
        });
        _props.Database.Secret!.GrantRead(role);

        return new SpotGroup(group, role);
    }
}
