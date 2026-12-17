using Cassandra;
using Delta.Cache;
using Delta.Observability;
using Delta.StreamProcessor.Kafka;
using Delta.StreamProcessor.Processing;
using Delta.StreamProcessor.Sinks;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-stream-processor");
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IDistributedKV, InMemoryDistributedKV>();
builder.Services.AddSingleton<ITwoTierNearCache, TwoTierNearCache>();

var clickHouseEnabled = builder.Configuration.GetValue("Delta:ClickHouse:Enabled", builder.Configuration.GetValue("ARIEL_CLICKHOUSE_ENABLED", false));
if (clickHouseEnabled)
{
    var clickHouseUrl = builder.Configuration["CLICKHOUSE_URL"]
        ?? builder.Configuration["Delta:ClickHouse:Url"]
        ?? "http://localhost:8123";
    builder.Services.AddHttpClient<IClickHouseSinkClient, ClickHouseHttpSinkClient>(client =>
    {
        client.BaseAddress = new Uri(clickHouseUrl);
        client.DefaultRequestHeaders.Add("X-ClickHouse-User", builder.Configuration["CLICKHOUSE_USER"] ?? builder.Configuration["Delta:ClickHouse:User"] ?? "delta");
        client.DefaultRequestHeaders.Add("X-ClickHouse-Key", builder.Configuration["CLICKHOUSE_PASSWORD"] ?? builder.Configuration["Delta:ClickHouse:Password"] ?? "delta");
    });
}

var scyllaEnabled = builder.Configuration.GetValue("Delta:Scylla:Enabled", false);
if (scyllaEnabled)
{
    var scyllaHost = builder.Configuration["SCYLLA_HOST"] ?? builder.Configuration["Delta:Scylla:Host"] ?? "localhost";
    var scyllaPort = builder.Configuration.GetValue("Delta:Scylla:Port", 9042);
    builder.Services.AddSingleton<IScyllaBatchExecutor>(_ =>
    {
        var cluster = Cluster.Builder().AddContactPoint(scyllaHost).WithPort(scyllaPort).Build();
        return new CqlSessionScyllaBatchExecutor(cluster.Connect());
    });
    builder.Services.AddSingleton<IScyllaSinkClient, ScyllaCqlTelemetrySinkClient>();
}

builder.Services.AddSingleton<PolyglotAnalyticsSink>(provider => new PolyglotAnalyticsSink(
    provider.GetRequiredService<ITwoTierNearCache>(),
    provider.GetService<IScyllaSinkClient>(),
    provider.GetService<IClickHouseSinkClient>(),
    provider.GetRequiredService<ILogger<PolyglotAnalyticsSink>>()));

var consumerOptions = new StreamConsumerOptions
{
    ListenerAutoStartup = builder.Configuration.GetValue("Delta:Stream:KafkaListenerAutoStartup", builder.Configuration.GetValue("KAFKA_LISTENER_AUTO_STARTUP", false)),
    BootstrapServers = builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] ?? builder.Configuration["Delta:Kafka:BootstrapServers"] ?? "localhost:9092",
    GroupId = builder.Configuration["Delta:Stream:GroupId"] ?? "delta-stream-processor-group",
    MicroBatchSize = builder.Configuration.GetValue("Delta:Stream:MicroBatchSize", 100)
};
builder.Services.AddSingleton(consumerOptions);
builder.Services.AddSingleton<ValidatedTransactionStreamProcessor>(provider => new ValidatedTransactionStreamProcessor(
    provider.GetRequiredService<PolyglotAnalyticsSink>(),
    provider.GetService<Delta.Outbox.IDeltaMessageProducer>(),
    consumerOptions.MicroBatchSize,
    provider.GetRequiredService<ILogger<ValidatedTransactionStreamProcessor>>()));
builder.Services.AddHostedService<ValidatedTransactionKafkaConsumer>();

var app = builder.Build();

app.UseDeltaObservability();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
