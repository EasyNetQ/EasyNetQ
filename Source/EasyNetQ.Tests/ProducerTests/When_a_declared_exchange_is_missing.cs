using EasyNetQ.Configuration;
using EasyNetQ.Persistent;
using EasyNetQ.Tests.Mocking;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ.Tests.ProducerTests;

public sealed class When_a_declared_exchange_is_missing
{
    private const string WithoutConfirms = "host=localhost";
    private const string WithConfirms = "host=localhost;publisherConfirms=true";

    private sealed class TestBuilder(IServiceCollection services) : IEasyNetQBuilder
    {
        public IServiceCollection Services { get; } = services;
    }

    [Theory]
    [InlineData(WithoutConfirms)]
    [InlineData(WithConfirms)]
    public async Task Should_declare_it_again_and_repeat_the_publish(string connectionString)
    {
        await using var mockBuilder = new MockBuilder(connectionString);
        await PublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        FailPublishes(mockBuilder.PublishChannel, exchange);

        await PublishAsync(mockBuilder);

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
        mockBuilder.PublishedOn(mockBuilder.Channels[^1]).Should().ContainSingle().Which.Exchange.Should().Be(exchange);
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("versioned")]
    public async Task Should_declare_it_again_with_every_exchange_declare_strategy(string strategy)
    {
        await using var mockBuilder = new MockBuilder(x =>
        {
            var builder = new TestBuilder(x);
            if (strategy == "multiple") builder.UseAdvancedMessagePolymorphism();
            else builder.UseVersionedMessage();
        });
        await PublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        FailPublishes(mockBuilder.PublishChannel, exchange);

        await PublishAsync(mockBuilder);

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
    }

    [Fact]
    public async Task Should_not_repeat_a_publish_in_doubt_when_another_exchange_is_missing()
    {
        await using var mockBuilder = new MockBuilder(WithConfirms);
        await PublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        FailPublishes(mockBuilder.PublishChannel, "another");

        await Assert.ThrowsAsync<AlreadyClosedException>(() => PublishAsync(mockBuilder));
        CountExchangeDeclares(mockBuilder, exchange).Should().Be(1);

        await PublishAsync(mockBuilder);
        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
    }

    [Fact]
    public async Task Should_repeat_the_publish_once()
    {
        await using var mockBuilder = new MockBuilder(WithConfirms);
        await PublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        FailPublishes(mockBuilder.PublishChannel, exchange);
        var nextChannel = mockBuilder.NextModel;
        nextChannel.When(x => x.CallbackExceptionAsync += Arg.Any<AsyncEventHandler<CallbackExceptionEventArgs>>())
            .Do(_ => FailPublishes(nextChannel, exchange));

        await Assert.ThrowsAsync<AlreadyClosedException>(() => PublishAsync(mockBuilder));

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
    }

    [Fact]
    public async Task Should_declare_it_again_after_the_producer_connection_is_lost()
    {
        await using var mockBuilder = new MockBuilder();
        await PublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);

        mockBuilder.Connection.ConnectionShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(
            mockBuilder.Connection, new ShutdownEventArgs(ShutdownInitiator.Peer, AmqpErrorCodes.ConnectionClosed, "CONNECTION_FORCED")
        );
        await PublishAsync(mockBuilder);
        await PublishAsync(mockBuilder);

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
    }

    [Fact]
    public async Task Should_declare_it_again_for_an_rpc_request()
    {
        await using var mockBuilder = new MockBuilder();
        await RequestAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        FailPublishes(mockBuilder.PublishChannel, exchange);

        await RequestAsync(mockBuilder);

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
        mockBuilder.PublishedOn(mockBuilder.Channels[^1]).Should().ContainSingle();
    }

    [Fact]
    public async Task Should_declare_it_again_when_a_delayed_publish_cannot_bind_to_it()
    {
        await using var mockBuilder = new MockBuilder();
        await FuturePublishAsync(mockBuilder);
        var exchange = PublishedExchange(mockBuilder);
        var bindChannel = mockBuilder.Channels.Single(c => c.ReceivedCalls().Any(x => x.GetMethodInfo().Name == nameof(IChannel.QueueBindAsync)));
        bindChannel
            .QueueBindAsync(default!, default!, default!, default, default, TestContext.Current.CancellationToken).ReturnsForAnyArgs(Task.FromException(CreateNotFound(exchange)));

        await FuturePublishAsync(mockBuilder);

        CountExchangeDeclares(mockBuilder, exchange).Should().Be(2);
        mockBuilder.PublishedOn(mockBuilder.PublishChannel).Should().HaveCount(2);
    }

    [Fact]
    public async Task Should_declare_it_again_on_the_next_publish_through_a_route()
    {
        await using var mockBuilder = new MockBuilder(x =>
            new TestBuilder(x).UseRabbitMq(rabbit => rabbit.Publish(p => p.Exchange("orders", e => e.Topic()).Message<MyMessage>("order.placed")))
        );
        var publisher = mockBuilder.ServiceProvider.GetRequiredService<IMessagePublisher>();
        var message = new MyMessage { Text = "hello" };
        await publisher.PublishAsync(message, TestContext.Current.CancellationToken);
        FailPublishes(mockBuilder.PublishChannel, "orders");

        await Assert.ThrowsAsync<AlreadyClosedException>(async () => await publisher.PublishAsync(message, TestContext.Current.CancellationToken));
        await publisher.PublishAsync(message, TestContext.Current.CancellationToken);
        await publisher.PublishAsync(message, TestContext.Current.CancellationToken);

        CountExchangeDeclares(mockBuilder, "orders").Should().Be(2);
    }

    private static Task PublishAsync(MockBuilder mockBuilder)
        => mockBuilder.PubSub.PublishAsync(new MyMessage { Text = "Hiya!" }, TestContext.Current.CancellationToken);

    private static Task FuturePublishAsync(MockBuilder mockBuilder)
        => mockBuilder.Scheduler.FuturePublishAsync(new MyMessage { Text = "Hiya!" }, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    // nobody responds, so the request always ends with its timeout
    private static Task RequestAsync(MockBuilder mockBuilder) => Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => mockBuilder.Rpc.RequestAsync<TestRequestMessage, TestResponseMessage>(
            new TestRequestMessage(), c => c.WithExpiration(TimeSpan.FromSeconds(1)), TestContext.Current.CancellationToken
        )
    );

    private static string PublishedExchange(MockBuilder mockBuilder) => mockBuilder.PublishedOn(mockBuilder.PublishChannel)[^1].Exchange;

    private static int CountExchangeDeclares(MockBuilder mockBuilder, string exchange) => mockBuilder.Channels
        .SelectMany(x => x.ReceivedCalls())
        .Count(x => x.GetMethodInfo().Name == nameof(IChannel.ExchangeDeclareAsync) && Equals(x.GetArguments()[0], exchange));

    // the broker closes the channel: every publish on it fails until the channel is replaced
    private static void FailPublishes(IChannel channel, string missingExchange)
    {
#pragma warning disable CA2012
        channel.BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<RabbitMQ.Client.BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()
        ).ReturnsForAnyArgs(_ =>
        {
            var notFound = CreateNotFound(missingExchange);
            channel.CloseReason.Returns(notFound.ShutdownReason);
            return ValueTask.FromException(notFound);
        });
#pragma warning restore CA2012
    }

    private static AlreadyClosedException CreateNotFound(string exchange) => new(
        new ShutdownEventArgs(ShutdownInitiator.Peer, AmqpErrorCodes.NotFound, $"NOT_FOUND - no exchange '{exchange}' in vhost '/'")
    );
}
