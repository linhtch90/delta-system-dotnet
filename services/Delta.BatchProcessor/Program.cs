using Delta.BatchProcessor.Data;
using Delta.BatchProcessor.Services;
using Delta.Cache;
using Delta.Observability;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;
using Quartz;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-batch-processor");
builder.Services.AddMemoryCache();

var batchOptions = new BatchOptions
{
    SkipLimit = builder.Configuration.GetValue("Delta:Batch:SkipLimit", 100),
    RetentionDays = builder.Configuration.GetValue("Delta:Batch:Housekeeping:RetentionDays", 7),
    StagingMicroBatchSize = builder.Configuration.GetValue("Delta:Batch:StagingMicroBatchSize", 2000),
    LaunchSyncWaitMillis = builder.Configuration.GetValue("Delta:Batch:LaunchSyncWaitMillis", 2000),
    MaxParallelTenants = builder.Configuration.GetValue("Delta:Batch:MaxParallelTenants", 8),
    EodTimeoutSeconds = builder.Configuration.GetValue("Delta:Batch:EodTimeoutSeconds", 30),
    RecurringEnabled = builder.Configuration.GetValue("Delta:Batch:RecurringEnabled", true),
    QuartzPersistentEnabled = builder.Configuration.GetValue("Delta:Batch:Quartz:PersistentEnabled", false),
    QuartzProvisionSchema = builder.Configuration.GetValue("Delta:Batch:Quartz:ProvisionSchema", false),
    KafkaDlqEnabled = builder.Configuration.GetValue("Delta:Batch:KafkaDlqEnabled", false),
    KafkaDlqBootstrapServers = builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"]
        ?? builder.Configuration["Delta:Kafka:BootstrapServers"]
        ?? "localhost:9092"
};

var batchConnection = builder.Configuration.GetConnectionString("Batch")
    ?? builder.Configuration["POSTGRES_BATCH_URL"]
    ?? "Data Source=delta_batch.db;Cache=Shared";
batchOptions.QuartzConnectionString = builder.Configuration.GetConnectionString("Quartz") ?? batchConnection;

builder.Services.AddSingleton(batchOptions);
builder.Services.AddSingleton<IDistributedKV, InMemoryDistributedKV>();
builder.Services.AddSingleton<ITwoTierNearCache, TwoTierNearCache>();

var usePostgres = batchConnection.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)
    || batchConnection.Contains("Host=", StringComparison.OrdinalIgnoreCase)
    || batchConnection.Contains("Server=", StringComparison.OrdinalIgnoreCase);

builder.Services.AddDbContextFactory<BatchDbContext>(options => { }, ServiceLifetime.Singleton);

if (batchOptions.KafkaDlqEnabled)
{
    var producerOptions = new KafkaProducerOptions
    {
        BootstrapServers = batchOptions.KafkaDlqBootstrapServers,
        ClientId = "delta-batch-processor"
    };
    builder.Services.AddSingleton(producerOptions);
    builder.Services.AddSingleton<IDeltaMessageProducer, KafkaDeltaMessageProducer>();
}

builder.Services.AddTransient<BulkTransactionPartitionJob>();
builder.Services.AddTransient<DailySettlementJob>();
builder.Services.AddTransient<OutboxHousekeepingJob>();
builder.Services.AddTransient<DailySettlementRecurringJob>();
builder.Services.AddTransient<OutboxHousekeepingRecurringJob>();
builder.Services.AddSingleton<DailySettlementRunner>();
builder.Services.AddSingleton<OutboxHousekeepingRunner>();
builder.Services.AddSingleton<BatchJobOrchestrationService>();

builder.Services.AddQuartz(quartz =>
{
    if (batchOptions.QuartzPersistentEnabled && usePostgres && !string.IsNullOrWhiteSpace(batchOptions.QuartzConnectionString))
    {
        quartz.UsePersistentStore(store =>
        {
            store.UsePostgres(batchOptions.QuartzConnectionString);
            store.UseClustering();
            store.UseExecutionHistory();
            if (batchOptions.QuartzProvisionSchema)
            {
                store.ProvisionSchema();
            }
        });
    }
    else
    {
        quartz.UseInMemoryStore();
    }

    if (batchOptions.RecurringEnabled)
    {
        quartz.ScheduleJob<DailySettlementRecurringJob>(
            trigger => trigger
                .WithIdentity("daily-settlement-recurring", "delta-recurring")
                .WithCronSchedule("0 15 0 * * ?", schedule => schedule.InTimeZone(TimeZoneInfo.Utc)),
            job => job.WithIdentity("daily-settlement-recurring-job", "delta-recurring"));

        quartz.ScheduleJob<OutboxHousekeepingRecurringJob>(
            trigger => trigger
                .WithIdentity("outbox-housekeeping-recurring", "delta-recurring")
                .WithCronSchedule("0 0 2 * * ?", schedule => schedule.InTimeZone(TimeZoneInfo.Utc)),
            job => job.WithIdentity("outbox-housekeeping-recurring-job", "delta-recurring"));
    }
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
    await db.Database.EnsureCreatedAsync();
}

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
