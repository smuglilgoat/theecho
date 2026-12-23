using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class FollowerSessionTests
{
    private static (FollowerSession Session, FakeFollowerHost Host) Create()
    {
        var host = new FakeFollowerHost();
        return (new FollowerSession(TestData.Peer("f1"), host), host);
    }

    private static SessionConfig Config() => new()
    {
        DutyTerritory = 1044,
        TargetRuns = 1,
        LeaderCid = "leader",
        ExpectedPartyCids = ["leader", "f1", "f2", "f3"],
    };

    [Fact]
    public void CreateHello_ContainsPeerAndSender()
    {
        var (session, _) = Create();
        Message hello = session.CreateHello();

        Assert.Equal(MessageKind.Hello, hello.Kind);
        Assert.Equal("f1", hello.SenderCid);
        Assert.Equal("f1", hello.Peer!.ContentId);
        Assert.Equal(ProtocolConstants.Version, hello.Peer.ProtocolVersion);
    }

    [Fact]
    public async Task ReceiveWelcome_Connected_OrFaulted()
    {
        var (session, _) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        Assert.Equal(LocalPhase.Connected, session.Phase);

        var (rejected, _) = Create();
        await rejected.ReceiveAsync(new Message { Kind = MessageKind.Welcome, Error = "group full" });
        Assert.Equal(LocalPhase.Faulted, rejected.Phase);
        Assert.Equal("group full", rejected.LatestReport!.Error);

        var leader = TestData.Peer("leader", "Leader");
        var (withLeader, _) = Create();
        await withLeader.ReceiveAsync(new Message { Kind = MessageKind.Welcome, Peer = leader });
        Assert.Equal(LocalPhase.Connected, withLeader.Phase);
        Assert.Equal("leader", withLeader.LeaderPeer!.ContentId);
    }

    [Fact]
    public async Task ReceiveWelcome_RecoversFromFaultedState()
    {
        var (session, _) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome, Error = "group already has three followers" });
        Assert.Equal(LocalPhase.Faulted, session.Phase);

        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome, Peer = TestData.Peer("leader") });

        Assert.Equal(LocalPhase.Connected, session.Phase);
        Assert.Null(session.LatestReport!.Error);
        Assert.Equal("leader", session.LeaderPeer!.ContentId);
    }

    [Fact]
    public async Task Arm_RequiresConnectedAndReportsArmed()
    {
        var (session, host) = Create();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ArmAsync());

        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        await session.ArmAsync();

        Assert.Equal(LocalPhase.Armed, session.Phase);
        Message report = Assert.Single(host.SentToLeader);
        Assert.Equal(MessageKind.StateReport, report.Kind);
        Assert.Equal(LocalPhase.Armed, report.State!.Phase);
    }

    [Fact]
    public async Task SessionConfig_AppliesConfig_AcksAndRequestsPrepare()
    {
        var (session, host) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        await session.ArmAsync();
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.SessionConfig,
            SenderCid = "leader",
            SessionId = "s1",
            CommandId = "config-1",
            Config = Config(),
        });

        Assert.Equal("s1", session.SessionId);
        Assert.Equal(LocalPhase.Preparing, session.Phase);
        Assert.Equal(1, session.Config!.TargetRuns);
        Assert.Equal(MessageKind.Ack, host.SentToLeader[0].Kind);
        Assert.True(host.SentToLeader[0].Ack!.Success);
        Assert.Equal("config-1", host.SentToLeader[0].CommandId);
        Assert.Single(host.Actions);
        Assert.Equal(FollowerAction.Prepare, host.Actions[0].Action);
    }

    [Fact]
    public async Task SessionConfig_Duplicate_ResendsAckWithoutSecondAction()
    {
        var (session, host) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        var config = new Message
        {
            Kind = MessageKind.SessionConfig,
            SessionId = "s1",
            CommandId = "config-1",
            Config = Config(),
        };
        await session.ReceiveAsync(config);
        host.SentToLeader.Clear();
        host.Actions.Clear();

        await session.ReceiveAsync(config);

        Assert.Empty(host.Actions);
        Assert.Single(host.SentToLeader);
        Assert.True(host.SentToLeader[0].Ack!.Success);
    }

    [Fact]
    public async Task SessionConfig_NewSessionWhileReady_Rejected()
    {
        var (session, host) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        await session.ReceiveAsync(new Message { Kind = MessageKind.SessionConfig, SessionId = "s1", CommandId = "c1", Config = Config() });
        await session.ReportPreflightResultAsync(true);
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.SessionConfig,
            SessionId = "s2",
            CommandId = "c2",
            Config = Config(),
        });

        Assert.Equal("s1", session.SessionId);
        Assert.Single(host.SentToLeader);
        Assert.False(host.SentToLeader[0].Ack!.Success);
    }

    [Fact]
    public async Task Command_StaleSession_RejectedWithoutAction()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.Actions.Clear();
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Command,
            SessionId = "old-session",
            CommandId = "cmd-1",
            Command = new Command { Type = CommandType.AcceptQueue },
        });

        Assert.Empty(host.Actions);
        Message ack = Assert.Single(host.SentToLeader);
        Assert.False(ack.Ack!.Success);
        Assert.Equal("stale session", ack.Ack.Detail);
        Assert.Equal("old-session", ack.SessionId);
    }

    [Theory]
    [InlineData(CommandType.FormParty, FollowerAction.FormParty, LocalPhase.Ready)]
    [InlineData(CommandType.AcceptQueue, FollowerAction.AcceptQueue, LocalPhase.Queuing)]
    [InlineData(CommandType.StartNavigation, FollowerAction.StartNavigation, LocalPhase.StartingNavigation)]
    [InlineData(CommandType.Stop, FollowerAction.Stop, LocalPhase.Stopping)]
    public async Task Command_MapsActionAndPhase(CommandType type, FollowerAction action, LocalPhase expectedPhase)
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        await session.ReportPreflightResultAsync(true);
        host.Actions.Clear();
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Command,
            SessionId = "s1",
            CommandId = "cmd-1",
            Command = new Command { Type = type, RunNumber = 1 },
        });

        Assert.Equal(expectedPhase, session.Phase);
        (FollowerAction Action, SessionConfig? Config, Command? Command) recorded = Assert.Single(host.Actions);
        Assert.Equal(action, recorded.Action);
        Assert.Equal(1, recorded.Command!.RunNumber);
        Message ack = Assert.Single(host.SentToLeader);
        Assert.Equal(MessageKind.Ack, ack.Kind);
        Assert.True(ack.Ack!.Success);
    }

    [Fact]
    public async Task Command_DuplicateCommandId_ReplaysAckWithoutRepeatAction()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        await session.ReportPreflightResultAsync(true);
        var command = new Message
        {
            Kind = MessageKind.Command,
            SessionId = "s1",
            CommandId = "cmd-1",
            Command = new Command { Type = CommandType.AcceptQueue },
        };
        await session.ReceiveAsync(command);
        host.Actions.Clear();
        host.SentToLeader.Clear();

        await session.ReceiveAsync(command);

        Assert.Empty(host.Actions);
        Message ack = Assert.Single(host.SentToLeader);
        Assert.Equal("cmd-1", ack.CommandId);
        Assert.True(ack.Ack!.Success);
    }

    [Fact]
    public async Task Command_MissingCommandId_AcksFailure()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Command,
            SessionId = "s1",
            Command = new Command { Type = CommandType.Stop },
        });

        Message ack = Assert.Single(host.SentToLeader);
        Assert.False(ack.Ack!.Success);
    }

    [Fact]
    public async Task ReportPreflightResult_SetsReadyOrFaultedAndIncludesSession()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();

        await session.ReportPreflightResultAsync(false, "AutoDuty missing");

        Assert.Equal(LocalPhase.Faulted, session.Phase);
        Message report = Assert.Single(host.SentToLeader);
        Assert.Equal("s1", report.SessionId);
        Assert.Equal(LocalPhase.Faulted, report.State!.Phase);
        Assert.Equal("AutoDuty missing", report.State.Error);

        await session.ReportPreflightResultAsync(true);
        Assert.Equal(LocalPhase.Ready, session.Phase);
        Assert.Null(host.SentToLeader[^1].State!.Error);
    }

    [Fact]
    public async Task Ping_RepliesPong()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();

        await session.ReceiveAsync(new Message { Kind = MessageKind.Ping });

        Message pong = Assert.Single(host.SentToLeader);
        Assert.Equal(MessageKind.Pong, pong.Kind);
        Assert.Equal("s1", pong.SessionId);
    }

    [Fact]
    public async Task SessionConfig_BeforeWelcome_RejectedWithoutAction()
    {
        var (session, host) = Create();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.SessionConfig,
            SessionId = "s1",
            CommandId = "c1",
            Config = Config(),
        });

        Assert.Equal(LocalPhase.Disconnected, session.Phase);
        Assert.Empty(host.Actions);
        Message ack = Assert.Single(host.SentToLeader);
        Assert.False(ack.Ack!.Success);
        Assert.Equal("not connected", ack.Ack.Detail);
    }

    [Fact]
    public async Task Command_UnknownType_AcksFailureWithoutAction()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();
        host.Actions.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Command,
            SessionId = "s1",
            CommandId = "c1",
            Command = new Command { Type = (CommandType)999 },
        });

        Assert.Empty(host.Actions);
        Message ack = Assert.Single(host.SentToLeader);
        Assert.False(ack.Ack!.Success);
        Assert.Equal("unknown command", ack.Ack.Detail);
    }

    [Fact]
    public async Task Arm_UsesProvidedReportWithPreflightChecks()
    {
        var (session, host) = Create();
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        host.SentToLeader.Clear();

        await session.ArmAsync(new StateReport
        {
            Phase = LocalPhase.Armed,
            PreflightChecks = [new PreflightCheck("autoduty", "AutoDuty", true, null)],
            LowestGearPercent = 77.5,
        });

        Assert.Equal(LocalPhase.Armed, session.Phase);
        Message report = Assert.Single(host.SentToLeader);
        Assert.Equal(LocalPhase.Armed, report.State!.Phase);
        Assert.Single(report.State.PreflightChecks);
        Assert.Equal("autoduty", report.State.PreflightChecks[0].Id);
        Assert.Equal(77.5, report.State.LowestGearPercent);
    }

    [Fact]
    public async Task ReportPreflightResult_IncludesPreflightChecks()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();

        await session.ReportPreflightResultAsync(
            true,
            null,
            [new PreflightCheck("vnavmesh", "vnavmesh", true, null)]);

        Message report = Assert.Single(host.SentToLeader);
        Assert.Equal(LocalPhase.Ready, report.State!.Phase);
        Assert.Single(report.State.PreflightChecks);
        Assert.Equal("vnavmesh", report.State.PreflightChecks[0].Id);
    }

    [Fact]
    public async Task RepairCommand_TransitionsAndRequestsRepairAction()
    {
        var (session, host) = Create();
        await ConfigureAsync(session);
        host.SentToLeader.Clear();
        host.Actions.Clear();

        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Command,
            SessionId = "s1",
            CommandId = "repair-1",
            Command = new Command { Type = CommandType.Repair, RunNumber = 1 },
        });

        Assert.Equal(LocalPhase.Repairing, session.Phase);
        Assert.True(Assert.Single(host.SentToLeader).Ack!.Success);
        Assert.Equal(FollowerAction.Repair, Assert.Single(host.Actions).Action);
    }

    private static async Task ConfigureAsync(FollowerSession session)
    {
        await session.ReceiveAsync(new Message { Kind = MessageKind.Welcome });
        await session.ReceiveAsync(new Message
        {
            Kind = MessageKind.SessionConfig,
            SessionId = "s1",
            CommandId = "config-1",
            Config = Config(),
        });
    }
}
