using System.IO.Pipes;

namespace TheEcho.Core.Sync;

/// <summary>
/// Leader-side named-pipe server. Accepts up to MaxFollowers peers, performs the
/// Hello handshake/duplicate/full checks, runs heartbeat/liveness per connection
/// and routes messages by ContentId. All I/O happens on background tasks; the
/// MessageReceived/PeerDisconnected callbacks are invoked from those tasks and
/// should only enqueue work onto the framework pump.
/// </summary>
public sealed class PipeLeaderTransport : IAsyncDisposable
{
    private readonly string pipeName;
    private readonly PipeTransportOptions options;
    private readonly Action<string>? log;
    private readonly object connectionsLock = new();
    private readonly Dictionary<string, PipeConnection> byContentId = new(StringComparer.Ordinal);
    private readonly List<PipeConnection> allConnections = new();
    private readonly HashSet<Task> handlerTasks = new();
    private CancellationTokenSource? cts;
    private Task? acceptTask;
    private bool started;
    private bool disposed;

    public PipeLeaderTransport(string pipeName, PipeTransportOptions? options = null, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        this.pipeName = pipeName;
        this.options = options ?? new PipeTransportOptions();
        this.options.Validate();
        this.log = log;
    }

    public Action<Message>? MessageReceived { get; set; }

    public Action<string>? PeerDisconnected { get; set; }

    public Action<Exception>? TransportError { get; set; }

    public bool IsRunning => !this.disposed && this.cts is { IsCancellationRequested: false };

    public int ActiveConnectionCount
    {
        get
        {
            lock (this.connectionsLock)
                return this.byContentId.Count;
        }
    }

