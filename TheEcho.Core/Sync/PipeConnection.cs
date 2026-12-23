using System.Threading.Channels;

namespace TheEcho.Core.Sync;

internal sealed class PipeConnection : IAsyncDisposable
{
    private readonly Stream stream;
    private readonly PipeTransportOptions options;
    private readonly Action<string>? log;
    private readonly Channel<Message> outgoing = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private readonly CancellationTokenSource cts = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> tasks = new();
    private long lastReceivedTicks = DateTimeOffset.UtcNow.UtcTicks;
    private int closed;
    private int disposed;
    private Action? onClosed;
    private Func<Message, Task>? onMessage;

    public PipeConnection(Stream stream, PipeTransportOptions options, Action<string>? log = null)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.log = log;
    }

    public string? ContentId { get; set; }

    public bool IsAlive => Volatile.Read(ref this.closed) == 0;

    public Task Completion => this.completion.Task;

    public bool Enqueue(Message message)
    {
        if (!this.IsAlive)
            return false;
        return this.outgoing.Writer.TryWrite(message);
    }

    public void Start(Func<Message, Task> messageHandler, bool sendHeartbeats, Action? closedCallback)
    {
        this.onMessage = messageHandler;
        this.onClosed = closedCallback;
        CancellationToken token = this.cts.Token;
        this.tasks.Add(Task.Run(() => this.ReadLoopAsync(token)));
        this.tasks.Add(Task.Run(() => this.WriteLoopAsync(token)));
        this.tasks.Add(Task.Run(() => this.LivenessLoopAsync(token)));
        if (sendHeartbeats)
            this.tasks.Add(Task.Run(() => this.HeartbeatLoopAsync(token)));
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref this.closed, 1) != 0)
            return;

        this.cts.Cancel();
        this.outgoing.Writer.TryComplete();
        try
        {
            this.stream.Dispose();
        }
        catch
        {
            // Closing a broken pipe can throw; state is already closed.
        }

        this.completion.TrySetResult();
        try
        {
            this.onClosed?.Invoke();
        }
        catch (Exception ex)
        {
            this.log?.Invoke($"Pipe close callback error: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
            return;

        this.Close();
        Task[] pending = this.tasks.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch
            {
                // Individual loops already record errors and cancellation.
            }
        }

        this.cts.Dispose();
    }

    private void Touch() => Interlocked.Exchange(ref this.lastReceivedTicks, DateTimeOffset.UtcNow.UtcTicks);

    private async Task ReadLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                Message? message = await FrameCodec.ReadAsync(this.stream, token).ConfigureAwait(false);
                if (message is null)
                    break;

                this.Touch();
                if (message.Kind == MessageKind.Ping)
                {
                    this.Enqueue(new Message { Kind = MessageKind.Pong });
                    continue;
                }

                if (message.Kind == MessageKind.Pong)
                    continue;

                if (this.onMessage is not null)
                    await this.onMessage(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.log?.Invoke($"Pipe read error: {ex.Message}");
        }
        finally
        {
            this.Close();
        }
    }

    private async Task WriteLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (Message message in this.outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await FrameCodec.WriteAsync(this.stream, message, token).ConfigureAwait(false);
                if (message.Kind == MessageKind.Welcome && !string.IsNullOrEmpty(message.Error))
                {
                    this.Close();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.log?.Invoke($"Pipe write error: {ex.Message}");
        }
        finally
        {
            this.Close();
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(this.options.HeartbeatInterval, token).ConfigureAwait(false);
                this.Enqueue(new Message { Kind = MessageKind.Ping });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LivenessLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(this.options.HeartbeatInterval, token).ConfigureAwait(false);
                long last = Interlocked.Read(ref this.lastReceivedTicks);
                if (DateTimeOffset.UtcNow.UtcTicks - last > this.options.StaleTimeout.Ticks)
                {
                    this.log?.Invoke("Pipe connection stale; closing.");
                    this.Close();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
