using Amazon.CDK;
using ExtractionShooter.Server.Infrastructure;

var app = new App();
const string stackPrefix = "ExtractionShooter";
Tags.Of(app).Add("Project", "ExtractionShooter");

// Never torn down: the dashboard and its history outlive each run's environment.
var monitoring = new MonitoringStack(app, $"{stackPrefix}-Monitoring", new StackProps
{
    Description = "Extraction Shooter: load test dashboard (never torn down)",
    TerminationProtection = true
});
Tags.Of(monitoring).Add(CostScope.Key, CostScope.Monitoring);

// Never torn down either: builds master when started and keeps the builds the environment's instances boot from.
var buildPipeline = new BuildPipelineStack(app, $"{stackPrefix}-BuildPipeline", new BuildPipelineStackProps
{
    Description = "Extraction Shooter: build pipeline and artifacts bucket (never torn down)",
    TerminationProtection = true,
    GitHubOwner = "bradleymaxwell",
    GitHubRepository = "extraction-shooter-server"
});
Tags.Of(buildPipeline).Add(CostScope.Key, CostScope.Pipeline);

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
    AvailabilityZone = network.PinnedAvailabilityZone,
    SetupSubnets = network.ApplicationSubnets,
    EndpointSecurityGroup = network.EndpointSecurityGroup
});

var application = new ApplicationStack(app, $"{stackPrefix}-Application", new ApplicationStackProps
{
    Description = "Extraction Shooter: Api behind an ALB and GameHost, each a Spot Auto Scaling group, and the create-match SQS queue",
    Vpc = network.Vpc,
    Subnets = network.ApplicationSubnets,
    DatabaseSecurityGroup = database.SecurityGroup,
    Database = database.Database,
    EndpointSecurityGroup = network.EndpointSecurityGroup,
    S3PrefixListId = network.S3PrefixListId,
    ArtifactsBucket = buildPipeline.ArtifactsBucket,
    // cdk deploy -c buildVersion=<commit> runs a past build instead of the newest.
    BuildVersion = app.Node.TryGetContext("buildVersion") as string ?? "latest"
});

foreach (var stack in new Stack[] { network, database, application })
{
    Tags.Of(stack).Add(CostScope.Key, CostScope.Project);
}

// Only while load testing: deployed after the environment, torn down with it.
var loadTest = new LoadTestStack(app, $"{stackPrefix}-LoadTest", new LoadTestStackProps
{
    Description = "Extraction Shooter: the k6 instance, in its own VPC",
    BaseUrl = application.BaseUrl,
    LoadBalancerSecurityGroup = application.LoadBalancerSecurityGroup,
    ResultsBucket = buildPipeline.ArtifactsBucket
});
Tags.Of(loadTest).Add(CostScope.Key, CostScope.LoadTest);

app.Synth();
