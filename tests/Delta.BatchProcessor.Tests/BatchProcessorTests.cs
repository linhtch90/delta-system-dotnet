using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.BatchProcessor.Data;
using Delta.BatchProcessor.Domain;
using Delta.BatchProcessor.Services;
using Delta.Common.Domain;
using Delta.Outbox;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Delta.BatchProcessor.Tests;

public sealed class BatchProcessorTests
{
    [Fact]
    public async Task LaunchBulkJob_ProcessesPartitionsAndQuarantinesPoisonPills()
    {
        await using var factory = new BatchFactory();
        using var client = factory.CreateClient();
        var request = new BatchJobLaunchRequest
        {
            JobName = BatchJobNames.BulkTransactionIngestion,
            PartitionCount = 2,
            ChunkSize = 10,
            Parameters = new Dictionary<string, string> { ["batchId"] = "batch-test-1" },
            InlineItems =
            [
                Item("i1", "acc-1", 100m, "tenant-a", 0.1),
                Item("i2", "acc-2", 200m, "tenant-a", 0.2),
                Item("i3", "acc-3", 300m, "tenant-b", 0.3),
                Item("i4", "acc-4", 400m, "tenant-b", 0.4),
                Item("i5", "acc-5", 500m, "tenant-c", 0.5),
                Item("bad-neg", "acc-6", -5m, "tenant-c", 0.1),
                new BulkTransactionItem("bad-sanctioned", "tenant-c", "acc-7", "cp", 10m, "USD", "SANCTIONED_REGION", 0.1, DateTimeOffset.UtcNow)
            ]
        };

        var response = await PostLaunchAsync(client, request, "idem-bulk-1");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Expected 200 but got {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal("COMPLETED", root.GetProperty("status").GetString());
        Assert.Equal(7, root.GetProperty("recordsRead").GetInt64());
        Assert.Equal(5, root.GetProperty("recordsWritten").GetInt64());
        Assert.Equal(2, root.GetProperty("recordsSkipped").GetInt64());
        Assert.Equal(2, root.GetProperty("partitionsExecuted").GetInt32());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        Assert.Equal(5, await db.LedgerEntries.CountAsync());
        Assert.Equal(2, await db.BatchDeadLetters.CountAsync(d => d.BatchId == "batch-test-1"));
        Assert.Equal(7, await db.StagingItems.CountAsync());
    }

    [Fact]
    public async Task LaunchUnknownJob_Returns400ValidationProblem()
    {
        await using var factory = new BatchFactory();
        using var client = factory.CreateClient();

        var response = await PostLaunchAsync(client, new BatchJobLaunchRequest { JobName = "doesNotExist" }, "idem-unknown");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("UNKNOWN_BATCH_JOB", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task DailySettlement_ProducesTenantReports()
    {
        await using var factory = new BatchFactory();
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<BatchDbContext>();
            db.LedgerEntries.AddRange(
                Ledger("tx-a1", "tenant-a", 100m, 0.10),
                Ledger("tx-a2", "tenant-a", 200m, 0.60),
                Ledger("tx-b1", "tenant-b", 50m, 0.20));
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var response = await PostLaunchAsync(client, new BatchJobLaunchRequest
        {
            JobName = BatchJobNames.DailySettlementReconciliation,
            SettlementDate = "2026-12-18"
        }, "idem-eod");

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var executionJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("COMPLETED", executionJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, executionJson.RootElement.GetProperty("partitionsExecuted").GetInt32());

        var reportsResponse = await client.GetAsync("/api/v1/batch/settlements/2026-12-18");
        reportsResponse.EnsureSuccessStatusCode();
        using var reportsJson = JsonDocument.Parse(await reportsResponse.Content.ReadAsStringAsync());
        var reports = reportsJson.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, reports.Count);
        Assert.Equal("tenant-a", reports[0].GetProperty("tenantId").GetString());
        Assert.Equal(2, reports[0].GetProperty("settledCount").GetInt64());
        Assert.Equal(300m, reports[0].GetProperty("totalSettledVolume").GetDecimal());
        Assert.Equal(0.35, reports[0].GetProperty("averageRiskScore").GetDouble(), 3);
        Assert.Equal(1, reports[0].GetProperty("discrepancyCount").GetInt64());
        Assert.Equal("tenant-b", reports[1].GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task OutboxHousekeeping_ArchivesAndPrunesOnlyEligiblePublishedRows()
    {
        await using var factory = new BatchFactory();
        var now = DateTimeOffset.UtcNow;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<BatchDbContext>();
            db.OutboxEvents.AddRange(
                Outbox("old-published", published: true, publishedAt: now.AddDays(-10)),
                Outbox("recent-published", published: true, publishedAt: now.AddDays(-1)),
                Outbox("old-unpublished", published: false, publishedAt: null));
            await db.SaveChangesAsync();
        }

        var cutoff = now.AddDays(-7).ToUnixTimeMilliseconds();
        using var client = factory.CreateClient();
        var response = await PostLaunchAsync(client, new BatchJobLaunchRequest
        {
            JobName = BatchJobNames.OutboxHousekeeping,
            Parameters = new Dictionary<string, string> { ["cutoffEpochMillis"] = cutoff.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        }, "idem-housekeeping");

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var executionJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("COMPLETED", executionJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, executionJson.RootElement.GetProperty("recordsRead").GetInt64());
        Assert.Equal(1, executionJson.RootElement.GetProperty("recordsWritten").GetInt64());

        using var assertScope = factory.Services.CreateScope();
        var assertDb = assertScope.ServiceProvider.GetRequiredService<BatchDbContext>();
        Assert.Equal(["old-published"], await assertDb.ArchivedOutboxEvents.Select(e => e.EventId).ToListAsync());
        var remaining = await assertDb.OutboxEvents.Select(e => e.EventId).OrderBy(id => id).ToListAsync();
        Assert.Equal(["old-unpublished", "recent-published"], remaining);
    }

    [Fact]
    public async Task GetExecution_UnknownIdReturns404Problem()
    {
        await using var factory = new BatchFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/batch/executions/999999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("BATCH_EXECUTION_NOT_FOUND", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public void Partitioner_IsDeterministicAndStableAcrossCalls()
    {
        var first = DeterministicBuckets.Bucket("account-123", 8);
        var second = DeterministicBuckets.Bucket("account-123", 8);

        Assert.Equal(first, second);
        Assert.InRange(first, 0, 7);
        Assert.Equal(0, DeterministicBuckets.Bucket(null, 8));
        Assert.Equal(0, DeterministicBuckets.Bucket("acc", 1));
        Assert.Equal(0, DeterministicBuckets.Bucket("acc", 0));
    }

    [Fact]
    public void Validator_RejectsCorruptRowsAndMapsValidRows()
    {
        var valid = new BatchStagingItemEntity
        {
            ItemSeq = 1,
            BatchId = "b1",
            PartitionBucket = 0,
            ItemId = "i1",
            TenantId = "t",
            AccountId = "a",
            CounterpartyId = "c",
            Amount = 10m,
            Currency = "USD",
            Region = "US-EAST",
            RiskScore = 0.1,
            OccurredAt = DateTimeOffset.UtcNow
        };

        var mapped = BulkItemValidator.Validate(valid);
        Assert.Equal("i1", mapped.TransactionId);
        Assert.Equal("batch-b1", mapped.CorrelationId);
        Assert.Equal(10m, mapped.NewBalance);

        Assert.Throws<CorruptBatchItemException>(() => BulkItemValidator.Validate(new BatchStagingItemEntity { Amount = 0m, AccountId = "a" }));
        Assert.Throws<CorruptBatchItemException>(() => BulkItemValidator.Validate(new BatchStagingItemEntity { Amount = 6_000_000m, AccountId = "a" }));
        Assert.Throws<CorruptBatchItemException>(() => BulkItemValidator.Validate(new BatchStagingItemEntity { Amount = 1m, AccountId = "" }));
        Assert.Throws<CorruptBatchItemException>(() => BulkItemValidator.Validate(new BatchStagingItemEntity { Amount = 1m, AccountId = "a", Region = "SANCTIONED_REGION" }));
        Assert.Throws<CorruptBatchItemException>(() => BulkItemValidator.Validate(new BatchStagingItemEntity { Amount = 1m, AccountId = "a", RiskScore = 0.85 }));
    }

    private static BulkTransactionItem Item(string id, string accountId, decimal amount, string tenantId, double riskScore) =>
        new(id, tenantId, accountId, "cp-1", amount, "USD", "US-EAST", riskScore, DateTimeOffset.UtcNow);

    private static BatchLedgerEntryEntity Ledger(string transactionId, string tenantId, decimal amount, double riskScore) =>
        new()
        {
            TransactionId = transactionId,
            CorrelationId = "corr",
            TenantId = tenantId,
            AccountId = "acc",
            CounterpartyId = "cp",
            Amount = amount,
            Currency = "USD",
            Region = "US-EAST",
            RiskScore = riskScore,
            ResultingBalance = amount,
            CommittedAt = DateTimeOffset.UtcNow
        };

    private static OutboxEventEntity Outbox(string eventId, bool published, DateTimeOffset? publishedAt) =>
        new()
        {
            EventId = eventId,
            AggregateType = "TRANSACTION",
            AggregateId = "tx-" + eventId,
            Topic = OutboxEventEntity.TopicValidatedTransactions,
            PayloadJson = "{}",
            CorrelationId = "corr",
            TenantId = "tenant-a",
            Published = published,
            CreatedAt = publishedAt ?? DateTimeOffset.UtcNow.AddDays(-10),
            PublishedAt = publishedAt
        };

    private static Task<HttpResponseMessage> PostLaunchAsync(HttpClient client, BatchJobLaunchRequest request, string idempotencyKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/batch/jobs/launch")
        {
            Content = JsonContent.Create(request, options: DeltaJson.Options)
        };
        message.Headers.Add("X-Tenant-Id", "tenant-default");
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(message);
    }

    private sealed class BatchFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"delta-batch-tests-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Batch"] = $"Data Source={_dbPath};Default Timeout=30",
                    ["Delta:Batch:RecurringEnabled"] = "false",
                    ["Delta:Batch:LaunchSyncWaitMillis"] = "10000",
                    ["Delta:Batch:Quartz:PersistentEnabled"] = "false",
                    ["Delta:Observability:OtlpEnabled"] = "false"
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
            }
        }
    }
}
