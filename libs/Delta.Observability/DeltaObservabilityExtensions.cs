using System.Text.Json;
using System.Text.Json.Serialization;
using Delta.Common.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Text.Json.Serialization.Metadata;

namespace Delta.Observability;

public static class DeltaObservabilityExtensions
{
    public static IHostApplicationBuilder AddDeltaObservability(this IHostApplicationBuilder builder, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var services = builder.Services;

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<CorrelationPropagationHandler>();
        services.AddProblemDetails();
        services.AddExceptionHandler<DeltaProblemDetailsExceptionHandler>();
        services.AddHealthChecks();

        services.PostConfigure<ApiBehaviorOptions>(options =>
        {
            options.InvalidModelStateResponseFactory = actionContext =>
            {
                var errors = actionContext.ModelState
                    .Where(entry => entry.Value is { Errors.Count: > 0 })
                    .ToDictionary(
                        entry => entry.Key,
                        entry => entry.Value!.Errors
                            .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                                ? error.Exception?.Message ?? "Invalid value"
                                : error.ErrorMessage)
                            .ToArray());

                var detail = string.Join(
                    "; ",
                    errors.SelectMany(pair => pair.Value.Select(message => $"{pair.Key}: {message}")));

                var problem = DeltaProblemFactory.Create(
                    actionContext.HttpContext,
                    StatusCodes.Status400BadRequest,
                    "VALIDATION_FAILED",
                    detail,
                    DateTimeOffset.UtcNow);
                problem.Extensions["errors"] = errors;

                return new ObjectResult(problem)
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    ContentTypes = { "application/problem+json" }
                };
            };
        });

        services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
        {
            ApplyJsonOptions(options.JsonSerializerOptions);
        });
        services.ConfigureHttpJsonOptions(options =>
        {
            ApplyJsonOptions(options.SerializerOptions);
        });
        services.AddControllers();
        services.PostConfigure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
        {
            ApplyJsonOptions(options.JsonSerializerOptions);
        });

        var otlpEnabled = builder.Configuration.GetValue("Delta:Observability:OtlpEnabled", false);
        var otlpEndpoint = builder.Configuration["Delta:Observability:OtlpEndpoint"]
            ?? builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        var endpointUri = Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var parsed) ? parsed : null;

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(DeltaDiagnostics.ActivitySourceName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();

                if (otlpEnabled)
                {
                    tracing.AddOtlpExporter(options => ConfigureExporter(options, endpointUri));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(DeltaDiagnostics.MeterName, "Polly")
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (otlpEnabled)
                {
                    metrics.AddOtlpExporter(options => ConfigureExporter(options, endpointUri));
                }
            });

        if (otlpEnabled)
        {
            var resourceBuilder = ResourceBuilder.CreateDefault().AddService(serviceName);
            builder.Logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.IncludeScopes = true;
                options.SetResourceBuilder(resourceBuilder);
                options.AddOtlpExporter(exporter => ConfigureExporter(exporter, endpointUri));
            });
        }

        return builder;
    }

    public static IApplicationBuilder UseDeltaObservability(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseMiddleware<CorrelationMiddleware>();
        app.UseExceptionHandler();
        return app;
    }

    public static IEndpointRouteBuilder MapDeltaHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapHealthChecks("/health");
        endpoints.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("ready")
        });
        return endpoints;
    }

    private static void ApplyJsonOptions(JsonSerializerOptions target)
    {
        target.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        target.PropertyNameCaseInsensitive = true;
        target.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        target.TypeInfoResolver = DeltaJson.Options.TypeInfoResolver;
    }

    private static void ConfigureExporter(OtlpExporterOptions options, Uri? endpoint)
    {
        if (endpoint is not null)
        {
            options.Endpoint = endpoint;
        }

        options.Protocol = OtlpExportProtocol.Grpc;
    }
}
