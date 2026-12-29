using System.Collections.Concurrent;
using EasyNetQ.Consumer;
using EasyNetQ.Events;
using EasyNetQ.Internals;
using EasyNetQ.Producer;
using EasyNetQ.Persistent;
using EasyNetQ.Topology;
using EasyNetQ.Transport;
using Microsoft.Extensions.Logging;

namespace EasyNetQ;

/// <inheritdoc />
public class DefaultPubSub : IPubSub, IDisposable
{
    private static readonly TimeSpan RetryRestorePeriod = TimeSpan.FromSeconds(5);

    private readonly IAdvancedBus advancedBus;
    private readonly BusOptions configuration;
    private readonly IConventions conventions;
    private readonly IMessageDeliveryModeStrategy messageDeliveryModeStrategy;
    private readonly IExchangeDeclareStrategy exchangeDeclareStrategy;
    private readonly ILogger<DefaultPubSub> logger;
    private readonly ConcurrentDictionary<Guid, Subscription> subscriptions = new();
    private readonly IDisposable[] disposables = [];

    /// <summary>
    ///     Creates DefaultPubSub
    /// </summary>
    /// <param name="configuration">The configuration</param>
    /// <param name="conventions">The conventions</param>
    /// <param name="exchangeDeclareStrategy">The exchange declare strategy</param>
    /// <param name="messageDeliveryModeStrategy">The message delivery mode strategy</param>
    /// <param name="advancedBus">The advanced bus</param>
    /// <param name="eventBus">The event bus</param>
    /// <param name="logger">The logger</param>
    public DefaultPubSub(
        BusOptions configuration,
        IConventions conventions,
        IExchangeDeclareStrategy exchangeDeclareStrategy,
        IMessageDeliveryModeStrategy messageDeliveryModeStrategy,
        IAdvancedBus advancedBus,
        IEventBus eventBus,
        ILogger<DefaultPubSub> logger
    )
    {
        this.configuration = configuration;
        this.conventions = conventions;
        this.exchangeDeclareStrategy = exchangeDeclareStrategy;
        this.messageDeliveryModeStrategy = messageDeliveryModeStrategy;
        this.advancedBus = advancedBus;
        this.logger = logger;
        disposables =
        [
            eventBus.Subscribe<ConnectionRecoveredEvent>(OnConnectionRecovered),
            eventBus.Subscribe<StoppedConsumingEvent>(OnStoppedConsuming),
            Timers.Start(RestoreSubscriptionsAsync, RetryRestorePeriod, logger)
        ];
    }

    /// <inheritdoc />
    public virtual void Dispose()
    {
        foreach (var disposable in disposables)
            disposable.Dispose();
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
        var exchange = await exchangeDeclareStrategy.DeclareExchangeAsync(
            messageType, conventions.ExchangeTypeConvention(messageType), cts.Token
        ).ConfigureAwait(false);
        await advancedBus.PublishAsync(
            exchange.Name, publishConfiguration.Topic, null, publishConfiguration.PublisherConfirms, advancedMessageProperties, message, cts.Token
        ).ConfigureAwait(false);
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

        var exchangeName = conventions.ExchangeNamingConvention(messageType);
        var queueName = subscriptionConfiguration.QueueName ?? conventions.QueueNamingConvention(messageType, subscriptionId);

        var (exchange, queue) = await DeclareTopologyAsync(cts.Token).ConfigureAwait(false);

        var subscription = new Subscription(
            queue,
            token => DeclareTopologyAsync(token),
            ConsumeAsync,
            await ConsumeAsync().ConfigureAwait(false),
            x => subscriptions.TryRemove(x.Id, out _)
        );
        subscriptions.TryAdd(subscription.Id, subscription);

        return new SubscriptionResult(exchange, queue, subscription);

        async Task<(Exchange Exchange, Queue Queue)> DeclareTopologyAsync(CancellationToken token)
        {
            var declaredExchange = await advancedBus.ExchangeDeclareAsync(
                exchange: exchangeName,
                type: subscriptionConfiguration.ExchangeType,
                arguments: subscriptionConfiguration.ExchangeArguments,
                cancellationToken: token
            ).ConfigureAwait(false);

            var declaredQueue = await advancedBus.QueueDeclareAsync(
                queue: queueName,
                durable: subscriptionConfiguration.Durable,
                autoDelete: subscriptionConfiguration.AutoDelete,
                arguments: subscriptionConfiguration.QueueArguments,
                cancellationToken: token
            ).ConfigureAwait(false);

            foreach (var topic in subscriptionConfiguration.Topics.DefaultIfEmpty("#"))
                await advancedBus.BindAsync(declaredExchange, declaredQueue, topic, token).ConfigureAwait(false);

            return (declaredExchange, declaredQueue);
        }

        Task<IAsyncDisposable> ConsumeAsync() => advancedBus.ConsumeAsync<T>(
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
    }

    private static async ValueTask<AckDecision> ToAckDecisionAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return AckDecision.Ack;
    }

