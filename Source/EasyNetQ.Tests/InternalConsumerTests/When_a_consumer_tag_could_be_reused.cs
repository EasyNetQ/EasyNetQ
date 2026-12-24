using EasyNetQ.Consumer;
using EasyNetQ.Tests.Mocking;
using EasyNetQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace EasyNetQ.Tests.InternalConsumerTests;

public sealed class When_a_consumer_tag_could_be_reused : IAsyncLifetime
{
    private readonly Queue firstQueue = new("first", isExclusive: false);
    private readonly Queue secondQueue = new("second", isExclusive: false);
    private readonly MockBuilder mockBuilder = new();
    private readonly InternalConsumer internalConsumer;

    public When_a_consumer_tag_could_be_reused()
    {
        internalConsumer = new InternalConsumer(
            Substitute.For<IServiceProvider>(),
            Substitute.For<ILogger<InternalConsumer>>(),
            new ConsumerConfiguration(
                42,
                new[] { firstQueue, secondQueue }.ToDictionary(
                    x => x,
                    x => new PerQueueConsumerConfiguration(
                        false, x.Name + "Tag", false, new Dictionary<string, object>(), TestContexts.Consumer(x.Name)
                    )
                )
            ),
            mockBuilder.ConsumerConnection,
            Substitute.For<IEventBus>()
        );
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await internalConsumer.DisposeAsync();
        await mockBuilder.DisposeAsync();
    }

    [Fact]
    public async Task Should_recreate_the_channel_when_the_outcome_of_a_consume_is_unknown()
    {
        var faulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internalConsumer.ChannelFaultedAsync += (_, _) =>
        {
            faulted.TrySetResult(true);
            return Task.CompletedTask;
        };
        mockBuilder.NextModel
            .When(x => x.BasicQosAsync(Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(_ => FailConsume(mockBuilder.Channels[0], secondQueue));

        var status = await internalConsumer.StartConsumingAsync(true, CancellationToken.None);
        status.Failed.Should().BeEquivalentTo(new[] { secondQueue });
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        status = await internalConsumer.StartConsumingAsync(false, CancellationToken.None);

        mockBuilder.Channels.Should().HaveCount(2);
        await mockBuilder.Channels[0].Received(1).DisposeAsync();
        status.Started.Should().BeEquivalentTo(new[] { firstQueue, secondQueue });
        status.Failed.Should().BeEmpty();
    }

    [Fact]
    public async Task Should_ignore_the_cancellation_of_a_consumer_that_was_replaced()
    {
        await internalConsumer.StartConsumingAsync(true, CancellationToken.None);
        var replaced = mockBuilder.Consumers[1];

        // Stopping the first queue holds the mutex, so the restart and then the cancellation of the second queue wait behind it
        var cancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mockBuilder.Channels[0]
            .BasicCancelAsync("firstTag", Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(cancel.Task);
        var stop = internalConsumer.StopConsumingAsync(CancellationToken.None);
        var restart = internalConsumer.StartConsumingAsync(false, CancellationToken.None);
        await replaced.HandleChannelShutdownAsync(
            mockBuilder.Channels[0], new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED")
        );
        cancel.SetResult(true);
        await stop;
        await restart;

        var status = await internalConsumer.StartConsumingAsync(false, CancellationToken.None);

        status.Started.Should().BeEmpty();
        status.Active.Should().BeEquivalentTo(new[] { firstQueue, secondQueue });
    }

    private static void FailConsume(IChannel channel, Queue queue) =>
        channel.BasicConsumeAsync(
            queue.Name, Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>()
        ).Returns<Task<string>>(_ => throw new TimeoutException());
}
