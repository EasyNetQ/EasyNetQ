using EasyNetQ.ChannelDispatcher;
using EasyNetQ.Diagnostics;
using EasyNetQ.Internals;
using EasyNetQ.Persistent;
using EasyNetQ.Pipeline;
using System.Buffers;
using System.Collections.Concurrent;
using EasyNetQ.SystemMessages;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ.Consumer;

/// <summary>
/// A strategy for dealing with failed messages. When a message consumer throws, HandleConsumerError is invoked.
///
/// The general principle is to put all failed messages in a dedicated error queue so that they can be
/// examined and retried (or ignored).
///
/// Each failed message is wrapped in a special system message, 'Error' and routed by a special exchange
/// named after the original message's routing key. This is so that ad-hoc queues can be attached for
/// errors on specific message types.
///
/// Each exchange is bound to the central EasyNetQ error queue.
///
/// The failed message is acked only after the broker confirms that a queue took the error message. If the error
/// queue or exchange was deleted, they are declared again and the error message goes straight to the error queue.
/// </summary>
public class DefaultConsumeErrorStrategy : IConsumeErrorStrategy
{
    private readonly ILogger<DefaultConsumeErrorStrategy> logger;
    private readonly IPersistentChannelDispatcher channelDispatcher;
    private readonly PersistentChannelDispatchOptions errorDispatchOptions;
    private readonly IConventions conventions;
    private readonly IErrorMessageSerializer errorMessageSerializer;
    private readonly ConcurrentDictionary<ErrorTopology, bool> declaredErrorTopologies = new();
    private readonly IMessageSerializer serializer;
    private readonly MessageTypeDescriptor<Error> errorMessageDescriptor;
    private readonly ConnectionConfiguration configuration;
    private readonly ConsumeErrorOptions options;

    /// <summary>
    ///     Creates DefaultConsumerErrorStrategy with the default <see cref="ConsumeErrorOptions" />
    /// </summary>
    public DefaultConsumeErrorStrategy(
        ILogger<DefaultConsumeErrorStrategy> logger,
        IPersistentChannelDispatcher channelDispatcher,
        IMessageSerializer serializer,
        IMessageTypeRegistry registry,
        IConventions conventions,
        IErrorMessageSerializer errorMessageSerializer,
        ConnectionConfiguration configuration
    ) : this(logger, channelDispatcher, serializer, registry, conventions, errorMessageSerializer, configuration, new ConsumeErrorOptions())
    {
    }

    /// <summary>
    ///     Creates DefaultConsumerErrorStrategy
    /// </summary>
    public DefaultConsumeErrorStrategy(
        ILogger<DefaultConsumeErrorStrategy> logger,
        IPersistentChannelDispatcher channelDispatcher,
        IMessageSerializer serializer,
        IMessageTypeRegistry registry,
        IConventions conventions,
        IErrorMessageSerializer errorMessageSerializer,
        ConnectionConfiguration configuration,
        ConsumeErrorOptions options
    )
    {
        this.options = options;
        this.logger = logger;
        this.channelDispatcher = channelDispatcher;
        // always with confirms: without them an error message no queue took is lost, while the failed message is acked
        errorDispatchOptions = new PersistentChannelDispatchOptions("Error", PersistentConnectionType.Consumer, PublisherConfirms: true);
        this.serializer = serializer;
        errorMessageDescriptor = registry.GetOrAdd<Error>();
        this.conventions = conventions;
        this.errorMessageSerializer = errorMessageSerializer;
        this.configuration = configuration;
    }

    /// <inheritdoc />
    public virtual async ValueTask<AckDecision> HandleErrorAsync(
        ConsumeContext context,
        Exception exception,
        CancellationToken cancellationToken = default)
    {
        var receivedInfo = context.ReceivedInfo;
        var properties = context.Properties;
        var body = context.Body.ToArray();

        logger.ConsumeCallbackFailed(exception, receivedInfo.Queue, receivedInfo.RoutingKey, receivedInfo.Exchange, properties.CorrelationId);
        if (options.LogMessageBody && logger.IsEnabled(LogLevel.Error))
        {
            // opt-in: bodies may carry personal data, and the error queue keeps them anyway
            logger.FailedMessageBody(receivedInfo.Queue, Convert.ToBase64String(body));
        }

        // the republish to the error queue gets its own PRODUCER span so failed messages are visible in traces
        using var errorPublishActivity = EasyNetQDiagnostics.Source.HasListeners()
            ? EasyNetQDiagnostics.Source.StartActivity($"send {ErrorExchangeName(receivedInfo)}", System.Diagnostics.ActivityKind.Producer)
            : null;
        if (errorPublishActivity is not null)
        {
            errorPublishActivity.SetTag(MessagingTags.ErrorQueue, true);
            errorPublishActivity.SetTag(MessagingTags.DestinationName, ErrorExchangeName(receivedInfo));
            errorPublishActivity.SetTag(MessagingTags.ErrorType, exception.GetType().FullName);
            if (properties.CorrelationIdPresent)
                errorPublishActivity.SetTag(MessagingTags.ConversationId, properties.CorrelationId);
        }

        try
        {
            using var message = CreateErrorMessage(receivedInfo, properties, body, exception);
            var topology = GetErrorTopology(receivedInfo);

            try
            {
                await PublishErrorAsync(topology, topology.Exchange, receivedInfo.RoutingKey, message.Memory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception publishException) when (IsNotRouted(publishException))
            {
                logger.ErrorMessageNotRouted(publishException, topology.Exchange, topology.Queue);
                declaredErrorTopologies.TryRemove(topology, out _);
                // through the default exchange: a custom ErrorExchangeRoutingKeyConvention can bind the error queue with
                // a key the error message does not match, and requeueing the failed message would then never end
                await PublishErrorAsync(topology, "", topology.Queue, message.Memory, cancellationToken).ConfigureAwait(false);
            }

            return AckDecision.Ack;
        }
        catch (BrokerUnreachableException unreachableException)
        {
            // thrown if the broker is unreachable during initial creation.
            logger.CannotConnectToBrokerForErrorPublish(unreachableException);
        }
        catch (OperationInterruptedException interruptedException)
        {
            // thrown if the broker connection is broken during declare or publish.
            logger.BrokerConnectionClosedForErrorPublish(interruptedException);
        }
        catch (Exception unexpectedException)
        {
            // Something else unexpected has gone wrong :(
            logger.FailedToPublishErrorMessage(unexpectedException);
        }

        errorPublishActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "Error message publish failed");
        return AckDecision.NackRequeue;
    }

