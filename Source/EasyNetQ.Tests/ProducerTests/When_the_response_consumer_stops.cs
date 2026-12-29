using EasyNetQ.Persistent;
using EasyNetQ.Tests.Mocking;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ.Tests.ProducerTests;

public sealed class When_the_response_consumer_stops : IAsyncLifetime
{
    // far above the time a test needs: a request that ends with its expiration means that nobody noticed the stop
    private static readonly TimeSpan Expiration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private readonly MockBuilder mockBuilder = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => mockBuilder.DisposeAsync();

    [Fact]
    public async Task Should_fail_the_requests_in_flight_when_the_broker_cancels_it()
    {
        var request = await SendRequestAsync<TestRequestMessage, TestResponseMessage>();

        await CancelByBrokerAsync(mockBuilder.Consumers.Single());

        await Assert.ThrowsAsync<EasyNetQException>(() => request.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Should_fail_the_requests_in_flight_when_its_channel_is_closed()
    {
        var request = await SendRequestAsync<TestRequestMessage, TestResponseMessage>();
        var channel = mockBuilder.Consumers.Single().Channel;
        var reason = new ShutdownEventArgs(ShutdownInitiator.Peer, AmqpErrorCodes.PreconditionFailed, "Oops");
        channel.CloseReason.Returns(reason);

        channel.ChannelShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(channel, reason);

        await Assert.ThrowsAsync<EasyNetQException>(() => request.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Should_consume_from_a_new_queue_for_the_next_request()
    {
        var failed = await SendRequestAsync<TestRequestMessage, TestResponseMessage>();
        await CancelByBrokerAsync(mockBuilder.Consumers.Single());
        await Assert.ThrowsAsync<EasyNetQException>(() => failed.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));

        var request = await SendRequestAsync<TestRequestMessage, TestResponseMessage>();

        mockBuilder.Consumers.Should().HaveCount(2);
        mockBuilder.ConsumerQueueNames.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        Published()[^1].Properties.ReplyTo.Should().Be(mockBuilder.ConsumerQueueNames[1]);
        await RespondAsync(mockBuilder.Consumers[1], Published()[^1].Properties.CorrelationId!);
        (await request.WaitAsync(TestTimeout, TestContext.Current.CancellationToken)).Text.Should().Be("Hello World");
    }

    [Fact]
    public async Task Should_not_fail_the_requests_answered_by_another_consumer()
    {
        var stopped = await SendRequestAsync<TestRequestMessage, TestResponseMessage>();
        var running = await SendRequestAsync<MyMessage, TestResponseMessage>();

        await CancelByBrokerAsync(mockBuilder.Consumers[0]);
        await Assert.ThrowsAsync<EasyNetQException>(() => stopped.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));

        running.IsCompleted.Should().BeFalse();
        await RespondAsync(mockBuilder.Consumers[1], Published()[1].Properties.CorrelationId!);
        (await running.WaitAsync(TestTimeout, TestContext.Current.CancellationToken)).Text.Should().Be("Hello World");
    }

    [Fact]
    public async Task Should_fail_the_request_when_it_cannot_start()
    {
        await using var failing = new MockBuilder();
        // take the channels for the topology, so the next one is the channel of the response consumer
        await failing.Bus.Advanced.QueueDeclareAsync("warm-up", TestContext.Current.CancellationToken);
        await failing.Bus.Advanced.ExchangeDeclareAsync("warm-up", cancellationToken: TestContext.Current.CancellationToken);
        FailConsume(failing.NextModel);

        var request = failing.Rpc.RequestAsync<TestRequestMessage, TestResponseMessage>(
            new TestRequestMessage(), c => c.WithExpiration(Expiration), TestContext.Current.CancellationToken
        );

        await Assert.ThrowsAsync<EasyNetQException>(() => request.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
    }

    private async Task<Task<TResponse>> SendRequestAsync<TRequest, TResponse>() where TRequest : new()
    {
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPublished() => published.TrySetResult(true);
        mockBuilder.Published += OnPublished;
        var request = mockBuilder.Rpc.RequestAsync<TRequest, TResponse>(
            new TRequest(), c => c.WithExpiration(Expiration), TestContext.Current.CancellationToken
        );
        await published.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        mockBuilder.Published -= OnPublished;
        return request;
    }

    private IReadOnlyList<PublishedMessage> Published() => mockBuilder.PublishedOn(mockBuilder.PublishChannel);

    private static Task CancelByBrokerAsync(AsyncDefaultBasicConsumer consumer)
        => consumer.HandleBasicCancelAsync(consumer.ConsumerTags.Single(), TestContext.Current.CancellationToken);

    private static Task RespondAsync(AsyncDefaultBasicConsumer consumer, string correlationId) => consumer.HandleBasicDeliverAsync(
        consumer.ConsumerTags.Single(),
        1,
        false,
        "",
        "",
        new RabbitMQ.Client.BasicProperties { Type = "EasyNetQ.Tests.TestResponseMessage, EasyNetQ.Tests", CorrelationId = correlationId },
        "{ Id:12, Text:\"Hello World\"}"u8.ToArray(),
        TestContext.Current.CancellationToken
    );

    // the mock configures a channel when it is handed out, so the qos call before the consume overrides that
    private static void FailConsume(IChannel channel) => channel
        .When(x => x.BasicQosAsync(Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
        .Do(_ => channel.BasicConsumeAsync(
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>()
        ).ReturnsForAnyArgs(Task.FromException<string>(new OperationInterruptedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, AmqpErrorCodes.AccessRefused, "ACCESS_REFUSED")
        ))));
}
