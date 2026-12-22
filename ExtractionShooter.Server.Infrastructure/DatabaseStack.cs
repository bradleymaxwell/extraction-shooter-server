using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.Triggers;
using Constructs;
using InstanceType = Amazon.CDK.AWS.EC2.InstanceType;

namespace ExtractionShooter.Server.Infrastructure;

public class DatabaseStackProps : StackProps
{
    public required IVpc Vpc { get; init; }

    /// <summary>Subnets for the database's subnet group; RDS requires two AZs.</summary>
    public required SubnetSelection Subnets { get; init; }

    /// <summary>AZ to run the database in, to sit next to the application's instances; null lets RDS choose.</summary>
    public string? AvailabilityZone { get; init; }

    /// <summary>Where the setup function runs: the subnets with the VPC endpoints.</summary>
    public required SubnetSelection SetupSubnets { get; init; }

    /// <summary>The VPC endpoints' security group, for the setup function to reach Secrets Manager.</summary>
    public required ISecurityGroup EndpointSecurityGroup { get; init; }

    /// <summary>
    /// Not burstable: a t-class database runs out of CPU credits under sustained load and skews load tests.
    /// Sized from a 20k player run, which kept a db.m7g.xlarge at 36% CPU. The m8g is the next generation, for the same price.
    /// </summary>
    public InstanceType InstanceType { get; init; } = InstanceType.Of(InstanceClass.M8G, InstanceSize.XLARGE);

    /// <summary>Room for a run of several hours at 20k players, WAL included.</summary>
    public int AllocatedStorageGiB { get; init; } = 50;
}

/// <summary>
/// RDS for PostgreSQL 17 (matching local dev), single instance, encrypted, in the database subnets. Disposable: each
/// environment is torn down between load test runs, so there are no backups and no final snapshot. The deploy also
/// applies the schema and the services' roles, so the stack only completes once the database is ready to use.
/// </summary>
public class DatabaseStack : Stack
{
    public const string DatabaseName = "extraction_shooter";
    public const int Port = 5432;

    /// <summary>
    /// Each service's own Postgres role, logged into with IAM authentication (no password), and granted only the
    /// tables and statements that service runs: see roles.sql, which creates them.
    /// </summary>
    public const string ApiUser = "api";
    public const string GameHostUser = "gamehost";

    /// <summary>
    /// The instance. Its <c>Secret</c> is the admin login, a password, for applying the schema and roles: only the
    /// setup function can read it, no instance can. The services log in with IAM instead: see <see cref="ApiUser"/>.
    /// </summary>
    public DatabaseInstance Database { get; }

    /// <summary>
    /// Allows no inbound traffic here: the stacks whose instances connect add Postgres from their own security groups.
    /// </summary>
    public SecurityGroup SecurityGroup { get; }

    public DatabaseStack(Construct scope, string id, DatabaseStackProps props) : base(scope, id, props)
    {
        SecurityGroup = new SecurityGroup(this, "SecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = "extraction-shooter-postgres",
            Description = "Postgres - from the instances that use it",
            Vpc = props.Vpc,
            // The database only answers connections; replies leave through the inbound rules' connection tracking.
            AllowAllOutbound = false
        });

