using ExtractionShooter.Server;
using ExtractionShooter.Server.Api.Workers;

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
}

app.UseHttpsRedirection();

app.MapControllers();

app.Run();