using System.Collections.Concurrent;
using EasyNetQ.Internals;
using EasyNetQ.Topology;

namespace EasyNetQ;

/// <summary>
///     Remembers declared exchanges until the bus finds out that they may no longer exist
/// </summary>
internal sealed class DeclaredExchangeCache<TKey> : IDisposable where TKey : notnull
{
    private readonly AsyncLock mutex = new();
    private readonly ConcurrentDictionary<TKey, Entry> entries = new();
    private readonly RabbitAdvancedBus? advancedBus;
    private readonly Func<TKey, CancellationToken, Task<Exchange>> declare;

    public DeclaredExchangeCache(IAdvancedBus advancedBus, Func<TKey, CancellationToken, Task<Exchange>> declare)
    {
        this.advancedBus = advancedBus as RabbitAdvancedBus;
        this.declare = declare;
    }

    public Task<Exchange> GetOrDeclareAsync(TKey key, CancellationToken cancellationToken)
        => TryGet(key, out var exchange) ? exchange : DeclareAsync(key, cancellationToken);

    public void Dispose() => mutex.Dispose();

    private async Task<Exchange> DeclareAsync(TKey key, CancellationToken cancellationToken)
    {
        using (await mutex.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            if (TryGet(key, out var declared)) return await declared.ConfigureAwait(false);

            // read before the declare: if the topology is lost meanwhile, the entry is already outdated
            var version = CurrentVersion;
            var exchange = await declare(key, cancellationToken).ConfigureAwait(false);
            entries[key] = new Entry(version, Task.FromResult(exchange));
            return exchange;
        }
    }

    private bool TryGet(TKey key, out Task<Exchange> exchange)
    {
        var found = entries.TryGetValue(key, out var entry) && entry.Version == CurrentVersion;
        exchange = entry.Exchange;
        return found;
    }

    private int CurrentVersion => advancedBus?.DeclaredTopologyVersion ?? 0;

    private readonly record struct Entry(int Version, Task<Exchange> Exchange);
}
