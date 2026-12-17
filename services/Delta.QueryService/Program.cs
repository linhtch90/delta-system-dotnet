using Cassandra;
using Delta.Cache;
using Delta.Observability;
using Delta.QueryService.Adapters;
using Delta.QueryService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-query-service");
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IDistributedKV, InMemoryDistributedKV>();
builder.Services.AddSingleton<ITwoTierNearCache, TwoTierNearCache>();

var clickHouseEnabled = builder.Configuration.GetValue("Delta:ClickHouse:Enabled", false);
if (clickHouseEnabled)
{
    var clickHouseUrl = builder.Configuration["CLICKHOUSE_URL"]
        ?? builder.Configuration["Delta:ClickHouse:Url"]
        ?? "http://localhost:8123";
    builder.Services.AddHttpClient<IClickHouseOlapQueryClient, ClickHouseOlapQueryClient>(client =>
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
    builder.Services.AddSingleton<IScyllaQueryExecutor>(_ =>
    {
        var cluster = Cluster.Builder().AddContactPoint(scyllaHost).WithPort(scyllaPort).Build();
        return new CqlSessionTelemetryQueryExecutor(cluster.Connect());
    });
    builder.Services.AddSingleton<IScyllaTelemetryQueryClient, ScyllaTelemetryQueryClient>();
}

builder.Services.AddSingleton<AnalyticsQueryService>(provider => new AnalyticsQueryService(
    provider.GetRequiredService<ITwoTierNearCache>(),
    provider.GetService<IClickHouseOlapQueryClient>(),
    provider.GetService<IScyllaTelemetryQueryClient>(),
    provider.GetRequiredService<TimeProvider>(),
    provider.GetRequiredService<ILogger<AnalyticsQueryService>>()));

var app = builder.Build();

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
