using System;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Dictionaries.SingletonKeys.LeasedExpiration;

public sealed class SingletonLease<TKey, TValue> : IDisposable, IAsyncDisposable where TKey : notnull
{
    private LeasedExpirationSingletonKeyDictionary<TKey, TValue>? _owner;
    private LeasedExpirationEntry<TKey, TValue>? _entry;

    /// <summary>
    /// Gets the leased value. Do not use this value after the lease has been disposed.
    /// </summary>
    public TValue Value { get; }

    internal SingletonLease(TValue value, LeasedExpirationSingletonKeyDictionary<TKey, TValue> owner,
        LeasedExpirationEntry<TKey, TValue> entry)
    {
        Value = value;
        _owner = owner;
        _entry = entry;
    }

    /// <summary>
    /// Asynchronously releases the lease and allows the owning dictionary to dispose the value if it has expired and no leases remain.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        // Only the caller that detaches the owner can access and release the entry.
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
            return default;

        var entry = _entry!;
        _entry = null;
        return owner.ReleaseLease(entry);
    }

    /// <summary>
    /// Releases the lease and allows the owning dictionary to dispose the value if it has expired and no leases remain.
    /// </summary>
    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
            return;

        var entry = _entry!;
        _entry = null;
        owner.ReleaseLeaseSync(entry);
    }
}
