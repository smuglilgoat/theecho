using System.IO.Pipes;

namespace TheEcho.Core.Sync;

/// <summary>
/// Follower-side pipe client. Connects to the leader pipe, sends Hello on every
/// connection, reconnects with backoff, and runs the same framing/heartbeat
/// machinery. Callbacks run on background tasks and should enqueue onto the
/// framework pump.
/// </summary>
public sealed class PipeFollowerTransport : IAsyncDisposable
{
    private readonly string pipeName;
    private readonly Func<Message> helloFactory;
    private readonly PipeTransportOptions options;
    private readonly Action<string>? log;
    private readonly object gate = new();
    private CancellationTokenSource? stopCts;
    private Task? loopTask;
    private PipeConnection? currentConnection;
    private bool started;
    private bool disposed;

    public PipeFollowerTransport(
        string pipeName,
        Func<Message> helloFactory,
        PipeTransportOptions? options = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        this.pipeName = pipeName;
        this.helloFactory = helloFactory ?? throw new ArgumentNullException(nameof(helloFactory));
        this.options = options ?? new PipeTransportOptions();
        this.options.Validate();
        this.log = log;
    }

    public Action<Message>? MessageReceived { get; set; }

    public Action<bool>? ConnectionChanged { get; set; }

    public Action<Exception>? TransportError { get; set; }

    public string? LastError { get; private set; }

    public bool IsConnected
    {
        get
        {
            lock (this.gate)
                return this.currentConnection is { IsAlive: true };
        }
    }

    public void Start()
    {
        if (this.disposed)
            throw new ObjectDisposedException(nameof(PipeFollowerTransport));
        if (this.started)
            throw new InvalidOperationException("Pipe follower transport already started.");

        this.started = true;
        this.stopCts = new CancellationTokenSource();
        CancellationToken token = this.stopCts.Token;
        this.loopTask = Task.Run(() => this.RunLoopAsync(token), token);
    }

    public bool TrySend(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        PipeConnection? connection;
        lock (this.gate)
            connection = this.currentConnection;

        return connection is not null && connection.Enqueue(message);
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.stopCts?.Cancel();

        PipeConnection? connection;
        lock (this.gate)
            connection = this.currentConnection;

        connection?.Close();

        if (this.loopTask is not null)
        {
            try
            {
                await this.loopTask.ConfigureAwait(false);
            }
            catch
            {
                // Loop errors are reported and stop/retry by design.
            }
        }

        lock (this.gate)
            connection = this.currentConnection;

        if (connection is not null)
            await connection.DisposeAsync().ConfigureAwait(false);

        this.stopCts?.Dispose();
        this.stopCts = null;
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        TimeSpan delay = this.options.ReconnectMinDelay;

        while (!token.IsCancellationRequested)
        {
            bool connected = false;
            PipeConnection? connection = null;
            NamedPipeClientStream? stream = null;

            try
            {
                stream = new NamedPipeClientStream(".", this.pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connectCts.CancelAfter(this.options.ConnectTimeout);
                    await stream.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }

                connection = new PipeConnection(stream, this.options, this.log);
                PipeConnection localConnection = connection;
                localConnection.Start(
                    message =>
                    {
                        if (message.Kind == MessageKind.Welcome && !string.IsNullOrEmpty(message.Error))
                            this.LastError = message.Error;
                        this.DispatchMessage(message);
                        return Task.CompletedTask;
                    },
                    sendHeartbeats: false,
                    closedCallback: null);

                lock (this.gate)
                    this.currentConnection = localConnection;

                Message hello = this.helloFactory();
                if (!localConnection.Enqueue(hello))
                    throw new IOException("Failed to enqueue Hello.");

                connected = true;
                this.LastError = null;
                this.NotifyConnectionChanged(true);

                await localConnection.Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                this.LastError = "Connect timed out.";
            }
            catch (Exception ex)
            {
                this.LastError = ex.Message;
                this.Report(ex);
            }
            finally
            {
                lock (this.gate)
                {
                    if (ReferenceEquals(this.currentConnection, connection))
                        this.currentConnection = null;
                }

                if (connection is not null)
                    await connection.DisposeAsync().ConfigureAwait(false);
                else
                    stream?.Dispose();

                if (connected)
                {
                    delay = this.options.ReconnectMinDelay;
                    this.NotifyConnectionChanged(false);
                }
            }

            if (token.IsCancellationRequested)
                break;

            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!connected)
            {
                double nextMs = Math.Min(delay.TotalMilliseconds * 2, this.options.ReconnectMaxDelay.TotalMilliseconds);
                delay = TimeSpan.FromMilliseconds(nextMs);
            }
        }
    }

    private void DispatchMessage(Message message)
    {
        try
        {
            this.MessageReceived?.Invoke(message);
        }
        catch (Exception ex)
        {
            this.Report(ex);
        }
    }

    private void NotifyConnectionChanged(bool connected)
    {
        try
        {
            this.ConnectionChanged?.Invoke(connected);
        }
        catch (Exception ex)
        {
            this.Report(ex);
        }
    }

    private void Report(Exception exception) => this.TransportError?.Invoke(exception);
}
