using EasyNetQ.Consumer;
using EasyNetQ.Persistent;
using EasyNetQ.Tests.Mocking;
using EasyNetQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ.Tests.InternalConsumerTests;

public sealed class When_a_queue_is_missing_on_restart : IAsyncLifetime
{
    private const string QueueName = "missing";

    private readonly MockBuilder mockBuilder = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => mockBuilder.DisposeAsync();

    [Fact]
    public async Task Should_recreate_a_queue_declared_through_the_bus()
    {
        var arguments = new Dictionary<string, object> { [Argument.QueueType] = QueueType.Quorum };
        var queue = await mockBuilder.Bus.Advanced.QueueDeclareAsync(
            QueueName, durable: true, exclusive: false, autoDelete: false, arguments: arguments, cancellationToken: TestContext.Current.CancellationToken
        );
        await using var internalConsumer = CreateConsumer(queue);

        await internalConsumer.StartConsumingAsync(true, TestContext.Current.CancellationToken);
        await RestartWithoutQueueAsync(internalConsumer);

        var declares = QueueDeclares();
        declares.Should().HaveCount(2);
        declares[1].Should().BeEquivalentTo(declares[0]);
    }

    [Fact]
    public async Task Should_not_recreate_a_queue_whose_parameters_are_unknown()
    {
        await using var internalConsumer = CreateConsumer(new Queue(QueueName));

        await internalConsumer.StartConsumingAsync(true, TestContext.Current.CancellationToken);
        await RestartWithoutQueueAsync(internalConsumer);

        QueueDeclares().Should().BeEmpty();
    }

    [Fact]
    public async Task Should_not_recreate_a_queue_that_was_never_consumed()
    {
        var queue = await mockBuilder.Bus.Advanced.QueueDeclareAsync(QueueName, TestContext.Current.CancellationToken);
        await using var internalConsumer = CreateConsumer(queue);
        FailConsume(mockBuilder.NextModel);

        await internalConsumer.StartConsumingAsync(true, TestContext.Current.CancellationToken);
        FailConsume(mockBuilder.NextModel);
        var status = await internalConsumer.StartConsumingAsync(false, TestContext.Current.CancellationToken);

        status.Failed.Should().BeEquivalentTo(new[] { queue });
        QueueDeclares().Should().ContainSingle();
    }

    private InternalConsumer CreateConsumer(Queue queue) => new(
        Substitute.For<IServiceProvider>(),
        Substitute.For<ILogger<InternalConsumer>>(),
        new ConsumerConfiguration(
            42,
            new Dictionary<Queue, PerQueueConsumerConfiguration>
            {
                [queue] = new(false, "tag", false, new Dictionary<string, object>(), TestContexts.Consumer(queue.Name))
            }
        ),
        mockBuilder.ConsumerConnection,
        Substitute.For<IEventBus>()
    );

    private async Task RestartWithoutQueueAsync(InternalConsumer internalConsumer)
    {
        await internalConsumer.StopConsumingAsync(TestContext.Current.CancellationToken);
        FailConsume(mockBuilder.Consumers.Single().Channel);
        await internalConsumer.StartConsumingAsync(false, TestContext.Current.CancellationToken);
    }

    // The mock configures a channel when it is handed out, so the qos call before the consume overrides that
    private static void FailConsume(IChannel channel)
    {
        var notFound = new OperationInterruptedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, AmqpErrorCodes.NotFound, "no queue")
        );
        channel
            .When(x => x.BasicQosAsync(Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(_ => Fail());
        Fail();

        void Fail() => channel.BasicConsumeAsync(
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>()
        ).ReturnsForAnyArgs(Task.FromException<string>(notFound));
    }

    private List<object?[]> QueueDeclares()
    {
        lock (mockBuilder.Channels)
            return mockBuilder.Channels
                .SelectMany(x => x.ReceivedCalls())
                .Where(x => x.GetMethodInfo().Name == nameof(IChannel.QueueDeclareAsync))
                .Select(x => x.GetArguments()[..5])
                .ToList();
    }
}
