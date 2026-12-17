using Delta.Common.Domain;

namespace Delta.Common.Domain.Tests;

public sealed class RequestContextTests
{
    [Fact]
    public void Constructor_NormalizesBlankValues()
    {
        var context = new RequestContext(" ", "", null);

        Assert.NotEmpty(context.CorrelationId);
        Assert.Equal(RequestContext.DefaultTenantId, context.TenantId);
        Assert.Equal(context.CorrelationId, context.IdempotencyKey);
        Assert.True(context.ReceivedAt <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Constructor_TrimsProvidedValues()
    {
        var context = new RequestContext(" corr-1 ", " tenant-a ", " idem-1 ");

        Assert.Equal("corr-1", context.CorrelationId);
        Assert.Equal("tenant-a", context.TenantId);
        Assert.Equal("idem-1", context.IdempotencyKey);
    }

    [Fact]
    public async Task Scope_FlowsAcrossAwaitAndRestoresPrevious()
    {
        var outer = new RequestContext("outer", "tenant-outer", "outer-key");
        var inner = new RequestContext("inner", "tenant-inner", "inner-key");

        using (RequestContextHolder.BeginScope(outer))
        {
            Assert.Same(outer, RequestContextHolder.Current);

            await Task.Yield();

            using (RequestContextHolder.BeginScope(inner))
            {
                var observed = await Task.WhenAll(
                    Task.Run(() => RequestContextHolder.Current),
                    Task.Run(() => RequestContextHolder.Current));

                Assert.All(observed, context => Assert.Same(inner, context));
            }

            Assert.Same(outer, RequestContextHolder.Current);
        }

        Assert.Equal(RequestContext.SystemCorrelationId, RequestContextHolder.Current.CorrelationId);
        Assert.Null(RequestContextHolder.CurrentOrNull);
    }

    [Fact]
    public async Task CallWithAsync_RestoresAmbientContextAfterFailure()
    {
        var context = new RequestContext("call-correlation", "tenant-call", "call-key");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RequestContextHolder.CallWithAsync(context, () => Task.FromException(new InvalidOperationException("boom"))));

        Assert.Null(RequestContextHolder.CurrentOrNull);
    }
}
