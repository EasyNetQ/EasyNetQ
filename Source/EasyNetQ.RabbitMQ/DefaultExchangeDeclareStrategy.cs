using EasyNetQ.Topology;

namespace EasyNetQ;

/// <inheritdoc />
public class DefaultExchangeDeclareStrategy : IExchangeDeclareStrategy, IDisposable
{
    private readonly IConventions conventions;
    private readonly DeclaredExchangeCache<ExchangeKey> declaredExchanges;
    private bool disposed;

    public DefaultExchangeDeclareStrategy(IConventions conventions, IAdvancedBus advancedBus)
    {
        this.conventions = conventions;
        declaredExchanges = new DeclaredExchangeCache<ExchangeKey>(advancedBus, (k, c) => advancedBus.ExchangeDeclareAsync(k.Name, k.Type, cancellationToken: c));
    }

    /// <inheritdoc />
    public Task<Exchange> DeclareExchangeAsync(string exchangeName, string exchangeType, CancellationToken cancellationToken)
    {
        return declaredExchanges.GetOrDeclareAsync(new ExchangeKey(exchangeName, exchangeType), cancellationToken);
    }

    /// <inheritdoc />
    public Task<Exchange> DeclareExchangeAsync(Type messageType, string exchangeType, CancellationToken cancellationToken)
    {
        var exchangeName = conventions.ExchangeNamingConvention(messageType);
        return DeclareExchangeAsync(exchangeName, exchangeType, cancellationToken);
    }

    public virtual void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        declaredExchanges.Dispose();
    }

    private readonly record struct ExchangeKey(string Name, string Type);
}
