namespace TheEcho.Core.Sync;

public static class ProtocolConstants
{
    public const int Version = 1;
    public const int MaxFrameBytes = 64 * 1024;
}

public static class SessionDefaults
{
    public const string PreferredPraetoriumPathFile = "(1044) The Praetorium.json";

    public static Dictionary<string, string> AutoDutyOverrides() => new()
    {
        ["Meta.DutyModeEnum"] = "Regular",
        ["Meta.LoopTimes"] = "1",
        ["Meta.Unsynced"] = "false",
        ["DutyConfig.OverridePartyValidation"] = "true",
        ["DutyConfig.AutoExitDuty"] = "true",
        ["DutyConfig.OnlyExitWhenDutyDone"] = "true",
        ["DutyConfig.AutoManageRotationPluginState"] = "true",
        ["DutyConfig.AutoManageBossModAISettings"] = "true",
        ["DutyConfig.RotationPlugin"] = "All",
        ["DutyConfig.Wrath.AutoSetupJobs"] = "true",
        ["DutyConfig.W2WJobs"] = "All",
    };
}

public enum MessageKind
{
    Hello,
    Welcome,
    StateReport,
    SessionConfig,
    Command,
    Ack,
    Ping,
    Pong,
}

public enum LocalPhase
{
    Disconnected,
    Connected,
    Armed,
    Preparing,
    Ready,
    Queuing,
    InDuty,
    StartingNavigation,
    Navigating,
    Leaving,
    Stopping,
    Stopped,
    Faulted,
}

public enum CommandType
{
    FormParty,
    AcceptQueue,
    StartNavigation,
    Stop,
}

public enum LeaderPhase
{
    Idle,
    Preparing,
    FormingParty,
    Queuing,
    StartingNavigation,
    Navigating,
    LeavingDuty,
    Stopping,
    Completed,
    Aborted,
}

public sealed class PeerInfo
{
    public int ProtocolVersion { get; set; } = ProtocolConstants.Version;
    public string ContentId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int WorldId { get; set; }
    public string WorldName { get; set; } = string.Empty;
    public Dictionary<string, string> PluginVersions { get; set; } = new();
}

public sealed class SessionConfig
{
    public uint DutyTerritory { get; set; } = 1044;
    public int TargetRuns { get; set; } = 1;
    public string LeaderCid { get; set; } = string.Empty;
    public string[] ExpectedPartyCids { get; set; } = [];
    public string PathFileName { get; set; } = SessionDefaults.PreferredPraetoriumPathFile;
    public string? PathFileBase64 { get; set; }
    public Dictionary<string, string> AutoDutyOverrides { get; set; } = new();
}

public sealed class StateReport
{
    public LocalPhase Phase { get; set; } = LocalPhase.Connected;
    public uint Territory { get; set; }
    public bool DutyStarted { get; set; }
    public bool DutyCompleted { get; set; }
    public bool AutoDutyNavigating { get; set; }
    public bool AutoDutyStopped { get; set; } = true;
    public bool BetweenAreas { get; set; }
    public string[] PartyMemberCids { get; set; } = [];
    public string? PartyLeaderCid { get; set; }
    public string? Error { get; set; }
}

public sealed class Command
{
    public CommandType Type { get; set; }
    public int RunNumber { get; set; }
}

public sealed class AckPayload
{
    public bool Success { get; set; }
    public string? Detail { get; set; }
}

public sealed class Message
{
    public MessageKind Kind { get; set; }
    public string? SenderCid { get; set; }
    public string? SessionId { get; set; }
    public string? CommandId { get; set; }
    public PeerInfo? Peer { get; set; }
    public StateReport? State { get; set; }
    public SessionConfig? Config { get; set; }
    public Command? Command { get; set; }
    public AckPayload? Ack { get; set; }
    public string? Error { get; set; }
}
