using System.Net;
using System.Net.Http;
using Delta.Common.Domain;
using Delta.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Delta.Observability.Tests;

public sealed class ObservabilityTests
{
    [Fact]
    public async Task ProblemHandler_MapsDomainExceptionToProblemDetails()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DeltaProblemDetailsExceptionHandler>();
        var provider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/api/v1/transactions";
        using var scope = RequestContextHolder.BeginScope(new RequestContext("corr-42", "tenant-a", "idem-42"));
        httpContext.Response.Body = new MemoryStream();

        var handler = provider.GetRequiredService<DeltaProblemDetailsExceptionHandler>();
        var handled = await handler.TryHandleAsync(
            httpContext,
            new DeltaBusinessException(HttpStatusCode.Conflict, "IDEMPOTENCY_IN_PROGRESS", "Duplicate request in progress."),
            CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(409, httpContext.Response.StatusCode);
        httpContext.Response.Body.Position = 0;
        using var document = await System.Text.Json.JsonDocument.ParseAsync(httpContext.Response.Body);
        Assert.Equal("IDEMPOTENCY_IN_PROGRESS", document.RootElement.GetProperty("title").GetString());
        Assert.Equal("corr-42", document.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal("tenant-a", document.RootElement.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task CorrelationMiddleware_CreatesEchoesAndRestoresContext()
    {
        var logger = Substitute.For<ILogger<CorrelationMiddleware>>();
        var observed = default(RequestContext?);
        var middleware = new CorrelationMiddleware(
            context =>
            {
                observed = RequestContextHolder.CurrentOrNull;
                return Task.CompletedTask;
            },
            logger);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[RequestContextHolder.HeaderCorrelationId] = "corr-1";
        httpContext.Request.Headers[RequestContextHolder.HeaderTenantId] = "tenant-1";
        httpContext.Request.Headers[RequestContextHolder.HeaderIdempotencyKey] = "idem-1";

        await middleware.InvokeAsync(httpContext);

        Assert.NotNull(observed);
        Assert.Equal("corr-1", observed!.CorrelationId);
        Assert.Equal("tenant-1", observed.TenantId);
        Assert.Equal("idem-1", observed.IdempotencyKey);
        Assert.Equal("corr-1", httpContext.Response.Headers[RequestContextHolder.HeaderCorrelationId].ToString());
        Assert.Equal("tenant-1", httpContext.Response.Headers[RequestContextHolder.HeaderTenantId].ToString());
        Assert.Null(RequestContextHolder.CurrentOrNull);
    }

    [Fact]
    public async Task CorrelationMiddleware_GeneratesDefaultsWhenMissing()
    {
        var middleware = new CorrelationMiddleware(_ => Task.CompletedTask, Substitute.For<ILogger<CorrelationMiddleware>>());
        var httpContext = new DefaultHttpContext();

        await middleware.InvokeAsync(httpContext);

        var correlationId = httpContext.Response.Headers[RequestContextHolder.HeaderCorrelationId].ToString();
        Assert.False(string.IsNullOrWhiteSpace(correlationId));
        Assert.Equal(RequestContext.DefaultTenantId, httpContext.Response.Headers[RequestContextHolder.HeaderTenantId].ToString());
    }

    [Fact]
    public async Task CorrelationPropagationHandler_AddsMissingHeadersOnly()
    {
        var captured = new HttpRequestMessage();
        var inner = new StubHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var handler = new CorrelationPropagationHandler { InnerHandler = inner };

        using var invoker = new HttpMessageInvoker(handler);
        using var scope = RequestContextHolder.BeginScope(new RequestContext("corr-out", "tenant-out", "idem-out"));

        var request = new HttpRequestMessage(HttpMethod.Post, "http://downstream.test/api");
        request.Headers.TryAddWithoutValidation(RequestContextHolder.HeaderCorrelationId, "explicit-correlation");

        await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal("explicit-correlation", captured.Headers.GetValues(RequestContextHolder.HeaderCorrelationId).Single());
        Assert.Equal("tenant-out", captured.Headers.GetValues(RequestContextHolder.HeaderTenantId).Single());
        Assert.Equal("idem-out", captured.Headers.GetValues(RequestContextHolder.HeaderIdempotencyKey).Single());
    }

    [Fact]
    public async Task EnsureDeltaSuccessAsync_RethrowsParsedDownstreamProblem()
    {
        var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"title":"RISK_REJECTED","status":422,"detail":"Blocked","errorCode":"RISK_REJECTED"}""",
                System.Text.Encoding.UTF8,
                "application/problem+json")
        };

        var exception = await Assert.ThrowsAsync<DownstreamProblemException>(() => response.EnsureDeltaSuccessAsync());

        Assert.Equal(422, exception.StatusCode);
        Assert.Equal("RISK_REJECTED", exception.ErrorCode);
        Assert.Equal("Blocked", exception.Detail);
    }

    [Fact]
    public async Task EnsureDeltaSuccessAsync_PreservesUpstream5xx()
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("unavailable", System.Text.Encoding.UTF8, "text/plain")
        };

        var exception = await Assert.ThrowsAsync<DownstreamProblemException>(() => response.EnsureDeltaSuccessAsync());

        Assert.Equal(503, exception.StatusCode);
        Assert.Equal("DOWNSTREAM_ERROR", exception.Title);
    }

    [Fact]
    public void DeltaProblemFactory_IncludesMetadata()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/x";
        var now = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        var problem = DeltaProblemFactory.Create(httpContext, 400, "VALIDATION_FAILED", "bad", now);

        Assert.Equal("https://delta.io/errors/validation-failed", problem.Type);
        Assert.Equal(400, problem.Status);
        Assert.Equal("VALIDATION_FAILED", problem.Extensions["errorCode"]);
        Assert.Equal(now, problem.Extensions["timestamp"]);
    }

    [Fact]
    public void MapDeltaHealthEndpoints_RegistersHealthRoutes()
    {
        WebApplication app;
        var builder = WebApplication.CreateBuilder();
        var readyTags = new[] { "ready" };
        builder.Services.AddHealthChecks().AddCheck("ready", () => HealthCheckResult.Healthy(), readyTags);
        app = builder.Build();

        app.MapDeltaHealthEndpoints();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToArray();

        Assert.Contains("/health", routes);
        Assert.Contains("/health/live", routes);
        Assert.Contains("/health/ready", routes);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
