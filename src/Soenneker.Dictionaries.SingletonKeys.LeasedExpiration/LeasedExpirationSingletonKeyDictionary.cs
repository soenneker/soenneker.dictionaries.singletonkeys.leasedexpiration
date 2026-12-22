using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Atomics.ValueBools;
using Soenneker.Dictionaries.SingletonKeys.LeasedExpiration.Abstract;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Dictionaries.SingletonKeys.LeasedExpiration;

/// <inheritdoc cref="ILeasedExpirationSingletonKeyDictionary{TKey, TValue}"/>
public class LeasedExpirationSingletonKeyDictionary<TKey, TValue> : ILeasedExpirationSingletonKeyDictionary<TKey, TValue>
    where TKey : notnull
{
    // Only the first table allocation is serialized per closed type. Factories run outside this lock.
    private static readonly Lock _initializationLock = new();
    private volatile ConcurrentDictionary<TKey, LeasedExpirationEntry<TKey, TValue>>? _entries;
    private readonly long _idleExpirationMilliseconds;
    private readonly Timer _sweepTimer;

    private Delegate? _factory;
    private ValueAtomicBool _disposed;
    private ValueAtomicBool _sweeping;

    public TimeSpan IdleExpiration { get; }
    public TimeSpan SweepInterval { get; }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, TimeSpan? sweepInterval = null)
    {
        ValidateIdleExpiration(idleExpiration);

        IdleExpiration = idleExpiration;
        SweepInterval = sweepInterval ?? GetDefaultSweepInterval(idleExpiration);
        ValidateSweepInterval(SweepInterval);

        _idleExpirationMilliseconds = Math.Max(1L, (long)Math.Ceiling(idleExpiration.TotalMilliseconds));
        _sweepTimer = new Timer(static state =>
        {
            var dictionary = (LeasedExpirationSingletonKeyDictionary<TKey, TValue>)state!;
            dictionary.QueueSweep();
        }, this, SweepInterval, SweepInterval);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, Func<TKey, ValueTask<TValue>> func,
        TimeSpan? sweepInterval = null) : this(idleExpiration, sweepInterval)
    {
        SetInitialization(func);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration,
        Func<TKey, CancellationToken, ValueTask<TValue>> func, TimeSpan? sweepInterval = null) : this(idleExpiration,
        sweepInterval)
    {
        SetInitialization(func);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, Func<ValueTask<TValue>> func,
        TimeSpan? sweepInterval = null) : this(idleExpiration, sweepInterval)
    {
        SetInitialization(func);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, Func<TKey, TValue> func,
        TimeSpan? sweepInterval = null) : this(idleExpiration, sweepInterval)
    {
        SetInitialization(func);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, Func<TKey, CancellationToken, TValue> func,
        TimeSpan? sweepInterval = null) : this(idleExpiration, sweepInterval)
    {
        SetInitialization(func);
    }

    public LeasedExpirationSingletonKeyDictionary(TimeSpan idleExpiration, Func<TValue> func,
        TimeSpan? sweepInterval = null) : this(idleExpiration, sweepInterval)
    {
        SetInitialization(func);
    }

    public ValueTask<SingletonLease<TKey, TValue>> GetLease(TKey key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return TryGetLeaseFast(key, out SingletonLease<TKey, TValue>? lease)
            ? new ValueTask<SingletonLease<TKey, TValue>>(lease!)
            : GetLeaseSlow(key, cancellationToken);
    }

    private async ValueTask<SingletonLease<TKey, TValue>> GetLeaseSlow(TKey key, CancellationToken cancellationToken)
    {
        while (true)
        {
            ThrowIfDisposed();

            LeasedExpirationEntry<TKey, TValue> entry = GetOrAddEntry(key);

            AsyncLock gate = entry.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                ThrowIfDisposed();

                if (entry.Removed)
                    continue;

                await ExpireValueForReuseNoLock(entry).NoSync();

                try
                {
                    TValue value = await GetOrCreateNoLock(entry, key, cancellationToken).NoSync();
                    entry.LeaseCount++;
                    ResetExpirationNoLock(entry, Environment.TickCount64);
                    return new SingletonLease<TKey, TValue>(value, entry);
                }
                catch
                {
                    await RemoveEmptyEntryNoLock(entry.Key, entry).NoSync();
                    throw;
                }
            }
        }
    }

    public SingletonLease<TKey, TValue> GetLeaseSync(TKey key, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            ThrowIfDisposed();

            LeasedExpirationEntry<TKey, TValue> entry = GetOrAddEntry(key);

            using (entry.Lock.LockSync(cancellationToken))
            {
                ThrowIfDisposed();

                if (entry.Removed)
                    continue;

                ExpireValueForReuseNoLockSync(entry);

                try
                {
                    TValue value = GetOrCreateNoLock(entry, key, cancellationToken).AwaitSync();
                    entry.LeaseCount++;
                    ResetExpirationNoLock(entry, Environment.TickCount64);
                    return new SingletonLease<TKey, TValue>(value, entry);
                }
                catch
                {
                    RemoveEmptyEntryNoLockSync(key, entry);
                    throw;
                }
            }
        }
    }

    public ValueTask<SingletonLease<TKey, TValue>> GetLease<TState>(TState state, Func<TState, TKey> keyFactory,
        CancellationToken cancellationToken = default) where TState : notnull
    {
        TKey key = keyFactory(state);
        return GetLease(key, cancellationToken);
    }

    public SingletonLease<TKey, TValue> GetLeaseSync<TState>(TState state, Func<TState, TKey> keyFactory,
        CancellationToken cancellationToken = default) where TState : notnull
    {
        TKey key = keyFactory(state);
        return GetLeaseSync(key, cancellationToken);
    }

    private bool TryGetLeaseFast(TKey key, out SingletonLease<TKey, TValue>? lease)
    {
        lease = null;

        ArgumentNullException.ThrowIfNull(key);
        if (_entries is not { } entries || !entries.TryGetValue(key, out LeasedExpirationEntry<TKey, TValue>? entry))
            return false;

        if (!entry.Lock.TryLock(out Releaser releaser))
            return false;

        using (releaser)
        {
            ThrowIfDisposed();

            long now = Environment.TickCount64;
            if (entry.Removed || !entry.HasValue || entry.ExpiresAtTick <= now)
                return false;

            entry.LeaseCount++;
            ResetExpirationNoLock(entry, now);
            lease = new SingletonLease<TKey, TValue>(entry.Value!, entry);
            return true;
        }
    }

    public LeasedExpirationSingletonKeyDictionary<TKey, TValue> Initialize<TState>(TState state,
        Func<TState, TKey, CancellationToken, ValueTask<TValue>> factory) where TState : notnull
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(factory);

        SetFactory((TKey key, CancellationToken cancellationToken) => factory(state, key, cancellationToken));
        return this;
    }

    public void SetInitialization(Func<TKey, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<TKey, CancellationToken, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<TKey, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<TKey, CancellationToken, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public bool TryRemove(TKey key, out TValue? value)
    {
        value = default;
        ThrowIfDisposed();

        ArgumentNullException.ThrowIfNull(key);
        if (_entries is not { } entries || !entries.TryGetValue(key, out LeasedExpirationEntry<TKey, TValue>? entry))
            return false;

        using (entry.Lock.LockSync())
        {
            ThrowIfDisposed();

            if (entry.Removed || entry.LeaseCount > 0)
                return false;

            if (!TryRemoveEntry(key, entry))
                return false;

            return entry.TryTakeValue(out value);
        }
    }

    public ValueTask<bool> TryRemoveAndDispose(TKey key)
    {
        ThrowIfDisposed();

        ArgumentNullException.ThrowIfNull(key);
        if (_entries is not { } entries || !entries.TryGetValue(key, out LeasedExpirationEntry<TKey, TValue>? entry))
            return new ValueTask<bool>(false);

        return TryRemoveAndDispose(key, entry);
    }

    private async ValueTask<bool> TryRemoveAndDispose(TKey key, LeasedExpirationEntry<TKey, TValue> entry)
    {
        TValue? value;

        AsyncLock gate = entry.Lock;
        using (gate.TryLock(out Releaser lease) ? lease : await gate.Lock().NoSync())
        {
            ThrowIfDisposed();

            if (entry.Removed || entry.LeaseCount > 0)
                return false;

            if (!TryRemoveEntry(key, entry))
                return false;

            if (!entry.TryTakeValue(out value))
                return false;
        }

        await DisposeValue(value).NoSync();
        return true;
    }

    public bool TryRemoveAndDisposeSync(TKey key)
    {
        ThrowIfDisposed();

        ArgumentNullException.ThrowIfNull(key);
        if (_entries is not { } entries || !entries.TryGetValue(key, out LeasedExpirationEntry<TKey, TValue>? entry))
            return false;

        TValue? value;

        using (entry.Lock.LockSync())
        {
            ThrowIfDisposed();

            if (entry.Removed || entry.LeaseCount > 0)
                return false;

            if (!TryRemoveEntry(key, entry))
                return false;

            if (!entry.TryTakeValue(out value))
                return false;
        }

        DisposeValueSync(value);
        return true;
    }

    public ValueTask<bool> Remove(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDispose(key);

    public bool RemoveSync(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDisposeSync(key);

    public ValueTask Clear(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _entries is { IsEmpty: false } ? ClearEntries(cancellationToken) : default;
    }

    public void ClearSync()
    {
        ThrowIfDisposed();
        ClearEntriesSync();
    }

    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _sweepTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _sweepTimer.Dispose();
        ClearEntriesSync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        _sweepTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        await _sweepTimer.DisposeAsync().NoSync();

        if (_entries is { IsEmpty: false })
            await ClearEntries(CancellationToken.None).NoSync();
    }

    private void QueueSweep()
    {
        if (_entries is null || _disposed.Value || !_sweeping.TrySetTrue())
            return;

        _ = SweepFromTimer();
    }

    private ValueTask<TValue> GetOrCreateNoLock(LeasedExpirationEntry<TKey, TValue> entry, TKey key,
        CancellationToken cancellationToken)
    {
        if (entry.HasValue)
            return new ValueTask<TValue>(entry.Value!);

        return CreateNoLock(entry, key, cancellationToken);
    }

    private async ValueTask<TValue> CreateNoLock(LeasedExpirationEntry<TKey, TValue> entry, TKey key,
        CancellationToken cancellationToken)
    {
        TValue value = _factory switch
        {
            Func<TKey, TValue> sync => sync(key),
            Func<TKey, CancellationToken, ValueTask<TValue>> asyncToken => await asyncToken(key, cancellationToken).NoSync(),
            Func<TKey, ValueTask<TValue>> asyncKey => await asyncKey(key).NoSync(),
            Func<TKey, CancellationToken, TValue> syncToken => syncToken(key, cancellationToken),
            Func<TValue> simple => simple(),
            Func<ValueTask<TValue>> asyncSimple => await asyncSimple().NoSync(),
            _ => throw new InvalidOperationException("Initialization func for LeasedExpirationSingletonKeyDictionary cannot be null")
        };

        entry.Value = value;
        entry.HasValue = true;

        return value;
    }

    private void SetFactory(Delegate factory)
    {
        ThrowIfDisposed();

        if (Interlocked.CompareExchange(ref _factory, factory, null) is not null)
            throw new InvalidOperationException(
                "Setting the initialization of a LeasedExpirationSingletonKeyDictionary after it has already been set is not allowed");
    }

    private LeasedExpirationEntry<TKey, TValue> GetOrAddEntry(TKey key)
    {
        var entries = _entries ?? InitializeEntries(key);
        return entries.GetOrAdd(key, static (k, owner) => new LeasedExpirationEntry<TKey, TValue>(owner, k), this);
    }

    private ConcurrentDictionary<TKey, LeasedExpirationEntry<TKey, TValue>> InitializeEntries(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_initializationLock)
        {
            ThrowIfDisposed();
            return _entries ??= new();
        }
    }

    private void ResetExpirationNoLock(LeasedExpirationEntry<TKey, TValue> entry, long now)
    {
        entry.ExpirationPending = false;
        entry.ExpiresAtTick = now + _idleExpirationMilliseconds;
    }

    private ValueTask ExpireValueForReuseNoLock(LeasedExpirationEntry<TKey, TValue> entry)
    {
        if (!entry.HasValue || entry.LeaseCount > 0 || !IsExpired(entry))
            return default;

        return entry.TryTakeValue(out TValue? value) ? DisposeValue(value) : default;
    }

    private void ExpireValueForReuseNoLockSync(LeasedExpirationEntry<TKey, TValue> entry)
    {
        if (!entry.HasValue || entry.LeaseCount > 0 || !IsExpired(entry))
            return;

        if (entry.TryTakeValue(out TValue? value))
            DisposeValueSync(value);
    }

    private ValueTask RemoveEmptyEntryNoLock(TKey key, LeasedExpirationEntry<TKey, TValue> entry)
    {
        if (entry.HasValue || entry.LeaseCount > 0)
            return default;

        TryRemoveEntry(key, entry);
        return default;
    }

    private void RemoveEmptyEntryNoLockSync(TKey key, LeasedExpirationEntry<TKey, TValue> entry)
    {
        if (entry.HasValue || entry.LeaseCount > 0)
            return;

        TryRemoveEntry(key, entry);
    }

    internal ValueTask ReleaseLease(LeasedExpirationEntry<TKey, TValue> entry)
    {
        return entry.Lock.TryLock(out Releaser releaser) ? ReleaseLeaseFast(entry, releaser) : ReleaseLeaseSlow(entry);
    }

    private ValueTask ReleaseLeaseFast(LeasedExpirationEntry<TKey, TValue> entry, Releaser releaser)
    {
        TValue? value = default;
        var shouldDispose = false;

        using (releaser)
        {
            if (entry.LeaseCount <= 0)
                return default;

            entry.LeaseCount--;

            if (!entry.HasValue || entry.LeaseCount > 0)
                return default;

            if (!entry.Removed && !_disposed.Value)
            {
                if (!entry.ExpirationPending && !IsExpired(entry))
                    return default;

                if (!TryRemoveEntry(entry.Key, entry))
                    return default;
            }

            shouldDispose = entry.TryTakeValue(out value);
        }

        return shouldDispose ? DisposeValue(value) : default;
    }

    private async ValueTask ReleaseLeaseSlow(LeasedExpirationEntry<TKey, TValue> entry)
    {
        TValue? value = default;
        var shouldDispose = false;

        using (await entry.Lock.Lock(CancellationToken.None).NoSync())
        {
            if (entry.LeaseCount <= 0)
                return;

            entry.LeaseCount--;

            if (!entry.HasValue || entry.LeaseCount > 0)
                return;

            if (!entry.Removed && !_disposed.Value)
            {
                if (!entry.ExpirationPending && !IsExpired(entry))
                    return;

                if (!TryRemoveEntry(entry.Key, entry))
                    return;
            }

            shouldDispose = entry.TryTakeValue(out value);
        }

        if (shouldDispose)
            await DisposeValue(value).NoSync();
    }

    internal void ReleaseLeaseSync(LeasedExpirationEntry<TKey, TValue> entry)
    {
        TValue? value = default;
        var shouldDispose = false;

        using (entry.Lock.LockSync())
        {
            if (entry.LeaseCount <= 0)
                return;

            entry.LeaseCount--;

            if (!entry.HasValue || entry.LeaseCount > 0)
                return;

            if (!entry.Removed && !_disposed.Value)
            {
                if (!entry.ExpirationPending && !IsExpired(entry))
                    return;

                if (!TryRemoveEntry(entry.Key, entry))
                    return;
            }

            shouldDispose = entry.TryTakeValue(out value);
        }

        if (shouldDispose)
            DisposeValueSync(value);
    }

    private async ValueTask ClearEntries(CancellationToken cancellationToken)
    {
        if (_entries is not { } entries)
            return;

        foreach (KeyValuePair<TKey, LeasedExpirationEntry<TKey, TValue>> kvp in entries)
        {
            LeasedExpirationEntry<TKey, TValue> entry = kvp.Value;
            TValue? value = default;
            bool shouldDispose;

            AsyncLock gate = entry.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (!TryRemoveEntry(kvp.Key, entry))
                    continue;

                shouldDispose = entry.LeaseCount <= 0 && entry.TryTakeValue(out value);
            }

            if (shouldDispose)
                await DisposeValue(value).NoSync();
        }
    }

    private void ClearEntriesSync()
    {
        if (_entries is not { } entries)
            return;

        foreach (KeyValuePair<TKey, LeasedExpirationEntry<TKey, TValue>> kvp in entries)
        {
            LeasedExpirationEntry<TKey, TValue> entry = kvp.Value;
            TValue? value = default;
            bool shouldDispose;

            using (entry.Lock.LockSync())
            {
                if (!TryRemoveEntry(kvp.Key, entry))
                    continue;

                shouldDispose = entry.LeaseCount <= 0 && entry.TryTakeValue(out value);
            }

            if (shouldDispose)
                DisposeValueSync(value);
        }
    }

    private async ValueTask SweepFromTimer()
    {
        try
        {
            await SweepExpired(CancellationToken.None).NoSync();
        }
        catch
        {
            // Timer callbacks cannot surface failures to callers.
        }
        finally
        {
            _sweeping.TrySetFalse();
        }
    }

    private async ValueTask SweepExpired(CancellationToken cancellationToken)
    {
        long now = Environment.TickCount64;

        if (_entries is not { } entries)
            return;

        foreach (KeyValuePair<TKey, LeasedExpirationEntry<TKey, TValue>> kvp in entries)
        {
            if (_disposed.Value)
                return;

            LeasedExpirationEntry<TKey, TValue> entry = kvp.Value;

            if (entry.ExpiresAtTick > now && entry.HasValue)
                continue;

            TValue? value = default;
            var shouldDispose = false;

            AsyncLock gate = entry.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (entry.Removed)
                    continue;

                if (!entry.HasValue)
                {
                    if (entry.LeaseCount <= 0)
                        TryRemoveEntry(kvp.Key, entry);

                    continue;
                }

                if (entry.ExpiresAtTick > now)
                    continue;

                if (entry.LeaseCount > 0)
                {
                    entry.ExpirationPending = true;
                    continue;
                }

                if (!TryRemoveEntry(kvp.Key, entry))
                    continue;

                shouldDispose = entry.TryTakeValue(out value);
            }

            if (shouldDispose)
                await DisposeValue(value).NoSync();
        }
    }

    // Every removal holds the entry lock. A replacement for the same key always has its own entry.
    private bool TryRemoveEntry(TKey key, LeasedExpirationEntry<TKey, TValue> entry)
    {
        if (entry.Removed || !_entries!.TryRemove(new KeyValuePair<TKey, LeasedExpirationEntry<TKey, TValue>>(key, entry)))
            return false;

        entry.Removed = true;
        return true;
    }

    private static bool IsExpired(LeasedExpirationEntry<TKey, TValue> entry)
    {
        return entry.ExpiresAtTick <= Environment.TickCount64;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed.Value)
            throw new ObjectDisposedException(nameof(LeasedExpirationSingletonKeyDictionary<TKey, TValue>));
    }

    private static void ValidateIdleExpiration(TimeSpan idleExpiration)
    {
        if (idleExpiration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleExpiration), "Idle expiration must be greater than zero.");
    }

    private static void ValidateSweepInterval(TimeSpan sweepInterval)
    {
        if (sweepInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sweepInterval), "Sweep interval must be greater than zero.");
    }

    private static TimeSpan GetDefaultSweepInterval(TimeSpan idleExpiration)
    {
        double milliseconds = Math.Clamp(idleExpiration.TotalMilliseconds / 4D, 10D, 60_000D);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static void DisposeValueSync(TValue? value)
    {
        switch (value)
        {
            case IAsyncDisposable asyncDisposable:
                asyncDisposable.DisposeAsync().AwaitSync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private static ValueTask DisposeValue(TValue? value)
    {
        switch (value)
        {
            case IAsyncDisposable asyncDisposable:
                return asyncDisposable.DisposeAsync();
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }

        return default;
    }
}
