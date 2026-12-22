using Soenneker.Asyncs.Locks;

namespace Soenneker.Dictionaries.SingletonKeys.LeasedExpiration;

internal sealed class LeasedExpirationEntry<TKey, TValue> where TKey : notnull
{
    public readonly LeasedExpirationSingletonKeyDictionary<TKey, TValue> Owner;
    public readonly TKey Key;
    public readonly AsyncLock Lock;

    public TValue? Value;
    public bool HasValue;
    public int LeaseCount;
    public long ExpiresAtTick;
    public bool ExpirationPending;
    public bool Removed;

    public LeasedExpirationEntry(LeasedExpirationSingletonKeyDictionary<TKey, TValue> owner, TKey key)
    {
        Owner = owner;
        Key = key;
        Lock = new AsyncLock();
    }

    public bool TryTakeValue(out TValue? value)
    {
        if (!HasValue)
        {
            value = default;
            return false;
        }

        value = Value;
        Value = default;
        HasValue = false;
        ExpirationPending = false;
        return true;
    }
}
