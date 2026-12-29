using EasyNetQ.Events;
using EasyNetQ.Internals;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace EasyNetQ.Persistent;

/// <inheritdoc />
public class PersistentConnection : IPersistentConnection
{
    private readonly PersistentConnectionType type;
    private readonly ILogger logger;
    private readonly ConnectionConfiguration configuration;
    private readonly IConnectionFactory connectionFactory;
    private readonly IEventBus eventBus;
    private volatile IConnection? initializedConnection;
    private volatile bool disposed;
    private volatile PersistentConnectionStatus status;
    private readonly object mutex = new();
    private Task<IConnection>? connecting;

    /// <summary>
    ///     Creates PersistentConnection
    /// </summary>
    public PersistentConnection(
        PersistentConnectionType type,
        ILogger<IPersistentConnection> logger,
        ConnectionConfiguration configuration,
        IConnectionFactory connectionFactory,
        IEventBus eventBus
    )
    {
        this.type = type;
        this.logger = logger;
        this.configuration = configuration;
        this.connectionFactory = connectionFactory;
        this.eventBus = eventBus;
        status = new PersistentConnectionStatus(type, PersistentConnectionState.NotInitialised);
    }

    public bool IsConnected => initializedConnection is { IsOpen: true };
    /// <inheritdoc />
    public PersistentConnectionStatus Status => status;

