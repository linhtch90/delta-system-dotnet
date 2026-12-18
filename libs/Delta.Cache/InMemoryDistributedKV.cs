using System.Collections.Concurrent;
using System.Globalization;

namespace Delta.Cache;

public sealed class InMemoryDistributedKV : IDistributedKV
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _idempotencySync = new();
    private readonly ConcurrentDictionary<string, List<Func<string, Task>>> _subscriptions = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryDistributedKV(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            return Task.FromResult<string?>(null);
        }

        if (entry.ExpiresAtUtc is not null && entry.ExpiresAtUtc <= _timeProvider.GetUtcNow())
        {
            _entries.TryRemove(key, out _);
            return Task.FromResult<string?>(null);
        }

        return Task.FromResult<string?>(entry.Value);
    }

    public Task SetAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        _entries[key] = new Entry(value, expiry is null ? null : _timeProvider.GetUtcNow().Add(expiry.Value));
        return Task.CompletedTask;
    }

    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var candidate = new Entry(value, now.Add(expiry));
        while (true)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.ExpiresAtUtc is null || existing.ExpiresAtUtc > now)
                {
                    return Task.FromResult(false);
                }

                if (_entries.TryUpdate(key, candidate, existing))
                {
                    return Task.FromResult(true);
                }
            }
            else if (_entries.TryAdd(key, candidate))
            {
                return Task.FromResult(true);
            }
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_entries.TryRemove(key, out _));

    public async Task<long> PublishAsync(string channel, string message, CancellationToken cancellationToken = default)
    {
        if (!_subscriptions.TryGetValue(channel, out var handlers))
        {
            return 0;
        }

        List<Func<string, Task>> snapshot;
        lock (handlers)
        {
            snapshot = handlers.ToList();
        }

        foreach (var handler in snapshot)
        {
            await handler(message).ConfigureAwait(false);
        }

        return snapshot.Count;
    }

    public Task SubscribeAsync(string channel, Func<string, Task> onMessage, CancellationToken cancellationToken = default)
    {
        var handlers = _subscriptions.GetOrAdd(channel, _ => []);
        lock (handlers)
        {
            handlers.Add(onMessage);
        }

        return Task.CompletedTask;
    }

    public Task<long> EvaluateTokenBucketAsync(string key, int capacity, double refillPerSecond, long cost, TimeSpan window, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var updatedAt = _entries.TryGetValue(key, out var existing) && existing.ExpiresAtUtc > now
            ? DateTimeOffset.Parse(existing.Value.Split('|')[0], CultureInfo.InvariantCulture)
            : now;
        var tokens = existing is not null && existing.ExpiresAtUtc > now
            ? double.Parse(existing.Value.Split('|')[1], CultureInfo.InvariantCulture)
            : capacity;

        var elapsedSeconds = Math.Max(0, (now - updatedAt).TotalSeconds);
        tokens = Math.Min(capacity, tokens + elapsedSeconds * refillPerSecond);

        if (tokens >= cost)
        {
            tokens -= cost;
            _entries[key] = new Entry($"{now.ToString("O", CultureInfo.InvariantCulture)}|{tokens.ToString("R", CultureInfo.InvariantCulture)}", now.Add(window));
            return Task.FromResult(1L);
        }

        _entries[key] = new Entry($"{now.ToString("O", CultureInfo.InvariantCulture)}|{tokens.ToString("R", CultureInfo.InvariantCulture)}", now.Add(window));
        return Task.FromResult(0L);
    }

    public Task<long> EvaluateFixedWindowAsync(string key, int capacity, TimeSpan window, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (_entries.TryGetValue(key, out var existing) && existing.ExpiresAtUtc is not null && existing.ExpiresAtUtc > now)
        {
            var current = int.Parse(existing.Value, CultureInfo.InvariantCulture);
            if (current + 1 > capacity)
            {
                return Task.FromResult(-1L);
            }

            current++;
            _entries[key] = new Entry(current.ToString(CultureInfo.InvariantCulture), existing.ExpiresAtUtc);
            return Task.FromResult((long)(capacity - current));
        }

        _entries[key] = new Entry("1", now.Add(window));
        return Task.FromResult((long)(capacity - 1));
    }

    public Task<string> AcquireIdempotencyAsync(string key, string lockToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        lock (_idempotencySync)
        {
            var now = _timeProvider.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing) && (existing.ExpiresAtUtc is null || existing.ExpiresAtUtc > now))
            {
                return Task.FromResult(existing.Value);
            }

            _entries[key] = new Entry(lockToken, now.Add(ttl));
            return Task.FromResult(IdempotencyConstants.AcquiredPrefix + lockToken);
        }
    }

    public Task<bool> CompleteIdempotencyAsync(string key, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        lock (_idempotencySync)
        {
            var now = _timeProvider.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing)
                && (existing.ExpiresAtUtc is null || existing.ExpiresAtUtc > now)
                && existing.Value != lockToken
                && !existing.Value.StartsWith(IdempotencyConstants.CompletedPrefix, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _entries[key] = new Entry(IdempotencyConstants.CompletedPrefix + responseJson, now.Add(ttl));
            return Task.FromResult(true);
        }
    }

    public Task<bool> ReleaseIdempotencyAsync(string key, string lockToken, CancellationToken cancellationToken = default)
    {
        lock (_idempotencySync)
        {
            if (_entries.TryGetValue(key, out var existing) && existing.Value == lockToken)
            {
                return Task.FromResult(_entries.TryRemove(key, out _));
            }

            return Task.FromResult(false);
        }
    }

    private sealed record Entry(string Value, DateTimeOffset? ExpiresAtUtc);
}
