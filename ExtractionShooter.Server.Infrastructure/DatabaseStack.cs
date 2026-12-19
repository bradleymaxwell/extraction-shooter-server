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
    private const string DatabaseName = "extraction_shooter";
    public const int Port = 5432;

    /// <summary>The instance; its <c>Secret</c> holds the generated credentials, host and port as JSON.</summary>
    public DatabaseInstance Database { get; }

    public DatabaseStack(Construct scope, string id, DatabaseStackProps props) : base(scope, id, props)
    {
        // Inbound rules are added by the stacks that connect to it, e.g. the application stack.
        Database = new DatabaseInstance(this, "Postgres", new DatabaseInstanceProps
        {
            InstanceIdentifier = "extraction-shooter-postgres",
            // A specific minor version: RDS won't create an instance from the bare major version, and a fixed version
            // keeps load tests comparable.
            Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps { Version = PostgresEngineVersion.VER_17_9 }),
            InstanceType = props.InstanceType,
            Vpc = props.Vpc,
            VpcSubnets = props.Subnets,
            AvailabilityZone = props.AvailabilityZone,
            MultiAz = false,
            Port = Port,
            PubliclyAccessible = false,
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
