using System.Collections.Frozen;

namespace CmCSP.Services;

public sealed class CostCollectionContext
{
    public CostCollectionContext(TenantScope scope, IEnumerable<string>? subscriptionIds = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        SubscriptionIds = subscriptionIds?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public TenantScope Scope { get; }

    public IReadOnlySet<string>? SubscriptionIds { get; }
}

public sealed class CostCollectionContextAccessor
{
    private readonly AsyncLocal<CostCollectionContext?> _current = new();

    public CostCollectionContext? Current => _current.Value;

    public IDisposable Push(CostCollectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = _current.Value;
        _current.Value = context;
        return new RestoreContext(_current, previous);
    }

    private sealed class RestoreContext(
        AsyncLocal<CostCollectionContext?> current,
        CostCollectionContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            current.Value = previous;
            _disposed = true;
        }
    }
}