        Database = new DatabaseInstance(this, "Postgres", new DatabaseInstanceProps
        {
            InstanceIdentifier = "extraction-shooter-postgres",
            // A specific minor version: RDS won't create an instance from the bare major version, and a fixed version
            // keeps load tests comparable.
            Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps { Version = PostgresEngineVersion.VER_17_9 }),
            InstanceType = props.InstanceType,
            Vpc = props.Vpc,
            VpcSubnets = props.Subnets,
            SecurityGroups = [SecurityGroup],
            AvailabilityZone = props.AvailabilityZone,
            MultiAz = false,
            Port = Port,
            PubliclyAccessible = false,
            // Lets roles granted rds_iam log in with a 15-minute token signed by their IAM credentials, instead of a
            // password. Requires TLS, which RDS for PostgreSQL 15+ enforces by default (rds.force_ssl).
            IamAuthentication = true,
            DatabaseName = DatabaseName,
            Credentials = Credentials.FromGeneratedSecret("shooter_admin", new CredentialsBaseOptions
            {
                SecretName = "extraction-shooter/postgres"
            }),
            AllocatedStorage = props.AllocatedStorageGiB,
            StorageType = StorageType.GP3,
            StorageEncrypted = true,
            // Shows which queries the database spends its time on during a load test. Its history is deleted with the
            // instance; the instance's CloudWatch metrics are not.
            EnablePerformanceInsights = true,
            // Deleted outright on teardown: no final snapshot, no automated backups left behind.
            RemovalPolicy = RemovalPolicy.DESTROY,
            BackupRetention = Duration.Days(0),
            DeleteAutomatedBackups = true,
            DeletionProtection = false
        });

        CreateSetup(props);

        _ = new CfnOutput(this, "DatabaseEndpoint", new CfnOutputProps { Value = Database.DbInstanceEndpointAddress });
        _ = new CfnOutput(this, "DatabaseSecretArn", new CfnOutputProps { Value = Database.Secret!.SecretArn });
    }

    /// <summary>
    /// Applies init.sql and roles.sql as the admin, from a function inside the VPC (nothing outside can reach the
    /// database). Runs during the deploy once the database is up, and again if the function or a script changes; a
    /// failure fails the deploy. See DatabaseSetupHandler
    /// in the ExtractionShooter.Server.Lambda project.
    /// </summary>
    private void CreateSetup(DatabaseStackProps props)
    {
        var securityGroup = new SecurityGroup(this, "SetupSecurityGroup", new SecurityGroupProps
        {
            SecurityGroupName = "extraction-shooter-database-setup",
            Description = "Database setup function",
            Vpc = props.Vpc,
            AllowAllOutbound = false
        });
        securityGroup.AddEgressRule(Peer.SecurityGroupId(SecurityGroup.SecurityGroupId), Amazon.CDK.AWS.EC2.Port.Tcp(Port), "Postgres");
        securityGroup.AddEgressRule(Peer.SecurityGroupId(props.EndpointSecurityGroup.SecurityGroupId), Amazon.CDK.AWS.EC2.Port.Tcp(443), "Secrets Manager through its VPC endpoint");
        var databaseIngress = new CfnSecurityGroupIngress(this, "DatabaseFromSetup", new CfnSecurityGroupIngressProps
        {
            GroupId = SecurityGroup.SecurityGroupId,
            SourceSecurityGroupId = securityGroup.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = Port,
            ToPort = Port,
            Description = "Postgres from the database setup function"
        });
        // In this stack, not on the network stack's side, which would make that stack depend on this one (a cycle).
        var endpointIngress = new CfnSecurityGroupIngress(this, "EndpointsFromSetup", new CfnSecurityGroupIngressProps
        {
            GroupId = props.EndpointSecurityGroup.SecurityGroupId,
            SourceSecurityGroupId = securityGroup.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = 443,
            ToPort = 443,
            Description = "HTTPS from the database setup function"
        });

        const string project = "../ExtractionShooter.Server.Lambda";
        var setup = new Function(this, "Setup", new FunctionProps
        {
            FunctionName = "extraction-shooter-database-setup",
            Description = "Applies init.sql and roles.sql to a new database",
            // Self-contained, like the services: brings its own .NET, so only needs an OS.
            Runtime = Runtime.PROVIDED_AL2023,
            Architecture = Architecture.X86_64,
            // Which of the Lambda project's functions to run: see its Program.cs.
            Handler = "DatabaseSetupHandler",
            Code = Code.FromCustomCommand($"{project}/bin/lambda",
            [
                "dotnet", "publish", project, "-c", "Release", "-r", "linux-x64", "--self-contained", "-o", $"{project}/bin/lambda"
            ]),
            MemorySize = 512,
            Timeout = Duration.Minutes(1),
            Vpc = props.Vpc,
            VpcSubnets = props.SetupSubnets,
            SecurityGroups = [securityGroup],
            Environment = new Dictionary<string, string> { ["DATABASE_SECRET_ARN"] = Database.Secret!.SecretArn },
            LogGroup = new LogGroup(this, "SetupLogs", new LogGroupProps
            {
                LogGroupName = "/extraction-shooter/database-setup",
                Retention = RetentionDays.ONE_MONTH,
                RemovalPolicy = RemovalPolicy.DESTROY
            })
        });
        Database.Secret.GrantRead(setup);

        _ = new Trigger(this, "ApplySetup", new TriggerProps
        {
            Handler = setup,
            Timeout = Duration.Minutes(2),
            ExecuteAfter = [Database, databaseIngress, endpointIngress, setup]
        });
    }
}
