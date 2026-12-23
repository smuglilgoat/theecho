namespace TheEcho.Core.Sessions;

public enum StopReason
{
    None,
    TargetReached,
    FailureBudgetExceeded,
    TimeLimitReached,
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
        _ => "none",
    };
}

public sealed class StopConditions
{
    public StopConditions(int targetRuns, int maxConsecutiveFailures = 3, TimeSpan? maxDuration = null)
    {
        if (targetRuns < 1)
            throw new ArgumentOutOfRangeException(nameof(targetRuns), "Target runs must be at least 1.");
        if (maxConsecutiveFailures < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveFailures), "Failure budget must be at least 1.");
        if (maxDuration is { } duration && duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxDuration), "Duration must be positive.");

        this.TargetRuns = targetRuns;
        this.MaxConsecutiveFailures = maxConsecutiveFailures;
        this.MaxDuration = maxDuration;
    }

    public int TargetRuns { get; }
    public int MaxConsecutiveFailures { get; }
    public TimeSpan? MaxDuration { get; }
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

    public StopDecision Evaluate(DateTimeOffset now)
    {
        if (this.CompletedRuns >= this.TargetRuns)
            return new StopDecision(StopReason.TargetReached);
        if (this.ConsecutiveFailures >= this.MaxConsecutiveFailures)
            return new StopDecision(StopReason.FailureBudgetExceeded);
        if (this.MaxDuration is { } max && this.StartedAt is { } start && now - start >= max)
            return new StopDecision(StopReason.TimeLimitReached);
        return new StopDecision(StopReason.None);
    }
}
