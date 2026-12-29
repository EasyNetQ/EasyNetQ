using EasyNetQ.ConnectionString;
using EasyNetQ.Persistent;
using EasyNetQ.Tests.Mocking;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace EasyNetQ.Tests;

public class PersistentConnectionTests
{
    [Fact]
    public async Task Should_fail_if_connect_failed()
    {
        await using var mockBuilder = new MockBuilder();
#pragma warning disable IDISP004
        mockBuilder.ConnectionFactory.CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None)
#pragma warning restore IDISP004
            .Returns(Task.FromException<IConnection>(new Exception("Test")));

        using var connection = new PersistentConnection(
            PersistentConnectionType.Producer,
            Substitute.For<ILogger<IPersistentConnection>>(),
            new ConnectionConfiguration(),
            mockBuilder.ConnectionFactory,
            mockBuilder.EventBus
        );

        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        await Assert.ThrowsAsync<Exception>(async () => await connection.EnsureConnectedAsync(CancellationToken.None));

        connection.Status.State.Should().Be(PersistentConnectionState.Disconnected);
        await mockBuilder.ConnectionFactory.Received().CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task Should_connect()
    {
        await using var mockBuilder = new MockBuilder();
        using var connection = new PersistentConnection(
            PersistentConnectionType.Producer,
            Substitute.For<ILogger<IPersistentConnection>>(),
            new ConnectionConfiguration(),
            mockBuilder.ConnectionFactory,
            mockBuilder.EventBus
        );

        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        await connection.EnsureConnectedAsync(CancellationToken.None);

        connection.Status.State.Should().Be(PersistentConnectionState.Connected);
        await mockBuilder.ConnectionFactory.Received(1).CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task Should_be_not_connected_if_connection_not_established()
    {
        await using var mockBuilder = new MockBuilder();
#pragma warning disable IDISP004 // Don't ignore created IDisposable
        mockBuilder.ConnectionFactory.CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None)
#pragma warning restore IDISP004 // Don't ignore created IDisposable
            .Returns(Task.FromException<IConnection>(new Exception("Test")));

        using var connection = new PersistentConnection(
            PersistentConnectionType.Producer,
            Substitute.For<ILogger<IPersistentConnection>>(),
            new ConnectionConfiguration(),
            mockBuilder.ConnectionFactory,
            mockBuilder.EventBus
        );

        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        await Assert.ThrowsAsync<Exception>(async () =>
           {
               using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
           });

        connection.Status.State.Should().Be(PersistentConnectionState.Disconnected);
        await mockBuilder.ConnectionFactory.Received().CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task Should_establish_connection_when_persistent_connection_created()
    {
        await using var mockBuilder = new MockBuilder();
        using var connection = new PersistentConnection(
            PersistentConnectionType.Producer,
            Substitute.For<ILogger<IPersistentConnection>>(),
            new ConnectionConfiguration(),
            mockBuilder.ConnectionFactory,
            mockBuilder.EventBus
        );

        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);

        connection.Status.State.Should().Be(PersistentConnectionState.Connected);
        await mockBuilder.ConnectionFactory.Received(1).CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task Should_pass_ssl_servername_the_same_as_hostname()
    {
        var config = new ConnectionStringParser().Parse("host=test-host:5671;ssl=true");

        await using var mockBuilder = new MockBuilder();
        using var connection = new PersistentConnection(
            PersistentConnectionType.Producer,
            Substitute.For<ILogger<IPersistentConnection>>(),
            config,
            mockBuilder.ConnectionFactory,
            mockBuilder.EventBus
        );

        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);

        await mockBuilder.ConnectionFactory.Received(1)
            .CreateConnectionAsync(Arg.Is<IList<AmqpTcpEndpoint>>(eps => eps.Single().Ssl.ServerName == eps.Single().HostName), cancellationToken: CancellationToken.None);

        connection.Status.State.Should().Be(PersistentConnectionState.Connected);
    }

    [Fact]
    public async Task Should_wait_for_a_slow_connect_started_by_another_caller()
    {
        await using var mockBuilder = new MockBuilder();
        var connect = SetupPendingConnect(mockBuilder);
        using var connection = CreateConnection(mockBuilder);

        var first = connection.ConnectAsync();
        var second = connection.ConnectAsync();
        // the lock used to be given up after 5 seconds
        await Task.WhenAny(first, second, Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken));
        connect.SetResult(mockBuilder.Connection);

        await first;
        await second;
        connection.Status.State.Should().Be(PersistentConnectionState.Connected);
        CountConnects(mockBuilder).Should().Be(1);
    }

    [Fact]
    public async Task Should_stop_waiting_when_cancelled_and_keep_connecting()
    {
        await using var mockBuilder = new MockBuilder();
        var connect = SetupPendingConnect(mockBuilder);
        using var connection = CreateConnection(mockBuilder);
        using var cts = new CancellationTokenSource();

        var cancelled = connection.EnsureConnectedAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelled.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
        );
        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);

        var next = connection.ConnectAsync();
        connect.SetResult(mockBuilder.Connection);
        await next;
        CountConnects(mockBuilder).Should().Be(1);
    }

    [Fact]
    public async Task Should_fail_all_waiting_callers_with_the_connect_error_and_connect_again_on_the_next_call()
    {
        await using var mockBuilder = new MockBuilder();
        var connect = SetupPendingConnect(mockBuilder);
        using var connection = CreateConnection(mockBuilder);

        var first = connection.ConnectAsync();
        var second = connection.ConnectAsync();
        connect.SetException(new InvalidOperationException("unreachable"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        CountConnects(mockBuilder).Should().Be(1);
        connection.Status.State.Should().Be(PersistentConnectionState.Disconnected);

        SetupPendingConnect(mockBuilder).SetResult(mockBuilder.Connection);
        await connection.ConnectAsync();
        connection.Status.State.Should().Be(PersistentConnectionState.Connected);
    }

    [Fact]
    public async Task Should_close_a_connection_established_after_dispose()
    {
        await using var mockBuilder = new MockBuilder();
        var connect = SetupPendingConnect(mockBuilder);
        using var established = Substitute.For<IConnection>();
        established.IsOpen.Returns(true);
        established.Endpoint.Returns(new AmqpTcpEndpoint("localhost"));
        using var connection = CreateConnection(mockBuilder);

        var connecting = connection.ConnectAsync();
        connection.Dispose();
        connect.SetResult(established);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => connecting);
        await established.Received(1).DisposeAsync();
        connection.Status.State.Should().Be(PersistentConnectionState.NotInitialised);
    }

    private static PersistentConnection CreateConnection(MockBuilder mockBuilder) => new(
        PersistentConnectionType.Producer,
        Substitute.For<ILogger<IPersistentConnection>>(),
        new ConnectionConfiguration(),
        mockBuilder.ConnectionFactory,
        mockBuilder.EventBus
    );

    private static TaskCompletionSource<IConnection> SetupPendingConnect(MockBuilder mockBuilder)
    {
        var connect = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable IDISP004
        mockBuilder.ConnectionFactory.CreateConnectionAsync(Arg.Any<IList<AmqpTcpEndpoint>>(), Arg.Any<CancellationToken>()).Returns(connect.Task);
#pragma warning restore IDISP004
        return connect;
    }

    private static int CountConnects(MockBuilder mockBuilder) => mockBuilder.ConnectionFactory
        .ReceivedCalls()
        .Count(x => x.GetMethodInfo().Name == nameof(IConnectionFactory.CreateConnectionAsync));
}
