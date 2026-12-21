using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.RDS;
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

    /// <summary>
    /// Not burstable: a t-class database runs out of CPU credits under sustained load and skews load tests.
    /// </summary>
    public InstanceType InstanceType { get; init; } = InstanceType.Of(InstanceClass.M7G, InstanceSize.LARGE);

    public int AllocatedStorageGiB { get; init; } = 20;
}

/// <summary>
/// RDS for PostgreSQL 17 (matching local dev), single instance, encrypted, in the database subnets. Disposable: each
/// environment is torn down between load test runs, so there are no backups and no final snapshot.
/// </summary>
public class DatabaseStack : Stack
{
    public const string DatabaseName = "extraction_shooter";
    public const int Port = 5432;

    /// <summary>
    /// Each service's own Postgres role, logged into with IAM authentication (no password), and granted only the
    /// tables and statements that service runs: see db/roles.sql, which creates them.
    /// </summary>
    public const string ApiUser = "api";
    public const string GameHostUser = "gamehost";

    /// <summary>
    /// The instance. Its <c>Secret</c> is the admin login, a password, for applying the schema and roles; no instance
    /// can read it. The services log in with IAM instead: see <see cref="ApiUser"/>.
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

        _ = new CfnOutput(this, "DatabaseEndpoint", new CfnOutputProps { Value = Database.DbInstanceEndpointAddress });
        _ = new CfnOutput(this, "DatabaseSecretArn", new CfnOutputProps { Value = Database.Secret!.SecretArn });
    }
}
