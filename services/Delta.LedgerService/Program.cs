using Delta.Common.Domain;
using Delta.LedgerService.Data;
using Delta.LedgerService.Services;
using Delta.Observability;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-ledger-service");
builder.Services.AddMemoryCache();

var connectionString = builder.Configuration.GetConnectionString("Ledger")
    ?? builder.Configuration["POSTGRES_URL"]
    ?? "Data Source=delta_ledger.db;Cache=Shared";

builder.Services.AddDbContext<LedgerDbContext>(options =>
{
    if (connectionString.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase))
    {
        options.UseNpgsql(connectionString);
    }
    else
    {
        options.UseSqlite(connectionString);
    }
});

builder.Services.Configure<KafkaProducerOptions>(options =>
{
    options.BootstrapServers = builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"]
        ?? builder.Configuration["Delta:Kafka:BootstrapServers"]
        ?? options.BootstrapServers;
});
builder.Services.AddSingleton(provider =>
{
    var options = provider.GetRequiredService<IOptions<KafkaProducerOptions>>().Value;
    return new KafkaDeltaMessageProducer(options);
});
builder.Services.AddSingleton<IDeltaMessageProducer>(provider => provider.GetRequiredService<KafkaDeltaMessageProducer>());
builder.Services.AddSingleton<IOutboxEventSink, KafkaOutboxSink>();
builder.Services.AddDeltaOutbox<LedgerDbContext>(options =>
{
    options.RelaysEnabled = builder.Configuration.GetValue("Delta:Outbox:RelaysEnabled", false);
    options.BatchSize = builder.Configuration.GetValue("Delta:Outbox:BatchSize", 100);
});
builder.Services.AddSingleton<ITransactionalOutboxPublisher, TransactionalOutboxPublisher>();
builder.Services.AddScoped<LedgerCommandService>();

var app = builder.Build();

await LedgerDatabaseInitializer.EnsureReadyAsync(app.Services);

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
