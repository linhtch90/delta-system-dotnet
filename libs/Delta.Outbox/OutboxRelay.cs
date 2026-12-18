using System.Diagnostics;
using Delta.Common.Domain;
using Delta.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Delta.Outbox;

public sealed class OutboxRelayOptions
{
    public int BatchSize { get; set; } = 100;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public bool RelaysEnabled { get; set; } = true;
}

public interface IOutboxEventSink
{
    Task PublishAsync(OutboxEventEntity outboxEvent, CancellationToken cancellationToken);
}

public interface IOutboxRelay
{
    Task<int> RelayOnceAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutboxEventEntity>> ClaimBatchAsync(string lockToken, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task MarkPublishedAsync(string eventId, DateTimeOffset publishedAt, CancellationToken cancellationToken = default);
}

public sealed class OutboxRelayWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxRelayOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxRelayWorker> _logger;

    public OutboxRelayWorker(
        IServiceScopeFactory scopeFactory,
        OutboxRelayOptions? options,
        TimeProvider timeProvider,
        ILogger<OutboxRelayWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options ?? new OutboxRelayOptions();
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.RelaysEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var relay = scope.ServiceProvider.GetService<IOutboxRelay>();
                if (relay is not null)
                {
                    var published = await relay.RelayOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (published > 0 && _logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Outbox relay published {Count} events", published);
                    }

                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Outbox relay pass failed; retrying on next tick");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

public sealed class OutboxRelayCoordinator<TContext> : IOutboxRelay where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOutboxEventSink _sink;
    private readonly OutboxRelayOptions _options;
    private readonly TimeProvider _timeProvider;

    public OutboxRelayCoordinator(
        IServiceScopeFactory scopeFactory,
        IOutboxEventSink sink,
        OutboxRelayOptions options,
        TimeProvider timeProvider)
    {
        _scopeFactory = scopeFactory;
        _sink = sink;
        _options = options;
        _timeProvider = timeProvider;
    }

    public async Task<int> RelayOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TContext>();
        var now = _timeProvider.GetUtcNow();
        var events = await ClaimBatchAsync(dbContext, now, cancellationToken).ConfigureAwait(false);
        if (events.Count == 0)
        {
            return 0;
        }

        foreach (var outboxEvent in events)
        {
            var activity = DeltaDiagnostics.ActivitySource.StartActivity("outbox.publish", ActivityKind.Producer);
            activity?.SetTag("messaging.destination.name", outboxEvent.Topic);
            activity?.SetTag("delta.correlation_id", outboxEvent.CorrelationId);
            activity?.SetTag("delta.tenant_id", outboxEvent.TenantId);

            try
            {
                await _sink.PublishAsync(outboxEvent, cancellationToken).ConfigureAwait(false);
                var publishedAt = _timeProvider.GetUtcNow();
                await MarkPublishedAsync(dbContext, outboxEvent.EventId, publishedAt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                throw;
            }
            finally
            {
                activity?.Dispose();
            }
        }

        return events.Count;
    }

    public async Task<IReadOnlyList<OutboxEventEntity>> ClaimBatchAsync(string lockToken, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TContext>();
        return await ClaimBatchAsync(dbContext, now, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkPublishedAsync(string eventId, DateTimeOffset publishedAt, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TContext>();
        await MarkPublishedAsync(dbContext, eventId, publishedAt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<OutboxEventEntity>> ClaimBatchAsync(TContext dbContext, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var isPostgres = dbContext.Database.IsNpgsql();
        var claimed = new List<OutboxEventEntity>();

        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (isPostgres)
            {
                var connection = dbContext.Database.GetDbConnection();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction.GetDbTransaction();
                command.CommandText = """
                    SELECT event_id, aggregate_type, aggregate_id, topic, payload_json, correlation_id, tenant_id, published, created_at, published_at
                    FROM outbox_events
                    WHERE published = FALSE
                    ORDER BY created_at, event_id
                    LIMIT @batchSize
                    FOR UPDATE SKIP LOCKED
                    """;
                var batchParameter = command.CreateParameter();
                batchParameter.ParameterName = "@batchSize";
                batchParameter.Value = _options.BatchSize;
                command.Parameters.Add(batchParameter);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    claimed.Add(new OutboxEventEntity
                    {
                        EventId = reader.GetString(0),
                        AggregateType = reader.GetString(1),
                        AggregateId = reader.GetString(2),
                        Topic = reader.GetString(3),
                        PayloadJson = reader.GetString(4),
                        CorrelationId = reader.GetString(5),
                        TenantId = reader.GetString(6),
                        Published = reader.GetBoolean(7),
                        CreatedAt = reader.GetFieldValue<DateTimeOffset>(8),
                        PublishedAt = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9)
                    });
                }
            }
            else
            {
                var pending = await dbContext.Set<OutboxEventEntity>()
                    .Where(e => !e.Published)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                claimed.AddRange(pending
                    .OrderBy(e => e.CreatedAt)
                    .ThenBy(e => e.EventId, StringComparer.Ordinal)
                    .Take(_options.BatchSize));
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return claimed;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task MarkPublishedAsync(TContext dbContext, string eventId, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Set<OutboxEventEntity>()
            .FirstOrDefaultAsync(e => e.EventId == eventId, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return;
        }

        entity.MarkPublished(publishedAt);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

public static class OutboxServiceCollectionExtensions
{
    public static IServiceCollection AddDeltaOutbox<TContext>(
        this IServiceCollection services,
        Action<OutboxRelayOptions>? configure = null)
        where TContext : DbContext
    {
        var options = new OutboxRelayOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<ITransactionalOutboxPublisher, TransactionalOutboxPublisher>();
        services.AddSingleton<IOutboxRelay, OutboxRelayCoordinator<TContext>>();
        services.AddHostedService<OutboxRelayWorker>();
        return services;
    }
}
