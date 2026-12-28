using EasyNetQ.Internals;
using EasyNetQ.Persistent;
using EasyNetQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ.Consumer;

/// <summary>
///     Represents an internal consumer's status: which queues are consuming and which are not
/// </summary>
public readonly struct InternalConsumerStatus
{
    /// <summary>
    ///     Creates InternalConsumerStatus
    /// </summary>
    public InternalConsumerStatus(IReadOnlyCollection<Queue> started, IReadOnlyCollection<Queue> active, IReadOnlyCollection<Queue> failed)
    {
        Started = started;
        Active = active;
        Failed = failed;
    }

    /// <summary>
    ///     Queues with active consumers
    /// </summary>
    public IReadOnlyCollection<Queue> Active { get; }

    /// <summary>
    ///     Queues with newly started consumers
    /// </summary>
    public IReadOnlyCollection<Queue> Started { get; }

    /// <summary>
    ///     Queues with failed consumers
    /// </summary>
    public IReadOnlyCollection<Queue> Failed { get; }
}

/// <summary>
///     Represents an internal consumer's cancelled event
/// </summary>
public class InternalConsumerCancelledEventArgs : AsyncEventArgs
{
    /// <inheritdoc />
    public InternalConsumerCancelledEventArgs(Queue cancelled, IReadOnlyCollection<Queue> active)
    {
        Cancelled = cancelled;
        Active = active;
    }

    /// <summary>
    ///     Queue for which consume is cancelled
    /// </summary>
    public Queue Cancelled { get; }

    /// <summary>
    ///     Queues for which consume is active
    /// </summary>
    public IReadOnlyCollection<Queue> Active { get; }
}

/// <summary>
///     Asynchronous event handler delegate
/// </summary>
public delegate Task AsyncEventHandler<TEventArgs>(object sender, TEventArgs e) where TEventArgs : AsyncEventArgs;

