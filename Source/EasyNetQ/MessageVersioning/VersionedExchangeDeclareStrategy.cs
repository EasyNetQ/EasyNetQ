using System.Diagnostics.CodeAnalysis;
using EasyNetQ.Internals;
using EasyNetQ.Topology;

namespace EasyNetQ.MessageVersioning;

/// <inheritdoc />
public class VersionedExchangeDeclareStrategy : IExchangeDeclareStrategy, IDisposable
{
    private readonly IAdvancedBus advancedBus;
    private readonly IConventions conventions;
    private readonly DeclaredExchangeCache<ExchangeKey> declaredExchanges;
    private bool disposed;

    [RequiresUnreferencedCode(Compat.ReflectionApi)]
    public VersionedExchangeDeclareStrategy(IConventions conventions, IAdvancedBus advancedBus)
    {
        this.conventions = conventions;
        this.advancedBus = advancedBus;

        declaredExchanges = new DeclaredExchangeCache<ExchangeKey>(advancedBus, (k, c) => advancedBus.ExchangeDeclareAsync(k.Name, k.Type, cancellationToken: c));
    }

    /// <inheritdoc />
    public Task<Exchange> DeclareExchangeAsync(string exchangeName, string exchangeType, CancellationToken cancellationToken)
    {
        return declaredExchanges.GetOrDeclareAsync(new ExchangeKey(exchangeName, exchangeType), cancellationToken);
    }

    /// <inheritdoc />
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = Compat.Annotated)]
    public Task<Exchange> DeclareExchangeAsync(Type messageType, string exchangeType, CancellationToken cancellationToken)
    {
        var messageVersions = new MessageVersionStack(messageType);
        return DeclareVersionedExchangesAsync(messageVersions, exchangeType, cancellationToken);
    }

    public virtual void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        declaredExchanges.Dispose();
    }

    private async Task<Exchange> DeclareVersionedExchangesAsync(MessageVersionStack messageVersions, string exchangeType, CancellationToken cancellationToken)
    {
        Exchange? destinationExchange = null;
        while (!messageVersions.IsEmpty())
        {
            var messageType = messageVersions.Pop();
            var exchangeName = conventions.ExchangeNamingConvention(messageType);
            var sourceExchange = await DeclareExchangeAsync(exchangeName, exchangeType, cancellationToken).ConfigureAwait(false);
            if (destinationExchange != null)
                await advancedBus.BindAsync(sourceExchange, destinationExchange.Value, "#", cancellationToken).ConfigureAwait(false);
            destinationExchange = sourceExchange;
        }
        return destinationExchange ?? throw new ArgumentOutOfRangeException(nameof(messageVersions));
    }

    private readonly record struct ExchangeKey(string Name, string Type);
}
