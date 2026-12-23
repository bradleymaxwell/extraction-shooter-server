using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.S3;
using Amazon.CDK.AWS.S3.Assets;
using Constructs;

namespace ExtractionShooter.Server.Infrastructure;

public class LoadTestStackProps : StackProps
{
    /// <summary>The Api's address to test: the ALB's public URL.</summary>
    public required string BaseUrl { get; init; }

    /// <summary>The ALB's security group, which this stack opens to the k6 instance only.</summary>
    public required ISecurityGroup LoadBalancerSecurityGroup { get; init; }

    /// <summary>Where results go, under <see cref="LoadTestStack.ResultsPrefix"/>: a bucket that outlives the run.</summary>
    public required IBucket ResultsBucket { get; init; }

    /// <summary>
    /// Not burstable: k6 running out of CPU credits would show up as server latency. Memory depends on the number of
    /// parties, about 0.6 MiB each (6 GiB for 20k players), not on the length of the run: see the Loadtest project's
    /// ec2/run.sh. 32 GiB is enough for more than 60k players.
    /// </summary>
    public InstanceType InstanceType { get; init; } = InstanceType.Of(InstanceClass.R7A, InstanceSize.XLARGE);

    /// <summary>
    /// Spot costs about a fifth of on-demand, but if AWS takes the instance back the run ends there, with the measurements
    /// so far in S3. Off by default: an m5.2xlarge and an r7a.xlarge were both lost within 20 minutes.
    /// </summary>
    public bool Spot { get; init; }
}

/// <summary>
/// The machine that runs k6 (ExtractionShooter.Server.Loadtest) against the environment. In its own VPC, so it reaches
/// the Api like a player does, through the ALB's public address, and has no route to the database or the instances.
/// Connect with Session Manager and run <c>loadtest</c>.
/// </summary>
public class LoadTestStack : Stack
{
    /// <summary>Each run's summary and output. Kept.</summary>
    public const string ResultsPrefix = "loadtest-results";

    /// <summary>Each run's measurements, only needed until they're summarized. The bucket deletes them after a few days.</summary>
    public const string RawPrefix = "loadtest-raw";

    // Pinned, so runs stay comparable. The checksum is from the release's checksums.txt: change both together.
    private const string K6Version = "v2.4.0";
    private const string K6Sha256 = "5a5ecf23529ccf93135bc7e5b0c1cd5126ecf5f2672e22eed1556a0ab74abb87";

    public LoadTestStack(Construct scope, string id, LoadTestStackProps props) : base(scope, id, props)
    {
        var vpc = new Vpc(this, "Vpc", new VpcProps
        {
            VpcName = "extraction-shooter-loadtest",
            MaxAzs = 1,
            NatGateways = 0,
            SubnetConfiguration = [new SubnetConfiguration { Name = "public", SubnetType = SubnetType.PUBLIC, CidrMask = 24 }]
        });

        var securityGroup = new SecurityGroup(this, "SecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = "extraction-shooter-loadtest",
            Description = "k6 instance: no inbound",
            Vpc = vpc,
            AllowAllOutbound = false
        });
        securityGroup.AddEgressRule(Peer.AnyIpv4(), Port.Tcp(80), "The Api, through its ALB");
        securityGroup.AddEgressRule(Peer.AnyIpv4(), Port.Tcp(443), "AWS APIs, package repos and the k6 download");