    public string[] ConnectedContentIds
    {
        get
        {
            lock (this.connectionsLock)
                return [.. this.byContentId.Keys];
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (this.disposed)
            throw new ObjectDisposedException(nameof(PipeLeaderTransport));
        if (this.started)
            throw new InvalidOperationException("Pipe leader transport already started.");

        NamedPipeServerStream listener = this.CreateServerStream(first: true);
        this.cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        this.started = true;
        this.acceptTask = Task.Run(() => this.AcceptLoopAsync(listener, this.cts.Token));
        return Task.CompletedTask;
    }

    public bool TrySend(string contentId, Message message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        ArgumentNullException.ThrowIfNull(message);

        PipeConnection? connection;
        lock (this.connectionsLock)
            this.byContentId.TryGetValue(contentId, out connection);

        return connection is not null && connection.Enqueue(message);
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.cts?.Cancel();
        if (this.acceptTask is not null)
        {
            try
            {
                await this.acceptTask.ConfigureAwait(false);
            }
            catch
            {
                // Cancellation/accept loop errors were already reported.
            }
        }

        Task[] handlers;
        lock (this.handlerTasks)
            handlers = [.. this.handlerTasks];
        if (handlers.Length > 0)
        {
            try
            {
                await Task.WhenAll(handlers).ConfigureAwait(false);
            }
            catch
            {
                // Handler exceptions are reported by HandleConnectionAsync.
            }
        }

        PipeConnection[] connections;
        lock (this.connectionsLock)
        {
            connections = [.. this.allConnections];
            this.byContentId.Clear();
        }

        foreach (PipeConnection connection in connections)
            await connection.DisposeAsync().ConfigureAwait(false);

        this.cts?.Dispose();
        this.cts = null;
    }

    private NamedPipeServerStream CreateServerStream(bool first)
    {
        PipeOptions pipeOptions = PipeOptions.Asynchronous;
        if (first)
            pipeOptions |= PipeOptions.FirstPipeInstance;

        return new NamedPipeServerStream(
            this.pipeName,
            PipeDirection.InOut,
            this.options.MaxFollowers + 4,
            PipeTransmissionMode.Byte,
            pipeOptions);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(token).ConfigureAwait(false);
                NamedPipeServerStream connected = listener;

                NamedPipeServerStream? next;
                try
                {
                    next = this.CreateServerStream(first: false);
                }
                catch (Exception ex)
                {
                    this.Report(ex);
                    next = null;
                }

                if (next is null)
                {
                    try
                    {
                        connected.Dispose();
                    }
                    catch
                    {
                        // ignored
                    }

                    break;
                }

                listener = next;
                Task handler = Task.Run(() => this.HandleConnectionAsync(connected, token), CancellationToken.None);
                lock (this.handlerTasks)
                    this.handlerTasks.Add(handler);
                _ = handler.ContinueWith(
                    completed =>
                    {
                        lock (this.handlerTasks)
                            this.handlerTasks.Remove(completed);
                    },
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.Report(ex);
        }
        finally
        {
            try
            {
                listener.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken token)
    {
        try
        {
            Message? first;
            using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                helloCts.CancelAfter(this.options.HelloTimeout);
                try
                {
                    first = await FrameCodec.ReadAsync(stream, helloCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    this.log?.Invoke("Pipe hello timeout.");
                    stream.Dispose();
                    return;
                }
                catch (OperationCanceledException)
                {
                    stream.Dispose();
                    return;
                }
                catch (Exception ex)
                {
                    this.Report(ex);
                    stream.Dispose();
                    return;
                }
            }

            if (first is null)
            {
                stream.Dispose();
                return;
            }

            if (first.Kind != MessageKind.Hello || first.Peer is null || string.IsNullOrWhiteSpace(first.Peer.ContentId))
            {
                await WriteWelcomeErrorAsync(stream, "expected Hello with peer identity", token).ConfigureAwait(false);
                return;
            }

            if (first.Peer.ProtocolVersion != ProtocolConstants.Version)
            {
                await WriteWelcomeErrorAsync(stream, $"unsupported protocol version {first.Peer.ProtocolVersion}", token).ConfigureAwait(false);
                return;
            }

            string contentId = first.Peer.ContentId;
            PipeConnection? connection = null;
            string? reject = null;
            lock (this.connectionsLock)
            {
                if (this.byContentId.ContainsKey(contentId))
                {
                    reject = "duplicate content id";
                }
                else if (this.byContentId.Count >= this.options.MaxFollowers)
                {
                    reject = "group already has three followers";
                }
                else
                {
                    connection = new PipeConnection(stream, this.options, this.log) { ContentId = contentId };
                    this.byContentId[contentId] = connection;
                    this.allConnections.Add(connection);
                }
            }

            if (reject is not null)
            {
                await WriteWelcomeErrorAsync(stream, reject, token).ConfigureAwait(false);
                return;
            }

            PipeConnection accepted = connection!;
            this.DispatchMessage(first);
            accepted.Start(
                message =>
                {
                    this.DispatchMessage(message);
                    return Task.CompletedTask;
                },
                sendHeartbeats: true,
                closedCallback: () => this.OnConnectionClosed(contentId, accepted));
        }
        catch (Exception ex)
        {
            this.Report(ex);
            try
            {
                stream.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    private async Task WriteWelcomeErrorAsync(NamedPipeServerStream stream, string error, CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(this.options.HelloTimeout);
            await FrameCodec.WriteAsync(stream, new Message { Kind = MessageKind.Welcome, Error = error }, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.Report(ex);
        }
        finally
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    private void OnConnectionClosed(string contentId, PipeConnection connection)
    {
        bool removed;
        lock (this.connectionsLock)
        {
            removed = this.byContentId.TryGetValue(contentId, out PipeConnection? current) && ReferenceEquals(current, connection);
            if (removed)
                this.byContentId.Remove(contentId);
        }

        if (!removed || this.disposed)
            return;

        try
        {
            this.PeerDisconnected?.Invoke(contentId);
        }
        catch (Exception ex)
        {
            this.Report(ex);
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

    private void Report(Exception exception) => this.TransportError?.Invoke(exception);
}