    /// <inheritdoc />
    public async Task ConnectAsync()
    {
        if (disposed) throw new ObjectDisposedException(nameof(PersistentConnection));

        var connection = await InitializeConnectionAsync();
        connection.EnsureIsOpen();
    }
    /// <inheritdoc />
    public async Task EnsureConnectedAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) throw new ObjectDisposedException(nameof(PersistentConnection));

        var connection = await InitializeConnectionAsync(cancellationToken);
        connection.EnsureIsOpen();
    }
    /// <inheritdoc />
    public async Task<IChannel> CreateChannelAsync(
        CreateChannelOptions? options = null,
        CancellationToken cancellationToken = default
        )
    {
        if (disposed) throw new ObjectDisposedException(nameof(PersistentConnection));
        var connection = await InitializeConnectionAsync(cancellationToken);
        connection.EnsureIsOpen();
        return await connection.CreateChannelAsync(options, cancellationToken);
    }

    /// <inheritdoc />
    public virtual void Dispose()
    {
        lock (mutex)
        {
            if (disposed) return;
            disposed = true;
        }

        DisposeConnection();
    }

    private Task<IConnection> InitializeConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (initializedConnection is { } connection) return Task.FromResult(connection);

        // Callers share one attempt and its outcome; cancelling a caller stops its wait, not the attempt
        Task<IConnection> attempt;
        TaskCompletionSource<IConnection>? started = null;
        lock (mutex)
        {
            if (disposed) throw new ObjectDisposedException(nameof(PersistentConnection));
            if (initializedConnection is { } established) return Task.FromResult(established);
            if (connecting is null)
            {
                started = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
                connecting = started.Task;
            }
            attempt = connecting;
        }

        if (started is not null)
            _ = CompleteAttemptAsync(started);

        return WaitForAttemptAsync(attempt, cancellationToken);
    }

    private static async Task<IConnection> WaitForAttemptAsync(Task<IConnection> attempt, CancellationToken cancellationToken)
    {
#if NET
        return await attempt.WaitAsync(cancellationToken).ConfigureAwait(false);
#else
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
        {
            if (await Task.WhenAny(attempt, cancelled.Task).ConfigureAwait(false) != attempt)
                throw new OperationCanceledException(cancellationToken);
        }

        return await attempt.ConfigureAwait(false);
#endif
    }

    private async Task CompleteAttemptAsync(TaskCompletionSource<IConnection> attempt)
    {
        try
        {
            attempt.SetResult(await EstablishConnectionAsync().ConfigureAwait(false));
        }
        catch (Exception exception)
        {
            attempt.SetException(exception);
            // every caller may have stopped waiting: reading the exception marks it as observed
            _ = attempt.Task.Exception;
        }
    }

    private async Task<IConnection> EstablishConnectionAsync()
    {
        IConnection connection;
        try
        {
            connection = await CreateConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            status = status.ToDisconnected(exception.Message);
            lock (mutex)
                connecting = null;
            throw;
        }

        bool disposedMeanwhile;
        lock (mutex)
        {
            connecting = null;
            disposedMeanwhile = disposed;
            if (!disposedMeanwhile)
            {
                initializedConnection = connection;
                status = status.ToConnected();
            }
        }

        if (disposedMeanwhile)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(PersistentConnection));
        }

        logger.ConnectionEstablished(type, connection.Endpoint.HostName, connection.Endpoint.Port);
        await eventBus.PublishAsync(new ConnectionCreatedEvent(type, connection.Endpoint)).ConfigureAwait(false);
        return connection;
    }

    private async Task<IConnection> CreateConnectionAsync(CancellationToken cancellationToken)
    {
        var endpoints = configuration.Hosts.Select(x =>
        {
            var ssl = !x.Ssl.Enabled && configuration.Ssl.Enabled
                ? NewSslForHost(configuration.Ssl, x.Host)
                : x.Ssl;
            return new AmqpTcpEndpoint(x.Host, x.Port, ssl);
        }).ToList();

        if (await connectionFactory.CreateConnectionAsync(endpoints, cancellationToken) is not IConnection connection)
            // review this: the return type is IConnection, so this code is practically unreachable, check with pliner
            throw new NotSupportedException("Non-recoverable connection is not supported");

        connection.ConnectionShutdownAsync += OnConnectionShutdown;
        connection.ConnectionBlockedAsync += OnConnectionBlocked;
        connection.ConnectionUnblockedAsync += OnConnectionUnblocked;
        connection.RecoverySucceededAsync += OnConnectionRecovered;
        connection.ConnectionRecoveryErrorAsync += OnConnectionRecoveryError;
        connection.CallbackExceptionAsync += OnCallbackException;

        return connection;
    }

    private void DisposeConnection()
    {
        var connection = Interlocked.Exchange(ref initializedConnection, null);
        if (connection is null) return;
        // We previously agreed to dispose firstly and then unsubscribe from events so as not to lose logs.
        // These works only for connection.RecoverySucceeded -= OnConnectionRecovered;, for other events
        // it's prohibited to unsubscribe from them after a connection disposal. There are good news though:
        // these events handlers (except RecoverySucceeded one) are nullified on IConnection.Dispose.
        connection.RecoverySucceededAsync -= OnConnectionRecovered;
        connection.Dispose();

        status = status.ToUnknown();
    }

    private async Task OnConnectionRecovered(object sender, AsyncEventArgs e)
    {
        status = status.ToConnected();
        var connection = (IConnection)sender;
        logger.ConnectionRecovered(type, connection.Endpoint.HostName, connection.Endpoint.Port);
        await eventBus.PublishAsync(new ConnectionRecoveredEvent(type, connection.Endpoint));
        await eventBus.PublishAsync(new ConnectionRestoredEvent(type));
    }

    private async Task OnConnectionRecoveryError(object sender, ConnectionRecoveryErrorEventArgs e)
    {
        logger.ConnectionRecoveryError(e.Exception, type);
        await eventBus.PublishAsync(new ConnectionRecoveryErrorEvent(type, e.Exception));
    }

    private async Task OnCallbackException(object sender, CallbackExceptionEventArgs e)
    {
        logger.ConnectionCallbackError(e.Exception, type);
        await eventBus.PublishAsync(new ConnectionCallbackErrorEvent(type, e.Exception));
    }

    private async Task OnConnectionShutdown(object sender, ShutdownEventArgs e)
    {
        status = status.ToDisconnected(e.ToString());
        var connection = (IConnection)sender;
        if (e.Initiator == ShutdownInitiator.Application)
            logger.ConnectionClosed(type, connection.Endpoint.HostName, connection.Endpoint.Port);
        else
            logger.ConnectionDisconnected(e.Cause as Exception, type, connection.Endpoint.HostName, connection.Endpoint.Port, e.ReplyText);
        await eventBus.PublishAsync(new ConnectionDisconnectedEvent(type, connection.Endpoint, e.ReplyText));
    }

    private async Task OnConnectionBlocked(object sender, ConnectionBlockedEventArgs e)
    {
        logger.ConnectionBlocked(type, e.Reason);
        await eventBus.PublishAsync(new ConnectionBlockedEvent(type, e.Reason ?? "Unknown reason"));
    }

    private async Task OnConnectionUnblocked(object sender, AsyncEventArgs e)
    {
        logger.ConnectionUnblocked(type);
        await eventBus.PublishAsync(new ConnectionUnblockedEvent(type));
    }

    private static SslOption NewSslForHost(SslOption option, string host) =>
        new()
        {
            Certs = option.Certs,
            AcceptablePolicyErrors = option.AcceptablePolicyErrors,
            CertPassphrase = option.CertPassphrase,
            CertPath = option.CertPath,
            CertificateSelectionCallback = option.CertificateSelectionCallback,
            CertificateValidationCallback = option.CertificateValidationCallback,
            CheckCertificateRevocation = option.CheckCertificateRevocation,
            Enabled = option.Enabled,
            ServerName = string.IsNullOrEmpty(option.ServerName) ? host : option.ServerName,
            Version = option.Version,
        };
}