    private Task OnConnectionRecovered(ConnectionRecoveredEvent messageEvent)
    {
        if (messageEvent.Type != PersistentConnectionType.Consumer) return Task.CompletedTask;

        foreach (var subscription in subscriptions.Values)
            subscription.RequestRestore();

        return RestoreSubscriptionsAsync();
    }

    private Task OnStoppedConsuming(StoppedConsumingEvent messageEvent)
    {
        foreach (var subscription in subscriptions.Values)
            subscription.OnConsumerStopped(messageEvent.Consumer);

        return Task.CompletedTask;
    }

    private async Task RestoreSubscriptionsAsync()
    {
        foreach (var subscription in subscriptions.Values)
        {
            try
            {
                using var cts = CancellationToken.None.WithTimeout(configuration.Timeout);
                await subscription.RestoreIfRequestedAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to restore subscription on queue {Queue}, it will be retried", subscription.Queue.Name);
            }
        }
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly AsyncLock mutex = new();
        private readonly Func<CancellationToken, Task> declareTopology;
        private readonly Func<Task<IAsyncDisposable>> consume;
        private readonly Action<Subscription> onDisposed;

        private volatile IAsyncDisposable consumer;
        private volatile bool consumerStopped;
        private volatile bool restoreRequested;
        private volatile bool disposed;

        public Subscription(
            Queue queue,
            Func<CancellationToken, Task> declareTopology,
            Func<Task<IAsyncDisposable>> consume,
            IAsyncDisposable consumer,
            Action<Subscription> onDisposed
        )
        {
            Queue = queue;
            this.declareTopology = declareTopology;
            this.consume = consume;
            this.consumer = consumer;
            this.onDisposed = onDisposed;
        }

        public Guid Id { get; } = Guid.NewGuid();

        public Queue Queue { get; }

        public void RequestRestore() => restoreRequested = true;

        public void OnConsumerStopped(IConsumer stoppedConsumer)
        {
            // The advanced bus returns the transport's wrapper, the event carries the consumer inside it
            if (consumer is RabbitMqTransportConsumer current && current.ConsumerId == stoppedConsumer.Id)
                consumerStopped = true;
        }

        public async Task RestoreIfRequestedAsync(CancellationToken cancellationToken)
        {
            if (!restoreRequested) return;

            using var _ = await mutex.AcquireAsync(cancellationToken).ConfigureAwait(false);

            if (disposed || !restoreRequested) return;

            restoreRequested = false;
            try
            {
                await declareTopology(cancellationToken).ConfigureAwait(false);

                if (consumerStopped)
                {
                    // Already stopped, but it still holds its lifecycle event subscriptions
                    await consumer.DisposeAsync().ConfigureAwait(false);
                    var restarted = await consume().ConfigureAwait(false);
                    consumerStopped = false;
                    consumer = restarted;
                }
            }
            catch
            {
                restoreRequested = true;
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            onDisposed(this);

            using var _ = await mutex.AcquireAsync().ConfigureAwait(false);

            disposed = true;
            await consumer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
