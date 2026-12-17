using ExtractionShooter.Server;
using ExtractionShooter.Server.GameHost.Matches;
using ExtractionShooter.Server.GameHost.Workers;
using ExtractionShooter.Server.Services.Stash;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSqsServices(builder.Configuration);
builder.Services.AddSingleton<ItemCatalog>();
builder.Services.AddTransient<MatchSimulator>(); // one instance per match
builder.Services.AddHostedService<CreateMatchMessageConsumer>();

var app = builder.Build();

// For EC2 / load balancer health checks.
app.MapGet("/health", () => Results.Ok());

app.Run();
