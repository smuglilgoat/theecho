using System.Diagnostics;
using System.IO.Pipes;
using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class PipeTransportTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    private static PipeTransportOptions FastOptions() => new()
    {
        HelloTimeout = TimeSpan.FromSeconds(1),
        HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        StaleTimeout = TimeSpan.FromMilliseconds(500),
        ConnectTimeout = TimeSpan.FromMilliseconds(150),
        ReconnectMinDelay = TimeSpan.FromMilliseconds(50),
        ReconnectMaxDelay = TimeSpan.FromMilliseconds(200),
        MaxFollowers = 3,
    };

    private static string UniquePipe() => PipeNames.ForGroup("t" + Guid.NewGuid().ToString("N")[..10]);

    [Fact]
    public void PipeNames_ForGroup_ValidatesAndPrefixes()
    {
        Assert.Equal("TheEcho.main", PipeNames.ForGroup("main"));
        Assert.Equal("TheEcho.a_b-1", PipeNames.ForGroup(" a_b-1 "));
        Assert.ThrowsAny<ArgumentException>(() => PipeNames.ForGroup(""));
        Assert.ThrowsAny<ArgumentException>(() => PipeNames.ForGroup("bad/name"));
        Assert.ThrowsAny<ArgumentException>(() => PipeNames.ForGroup("bad name"));
        Assert.ThrowsAny<ArgumentException>(() => PipeNames.ForGroup(new string('x', 33)));
    }

    [Fact]
    public void PipeTransportOptions_Validate_RejectsBadValues()
    {
        new PipeTransportOptions().Validate();

        Assert.ThrowsAny<ArgumentException>(() => new PipeTransportOptions { StaleTimeout = TimeSpan.FromMilliseconds(50), HeartbeatInterval = TimeSpan.FromMilliseconds(100) }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new PipeTransportOptions { ConnectTimeout = TimeSpan.Zero }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new PipeTransportOptions { MaxFollowers = 0 }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new PipeTransportOptions { ReconnectMinDelay = TimeSpan.FromSeconds(2), ReconnectMaxDelay = TimeSpan.FromSeconds(1) }.Validate());
    }

    [Fact]
    public void FrameworkPump_DrainsInOrder_AndContinuesAfterError()
    {
        var errors = new List<Exception>();
        var pump = new FrameworkPump(ex => errors.Add(ex));
        var order = new List<int>();
        pump.Post(() => order.Add(1));
        pump.Post(() => throw new InvalidOperationException("boom"));
        pump.Post(() => order.Add(2));

        Assert.Equal(3, pump.PendingCount);
        int executed = pump.Drain();

        Assert.Equal(3, executed);
        Assert.Equal([1, 2], order);
        Assert.Single(errors);
        Assert.Equal(0, pump.PendingCount);
    }

    [Fact]
    public async Task LeaderAndFollower_ExchangeMessagesOverNamedPipe()
    {
        string pipe = UniquePipe();
        PipeTransportOptions options = FastOptions();
        var leader = new PipeLeaderTransport(pipe, options);
        var follower = new PipeFollowerTransport(
            pipe,
            () => new Message
            {
                Kind = MessageKind.Hello,
                SenderCid = "f1",
                Peer = TestData.Peer("f1"),
            },
            options);

        var leaderReceived = new List<Message>();
        var followerReceived = new List<Message>();
        leader.MessageReceived = message => { lock (leaderReceived) leaderReceived.Add(message); };
        follower.MessageReceived = message => { lock (followerReceived) followerReceived.Add(message); };

        try
        {
            await leader.StartAsync();
            follower.Start();

            await WaitUntilAsync(() => Snapshot(leaderReceived).Any(m => m.Kind == MessageKind.Hello));
            Assert.Equal(1, leader.ActiveConnectionCount);
            Assert.True(follower.IsConnected);
            Assert.True(leader.TrySend("f1", new Message
            {
                Kind = MessageKind.Welcome,
                SenderCid = "leader",
                Peer = TestData.Peer("leader", "Leader"),
            }));

            await WaitUntilAsync(() => Snapshot(followerReceived).Any(m => m.Kind == MessageKind.Welcome));
            Assert.True(follower.TrySend(new Message
            {
                Kind = MessageKind.StateReport,
                SenderCid = "f1",
                State = new StateReport { Phase = LocalPhase.Ready },
            }));
            await WaitUntilAsync(() => Snapshot(leaderReceived).Any(m => m.Kind == MessageKind.StateReport));

            Assert.True(leader.TrySend("f1", new Message
            {
                Kind = MessageKind.Command,
                SenderCid = "leader",
                CommandId = "cmd-1",
                Command = new Command { Type = CommandType.FormParty },
            }));
            await WaitUntilAsync(() => Snapshot(followerReceived).Any(m => m.Kind == MessageKind.Command));

            // Heartbeats must keep both sides alive beyond the stale timeout.
            await Task.Delay(options.StaleTimeout + options.HeartbeatInterval * 2);
            Assert.Equal(1, leader.ActiveConnectionCount);
            Assert.True(follower.IsConnected);
        }
        finally
        {
            await follower.DisposeAsync();
            await leader.DisposeAsync();
        }
    }

    [Fact]
    public async Task Leader_RejectsDuplicateAndFourthFollowers()
    {
        string pipe = UniquePipe();
        PipeTransportOptions options = FastOptions();
        var leader = new PipeLeaderTransport(pipe, options);
        var followers = new List<PipeFollowerTransport>();
        try
        {
            await leader.StartAsync();
            foreach (string cid in new[] { "f1", "f2", "f3" })
            {
                var follower = new PipeFollowerTransport(
                    pipe,
                    () =>
                    {
                        var m = new Message { Kind = MessageKind.Hello, SenderCid = cid, Peer = TestData.Peer(cid) };
                        return m;
                    },
                    options);
                followers.Add(follower);
                follower.Start();
            }

            await WaitUntilAsync(() => leader.ActiveConnectionCount == 3);

            var duplicateMessages = new List<Message>();
            var duplicate = new PipeFollowerTransport(
                pipe,
                () => new Message { Kind = MessageKind.Hello, SenderCid = "f1", Peer = TestData.Peer("f1") },
                options);
            duplicate.MessageReceived = m => { lock (duplicateMessages) duplicateMessages.Add(m); };
            followers.Add(duplicate);
            duplicate.Start();

            await WaitUntilAsync(() => Snapshot(duplicateMessages).Any(m => m.Kind == MessageKind.Welcome && m.Error is not null));
            Assert.Contains("duplicate", Snapshot(duplicateMessages).First(m => m.Kind == MessageKind.Welcome).Error);
            Assert.Equal(3, leader.ActiveConnectionCount);

            var fourthMessages = new List<Message>();
            var fourth = new PipeFollowerTransport(
                pipe,
                () => new Message { Kind = MessageKind.Hello, SenderCid = "f4", Peer = TestData.Peer("f4") },
                options);
            fourth.MessageReceived = m => { lock (fourthMessages) fourthMessages.Add(m); };
            followers.Add(fourth);
            fourth.Start();

            await WaitUntilAsync(() => Snapshot(fourthMessages).Any(m => m.Kind == MessageKind.Welcome && m.Error is not null));
            Assert.Contains("three followers", Snapshot(fourthMessages).First(m => m.Kind == MessageKind.Welcome).Error);
            Assert.Equal(3, leader.ActiveConnectionCount);
        }
        finally
        {
            foreach (PipeFollowerTransport follower in followers)
                await follower.DisposeAsync();
            await leader.DisposeAsync();
        }
    }

    [Fact]
    public async Task Leader_RejectsMissingHello_AndStaleSilentClient()
    {
        string pipe = UniquePipe();
        var options = new PipeTransportOptions
        {
            HelloTimeout = TimeSpan.FromMilliseconds(200),
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            StaleTimeout = TimeSpan.FromMilliseconds(250),
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
        };
        var leader = new PipeLeaderTransport(pipe, options);
        try
        {
            await leader.StartAsync();

            using (var silent = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await silent.ConnectAsync(cts.Token);
                Message? first = await FrameCodec.ReadAsync(silent, cts.Token);
                Assert.Null(first);
                Assert.Equal(0, leader.ActiveConnectionCount);
            }

            string? disconnectedCid = null;
            leader.PeerDisconnected = cid => disconnectedCid = cid;

            using (var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await raw.ConnectAsync(cts.Token);
                await FrameCodec.WriteAsync(raw, new Message
                {
                    Kind = MessageKind.Hello,
                    SenderCid = "raw",
                    Peer = TestData.Peer("raw"),
                }, cts.Token);

                await WaitUntilAsync(() => leader.ActiveConnectionCount == 1);
                await WaitUntilAsync(() => leader.ActiveConnectionCount == 0, TimeSpan.FromSeconds(2));
                Assert.Equal("raw", disconnectedCid);
            }
        }
        finally
        {
            await leader.DisposeAsync();
        }
    }

    [Fact]
    public async Task Follower_RetriesUntilLeaderStarts_AndReconnectsAfterRestart()
    {
        string pipe = UniquePipe();
        PipeTransportOptions options = FastOptions();
        var follower = new PipeFollowerTransport(
            pipe,
            () => new Message { Kind = MessageKind.Hello, SenderCid = "f1", Peer = TestData.Peer("f1") },
            options);

        var helloCount = 0;
        var leader1 = new PipeLeaderTransport(pipe, options);
        var leader2 = new PipeLeaderTransport(pipe, options);
        try
        {
            follower.Start();
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(follower.IsConnected);

            leader1.MessageReceived = m =>
            {
                if (m.Kind == MessageKind.Hello)
                    Interlocked.Increment(ref helloCount);
            };
            await leader1.StartAsync();
            await WaitUntilAsync(() => Volatile.Read(ref helloCount) == 1 && follower.IsConnected);

            await leader1.DisposeAsync();
            await WaitUntilAsync(() => !follower.IsConnected, TimeSpan.FromSeconds(3));

            leader2.MessageReceived = m =>
            {
                if (m.Kind == MessageKind.Hello)
                    Interlocked.Increment(ref helloCount);
            };
            await leader2.StartAsync();
            await WaitUntilAsync(() => Volatile.Read(ref helloCount) == 2 && follower.IsConnected, TimeSpan.FromSeconds(4));
        }
        finally
        {
            await follower.DisposeAsync();
            await leader1.DisposeAsync();
            await leader2.DisposeAsync();
        }
    }

    [Fact]
    public async Task DuplicateLeader_OnSamePipe_FailsToStart()
    {
        string pipe = UniquePipe();
        var leader1 = new PipeLeaderTransport(pipe, FastOptions());
        var leader2 = new PipeLeaderTransport(pipe, FastOptions());
        try
        {
            await leader1.StartAsync();
            Exception? error = Record.Exception(() =>
            {
                _ = leader2.StartAsync();
            });
            Assert.NotNull(error);
        }
        finally
        {
            await leader2.DisposeAsync();
            await leader1.DisposeAsync();
        }
    }

    [Fact]
    public async Task TransportCallbacks_CanBridgeThroughFrameworkPump()
    {
        string pipe = UniquePipe();
        PipeTransportOptions options = FastOptions();
        var leader = new PipeLeaderTransport(pipe, options);
        var follower = new PipeFollowerTransport(
            pipe,
            () => new Message { Kind = MessageKind.Hello, SenderCid = "f1", Peer = TestData.Peer("f1") },
            options);
        var pump = new FrameworkPump();
        var processed = new List<Message>();
        leader.MessageReceived = message => pump.Post(() =>
        {
            lock (processed)
                processed.Add(message);
        });

        try
        {
            await leader.StartAsync();
            follower.Start();

            await WaitUntilAsync(() => pump.PendingCount > 0);
            Assert.Empty(Snapshot(processed));

            int drained = pump.Drain();
            Assert.True(drained >= 1);
            Assert.Contains(Snapshot(processed), m => m.Kind == MessageKind.Hello);
        }
        finally
        {
            await follower.DisposeAsync();
            await leader.DisposeAsync();
        }
    }

    private static List<Message> Snapshot(List<Message> messages)
    {
        lock (messages)
            return [.. messages];
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var stopwatch = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? WaitTimeout;
        while (stopwatch.Elapsed < limit)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }

        Assert.True(condition(), $"Condition not met within {limit}.");
    }
}
