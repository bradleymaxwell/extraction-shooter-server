using ExtractionShooter.Server;
using ExtractionShooter.Server.GameHost.Matches;
using ExtractionShooter.Server.GameHost.Workers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSqsServices(builder.Configuration);
builder.Services.AddSingleton<MatchHost>();
builder.Services.AddHostedService<CreateMatchMessageConsumer>();

var app = builder.Build();

// For EC2 / load balancer health checks.
app.MapGet("/health", () => Results.Ok());

app.Run();
