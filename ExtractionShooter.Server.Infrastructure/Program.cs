using Amazon.CDK;
using ExtractionShooter.Server.Infrastructure;

var app = new App();
var stackPrefix = $"ExtractionShooter";
Tags.Of(app).Add("Project", "ExtractionShooter");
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

_ = new ApplicationStack(app, $"{stackPrefix}-Application", new ApplicationStackProps
{
    Description = "Extraction Shooter: Api behind an ALB and GameHost, each a Spot Auto Scaling group, and the create-match SQS queue",
    Vpc = network.Vpc,
    Subnets = network.ApplicationSubnets,
    Database = database.Database
});

app.Synth();
