using System.Collections.Concurrent;
using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.Cache;

public sealed class DistributedIdempotencyService : IIdempotencyService
{
    private const string AcquiredPrefix = "ACQUIRED:";
    private const string CompletedPrefix = "D";

    private readonly IDistributedKV _kv;
    private readonly TimeProvider _timeProvider;

    public DistributedIdempotencyService(IDistributedKV kv, TimeProvider? timeProvider = null)
    {
        _kv = kv;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> TryAcquireAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var redisKey = CacheKeyPrefixes.IdempotencyPrefix + idempotencyKey;
        var lockToken = Guid.NewGuid().ToString("N");
        var ttlSeconds = (int)TimeSpan.FromSeconds(30).TotalSeconds;

        var acquired = await _kv.SetIfNotExistsAsync(redisKey, lockToken, TimeSpan.FromSeconds(ttlSeconds), cancellationToken).ConfigureAwait(false);
        return acquired ? lockToken : string.Empty;
    }

    public async Task CompleteAsync(string idempotencyKey, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var redisKey = CacheKeyPrefixes.IdempotencyPrefix + idempotencyKey;
        var existing = await _kv.GetAsync(redisKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing != lockToken && !existing.StartsWith(CompletedPrefix, StringComparison.Ordinal))
        {
            return;
        }

        await _kv.SetAsync(redisKey, CompletedPrefix + responseJson, ttl, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string idempotencyKey, string lockToken, CancellationToken cancellationToken = default)
    {
        var redisKey = CacheKeyPrefixes.IdempotencyPrefix + idempotencyKey;
        var existing = await _kv.GetAsync(redisKey, cancellationToken).ConfigureAwait(false);
        if (existing == lockToken)
        {
            await _kv.DeleteAsync(redisKey, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IdempotencyLookup> LookupAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var redisKey = CacheKeyPrefixes.IdempotencyPrefix + idempotencyKey;
        var existing = await _kv.GetAsync(redisKey, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return new IdempotencyLookup(IdempotencyLookup.IdempotencyState.Missing, null, null);
        }

        if (existing.StartsWith(CompletedPrefix, StringComparison.Ordinal))
        {
            return new IdempotencyLookup(IdempotencyLookup.IdempotencyState.Completed, existing[1..], null);
        }

        return new IdempotencyLookup(IdempotencyLookup.IdempotencyState.InProgress, null, existing);
    }
}

public sealed class InProcessIdempotencyService : IIdempotencyService
{
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InProcessIdempotencyService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<string> TryAcquireAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var token = Guid.NewGuid().ToString("N");
        var candidate = new State(token, null, now.AddSeconds(30));

        while (true)
        {
            if (_states.TryGetValue(idempotencyKey, out var existing))
            {
                if (existing.ExpiresAtUtc > now)
                {
                    return Task.FromResult(string.Empty);
                }

                if (_states.TryUpdate(idempotencyKey, candidate, existing))
                {
                    return Task.FromResult(token);
                }
            }
            else if (_states.TryAdd(idempotencyKey, candidate))
            {
                return Task.FromResult(token);
            }
        }
    }

    public Task CompleteAsync(string idempotencyKey, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (_states.TryGetValue(idempotencyKey, out var existing) && existing.LockToken != lockToken)
        {
            return Task.CompletedTask;
        }

        _states[idempotencyKey] = new State(lockToken, responseJson, now.Add(ttl));
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string idempotencyKey, string lockToken, CancellationToken cancellationToken = default)
    {
        if (_states.TryGetValue(idempotencyKey, out var existing) && existing.LockToken == lockToken)
        {
            _states.TryRemove(idempotencyKey, out _);
        }

        return Task.CompletedTask;
    }

    public Task<IdempotencyLookup> LookupAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (!_states.TryGetValue(idempotencyKey, out var state) || state.ExpiresAtUtc <= _timeProvider.GetUtcNow())
        {
            return Task.FromResult(new IdempotencyLookup(IdempotencyLookup.IdempotencyState.Missing, null, null));
        }

        return Task.FromResult(state.ResponseJson is not null
            ? new IdempotencyLookup(IdempotencyLookup.IdempotencyState.Completed, state.ResponseJson, null)
            : new IdempotencyLookup(IdempotencyLookup.IdempotencyState.InProgress, null, state.LockToken));
    }

    private sealed record State(string LockToken, string? ResponseJson, DateTimeOffset ExpiresAtUtc);
}

public static class IdempotencyResponse
{
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, DeltaJson.Options);

    public static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, DeltaJson.Options);
}
