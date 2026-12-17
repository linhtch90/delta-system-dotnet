using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.IngestionService.Clients;
using Delta.IngestionService.UseCases;
using Delta.RiskEngine.Services;
using Delta.StreamProcessor.Processing;
using Delta.StreamProcessor.Sinks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Delta.LoadAndChaos.Tests;

public sealed class HighLoadAndChaosTests
{
    private static TransactionCommand Command(int index) => new()
    {
        AccountId = "acc-load-" + index.ToString(CultureInfo.InvariantCulture),
        CounterpartyId = "merchant-global",
        Amount = 49.99m,
        Currency = "USD",
        Region = "US-EAST",
        DeviceFingerprint = "fp-verified-device"
    };

    private static TwoTierNearCache Cache() =>
        new(new MemoryCache(new MemoryCacheOptions()), new InMemoryDistributedKV(), subscribeInvalidation: false);

    [Fact]
    public async Task Chaos1_RiskOutageFailsAndReleasesIdempotencyLock()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<RiskDecision>(new HttpRequestException("CHAOS_INJECTED: Risk Engine Connection Refused")));
        var ledger = Substitute.For<ILedgerServiceClient>();
        var idempotency = new InProcessIdempotencyService();
        var useCase = new IngestionOrchestrationUseCase(
            idempotency,
            risk,
            ledger,
            TimeProvider.System,
            NullLogger<IngestionOrchestrationUseCase>.Instance);

        for (var i = 0; i < 50; i++)
        {
            var context = new RequestContext("corr-cb-" + i, "tenant-chaos", "idem-cb-" + i);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                RequestContextHolder.CallWithAsync(context, () => useCase.ProcessTransactionAsync(Command(i))));
        }

        Assert.Equal(IdempotencyLookup.IdempotencyState.Missing, (await idempotency.LookupAsync("idem-cb-0")).State);
        await ledger.DidNotReceive().RecordTransactionAsync(Arg.Any<LedgerEntryDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Chaos2_SlowRiskCacheLoaderIsInterruptedByDeadline()
    {
        var nearCache = Substitute.For<ITwoTierNearCache>();
        nearCache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(400, call.ArgAt<CancellationToken>(3));
                return "STANDARD_TIER";
            });
        var service = new ParallelRiskEvaluationService(nearCache, new RiskEngineOptions { DeadlineMillis = 25 });

        var stopwatch = Stopwatch.StartNew();
        var decision = await service.EvaluateAsync(new RiskEvaluationRequest
        {
            CorrelationId = "corr-slow",
            TenantId = "tenant-slow",
            AccountId = "acc-slow",
            CounterpartyId = "merch-1",
            Amount = 150.00m,
            Currency = "USD",
            Region = "US-EAST",
            DeviceFingerprint = "fp-ok"
        });
        stopwatch.Stop();

        var manual = Assert.IsType<RiskDecision.ManualReviewRequired>(decision);
        Assert.Equal("TIMEOUT_FALLBACK_QUEUE", manual.ReviewQueue);
        Assert.True(stopwatch.ElapsedMilliseconds < 400, $"Expected deadline cut-off well before 400ms but took {stopwatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task Chaos3_LocalRedisOutageDegradesToInMemoryFallback()
    {
        var kv = Substitute.For<IDistributedKV>();
        kv.EvaluateFixedWindowAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(new InvalidOperationException("redis down")));
        var limiter = new Delta.EdgeGateway.RateLimiting.TenantTokenBucketRateLimiter(kv, TimeProvider.System, burstCapacity: 5);

        var remaining = await limiter.CheckAndConsumeTokenAsync("tenant-a");

        Assert.Equal(4, remaining);
    }

    [Fact]
    public async Task Chaos4_FloodWithPoisonPillsProcessesAllValidAndQuarantinesPoisons()
    {
        var sink = new PolyglotAnalyticsSink(Cache(), null, null, NullLogger<PolyglotAnalyticsSink>.Instance);
        var processor = new ValidatedTransactionStreamProcessor(sink, null, 100, NullLogger<ValidatedTransactionStreamProcessor>.Instance);
        const int validCount = 5000;
        var flood = new List<string>(validCount + 25);
        var occurredAt = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= validCount; i++)
        {
            var transactionEvent = new ValidatedTransactionEvent(
                "ev-" + i, "tx-" + i, "corr-" + i, "tenant-flood", "acc-" + (i % 100), "merch-1",
                19.99m, "USD", "US-EAST", 0.02, 1000.00m, occurredAt);
            flood.Add(DeltaJson.Serialize(transactionEvent));
            if (i % 200 == 0)
            {
                flood.Add("""{"corrupted_poison_pill": true, "transactionId": null}""");
            }
        }

        var processed = await processor.ProcessRawBatchAsync(flood);

        Assert.Equal(validCount, processed);
        Assert.Equal(validCount, sink.GetClickHouseCountForTenant("tenant-flood"));
        Assert.Equal(25, processor.DlqBuffer.Count);
    }

    [Fact]
    public async Task HighLoad_10000ConcurrentTransactionsMaintainLowLatency()
    {
        const int totalRequests = 10_000;
        var cache = Cache();
        var idempotency = new InProcessIdempotencyService();
        var riskService = new ParallelRiskEvaluationService(cache, new RiskEngineOptions { DeadlineMillis = 100 });
        var risk = Substitute.For<IRiskEngineClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(riskService.EvaluateAsync(call.ArgAt<RiskEvaluationRequest>(0), call.ArgAt<CancellationToken>(1)).GetAwaiter().GetResult()));
        var ledger = Substitute.For<ILedgerServiceClient>();
        ledger.RecordTransactionAsync(Arg.Any<LedgerEntryDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var command = call.ArgAt<LedgerEntryDto>(0);
                return Task.FromResult(command with { NewBalance = 5000.00m, CommittedAt = DateTimeOffset.UtcNow });
            });
        var useCase = new IngestionOrchestrationUseCase(idempotency, risk, ledger, TimeProvider.System, NullLogger<IngestionOrchestrationUseCase>.Instance);

        for (var w = 0; w < 100; w++)
        {
            var warm = new RequestContext("warm-" + w, "tenant-bench", "idem-warm-" + w);
            await RequestContextHolder.CallWithAsync(warm, () => useCase.ProcessTransactionAsync(Command(w)));
        }

        var latenciesMicros = new ConcurrentBag<long>();
        using var gate = new SemaphoreSlim(64);
        var sw = Stopwatch.StartNew();
        var tasks = new List<Task>(totalRequests);
        for (var i = 0; i < totalRequests; i++)
        {
            var index = i;
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    var context = new RequestContext(
                        "corr-bench-" + index,
                        "tenant-load-" + (index % 10),
                        "idem-bench-" + index);
                    await RequestContextHolder.CallWithAsync(context, () => useCase.ProcessTransactionAsync(Command(index)));
                    latenciesMicros.Add((long)(Stopwatch.GetElapsedTime(started).TotalMicroseconds));
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        await Task.WhenAll(tasks);
        sw.Stop();

        var sorted = latenciesMicros.OrderBy(value => value).ToArray();
        var p50 = sorted[(int)(sorted.Length * 0.50)];
        var p95 = sorted[(int)(sorted.Length * 0.95)];
        var p99 = sorted[(int)(sorted.Length * 0.99)];
        Assert.Equal(totalRequests, sorted.Length);
        Assert.True(p99 < 250_000, $"P99 latency regression: {p99}µs (p50={p50}µs, p95={p95}µs, throughput={totalRequests / sw.Elapsed.TotalSeconds:F0} rps)");
    }

    [Fact]
    public async Task Backpressure_NoisyNeighborThrottledWithoutAffectingVipTenant()
    {
        var kv = new InMemoryDistributedKV(new FixedTimeProvider(new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)));
        var limiter = new Delta.EdgeGateway.RateLimiting.TenantTokenBucketRateLimiter(kv, TimeProvider.System, burstCapacity: 100);

        var allowedNoisy = 0;
        var rejectedNoisy = 0;
        for (var i = 0; i < 250; i++)
        {
            try
            {
                await limiter.CheckAndConsumeTokenAsync("tenant-noisy-attacker");
                allowedNoisy++;
            }
            catch (DeltaBusinessException exception)
            {
                Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, exception.StatusCode);
                Assert.Equal("TENANT_RATE_LIMIT_EXCEEDED", exception.ErrorCode);
                rejectedNoisy++;
            }
        }

        var allowedVip = 0;
        for (var i = 0; i < 100; i++)
        {
            await limiter.CheckAndConsumeTokenAsync("tenant-vip-enterprise");
            allowedVip++;
        }

        Assert.Equal(100, allowedNoisy);
        Assert.Equal(150, rejectedNoisy);
        Assert.Equal(100, allowedVip);
    }

    [Fact]
    public void BulkValidator_Sustains50kRecordThroughput()
    {
        var rows = Enumerable.Range(1, 50_000)
            .Select(i => new Delta.BatchProcessor.Domain.BatchStagingItemEntity
            {
                ItemSeq = i,
                BatchId = "bench",
                PartitionBucket = Delta.BatchProcessor.Services.DeterministicBuckets.Bucket("acc-" + (i % 1000), 8),
                ItemId = "item-" + i,
                TenantId = "tenant-" + (i % 5),
                AccountId = "acc-" + (i % 1000),
                CounterpartyId = "merchant-settlement-hq",
                Amount = 25.00m,
                Currency = "USD",
                Region = "US-EAST",
                RiskScore = 0.03,
                OccurredAt = new DateTimeOffset(2026, 12, 6, 2, 0, 0, TimeSpan.Zero)
            })
            .ToArray();

        var stopwatch = Stopwatch.StartNew();
        var mapped = rows.Select(Delta.BatchProcessor.Services.BulkItemValidator.Validate).ToArray();
        stopwatch.Stop();

        Assert.Equal(50_000, mapped.Length);
        Assert.Equal(mapped.Length, mapped.Select(item => item.TransactionId).Distinct(StringComparer.Ordinal).Count());
        Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"Validation throughput too slow: {stopwatch.ElapsedMilliseconds}ms");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
