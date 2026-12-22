using Amazon.CDK;
using Amazon.CDK.AWS.CodeBuild;
using Amazon.CDK.AWS.CodePipeline;
using Amazon.CDK.AWS.CodePipeline.Actions;
using Amazon.CDK.AWS.CodeStarConnections;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.S3;
using Constructs;
using StageProps = Amazon.CDK.AWS.CodePipeline.StageProps;

namespace ExtractionShooter.Server.Infrastructure;

public class BuildPipelineStackProps : StackProps
{
    /// <summary>The GitHub repository the pipeline builds, as owner and name.</summary>
    public required string GitHubOwner { get; init; }
    public required string GitHubRepository { get; init; }
    public string Branch { get; init; } = "master";
}

/// <summary>
/// Builds the Api and the GameHost from the branch's latest commit and puts each build in the artifacts bucket, where
/// the instances download it when they boot (see <see cref="ApplicationStack"/>). Only runs when started, at the start
/// of a load test run (or by hand: "Release change" in the console); pushes don't start it. Never torn down: it costs
/// nothing while idle, and the GitHub connection only has to be finished once.
/// </summary>
/// <remarks>
/// <para>
/// Bucket layout: <c>builds/{service}/{commit}.tar.gz</c> for every build, and <c>latest/{service}.tar.gz</c>, a copy of
/// the newest one. Each archive is a self-contained linux-x64 publish (no .NET runtime needed on the instance) with a
/// <c>version.txt</c> holding the commit.
/// </para>
/// <para>
/// The GitHub connection is created pending: after the first deploy, finish it once in the console (Developer Tools,
/// Settings, Connections, "Update pending connection"), which installs the AWS Connector GitHub app on the repository.
/// No GitHub token is stored anywhere.
/// </para>
/// </remarks>
public class BuildPipelineStack : Stack
{
    public const string PipelineName = "extraction-shooter";
    public const string LatestPrefix = "latest";
    public const string BuildsPrefix = "builds";

    private const string PipelinePrefix = "pipeline";

    /// <summary>Where the builds go. The instances may read their own service's builds from it.</summary>
    public Bucket ArtifactsBucket { get; }