/// <summary>
///     Consumer which starts/stops raw consumers
/// </summary>
public interface IInternalConsumer : IAsyncDisposable
{
    /// <summary>
    ///     Starts consuming
    /// </summary>
    Task<InternalConsumerStatus> StartConsumingAsync(bool firstStart = true, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Stops consuming
    /// </summary>
    Task StopConsumingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Raised when consumer is cancelled
    /// </summary>
    event AsyncEventHandler<InternalConsumerCancelledEventArgs> CancelledAsync;
    /// <summary>
    ///     Raised when the consumer's channel shuts down with a channel-level soft error while the connection
    ///     stays up (connection-level shutdowns are covered by the connection lifecycle events)
    /// </summary>
    event AsyncEventHandler<AsyncEventArgs> ChannelFaultedAsync;
}

/// <inheritdoc />
#pragma warning disable IDISP026
public class InternalConsumer : IInternalConsumer
#pragma warning restore IDISP026
{
    private readonly Dictionary<string, AsyncBasicConsumer> consumers = new();
    private readonly AsyncLock mutex = new();

    private readonly ConsumerConfiguration configuration;
    private readonly IConsumerConnection connection;
    private readonly IEventBus eventBus;
    private readonly IServiceProvider services;
    private readonly ILogger<InternalConsumer> logger;

    private volatile bool disposed;
    private IChannel channel;
    private bool consumeOutcomeUnknown;
    /// <summary>
    ///     Creates InternalConsumer
    /// </summary>
    public InternalConsumer(
        IServiceProvider services,
        ILogger<InternalConsumer> logger,
        ConsumerConfiguration configuration,
        IConsumerConnection connection,
        IEventBus eventBus
    )
    {
        this.services = services;
        this.logger = logger;
        this.configuration = configuration;
        this.connection = connection;
        this.eventBus = eventBus;
    }

    /// <inheritdoc />
    public async Task<InternalConsumerStatus> StartConsumingAsync(bool firstStart, CancellationToken cancellationToken = default)
    {
        if (disposed) throw new ObjectDisposedException(nameof(InternalConsumer));

        using (await mutex.AcquireAsync(cancellationToken))
        {
            if (IsChannelClosedWithSoftError(channel))
            {
                logger.LogInformation("Channel has shutdown with soft error and will be recreated");
                await DisposeChannelAsync();
            }
            else if (consumeOutcomeUnknown)
            {
                logger.LogInformation("Channel will be recreated because the outcome of a failed consume is unknown");
                await DisposeChannelAsync();
            }
            consumeOutcomeUnknown = false;
            if (channel == null)
            {
                try
                {
                    channel = await connection.CreateChannelAsync(CreateConsumerChannelOptions(), cancellationToken);
                    channel.ChannelShutdownAsync += OnChannelShutdownAsync;
                    await channel.BasicQosAsync(0, configuration.PrefetchCount, false, cancellationToken);
                }
                catch (Exception exception)
                {
                    if (channel != null)
                        await channel.DisposeAsync();
                    channel = null;

                    logger.LogError(exception, "Failed to create channel");
                    return new InternalConsumerStatus(Array.Empty<Queue>(), Array.Empty<Queue>(), Array.Empty<Queue>());
                }
            }

            var startedQueues = new HashSet<Queue>();
            var activeQueues = new HashSet<Queue>();
            var failedQueues = new HashSet<Queue>();

            foreach (var kvp in configuration.PerQueueConfigurations)
            {
                var queue = kvp.Key;
                var perQueueConfiguration = kvp.Value;

                if (
                    consumers.TryGetValue(queue.Name, out var alreadyStartedConsumer)
                    && (!queue.IsExclusive || alreadyStartedConsumer.IsRunning)
                )
                {
                    activeQueues.Add(queue);
                    continue;
                }

                if (queue.IsExclusive && !firstStart)
                {
                    failedQueues.Add(queue);
                    continue;
                }
                var consumer = new AsyncBasicConsumer(
                    services,
                    logger,
                    channel,
                    queue,
                    perQueueConfiguration.AutoAck,
                    eventBus,
                    perQueueConfiguration.ConsumeDelegate
                );
                try
                {
                    var arguments = perQueueConfiguration.Arguments ?? new Dictionary<string, object>();
                    consumer.ConsumerCancelled += AsyncBasicConsumerOnConsumerCancelled;
                    var consumerTag = await channel.BasicConsumeAsync(
                        queue.Name, // queue
                        perQueueConfiguration.AutoAck, // noAck
                        perQueueConfiguration.ConsumerTag, // consumerTag
                        true, // noLocal
                        perQueueConfiguration.IsExclusive, // exclusive
                        arguments, // arguments
                        consumer, // consumer
                        cancellationToken // cancellationToken
                    );
                    consumers.Add(queue.Name, consumer);

                    logger.LogInformation(
                        "Declared consumer with consumerTag {ConsumerTag} on queue {Queue}",
                        consumerTag,
                        queue.Name
                    );

                    startedQueues.Add(queue);
                    activeQueues.Add(queue);
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Failed to declare consumer on queue {Queue}",
                        queue.Name
                    );
                    consumer.ConsumerCancelled -= AsyncBasicConsumerOnConsumerCancelled;
                    await consumer.DisposeAsync();
                    failedQueues.Add(queue);
                    consumeOutcomeUnknown |= channel.IsOpen;
                    // Only on a restart: on the first start a missing queue is an error the caller should know about
                    if (!firstStart && IsQueueNotFound(exception))
                        await TryRecreateQueueAsync(queue, cancellationToken);
                }
            }
            if (consumeOutcomeUnknown)
                RaiseChannelFaulted();
            return new InternalConsumerStatus(startedQueues, activeQueues, failedQueues);
        }
    }
    private Task OnChannelShutdownAsync(object? sender, ShutdownEventArgs args)
    {
        // Detach from the client's event-dispatch loop before restarting: the restart disposes this channel,
        // which must not happen from inside its own shutdown callback
        if (!disposed && IsSoftErrorCode(args.ReplyCode) && ChannelFaultedAsync is { } channelFaulted)
            _ = Task.Run(() => channelFaulted.Invoke(this, new AsyncEventArgs()));
        if (IsSoftErrorCode(args.ReplyCode))
            RaiseChannelFaulted();
        return Task.CompletedTask;
    }
    private void RaiseChannelFaulted()
    {
        // Detached: the restart disposes the channel, which must not happen from inside its own shutdown callback,
        // and takes the mutex, which a failed start still holds
        if (!disposed && ChannelFaultedAsync is { } channelFaulted)
            _ = Task.Run(() => channelFaulted.Invoke(this, new AsyncEventArgs()));
    }
    private static bool IsQueueNotFound(Exception exception) =>
exception is OperationInterruptedException { ShutdownReason.ReplyCode: AmqpErrorCodes.NotFound } and not AlreadyClosedException;
    private async Task TryRecreateQueueAsync(Queue queue, CancellationToken cancellationToken)
    {
        try
        {
            await using var topologyChannel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await topologyChannel.QueueDeclareAsync(
                queue.Name, queue.IsDurable, queue.IsExclusive, queue.IsAutoDelete, queue.Arguments, cancellationToken: cancellationToken
            );

            logger.LogWarning(
                "Queue {Queue} was missing and has been re-created, its bindings are unknown to the consumer and are not restored",
                queue.Name
            );
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to re-create missing queue {Queue}", queue.Name);
        }
    }

