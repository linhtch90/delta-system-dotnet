using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.StreamProcessor.Processing;
using Delta.StreamProcessor.Sinks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Delta.StreamProcessor.Tests;

public sealed class StreamProcessorTests
{
    private static ValidatedTransactionEvent Event(string txId, string tenantId, DateTimeOffset occurredAt) =>
        new("ev-" + txId, txId, "corr-" + txId, tenantId, "acc-1", "merchant-1", 100.00m, "USD", "US-EAST", 0.04, 500.00m, occurredAt);

    private static PolyglotAnalyticsSink OfflineSink() =>
        new(CreateCache(), null, null, NullLogger<PolyglotAnalyticsSink>.Instance);

    private static TwoTierNearCache CreateCache() =>
        new(new MemoryCache(new MemoryCacheOptions()), new InMemoryDistributedKV(), subscribeInvalidation: false);

    [Fact]
    public async Task MicroBatchesValidEventsAndIsolatesPoisonPillsToDlq()
    {
        var sink = OfflineSink();
        var processor = new ValidatedTransactionStreamProcessor(sink, null, 3, NullLogger<ValidatedTransactionStreamProcessor>.Instance);
        var occurredAt = DateTimeOffset.Parse("2026-11-16T10:15:30Z", CultureInfo.InvariantCulture);
        var rawBatch = new List<string>();
        for (var i = 1; i <= 7; i++)
        {
            rawBatch.Add(DeltaJson.Serialize(Event("tx-" + i, "tenant-stream", occurredAt)));
        }

        rawBatch.Add("{malformed-json-payload");

        var processed = await processor.ProcessRawBatchAsync(rawBatch);

        Assert.Equal(7, processed);
        Assert.Equal(7, sink.GetClickHouseCountForTenant("tenant-stream"));
        Assert.Equal(7, sink.GetScyllaPartition("tenant-stream", "2026-11-16").Count);
        Assert.Single(processor.DlqBuffer);
    }

    [Fact]
    public async Task EmptyValidEventsReturnsZeroAndDoesNotFail()
    {
        var processor = new ValidatedTransactionStreamProcessor(OfflineSink(), null, 3, NullLogger<ValidatedTransactionStreamProcessor>.Instance);

        var processed = await processor.ProcessRawBatchAsync(["{bad", """{"transactionId":"","tenantId":"t"}"""]);

        Assert.Equal(0, processed);
        Assert.Equal(2, processor.DlqBuffer.Count);
    }

