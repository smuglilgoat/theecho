using TheEcho.Core.Sync;

namespace TheEcho.Local;

public sealed class LocalObservation
{
    public PeerInfo Peer { get; init; } = new();
    public bool IsLoggedIn { get; init; }
    public bool PlayerLoaded { get; init; }
    public short Level { get; init; }
    public uint JobId { get; init; }
    public uint Territory { get; init; }
    public bool BoundByDuty { get; init; }
    public bool BetweenAreas { get; init; }
    public bool InDutyQueue { get; init; }
    public bool InCutscene { get; init; }
    public bool InCombat { get; init; }
    public bool Unconscious { get; init; }
    public bool DutyStarted { get; init; }
    public bool DutyCompleted { get; init; }
    public string[] PartyMemberCids { get; init; } = [];
    public string? PartyLeaderCid { get; init; }

    public bool AutoDutyAvailable { get; init; }
    public string? AutoDutyError { get; init; }
    public bool AutoDutyStopped { get; init; }
    public bool AutoDutyNavigating { get; init; }
    public bool AutoDutyLooping { get; init; }
    public bool AutoDutyPathExists { get; init; }

    public bool? DutyUnlocked { get; init; }
    public short DutyRequiredLevel { get; init; }
    public string? DutyUnlockError { get; init; }

    public bool WrathAvailable { get; init; }
    public bool WrathIpcReady { get; init; }
    public bool WrathJobReady { get; init; }
    public string? WrathError { get; init; }

    public bool BossModAvailable { get; init; }
    public string? BossModProvider { get; init; }
    public string? BossModError { get; init; }

    public bool VnavmeshAvailable { get; init; }
    public bool VnavmeshReady { get; init; }
    public string? VnavmeshError { get; init; }

    public AutoDutyConfigState AutoDutyConfig { get; init; } = new(false, false, AutoDutyConfigInspector.DefaultPipeName, null);
    public bool? AutoDutyPipePresent { get; init; }
    public double? LowestGearPercent { get; init; }
    public Dictionary<string, string> PluginVersions { get; init; } = new();

    public bool InWorld => this.IsLoggedIn &&
                           this.PlayerLoaded &&
                           !this.BoundByDuty &&
                           !this.BetweenAreas &&
                           this.Territory != 0;

    public StateReport ToStateReport(
        LocalPhase phase,
        string? error = null,
        IReadOnlyList<PreflightCheck>? preflight = null) => new()
    {
        Phase = phase,
        Territory = this.Territory,
        DutyStarted = this.DutyStarted,
        DutyCompleted = this.DutyCompleted,
        AutoDutyNavigating = this.AutoDutyNavigating,
        AutoDutyStopped = this.AutoDutyStopped,
        BetweenAreas = this.BetweenAreas,
        PartyMemberCids = [.. this.PartyMemberCids],
        PartyLeaderCid = this.PartyLeaderCid,
        Error = error,
        PreflightChecks = preflight is null ? [] : [.. preflight],
        LowestGearPercent = this.LowestGearPercent,
    };
}
