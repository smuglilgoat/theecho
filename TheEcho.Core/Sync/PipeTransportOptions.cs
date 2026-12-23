namespace TheEcho.Core.Sync;

public sealed class PipeTransportOptions
{
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan StaleTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ReconnectMinDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReconnectMaxDelay { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxFollowers { get; init; } = 3;

    public void Validate()
    {
        if (this.HelloTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(this.HelloTimeout));
        if (this.HeartbeatInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(this.HeartbeatInterval));
        if (this.StaleTimeout <= this.HeartbeatInterval)
            throw new ArgumentOutOfRangeException(nameof(this.StaleTimeout), "StaleTimeout must be greater than HeartbeatInterval.");
        if (this.ConnectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(this.ConnectTimeout));
        if (this.ReconnectMinDelay <= TimeSpan.Zero || this.ReconnectMaxDelay < this.ReconnectMinDelay)
            throw new ArgumentOutOfRangeException(nameof(this.ReconnectMinDelay));
        if (this.MaxFollowers is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(this.MaxFollowers));
    }
}

public static class PipeNames
{
    public const string DefaultGroup = "TheEcho";
    private const int MaxGroupLength = 32;

    public static string ForGroup(string group)
    {
        if (string.IsNullOrWhiteSpace(group))
            throw new ArgumentException("Group name is required.", nameof(group));

        string trimmed = group.Trim();
        if (trimmed.Length > MaxGroupLength)
            throw new ArgumentException($"Group name must be at most {MaxGroupLength} characters.", nameof(group));

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                throw new ArgumentException("Group name may contain only letters, digits, '-' and '_'.", nameof(group));
        }

        return $"TheEcho.{trimmed}";
    }
}

/// <summary>
/// Queue of callbacks posted by transport/background threads and drained on the
/// framework thread. Keeps game/Dalamud work single-threaded.
/// </summary>
public sealed class FrameworkPump
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> queue = new();
    private readonly Action<Exception>? onError;

    public FrameworkPump(Action<Exception>? onError = null) => this.onError = onError;

    public int PendingCount => this.queue.Count;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        this.queue.Enqueue(action);
    }

    public int Drain()
    {
        int executed = 0;
        while (this.queue.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                this.onError?.Invoke(ex);
            }

            executed++;
        }

        return executed;
    }
}
