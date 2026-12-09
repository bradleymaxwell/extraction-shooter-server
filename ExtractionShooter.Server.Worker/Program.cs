using ExtractionShooter.Server;
using ExtractionShooter.Server.Worker.Workers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddGameServices(builder.Configuration);
builder.Services.AddHostedService<MatchQueueWorker>();

var app = builder.Build();

app.MapGet("/", () => "Hello World!");

app.Run();