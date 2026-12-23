using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;
using TheEcho.Local;

namespace TheEcho.Sync;

public enum EchoRole
{
    None,
    Leader,
    Follower,
}

public sealed record LeaderPeerView(
    string ContentId,
    string Name,
    string WorldName,
    int WorldId,
    bool IsSelf,
    bool Connected,
    bool Armed,
    LocalPhase? Phase,
    string? Error,
    IReadOnlyDictionary<string, string> PluginVersions,
    IReadOnlyList<PreflightCheck> PreflightChecks,
    double? LowestGearPercent);

/// <summary>
/// Wires the pure session state machines and pipe transports to the local
/// Dalamud/AutoDuty/addon layer. Every method must run on the framework thread
/// (the framework pump delivers transport callbacks there).
/// </summary>
public sealed class EchoRuntime : IDisposable
{
    private const int TargetLoopsPerQueue = 1;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;
    private readonly AutoDutyClient autoDuty;
    private readonly GameStateReader stateReader;
    private readonly AddonActions addons;
    private readonly AutoDutyPathSelector pathSelector;
    private readonly RepairController repairController;
    private readonly FrameworkPump pump;
    private readonly LeaderHostAdapter leaderHost;
    private readonly FollowerHostAdapter followerHost;
    private readonly Dictionary<string, PeerInfo> knownPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> nextInviteUtc = new(StringComparer.Ordinal);

    private EchoRole role;
    private string groupName = PipeNames.DefaultGroup;
    private string pipeName = PipeNames.ForGroup(PipeNames.DefaultGroup);
    private PipeLeaderTransport? leaderTransport;
    private PipeFollowerTransport? followerTransport;
    private LeaderSession? leaderSession;
    private FollowerSession? followerSession;
    private PeerInfo? selfPeer;
    private int targetRuns = 1;
    private bool armRequested;
    private bool overridesApplied;
    private bool leaderPrepared;
    private string? leaderPrepareError;
    private string? leaderRunError;
    private bool leaderStopCompleted;
    private bool followerStopCompleted;
    private bool acceptInvitesActive;
    private DateTime nextLeavePartyUtc = DateTime.MinValue;
    private DateTime lastPollUtc = DateTime.MinValue;
    private DateTime lastAddonUtc = DateTime.MinValue;
    private int followerRunNumber;
    private string selectedPathFileName = SessionDefaults.PreferredPraetoriumPathFile;
    private uint selectedDutyTerritory = SessionDefaults.DefaultDutyTerritory;
    private RepairSettings repairSettings = new() { Enabled = true, TriggerPercent = 50 };
    private bool runNotificationsEnabled = true;
    private int timeLimitMinutes;
    private uint stopItemId;
    private int stopItemCount;
    private RepairRunState repairRunState;
    private string? repairError;
    private int lastSessionCompletedRuns;
    private StopReason lastSessionStopReason = StopReason.None;
    private LeaderPhase? lastSessionPhase;
    private string? lastSessionError;
    private SessionConfig? activeSessionConfig;
    private DateTime leaderLeavingSinceUtc = DateTime.MinValue;
    private DateTime leaderForceCleanupAfterUtc = DateTime.MinValue;
    private DateTime followerLeavingSinceUtc = DateTime.MinValue;
    private DateTime followerForceCleanupAfterUtc = DateTime.MinValue;
    private bool disposed;

    public EchoRuntime(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        AutoDutyClient autoDuty,
        GameStateReader stateReader,
        AddonActions addons)
    {
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.autoDuty = autoDuty ?? throw new ArgumentNullException(nameof(autoDuty));
        this.stateReader = stateReader ?? throw new ArgumentNullException(nameof(stateReader));
        this.addons = addons ?? throw new ArgumentNullException(nameof(addons));
        this.pathSelector = new AutoDutyPathSelector(log, pluginInterface);
        this.repairController = new RepairController(log);
        this.pump = new FrameworkPump(ex =>
        {
            this.LastError = ex.Message;
            this.log.Error($"Echo pump callback failed: {ex}");
        });
        this.leaderHost = new LeaderHostAdapter(this);
        this.followerHost = new FollowerHostAdapter(this);
    }

    public EchoRole Role => this.role;
    public string GroupName => this.groupName;
    public int TargetRuns => this.targetRuns;
    public LeaderSession? Leader => this.leaderSession;
    public FollowerSession? Follower => this.followerSession;
    public PreflightReport? LastPreflight { get; private set; }
    public string? LastError { get; private set; }
    public LocalObservation? LastObservation { get; private set; }
    public PeerInfo? SelfPeer => this.selfPeer;
    public PeerInfo? LeaderPeer => this.followerSession?.LeaderPeer;
    public bool LeaderListening => this.leaderTransport?.IsRunning == true;
    public int ConnectedFollowerCount => this.leaderTransport?.ActiveConnectionCount ?? 0;
    public bool FollowerConnected => this.followerTransport?.IsConnected == true;
    public int FollowerRunNumber => this.followerRunNumber;
    public int CompletedRuns => this.leaderSession?.CompletedRuns ?? 0;
    public LeaderPhase? LeaderSessionPhase => this.leaderSession?.Phase;
    public LocalPhase? FollowerPhase => this.followerSession?.Phase;
    public string? SessionId => this.leaderSession?.SessionId ?? this.followerSession?.SessionId;
    public string SelectedPathFileName => this.selectedPathFileName;
    public uint SelectedDutyTerritory => this.selectedDutyTerritory;
    public bool RunNotificationsEnabled => this.runNotificationsEnabled;
    public int TimeLimitMinutes => this.timeLimitMinutes;
    public uint StopItemId => this.stopItemId;
    public int StopItemCount => this.stopItemCount;
    public RepairSettings CurrentRepairSettings => new()
    {
        Enabled = this.repairSettings.Enabled,
        TriggerPercent = this.repairSettings.TriggerPercent,
        RepairSelf = this.repairSettings.RepairSelf,
        RepairNpcDataId = this.repairSettings.RepairNpcDataId,
        RepairNpcName = this.repairSettings.RepairNpcName,
    };
    public int LastSessionCompletedRuns => this.lastSessionCompletedRuns;
    public StopReason LastSessionStopReason => this.lastSessionStopReason;
    public LeaderPhase? LastSessionPhase => this.lastSessionPhase;
    public string? LastSessionError => this.lastSessionError;

    public PreflightReport RefreshPreflight()
    {
        this.ThrowIfDisposed();
        SessionConfig? config = this.role == EchoRole.Leader
            ? this.leaderSession?.Config
            : this.followerSession?.Config;
        uint territory = config?.DutyTerritory ?? this.selectedDutyTerritory;
        string? path = this.role == EchoRole.Leader
            ? this.leaderSession?.Config?.PathFileName ?? this.selectedPathFileName
            : this.followerSession?.Config?.PathFileName ?? this.selectedPathFileName;
        PreflightReport report = this.stateReader.CapturePreflight(config, path, territory);
        this.LastPreflight = report;
        return report;
    }

