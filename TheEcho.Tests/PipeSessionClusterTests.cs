using System.Diagnostics;
using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class PipeSessionClusterTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task OneRun_OverNamedPipesAndFrameworkPumps_ReachesCompleted()
    {
        string pipe = PipeNames.ForGroup("ps" + Guid.NewGuid().ToString("N")[..10]);
        var options = new PipeTransportOptions
        {
            HelloTimeout = TimeSpan.FromSeconds(1),
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            StaleTimeout = TimeSpan.FromMilliseconds(500),
            ConnectTimeout = TimeSpan.FromMilliseconds(150),
            ReconnectMinDelay = TimeSpan.FromMilliseconds(50),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(200),
        };

        var leaderPeer = TestData.Peer("leader", "Leader");
        var followerPeers = new[]
        {
            TestData.Peer("f1", "Follower1"),
            TestData.Peer("f2", "Follower2"),
            TestData.Peer("f3", "Follower3"),
        };
        string[] party = [leaderPeer.ContentId, .. followerPeers.Select(p => p.ContentId)];

        var leaderHost = new FakeLeaderHost();
        var leaderTransport = new PipeLeaderTransport(pipe, options);
        var leaderPump = new FrameworkPump();
        var leader = new LeaderSession(leaderPeer, new StopConditions(1), leaderHost, null, null, () => "pipe-session");

        var followers = new List<(FollowerSession Session, FakeFollowerHost Host, PipeFollowerTransport Transport, FrameworkPump Pump)>();
        try
        {
            leaderHost.OnSendToFollower = (cid, message) =>
            {
                leaderTransport.TrySend(cid, message);
                return Task.CompletedTask;
            };
            leaderTransport.MessageReceived = message => leaderPump.Post(() => leader.ReceiveAsync(message).GetAwaiter().GetResult());
            leaderTransport.PeerDisconnected = cid => leaderPump.Post(() => leader.OnFollowerDisconnectedAsync(cid).GetAwaiter().GetResult());

            foreach (PeerInfo peer in followerPeers)
            {
                var host = new FakeFollowerHost();
                var session = new FollowerSession(peer, host);
                var pump = new FrameworkPump();
                var transport = new PipeFollowerTransport(pipe, () => session.CreateHello(), options);
                host.OnSendToLeader = message =>
                {
                    transport.TrySend(message);
                    return Task.CompletedTask;
                };
                transport.MessageReceived = message => pump.Post(() => session.ReceiveAsync(message).GetAwaiter().GetResult());
                followers.Add((session, host, transport, pump));
            }

            var pumps = new List<FrameworkPump> { leaderPump };
            pumps.AddRange(followers.Select(f => f.Pump));

            await leaderTransport.StartAsync();
            foreach ((_, _, PipeFollowerTransport transport, _) in followers)
                transport.Start();

            await DrainUntilAsync(() => followers.All(f => f.Session.Phase == LocalPhase.Connected), pumps);
            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ArmAsync();

            await DrainUntilAsync(
                () => leader.Followers.Count == 3 &&
                      followers.All(f => f.Session.Phase == LocalPhase.Armed) &&
                      followerPeers.All(p => leader.PeerStates.TryGetValue(p.ContentId, out StateReport? state) && state.Phase == LocalPhase.Armed),
                pumps);

            await leader.StartAsync();
            await DrainUntilAsync(
                () => followers.All(f => f.Session.SessionId == "pipe-session" && f.Session.Phase == LocalPhase.Preparing),
                pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportPreflightResultAsync(true);
            await leader.ReportSelfStateAsync(new StateReport { Phase = LocalPhase.Ready, AutoDutyStopped = true });
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.FormingParty, pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.Ready(party, leaderPeer.ContentId));
            await leader.ReportSelfStateAsync(TestData.Ready(party, leaderPeer.ContentId));
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.Queuing, pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.InDuty());
            await leader.ReportSelfStateAsync(TestData.InDuty());
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.StartingNavigation, pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.Navigating());
            await leader.ReportSelfStateAsync(TestData.Navigating());
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.Navigating, pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.CompletedDuty());
            await leader.ReportSelfStateAsync(TestData.CompletedDuty());
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.LeavingDuty, pumps);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.LeftDuty());
            await leader.ReportSelfStateAsync(TestData.LeftDuty());
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.Stopping, pumps);
            Assert.Equal(StopReason.TargetReached, leader.StopReason);
            Assert.Equal(1, leader.CompletedRuns);

            foreach ((FollowerSession session, _, _, _) in followers)
                await session.ReportStateAsync(TestData.Stopped());
            await leader.ReportSelfStateAsync(TestData.Stopped());
            await DrainUntilAsync(() => leader.Phase == LeaderPhase.Completed, pumps);
            await DrainUntilAsync(
                () => followers.All(f => f.Host.Actions.Any(a => a.Action == FollowerAction.Stop)),
                pumps);

            Assert.All(followers, f =>
            {
                Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.Prepare);
                Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.FormParty);
                Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.AcceptQueue);
                Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.StartNavigation);
                Assert.Contains(f.Host.Actions, a => a.Action == FollowerAction.Stop);
            });
        }
        finally
        {
            foreach ((_, _, PipeFollowerTransport transport, _) in followers)
                await transport.DisposeAsync();
            await leaderTransport.DisposeAsync();
        }
    }

    private static async Task DrainUntilAsync(Func<bool> condition, List<FrameworkPump> pumps, TimeSpan? timeout = null)
    {
        var stopwatch = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? WaitTimeout;
        while (stopwatch.Elapsed < limit)
        {
            foreach (FrameworkPump pump in pumps)
                pump.Drain();

            if (condition())
                return;

            await Task.Delay(15);
        }

        foreach (FrameworkPump pump in pumps)
            pump.Drain();
        Assert.True(condition(), $"Condition not met within {limit}.");
    }
}
