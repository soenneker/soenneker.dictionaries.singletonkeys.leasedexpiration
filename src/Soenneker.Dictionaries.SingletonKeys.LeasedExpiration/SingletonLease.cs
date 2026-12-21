using System;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Dictionaries.SingletonKeys.LeasedExpiration;

public sealed class SingletonLease<TKey, TValue> : IDisposable, IAsyncDisposable where TKey : notnull
{
    private LeasedExpirationEntry<TKey, TValue>? _entry;

    /// <summary>
    /// Gets the leased value. Do not use this value after the lease has been disposed.
    /// </summary>
    public TValue Value { get; }

    internal SingletonLease(TValue value, LeasedExpirationEntry<TKey, TValue> entry)
    {
        Value = value;
        _entry = entry;
    }

    /// <summary>
    /// Asynchronously releases the lease and allows the owning dictionary to dispose the value if it has expired and no leases remain.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var entry = Interlocked.Exchange(ref _entry, null);
        return entry is null ? default : entry.Owner.ReleaseLease(entry);
    }

    /// <summary>
    /// Releases the lease and allows the owning dictionary to dispose the value if it has expired and no leases remain.
    /// </summary>
    public void Dispose()
    {
        var entry = Interlocked.Exchange(ref _entry, null);
        if (entry is not null)
            entry.Owner.ReleaseLeaseSync(entry);
    }
}
