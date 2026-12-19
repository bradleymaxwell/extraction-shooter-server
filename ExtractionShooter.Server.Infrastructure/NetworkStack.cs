using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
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
        // Interface endpoints are billed per hour per AZ, so they go only where the instances are.
        AddInterfaceEndpoint("Sqs", InterfaceVpcEndpointAwsService.SQS); // match queue
        AddInterfaceEndpoint("SecretsManager", InterfaceVpcEndpointAwsService.SECRETS_MANAGER); // database credentials
        AddInterfaceEndpoint("Ssm", InterfaceVpcEndpointAwsService.SSM); // Session Manager (no SSH)
        AddInterfaceEndpoint("SsmMessages", InterfaceVpcEndpointAwsService.SSM_MESSAGES);
        AddInterfaceEndpoint("Ec2Messages", InterfaceVpcEndpointAwsService.EC2_MESSAGES);
    }

    private void AddInterfaceEndpoint(string id, InterfaceVpcEndpointAwsService service)
    {
        // Open (the default) lets anything in the VPC reach the endpoint on 443.
        Vpc.AddInterfaceEndpoint(id, new InterfaceVpcEndpointOptions
        {
            Service = service,
            Subnets = ApplicationSubnets
        });
    }
}
