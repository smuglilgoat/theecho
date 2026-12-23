using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using TheEcho.Core.Sync;

namespace TheEcho.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private PreflightReport? preflight;

    public MainWindow()
        : base("The Echo##theecho", ImGuiWindowFlags.NoCollapse)
    {
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 180),
            MaximumSize = new Vector2(900, 700),
        };
    }

    public void SetPreflight(PreflightReport report) => this.preflight = report;

    public override void Draw()
    {
        ImGui.TextUnformatted("The Echo");
        ImGui.Separator();

        if (this.preflight is null)
        {
            ImGui.TextUnformatted("Not configured yet. Use /theecho preflight to run local checks.");
            return;
        }

        ImGui.TextUnformatted(this.preflight.Passed ? "Preflight passed" : $"Preflight failed: {this.preflight.FailureSummary}");
        foreach (PreflightCheck check in this.preflight.Checks)
        {
            string line = $"{(check.Ok ? "[OK]" : "[FAIL]")} {check.Label}" +
                          (check.Detail is null ? string.Empty : $" — {check.Detail}");
            ImGui.TextWrapped(line);
        }
    }

    public void Dispose()
    {
    }
}
