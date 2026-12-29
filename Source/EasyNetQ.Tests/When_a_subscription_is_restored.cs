using EasyNetQ.Events;
using EasyNetQ.Persistent;
using EasyNetQ.Tests.Mocking;
using RabbitMQ.Client;

namespace EasyNetQ.Tests;

public sealed class When_a_subscription_is_restored : IAsyncLifetime
{
    private const string QueueName = "restored.q";

    private readonly MockBuilder mockBuilder = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => mockBuilder.DisposeAsync();

    [Fact]
    public async Task Should_consume_again_when_the_consumer_was_cancelled_by_the_broker()
    {
        await using var subscription = await SubscribeAsync();
        await CancelByBrokerAsync();

        await RecoverConnectionAsync();

        mockBuilder.ConsumerQueueNames.Should().Equal(QueueName, QueueName);
        CountCalls(nameof(IChannel.QueueDeclareAsync)).Should().Be(2);
        CountCalls(nameof(IChannel.QueueBindAsync)).Should().Be(2);
    }

    [Fact]
    public async Task Should_not_start_a_second_consumer_when_the_consumer_is_running()
    {
        await using var subscription = await SubscribeAsync();

        await RecoverConnectionAsync();

        mockBuilder.ConsumerQueueNames.Should().Equal(QueueName);
    }

    [Fact]
    public async Task Should_track_the_consumer_started_by_a_restore()
    {
        await using var subscription = await SubscribeAsync();
        await CancelByBrokerAsync();
        await RecoverConnectionAsync();
        await CancelByBrokerAsync();

        await RecoverConnectionAsync();

        mockBuilder.ConsumerQueueNames.Should().Equal(QueueName, QueueName, QueueName);
    }

    [Fact]
    public async Task Should_not_consume_again_when_the_subscription_was_disposed()
    {
        var subscription = await SubscribeAsync();
        await subscription.DisposeAsync();

        await RecoverConnectionAsync();

        mockBuilder.ConsumerQueueNames.Should().Equal(QueueName);
        CountCalls(nameof(IChannel.QueueDeclareAsync)).Should().Be(1);
    }

    private async Task<IAsyncDisposable> SubscribeAsync()
    {
        var result = await mockBuilder.PubSub.SubscribeAsync<MyMessage>(
            "id", (_, _) => Task.CompletedTask, c => c.WithQueueName(QueueName), TestContext.Current.CancellationToken
        );
        return result;
    }

    private async Task CancelByBrokerAsync()
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = mockBuilder.EventBus.Subscribe((StoppedConsumingEvent _) =>
        {
            stopped.TrySetResult(true);
            return Task.CompletedTask;
        });

        var consumer = mockBuilder.Consumers[^1];
        await consumer.HandleBasicCancelAsync(consumer.ConsumerTags.Single(), TestContext.Current.CancellationToken);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private Task RecoverConnectionAsync() => mockBuilder.EventBus.PublishAsync(
        new ConnectionRecoveredEvent(PersistentConnectionType.Consumer, new AmqpTcpEndpoint())
    );

    private int CountCalls(string method) => mockBuilder.Channels
        .SelectMany(x => x.ReceivedCalls())
        .Count(x => x.GetMethodInfo().Name == method);
}