    [Fact]
    public async Task ClickHouseSink_InitializesSchemaOnceAndStreamsJsonEachRow()
    {
        var bodies = new List<string>();
        var uris = new List<string>();
        var handler = new CaptureHandler(request =>
        {
            uris.Add(request.RequestUri!.ToString());
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var sink = new ClickHouseHttpSinkClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8123") });
        var e1 = Event("tx-ch-1", "tenant-ch", DateTimeOffset.Parse("2026-12-06T10:00:00Z", CultureInfo.InvariantCulture));
        var e2 = Event("tx-ch-2", "tenant-ch", DateTimeOffset.Parse("2026-12-06T10:01:00Z", CultureInfo.InvariantCulture));

        var written1 = await sink.InsertMicroBatchAsync([e1, e2]);
        var written2 = await sink.InsertMicroBatchAsync([e1]);

        Assert.Equal(2, written1);
        Assert.Equal(1, written2);
        Assert.Equal(4, bodies.Count);
        Assert.Contains("CREATE DATABASE IF NOT EXISTS delta_analytics", bodies[0], StringComparison.Ordinal);
        Assert.Contains("ENGINE = MergeTree", bodies[1], StringComparison.Ordinal);
        Assert.Contains("FORMAT", uris[2], StringComparison.Ordinal);
        Assert.Equal(2, bodies[2].Trim().Split('\n').Length);
        Assert.Contains("\"transaction_id\":\"tx-ch-1\"", bodies[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScyllaSink_GroupsByTenantAndDayIntoUnloggedBatches()
    {
        var executor = Substitute.For<IScyllaBatchExecutor>();
        var sink = new ScyllaCqlTelemetrySinkClient(executor);
        var events = new[]
        {
            Event("tx-s1", "tenant-a", DateTimeOffset.Parse("2026-12-06T08:00:00Z", CultureInfo.InvariantCulture)),
            Event("tx-s2", "tenant-a", DateTimeOffset.Parse("2026-12-06T09:00:00Z", CultureInfo.InvariantCulture)),
            Event("tx-s3", "tenant-a", DateTimeOffset.Parse("2026-12-07T09:00:00Z", CultureInfo.InvariantCulture))
        };

        var written = await sink.WritePartitionedBatchAsync(events);

        Assert.Equal(3, written);
        await executor.Received(1).EnsureSchemaAsync(Arg.Any<CancellationToken>());
        await executor.Received(2).ExecuteBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await executor.Received(1).ExecuteBatchAsync(
            Arg.Is<IReadOnlyList<ValidatedTransactionEvent>>(b => b.Count == 2),
            "2026-12-06",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PolyglotSink_DegradesToLocalBuffersWhenExternalSinksFail()
    {
        var failingScylla = Substitute.For<IScyllaSinkClient>();
        failingScylla.WritePartitionedBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("scylla down")));
        var failingClickHouse = Substitute.For<IClickHouseSinkClient>();
        failingClickHouse.InsertMicroBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("clickhouse down")));
        var cache = Substitute.For<ITwoTierNearCache>();
        var sink = new PolyglotAnalyticsSink(cache, failingScylla, failingClickHouse, NullLogger<PolyglotAnalyticsSink>.Instance);
        var transactionEvent = Event("tx-1", "tenant-a", DateTimeOffset.Parse("2026-12-06T08:00:00Z", CultureInfo.InvariantCulture));

        Assert.Equal(1, await sink.WriteScyllaTimeSeriesBatchAsync([transactionEvent]));
        Assert.Equal(1, await sink.WriteClickHouseOlapBatchAsync([transactionEvent]));
        Assert.Equal(1, sink.UpdateRedisAndInvalidateProjections([transactionEvent]));

        Assert.Equal(1, sink.GetClickHouseCountForTenant("tenant-a"));
        Assert.Single(sink.GetScyllaPartition("tenant-a", "2026-12-06"));
        cache.Received(1).Invalidate(CacheKeyPrefixes.AnalyticsPrefix + "tenant-a");
    }

    [Fact]
    public async Task Processor_FansOutEachMicroBatchToAllSinks()
    {
        var scylla = Substitute.For<IScyllaSinkClient>();
        scylla.WritePartitionedBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.ArgAt<IReadOnlyList<ValidatedTransactionEvent>>(0).Count));
        var clickHouse = Substitute.For<IClickHouseSinkClient>();
        clickHouse.InsertMicroBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.ArgAt<IReadOnlyList<ValidatedTransactionEvent>>(0).Count));
        var cache = Substitute.For<ITwoTierNearCache>();
        var sink = new PolyglotAnalyticsSink(cache, scylla, clickHouse, NullLogger<PolyglotAnalyticsSink>.Instance);
        var processor = new ValidatedTransactionStreamProcessor(sink, null, 3, NullLogger<ValidatedTransactionStreamProcessor>.Instance);
        var occurredAt = new DateTimeOffset(2026, 11, 16, 10, 15, 30, TimeSpan.Zero);
        var payloads = Enumerable.Range(1, 7)
            .Select(i => DeltaJson.Serialize(Event("tx-" + i, "tenant-a", occurredAt)))
            .ToList();

        var processed = await processor.ProcessRawBatchAsync(payloads);

        Assert.Equal(7, processed);
        await scylla.Received(3).WritePartitionedBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>());
        await clickHouse.Received(3).InsertMicroBatchAsync(Arg.Any<IReadOnlyList<ValidatedTransactionEvent>>(), Arg.Any<CancellationToken>());
        cache.Received(3).Invalidate(CacheKeyPrefixes.AnalyticsPrefix + "tenant-a");
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
