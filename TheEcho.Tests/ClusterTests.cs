using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class ClusterTests
{
    [Fact]
    public async Task OneRun_OverInMemoryTransport_ReachesCompleted()
    {
        var clock = new ManualClock();
        var leaderPeer = TestData.Peer("leader", "Leader");
        var followerPeers = new[]
        {
            TestData.Peer("f1", "Follower1"),
            TestData.Peer("f2", "Follower2"),
            TestData.Peer("f3", "Follower3"),
        };
        string[] party = [leaderPeer.ContentId, .. followerPeers.Select(p => p.ContentId)];
        string[] expectedParty = [.. party];

        var leaderHost = new FakeLeaderHost();
        var followers = new Dictionary<string, (FollowerSession Session, FakeFollowerHost Host)>();
        foreach (PeerInfo peer in followerPeers)
        {
            var host = new FakeFollowerHost();
            var session = new FollowerSession(peer, host);
            followers[peer.ContentId] = (session, host);
        }

        var leader = new LeaderSession(
            leaderPeer,
            new StopConditions(1),
            leaderHost,
            new LeaderTimeouts
            {
                Preflight = TimeSpan.FromSeconds(10),
                Party = TimeSpan.FromSeconds(10),
                Queue = TimeSpan.FromSeconds(10),
                NavigationStart = TimeSpan.FromSeconds(10),
                Run = TimeSpan.FromSeconds(10),
                LeaveDuty = TimeSpan.FromSeconds(10),
                Stop = TimeSpan.FromSeconds(10),
            },
            clock.GetNow,
            () => "session-1");

        leaderHost.OnSendToFollower = (cid, message) => followers[cid].Session.ReceiveAsync(message);
        foreach (var pair in followers.Values)
            pair.Host.OnSendToLeader = message => leader.ReceiveAsync(message);

        // Hello -> Welcome -> Arm
        foreach (PeerInfo peer in followerPeers)
        {
            FollowerSession follower = followers[peer.ContentId].Session;
            await leader.ReceiveAsync(follower.CreateHello());
            Assert.Equal(LocalPhase.Connected, follower.Phase);
            await follower.ArmAsync();
        }

        Assert.Equal(3, leader.Followers.Count);
        Assert.All(leader.Followers.Keys, cid => Assert.Equal(LocalPhase.Armed, leader.PeerStates[cid].Phase));

        await leader.StartAsync();
        Assert.Equal(LeaderPhase.Preparing, leader.Phase);
        Assert.All(followers.Values, f =>
        {
            Assert.Equal("session-1", f.Session.SessionId);
            Assert.Equal(LocalPhase.Preparing, f.Session.Phase);
            Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.Prepare);
            Assert.Contains(f.Host.SentToLeader, m => m.Kind == MessageKind.Ack && m.Ack!.Success);
        });

        // Preflight: followers report ready, then leader local preflight passes.
        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportPreflightResultAsync(true);
        await leader.ReportSelfStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
        Assert.Equal(LeaderPhase.FormingParty, leader.Phase);
        Assert.All(followers.Values, f => Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.FormParty));

        // Party formed on all four.
        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.Ready(expectedParty, leaderPeer.ContentId));
        await leader.ReportSelfStateAsync(TestData.Ready(party, leaderPeer.ContentId));
        Assert.Equal(LeaderPhase.Queuing, leader.Phase);
        Assert.Contains(LeaderAction.QueueRun, leaderHost.Actions);
        Assert.All(followers.Values, f => Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.AcceptQueue));

        // All four enter duty; leader tells followers to start navigation.
        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.InDuty());
        await leader.ReportSelfStateAsync(TestData.InDuty());
        Assert.Equal(LeaderPhase.StartingNavigation, leader.Phase);
        Assert.All(followers.Values, f => Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.StartNavigation));

        // All four navigating and then completing duty.
        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.Navigating());
        await leader.ReportSelfStateAsync(TestData.Navigating());
        Assert.Equal(LeaderPhase.Navigating, leader.Phase);

        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.CompletedDuty());
        await leader.ReportSelfStateAsync(TestData.CompletedDuty());
        Assert.Equal(LeaderPhase.LeavingDuty, leader.Phase);

        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.LeftDuty());
        await leader.ReportSelfStateAsync(TestData.LeftDuty());
        Assert.Equal(LeaderPhase.Stopping, leader.Phase);
        Assert.Equal(StopReason.TargetReached, leader.StopReason);
        Assert.Equal(1, leader.CompletedRuns);
        Assert.All(followers.Values, f => Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.Stop));

        foreach ((FollowerSession follower, _) in followers.Values)
            await follower.ReportStateAsync(TestData.Stopped());
        await leader.ReportSelfStateAsync(TestData.Stopped());
        Assert.Equal(LeaderPhase.Completed, leader.Phase);
        Assert.False(leader.IsActive);
    }
}
