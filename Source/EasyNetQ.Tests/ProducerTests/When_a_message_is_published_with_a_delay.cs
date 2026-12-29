using EasyNetQ.Tests.Mocking;
using RabbitMQ.Client;

namespace EasyNetQ.Tests.ProducerTests;

public sealed class When_a_message_is_published_with_a_delay
{
    [Theory]
    [InlineData(5_000, "_00_00_00_05")]
    [InlineData(93_784_000, "_01_02_03_04")]
    [InlineData(300, "_00_00_00_00_300")]
    [InlineData(1_200, "_00_00_00_01_200")]
    [InlineData(1_005, "_00_00_00_01_005")]
    public async Task Should_name_the_delay_queue_and_exchange_after_the_delay(int delayMs, string expectedSuffix)
    {
        await using var mockBuilder = new MockBuilder();

        await FuturePublishAsync(mockBuilder, TimeSpan.FromMilliseconds(delayMs));

        var (queue, ttl) = DeclaredQueues(mockBuilder).Should().ContainSingle().Which;
        queue.Should().EndWith(expectedSuffix);
        ttl.Should().Be(delayMs);
        mockBuilder.PublishedOn(mockBuilder.PublishChannel).Should().ContainSingle().Which.Exchange.Should().EndWith(expectedSuffix);
    }

    [Fact]
    public async Task Should_use_different_queues_for_delays_within_the_same_second()
    {
        await using var mockBuilder = new MockBuilder();

        await FuturePublishAsync(mockBuilder, TimeSpan.FromMilliseconds(1_000));
        await FuturePublishAsync(mockBuilder, TimeSpan.FromMilliseconds(1_200));
        await FuturePublishAsync(mockBuilder, TimeSpan.FromMilliseconds(1_800));

        var queues = DeclaredQueues(mockBuilder);
        queues.Select(x => x.Ttl).Should().Equal(1_000, 1_200, 1_800);
        queues.Select(x => x.Name).Should().OnlyHaveUniqueItems();
    }

    private static Task FuturePublishAsync(MockBuilder mockBuilder, TimeSpan delay)
        => mockBuilder.Scheduler.FuturePublishAsync(new MyMessage { Text = "Hiya!" }, delay, TestContext.Current.CancellationToken);

    private static List<(string? Name, object? Ttl)> DeclaredQueues(MockBuilder mockBuilder) => mockBuilder.Channels
        .SelectMany(x => x.ReceivedCalls())
        .Where(x => x.GetMethodInfo().Name == nameof(IChannel.QueueDeclareAsync))
        .Select(x => x.GetArguments())
        .Select(x => ((string?)x[0], (x[4] as IDictionary<string, object?>)?[Argument.MessageTtl]))
        .ToList();
}
