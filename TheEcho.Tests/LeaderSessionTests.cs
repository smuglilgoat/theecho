using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class LeaderSessionTests
{
    private sealed class Rig
    {
        public ManualClock Clock { get; } = new();
        public PeerInfo Leader { get; } = TestData.Peer("leader", "Leader");
        public PeerInfo[] Followers { get; } =
        [
            TestData.Peer("f1", "Follower1"),
            TestData.Peer("f2", "Follower2"),
            TestData.Peer("f3", "Follower3"),
        ];

        public FakeLeaderHost Host { get; } = new();
        public LeaderTimeouts Timeouts { get; }
        public StopConditions Stop { get; }
        public LeaderSession Session { get; }

        public Rig(int targetRuns = 1, LeaderTimeouts? timeouts = null)
        {
            this.Timeouts = timeouts ?? new LeaderTimeouts
            {
                Preflight = TimeSpan.FromSeconds(10),
                Party = TimeSpan.FromSeconds(10),
                Queue = TimeSpan.FromSeconds(10),
                NavigationStart = TimeSpan.FromSeconds(10),
                Run = TimeSpan.FromSeconds(10),
                LeaveDuty = TimeSpan.FromSeconds(10),
                Stop = TimeSpan.FromSeconds(10),
            };
            this.Stop = new StopConditions(targetRuns);
            int sessionCounter = 0;
            this.Session = new LeaderSession(
                this.Leader,
                this.Stop,
                this.Host,
                this.Timeouts,
                this.Clock.GetNow,
                () => $"session-{++sessionCounter}");
        }

        public string[] PartyCids => [this.Leader.ContentId, .. this.Followers.Select(f => f.ContentId)];

        public Message WelcomeFor(string cid) =>
            this.Host.SentToFollowers.Last(x => x.ContentId == cid && x.Message.Kind == MessageKind.Welcome).Message;

        public async Task ConnectAsync(PeerInfo peer)
        {
            await this.Session.ReceiveAsync(new Message
            {
                Kind = MessageKind.Hello,
                SenderCid = peer.ContentId,
                Peer = peer,
            });
        }

        public async Task ConnectAllAsync()
        {
            foreach (PeerInfo follower in this.Followers)
                await this.ConnectAsync(follower);
        }

        public async Task ConnectArmedAsync()
        {
            await this.ConnectAllAsync();
            foreach (PeerInfo follower in this.Followers)
                await this.FollowerStateAsync(follower.ContentId, new StateReport { Phase = LocalPhase.Armed }, sessionId: null);
        }

        public Task FollowerStateAsync(string cid, StateReport state, string? sessionId = null) =>
            this.Session.ReceiveAsync(new Message
            {
                Kind = MessageKind.StateReport,
                SenderCid = cid,
                SessionId = sessionId ?? this.Session.SessionId,
                State = state,
            });

        public Task SelfStateAsync(StateReport state) => this.Session.ReportSelfStateAsync(state);

        public async Task AllStateAsync(StateReport state)
        {
            await this.SelfStateAsync(state);
            foreach (PeerInfo follower in this.Followers)
                await this.FollowerStateAsync(follower.ContentId, state);
        }

        public async Task ReachAsync(LeaderPhase target)
        {
            await this.ConnectArmedAsync();
            await this.Session.StartAsync();
            if (target == LeaderPhase.Preparing)
                return;

            await this.AllStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
            if (target == LeaderPhase.FormingParty)
                return;

            await this.AllStateAsync(TestData.Ready(this.PartyCids, this.Leader.ContentId));
            if (target == LeaderPhase.Queuing)
                return;

            await this.AllStateAsync(TestData.InDuty());
            if (target == LeaderPhase.StartingNavigation)
                return;

            await this.AllStateAsync(TestData.Navigating());
            if (target == LeaderPhase.Navigating)
                return;

            await this.AllStateAsync(TestData.CompletedDuty());
            if (target == LeaderPhase.LeavingDuty)
                return;

            await this.AllStateAsync(TestData.LeftDuty());
            if (target == LeaderPhase.Stopping)
                return;

            await this.AllStateAsync(TestData.Stopped());
        }

        public int CommandCount(CommandType type) =>
            this.Host.SentToFollowers.Count(x => x.Message.Kind == MessageKind.Command && x.Message.Command!.Type == type);

        public int ActionCount(LeaderAction action) => this.Host.Actions.Count(a => a == action);
    }

    [Fact]
    public async Task Start_RequiresThreeArmedFollowers_AndBuildsConfig()
    {
        var rig = new Rig(targetRuns: 2);

        await rig.ConnectAsync(rig.Followers[0]);
        await rig.ConnectAsync(rig.Followers[1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Session.StartAsync());

        await rig.ConnectAsync(rig.Followers[2]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Session.StartAsync()); // not armed

        await rig.FollowerStateAsync("f1", new StateReport { Phase = LocalPhase.Armed }, null);
        await rig.FollowerStateAsync("f2", new StateReport { Phase = LocalPhase.Armed }, null);
        await rig.FollowerStateAsync("f3", new StateReport { Phase = LocalPhase.Armed }, null);

        SessionConfig config = await rig.Session.StartAsync();

        Assert.Equal(LeaderPhase.Preparing, rig.Session.Phase);
        Assert.Equal("session-1", rig.Session.SessionId);
        Assert.Equal(1044u, config.DutyTerritory);
        Assert.Equal(2, config.TargetRuns);
        Assert.Equal("leader", config.LeaderCid);
        Assert.Equal(["leader", "f1", "f2", "f3"], config.ExpectedPartyCids);
        Assert.Equal("All", config.AutoDutyOverrides["DutyConfig.W2WJobs"]);
        Assert.Equal(3, rig.Host.SentToFollowers.Count(m => m.Message.Kind == MessageKind.SessionConfig));
        Assert.Equal(1, rig.ActionCount(LeaderAction.Prepare));

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Session.StartAsync());
    }

    [Fact]
    public async Task SetTargetRunsBeforeStart_UpdatesConfig_AndRejectsAfterStart()
    {
        var rig = new Rig(targetRuns: 1);
        await rig.ConnectArmedAsync();

        rig.Session.SetTargetRunsBeforeStart(3);
        rig.Session.SetPathFileNameBeforeStart("(1044) Test Path.json", "dGVzdA==");
        rig.Session.SetRepairBeforeStart(new RepairSettings
        {
            Enabled = true,
            TriggerPercent = 40,
            RepairSelf = true,
        });
        SessionConfig config = await rig.Session.StartAsync();

        Assert.Equal(3, config.TargetRuns);
        Assert.Equal("(1044) Test Path.json", config.PathFileName);
        Assert.Equal("dGVzdA==", config.PathFileBase64);
        Assert.True(config.Repair.Enabled);
        Assert.Equal(40, config.Repair.TriggerPercent);
        Assert.True(config.Repair.RepairSelf);
        Assert.Throws<InvalidOperationException>(() => rig.Session.SetTargetRunsBeforeStart(4));
        Assert.Throws<InvalidOperationException>(() => rig.Session.SetPathFileNameBeforeStart("(1044) Other.json"));
    }

    [Fact]
    public async Task Hello_DuplicateFullOrVersionMismatch_Rejected()
    {
        var rig = new Rig();
        await rig.ConnectAsync(rig.Followers[0]);
        Assert.Equal(LocalPhase.Connected, rig.Session.PeerStates["f1"].Phase);

        await rig.ConnectAsync(rig.Followers[0]);
        Assert.Contains("duplicate", rig.WelcomeFor("f1").Error);

        await rig.ConnectAsync(rig.Followers[1]);
        await rig.ConnectAsync(rig.Followers[2]);
        PeerInfo fourth = TestData.Peer("f4");
        await rig.ConnectAsync(fourth);
        Assert.Contains("three followers", rig.WelcomeFor("f4").Error);
        Assert.Equal(3, rig.Session.Followers.Count);

        var badVersion = TestData.Peer("bad");
        badVersion.ProtocolVersion = 99;
        await rig.ConnectAsync(badVersion);
        Assert.Contains("unsupported protocol", rig.WelcomeFor("bad").Error);

        await rig.ConnectArmedAsync();
        await rig.Session.StartAsync();
        PeerInfo late = TestData.Peer("late");
        await rig.ConnectAsync(late);
        Assert.Contains("session active", rig.WelcomeFor("late").Error);
    }

    [Fact]
    public async Task PreflightFault_AbortsAndSendsStopToAllFollowers()
    {
        var rig = new Rig();
        await rig.ConnectArmedAsync();
        await rig.Session.StartAsync();
        await rig.SelfStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });

        await rig.FollowerStateAsync("f2", new StateReport { Phase = LocalPhase.Faulted, Error = "AutoDuty missing" });

        Assert.Equal(LeaderPhase.Aborted, rig.Session.Phase);
        Assert.Contains("f2", rig.Session.Error);
        Assert.Contains("AutoDuty missing", rig.Session.Error);
        Assert.Equal(0, rig.Session.CompletedRuns);
        Assert.Equal(3, rig.CommandCount(CommandType.Stop));
        Assert.Equal(1, rig.ActionCount(LeaderAction.StopLocal));
        Assert.False(rig.Session.IsActive);
    }

    [Fact]
    public async Task PartyFormation_RequiresExactMembersAndLeader_ThenQueues()
    {
        var rig = new Rig();
        await rig.ConnectArmedAsync();
        await rig.Session.StartAsync();
        await rig.AllStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });

        Assert.Equal(LeaderPhase.FormingParty, rig.Session.Phase);
        Assert.Equal(3, rig.CommandCount(CommandType.FormParty));
        Assert.Equal(1, rig.ActionCount(LeaderAction.FormParty));

        // Missing one member.
        await rig.AllStateAsync(TestData.Ready(["leader", "f1", "f2"], rig.Leader.ContentId));
        Assert.Equal(LeaderPhase.FormingParty, rig.Session.Phase);

        // Wrong leader.
        await rig.AllStateAsync(TestData.Ready(rig.PartyCids, "f1"));
        Assert.Equal(LeaderPhase.FormingParty, rig.Session.Phase);

        // Correct party.
        await rig.AllStateAsync(TestData.Ready(rig.PartyCids, rig.Leader.ContentId));
        Assert.Equal(LeaderPhase.Queuing, rig.Session.Phase);
        Assert.Equal(1, rig.ActionCount(LeaderAction.QueueRun));
        Assert.Equal(3, rig.CommandCount(CommandType.AcceptQueue));
        Assert.All(
            rig.Host.SentToFollowers.Where(x => x.Message.Command?.Type == CommandType.AcceptQueue),
            x => Assert.Equal(1, x.Message.Command!.RunNumber));
    }

    [Fact]
    public async Task DutyEntry_StartsNavigation_OnlyWhenAllNavigating()
    {
        var rig = new Rig();
        await rig.ReachAsync(LeaderPhase.Queuing);
        Assert.Equal(0, rig.CommandCount(CommandType.StartNavigation));

        await rig.AllStateAsync(TestData.InDuty());
        Assert.Equal(LeaderPhase.StartingNavigation, rig.Session.Phase);
        Assert.Equal(3, rig.CommandCount(CommandType.StartNavigation));
        Assert.All(
            rig.Host.SentToFollowers.Where(x => x.Message.Command?.Type == CommandType.StartNavigation),
            x => Assert.Equal(1, x.Message.Command!.RunNumber));

        StateReport navigating = TestData.Navigating();
        await rig.SelfStateAsync(navigating);
        await rig.FollowerStateAsync("f1", navigating);
        await rig.FollowerStateAsync("f2", navigating);
        Assert.Equal(LeaderPhase.StartingNavigation, rig.Session.Phase);

        await rig.FollowerStateAsync("f3", navigating);
        Assert.Equal(LeaderPhase.Navigating, rig.Session.Phase);
    }

    [Fact]
    public async Task RunCompletion_ReloopsUntilTarget_ThenStops()
    {
        var rig = new Rig(targetRuns: 2);
        var completions = new List<RunCompletion>();
        rig.Session.RunCompleted += completions.Add;
        await rig.ReachAsync(LeaderPhase.Navigating);
        Assert.Equal(0, rig.Session.CompletedRuns);

        await rig.AllStateAsync(TestData.CompletedDuty());
        Assert.Equal(LeaderPhase.LeavingDuty, rig.Session.Phase);
        Assert.Equal(0, rig.Session.CompletedRuns);

        await rig.AllStateAsync(TestData.LeftDuty());
        Assert.Equal(1, rig.Session.CompletedRuns);
        Assert.Equal(LeaderPhase.Queuing, rig.Session.Phase);
        RunCompletion first = Assert.Single(completions);
        Assert.Equal(1, first.CompletedRuns);
        Assert.Equal(2, first.TargetRuns);
        Assert.False(first.Decision.ShouldStop);
        Assert.Contains("stop condition not met", RunNotificationText.Format(first));
        Assert.Contains("1 run(s) remaining", RunNotificationText.Format(first));
        Assert.Equal(2, rig.ActionCount(LeaderAction.QueueRun));
        Assert.Equal(0, rig.CommandCount(CommandType.Stop));
        Assert.All(
            rig.Host.SentToFollowers.Where(x => x.Message.Command?.Type == CommandType.AcceptQueue && x.Message.Command.RunNumber == 2),
            x => Assert.Equal(2, x.Message.Command!.RunNumber));
        Assert.Equal(6, rig.CommandCount(CommandType.AcceptQueue));

        await rig.AllStateAsync(TestData.InDuty());
        await rig.AllStateAsync(TestData.Navigating());
        await rig.AllStateAsync(TestData.CompletedDuty());
        await rig.AllStateAsync(TestData.LeftDuty());

        Assert.Equal(2, rig.Session.CompletedRuns);
        Assert.Equal(LeaderPhase.Stopping, rig.Session.Phase);
        Assert.Equal(StopReason.TargetReached, rig.Session.StopReason);
        Assert.Equal(2, completions.Count);
        Assert.True(completions[1].Decision.ShouldStop);
        Assert.Contains("stop condition met", RunNotificationText.Format(completions[1]));
        Assert.Contains("target runs reached", RunNotificationText.Format(completions[1]));
        Assert.Equal(3, rig.CommandCount(CommandType.Stop));
        Assert.Equal(1, rig.ActionCount(LeaderAction.StopLocal));

        await rig.AllStateAsync(TestData.Stopped());
        Assert.Equal(LeaderPhase.Completed, rig.Session.Phase);
        Assert.False(rig.Session.IsActive);
    }

    [Fact]
    public async Task StateReport_PreflightChecksAndGear_PreservedInPeerState()
    {
        var rig = new Rig();
        await rig.ConnectArmedAsync();
        await rig.FollowerStateAsync("f1", new StateReport
        {
            Phase = LocalPhase.Armed,
            PreflightChecks = [new PreflightCheck("autoduty", "AutoDuty", true, "ok")],
            LowestGearPercent = 63.5,
        });

        StateReport stored = rig.Session.PeerStates["f1"];
        Assert.Single(stored.PreflightChecks);
        Assert.Equal("autoduty", stored.PreflightChecks[0].Id);
        Assert.Equal(63.5, stored.LowestGearPercent);
    }

    [Fact]
    public async Task RepairEnabled_RunsBeforeFirstRunAndAfterRun_ThenStops()
    {
        var rig = new Rig(targetRuns: 1);
        var completions = new List<RunCompletion>();
        rig.Session.RunCompleted += completions.Add;
        rig.Session.SetRepairBeforeStart(new RepairSettings
        {
            Enabled = true,
            TriggerPercent = 50,
            RepairSelf = true,
        });
        await rig.ConnectArmedAsync();
        await rig.Session.StartAsync();
        await rig.AllStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
        await rig.AllStateAsync(TestData.Ready(rig.PartyCids, rig.Leader.ContentId));

        Assert.Equal(LeaderPhase.Repairing, rig.Session.Phase);
        Assert.Equal(3, rig.CommandCount(CommandType.Repair));
        Assert.Equal(1, rig.ActionCount(LeaderAction.Repair));

        await rig.FollowerStateAsync("f1", new StateReport { Phase = LocalPhase.Repaired, AutoDutyStopped = true });
        Assert.Equal(LeaderPhase.Repairing, rig.Session.Phase);
        await rig.AllStateAsync(new StateReport { Phase = LocalPhase.Repaired, AutoDutyStopped = true });

        Assert.Equal(LeaderPhase.Queuing, rig.Session.Phase);
        Assert.Equal(3, rig.CommandCount(CommandType.AcceptQueue));
        await rig.AllStateAsync(TestData.InDuty());
        await rig.AllStateAsync(TestData.Navigating());
        await rig.AllStateAsync(TestData.CompletedDuty());
        await rig.AllStateAsync(TestData.LeftDuty());

        Assert.Equal(LeaderPhase.Repairing, rig.Session.Phase);
        Assert.Equal(2, rig.ActionCount(LeaderAction.Repair));
        Assert.Equal(6, rig.CommandCount(CommandType.Repair));
        RunCompletion completion = Assert.Single(completions);
        Assert.True(completion.Decision.ShouldStop);
        Assert.Equal(StopReason.TargetReached, completion.Decision.Reason);

        await rig.AllStateAsync(new StateReport { Phase = LocalPhase.Repaired, AutoDutyStopped = true });
        Assert.Equal(LeaderPhase.Stopping, rig.Session.Phase);
        Assert.Equal(3, rig.CommandCount(CommandType.Stop));

        await rig.AllStateAsync(TestData.Stopped());
        Assert.Equal(LeaderPhase.Completed, rig.Session.Phase);
    }

    [Theory]
    [InlineData(LeaderPhase.Preparing)]
    [InlineData(LeaderPhase.FormingParty)]
    [InlineData(LeaderPhase.Queuing)]
    [InlineData(LeaderPhase.StartingNavigation)]
    [InlineData(LeaderPhase.Navigating)]
    [InlineData(LeaderPhase.LeavingDuty)]
    [InlineData(LeaderPhase.Stopping)]
    public async Task PhaseTimeout_Aborts(LeaderPhase target)
    {
        var rig = new Rig();
        await rig.ReachAsync(target);
        Assert.Equal(target, rig.Session.Phase);

        rig.Clock.Advance(TimeSpan.FromSeconds(11));
        await rig.Session.TickAsync();

        Assert.Equal(LeaderPhase.Aborted, rig.Session.Phase);
        Assert.Contains("timed out", rig.Session.Error);
        Assert.True(rig.ActionCount(LeaderAction.StopLocal) >= 1);
    }

    [Fact]
    public async Task Tick_BeforeTimeout_DoesNotAbort()
    {
        var rig = new Rig();
        await rig.ReachAsync(LeaderPhase.Navigating);

        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        await rig.Session.TickAsync();

        Assert.Equal(LeaderPhase.Navigating, rig.Session.Phase);
    }

    [Fact]
    public async Task FollowerDisconnect_AllowsReconnectWithinGrace_ThenAbortsAfterTimeout()
    {
        var rig = new Rig();
        await rig.ReachAsync(LeaderPhase.Navigating);

        await rig.Session.OnFollowerDisconnectedAsync("f2");

        Assert.Equal(LeaderPhase.Navigating, rig.Session.Phase);
        Assert.Equal(LocalPhase.Disconnected, rig.Session.PeerStates["f2"].Phase);
        Assert.Equal(3, rig.Session.Followers.Count);

        await rig.Session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Hello,
            SenderCid = "f2",
            SessionId = rig.Session.SessionId,
            Peer = rig.Followers[1],
        });

        Assert.Equal(LeaderPhase.Navigating, rig.Session.Phase);
        Assert.Equal(LocalPhase.Connected, rig.Session.PeerStates["f2"].Phase);
        Assert.Equal(3, rig.Session.Followers.Count);
        await rig.FollowerStateAsync("f2", TestData.Navigating());
        Assert.Equal(LocalPhase.Navigating, rig.Session.PeerStates["f2"].Phase);

        await rig.Session.OnFollowerDisconnectedAsync("f2");
        rig.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.Session.TickAsync();

        Assert.Equal(LeaderPhase.Aborted, rig.Session.Phase);
        Assert.Contains("did not reconnect", rig.Session.Error);
        Assert.Equal(3, rig.CommandCount(CommandType.Stop));
        Assert.Equal(1, rig.ActionCount(LeaderAction.StopLocal));
    }

    [Fact]
    public async Task RetryResume_PreservesCompletedRunsAndTarget()
    {
        var rig = new Rig(targetRuns: 3);
        await rig.ReachAsync(LeaderPhase.Navigating);
        await rig.AllStateAsync(TestData.CompletedDuty());
        await rig.AllStateAsync(TestData.LeftDuty());
        Assert.Equal(1, rig.Session.CompletedRuns);

        await rig.Session.StopAsync();
        await rig.AllStateAsync(TestData.Stopped());
        Assert.Equal(LeaderPhase.Completed, rig.Session.Phase);

        var resumedRig = new Rig(targetRuns: 3);
        await resumedRig.ConnectArmedAsync();
        resumedRig.Session.SetCompletedRunsBeforeStart(1);
        SessionConfig config = await resumedRig.Session.StartAsync();
        Assert.Equal(3, config.TargetRuns);

        await resumedRig.AllStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
        await resumedRig.AllStateAsync(TestData.Ready(resumedRig.PartyCids, resumedRig.Leader.ContentId));
        await resumedRig.AllStateAsync(TestData.InDuty());
        await resumedRig.AllStateAsync(TestData.Navigating());
        await resumedRig.AllStateAsync(TestData.CompletedDuty());
        await resumedRig.AllStateAsync(TestData.LeftDuty());
        Assert.Equal(2, resumedRig.Session.CompletedRuns);
        Assert.Equal(LeaderPhase.Queuing, resumedRig.Session.Phase);
    }

    [Fact]
    public async Task TimeLimitReachedDuringRun_StopsSession()
    {
        var timed = new Rig(targetRuns: 5);
        await timed.ConnectArmedAsync();
        timed.Session.SetStopOptionsBeforeStart(TimeSpan.FromMinutes(1), null, null);
        await timed.Session.StartAsync();
        await timed.AllStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
        await timed.AllStateAsync(TestData.Ready(timed.PartyCids, timed.Leader.ContentId));
        await timed.AllStateAsync(TestData.InDuty());
        await timed.AllStateAsync(TestData.Navigating());
        timed.Clock.Advance(TimeSpan.FromMinutes(1));
        await timed.Session.TickAsync();

        Assert.Equal(LeaderPhase.Stopping, timed.Session.Phase);
        Assert.Equal(StopReason.TimeLimitReached, timed.Session.StopReason);
        Assert.Equal(3, timed.CommandCount(CommandType.Stop));
    }

    [Fact]
    public async Task DutyAndStopOptions_PropagateToSessionConfig()
    {
        var rig = new Rig(targetRuns: 5);
        await rig.ConnectArmedAsync();
        rig.Session.SetDutyTerritoryBeforeStart(1234);
        rig.Session.SetStopOptionsBeforeStart(TimeSpan.FromMinutes(15), 28, 100);
        SessionConfig config = await rig.Session.StartAsync();

        Assert.Equal(1234u, config.DutyTerritory);
        Assert.Equal(28u, config.StopItemId);
        Assert.Equal(100, config.StopItemCount);
        Assert.Equal(15, config.TimeLimitMinutes);
    }

    [Fact]
    public async Task StaleSessionReportsAndAcks_AreIgnored()
    {
        var rig = new Rig();
        await rig.ReachAsync(LeaderPhase.Queuing);

        await rig.FollowerStateAsync("f1", new StateReport { Phase = LocalPhase.Faulted, Error = "old failure" }, sessionId: "old-session");
        await rig.Session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Ack,
            SenderCid = "f1",
            SessionId = "old-session",
            CommandId = "c",
            Ack = new AckPayload { Success = false, Detail = "old" },
        });

        Assert.Equal(LeaderPhase.Queuing, rig.Session.Phase);
        Assert.Null(rig.Session.Error);

        await rig.Session.ReceiveAsync(new Message
        {
            Kind = MessageKind.Ack,
            SenderCid = "f1",
            SessionId = rig.Session.SessionId,
            CommandId = "c2",
            Ack = new AckPayload { Success = false, Detail = "bad command" },
        });
        Assert.Equal(LeaderPhase.Aborted, rig.Session.Phase);
        Assert.Contains("bad command", rig.Session.Error);
    }

    [Fact]
    public async Task Ping_RepliesPongToConnectedFollowerOnly()
    {
        var rig = new Rig();
        await rig.ConnectAllAsync();

        await rig.Session.ReceiveAsync(new Message { Kind = MessageKind.Ping, SenderCid = "f1" });
        Assert.Contains(
            rig.Host.SentToFollowers,
            x => x.ContentId == "f1" && x.Message.Kind == MessageKind.Pong);

        int before = rig.Host.SentToFollowers.Count;
        await rig.Session.ReceiveAsync(new Message { Kind = MessageKind.Ping, SenderCid = "unknown" });
        Assert.Equal(before, rig.Host.SentToFollowers.Count);
    }

    [Fact]
    public async Task ManualStop_StopsThenCompletesWhenPeersStopped()
    {
        var rig = new Rig(targetRuns: 5);
        await rig.ReachAsync(LeaderPhase.Navigating);

        await rig.Session.StopAsync();

        Assert.Equal(LeaderPhase.Stopping, rig.Session.Phase);
        Assert.Equal(StopReason.None, rig.Session.StopReason);
        Assert.Equal(3, rig.CommandCount(CommandType.Stop));
        Assert.Equal(1, rig.ActionCount(LeaderAction.StopLocal));

        await rig.AllStateAsync(TestData.Stopped());
        Assert.Equal(LeaderPhase.Completed, rig.Session.Phase);
        Assert.Equal(0, rig.Session.CompletedRuns);
    }
}