    public IReadOnlyList<string> GetAvailablePraetoriumPaths() =>
        this.stateReader.GetAvailablePraetoriumPathFiles();

    public IReadOnlyList<string> GetAvailablePathFiles() =>
        this.stateReader.GetAvailablePathFiles(this.selectedDutyTerritory);

    public IReadOnlyList<DutyOption> GetAvailableDuties() =>
        this.stateReader.GetAvailableDuties();

    public IReadOnlyList<RepairNpcOption> GetAvailableRepairNpcs() =>
        this.repairController.GetRepairNpcs();

    public void SetRunNotificationsEnabled(bool enabled)
    {
        this.ThrowIfDisposed();
        this.runNotificationsEnabled = enabled;
        this.SaveCharacterSettings();
    }

    public Task SetRepairSettingsAsync(RepairSettings settings)
    {
        this.ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.TriggerPercent is < 0 or > 99)
            throw new ArgumentOutOfRangeException(nameof(settings), "Repair threshold must be 0..99.");

        if (this.role == EchoRole.Leader &&
            this.leaderSession is { } session &&
            session.Phase != LeaderPhase.Idle)
        {
            throw new InvalidOperationException("Cannot change repair settings while a session is active.");
        }

        this.repairSettings = new RepairSettings
        {
            Enabled = settings.Enabled,
            TriggerPercent = settings.TriggerPercent,
            RepairSelf = settings.RepairSelf,
            RepairNpcDataId = settings.RepairNpcDataId,
            RepairNpcName = settings.RepairNpcName,
        };
        if (this.role == EchoRole.Leader && this.leaderSession is { } idleSession && idleSession.Phase == LeaderPhase.Idle)
            idleSession.SetRepairBeforeStart(this.repairSettings);
        this.SaveCharacterSettings();
        return Task.CompletedTask;
    }

    public Task SetDutyTerritoryAsync(uint territory)
    {
        this.ThrowIfDisposed();
        if (territory == 0)
            throw new ArgumentOutOfRangeException(nameof(territory), "Duty territory must be non-zero.");
        if (this.role == EchoRole.Leader &&
            this.leaderSession is { } session &&
            session.Phase != LeaderPhase.Idle)
        {
            throw new InvalidOperationException("Cannot change duty while a session is active.");
        }

        IReadOnlyList<string> paths = this.stateReader.GetAvailablePathFiles(territory);
        if (paths.Count == 0 && territory != SessionDefaults.DefaultDutyTerritory)
            throw new ArgumentException($"No AutoDuty paths found for territory {territory}.", nameof(territory));

        this.selectedDutyTerritory = territory;
        string defaultPath = this.stateReader.GetDefaultPathFile(territory);
        this.selectedPathFileName = defaultPath;
        if (this.role == EchoRole.Leader && this.leaderSession is { } idleSession && idleSession.Phase == LeaderPhase.Idle)
        {
            idleSession.SetDutyTerritoryBeforeStart(territory);
            idleSession.SetPathFileNameBeforeStart(defaultPath, this.ReadPathFileBase64(defaultPath));
        }

        this.SaveCharacterSettings();
        return Task.CompletedTask;
    }

    public Task SetStopOptionsAsync(int timeLimitMinutes, uint itemId, int itemCount)
    {
        this.ThrowIfDisposed();
        if (timeLimitMinutes < 0)
            throw new ArgumentOutOfRangeException(nameof(timeLimitMinutes), "Time limit must be 0 or more.");
        if (itemCount < 0)
            throw new ArgumentOutOfRangeException(nameof(itemCount), "Item stop count must be 0 or more.");
        if (this.role == EchoRole.Leader &&
            this.leaderSession is { } session &&
            session.Phase != LeaderPhase.Idle)
        {
            throw new InvalidOperationException("Cannot change stop conditions while a session is active.");
        }

        this.timeLimitMinutes = timeLimitMinutes;
        this.stopItemId = itemId;
        this.stopItemCount = itemCount;
        if (this.role == EchoRole.Leader && this.leaderSession is { } idleSession && idleSession.Phase == LeaderPhase.Idle)
            this.ApplyStopOptionsToSession(idleSession);
        this.SaveCharacterSettings();
        return Task.CompletedTask;
    }

    public void RepairAllNow()
    {
        this.ThrowIfDisposed();
        if (this.role != EchoRole.Leader)
            throw new InvalidOperationException("Repair all is only available on the leader.");
        if (this.leaderTransport is null)
            throw new InvalidOperationException("Leader transport is not started.");

        RepairSettings settings = this.CurrentRepairSettings;
        this.BeginLocalRepair(settings);
        int sent = 0;
        foreach (string cid in this.leaderTransport.ConnectedContentIds)
        {
            if (this.leaderTransport.TrySend(cid, new Message
                {
                    Kind = MessageKind.RepairNow,
                    SenderCid = this.selfPeer?.ContentId,
                    Repair = settings,
                }))
            {
                sent++;
            }
        }

        this.log.Information($"Manual repair check triggered locally and sent to {sent} follower(s).");
    }

    public async Task RetryResumeAsync()
    {
        this.ThrowIfDisposed();
        if (this.role != EchoRole.Leader || this.leaderSession is null)
            throw new InvalidOperationException("Leader session is not initialized.");
        if (this.leaderSession.Phase != LeaderPhase.Idle)
            throw new InvalidOperationException($"Cannot retry from phase {this.leaderSession.Phase}.");
        if (this.lastSessionPhase != LeaderPhase.Aborted)
            throw new InvalidOperationException("No aborted session to retry.");
        if (this.lastSessionCompletedRuns >= this.targetRuns)
            throw new InvalidOperationException("Target runs already reached.");

        this.leaderSession.SetCompletedRunsBeforeStart(this.lastSessionCompletedRuns);
        await this.StartAsync().ConfigureAwait(false);
    }

    private TimeSpan? CurrentMaxDuration =>
        this.timeLimitMinutes > 0 ? TimeSpan.FromMinutes(this.timeLimitMinutes) : null;

    private uint? EffectiveStopItemId =>
        this.stopItemId != 0 && this.stopItemCount >= 1 ? this.stopItemId : null;

    private int? EffectiveStopItemCount =>
        this.EffectiveStopItemId is null ? null : this.stopItemCount;

    private void ApplyStopOptionsToSession(LeaderSession session)
    {
        session.SetStopOptionsBeforeStart(
            this.CurrentMaxDuration,
            this.EffectiveStopItemId,
            this.EffectiveStopItemCount);
    }

    public Task SetPathFileNameAsync(string pathFileName)
    {
        this.ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(pathFileName))
            throw new ArgumentException("Path file name is required.", nameof(pathFileName));

        if (this.role == EchoRole.Leader &&
            this.leaderSession is { } session &&
            session.Phase != LeaderPhase.Idle)
        {
            throw new InvalidOperationException("Cannot change AutoDuty path while a session is active.");
        }

        IReadOnlyList<string> available = this.stateReader.GetAvailablePathFiles(this.selectedDutyTerritory);
        string? match = available.FirstOrDefault(
            name => string.Equals(name, pathFileName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new ArgumentException($"AutoDuty path file not found: {pathFileName}", nameof(pathFileName));

        this.selectedPathFileName = match;
        if (this.role == EchoRole.Leader && this.leaderSession is { } idleSession && idleSession.Phase == LeaderPhase.Idle)
            idleSession.SetPathFileNameBeforeStart(match, this.ReadPathFileBase64(match));
        this.SaveCharacterSettings();
        return Task.CompletedTask;
    }

    private string? ReadPathFileBase64(string pathFileName)
    {
        try
        {
            string path = Path.Combine(
                AutoDutyConfigInspector.GetPathsDirectory(this.pluginInterface.GetPluginConfigDirectory()),
                pathFileName);
            return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : null;
        }
        catch (Exception ex)
        {
            this.log.Debug($"Reading AutoDuty path file failed ({pathFileName}): {ex.Message}");
            return null;
        }
    }

    private async Task ArmFollowerWithPreflightAsync()
    {
        if (this.followerSession is null)
            throw new InvalidOperationException("Follower session is not initialized.");
        PreflightReport preflight = this.stateReader.CapturePreflight(
            null,
            this.selectedPathFileName,
            this.selectedDutyTerritory);
        this.LastPreflight = preflight;
        LocalObservation observation = this.stateReader.Observe(
            includePreflightProbes: false,
            this.selectedDutyTerritory);
        StateReport report = this.BuildStateReport(observation, LocalPhase.Armed, null);
        await this.followerSession.ArmAsync(report).ConfigureAwait(false);
    }

    public IReadOnlyList<LeaderPeerView> GetLeaderPeerViews()
    {
        if (this.role != EchoRole.Leader)
            return [];

        PeerInfo self = this.selfPeer ?? this.stateReader.GetPeerInfo();
        var peers = new Dictionary<string, PeerInfo>(this.knownPeers, StringComparer.Ordinal)
        {
            [self.ContentId] = self,
        };

        if (this.leaderSession is { } current)
        {
            foreach ((string cid, PeerInfo peer) in current.Followers)
                peers.TryAdd(cid, peer);
        }

        var connected = new HashSet<string>(
            this.leaderTransport?.ConnectedContentIds ?? [],
            StringComparer.Ordinal);

        var views = new List<LeaderPeerView>();
        foreach ((string cid, PeerInfo peer) in peers.OrderBy(
                     kv => kv.Key == self.ContentId ? string.Empty : kv.Value.Name,
                     StringComparer.OrdinalIgnoreCase))
        {
            StateReport? state = null;
            if (this.leaderSession is { } session &&
                session.PeerStates.TryGetValue(cid, out StateReport? found))
            {
                state = found;
            }

            bool isSelf = cid == self.ContentId;
            IReadOnlyList<PreflightCheck> checks = isSelf
                ? this.LastPreflight?.Checks ?? state?.PreflightChecks ?? []
                : state?.PreflightChecks ?? [];
            views.Add(new LeaderPeerView(
                cid,
                peer.Name,
                peer.WorldName,
                peer.WorldId,
                isSelf,
                isSelf || connected.Contains(cid),
                state?.Phase == LocalPhase.Armed,
                state?.Phase,
                state?.Error,
                new Dictionary<string, string>(peer.PluginVersions),
                checks,
                state?.LowestGearPercent ?? (isSelf ? this.LastObservation?.LowestGearPercent : null)));
        }

        return views;
    }

    public async Task SetRoleAsync(EchoRole newRole, string? newGroupName = null)
    {
        this.ThrowIfDisposed();
        if (newGroupName is not null)
        {
            string validatedPipe = PipeNames.ForGroup(newGroupName);
            this.groupName = newGroupName.Trim();
            this.pipeName = validatedPipe;
        }

        await this.StopRoleInternalAsync().ConfigureAwait(false);
        if (newRole == EchoRole.None)
            return;

        PeerInfo peer = this.stateReader.GetPeerInfo();
        if (string.IsNullOrEmpty(peer.ContentId) || peer.ContentId == "0")
            throw new InvalidOperationException("Character is not loaded yet; log in before choosing a role.");

        this.selfPeer = peer;
        this.role = newRole;
        this.LastError = null;
        this.LoadCharacterSettings(peer);
        this.LastPreflight = this.stateReader.CapturePreflight(
            null,
            this.selectedPathFileName,
            this.selectedDutyTerritory);

        try
        {
            if (newRole == EchoRole.Leader)
            {
                var transport = new PipeLeaderTransport(this.pipeName, null, msg => this.log.Debug($"[leader pipe] {msg}"));
                transport.MessageReceived = message => this.pump.Post(() => this.HandleLeaderMessage(message));
                transport.PeerDisconnected = cid => this.pump.Post(() => this.HandleLeaderDisconnected(cid));
                transport.TransportError = ex => this.pump.Post(() =>
                {
                    this.LastError = ex.Message;
                    this.log.Warning($"Leader pipe transport: {ex.Message}");
                });
                await transport.StartAsync().ConfigureAwait(false);
                this.leaderTransport = transport;
                this.CreateLeaderSession(replayConnectedPeers: false);
            }
            else
            {
                this.followerSession = new FollowerSession(peer, this.followerHost);
                var transport = new PipeFollowerTransport(
                    this.pipeName,
                    () => this.followerSession!.CreateHello(),
                    null,
                    msg => this.log.Debug($"[follower pipe] {msg}"));
                transport.MessageReceived = message => this.pump.Post(() => this.HandleFollowerMessage(message));
                transport.ConnectionChanged = connected => this.pump.Post(() => this.HandleFollowerConnectionChanged(connected));
                transport.TransportError = ex => this.pump.Post(() =>
                {
                    this.LastError = ex.Message;
                    this.log.Debug($"Follower pipe transport: {ex.Message}");
                });
                this.followerTransport = transport;
                transport.Start();
            }
        }
        catch
        {
            this.role = EchoRole.None;
            await this.StopRoleInternalAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SetTargetRunsAsync(int runs)
    {
        this.ThrowIfDisposed();
        if (runs < 1)
            throw new ArgumentOutOfRangeException(nameof(runs), "Target runs must be at least 1.");

        if (this.role == EchoRole.Leader && this.leaderSession is { } session)
        {
            if (session.Phase != LeaderPhase.Idle)
                throw new InvalidOperationException("Cannot change target runs while a session is active.");
            session.SetTargetRunsBeforeStart(runs);
        }

        this.targetRuns = runs;
        this.SaveCharacterSettings();
        return Task.CompletedTask;
    }

    public async Task StartAsync()
    {
        this.ThrowIfDisposed();
        this.LastError = null;

        if (this.role == EchoRole.Leader)
        {
            if (this.leaderTransport is null)
                throw new InvalidOperationException("Leader transport is not started.");

            if (this.leaderSession is null ||
                this.leaderSession.Phase is LeaderPhase.Completed or LeaderPhase.Aborted)
            {
                this.CreateLeaderSession(replayConnectedPeers: true);
            }

            LeaderSession session = this.leaderSession ??
                                    throw new InvalidOperationException("Leader session is not available.");
            if (session.Phase != LeaderPhase.Idle)
                throw new InvalidOperationException($"Leader session is in phase {session.Phase}.");

            session.SetTargetRunsBeforeStart(this.targetRuns);
            session.SetDutyTerritoryBeforeStart(this.selectedDutyTerritory);
            session.SetPathFileNameBeforeStart(this.selectedPathFileName, this.ReadPathFileBase64(this.selectedPathFileName));
            session.SetRepairBeforeStart(this.repairSettings);
            this.ApplyStopOptionsToSession(session);
            await session.StartAsync().ConfigureAwait(false);
            this.log.Information($"Echo leader session {session.SessionId} started for {this.targetRuns} run(s).");
            return;
        }

        if (this.role == EchoRole.Follower)
        {
            if (this.followerSession is null)
                throw new InvalidOperationException("Follower session is not initialized.");

            this.armRequested = true;
            if (this.followerSession.Phase is LocalPhase.Connected or LocalPhase.Stopped)
            {
                this.followerStopCompleted = false;
                this.ResetLeavingTracking();
                await this.ArmFollowerWithPreflightAsync().ConfigureAwait(false);
                this.log.Information("Echo follower armed.");
            }
            else if (this.followerSession.Phase == LocalPhase.Armed)
            {
                this.log.Debug("Echo follower already armed.");
            }

            return;
        }

        throw new InvalidOperationException("Choose the Leader or Follower role first.");
    }

    public async Task StopAsync()
    {
        this.ThrowIfDisposed();
        this.armRequested = false;

        if (this.role == EchoRole.Leader)
        {
            if (this.leaderSession is { IsActive: true } session)
                await session.StopAsync().ConfigureAwait(false);
            return;
        }

        if (this.role == EchoRole.Follower && this.followerSession is { } follower)
        {
            this.acceptInvitesActive = false;
            if (follower.SessionId is not null &&
                follower.Phase is not (LocalPhase.Disconnected or LocalPhase.Stopped or LocalPhase.Faulted))
            {
                LocalObservation observation = this.stateReader.Observe(includePreflightProbes: false);
                await follower.ReportStateAsync(
                    this.BuildStateReport(observation, LocalPhase.Faulted, "follower stopped locally")).ConfigureAwait(false);
            }

            this.LocalStopCleanup(stopAutoDuty: true);
            this.followerStopCompleted = true;
        }
    }

    public void OnFrameworkUpdate()
    {
        if (this.disposed)
            return;

        this.pump.Drain();

        DateTime now = DateTime.UtcNow;
        if ((now - this.lastAddonUtc).TotalMilliseconds >= 200)
        {
            this.lastAddonUtc = now;
            this.RunAddonAutomation();
        }

        if ((now - this.lastPollUtc).TotalMilliseconds >= 500)
        {
            this.lastPollUtc = now;
            this.PollAndPublish();
        }
    }

    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.StopRoleInternalAsync().GetAwaiter().GetResult();
    }

    private async Task StopRoleInternalAsync()
    {
        EchoRole previousRole = this.role;
        this.role = EchoRole.None;
        this.armRequested = false;
        this.acceptInvitesActive = false;

        if (previousRole != EchoRole.None)
            this.LocalStopCleanup(stopAutoDuty: true);
        else
            this.pathSelector.Restore();

        PipeLeaderTransport? leader = this.leaderTransport;
        PipeFollowerTransport? follower = this.followerTransport;
        this.leaderTransport = null;
        this.followerTransport = null;
        if (leader is not null)
        {
            try
            {
                await leader.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.log.Debug($"Leader transport dispose: {ex.Message}");
            }
        }

        if (follower is not null)
        {
            try
            {
                await follower.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.log.Debug($"Follower transport dispose: {ex.Message}");
            }
        }

        this.leaderSession = null;
        this.followerSession = null;
        this.knownPeers.Clear();
        this.nextInviteUtc.Clear();
        this.leaderPrepared = false;
        this.leaderPrepareError = null;
        this.leaderRunError = null;
        this.leaderStopCompleted = false;
        this.followerStopCompleted = false;
        this.overridesApplied = false;
        this.followerRunNumber = 0;
        this.activeSessionConfig = null;
        this.ResetLocalRepair();
        this.ResetLeavingTracking();
        this.lastSessionCompletedRuns = 0;
        this.lastSessionStopReason = StopReason.None;
        this.lastSessionPhase = null;
        this.lastSessionError = null;
        this.nextLeavePartyUtc = DateTime.MinValue;
    }

    private void CreateLeaderSession(bool replayConnectedPeers)
    {
        if (this.leaderSession is { } previous &&
            previous.Phase is LeaderPhase.Completed or LeaderPhase.Aborted)
        {
            this.lastSessionCompletedRuns = previous.CompletedRuns;
            this.lastSessionStopReason = previous.StopReason;
            this.lastSessionPhase = previous.Phase;
            this.lastSessionError = previous.Error;
        }

        this.selfPeer = this.stateReader.GetPeerInfo();
        if (string.IsNullOrEmpty(this.selfPeer.ContentId) || this.selfPeer.ContentId == "0")
            throw new InvalidOperationException("Leader character is not loaded.");

        this.leaderSession = new LeaderSession(this.selfPeer, new StopConditions(this.targetRuns), this.leaderHost);
        this.leaderSession.SetDutyTerritoryBeforeStart(this.selectedDutyTerritory);
        this.leaderSession.SetPathFileNameBeforeStart(this.selectedPathFileName, this.ReadPathFileBase64(this.selectedPathFileName));
        this.ApplyStopOptionsToSession(this.leaderSession);
        this.leaderSession.SetRepairBeforeStart(this.repairSettings);
        this.leaderSession.RunCompleted += this.OnLeaderRunCompleted;
        this.ResetLocalRepair();
        this.leaderPrepared = false;
        this.leaderPrepareError = null;
        this.leaderRunError = null;
        this.leaderStopCompleted = false;
        this.knownPeers[this.selfPeer.ContentId] = this.selfPeer;

        if (!replayConnectedPeers || this.leaderTransport is null)
            return;

        foreach (string cid in this.leaderTransport.ConnectedContentIds)
        {
            if (!this.knownPeers.TryGetValue(cid, out PeerInfo? peer))
                continue;
            ExecuteSync(
                () => this.leaderSession!.ReceiveAsync(new Message
                {
                    Kind = MessageKind.Hello,
                    SenderCid = cid,
                    Peer = peer,
                }),
                $"replay hello {cid}");
        }
    }

    private void HandleLeaderMessage(Message message)
    {
        if (this.role != EchoRole.Leader)
            return;

        if (message.Kind == MessageKind.Hello && message.Peer is not null)
            this.knownPeers[message.Peer.ContentId] = message.Peer;

        bool recreated = false;
        if (this.leaderSession is null ||
            this.leaderSession.Phase is LeaderPhase.Completed or LeaderPhase.Aborted)
        {
            this.CreateLeaderSession(replayConnectedPeers: true);
            recreated = true;
        }

        if (recreated && message.Kind == MessageKind.Hello)
            return; // replay includes this peer

        ExecuteSync(() => this.leaderSession!.ReceiveAsync(message), $"leader message {message.Kind}");
    }

    private void HandleLeaderDisconnected(string contentId)
    {
        if (this.role != EchoRole.Leader)
            return;

        this.knownPeers.Remove(contentId);
        if (this.leaderSession is not null)
            ExecuteSync(() => this.leaderSession.OnFollowerDisconnectedAsync(contentId), $"leader disconnect {contentId}");
    }

    private void HandleFollowerMessage(Message message)
    {
        if (this.role != EchoRole.Follower || this.followerSession is null)
            return;

        if (message.Kind == MessageKind.RepairNow)
        {
            if (message.Repair is not null)
                this.BeginLocalRepair(message.Repair);
            return;
        }

        if (message.Kind == MessageKind.Welcome)
        {
            if (!string.IsNullOrEmpty(message.Error))
                this.LastError = message.Error;
            else
                this.LastError = null;
        }

        ExecuteSync(() => this.followerSession.ReceiveAsync(message), $"follower message {message.Kind}");

        if (message.Kind == MessageKind.Welcome &&
            string.IsNullOrEmpty(message.Error) &&
            this.armRequested &&
            this.followerSession.Phase == LocalPhase.Connected)
        {
            ExecuteSync(() => this.ArmFollowerWithPreflightAsync(), "follower arm after Welcome");
        }
    }

    private void HandleFollowerConnectionChanged(bool connected)
    {
        if (this.role != EchoRole.Follower)
            return;

        if (connected)
        {
            this.log.Information("Follower transport reconnected.");
            return;
        }

        this.log.Warning("Follower transport disconnected; preserving local session for reconnect.");
    }

    private void PollAndPublish()
    {
        try
        {
            this.PollLocalRepair();
            if (this.role == EchoRole.Leader)
                this.PollLeader();
            else if (this.role == EchoRole.Follower)
                this.PollFollower();
        }
        catch (Exception ex)
        {
            this.LastError = ex.Message;
            this.log.Error($"Echo poll failed: {ex}");
        }
    }

    private void ResetLeavingTracking()
    {
        this.leaderLeavingSinceUtc = DateTime.MinValue;
        this.leaderForceCleanupAfterUtc = DateTime.MinValue;
        this.followerLeavingSinceUtc = DateTime.MinValue;
        this.followerForceCleanupAfterUtc = DateTime.MinValue;
    }

    private string GetSettingsDirectory()
    {
        try
        {
            return Path.Combine(this.pluginInterface.GetPluginConfigDirectory(), "characters");
        }
        catch
        {
            return string.Empty;
        }
    }

    private void LoadCharacterSettings(PeerInfo peer)
    {
        CharacterSettings? loaded = CharacterSettingsStore.Load(this.GetSettingsDirectory(), peer.ContentId);
        if (loaded is null)
            return;

        this.runNotificationsEnabled = loaded.RunNotificationsEnabled;
        if (loaded.Repair is not null)
        {
            this.repairSettings = new RepairSettings
            {
                Enabled = loaded.Repair.Enabled,
                TriggerPercent = Math.Clamp(loaded.Repair.TriggerPercent, 0, 99),
                RepairSelf = loaded.Repair.RepairSelf,
                RepairNpcDataId = loaded.Repair.RepairNpcDataId,
                RepairNpcName = loaded.Repair.RepairNpcName ?? string.Empty,
            };
        }

        if (loaded.DutyTerritory != 0)
        {
            IReadOnlyList<string> loadedDutyPaths = this.stateReader.GetAvailablePathFiles(loaded.DutyTerritory);
            if (loadedDutyPaths.Count > 0 || loaded.DutyTerritory == SessionDefaults.DefaultDutyTerritory)
                this.selectedDutyTerritory = loaded.DutyTerritory;
        }

        if (!string.IsNullOrWhiteSpace(loaded.SelectedPathFileName))
            this.selectedPathFileName = loaded.SelectedPathFileName;
        IReadOnlyList<string> paths = this.stateReader.GetAvailablePathFiles(this.selectedDutyTerritory);
        if (paths.Count > 0 && !paths.Contains(this.selectedPathFileName, StringComparer.OrdinalIgnoreCase))
            this.selectedPathFileName = this.stateReader.GetDefaultPathFile(this.selectedDutyTerritory);
        if (loaded.TargetRuns >= 1)
            this.targetRuns = loaded.TargetRuns;
        this.timeLimitMinutes = Math.Max(0, loaded.TimeLimitMinutes);
        this.stopItemId = loaded.StopItemId;
        this.stopItemCount = Math.Max(0, loaded.StopItemCount);
    }

    private void SaveCharacterSettings()
    {
        if (this.selfPeer is null || string.IsNullOrEmpty(this.selfPeer.ContentId))
            return;
        string directory = this.GetSettingsDirectory();
        if (string.IsNullOrEmpty(directory))
            return;
        var settings = new CharacterSettings
        {
            RunNotificationsEnabled = this.runNotificationsEnabled,
            Repair = this.CurrentRepairSettings,
            SelectedPathFileName = this.selectedPathFileName,
            DutyTerritory = this.selectedDutyTerritory,
            TargetRuns = this.targetRuns,
            TimeLimitMinutes = this.timeLimitMinutes,
            StopItemId = this.stopItemId,
            StopItemCount = this.stopItemCount,
        };
        if (!CharacterSettingsStore.Save(directory, this.selfPeer.ContentId, settings, out string? error))
            this.log.Debug($"Saving Echo character settings failed: {error}");
    }

    private int? GetActiveStopItemCount() =>
        this.activeSessionConfig?.StopItemId is { } id && id != 0
            ? this.stateReader.GetItemCount(id)
            : null;

    private StateReport BuildStateReport(LocalObservation observation, LocalPhase phase, string? error)
    {
        StateReport report = observation.ToStateReport(phase, error, this.LastPreflight?.Checks);
        report.StopItemCount = this.GetActiveStopItemCount();
        return report;
    }

    private void ResetLocalRepair()
    {
        this.repairController.Cancel();
        this.repairRunState = RepairRunState.Idle;
        this.repairError = null;
    }

    private void BeginLocalRepair(RepairSettings? settings)
    {
        this.repairController.Cancel();
        this.repairError = null;
        if (settings is null || !settings.Enabled)
        {
            this.log.Debug("Repair check skipped: auto repair disabled.");
            this.repairRunState = RepairRunState.Done;
            return;
        }

        RepairBeginResult result = this.repairController.Begin(settings);
        switch (result.Outcome)
        {
            case RepairBeginOutcome.NotNeeded:
                this.log.Information(
                    $"Repair check passed: lowest gear {result.LowestPercent:0.#}% is above trigger {settings.TriggerPercent}%.");
                this.repairRunState = RepairRunState.Done;
                break;
            case RepairBeginOutcome.Started:
                this.log.Information(
                    $"Repair check triggered: lowest gear {result.LowestPercent:0.#}% <= {settings.TriggerPercent}%; repairing at {DescribeRepairLocation(settings)}.");
                this.repairRunState = RepairRunState.Running;
                break;
            default:
                this.repairError = result.Error ?? "repair failed to start";
                this.repairRunState = RepairRunState.Failed;
                this.log.Warning($"Repair check failed: {this.repairError}");
                break;
        }
    }

    private void PollLocalRepair()
    {
        if (this.repairRunState != RepairRunState.Running)
            return;

        RepairPollResult result = this.repairController.Poll();
        if (result.Running)
            return;
        if (result.Success)
        {
            this.repairRunState = RepairRunState.Done;
            this.log.Information($"Repair completed: lowest gear {result.LowestPercent:0.#}%.");
        }
        else
        {
            this.repairRunState = RepairRunState.Failed;
            this.repairError = result.Error ?? "repair failed";
            this.log.Warning($"Repair failed: {this.repairError}");
        }
    }

    private static string DescribeRepairLocation(RepairSettings settings) =>
        settings.RepairSelf
            ? "self repair"
            : settings.RepairNpcDataId == 0
                ? "Grand Company inn"
                : $"{settings.RepairNpcName} (#{settings.RepairNpcDataId})";

    private void OnLeaderRunCompleted(RunCompletion completion)
    {
        string text = RunNotificationText.Format(completion);
        this.log.Information($"Echo run completed: {text}");
        if (!this.runNotificationsEnabled)
            return;

        try
        {
            Svc.NotificationManager.AddNotification(new Notification
            {
                Title = "The Echo",
                Content = text,
                Type = completion.Decision.ShouldStop ? NotificationType.Success : NotificationType.Info,
            });
        }
        catch (Exception ex)
        {
            this.log.Debug($"Echo notification failed: {ex.Message}");
        }
    }

    private string? ApplySessionOverrides()
    {
        if (this.activeSessionConfig is null)
            return "missing session config";

        IpcValueResult<bool> push = this.autoDuty.PushConfigOverrides(this.activeSessionConfig.AutoDutyOverrides);
        if (!push.Ok || !push.Value)
            return $"AutoDuty override push failed: {push.Error ?? "provider returned false"}";

        if (!this.pathSelector.Apply(this.activeSessionConfig.DutyTerritory, this.activeSessionConfig.PathFileName, out string? pathError))
            return pathError ?? "AutoDuty path selection override failed";

        this.overridesApplied = true;
        IpcCallResult leveling = this.autoDuty.SetLevelingMode(0);
        return leveling.Ok ? null : leveling.Error;
    }

    private void ForceRunExitCleanup(string reason)
    {
        this.log.Warning($"Echo forcing run exit cleanup: {reason}");
        this.LocalStopCleanup(stopAutoDuty: true);
    }

    private LocalPhase ComputeFollowerPhase(FollowerSession session, LocalObservation observation)
    {
        if (this.followerStopCompleted)
            return LocalPhase.Stopped;

        LocalPhase phase = session.Phase;
        if (phase is LocalPhase.Repairing or LocalPhase.Repaired)
        {
            if (this.repairRunState == RepairRunState.Failed)
                return LocalPhase.Faulted;
            if (this.repairRunState == RepairRunState.Done)
                return LocalPhase.Repaired;
            return LocalPhase.Repairing;
        }

        if (phase is LocalPhase.StartingNavigation or LocalPhase.Navigating or LocalPhase.Leaving or LocalPhase.InDuty)
        {
            if (observation.DutyCompleted)
                return LocalPhase.Leaving;
            if (observation.AutoDutyNavigating)
                return LocalPhase.Navigating;
            if (phase == LocalPhase.Leaving)
                return LocalPhase.Leaving;
        }

        return phase;
    }

    private void PollLeader()
    {
        LeaderSession? session = this.leaderSession;
        if (session is null)
            return;

        if (session.Phase is LeaderPhase.Completed or LeaderPhase.Aborted)
        {
            this.CreateLeaderSession(replayConnectedPeers: true);
            return;
        }

        if (session.Phase == LeaderPhase.Idle)
        {
            this.LastObservation = this.stateReader.Observe(
                includePreflightProbes: false,
                this.selectedDutyTerritory);
            return;
        }

        LocalObservation observation = this.stateReader.Observe(
            includePreflightProbes: false,
            session.Config?.DutyTerritory ?? this.selectedDutyTerritory);
        this.LastObservation = observation;
        string? error = this.leaderPrepareError ?? this.leaderRunError;
        LocalPhase phase = error is not null
            ? LocalPhase.Faulted
            : this.leaderStopCompleted
                ? LocalPhase.Stopped
                : this.leaderPrepared
                    ? LocalPhase.Ready
                    : LocalPhase.Preparing;
        if (session.Phase == LeaderPhase.Repairing)
        {
            if (this.repairRunState == RepairRunState.Failed)
            {
                error = this.repairError ?? "repair failed";
                phase = LocalPhase.Faulted;
            }
            else
            {
                error = null;
                phase = this.repairRunState == RepairRunState.Done ? LocalPhase.Repaired : LocalPhase.Repairing;
            }
        }

        StateReport report = this.BuildStateReport(observation, phase, error);
        ExecuteSync(() => session.ReportSelfStateAsync(report), "leader self state");

        if (session.Phase == LeaderPhase.LeavingDuty)
        {
            DateTime now = DateTime.UtcNow;
            if (this.leaderLeavingSinceUtc == DateTime.MinValue)
                this.leaderLeavingSinceUtc = now;

            uint targetTerritory = this.activeSessionConfig?.DutyTerritory ?? this.selectedDutyTerritory;
            bool stillStuck = observation.Territory == targetTerritory || !observation.AutoDutyStopped;
            if (stillStuck &&
                now - this.leaderLeavingSinceUtc >= TimeSpan.FromSeconds(2) &&
                now >= this.leaderForceCleanupAfterUtc)
            {
                this.ForceRunExitCleanup("leader still in duty or AutoDuty not stopped after LeavingDuty");
                this.leaderForceCleanupAfterUtc = now.AddSeconds(2);
                observation = this.stateReader.Observe(includePreflightProbes: false);
                this.LastObservation = observation;
                report = this.BuildStateReport(observation, phase, error);
                ExecuteSync(() => session.ReportSelfStateAsync(report), "leader post-cleanup state");
            }
        }
        else
        {
            this.leaderLeavingSinceUtc = DateTime.MinValue;
            this.leaderForceCleanupAfterUtc = DateTime.MinValue;
        }

        ExecuteSync(() => session.TickAsync(), "leader tick");
    }

    private void PollFollower()
    {
        FollowerSession? session = this.followerSession;
        if (session is null ||
            session.Phase == LocalPhase.Disconnected ||
            (session.SessionId is null && session.Phase != LocalPhase.Armed))
            return;

        LocalObservation observation = this.stateReader.Observe(
            includePreflightProbes: false,
            session.Config?.DutyTerritory ?? this.selectedDutyTerritory);
        this.LastObservation = observation;
        LocalPhase phase = this.ComputeFollowerPhase(session, observation);
        string? error = phase == LocalPhase.Faulted ? (this.repairError ?? session.LatestReport?.Error) : null;
        StateReport report = this.BuildStateReport(observation, phase, error);
        ExecuteSync(() => session.ReportStateAsync(report), "follower state report");

        if (phase == LocalPhase.Leaving)
        {
            DateTime now = DateTime.UtcNow;
            if (this.followerLeavingSinceUtc == DateTime.MinValue)
                this.followerLeavingSinceUtc = now;

            uint targetTerritory = this.activeSessionConfig?.DutyTerritory ?? this.selectedDutyTerritory;
            bool stillStuck = observation.Territory == targetTerritory || !observation.AutoDutyStopped;
            if (stillStuck &&
                now - this.followerLeavingSinceUtc >= TimeSpan.FromSeconds(2) &&
                now >= this.followerForceCleanupAfterUtc)
            {
                this.ForceRunExitCleanup("follower still in duty or AutoDuty not stopped after completion");
                this.followerForceCleanupAfterUtc = now.AddSeconds(2);
                observation = this.stateReader.Observe(includePreflightProbes: false);
                this.LastObservation = observation;
                phase = this.ComputeFollowerPhase(session, observation);
                report = this.BuildStateReport(observation, phase, error);
                ExecuteSync(() => session.ReportStateAsync(report), "follower post-cleanup state");
            }
        }
        else
        {
            this.followerLeavingSinceUtc = DateTime.MinValue;
            this.followerForceCleanupAfterUtc = DateTime.MinValue;
        }
    }

    private void RunAddonAutomation()
    {
        try
        {
            if (this.role == EchoRole.Leader)
                this.RunLeaderPartyAutomation();
            else if (this.role == EchoRole.Follower)
                this.RunFollowerAddonAutomation();
        }
        catch (Exception ex)
        {
            this.LastError = ex.Message;
            this.log.Error($"Echo addon automation failed: {ex}");
        }
    }

    private void RunLeaderPartyAutomation()
    {
        if (this.leaderSession is not { Phase: LeaderPhase.FormingParty, Config: { } config } || this.selfPeer is null)
            return;

        (string[] cids, string? leaderCid) = this.stateReader.GetPartySnapshot();
        string[] expected = config.ExpectedPartyCids;
        var present = new HashSet<string>(cids, StringComparer.Ordinal);
        bool hasUnexpected = cids.Any(c => !expected.Contains(c, StringComparer.Ordinal));

        if (hasUnexpected || (leaderCid is not null && leaderCid != this.selfPeer.ContentId))
        {
            DateTime now = DateTime.UtcNow;
            if (now >= this.nextLeavePartyUtc)
            {
                if (this.addons.TryLeaveParty())
                    this.nextLeavePartyUtc = now.AddSeconds(1.5);
            }

            return;
        }

        if (cids.Length == expected.Length &&
            expected.All(present.Contains) &&
            leaderCid == this.selfPeer.ContentId)
        {
            return;
        }

        foreach (string cid in expected)
        {
            if (cid == this.selfPeer.ContentId || present.Contains(cid))
                continue;
            if (!this.knownPeers.TryGetValue(cid, out PeerInfo? peer))
                continue;

            DateTime now = DateTime.UtcNow;
            if (this.nextInviteUtc.TryGetValue(cid, out DateTime next) && now < next)
                continue;

            this.addons.TryInviteToParty(peer);
            this.nextInviteUtc[cid] = now.AddSeconds(2);
        }
    }

    private void RunFollowerAddonAutomation()
    {
        if (this.followerSession is not { } session)
            return;

        if (this.acceptInvitesActive &&
            session.LeaderPeer is { } leader &&
            session.Config is { } config)
        {
            (string[] cids, _) = this.stateReader.GetPartySnapshot();
            string[] expected = config.ExpectedPartyCids;
            bool hasUnexpected = cids.Length > 1 && cids.Any(c => !expected.Contains(c, StringComparer.Ordinal));
            if (hasUnexpected)
            {
                DateTime now = DateTime.UtcNow;
                if (now >= this.nextLeavePartyUtc)
                {
                    if (this.addons.TryLeaveParty())
                        this.nextLeavePartyUtc = now.AddSeconds(1.5);
                }

                return;
            }

            this.addons.TryAcceptPartyInvite(leader);
        }

        if (session.Phase == LocalPhase.Queuing)
            this.addons.TryAcceptDutyPop();
    }

    private async Task HandleLeaderActionAsync(LeaderAction action, SessionConfig? config)
    {
        switch (action)
        {
            case LeaderAction.Prepare:
                this.leaderStopCompleted = false;
                this.leaderPrepared = false;
                this.leaderPrepareError = null;
                this.leaderRunError = null;
                this.nextInviteUtc.Clear();
                this.nextLeavePartyUtc = DateTime.MinValue;
                this.ResetLocalRepair();
                this.PrepareLeaderLocal(config);
                break;

            case LeaderAction.Repair:
                this.BeginLocalRepair(config?.Repair);
                break;

            case LeaderAction.FormParty:
                this.nextInviteUtc.Clear();
                this.nextLeavePartyUtc = DateTime.MinValue;
                break;

            case LeaderAction.QueueRun:
                this.QueueLeaderRun();
                break;

            case LeaderAction.StopLocal:
                this.LocalStopCleanup(stopAutoDuty: true);
                this.leaderStopCompleted = true;
                break;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void PrepareLeaderLocal(SessionConfig? config)
    {
        string? error = null;
        if (config is null)
        {
            this.activeSessionConfig = null;
            error = "missing session config";
        }
        else
        {
            this.activeSessionConfig = config;
            this.ResetLeavingTracking();
            IpcValueResult<bool> stopped = this.autoDuty.IsStopped();
            if (stopped.Ok && !stopped.Value)
                this.autoDuty.Stop();

            error = this.ApplySessionOverrides();
        }

        PreflightReport report = this.stateReader.CapturePreflight(config, config?.PathFileName);
        this.LastPreflight = report;
        error ??= report.Passed ? null : report.FailureSummary;

        this.leaderPrepared = error is null;
        this.leaderPrepareError = error;
        if (error is not null)
            this.log.Warning($"Leader prepare failed: {error}");
    }

    private void QueueLeaderRun()
    {
        this.leaderRunError = null;
        this.leaderLeavingSinceUtc = DateTime.MinValue;
        this.leaderForceCleanupAfterUtc = DateTime.MinValue;

        string? overrideError = this.ApplySessionOverrides();
        if (overrideError is not null)
        {
            this.leaderRunError = overrideError;
            return;
        }

        uint territory = this.activeSessionConfig?.DutyTerritory ?? this.selectedDutyTerritory;
        IpcCallResult run = this.autoDuty.Run(territory, TargetLoopsPerQueue, bareMode: true);
        if (!run.Ok)
            this.leaderRunError = run.Error ?? "AutoDuty.Run failed";
        else
            this.log.Information($"Leader queued duty {territory} (AutoDuty.Run {territory}, 1, bareMode=true).");
    }

    private async Task HandleFollowerActionAsync(FollowerAction action, SessionConfig? config, Command? command)
    {
        if (command is { RunNumber: > 0 })
            this.followerRunNumber = command.RunNumber;

        switch (action)
        {
            case FollowerAction.Prepare:
                this.ResetLocalRepair();
                await this.PrepareFollowerLocalAsync(config).ConfigureAwait(false);
                break;

            case FollowerAction.FormParty:
                this.acceptInvitesActive = true;
                this.followerStopCompleted = false;
                this.nextLeavePartyUtc = DateTime.MinValue;
                break;

            case FollowerAction.AcceptQueue:
                this.acceptInvitesActive = false;
                this.followerStopCompleted = false;
                this.ResetLeavingTracking();
                this.ResetLocalRepair();
                break;

            case FollowerAction.StartNavigation:
                this.followerStopCompleted = false;
                this.ResetLeavingTracking();
                this.ResetLocalRepair();
                this.StartFollowerNavigation();
                break;

            case FollowerAction.Repair:
                this.BeginLocalRepair(config?.Repair);
                break;

            case FollowerAction.Stop:
                this.acceptInvitesActive = false;
                this.armRequested = false;
                this.LocalStopCleanup(stopAutoDuty: true);
                this.followerStopCompleted = true;
                this.ResetLeavingTracking();
                break;
        }
    }

    private async Task PrepareFollowerLocalAsync(SessionConfig? config)
    {
        this.followerStopCompleted = false;
        this.acceptInvitesActive = false;
        this.followerRunNumber = 0;
        this.nextInviteUtc.Clear();
        this.nextLeavePartyUtc = DateTime.MinValue;

        string? error = null;
        if (config is null)
        {
            this.activeSessionConfig = null;
            error = "missing session config";
        }
        else
        {
            this.activeSessionConfig = config;
            this.ResetLeavingTracking();
            IpcValueResult<bool> stopped = this.autoDuty.IsStopped();
            if (stopped.Ok && !stopped.Value)
                this.autoDuty.Stop();

            if (!string.IsNullOrEmpty(config.PathFileBase64))
            {
                if (!this.pathSelector.EnsurePathFile(config.PathFileName, config.PathFileBase64, out string? pathFileError))
                    error = pathFileError;
            }

            if (error is null)
                error = this.ApplySessionOverrides();
        }

        PreflightReport report = this.stateReader.CapturePreflight(config, config?.PathFileName);
        this.LastPreflight = report;
        error ??= report.Passed ? null : report.FailureSummary;

        if (this.followerSession is { } session)
            await session.ReportPreflightResultAsync(error is null, error, report.Checks).ConfigureAwait(false);

        if (error is not null)
            this.log.Warning($"Follower prepare failed: {error}");
    }

    private void StartFollowerNavigation()
    {
        this.leaderRunError = null;
        this.followerLeavingSinceUtc = DateTime.MinValue;
        this.followerForceCleanupAfterUtc = DateTime.MinValue;

        string? overrideError = this.ApplySessionOverrides();
        if (overrideError is not null)
        {
            this.FailFollowerNavigation(overrideError);
            return;
        }

        uint territory = this.activeSessionConfig?.DutyTerritory ?? this.selectedDutyTerritory;
        IpcCallResult run = this.autoDuty.Run(territory, TargetLoopsPerQueue, bareMode: true);
        if (!run.Ok)
        {
            this.FailFollowerNavigation(run.Error ?? "AutoDuty.Run failed");
            return;
        }

        this.log.Information("Follower started AutoDuty navigation.");
    }

    private void FailFollowerNavigation(string error)
    {
        this.LastError = error;
        if (this.followerSession is { } session)
        {
            LocalObservation observation = this.stateReader.Observe(includePreflightProbes: false);
            ExecuteSync(
                () => session.ReportStateAsync(this.BuildStateReport(observation, LocalPhase.Faulted, error)),
                "follower start navigation failure");
        }
    }

    private void LocalStopCleanup(bool stopAutoDuty)
    {
        this.ResetLocalRepair();
        this.pathSelector.Restore();

        if (stopAutoDuty)
        {
            IpcCallResult stop = this.autoDuty.Stop();
            if (!stop.Ok)
                this.log.Debug($"AutoDuty.Stop unavailable: {stop.Error}");
        }

        if (this.overridesApplied)
        {
            IpcValueResult<bool> pop = this.autoDuty.PopConfigOverrides();
            if (!pop.Ok)
                this.log.Debug($"AutoDuty.PopConfigOverrides unavailable: {pop.Error}");
            this.overridesApplied = false;
        }

        uint targetTerritory = this.activeSessionConfig?.DutyTerritory ?? this.selectedDutyTerritory;
        bool inDuty = Svc.Condition[ConditionFlag.BoundByDuty] ||
                      Svc.ClientState.TerritoryType == targetTerritory;
        if (inDuty)
            this.addons.RequestLeaveDutyFallback();
    }

    private void ExecuteSync(Func<Task> action, string context)
    {
        try
        {
            Task task = action();
            task.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            this.LastError = ex.Message;
            this.log.Error($"Echo {context} failed: {ex}");
        }
    }

    private void ThrowIfDisposed()
    {
        if (this.disposed)
            throw new ObjectDisposedException(nameof(EchoRuntime));
    }

    private sealed class LeaderHostAdapter(EchoRuntime runtime) : ILeaderHost
    {
        public Task SendToFollowerAsync(string contentId, Message message, CancellationToken cancellationToken = default)
        {
            PipeLeaderTransport? transport = runtime.leaderTransport;
            if (transport is null || !transport.TrySend(contentId, message))
                runtime.log.Debug($"Echo leader could not send {message.Kind} to {contentId}.");
            return Task.CompletedTask;
        }

        public Task OnLeaderActionAsync(LeaderAction action, SessionConfig? config, CancellationToken cancellationToken = default) =>
            runtime.HandleLeaderActionAsync(action, config);
    }

    private sealed class FollowerHostAdapter(EchoRuntime runtime) : IFollowerHost
    {
        public Task SendToLeaderAsync(Message message, CancellationToken cancellationToken = default)
        {
            PipeFollowerTransport? transport = runtime.followerTransport;
            if (transport is null || !transport.TrySend(message))
                runtime.log.Debug($"Echo follower could not send {message.Kind} to leader.");
            return Task.CompletedTask;
        }

        public Task OnActionAsync(
            FollowerAction action,
            SessionConfig? config,
            Command? command,
            CancellationToken cancellationToken = default) =>
            runtime.HandleFollowerActionAsync(action, config, command);
    }

    private enum RepairRunState
    {
        Idle,
        Running,
        Done,
        Failed,
    }
}
