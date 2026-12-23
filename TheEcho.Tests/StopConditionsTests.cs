using TheEcho.Core.Sessions;

namespace TheEcho.Tests;

public sealed class StopConditionsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 0)]
    public void Constructor_InvalidArguments_Throws(int target, int failures)
    {
        Assert.ThrowsAny<ArgumentException>(() => new StopConditions(target, failures));
    }

    [Fact]
    public void Constructor_NonPositiveDuration_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StopConditions(1, maxDuration: TimeSpan.Zero));
    }

    [Fact]
    public void Evaluate_TargetReached_Stops()
    {
        var stop = new StopConditions(2);
        stop.Start(Start);

        Assert.False(stop.Evaluate(Start).ShouldStop);
        stop.RecordCompletedRun();
        Assert.False(stop.Evaluate(Start).ShouldStop);
        stop.RecordCompletedRun();

        Assert.Equal(StopReason.TargetReached, stop.Evaluate(Start).Reason);
        Assert.Equal(2, stop.CompletedRuns);
    }

    [Fact]
    public void RecordCompletedRun_ResetsConsecutiveFailures()
    {
        var stop = new StopConditions(2, maxConsecutiveFailures: 2);
        stop.Start(Start);
        stop.RecordFailure();
        stop.RecordCompletedRun();
        stop.RecordFailure();

        Assert.Equal(1, stop.ConsecutiveFailures);
        Assert.False(stop.Evaluate(Start).ShouldStop);
        stop.RecordFailure();
        Assert.Equal(StopReason.FailureBudgetExceeded, stop.Evaluate(Start).Reason);
    }

    [Fact]
    public void Evaluate_FailureBudgetExceeded_Stops()
    {
        var stop = new StopConditions(5, maxConsecutiveFailures: 2);
        stop.Start(Start);
        stop.RecordFailure();
        Assert.False(stop.Evaluate(Start).ShouldStop);
        stop.RecordFailure();

        Assert.Equal(StopReason.FailureBudgetExceeded, stop.Evaluate(Start).Reason);
    }

    [Fact]
    public void Evaluate_TimeLimitReached_Stops()
    {
        var stop = new StopConditions(1, maxDuration: TimeSpan.FromMinutes(10));
        Assert.False(stop.Evaluate(Start).ShouldStop); // not started -> no time limit
        stop.Start(Start);

        Assert.False(stop.Evaluate(Start.AddMinutes(9)).ShouldStop);
        Assert.Equal(StopReason.TimeLimitReached, stop.Evaluate(Start.AddMinutes(10)).Reason);
    }

    [Fact]
    public void Evaluate_ItemCountReached_Stops()
    {
        var stop = new StopConditions(5, stopItemId: 28, stopItemCount: 3);
        stop.Start(Start);

        Assert.False(stop.Evaluate(Start, 2).ShouldStop);
        Assert.Equal(StopReason.ItemCountReached, stop.Evaluate(Start, 3).Reason);
    }

    [Fact]
    public void Constructor_InitialCompletedRuns_ResumesRemainingTarget()
    {
        var stop = new StopConditions(3, initialCompletedRuns: 2);
        stop.Start(Start);
        Assert.Equal(2, stop.CompletedRuns);
        Assert.False(stop.Evaluate(Start).ShouldStop);
        stop.RecordCompletedRun();
        Assert.Equal(StopReason.TargetReached, stop.Evaluate(Start).Reason);
    }

    [Fact]
    public void Start_CalledTwice_Throws()
    {
        var stop = new StopConditions(1);
        stop.Start(Start);
        Assert.Throws<InvalidOperationException>(() => stop.Start(Start));
    }

    [Fact]
    public void RunNotificationText_DescribesStopConditionState()
    {
        string continuing = RunNotificationText.Format(
            new RunCompletion(1, 3, new StopDecision(StopReason.None)));
        Assert.Contains("Run 1/3 completed", continuing);
        Assert.Contains("not met", continuing);
        Assert.Contains("2 run(s) remaining", continuing);

        string stopped = RunNotificationText.Format(
            new RunCompletion(3, 3, new StopDecision(StopReason.TargetReached)));
        Assert.Contains("Run 3/3 completed", stopped);
        Assert.Contains("met", stopped);
        Assert.Contains("target runs reached", stopped);

        string failed = RunNotificationText.Format(
            new RunCompletion(1, 5, new StopDecision(StopReason.FailureBudgetExceeded)));
        Assert.Contains("failure budget exceeded", failed);

        string item = RunNotificationText.Format(
            new RunCompletion(1, 5, new StopDecision(StopReason.ItemCountReached)));
        Assert.Contains("item count reached", item);
    }
}
