using System.Diagnostics;
using EasyNetQ.Events;
using EasyNetQ.Internals;
using EasyNetQ.Persistent;
using EasyNetQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;

namespace EasyNetQ.Consumer;

/// <summary>
///     Represent an abstract consumer
/// </summary>
public interface IConsumer : IAsyncDisposable
{
    /// <summary>
    ///     Unique consumer id
    /// </summary>
    Guid Id { get; }

    /// <summary>
    ///     Starts the consumer asynchronously
    /// </summary>
    /// <returns>Disposable to stop the consumer</returns>
    Task StartConsumingAsync(CancellationToken cancellationToken = default);
}

/// <summary>
///     Configuration of the consumer for a queue
/// </summary>
public class PerQueueConsumerConfiguration
{
    /// <summary>
    ///     Creates PerQueueConsumerConfiguration
    /// </summary>
    public PerQueueConsumerConfiguration(
        bool autoAck,
        string consumerTag,
        bool isExclusive,
        IDictionary<string, object> arguments,
        ConsumeDelegate consumeDelegate
    )
    {
        AutoAck = autoAck;
        ConsumerTag = consumerTag;
        IsExclusive = isExclusive;
        Arguments = arguments;
        ConsumeDelegate = consumeDelegate;
    }

    /// <summary>
    ///     Indicates whether a consumer auto-acks messages
    /// </summary>
    public bool AutoAck { get; }

    /// <summary>
    ///     Tag of a consumer
    /// </summary>
    public string ConsumerTag { get; }

    /// <summary>
    ///     Indicates whether a consumer is exclusive
    /// </summary>
    public bool IsExclusive { get; }

    /// <summary>
    ///     Custom arguments
    /// </summary>
    public IDictionary<string, object> Arguments { get; }

    /// <summary>
    ///     Handler for messages which are received by consumer
    /// </summary>
    public ConsumeDelegate ConsumeDelegate { get; }
}

/// <summary>
///     Configuration of the consumer
/// </summary>
public class ConsumerConfiguration
{
    /// <summary>
    ///     Creates ConsumerConfiguration
    /// </summary>
    public ConsumerConfiguration(
        ushort prefetchCount,
        IReadOnlyDictionary<Queue, PerQueueConsumerConfiguration> perQueueConfigurations
    ) : this(prefetchCount, perQueueConfigurations, null)
    {
    }

    /// <summary>
    ///     Creates ConsumerConfiguration
    /// </summary>
    public ConsumerConfiguration(
        ushort prefetchCount,
        IReadOnlyDictionary<Queue, PerQueueConsumerConfiguration> perQueueConfigurations,
        ushort? consumerDispatcherConcurrency
    )
    {
        PrefetchCount = prefetchCount;
        PerQueueConfigurations = perQueueConfigurations;
        ConsumerDispatcherConcurrency = consumerDispatcherConcurrency;
    }

    /// <summary>
    ///     PrefetchCount for the consumer
    /// </summary>
    public ushort PrefetchCount { get; }

    /// <summary>
    ///     Dispatch concurrency of the consumer's channel.
    ///     If it is not set, the connection-wide dispatch concurrency is used, see <see cref="ConnectionConfiguration.ConsumerDispatcherConcurrency"/>
    /// </summary>
    public ushort? ConsumerDispatcherConcurrency { get; }

    /// <summary>
    ///     Configurations of the consumer for queues
    /// </summary>
    public IReadOnlyDictionary<Queue, PerQueueConsumerConfiguration> PerQueueConfigurations { get; }
}

/// <inheritdoc />
public sealed class Consumer : IConsumer
{
    private static readonly TimeSpan RestartConsumingPeriod = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinChannelFaultRestartInterval = TimeSpan.FromSeconds(5);

    private readonly ConsumerConfiguration configuration;
    private readonly IEventBus eventBus;
    private readonly IInternalConsumerFactory internalConsumerFactory;
    private readonly IDisposable[] disposables;
    private readonly object mutex = new();

    private volatile IInternalConsumer consumer;
    private volatile bool disposed;
    private long lastChannelFaultRestartTimestamp;
    /// <summary>
    ///     Creates Consumer
    /// </summary>
    public Consumer(
        ILogger<Consumer> logger,
        ConsumerConfiguration configuration,
        IInternalConsumerFactory internalConsumerFactory,
        IEventBus eventBus
    )
    {
        this.configuration = configuration;
        this.internalConsumerFactory = internalConsumerFactory;
        this.eventBus = eventBus;
        disposables =
        [
            eventBus.Subscribe<ConnectionRecoveredEvent>(OnConnectionRecovered),
            eventBus.Subscribe<ConnectionDisconnectedEvent>(OnConnectionDisconnected),
            Timers.Start(RestartConsumingPeriodically, RestartConsumingPeriod, logger)
        ];
    }

