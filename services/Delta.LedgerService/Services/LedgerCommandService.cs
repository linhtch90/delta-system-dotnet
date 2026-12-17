using System.Net;
using Delta.Common.Domain;
using Delta.LedgerService.Data;
using Delta.LedgerService.Domain;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Delta.LedgerService.Services;

public sealed class LedgerCommandService
{
    public const string ValidatedTransactionsTopic = OutboxEventEntity.TopicValidatedTransactions;

    private readonly LedgerDbContext _dbContext;
    private readonly ITransactionalOutboxPublisher _outboxPublisher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LedgerCommandService> _logger;

    public LedgerCommandService(
        LedgerDbContext dbContext,
        ITransactionalOutboxPublisher outboxPublisher,
        TimeProvider timeProvider,
        ILogger<LedgerCommandService> logger)
    {
        _dbContext = dbContext;
        _outboxPublisher = outboxPublisher;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<LedgerEntryDto> CommitTransactionAsync(LedgerEntryDto command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var now = _timeProvider.GetUtcNow();
        var transactionId = string.IsNullOrWhiteSpace(command.TransactionId)
            ? Guid.NewGuid().ToString("D")
            : command.TransactionId;
        var correlationId = string.IsNullOrWhiteSpace(command.CorrelationId)
            ? RequestContextHolder.Current.CorrelationId
            : command.CorrelationId;
        var tenantId = string.IsNullOrWhiteSpace(command.TenantId)
            ? RequestContextHolder.Current.TenantId
            : command.TenantId;

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = await _dbContext.AccountBalances
                .FirstOrDefaultAsync(a => a.AccountId == command.AccountId, cancellationToken)
                .ConfigureAwait(false);

            if (account is null)
            {
                account = new AccountBalanceEntity
                {
                    AccountId = command.AccountId,
                    TenantId = tenantId,
                    Balance = 0m,
                    Currency = command.Currency,
                    Version = 0,
                    UpdatedAt = now
                };
                _dbContext.AccountBalances.Add(account);
            }

            var newBalance = account.ApplyMovement(command.Amount, now);

            var entry = new LedgerEntryEntity
            {
                TransactionId = transactionId,
                CorrelationId = correlationId,
                TenantId = tenantId,
                AccountId = command.AccountId,
                CounterpartyId = command.CounterpartyId,
                Amount = command.Amount,
                Currency = command.Currency,
                Region = command.Region,
                RiskScore = command.RiskScore,
                ResultingBalance = newBalance,
                CommittedAt = now
            };
            _dbContext.LedgerEntries.Add(entry);

            var domainEvent = new ValidatedTransactionEvent(
                Guid.NewGuid().ToString("D"),
                transactionId,
                correlationId,
                tenantId,
                command.AccountId,
                command.CounterpartyId,
                command.Amount,
                command.Currency,
                command.Region,
                command.RiskScore,
                newBalance,
                now);

            var outboxEvent = OutboxEventEntity.ForTransaction(domainEvent, new RequestContext(correlationId, tenantId, null, now), now);
            _outboxPublisher.Publish(outboxEvent, _dbContext);

            await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Ledger transaction committed {TransactionId} for account {AccountId} with resulting balance {Balance}",
                    transactionId,
                    command.AccountId,
                    newBalance);
            }

            return new LedgerEntryDto(
                transactionId,
                correlationId,
                tenantId,
                command.AccountId,
                command.CounterpartyId,
                command.Amount,
                command.Currency,
                command.Region,
                command.RiskScore,
                newBalance,
                now);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw new DeltaBusinessException(HttpStatusCode.Conflict, "OPTIMISTIC_LOCK_CONFLICT", "Account balance was modified concurrently; retry the command.", exception);
        }
        catch (DbUpdateException exception) when (IsDuplicateKey(exception))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw new DeltaBusinessException(HttpStatusCode.Conflict, "DUPLICATE_TRANSACTION", $"Transaction {transactionId} was already committed.", exception);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsDuplicateKey(DbUpdateException exception)
    {
        if (exception.InnerException is PostgresException postgres && postgres.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return true;
        }

        var message = exception.InnerException?.Message ?? string.Empty;
        return message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
    }
}
