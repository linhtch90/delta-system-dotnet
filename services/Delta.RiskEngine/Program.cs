using System.Text.Json.Serialization;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.Observability;
using Delta.RiskEngine.Services;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.AddDeltaObservability("delta-risk-engine");
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IDistributedKV, InMemoryDistributedKV>();
builder.Services.Configure<RiskEngineOptions>(options =>
{
    options.DeadlineMillis = builder.Configuration.GetValue("Delta:Risk:DeadlineMs", options.DeadlineMillis);
});
builder.Services.AddSingleton<ITwoTierNearCache, TwoTierNearCache>();
builder.Services.AddSingleton<ParallelRiskEvaluationService>(provider =>
{
    var options = provider.GetRequiredService<IOptions<RiskEngineOptions>>().Value;
    return new ParallelRiskEvaluationService(
        provider.GetRequiredService<ITwoTierNearCache>(),
        options);
});

var app = builder.Build();

app.UseDeltaObservability();
app.MapControllers();
app.MapDeltaHealthEndpoints();

app.Run();

public partial class Program;
