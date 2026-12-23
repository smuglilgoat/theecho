using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

internal sealed class ManualClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    public DateTimeOffset GetNow() => this.Now;

    public void Advance(TimeSpan by) => this.Now += by;
}

internal sealed class FakeLeaderHost : ILeaderHost
{
    public List<(string ContentId, Message Message)> SentToFollowers { get; } = [];
    public List<LeaderAction> Actions { get; } = [];
    public Func<string, Message, Task>? OnSendToFollower { get; set; }
    public Func<LeaderAction, SessionConfig?, Task>? OnAction { get; set; }

    public Task SendToFollowerAsync(string contentId, Message message, CancellationToken cancellationToken = default)
    {
        this.SentToFollowers.Add((contentId, message));
        return this.OnSendToFollower?.Invoke(contentId, message) ?? Task.CompletedTask;
    }

    public Task OnLeaderActionAsync(LeaderAction action, SessionConfig? config, CancellationToken cancellationToken = default)
    {
        this.Actions.Add(action);
        return this.OnAction?.Invoke(action, config) ?? Task.CompletedTask;
    }
}

internal sealed class FakeFollowerHost : IFollowerHost
{
    public List<Message> SentToLeader { get; } = [];
    public List<(FollowerAction Action, SessionConfig? Config, Command? Command)> Actions { get; } = [];
    public Func<Message, Task>? OnSendToLeader { get; set; }
    public Func<FollowerAction, SessionConfig?, Command?, Task>? OnAction { get; set; }

    public Task SendToLeaderAsync(Message message, CancellationToken cancellationToken = default)
    {
        this.SentToLeader.Add(message);
        return this.OnSendToLeader?.Invoke(message) ?? Task.CompletedTask;
    }

    public Task OnActionAsync(
        FollowerAction action,
        SessionConfig? config,
        Command? command,
        CancellationToken cancellationToken = default)
    {
        this.Actions.Add((action, config, command));
        return this.OnAction?.Invoke(action, config, command) ?? Task.CompletedTask;
    }
}

internal static class TestData
{
    public static PeerInfo Peer(string cid, string? name = null) => new()
    {
        ProtocolVersion = ProtocolConstants.Version,
        ContentId = cid,
        Name = name ?? cid,
        WorldId = 1,
    };

    public static StateReport Ready(string[] party, string leaderCid) => new()
    {
        Phase = LocalPhase.Ready,
        AutoDutyStopped = true,
        PartyMemberCids = party,
        PartyLeaderCid = leaderCid,
    };

    public static StateReport InDuty() => new()
    {
        Phase = LocalPhase.InDuty,
        Territory = 1044,
        DutyStarted = true,
        AutoDutyStopped = false,
    };

    public static StateReport Navigating() => new()
    {
        Phase = LocalPhase.Navigating,
        Territory = 1044,
        DutyStarted = true,
        AutoDutyNavigating = true,
        AutoDutyStopped = false,
    };

    public static StateReport CompletedDuty() => new()
    {
        Phase = LocalPhase.Navigating,
        Territory = 1044,
        DutyStarted = true,
        AutoDutyNavigating = true,
        DutyCompleted = true,
        AutoDutyStopped = false,
    };

    public static StateReport LeftDuty() => new()
    {
        Phase = LocalPhase.Stopped,
        Territory = 100,
        AutoDutyStopped = true,
    };

    public static StateReport Stopped() => new()
    {
        Phase = LocalPhase.Stopped,
        AutoDutyStopped = true,
    };
}