    /// <inheritdoc />
    public Guid Id { get; } = Guid.NewGuid();

    /// <inheritdoc />
    public async Task StartConsumingAsync(CancellationToken cancellationToken = default)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(Consumer));

        lock (mutex)
        {
            if (consumer != null)
                throw new InvalidOperationException("Consumer has already started");

            consumer = internalConsumerFactory.CreateConsumer(configuration);
            consumer.CancelledAsync += InternalConsumerOnCancelledAsync;
            consumer.ChannelFaultedAsync += InternalConsumerOnChannelFaultedAsync;
        }

        var status = await consumer.StartConsumingAsync(cancellationToken: cancellationToken);
        foreach (var queue in status.Started)
            await eventBus.PublishAsync(new StartConsumingSucceededEvent(this, queue));
        foreach (var queue in status.Failed)
            await eventBus.PublishAsync(new StartConsumingFailedEvent(this, queue));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;

        disposed = true;

        var consumerToDispose = Interlocked.Exchange(ref consumer, null);
        if (consumerToDispose == null) return;

        foreach (var disposable in disposables)
            disposable.Dispose();

        await consumerToDispose.DisposeAsync();

        await eventBus.PublishAsync(new StoppedConsumingEvent(this));
    }

    private async Task InternalConsumerOnCancelledAsync(object sender, InternalConsumerCancelledEventArgs e)
    {
        if (e.Active.Count == 0)
            await DisposeAsync();
        await Task.CompletedTask;
    }
    private async Task InternalConsumerOnChannelFaultedAsync(object sender, AsyncEventArgs e)
    {
        var last = Interlocked.Read(ref lastChannelFaultRestartTimestamp);
        var now = Stopwatch.GetTimestamp();
        if (last != 0 && StopwatchHelper.GetElapsedTime(last, now) < MinChannelFaultRestartInterval) return;
        if (Interlocked.CompareExchange(ref lastChannelFaultRestartTimestamp, now, last) != last) return;

        try
        {
            await RestartConsumingAsync();
        }
        catch
        {
            // this runs detached from the channel's event loop - nothing above it observes a failure
        }
    }

    private async Task OnConnectionDisconnected(ConnectionDisconnectedEvent messageEvent)
    {
        if (messageEvent.Type != PersistentConnectionType.Consumer) return;

        if (consumer != null)
            await consumer.StopConsumingAsync();
    }

    private async Task OnConnectionRecovered(ConnectionRecoveredEvent messageEvent)
    {
        if (messageEvent.Type != PersistentConnectionType.Consumer) return;
        await RestartConsumingAsync();
    }
    private async Task RestartConsumingAsync()
    {
        var consumerToRestart = consumer;
        if (consumerToRestart == null) return;

        var status = await consumerToRestart.StartConsumingAsync(false);

        foreach (var queue in status.Started)
            await eventBus.PublishAsync(new StartConsumingSucceededEvent(this, queue));
        foreach (var queue in status.Failed)
            await eventBus.PublishAsync(new StartConsumingFailedEvent(this, queue));

        if (ContainsOnlyFailedExclusiveQueues(status))
            await DisposeAsync();
    }

    private async Task RestartConsumingPeriodically()
    {
        var consumerToRestart = consumer;
        if (consumerToRestart == null) return;

        var status = await consumerToRestart.StartConsumingAsync(false);

        foreach (var queue in status.Started)
            await eventBus.PublishAsync(new StartConsumingSucceededEvent(this, queue));
        foreach (var queue in status.Failed)
            await eventBus.PublishAsync(new StartConsumingFailedEvent(this, queue));

        if (ContainsOnlyFailedExclusiveQueues(status))
            await DisposeAsync();
    }

    private static bool ContainsOnlyFailedExclusiveQueues(InternalConsumerStatus status)
    {
        return status.Active.Count == 0 && status.Failed.Count > 0 && status.Failed.All(x => x.IsExclusive);
    }
}

internal static class StopwatchHelper
{
#if !NET
    private static readonly double TimestampToTicks = TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency;
#endif

    /// <summary>
    ///     Elapsed time since a <see cref="Stopwatch.GetTimestamp" /> value
    /// </summary>
    public static TimeSpan GetElapsedTime(long startingTimestamp)
#if NET
        => Stopwatch.GetElapsedTime(startingTimestamp);
#else
        => GetElapsedTime(startingTimestamp, Stopwatch.GetTimestamp());
#endif

    /// <summary>
    ///     Elapsed time between two <see cref="Stopwatch.GetTimestamp" /> values
    /// </summary>
    public static TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp)
#if NET
        => Stopwatch.GetElapsedTime(startingTimestamp, endingTimestamp);
#else
        => new((long)((endingTimestamp - startingTimestamp) * TimestampToTicks));
#endif
}
