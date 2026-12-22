using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.CustomResources;
using Constructs;

namespace ExtractionShooter.Server.Infrastructure;

public class NetworkStackProps : StackProps
{
    /// <summary>The VPC's CIDR block. Subnets are /20s carved from its start.</summary>
    public string VpcCidr { get; init; } = "10.0.0.0/16";

    /// <summary>
    /// Run the instances, the database and the VPC endpoints in the first AZ only: lower latency between them, at the
    /// cost of surviving an AZ outage. Fine for load tests that run for an hour or two; turn off for prod.
    /// </summary>
    public bool SingleAz { get; init; } = true;
}

/// <summary>
/// VPC across two AZs with a public, an application and a database subnet in each. Only the ALB faces the internet:
/// there is no NAT gateway, so the application subnets have no internet route at all, and reach the AWS services they
/// use through VPC endpoints instead.
/// </summary>
/// <remarks>
/// The ALB and the RDS subnet group both require subnets in two AZs, so the second AZ's subnets exist even when
/// everything runs in the first. They hold nothing.
/// </remarks>
public class NetworkStack : Stack
{
    private const string ApplicationSubnetGroup = "application";
    private const string DatabaseSubnetGroup = "database";

    public Vpc Vpc { get; }

    /// <summary>Where the application's instances run: the first AZ's application subnet, or all of them.</summary>
    public SubnetSelection ApplicationSubnets { get; }

    /// <summary>The database's subnet group: always the database subnets in both AZs, as RDS requires.</summary>
    public SubnetSelection DatabaseSubnets { get; }

    /// <summary>The AZ everything runs in when <see cref="NetworkStackProps.SingleAz"/>; otherwise null.</summary>
    public string? PinnedAvailabilityZone { get; }

    /// <summary>
    /// Shared by the interface endpoints. It allows no inbound traffic here: the stacks whose instances call AWS add
    /// HTTPS from their own security groups.
    /// </summary>
    public SecurityGroup EndpointSecurityGroup { get; }

    /// <summary>
    /// The region's S3 prefix list, the destination of the S3 gateway endpoint's route, for HTTPS egress rules to S3.
    /// </summary>
    public string S3PrefixListId { get; }

    public NetworkStack(Construct scope, string id, NetworkStackProps props) : base(scope, id, props)
    {
        Vpc = new Vpc(this, "Vpc", new VpcProps
        {
            VpcName = "extraction-shooter-vpc",
            IpAddresses = IpAddresses.Cidr(props.VpcCidr),
            MaxAzs = 2,
            NatGateways = 0,
            SubnetConfiguration =
            [
                // The ALB only. Nothing else gets a public IP.
                new SubnetConfiguration { Name = "public", SubnetType = SubnetType.PUBLIC, CidrMask = 20, MapPublicIpOnLaunch = false },
                new SubnetConfiguration { Name = ApplicationSubnetGroup, SubnetType = SubnetType.PRIVATE_ISOLATED, CidrMask = 20 },
                new SubnetConfiguration { Name = DatabaseSubnetGroup, SubnetType = SubnetType.PRIVATE_ISOLATED, CidrMask = 20 }
            ]
        });

        var applicationSubnets = Vpc.SelectSubnets(new SubnetSelection { SubnetGroupName = ApplicationSubnetGroup }).Subnets;
        ApplicationSubnets = props.SingleAz
            ? new SubnetSelection { Subnets = [applicationSubnets[0]] }
            : new SubnetSelection { SubnetGroupName = ApplicationSubnetGroup };
        DatabaseSubnets = new SubnetSelection { SubnetGroupName = DatabaseSubnetGroup };
        PinnedAvailabilityZone = props.SingleAz ? applicationSubnets[0].AvailabilityZone : null;

        // AWS services the instances call, reached without the internet. With private DNS on (the default), the SDKs
        // and agents use the services' usual hostnames and resolve them to these endpoints.
        // S3 (gateway endpoint, free): dnf package repos for Amazon Linux 2023, and later deployment artifacts.
        Vpc.AddGatewayEndpoint("S3", new GatewayVpcEndpointOptions
        {
            Service = GatewayVpcEndpointAwsService.S3,
            Subnets = [ApplicationSubnets]
        });
        // The prefix list ID differs per region and CloudFormation can't look it up, so a one-off SDK call does.
        var s3PrefixList = new AwsCustomResource(this, "S3PrefixList", new AwsCustomResourceProps
        {
            OnUpdate = new AwsSdkCall
            {
                Service = "EC2",
                Action = "describeManagedPrefixLists",
                Parameters = new Dictionary<string, object>
                {
                    ["Filters"] = new[] { new Dictionary<string, object> { ["Name"] = "prefix-list-name", ["Values"] = new[] { $"com.amazonaws.{Region}.s3" } } }
                },
                PhysicalResourceId = PhysicalResourceId.Of($"s3-prefix-list-{Region}"),
                OutputPaths = ["PrefixLists.0.PrefixListId"]
            },
            Policy = AwsCustomResourcePolicy.FromSdkCalls(new SdkCallsPolicyOptions { Resources = AwsCustomResourcePolicy.ANY_RESOURCE }),
            InstallLatestAwsSdk = false
        });
        S3PrefixListId = s3PrefixList.GetResponseField("PrefixLists.0.PrefixListId");

        // Interface endpoints are billed per hour per AZ, so they go only where the instances are.
        EndpointSecurityGroup = new SecurityGroup(this, "EndpointSecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = "extraction-shooter-vpc-endpoints",
            Description = "Interface VPC endpoints - HTTPS from the instances that use them",
            Vpc = Vpc,
            // Endpoints only answer requests; replies leave through the inbound rule's connection tracking.
            AllowAllOutbound = false
        });
        AddInterfaceEndpoint("Sqs", InterfaceVpcEndpointAwsService.SQS); // match queue
        AddInterfaceEndpoint("Ssm", InterfaceVpcEndpointAwsService.SSM); // Session Manager (no SSH)
        AddInterfaceEndpoint("SsmMessages", InterfaceVpcEndpointAwsService.SSM_MESSAGES);
        AddInterfaceEndpoint("Ec2Messages", InterfaceVpcEndpointAwsService.EC2_MESSAGES);
        AddInterfaceEndpoint("SecretsManager", InterfaceVpcEndpointAwsService.SECRETS_MANAGER); // admin login, for the database setup
        // CloudWatch metrics (the Api's queue time). Monitoring, not the project itself, so tagged out of its cost.
        var monitoring = AddInterfaceEndpoint("Monitoring", InterfaceVpcEndpointAwsService.CLOUDWATCH_MONITORING);
        Amazon.CDK.Tags.Of(monitoring).Add(CostScope.Key, CostScope.Monitoring);
    }

    private InterfaceVpcEndpoint AddInterfaceEndpoint(string id, InterfaceVpcEndpointAwsService service)
    {
        return Vpc.AddInterfaceEndpoint(id, new InterfaceVpcEndpointOptions
        {
            Service = service,
            Subnets = ApplicationSubnets,
            SecurityGroups = [EndpointSecurityGroup],
            // Not open to the whole VPC: only the instance security groups given access get in.
            Open = false
        });
    }
}
