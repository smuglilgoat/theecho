using TheEcho.Core.Sync;

namespace TheEcho.Core.Sessions;

public enum LeaderAction
{
    Prepare,
    FormParty,
    QueueRun,
    StopLocal,
    Repair,
}

public interface ILeaderHost
{
    Task SendToFollowerAsync(string contentId, Message message, CancellationToken cancellationToken = default);

    Task OnLeaderActionAsync(LeaderAction action, SessionConfig? config, CancellationToken cancellationToken = default);
}

public sealed class LeaderTimeouts
{
    public TimeSpan Preflight { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Party { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan Queue { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan NavigationStart { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Run { get; init; } = TimeSpan.FromMinutes(40);
    public TimeSpan LeaveDuty { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan Stop { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Repair { get; init; } = TimeSpan.FromMinutes(12);
    public TimeSpan Reconnect { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed class LeaderSession
{
    private readonly PeerInfo self;
    private StopConditions stopConditions;
    private readonly ILeaderHost host;
    private readonly LeaderTimeouts timeouts;
    private readonly Func<DateTimeOffset> now;
    private readonly Func<string> sessionIdFactory;
    private readonly IReadOnlyDictionary<string, string>? autoDutyOverrides;
    private string pathFileName = SessionDefaults.PreferredPraetoriumPathFile;
    private string? pathFileBase64;
    private uint dutyTerritory = SessionDefaults.DefaultDutyTerritory;
    private RepairSettings repairSettings = new();
    private bool repairAfterRun;
    private readonly Dictionary<string, PeerInfo> followers = new();
    private readonly Dictionary<string, StateReport> states = new();
    private readonly Dictionary<string, DateTimeOffset> disconnectedSince = new();
    private DateTimeOffset phaseSince;
    private int commandSequence;

    public LeaderSession(
        PeerInfo self,
        StopConditions stopConditions,
        ILeaderHost host,
        LeaderTimeouts? timeouts = null,
        Func<DateTimeOffset>? now = null,
        Func<string>? sessionIdFactory = null,
        IReadOnlyDictionary<string, string>? autoDutyOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(self.ContentId))
            throw new ArgumentException("Self ContentId is required.", nameof(self));

        this.self = self;
        this.stopConditions = stopConditions ?? throw new ArgumentNullException(nameof(stopConditions));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.timeouts = timeouts ?? new LeaderTimeouts();
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.sessionIdFactory = sessionIdFactory ?? (() => Guid.NewGuid().ToString("N"));
        this.autoDutyOverrides = autoDutyOverrides;
        this.states[self.ContentId] = new StateReport { Phase = LocalPhase.Connected };
    }

    public LeaderPhase Phase { get; private set; } = LeaderPhase.Idle;
    public string? SessionId { get; private set; }
    public SessionConfig? Config { get; private set; }
    public string? Error { get; private set; }
    public StopReason StopReason { get; private set; } = StopReason.None;
    public int CompletedRuns => this.stopConditions.CompletedRuns;
    public IReadOnlyDictionary<string, PeerInfo> Followers => this.followers;
    public IReadOnlyDictionary<string, StateReport> PeerStates => this.states;
    public bool IsActive => this.Phase is not (LeaderPhase.Idle or LeaderPhase.Completed or LeaderPhase.Aborted);

    public event Action<RunCompletion>? RunCompleted;

    public async Task ReceiveAsync(Message message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message.Kind)
        {
            case MessageKind.Hello:
                await this.HandleHelloAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageKind.StateReport:
                await this.HandleStateReportAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageKind.Ack:
                await this.HandleAckAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageKind.Ping:
                if (message.SenderCid is { } cid && this.followers.ContainsKey(cid))
                {
                    await this.host.SendToFollowerAsync(cid, new Message
                    {
                        Kind = MessageKind.Pong,
                        SenderCid = this.self.ContentId,
                        SessionId = this.SessionId,
                    }, cancellationToken).ConfigureAwait(false);
                }

                break;
        }
    }

    public void SetTargetRunsBeforeStart(int targetRuns)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change target runs from phase {this.Phase}.");
        this.stopConditions = new StopConditions(
            targetRuns,
            this.stopConditions.MaxConsecutiveFailures,
            this.stopConditions.MaxDuration,
            this.stopConditions.StopItemId,
            this.stopConditions.StopItemCount,
            this.stopConditions.CompletedRuns);
    }

    public void SetDutyTerritoryBeforeStart(uint territoryType)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change duty from phase {this.Phase}.");
        if (territoryType == 0)
            throw new ArgumentOutOfRangeException(nameof(territoryType), "Duty territory must be non-zero.");
        this.dutyTerritory = territoryType;
    }

    public void SetCompletedRunsBeforeStart(int completedRuns)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change completed runs from phase {this.Phase}.");
        this.stopConditions = new StopConditions(
            this.stopConditions.TargetRuns,
            this.stopConditions.MaxConsecutiveFailures,
            this.stopConditions.MaxDuration,
            this.stopConditions.StopItemId,
            this.stopConditions.StopItemCount,
            completedRuns);
    }

    public void SetStopOptionsBeforeStart(TimeSpan? maxDuration, uint? stopItemId, int? stopItemCount)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change stop options from phase {this.Phase}.");
        this.stopConditions = new StopConditions(
            this.stopConditions.TargetRuns,
            this.stopConditions.MaxConsecutiveFailures,
            maxDuration,
            stopItemId,
            stopItemCount,
            this.stopConditions.CompletedRuns);
    }

    public void SetPathFileNameBeforeStart(string fileName, string? pathFileBase64 = null)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change path from phase {this.Phase}.");
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Path file name is required.", nameof(fileName));
        this.pathFileName = fileName.Trim();
        this.pathFileBase64 = pathFileBase64;
    }

    public void SetRepairBeforeStart(RepairSettings repair)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot change repair settings from phase {this.Phase}.");
        ArgumentNullException.ThrowIfNull(repair);
        if (repair.TriggerPercent is < 0 or > 99)
            throw new ArgumentOutOfRangeException(nameof(repair), "Repair threshold must be 0..99.");
        this.repairSettings = CloneRepair(repair);
    }

