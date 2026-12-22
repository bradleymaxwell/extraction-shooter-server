using ExtractionShooter.Server;
using ExtractionShooter.Server.Api.Workers;
using ExtractionShooter.Server.Services.Metrics;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddGameServices(builder.Configuration);
builder.Services.AddHostedService<MatchQueueWorker>();
builder.Services.AddHostedService<StaleTicketCleanupWorker>();
builder.Services.AddHostedService<MetricsFlushWorker>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();

    // Only locally: in AWS the ALB serves plain HTTP (no certificate yet), so a redirect would break every request,
    // health checks included.
    app.UseHttpsRedirection();
}

app.MapControllers();

// For the ALB's health checks.
app.MapGet("/health", () => Results.Ok());

app.Run();