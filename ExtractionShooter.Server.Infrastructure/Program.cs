using Amazon.CDK;
using ExtractionShooter.Server.Infrastructure;

var app = new App();
var stackPrefix = $"ExtractionShooter";
Tags.Of(app).Add("Project", "ExtractionShooter");

// Never torn down: the dashboard and its history outlive each run's environment.
var monitoring = new MonitoringStack(app, $"{stackPrefix}-Monitoring", new StackProps
{
    Description = "Extraction Shooter: load test dashboard (never torn down)",
    TerminationProtection = true
});
Tags.Of(monitoring).Add(CostScope.Key, CostScope.Monitoring);

// The environment, deployed for a run and torn down after it.
var network = new NetworkStack(app, $"{stackPrefix}-Network", new NetworkStackProps
{
    Description = "Extraction Shooter: VPC, subnets and VPC endpoints"
});

var database = new DatabaseStack(app, $"{stackPrefix}-Database", new DatabaseStackProps
{
    Description = "Extraction Shooter: RDS for PostgreSQL",
    Vpc = network.Vpc,
    Subnets = network.DatabaseSubnets,
    AvailabilityZone = network.PinnedAvailabilityZone
});

var application = new ApplicationStack(app, $"{stackPrefix}-Application", new ApplicationStackProps
{
    Description = "Extraction Shooter: Api behind an ALB and GameHost, each a Spot Auto Scaling group, and the create-match SQS queue",
    Vpc = network.Vpc,
    Subnets = network.ApplicationSubnets,
    DatabaseSecurityGroup = database.SecurityGroup,
    Database = database.Database,
    EndpointSecurityGroup = network.EndpointSecurityGroup,
    S3PrefixListId = network.S3PrefixListId
});

foreach (var stack in new Stack[] { network, database, application })
{
    Tags.Of(stack).Add(CostScope.Key, CostScope.Project);
}

app.Synth();