    /// <inheritdoc />
    public virtual ValueTask<AckDecision> HandleCancelledAsync(ConsumeContext context, CancellationToken cancellationToken = default)
    {
        return new(AckDecision.NackRequeue);
    }

    // The mandatory flag returns a message no queue took; publishing to a missing exchange closes the channel
    private static bool IsNotRouted(Exception exception) =>
        exception is PublishReturnException or OperationInterruptedException { ShutdownReason.ReplyCode: AmqpErrorCodes.NotFound };

    private async Task PublishErrorAsync(
        ErrorTopology topology, string exchange, string routingKey, ReadOnlyMemory<byte> message, CancellationToken cancellationToken
    )
    {
        // one long-lived channel per bus (with reconnect/retry) instead of a channel per failed message;
        // the client-side tracking completes BasicPublishAsync only when the broker confirms - serializing
        // error publishes on this channel is fine at error-path volumes
        await channelDispatcher.InvokeAsync(
            async channel =>
            {
                if (!declaredErrorTopologies.ContainsKey(topology))
                {
                    await DeclareErrorTopologyAsync(channel, topology, cancellationToken).ConfigureAwait(false);
                    declaredErrorTopologies.TryAdd(topology, true);
                }

                var errorProperties = new BasicProperties
                {
                    Persistent = true,
                    Type = errorMessageDescriptor.WireName
                };

                await channel.BasicPublishAsync(exchange, routingKey, true, errorProperties, message, cancellationToken).ConfigureAwait(false);
                return true;
            },
            errorDispatchOptions,
            cancellationToken
        ).ConfigureAwait(false);
    }

    private async Task DeclareErrorTopologyAsync(IChannel channel, ErrorTopology topology, CancellationToken cancellationToken)
    {
        var queueType = conventions.ErrorQueueTypeConvention();
        Dictionary<string, object?>? queueArgs = null;
        if (queueType != null)
            queueArgs = new Dictionary<string, object?> { { Argument.QueueType, queueType } };
        if (options.ErrorQueueArguments is { Count: > 0 } configured)
        {
            queueArgs ??= new Dictionary<string, object?>();
            foreach (var argument in configured)
                queueArgs[argument.Key] = argument.Value;
        }

        await channel.QueueDeclareAsync(topology.Queue, true, false, false, queueArgs, cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(topology.Exchange, conventions.ErrorExchangeTypeConvention(), true, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(topology.Queue, topology.Exchange, topology.RoutingKey, cancellationToken: cancellationToken);
    }

    private string ErrorExchangeName(MessageReceivedInfo receivedInfo)
        => options.ExchangeName ?? conventions.ErrorExchangeNamingConvention(receivedInfo);

    private ErrorTopology GetErrorTopology(MessageReceivedInfo receivedInfo) => new(
        ErrorExchangeName(receivedInfo),
        options.QueueName ?? conventions.ErrorQueueNamingConvention(receivedInfo),
        conventions.ErrorExchangeRoutingKeyConvention(receivedInfo)
    );

    private IMemoryOwner<byte> CreateErrorMessage(
        in MessageReceivedInfo receivedInfo, in MessageProperties properties, byte[] body, Exception exception
    )
    {
        var message = errorMessageSerializer.Serialize(body);
        var error = new Error(
            receivedInfo.RoutingKey,
            receivedInfo.Exchange,
            receivedInfo.Queue,
            exception.ToString(),
            message,
            DateTime.UtcNow,
            properties
        );
        return serializer.Serialize(error, errorMessageDescriptor);
    }

    private readonly record struct ErrorTopology(string Exchange, string Queue, string RoutingKey);
}
