namespace Delta.Common.Domain;

public static class RequestContextHolder
{
    public const string HeaderCorrelationId = "X-Correlation-Id";
    public const string HeaderTenantId = "X-Tenant-Id";
    public const string HeaderIdempotencyKey = "Idempotency-Key";

    private static readonly AsyncLocal<RequestContext?> CurrentContext = new();

    public static RequestContext Current => CurrentContext.Value ?? RequestContext.SystemDefault();

    public static RequestContext? CurrentOrNull => CurrentContext.Value;

    public static IDisposable BeginScope(RequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new Scope(previous);
    }

    public static async Task<T> CallWithAsync<T>(RequestContext context, Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = BeginScope(context);
        return await action().ConfigureAwait(false);
    }

    public static async Task CallWithAsync(RequestContext context, Func<Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = BeginScope(context);
        await action().ConfigureAwait(false);
    }

    private sealed class Scope : IDisposable
    {
        private readonly RequestContext? _previous;
        private bool _disposed;

        public Scope(RequestContext? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            CurrentContext.Value = _previous;
            _disposed = true;
        }
    }
}