        var role = new Role(this, "Role", new RoleProps
        {
            RoleName = "extraction-shooter-loadtest",
            AssumedBy = new ServicePrincipal("ec2.amazonaws.com"),
            ManagedPolicies = [ManagedPolicy.FromAwsManagedPolicyName("AmazonSSMManagedInstanceCore")]
        });
        // Upload results, and nothing else in the bucket.
        role.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["s3:PutObject"],
            Resources =
            [
                props.ResultsBucket.ArnForObjects($"{ResultsPrefix}/*"),
                props.ResultsBucket.ArnForObjects($"{RawPrefix}/*")
            ]
        }));

        // The k6 scripts, uploaded on deploy from the working copy.
        var scripts = new Asset(this, "Scripts", new AssetProps
        {
            Path = "../ExtractionShooter.Server.Loadtest",
            Exclude = ["results", "*.md", "Dockerfile", ".dockerignore"]
        });
        scripts.GrantRead(role);

        var userData = UserData.ForLinux();
        userData.AddCommands(
            "set -euo pipefail",
            "dnf install -y unzip",
            $"curl -fsSL --retry 5 -o /tmp/k6.tar.gz https://github.com/grafana/k6/releases/download/{K6Version}/k6-{K6Version}-linux-amd64.tar.gz",
            $"echo '{K6Sha256}  /tmp/k6.tar.gz' | sha256sum --check",
            $"tar -xzf /tmp/k6.tar.gz -C /usr/local/bin --strip-components=1 k6-{K6Version}-linux-amd64/k6",
            $"aws s3 cp 's3://{scripts.S3BucketName}/{scripts.S3ObjectKey}' /tmp/scripts.zip --region {Region}",
            "mkdir -p /opt/loadtest",
            "unzip -q /tmp/scripts.zip -d /opt/loadtest",
            "chmod -R a+rX /opt/loadtest",
            "chmod a+x /opt/loadtest/ec2/*.sh",
            "rm /tmp/k6.tar.gz /tmp/scripts.zip",
            // Every player holds a connection, and the default range only has 28,000 ports per ALB address.
            "echo 'net.ipv4.ip_local_port_range = 1024 65535' > /etc/sysctl.d/90-loadtest.conf",
            "sysctl -q -p /etc/sysctl.d/90-loadtest.conf",
            "useradd --system --create-home --shell /sbin/nologin loadtest",
            "cat > /etc/loadtest.env <<'EOF'\n" +
                $"BASE_URL={props.BaseUrl}\n" +
                $"RESULTS_URL=s3://{props.ResultsBucket.BucketName}/{ResultsPrefix}\n" +
                $"RAW_URL=s3://{props.ResultsBucket.BucketName}/{RawPrefix}\n" +
                $"AWS_REGION={Region}\n" +
                "HOME=/home/loadtest\n" +
                "PATH=/usr/local/bin:/usr/bin:/bin\n" +
                "EOF",
            // Last: once the command exists, the instance is ready.
            "ln -s /opt/loadtest/ec2/loadtest.sh /usr/local/bin/loadtest");

        // Instance_ has no Spot option of its own, so it comes from a launch template, along with IMDSv2: the instance
        // can only have one template, and RequireImdsv2 would make its own.
        var launchTemplate = new CfnLaunchTemplate(this, "K6LaunchTemplate", new CfnLaunchTemplateProps
        {
            LaunchTemplateData = new CfnLaunchTemplate.LaunchTemplateDataProperty
            {
                MetadataOptions = new CfnLaunchTemplate.MetadataOptionsProperty { HttpTokens = "required" },
                InstanceMarketOptions = props.Spot
                    ? new CfnLaunchTemplate.InstanceMarketOptionsProperty { MarketType = "spot" }
                    : null
            }
        });

        var instance = new Instance_(this, "K6", new InstanceProps
        {
            InstanceName = "extraction-shooter-loadtest",
            InstanceType = props.InstanceType,
            MachineImage = MachineImage.LatestAmazonLinux2023(),
            Vpc = vpc,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PUBLIC },
            AssociatePublicIpAddress = true,
            SecurityGroup = securityGroup,
            Role = role,
            // Per-minute-or-better CPU, to check k6 itself wasn't the bottleneck.
            DetailedMonitoring = true,
            UserData = userData,
            // The boot script only runs once, so a new script, Api address or k6 version needs a new instance.
            UserDataCausesReplacement = true
        });
        ((CfnInstance)instance.Node.DefaultChild!).LaunchTemplate = new CfnInstance.LaunchTemplateSpecificationProperty
        {
            LaunchTemplateId = launchTemplate.Ref,
            Version = launchTemplate.AttrLatestVersionNumber
        };

        // The only way in to the Api. By public address, because the instance reaches the ALB from another VPC, over its
        // public side. The address lasts as long as the instance runs: after a stop and start, recreate this stack.
        _ = new CfnSecurityGroupIngress(this, "LoadBalancerFromK6", new CfnSecurityGroupIngressProps
        {
            GroupId = props.LoadBalancerSecurityGroup.SecurityGroupId,
            CidrIp = $"{instance.InstancePublicIp}/32",
            IpProtocol = "tcp",
            FromPort = 80,
            ToPort = 80,
            Description = "HTTP from the k6 instance"
        });

        _ = new CfnOutput(this, "Connect", new CfnOutputProps
        {
            Description = "Opens a shell on the k6 instance; then: loadtest -e PARTIES=1500",
            Value = $"aws ssm start-session --region {Region} --target {instance.InstanceId}"
        });
    }
}
