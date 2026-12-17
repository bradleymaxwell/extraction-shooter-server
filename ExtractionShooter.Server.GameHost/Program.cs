using ExtractionShooter.Server;
using ExtractionShooter.Server.GameHost.Matches;
using ExtractionShooter.Server.GameHost.Workers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddGameServices(builder.Configuration);
builder.Services.AddTransient<MatchSimulator>(); // one instance per match
builder.Services.AddHostedService<CreateMatchMessageConsumer>();

var app = builder.Build();

// For EC2 / load balancer health checks.
app.MapGet("/health", () => Results.Ok());

app.Run();
