using EasyNetQ.Internals;

namespace EasyNetQ;

/// <inheritdoc />
public class DefaultPubSub : IPubSub
{
    private readonly IAdvancedBus advancedBus;
    private readonly BusOptions configuration;
    private readonly IConventions conventions;
    private readonly IMessageDeliveryModeStrategy messageDeliveryModeStrategy;
    private readonly IExchangeDeclareStrategy exchangeDeclareStrategy;

    /// <summary>
    ///     Creates DefaultPubSub
    /// </summary>
    /// <param name="configuration">The configuration</param>
    /// <param name="conventions">The conventions</param>
    /// <param name="exchangeDeclareStrategy">The exchange declare strategy</param>
    /// <param name="messageDeliveryModeStrategy">The message delivery mode strategy</param>
    /// <param name="advancedBus">The advanced bus</param>
    public DefaultPubSub(
        BusOptions configuration,
        IConventions conventions,
        IExchangeDeclareStrategy exchangeDeclareStrategy,
        IMessageDeliveryModeStrategy messageDeliveryModeStrategy,
        IAdvancedBus advancedBus
    )
    {
        this.configuration = configuration;
        this.conventions = conventions;
        this.exchangeDeclareStrategy = exchangeDeclareStrategy;
        this.messageDeliveryModeStrategy = messageDeliveryModeStrategy;
        this.advancedBus = advancedBus;
    }

    /// <inheritdoc />
    public virtual async Task PublishAsync<T>(T message, Action<IPublishConfiguration> configure, CancellationToken cancellationToken)
    {
        using var cts = cancellationToken.WithTimeout(configuration.Timeout);
        var messageType = typeof(T);
        var publishConfiguration = new PublishConfiguration(conventions.TopicNamingConvention(messageType));
        configure(publishConfiguration);

        var advancedMessageProperties = new MessageProperties
        {
            Priority = publishConfiguration.Priority ?? 0,
            Expiration = publishConfiguration.Expires,
            Headers = publishConfiguration.MessageHeaders,
            DeliveryMode = messageDeliveryModeStrategy.GetDeliveryMode(messageType),
        };
        for (var repeated = false; ; repeated = true)
        {
            string? sentTo = null;
            try
            {
                var exchange = await exchangeDeclareStrategy.DeclareExchangeAsync(
                    messageType, conventions.ExchangeTypeConvention(messageType), cts.Token
                ).ConfigureAwait(false);
                sentTo = exchange.Name;
                await advancedBus.PublishAsync(
                    exchange.Name, publishConfiguration.Topic, null, publishConfiguration.PublisherConfirms, advancedMessageProperties, message, cts.Token
                ).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (
                !repeated && MissingExchange.CanPublishAgain(exception, sentTo, publishConfiguration.PublisherConfirms ?? configuration.PublisherConfirms)
            )
            {
                // the next iteration declares the exchange again
            }
        }
    }

    /// <inheritdoc />
    public virtual Task<SubscriptionResult> SubscribeAsync<T>(
        string subscriptionId,
        Func<T, CancellationToken, Task> onMessage,
        Action<ISubscriptionConfiguration> configure,
        CancellationToken cancellationToken
    ) => SubscribeAsyncInternal(subscriptionId, onMessage, configure, cancellationToken);

    private async Task<SubscriptionResult> SubscribeAsyncInternal<T>(
        string subscriptionId,
        Func<T, CancellationToken, Task> onMessage,
        Action<ISubscriptionConfiguration> configure,
        CancellationToken cancellationToken
    )
    {
        using var cts = cancellationToken.WithTimeout(configuration.Timeout);
        var messageType = typeof(T);
        var subscriptionConfiguration = new SubscriptionConfiguration(configuration.PrefetchCount, conventions.QueueTypeConvention(messageType), conventions.ExchangeTypeConvention(messageType));
        configure(subscriptionConfiguration);

        var exchange = await advancedBus.ExchangeDeclareAsync(
            exchange: conventions.ExchangeNamingConvention(messageType),
            type: subscriptionConfiguration.ExchangeType,
            arguments: subscriptionConfiguration.ExchangeArguments,
            cancellationToken: cts.Token
        ).ConfigureAwait(false);

        var queue = await advancedBus.QueueDeclareAsync(
            queue: subscriptionConfiguration.QueueName ?? conventions.QueueNamingConvention(messageType, subscriptionId),
            durable: subscriptionConfiguration.Durable,
            autoDelete: subscriptionConfiguration.AutoDelete,
            arguments: subscriptionConfiguration.QueueArguments,
            cancellationToken: cts.Token
        ).ConfigureAwait(false);

        foreach (var topic in subscriptionConfiguration.Topics.DefaultIfEmpty("#"))
            await advancedBus.BindAsync(exchange, queue, topic, cts.Token).ConfigureAwait(false);

        var consumerCancellation = await advancedBus.ConsumeAsync<T>(
            queue,
            (body, context) => ToAckDecisionAsync(onMessage(body!, context.CancellationToken)),
            c =>
            {
                c.WithPrefetchCount(subscriptionConfiguration.PrefetchCount)
                .WithPriority(subscriptionConfiguration.Priority)
                .WithExclusive(subscriptionConfiguration.IsExclusive)
                .WithConsumerTag(conventions.ConsumerTagConvention());
                if (subscriptionConfiguration.AutoAck)
                    c.WithAutoAck();
                if (subscriptionConfiguration.ConsumerDispatcherConcurrency > 0)
                    c.WithConsumerDispatcherConcurrency(subscriptionConfiguration.ConsumerDispatcherConcurrency.Value);
            }
        );

        return new SubscriptionResult(exchange, queue, consumerCancellation);
    }

    private static async ValueTask<AckDecision> ToAckDecisionAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return AckDecision.Ack;
    }
}
