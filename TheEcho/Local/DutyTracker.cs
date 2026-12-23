using Dalamud.Plugin.Services;

namespace TheEcho.Local;

/// <summary>
/// Tracks the DutyCompleted event for the current run; IDutyState itself only
/// exposes IsDutyStarted and the completion event.
/// </summary>
public sealed class DutyTracker : IDisposable
{
    private readonly IDutyState dutyState;
    private readonly IClientState clientState;
    private bool disposed;

    public DutyTracker(IDutyState dutyState, IClientState clientState)
    {
        this.dutyState = dutyState ?? throw new ArgumentNullException(nameof(dutyState));
        this.clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        this.dutyState.DutyStarted += this.OnDutyStarted;
        this.dutyState.DutyWiped += this.OnDutyWiped;
        this.dutyState.DutyCompleted += this.OnDutyCompleted;
        this.clientState.TerritoryChanged += this.OnTerritoryChanged;
    }

    public bool DutyCompleted { get; private set; }

    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.dutyState.DutyStarted -= this.OnDutyStarted;
        this.dutyState.DutyWiped -= this.OnDutyWiped;
        this.dutyState.DutyCompleted -= this.OnDutyCompleted;
        this.clientState.TerritoryChanged -= this.OnTerritoryChanged;
    }

    private void OnDutyStarted(Dalamud.Game.DutyState.IDutyStateEventArgs args) => this.DutyCompleted = false;

    private void OnDutyWiped(Dalamud.Game.DutyState.IDutyStateEventArgs args) => this.DutyCompleted = false;

    private void OnDutyCompleted(Dalamud.Game.DutyState.IDutyStateEventArgs args) => this.DutyCompleted = true;

    private void OnTerritoryChanged(uint territoryType) => this.DutyCompleted = false;
}
