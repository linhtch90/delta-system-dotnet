using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.Common.Domain;
using Delta.LedgerService.Data;
using Delta.LedgerService.Services;
using Delta.Outbox;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Delta.LedgerService.Tests;

public sealed class LedgerServiceTests
{
    [Fact]
    public async Task Controller_RecordsTwoEntriesAndAccumulatesBalance()
    {
        await using var factory = new LedgerFactory();
        using var client = factory.CreateClient();

        var first = await client.PostAsJsonAsync("/api/v1/ledger/entries", new LedgerEntryDto(
            "tx-1", "corr-1", "tenant-fin", "acc-1", "merchant-99", 150.25m, "USD", "US-EAST", 0.03, 0m, DateTimeOffset.UtcNow), DeltaJson.Options);
        var second = await client.PostAsJsonAsync("/api/v1/ledger/entries", new LedgerEntryDto(
            "tx-2", "corr-2", "tenant-fin", "acc-1", "merchant-99", 49.75m, "USD", "US-EAST", 0.02, 0m, DateTimeOffset.UtcNow), DeltaJson.Options);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(150.25m, firstJson.RootElement.GetProperty("newBalance").GetDecimal());
        Assert.Equal(200.00m, secondJson.RootElement.GetProperty("newBalance").GetDecimal());
    }

    [Fact]
    public async Task Service_StagesOutboxEventInSameTransaction()
    {
        await using var factory = new LedgerFactory();
        var command = new LedgerEntryDto(
            "tx-outbox-1", "corr-1", "tenant-fin", "acc-outbox", "merchant-1", 10m, "USD", "US-EAST", 0.01, 0m, DateTimeOffset.UtcNow);

        await factory.InvokeAsync(async services =>
        {
            var service = services.GetRequiredService<LedgerCommandService>();
            await service.CommitTransactionAsync(command);
        });

        await factory.InvokeAsync(async services =>
        {
            var db = services.GetRequiredService<LedgerDbContext>();
            var outbox = await db.OutboxEvents.SingleAsync();
            Assert.Equal("tx-outbox-1", outbox.AggregateId);
            Assert.Equal(OutboxEventEntity.TopicValidatedTransactions, outbox.Topic);
            Assert.False(outbox.Published);
        });
    }

    [Fact]
    public async Task Service_RejectsDuplicateTransactionId()
    {
        await using var factory = new LedgerFactory();
        var command = new LedgerEntryDto(
            "tx-dup-1", "corr-1", "tenant-fin", "acc-dup", "merchant-1", 10m, "USD", "US-EAST", 0.01, 0m, DateTimeOffset.UtcNow);

        await factory.InvokeAsync(async services => await services.GetRequiredService<LedgerCommandService>().CommitTransactionAsync(command));

        var exception = await Assert.ThrowsAsync<DeltaBusinessException>(() =>
            factory.InvokeAsync(async services => await services.GetRequiredService<LedgerCommandService>().CommitTransactionAsync(command)));

        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
        Assert.Equal("DUPLICATE_TRANSACTION", exception.ErrorCode);
    }

    [Fact]
    public async Task Service_UsesAmbientContextWhenCorrelationAndTenantAreBlank()
    {
        await using var factory = new LedgerFactory();
        var command = new LedgerEntryDto(
            "tx-ctx-1", "", "", "acc-ctx", "merchant-1", 10m, "USD", "US-EAST", 0.01, 0m, DateTimeOffset.UtcNow);

        using (RequestContextHolder.BeginScope(new RequestContext("ambient-corr", "ambient-tenant", "idem-1")))
        {
            await factory.InvokeAsync(async services => await services.GetRequiredService<LedgerCommandService>().CommitTransactionAsync(command));
        }

        await factory.InvokeAsync(async services =>
        {
            var entry = await services.GetRequiredService<LedgerDbContext>().LedgerEntries.SingleAsync(e => e.TransactionId == "tx-ctx-1");
            Assert.Equal("ambient-corr", entry.CorrelationId);
            Assert.Equal("ambient-tenant", entry.TenantId);
        });
    }

    [Fact]
    public async Task DbModel_ConfiguredWithOptimisticConcurrencyToken()
    {
        await using var factory = new LedgerFactory();

        await factory.InvokeAsync(services =>
        {
            var db = services.GetRequiredService<LedgerDbContext>();
            var accountMetadata = db.Model.FindEntityType(typeof(Domain.AccountBalanceEntity))!;
            var version = accountMetadata.FindProperty("Version")!;
            Assert.True(version.IsConcurrencyToken);
            return Task.CompletedTask;
        });
    }

    private sealed class LedgerFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _connection.Open();
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<LedgerDbContext>>();
                services.RemoveAll<LedgerDbContext>();
                services.AddDbContext<LedgerDbContext>(options => options.UseSqlite(_connection));

                services.RemoveAll<IDeltaMessageProducer>();
                services.AddSingleton(Substitute.For<IDeltaMessageProducer>());
            });
        }

        public async Task InvokeAsync(Func<IServiceProvider, Task> action)
        {
            using var scope = Services.CreateScope();
            await action(scope.ServiceProvider);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