    /// <inheritdoc />
    public async Task StopConsumingAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) throw new ObjectDisposedException(nameof(InternalConsumer));

        using (await mutex.AcquireAsync(cancellationToken))
        {
            foreach (var consumer in consumers.Values)
            {
                consumer.ConsumerCancelled -= AsyncBasicConsumerOnConsumerCancelled;
                foreach (var consumerTag in consumer.ConsumerTags)
                {
                    try
                    {
                        if (channel != null)
                            await channel.BasicCancelAsync(consumerTag, true, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(
                            exception,
                            "Failed to stop consuming on consumerTag {ConsumerTag}",
                            consumerTag
                        );
                    }
                }

                await consumer.DisposeAsync();
            }

            consumers.Clear();
        }
    }

    /// <inheritdoc />
    public event AsyncEventHandler<InternalConsumerCancelledEventArgs> CancelledAsync;
    /// <inheritdoc />
    public event AsyncEventHandler<AsyncEventArgs> ChannelFaultedAsync;

    public virtual async ValueTask DisposeAsync()
    {
        if (disposed) return;

        disposed = true;

        using (await mutex.AcquireAsync())
        {
            await DisposeChannelAsync();
        }
    }
    private async Task DisposeChannelAsync()
    {
        // No basic.cancel here: closing the channel cancels its consumers and requeues their unacked messages at once,
        // while cancelling first lets a waiting single active consumer take over before those messages are back
        foreach (var consumer in consumers.Values)
        {
            consumer.ConsumerCancelled -= AsyncBasicConsumerOnConsumerCancelled;
            await consumer.DisposeAsync();
        }

        // Closing the channel requeues the messages of the handlers that are still running: another consumer could
        // get them while they are being handled, and their acks would fail. RabbitMQ.Client waits for these handlers
        // only after closing the channel, so they are waited for here first. A closed channel has requeued them already
        if (channel is { IsOpen: true })
        {
            foreach (var consumer in consumers.Values)
                await consumer.WaitForRunningHandlersAsync();
        }

        consumers.Clear();
        if (channel != null)
        {
            channel.ChannelShutdownAsync -= OnChannelShutdownAsync;
            await channel.DisposeAsync();
            channel = null;
        }
    }

    private void AsyncBasicConsumerOnConsumerCancelled(object sender, ConsumerEventArgs messageEvent)
    {
        _ = HandleConsumerCancelledAsync(sender, messageEvent);
    }

    private async Task HandleConsumerCancelledAsync(object sender, ConsumerEventArgs messageEvent)
    {
        Queue cancelled;
        IReadOnlyCollection<Queue> active;
        using (await mutex.AcquireAsync().ConfigureAwait(false))
        {
            if (sender is AsyncBasicConsumer consumer && consumers.Remove(consumer.Queue.Name))
            {
                consumer.ConsumerCancelled -= AsyncBasicConsumerOnConsumerCancelled;
                cancelled = consumer.Queue;
                active = consumers.Select(x => x.Value.Queue).ToList();
#pragma warning disable IDISP007 // Don't dispose injected
                await consumer.DisposeAsync();
#pragma warning restore IDISP007 // Don't dispose injected

                // A channel shutdown cancels every consumer on that channel, so this handler also
                // runs when the connection or the channel simply went away. That is not a
                // broker-side cancellation: the consumer is expected to come back once the
                // connection recovers. Reporting it as cancelled would make Consumer treat the
                // subscription as finished and dispose it, together with the event subscriptions
                // and the timer that would otherwise restart it.
                if (consumer.ShutdownReason is not null)
                {
                    return;
                }
            }
            else
            {
                return;
            }
        }

        if (CancelledAsync != null)
        {
            await CancelledAsync.Invoke(this, new InternalConsumerCancelledEventArgs(cancelled, active));
        }
    }

    private CreateChannelOptions CreateConsumerChannelOptions()
    {
        // Passing no options keeps the connection-wide concurrency: the CreateChannelOptions constructor defaults it to 1, not null.
        // A consumer channel never publishes, so publisher confirmations stay disabled as they are without options.
        if (configuration.ConsumerDispatcherConcurrency == null) return null;

        return new CreateChannelOptions(
            publisherConfirmationsEnabled: false,
            publisherConfirmationTrackingEnabled: false,
            consumerDispatchConcurrency: configuration.ConsumerDispatcherConcurrency
        );
    }

    private static bool IsChannelClosedWithSoftError(IChannel channel)
    {
        var closeReason = channel?.CloseReason;
        return closeReason != null && IsSoftErrorCode(closeReason.ReplyCode);
    }
    private static bool IsSoftErrorCode(ushort replyCode) => replyCode switch
    {
        AmqpErrorCodes.PreconditionFailed => true,
        AmqpErrorCodes.ResourceLocked => true,
        AmqpErrorCodes.AccessRefused => true,
        AmqpErrorCodes.NotFound => true,
        _ => false
    };
}
