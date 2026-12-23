namespace TheEcho.Core.Sync;

public static class ProtocolConstants
{
    public const int Version = 1;
    public const int MaxFrameBytes = 64 * 1024;
}

public static class SessionDefaults
{
    public const uint DefaultDutyTerritory = 1044;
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
    RepairNow,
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
    Repairing,
    Repaired,
}

public enum CommandType
{
    FormParty,
    AcceptQueue,
    StartNavigation,
    Stop,
    Repair,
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
    Repairing,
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
    public uint DutyTerritory { get; set; } = SessionDefaults.DefaultDutyTerritory;
    public int TargetRuns { get; set; } = 1;
    public string LeaderCid { get; set; } = string.Empty;
    public string[] ExpectedPartyCids { get; set; } = [];
    public string PathFileName { get; set; } = SessionDefaults.PreferredPraetoriumPathFile;
    public string? PathFileBase64 { get; set; }
    public RepairSettings Repair { get; set; } = new();
    public uint? StopItemId { get; set; }
    public int? StopItemCount { get; set; }
    public int? TimeLimitMinutes { get; set; }
    public Dictionary<string, string> AutoDutyOverrides { get; set; } = new();
}

public sealed class RepairSettings
{
    public bool Enabled { get; set; }
    public int TriggerPercent { get; set; } = 50;
    public bool RepairSelf { get; set; }
    public uint RepairNpcDataId { get; set; }
    public string RepairNpcName { get; set; } = string.Empty;
}

public sealed record RepairNpcOption(uint DataId, string Name, string Location);

public sealed record DutyOption(uint TerritoryType, string Name);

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
    public PreflightCheck[] PreflightChecks { get; set; } = [];
    public double? LowestGearPercent { get; set; }
    public int? StopItemCount { get; set; }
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
    public RepairSettings? Repair { get; set; }
    public string? Error { get; set; }
}
