using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using TheEcho.Core.Sessions;
using TheEcho.Core.Sync;
using TheEcho.Sync;

namespace TheEcho.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private readonly EchoRuntime runtime;
    private readonly IPluginLog log;
    private string groupInput;
    private int runsInput;
    private int lastKnownTargetRuns;
    private IReadOnlyList<string>? availablePaths;
    private IReadOnlyList<RepairNpcOption>? availableRepairNpcs;
    private string? actionError;

    public MainWindow(EchoRuntime runtime, IPluginLog log)
        : base("The Echo###TheEchoMain", ImGuiWindowFlags.NoCollapse)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.groupInput = runtime.GroupName;
        this.runsInput = runtime.TargetRuns;
        this.lastKnownTargetRuns = runtime.TargetRuns;
        this.Size = new Vector2(600, 700);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 360),
            MaximumSize = new Vector2(1000, 900),
        };
    }

    public override void Draw()
    {
        if (this.runtime.Role == EchoRole.None)
            this.DrawRoleSelection();
        else
        {
            this.DrawRoleHeader();
            if (this.runtime.Role == EchoRole.Leader)
                this.DrawLeaderView();
            else
                this.DrawFollowerView();
        }

        this.DrawPreflight();

        if (!string.IsNullOrEmpty(this.actionError))
        {
            ImGui.Spacing();
            ImGui.TextWrapped($"Action error: {this.actionError}");
        }

        if (!string.IsNullOrEmpty(this.runtime.LastError))
            ImGui.TextWrapped($"Runtime error: {this.runtime.LastError}");
    }

    public void Dispose()
    {
    }

    private void DrawRoleSelection()
    {
        ImGui.TextWrapped("Choose this client's role. Followers connect and press Start first; the leader presses Start last.");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(240 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##group", "Group name", ref this.groupInput, 32);
        ImGui.SameLine();
        ImGui.TextUnformatted("Group (letters, digits, - _)");
        if (ImGui.Button("Become leader"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.Leader, this.groupInput), "Set leader role");
        ImGui.SameLine();
        if (ImGui.Button("Become follower"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.Follower, this.groupInput), "Set follower role");
    }

    private void DrawRoleHeader()
    {
        ImGui.TextUnformatted($"Role: {this.runtime.Role}    Group: {this.runtime.GroupName}");
        if (ImGui.Button("Change role"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.None), "Clear role");

        ImGui.SameLine();
        if (this.runtime.Role == EchoRole.Leader)
        {
            ImGui.TextUnformatted(this.runtime.LeaderListening
                ? $"Listening — {this.runtime.ConnectedFollowerCount}/3 followers connected"
                : "Listener not running");
        }
        else
        {
            string leader = this.runtime.LeaderPeer?.Name ?? "(waiting for Welcome)";
            ImGui.TextUnformatted(this.runtime.FollowerConnected
                ? $"Connected — leader: {leader}"
                : "Waiting for leader...");
        }

        ImGui.Separator();
    }

    private void DrawLeaderView()
    {
        LeaderSession? leader = this.runtime.Leader;
        if (this.lastKnownTargetRuns != this.runtime.TargetRuns)
        {
            this.runsInput = this.runtime.TargetRuns;
            this.lastKnownTargetRuns = this.runtime.TargetRuns;
        }

        bool idle = leader is null || leader.Phase == LeaderPhase.Idle;
        IReadOnlyList<string> paths = this.availablePaths ??= this.runtime.GetAvailablePraetoriumPaths();
        string selectedPath = this.runtime.SelectedPathFileName;
        using (ImRaii.Disabled(!idle))
        {
            ImGui.SetNextItemWidth(260 * ImGuiHelpers.GlobalScale);
            if (ImGui.BeginCombo("##praetoriumPath", selectedPath))
            {
                foreach (string path in paths)
                {
                    bool selected = string.Equals(path, selectedPath, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(path, selected))
                        this.CallAction(() => this.runtime.SetPathFileNameAsync(path), "Set AutoDuty path");
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("AutoDuty path (same on all four)");

            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            int value = this.runsInput;
            if (ImGui.InputInt("##targetRuns", ref value) && value != this.runsInput)
            {
                if (value < 1)
                    value = 1;
                this.runsInput = value;
                this.CallAction(() => this.runtime.SetTargetRunsAsync(value), "Set target runs");
                this.lastKnownTargetRuns = this.runtime.TargetRuns;
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("completed run(s) target");
        }

        if (this.runsInput < 1)
            this.runsInput = 1;

        RepairSettings repair = this.runtime.CurrentRepairSettings;
        using (ImRaii.Disabled(!idle))
        {
            bool repairEnabled = repair.Enabled;
            if (ImGui.Checkbox("Auto repair gear", ref repairEnabled))
                this.UpdateRepairSettings(s => s.Enabled = repairEnabled, "Set auto repair");

            ImGui.SameLine();
            ImGui.SetNextItemWidth(110 * ImGuiHelpers.GlobalScale);
            int trigger = repair.TriggerPercent;
            if (ImGui.SliderInt("##repairTrigger", ref trigger, 0, 99, "<= %d%%"))
                this.UpdateRepairSettings(s => s.TriggerPercent = trigger, "Set repair trigger");

            ImGui.SameLine();
            ImGui.TextUnformatted("trigger (before first run and after each run)");

            string selectedLocation = repair.RepairSelf
                ? "Self repair"
                : repair.RepairNpcDataId == 0
                    ? "Grand Company inn"
                    : $"{repair.RepairNpcName} ({this.FindRepairLocation(repair.RepairNpcDataId)})";
            IReadOnlyList<RepairNpcOption> repairNpcs = this.availableRepairNpcs ??= this.runtime.GetAvailableRepairNpcs();
            ImGui.SetNextItemWidth(300 * ImGuiHelpers.GlobalScale);
            if (ImGui.BeginCombo("##repairLocation", selectedLocation))
            {
                if (ImGui.Selectable("Self repair", repair.RepairSelf))
                {
                    this.UpdateRepairSettings(
                        s =>
                        {
                            s.RepairSelf = true;
                            s.RepairNpcDataId = 0;
                            s.RepairNpcName = string.Empty;
                        },
                        "Set repair location");
                }

                bool innSelected = !repair.RepairSelf && repair.RepairNpcDataId == 0;
                if (ImGui.Selectable("Grand Company inn", innSelected))
                {
                    this.UpdateRepairSettings(
                        s =>
                        {
                            s.RepairSelf = false;
                            s.RepairNpcDataId = 0;
                            s.RepairNpcName = string.Empty;
                        },
                        "Set repair location");
                }

                foreach (RepairNpcOption npc in repairNpcs)
                {
                    bool selected = !repair.RepairSelf && repair.RepairNpcDataId == npc.DataId;
                    if (ImGui.Selectable($"{npc.Name} — {npc.Location}", selected))
                    {
                        this.UpdateRepairSettings(
                            s =>
                            {
                                s.RepairSelf = false;
                                s.RepairNpcDataId = npc.DataId;
                                s.RepairNpcName = npc.Name;
                            },
                            "Set repair location");
                    }

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("repair location");
        }

        bool notifications = this.runtime.RunNotificationsEnabled;
        if (ImGui.Checkbox("Run completion notifications", ref notifications))
            this.CallAction(
                () =>
                {
                    this.runtime.SetRunNotificationsEnabled(notifications);
                    return Task.CompletedTask;
                },
                "Set run notifications");
        ImGui.SameLine();
        ImGui.TextDisabled("system notification after each completed run");

        if (leader is not null)
        {
            ImGui.TextUnformatted(
                $"Phase: {leader.Phase}    Completed: {leader.CompletedRuns}/{this.runtime.TargetRuns}    Session: {leader.SessionId ?? "-"}");
            if (leader.StopReason != StopReason.None)
                ImGui.TextUnformatted($"Stop reason: {leader.StopReason}");
        }

        if (this.runtime.LastSessionPhase is { } lastPhase)
        {
            string line = $"Last session: {lastPhase}; runs: {this.runtime.LastSessionCompletedRuns}; stop: {this.runtime.LastSessionStopReason}";
            if (!string.IsNullOrEmpty(this.runtime.LastSessionError))
                line += $" — {this.runtime.LastSessionError}";
            ImGui.TextWrapped(line);
        }

        IReadOnlyList<LeaderPeerView> peers = this.runtime.GetLeaderPeerViews();
        int armedFollowers = peers.Count(v => !v.IsSelf && v.Connected && v.Armed);
        bool canStart = idle && armedFollowers == 3;

        using (ImRaii.Disabled(!canStart))
        {
            if (ImGui.Button("Start leader"))
                this.CallAction(() => this.runtime.StartAsync(), "Start leader");
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(leader is null || !leader.IsActive))
        {
            if (ImGui.Button("Stop session"))
                this.CallAction(() => this.runtime.StopAsync(), "Stop session");
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"{armedFollowers}/3 followers armed — followers press Start first");

        this.DrawLeaderPeers(peers);
    }

    private void DrawLeaderPeers(IReadOnlyList<LeaderPeerView> peers)
    {
        using var table = ImRaii.Table(
            "leaderPeers"u8,
            4,
            ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;

        ImGui.TableSetupColumn("Member"u8, ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Link"u8, ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("State"u8, ImGuiTableColumnFlags.WidthFixed, 110f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Details"u8, ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (LeaderPeerView peer in peers)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            string world = string.IsNullOrEmpty(peer.WorldName) ? peer.WorldId.ToString() : peer.WorldName;
            ImGui.TextUnformatted($"{peer.Name}@{world}" + (peer.IsSelf ? " (you)" : string.Empty));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(peer.IsSelf ? "local" : peer.Connected ? "connected" : "offline");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(peer.Phase?.ToString() ?? (peer.IsSelf ? "ready" : "no report"));

            ImGui.TableNextColumn();
            if (!string.IsNullOrEmpty(peer.Error))
                ImGui.TextWrapped($"Error: {peer.Error}");
            else
                ImGui.TextWrapped(FormatPluginVersions(peer.PluginVersions));
        }
    }

    private void DrawFollowerView()
    {
        FollowerSession? follower = this.runtime.Follower;
        PeerInfo? leader = this.runtime.LeaderPeer;
        ImGui.TextUnformatted($"Leader: {leader?.Name ?? "(waiting for Welcome)"}");
        ImGui.TextUnformatted(
            $"Phase: {this.runtime.FollowerPhase?.ToString() ?? "Disconnected"}    Session: {this.runtime.SessionId ?? "-"}");

        int target = follower?.Config?.TargetRuns ?? this.runtime.TargetRuns;
        int run = this.runtime.FollowerRunNumber;
        ImGui.TextUnformatted($"Run: {(run > 0 ? run.ToString() : "-")} / {target}");
        ImGui.TextUnformatted(this.runtime.FollowerConnected ? "Connected to leader" : "Waiting for leader...");

        if (!string.IsNullOrEmpty(follower?.LatestReport?.Error))
            ImGui.TextWrapped($"State error: {follower.LatestReport.Error}");

        if (ImGui.Button("Start follower (arm)"))
            this.CallAction(() => this.runtime.StartAsync(), "Start follower");
        ImGui.SameLine();
        if (ImGui.Button("Emergency stop"))
            this.CallAction(() => this.runtime.StopAsync(), "Stop follower");
    }

    private void DrawPreflight()
    {
        ImGui.Separator();
        if (ImGui.Button("Refresh preflight"))
        {
            this.CallAction(
                () =>
                {
                    this.availablePaths = null;
                    this.availableRepairNpcs = null;
                    this.runtime.RefreshPreflight();
                    return Task.CompletedTask;
                },
                "Refresh preflight");
        }

        PreflightReport? report = this.runtime.LastPreflight;
        ImGui.SameLine();
        using (ImRaii.Disabled(report is null))
        {
            if (ImGui.Button("Copy preflight log"))
            {
                try
                {
                    ImGui.SetClipboardText(report!.ToLogString());
                }
                catch (Exception ex)
                {
                    this.actionError = $"Copy preflight log: {ex.Message}";
                }
            }
        }

        if (report is null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("No preflight report yet.");
            return;
        }

        ImGui.SameLine();
        ImGui.TextUnformatted(report.Passed
            ? "Preflight: PASS"
            : $"Preflight: FAIL — {report.FailureSummary}");

        using var child = ImRaii.Child("preflightChecks"u8, new Vector2(0, 140 * ImGuiHelpers.GlobalScale), true);
        if (!child)
            return;

        foreach (PreflightCheck check in report.Checks)
        {
            string detail = string.IsNullOrEmpty(check.Detail) ? string.Empty : $" — {check.Detail}";
            ImGui.TextWrapped($"{(check.Ok ? "[OK]" : "[FAIL]")} {check.Label}{detail}");
        }
    }

    private string FindRepairLocation(uint dataId)
    {
        IReadOnlyList<RepairNpcOption> npcs = this.availableRepairNpcs ??= this.runtime.GetAvailableRepairNpcs();
        return npcs.FirstOrDefault(n => n.DataId == dataId)?.Location ?? $"#{dataId}";
    }

    private void UpdateRepairSettings(Action<RepairSettings> mutate, string label)
    {
        RepairSettings settings = this.runtime.CurrentRepairSettings;
        mutate(settings);
        this.CallAction(() => this.runtime.SetRepairSettingsAsync(settings), label);
    }

    private void CallAction(Func<Task> action, string label)
    {
        try
        {
            this.actionError = null;
            action().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            this.actionError = $"{label}: {ex.Message}";
            this.log.Error($"Echo UI {label} failed: {ex}");
        }
    }

    private static string FormatPluginVersions(IReadOnlyDictionary<string, string> versions)
    {
        if (versions.Count == 0)
            return "no plugin data";

        string[] keys = ["AutoDuty", "WrathCombo", "BossMod", "BossModReborn", "vnavmesh"];
        string[] parts = keys.Where(versions.ContainsKey).Select(k => $"{k} {versions[k]}").ToArray();
        return parts.Length == 0 ? "no required plugins loaded" : string.Join("; ", parts);
    }
}
