using System.Diagnostics.CodeAnalysis;
using EasyNetQ.Internals;
using EasyNetQ.Topology;

namespace EasyNetQ.MultipleExchange;

/// <inheritdoc />
public class MultipleExchangeDeclareStrategy : IExchangeDeclareStrategy, IDisposable
{
    private readonly IAdvancedBus advancedBus;
    private readonly IConventions conventions;
    private readonly DeclaredExchangeCache<ExchangeKey> declaredExchanges;
    private readonly DeclaredExchangeCache<MessageTypeExchangeKey> declaredMessageTypeExchanges;
    private bool disposed;

    [RequiresUnreferencedCode(Compat.ReflectionApi)]
    public MultipleExchangeDeclareStrategy(IConventions conventions, IAdvancedBus advancedBus)
    {
        this.conventions = conventions;
        this.advancedBus = advancedBus;

        declaredExchanges = new DeclaredExchangeCache<ExchangeKey>(advancedBus, (k, c) => advancedBus.ExchangeDeclareAsync(k.Name, k.Type, cancellationToken: c));
        // The whole declare-source + declare-and-bind-per-interface unit runs once per message type; 8.x re-ran
        // the GetInterfaces scan and the bind loop on every publish
        declaredMessageTypeExchanges = new DeclaredExchangeCache<MessageTypeExchangeKey>(advancedBus, (k, c) => DeclareAndBindAsync(k.MessageType, k.ExchangeType, c));
    }

    /// <inheritdoc />
    public Task<Exchange> DeclareExchangeAsync(Type messageType, string exchangeType, CancellationToken cancellationToken)
        => declaredMessageTypeExchanges.GetOrDeclareAsync(new MessageTypeExchangeKey(messageType, exchangeType), cancellationToken);

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Compat.Annotated)]
    private async Task<Exchange> DeclareAndBindAsync(Type messageType, string exchangeType, CancellationToken cancellationToken)
    {
        var sourceExchangeName = conventions.ExchangeNamingConvention(messageType);
        var sourceExchange = await DeclareExchangeAsync(sourceExchangeName, exchangeType, cancellationToken).ConfigureAwait(false);

        foreach (var @interface in messageType.GetInterfaces())
        {
            var destinationExchangeName = conventions.ExchangeNamingConvention(@interface);
            var destinationExchange = await DeclareExchangeAsync(destinationExchangeName, exchangeType, cancellationToken).ConfigureAwait(false);
            await advancedBus.BindAsync(sourceExchange, destinationExchange, "#", cancellationToken).ConfigureAwait(false);
        }

        return sourceExchange;
    }

    /// <inheritdoc />
    public Task<Exchange> DeclareExchangeAsync(string exchangeName, string exchangeType, CancellationToken cancellationToken)
    {
        return declaredExchanges.GetOrDeclareAsync(new ExchangeKey(exchangeName, exchangeType), cancellationToken);
    }

    private readonly record struct ExchangeKey(string Name, string Type);

    private readonly record struct MessageTypeExchangeKey(Type MessageType, string ExchangeType);

    public virtual void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        declaredExchanges.Dispose();
        declaredMessageTypeExchanges.Dispose();
    }

}
