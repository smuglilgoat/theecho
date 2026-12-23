namespace TheEcho.Core.Sessions;

public enum StopReason
{
    None,
    TargetReached,
    FailureBudgetExceeded,
    TimeLimitReached,
    ItemCountReached,
}

public readonly record struct StopDecision(StopReason Reason)
{
    public bool ShouldStop => this.Reason != StopReason.None;
}

public sealed record RunCompletion(int CompletedRuns, int TargetRuns, StopDecision Decision);

public static class RunNotificationText
{
    public static string Format(RunCompletion completion)
    {
        string state = completion.Decision.ShouldStop
            ? $"stop condition met ({Describe(completion.Decision.Reason)})"
            : $"stop condition not met ({Math.Max(0, completion.TargetRuns - completion.CompletedRuns)} run(s) remaining)";
        return $"Run {completion.CompletedRuns}/{completion.TargetRuns} completed — {state}.";
    }

    private static string Describe(StopReason reason) => reason switch
    {
        StopReason.TargetReached => "target runs reached",
        StopReason.FailureBudgetExceeded => "failure budget exceeded",
        StopReason.TimeLimitReached => "time limit reached",
        StopReason.ItemCountReached => "item count reached",
        _ => "none",
    };
}

public sealed class StopConditions
{
    public StopConditions(
        int targetRuns,
        int maxConsecutiveFailures = 3,
        TimeSpan? maxDuration = null,
        uint? stopItemId = null,
        int? stopItemCount = null,
        int initialCompletedRuns = 0)
    {
        if (targetRuns < 1)
            throw new ArgumentOutOfRangeException(nameof(targetRuns), "Target runs must be at least 1.");
        if (maxConsecutiveFailures < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveFailures), "Failure budget must be at least 1.");
        if (maxDuration is { } duration && duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxDuration), "Duration must be positive.");
        if (stopItemCount is { } count && count < 1)
            throw new ArgumentOutOfRangeException(nameof(stopItemCount), "Item stop count must be at least 1.");
        if (stopItemCount is not null && (stopItemId is null or 0))
            throw new ArgumentOutOfRangeException(nameof(stopItemId), "Item stop count requires an item id.");
        if (initialCompletedRuns < 0 || initialCompletedRuns > targetRuns)
            throw new ArgumentOutOfRangeException(nameof(initialCompletedRuns), "Initial completed runs must be within target runs.");

        this.TargetRuns = targetRuns;
        this.MaxConsecutiveFailures = maxConsecutiveFailures;
        this.MaxDuration = maxDuration;
        this.StopItemId = stopItemId is 0 ? null : stopItemId;
        this.StopItemCount = stopItemCount;
        this.CompletedRuns = initialCompletedRuns;
    }

    public int TargetRuns { get; }
    public int MaxConsecutiveFailures { get; }
    public TimeSpan? MaxDuration { get; }
    public uint? StopItemId { get; }
    public int? StopItemCount { get; }
    public int CompletedRuns { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }

    public void Start(DateTimeOffset now)
    {
        if (this.StartedAt is not null)
            throw new InvalidOperationException("Stop conditions have already been started.");
        this.StartedAt = now;
    }

    public void RecordCompletedRun()
    {
        this.CompletedRuns++;
        this.ConsecutiveFailures = 0;
    }

    public void RecordFailure() => this.ConsecutiveFailures++;

    public bool IsTimeLimitReached(DateTimeOffset now) =>
        this.MaxDuration is { } max && this.StartedAt is { } start && now - start >= max;

    public StopDecision Evaluate(DateTimeOffset now, int? currentItemCount = null)
    {
        if (this.CompletedRuns >= this.TargetRuns)
            return new StopDecision(StopReason.TargetReached);
        if (this.ConsecutiveFailures >= this.MaxConsecutiveFailures)
            return new StopDecision(StopReason.FailureBudgetExceeded);
        if (this.StopItemCount is { } itemTarget && currentItemCount is { } itemCurrent && itemCurrent >= itemTarget)
            return new StopDecision(StopReason.ItemCountReached);
        if (this.MaxDuration is { } max && this.StartedAt is { } start && now - start >= max)
            return new StopDecision(StopReason.TimeLimitReached);
        return new StopDecision(StopReason.None);
    }
}