    public async Task<SessionConfig> StartAsync(CancellationToken cancellationToken = default)
    {
        if (this.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot start a session from phase {this.Phase}.");
        if (this.followers.Count != 3)
            throw new InvalidOperationException($"Three followers are required; {this.followers.Count} connected.");
        if (!this.states.TryGetValue(this.self.ContentId, out StateReport? selfState) || selfState.Error is not null || selfState.Phase == LocalPhase.Faulted)
            throw new InvalidOperationException("Leader preflight has not passed.");

        foreach (string cid in this.followers.Keys)
        {
            if (!this.states.TryGetValue(cid, out StateReport? state) || state.Phase != LocalPhase.Armed)
                throw new InvalidOperationException($"Follower {cid} is not armed.");
        }

        this.SessionId = this.sessionIdFactory();
        if (string.IsNullOrWhiteSpace(this.SessionId))
            throw new InvalidOperationException("Session id factory returned an empty id.");

        string[] expectedParty = [this.self.ContentId, .. this.followers.Keys.OrderBy(x => x, StringComparer.Ordinal)];
        this.Config = new SessionConfig
        {
            DutyTerritory = this.dutyTerritory,
            TargetRuns = this.stopConditions.TargetRuns,
            LeaderCid = this.self.ContentId,
            ExpectedPartyCids = expectedParty,
            PathFileName = this.pathFileName,
            PathFileBase64 = this.pathFileBase64,
            Repair = CloneRepair(this.repairSettings),
            StopItemId = this.stopConditions.StopItemId,
            StopItemCount = this.stopConditions.StopItemCount,
            TimeLimitMinutes = this.stopConditions.MaxDuration is { } duration ? (int)Math.Ceiling(duration.TotalMinutes) : null,
            AutoDutyOverrides = new Dictionary<string, string>(this.autoDutyOverrides ?? SessionDefaults.AutoDutyOverrides()),
        };

        this.Error = null;
        this.StopReason = StopReason.None;
        this.Phase = LeaderPhase.Preparing;
        this.phaseSince = this.now();
        this.stopConditions.Start(this.now());

        string configCommandId = this.NextCommandId("config");
        foreach (string cid in this.followers.Keys)
        {
            await this.host.SendToFollowerAsync(cid, new Message
            {
                Kind = MessageKind.SessionConfig,
                SenderCid = this.self.ContentId,
                SessionId = this.SessionId,
                CommandId = configCommandId,
                Config = CloneConfig(this.Config),
            }, cancellationToken).ConfigureAwait(false);
        }

        await this.host.OnLeaderActionAsync(LeaderAction.Prepare, this.Config, cancellationToken).ConfigureAwait(false);
        return this.Config;
    }

    public async Task ReportSelfStateAsync(StateReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        this.states[this.self.ContentId] = CloneReport(report);
        await this.EvaluateAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (!this.IsActive)
            return;

        TimeSpan? timeout = this.Phase switch
        {
            LeaderPhase.Preparing => this.timeouts.Preflight,
            LeaderPhase.FormingParty => this.timeouts.Party,
            LeaderPhase.Queuing => this.timeouts.Queue,
            LeaderPhase.StartingNavigation => this.timeouts.NavigationStart,
            LeaderPhase.Navigating => this.timeouts.Run,
            LeaderPhase.LeavingDuty => this.timeouts.LeaveDuty,
            LeaderPhase.Stopping => this.timeouts.Stop,
            LeaderPhase.Repairing => this.timeouts.Repair,
            _ => null,
        };

        DateTimeOffset current = this.now();
        if (this.stopConditions.IsTimeLimitReached(current))
        {
            this.StopReason = StopReason.TimeLimitReached;
            await this.StopAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach ((string cid, DateTimeOffset since) in this.disconnectedSince)
        {
            if (current - since >= this.timeouts.Reconnect)
            {
                await this.AbortAsync(
                    $"follower {cid} did not reconnect within {this.timeouts.Reconnect}",
                    cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (timeout is { } limit && current - this.phaseSince >= limit)
            await this.AbortAsync($"{this.Phase} timed out after {limit}", cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (this.Phase is LeaderPhase.Idle or LeaderPhase.Completed or LeaderPhase.Aborted or LeaderPhase.Stopping)
            return;

        this.Phase = LeaderPhase.Stopping;
        this.phaseSince = this.now();
        await this.BroadcastStopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task OnFollowerDisconnectedAsync(string contentId, CancellationToken cancellationToken = default)
    {
        if (!this.followers.ContainsKey(contentId))
            return;

        if (!this.IsActive)
        {
            this.followers.Remove(contentId);
            this.states.Remove(contentId);
            this.disconnectedSince.Remove(contentId);
            return;
        }

        StateReport previous = this.states.TryGetValue(contentId, out StateReport? found)
            ? found
            : new StateReport();
        StateReport disconnected = CloneReport(previous);
        disconnected.Phase = LocalPhase.Disconnected;
        disconnected.Error = null;
        this.states[contentId] = disconnected;
        this.disconnectedSince[contentId] = this.now();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task HandleHelloAsync(Message message, CancellationToken cancellationToken)
    {
        PeerInfo? peer = message.Peer;
        if (peer is null || string.IsNullOrWhiteSpace(peer.ContentId))
            return;

        string? reject = null;
        bool rejoin = false;
        if (peer.ProtocolVersion != ProtocolConstants.Version)
            reject = $"unsupported protocol version {peer.ProtocolVersion}";
        else if (peer.ContentId == this.self.ContentId)
            reject = "content id matches leader";
        else if (this.Phase != LeaderPhase.Idle)
        {
            if (this.SessionId is not null &&
                message.SessionId == this.SessionId &&
                this.followers.ContainsKey(peer.ContentId))
            {
                rejoin = true;
            }
            else
            {
                reject = "session active";
            }
        }
        else if (this.followers.ContainsKey(peer.ContentId))
            reject = "duplicate content id";
        else if (this.followers.Count >= 3)
            reject = "group already has three followers";

        if (reject is not null)
        {
            await this.host.SendToFollowerAsync(peer.ContentId, new Message
            {
                Kind = MessageKind.Welcome,
                SenderCid = this.self.ContentId,
                Peer = this.self,
                Error = reject,
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        this.followers[peer.ContentId] = peer;
        if (rejoin)
        {
            this.disconnectedSince.Remove(peer.ContentId);
            if (!this.states.TryGetValue(peer.ContentId, out StateReport? existing) ||
                existing.Phase == LocalPhase.Disconnected)
            {
                this.states[peer.ContentId] = new StateReport { Phase = LocalPhase.Connected };
            }
        }
        else
        {
            this.states[peer.ContentId] = new StateReport { Phase = LocalPhase.Connected };
        }

        await this.host.SendToFollowerAsync(peer.ContentId, new Message
        {
            Kind = MessageKind.Welcome,
            SenderCid = this.self.ContentId,
            SessionId = rejoin ? this.SessionId : null,
            Peer = this.self,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleStateReportAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.SenderCid is not { } cid || message.State is null || !this.followers.ContainsKey(cid))
            return;
        if (this.SessionId is not null && message.SessionId != this.SessionId)
            return;

        this.states[cid] = CloneReport(message.State);
        await this.EvaluateAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAckAsync(Message message, CancellationToken cancellationToken)
    {
        if (this.SessionId is null || message.SessionId != this.SessionId)
            return;
        if (message.Ack is { Success: false })
            await this.AbortAsync($"command {message.CommandId} failed: {message.Ack.Detail ?? "unknown error"}", cancellationToken).ConfigureAwait(false);
    }

    private async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        if (!this.IsActive || this.Config is null)
            return;

        foreach (string cid in this.Config.ExpectedPartyCids)
        {
            if (!this.states.TryGetValue(cid, out StateReport? state))
                return;
            if (state.Error is not null || state.Phase == LocalPhase.Faulted)
            {
                await this.AbortAsync($"peer {cid} faulted: {state.Error ?? "faulted"}", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        switch (this.Phase)
        {
            case LeaderPhase.Preparing when this.AllPeers(s => s.Phase == LocalPhase.Ready):
                this.Phase = LeaderPhase.FormingParty;
                this.phaseSince = this.now();
                await this.SendCommandToFollowersAsync(CommandType.FormParty, 1, cancellationToken).ConfigureAwait(false);
                await this.host.OnLeaderActionAsync(LeaderAction.FormParty, this.Config, cancellationToken).ConfigureAwait(false);
                break;

            case LeaderPhase.FormingParty when this.AllPeers(this.PartyMatches):
                await this.BeginRepairingOrContinueAsync(afterRun: false, cancellationToken).ConfigureAwait(false);
                break;

            case LeaderPhase.Repairing when this.AllPeers(s => s.Phase == LocalPhase.Repaired):
                if (this.repairAfterRun)
                    await this.FinishRunAfterRepairAsync(cancellationToken).ConfigureAwait(false);
                else
                    await this.EnterQueuingAsync(cancellationToken).ConfigureAwait(false);
                break;

            case LeaderPhase.Queuing when this.AllPeers(s => s.Territory == this.Config.DutyTerritory && s.DutyStarted):
                this.Phase = LeaderPhase.StartingNavigation;
                this.phaseSince = this.now();
                await this.SendCommandToFollowersAsync(CommandType.StartNavigation, this.CompletedRuns + 1, cancellationToken).ConfigureAwait(false);
                break;

            case LeaderPhase.StartingNavigation when this.AllPeers(s => s.AutoDutyNavigating):
                this.Phase = LeaderPhase.Navigating;
                this.phaseSince = this.now();
                break;

            case LeaderPhase.Navigating when this.AllPeers(s => s.DutyCompleted):
                this.Phase = LeaderPhase.LeavingDuty;
                this.phaseSince = this.now();
                break;

            case LeaderPhase.LeavingDuty when this.AllPeers(s => !s.BetweenAreas && s.Territory != this.Config.DutyTerritory && s.AutoDutyStopped):
                await this.HandleRunFinishedAsync(cancellationToken).ConfigureAwait(false);
                break;

            case LeaderPhase.Stopping when this.AllPeers(s => s.Phase == LocalPhase.Stopped):
                this.Phase = LeaderPhase.Completed;
                this.phaseSince = this.now();
                break;
        }
    }

    private async Task EnterQueuingAsync(CancellationToken cancellationToken)
    {
        this.Phase = LeaderPhase.Queuing;
        this.phaseSince = this.now();
        foreach (StateReport state in this.states.Values)
            state.DutyCompleted = false;

        await this.SendCommandToFollowersAsync(CommandType.AcceptQueue, this.CompletedRuns + 1, cancellationToken).ConfigureAwait(false);
        await this.host.OnLeaderActionAsync(LeaderAction.QueueRun, this.Config, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRunFinishedAsync(CancellationToken cancellationToken)
    {
        this.stopConditions.RecordCompletedRun();
        int? currentItemCount = this.states.TryGetValue(this.self.ContentId, out StateReport? selfState)
            ? selfState.StopItemCount
            : null;
        StopDecision decision = this.stopConditions.Evaluate(this.now(), currentItemCount);
        if (decision.ShouldStop)
            this.StopReason = decision.Reason;

        this.RunCompleted?.Invoke(new RunCompletion(this.CompletedRuns, this.stopConditions.TargetRuns, decision));
        await this.BeginRepairingOrContinueAsync(afterRun: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task BeginRepairingOrContinueAsync(bool afterRun, CancellationToken cancellationToken)
    {
        if (this.Config?.Repair is { Enabled: true })
        {
            this.repairAfterRun = afterRun;
            this.Phase = LeaderPhase.Repairing;
            this.phaseSince = this.now();
            int repairRun = afterRun ? Math.Max(1, this.CompletedRuns) : this.CompletedRuns + 1;
            await this.SendCommandToFollowersAsync(CommandType.Repair, repairRun, cancellationToken).ConfigureAwait(false);
            await this.host.OnLeaderActionAsync(LeaderAction.Repair, this.Config, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (afterRun)
            await this.FinishRunAfterRepairAsync(cancellationToken).ConfigureAwait(false);
        else
            await this.EnterQueuingAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task FinishRunAfterRepairAsync(CancellationToken cancellationToken)
    {
        if (this.StopReason != StopReason.None)
        {
            this.Phase = LeaderPhase.Stopping;
            this.phaseSince = this.now();
            await this.BroadcastStopAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await this.EnterQueuingAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task BroadcastStopAsync(CancellationToken cancellationToken)
    {
        await this.SendCommandToFollowersAsync(CommandType.Stop, this.CompletedRuns + 1, cancellationToken).ConfigureAwait(false);
        await this.host.OnLeaderActionAsync(LeaderAction.StopLocal, this.Config, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendCommandToFollowersAsync(CommandType type, int runNumber, CancellationToken cancellationToken)
    {
        string commandId = this.NextCommandId(type.ToString().ToLowerInvariant());
        foreach (string cid in this.followers.Keys)
        {
            await this.host.SendToFollowerAsync(cid, new Message
            {
                Kind = MessageKind.Command,
                SenderCid = this.self.ContentId,
                SessionId = this.SessionId,
                CommandId = commandId,
                Command = new Command { Type = type, RunNumber = runNumber },
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AbortAsync(string reason, CancellationToken cancellationToken)
    {
        if (this.Phase is LeaderPhase.Completed or LeaderPhase.Aborted)
            return;

        this.Phase = LeaderPhase.Aborted;
        this.Error = reason;
        this.phaseSince = this.now();
        await this.BroadcastStopAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool AllPeers(Func<StateReport, bool> predicate)
    {
        if (this.Config is null)
            return false;

        foreach (string cid in this.Config.ExpectedPartyCids)
        {
            if (!this.states.TryGetValue(cid, out StateReport? state) || !predicate(state))
                return false;
        }

        return true;
    }

    private bool PartyMatches(StateReport state)
    {
        if (this.Config is null || state.PartyLeaderCid != this.Config.LeaderCid)
            return false;
        if (state.PartyMemberCids.Length != this.Config.ExpectedPartyCids.Length)
            return false;

        var members = new HashSet<string>(state.PartyMemberCids, StringComparer.Ordinal);
        return members.SetEquals(this.Config.ExpectedPartyCids);
    }

    private string NextCommandId(string kind) => $"{kind}-{++this.commandSequence}";

    private static StateReport CloneReport(StateReport report) => new()
    {
        Phase = report.Phase,
        Territory = report.Territory,
        DutyStarted = report.DutyStarted,
        DutyCompleted = report.DutyCompleted,
        AutoDutyNavigating = report.AutoDutyNavigating,
        AutoDutyStopped = report.AutoDutyStopped,
        BetweenAreas = report.BetweenAreas,
        PartyMemberCids = [.. report.PartyMemberCids],
        PartyLeaderCid = report.PartyLeaderCid,
        Error = report.Error,
        PreflightChecks = [.. report.PreflightChecks],
        LowestGearPercent = report.LowestGearPercent,
        StopItemCount = report.StopItemCount,
    };

    private static SessionConfig CloneConfig(SessionConfig config) => new()
    {
        DutyTerritory = config.DutyTerritory,
        TargetRuns = config.TargetRuns,
        LeaderCid = config.LeaderCid,
        ExpectedPartyCids = [.. config.ExpectedPartyCids],
        PathFileName = config.PathFileName,
        PathFileBase64 = config.PathFileBase64,
        Repair = CloneRepair(config.Repair),
        StopItemId = config.StopItemId,
        StopItemCount = config.StopItemCount,
        TimeLimitMinutes = config.TimeLimitMinutes,
        AutoDutyOverrides = new Dictionary<string, string>(config.AutoDutyOverrides),
    };

    private static RepairSettings CloneRepair(RepairSettings repair) => new()
    {
        Enabled = repair.Enabled,
        TriggerPercent = repair.TriggerPercent,
        RepairSelf = repair.RepairSelf,
        RepairNpcDataId = repair.RepairNpcDataId,
        RepairNpcName = repair.RepairNpcName,
    };
}
