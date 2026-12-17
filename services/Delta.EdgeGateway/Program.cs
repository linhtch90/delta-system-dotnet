using Delta.Cache;
using Delta.EdgeGateway.Clients;
using Delta.EdgeGateway.RateLimiting;
using Delta.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-edge-gateway");
builder.Services.AddSingleton<IDistributedKV, InMemoryDistributedKV>();
builder.Services.AddSingleton<TenantTokenBucketRateLimiter>(provider =>
    new TenantTokenBucketRateLimiter(
        provider.GetRequiredService<IDistributedKV>(),
        provider.GetRequiredService<TimeProvider>(),
        builder.Configuration.GetValue("Delta:Gateway:RateLimit:BurstCapacity", 5000)));

var ingestionUrl = builder.Configuration["INGESTION_SERVICE_URL"]
    ?? builder.Configuration["Delta:Services:IngestionUrl"]
    ?? "http://localhost:8081";
var queryUrl = builder.Configuration["QUERY_SERVICE_URL"]
    ?? builder.Configuration["Delta:Services:QueryUrl"]
    ?? "http://localhost:8085";
var batchUrl = builder.Configuration["BATCH_SERVICE_URL"]
    ?? builder.Configuration["Delta:Services:BatchUrl"]
    ?? "http://localhost:8086";

builder.Services.AddHttpClient<HttpIngestionGatewayClient>(client => client.BaseAddress = new Uri(ingestionUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });
builder.Services.AddHttpClient<HttpQueryGatewayClient>(client => client.BaseAddress = new Uri(queryUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = true });
builder.Services.AddHttpClient<HttpBatchGatewayClient>(client => client.BaseAddress = new Uri(batchUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });

builder.Services.AddSingleton<IIngestionGatewayClient, IngestionGatewayClient>();
builder.Services.AddSingleton<IQueryGatewayClient, QueryGatewayClient>();
builder.Services.AddSingleton<IBatchGatewayClient, BatchGatewayClient>();

var app = builder.Build();

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