    public BuildPipelineStack(Construct scope, string id, BuildPipelineStackProps props) : base(scope, id, props)
    {
        ArtifactsBucket = new Bucket(this, "Artifacts", new BucketProps
        {
            BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
            Encryption = BucketEncryption.S3_MANAGED,
            EnforceSSL = true,
            Versioned = false,
            RemovalPolicy = RemovalPolicy.DESTROY,
            AutoDeleteObjects = true,
            LifecycleRules =
            [
                // Old builds: long enough to rerun a past commit for a comparison.
                new LifecycleRule { Prefix = $"{BuildsPrefix}/", Expiration = Duration.Days(90) },
                // The pipeline's own hand-over from source to build, only needed during an execution.
                new LifecycleRule { Prefix = $"{PipelinePrefix}/", Expiration = Duration.Days(7) },
                // Load test measurements: summarized at the end of the run, so only needed if that went wrong.
                new LifecycleRule { Prefix = $"{LoadTestStack.RawPrefix}/", Expiration = Duration.Days(3) },
                new LifecycleRule { AbortIncompleteMultipartUploadAfter = Duration.Days(1) }
            ]
        });

        var gitHub = new CfnConnection(this, "GitHubConnection", new CfnConnectionProps
        {
            ConnectionName = "extraction-shooter-github",
            ProviderType = "GitHub"
        });

        var build = new PipelineProject(this, "Build", new PipelineProjectProps
        {
            ProjectName = "extraction-shooter-build",
            Description = "Publishes the Api and the GameHost (self-contained, linux-x64) to the artifacts bucket",
            Environment = new BuildEnvironment
            {
                // Ubuntu with .NET 8; x86_64, like the instances.
                BuildImage = LinuxBuildImage.STANDARD_7_0,
                ComputeType = ComputeType.SMALL
            },
            Timeout = Duration.Minutes(20),
            EnvironmentVariables = new Dictionary<string, IBuildEnvironmentVariable>
            {
                ["ARTIFACTS_BUCKET"] = new BuildEnvironmentVariable { Value = ArtifactsBucket.BucketName }
            },
            Logging = new LoggingOptions
            {
                CloudWatch = new CloudWatchLoggingOptions
                {
                    LogGroup = new LogGroup(this, "BuildLogs", new LogGroupProps
                    {
                        LogGroupName = "/extraction-shooter/build",
                        Retention = RetentionDays.ONE_MONTH,
                        RemovalPolicy = RemovalPolicy.DESTROY
                    })
                }
            },
            BuildSpec = BuildSpec.FromObject(new Dictionary<string, object>
            {
                ["version"] = "0.2",
                ["env"] = new Dictionary<string, object> { ["shell"] = "bash" },
                ["phases"] = new Dictionary<string, object>
                {
                    ["install"] = new Dictionary<string, object>
                    {
                        ["runtime-versions"] = new Dictionary<string, object> { ["dotnet"] = "8.0" }
                    },
                    ["build"] = new Dictionary<string, object>
                    {
                        // Stop at the first failure, so a failed build never reaches latest/.
                        ["on-failure"] = "ABORT",
                        ["commands"] = new[]
                        {
                            "set -euo pipefail",
                            "COMMIT=${CODEBUILD_RESOLVED_SOURCE_VERSION}",
                            "dotnet publish ExtractionShooter.Server.Api/ExtractionShooter.Server.Api.csproj -c Release -r linux-x64 --self-contained -o out/api",
                            "dotnet publish ExtractionShooter.Server.GameHost/ExtractionShooter.Server.GameHost.csproj -c Release -r linux-x64 --self-contained -o out/gamehost",
                            "echo \"$COMMIT\" > out/api/version.txt",
                            "echo \"$COMMIT\" > out/gamehost/version.txt",
                            // "|| exit 1": set -e ignores failures inside an && chain, so the loop would carry on without it.
                            "for service in api gamehost; do " +
                                "tar -czf \"$service.tar.gz\" -C \"out/$service\" . && " +
                                $"aws s3 cp \"$service.tar.gz\" \"s3://$ARTIFACTS_BUCKET/{BuildsPrefix}/$service/$COMMIT.tar.gz\" && " +
                                $"aws s3 cp \"s3://$ARTIFACTS_BUCKET/{BuildsPrefix}/$service/$COMMIT.tar.gz\" \"s3://$ARTIFACTS_BUCKET/{LatestPrefix}/$service.tar.gz\" || exit 1; " +
                            "done",
                            "echo \"Published $COMMIT\""
                        }
                    }
                }
            })
        });

        // Upload to builds/ and latest/ only: no deleting. (Reading the bucket, for the source hand-over and the copy
        // to latest/, comes with the pipeline's build action.)
        ArtifactsBucket.GrantPut(build, $"{BuildsPrefix}/*");
        ArtifactsBucket.GrantPut(build, $"{LatestPrefix}/*");

        var source = new Artifact_("Source");
        var sourceAction = new CodeStarConnectionsSourceAction(new CodeStarConnectionsSourceActionProps
        {
            ActionName = "GitHub",
            ConnectionArn = gitHub.AttrConnectionArn,
            Owner = props.GitHubOwner,
            Repo = props.GitHubRepository,
            Branch = props.Branch,
            Output = source,
            // Builds only when started (start-pipeline-execution), never on a push.
            TriggerOnPush = false
        });

        _ = new Pipeline(this, "Pipeline", new PipelineProps
        {
            PipelineName = PipelineName,
            PipelineType = PipelineType.V2,
            // A newer start replaces a waiting or running execution: only the newest build matters.
            ExecutionMode = ExecutionMode.SUPERSEDED,
            ArtifactBucket = ArtifactsBucket,
            RestartExecutionOnUpdate = false,
            Stages =
            [
                new StageProps { StageName = "Source", Actions = [sourceAction] },
                new StageProps
                {
                    StageName = "Build",
                    Actions =
                    [
                        new CodeBuildAction(new CodeBuildActionProps
                        {
                            ActionName = "Publish",
                            Project = build,
                            Input = source
                        })
                    ]
                }
            ]
        });

        _ = new CfnOutput(this, "ArtifactsBucketName", new CfnOutputProps { Value = ArtifactsBucket.BucketName });
        _ = new CfnOutput(this, "GitHubConnectionArn", new CfnOutputProps
        {
            Description = "Pending until finished once in the console (Developer Tools, Settings, Connections)",
            Value = gitHub.AttrConnectionArn
        });
    }
}
