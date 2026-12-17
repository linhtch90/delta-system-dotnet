using System.Net.Http;
using Delta.Cache;
using Delta.IngestionService.Clients;
using Delta.IngestionService.UseCases;
using Delta.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-ingestion-service");
builder.Services.AddMemoryCache();

var redisConnection = builder.Configuration["REDIS_HOST"] is { Length: > 0 } host && builder.Configuration["REDIS_PORT"] is { Length: > 0 } port
    ? $"{host}:{port}"
    : builder.Configuration.GetConnectionString("Redis");
builder.Services.AddSingleton<IDistributedKV>(_ => new InMemoryDistributedKV());
builder.Services.AddSingleton<IIdempotencyService, DistributedIdempotencyService>();

var riskUrl = builder.Configuration["RISK_SERVICE_URL"]
    ?? builder.Configuration["Delta:Services:RiskUrl"]
    ?? "http://localhost:8082";
var ledgerUrl = builder.Configuration["LEDGER_SERVICE_URL"]
    ?? builder.Configuration["Delta:Services:LedgerUrl"]
    ?? "http://localhost:8083";

builder.Services.AddHttpClient<HttpRiskEngineClient>(client => client.BaseAddress = new Uri(riskUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });
builder.Services.AddHttpClient<HttpLedgerServiceClient>(client => client.BaseAddress = new Uri(ledgerUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });
builder.Services.AddSingleton<IRiskEngineClient, RiskEngineClient>();
builder.Services.AddSingleton<ILedgerServiceClient, LedgerServiceClient>();
builder.Services.AddScoped<IngestionOrchestrationUseCase>();

var app = builder.Build();

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
