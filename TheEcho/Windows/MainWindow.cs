using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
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
    private static readonly (string Label, string[] Ids, bool InfoOnDetail)[] DependencyRows =
    [
        ("Character loaded", ["character"], false),
        ("In world / not in duty", ["world"], false),
        ("Level 50+ / duty unlocked", ["level", "unlock"], false),
        ("AutoDuty IPC ready", ["autoduty"], false),
        ("AutoDuty stopped", ["autoduty-stopped"], false),
        ("Duty path loaded", ["autoduty-path"], false),
        ("Duty path file present", ["autoduty-path-file"], false),
        ("AutoDuty config readable", ["autoduty-config"], false),
        ("Multibox OFF (operator check)", ["autoduty-multibox"], true),
        ("vnavmesh ready", ["vnavmesh"], false),
        ("BossMod / Reborn", ["bossmod"], false),
        ("Wrath IPC ready", ["wrathcombo"], false),
        ("Wrath job ready", ["wrathcombo-job"], false),
    ];

    private readonly EchoRuntime runtime;
    private readonly IPluginLog log;
    private string groupInput;
    private int runsInput;
    private int lastKnownTargetRuns;
    private IReadOnlyList<string>? availablePaths;
    private uint availablePathsDuty;
    private IReadOnlyList<DutyOption>? availableDuties;
    private IReadOnlyList<RepairNpcOption>? availableRepairNpcs;
    private string repairNpcFilter = string.Empty;
    private string? actionError;

    public MainWindow(EchoRuntime runtime, IPluginLog log)
        : base("The Echo###TheEchoMain", ImGuiWindowFlags.NoCollapse)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.groupInput = runtime.GroupName;
        this.runsInput = runtime.TargetRuns;
        this.lastKnownTargetRuns = runtime.TargetRuns;
        this.Size = new Vector2(960, 700);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(760, 480),
            MaximumSize = new Vector2(1500, 1000),
        };
    }

    public override void Draw()
    {
        if (this.runtime.Role == EchoRole.None)
        {
            this.DrawRoleSelection();
            this.DrawErrorBanner();
        }
        else
        {
            this.DrawRoleHeader();
            this.DrawErrorBanner();
            if (this.runtime.Role == EchoRole.Leader)
                this.DrawLeaderView();
            else
                this.DrawFollowerView();
        }

        this.DrawPreflightPanel();
    }

    public void Dispose()
    {
    }

    private void DrawRoleSelection()
    {
        ImGui.TextUnformatted("Choose this client's role.");
        ImGui.TextWrapped("Followers connect and press Start first; the leader presses Start last.");
        ImGui.Spacing();
        ImGui.TextUnformatted("Group name");
        ImGui.SetNextItemWidth(240 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##group", "TheEcho", ref this.groupInput, 32);
        ImGui.SameLine();
        ImGui.TextDisabled("letters, digits, - _");
        ImGui.Spacing();
        if (ImGui.Button("Become leader"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.Leader, this.groupInput), "Set leader role");
        ImGui.SameLine();
        if (ImGui.Button("Become follower"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.Follower, this.groupInput), "Set follower role");
    }

    private void DrawRoleHeader()
    {
        ImGui.TextUnformatted($"Role: {this.runtime.Role}    Group: {this.runtime.GroupName}");
        ImGui.SameLine();
        if (ImGui.Button("Change role"))
            this.CallAction(() => this.runtime.SetRoleAsync(EchoRole.None), "Clear role");

        ImGui.SameLine();
        if (this.runtime.Role == EchoRole.Leader)
        {
            string status = this.runtime.LeaderListening
                ? $"Listening — {this.runtime.ConnectedFollowerCount}/3 followers connected"
                : "Listener not running";
            Vector4 color = this.runtime.LeaderListening ? ImGuiColors.SuccessForeground : ImGuiColors.WarningForeground;
            ImGui.TextColored(color, status);
        }
        else
        {
            string leader = this.runtime.LeaderPeer?.Name ?? "(waiting for Welcome)";
            string status = this.runtime.FollowerConnected
                ? $"Connected — leader: {leader}"
                : "Waiting for leader...";
            Vector4 color = this.runtime.FollowerConnected ? ImGuiColors.SuccessForeground : ImGuiColors.WarningForeground;
            ImGui.TextColored(color, status);
        }

        ImGui.Separator();
    }

    private void DrawErrorBanner()
    {
        if (string.IsNullOrEmpty(this.actionError) && string.IsNullOrEmpty(this.runtime.LastError))
            return;

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ErrorForeground))
        {
            if (!string.IsNullOrEmpty(this.actionError))
                ImGui.TextWrapped($"Action error: {this.actionError}");
            if (!string.IsNullOrEmpty(this.runtime.LastError))
                ImGui.TextWrapped($"Runtime error: {this.runtime.LastError}");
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

        IReadOnlyList<LeaderPeerView> peers = this.runtime.GetLeaderPeerViews();
        bool idle = leader is null || leader.Phase == LeaderPhase.Idle;

        using (var layout = ImRaii.Table(
                   "leaderDashboard"u8,
                   2,
                   ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp))
        {
            if (layout)
            {
                ImGui.TableSetupColumn("Setup"u8, ImGuiTableColumnFlags.WidthFixed, 340f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Status"u8, ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                this.DrawSessionSetup(idle);
                ImGui.TableNextColumn();
                this.DrawSessionStatus(leader, idle, peers);
            }
        }

        ImGui.Spacing();
        this.DrawDependencyMatrix(peers);
    }

    private void DrawSessionSetup(bool idle)
    {
        ImGui.TextDisabled(idle ? "SESSION SETUP" : "SESSION SETUP (locked while session active)");
        ImGui.Separator();

        RepairSettings repair = this.runtime.CurrentRepairSettings;
        IReadOnlyList<DutyOption> duties = this.availableDuties ??= this.runtime.GetAvailableDuties();
        if (this.availablePaths is null || this.availablePathsDuty != this.runtime.SelectedDutyTerritory)
        {
            this.availablePaths = this.runtime.GetAvailablePathFiles();
            this.availablePathsDuty = this.runtime.SelectedDutyTerritory;
        }

        IReadOnlyList<string> paths = this.availablePaths;

        using (ImRaii.Disabled(!idle))
        {
            ImGui.TextUnformatted("Duty");
            string selectedDuty = duties.FirstOrDefault(d => d.TerritoryType == this.runtime.SelectedDutyTerritory)?.Name
                                  ?? $"Territory {this.runtime.SelectedDutyTerritory}";
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##dutySelector", $"{selectedDuty} ({this.runtime.SelectedDutyTerritory})"))
            {
                foreach (DutyOption duty in duties)
                {
                    bool selected = duty.TerritoryType == this.runtime.SelectedDutyTerritory;
                    if (ImGui.Selectable($"{duty.Name} ({duty.TerritoryType})", selected))
                    {
                        this.CallAction(() => this.runtime.SetDutyTerritoryAsync(duty.TerritoryType), "Set duty");
                        this.availablePaths = null;
                    }

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.TextUnformatted("AutoDuty path (same on all four)");
            string selectedPath = this.runtime.SelectedPathFileName;
            ImGui.SetNextItemWidth(-1);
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

            ImGui.Spacing();
            ImGui.TextUnformatted("Target completed runs");
            ImGui.SetNextItemWidth(120 * ImGuiHelpers.GlobalScale);
            int value = this.runsInput;
            if (ImGui.InputInt("##targetRuns", ref value) && value != this.runsInput)
            {
                if (value < 1)
                    value = 1;
                this.runsInput = value;
                this.CallAction(() => this.runtime.SetTargetRunsAsync(value), "Set target runs");
                this.lastKnownTargetRuns = this.runtime.TargetRuns;
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextUnformatted("Optional stop conditions (0 = off)");
            int timeLimit = this.runtime.TimeLimitMinutes;
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("##timeLimitMinutes", ref timeLimit))
            {
                timeLimit = Math.Max(0, timeLimit);
                this.CallAction(
                    () => this.runtime.SetStopOptionsAsync(timeLimit, this.runtime.StopItemId, this.runtime.StopItemCount),
                    "Set time limit");
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("time limit (minutes)");

            int itemId = (int)this.runtime.StopItemId;
            int itemCount = this.runtime.StopItemCount;
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("##stopItemId", ref itemId))
            {
                itemId = Math.Max(0, itemId);
                this.CallAction(
                    () => this.runtime.SetStopOptionsAsync(this.runtime.TimeLimitMinutes, (uint)itemId, this.runtime.StopItemCount),
                    "Set stop item");
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(80 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("##stopItemCount", ref itemCount))
            {
                itemCount = Math.Max(0, itemCount);
                this.CallAction(
                    () => this.runtime.SetStopOptionsAsync(this.runtime.TimeLimitMinutes, this.runtime.StopItemId, itemCount),
                    "Set stop item count");
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("item id / count");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextUnformatted("Auto repair gear");
            bool repairEnabled = repair.Enabled;
            if (ImGui.Checkbox("Check before first run and after each run", ref repairEnabled))
                this.UpdateRepairSettings(s => s.Enabled = repairEnabled, "Set auto repair");

            ImGui.SameLine();
            if (ImGui.Button("Repair all now"))
                this.CallAction(
                    () =>
                    {
                        this.runtime.RepairAllNow();
                        return Task.CompletedTask;
                    },
                    "Repair all now");

            ImGui.TextUnformatted($"Repair trigger: <= {repair.TriggerPercent}%");
            ImGui.SetNextItemWidth(-1);
            int trigger = repair.TriggerPercent;
            if (ImGui.SliderInt("##repairTrigger", ref trigger, 0, 99, "<= %d%%"))
                this.UpdateRepairSettings(s => s.TriggerPercent = trigger, "Set repair trigger");

            ImGui.TextUnformatted("Repair location");
            this.DrawRepairLocationCombo(repair);
        }

        if (this.runsInput < 1)
            this.runsInput = 1;

        ImGui.Spacing();
        ImGui.Separator();
        bool notifications = this.runtime.RunNotificationsEnabled;
        if (ImGui.Checkbox("Run completion notifications", ref notifications))
            this.CallAction(
                () =>
                {
                    this.runtime.SetRunNotificationsEnabled(notifications);
                    return Task.CompletedTask;
                },
                "Set run notifications");
        ImGui.TextDisabled("Dalamud system notification after each completed run");
    }

    private void DrawRepairLocationCombo(RepairSettings repair)
    {
        string selectedLocation = repair.RepairSelf
            ? "Self repair"
            : repair.RepairNpcDataId == 0
                ? "Grand Company inn"
                : $"{repair.RepairNpcName} ({this.FindRepairLocation(repair.RepairNpcDataId)})";
        IReadOnlyList<RepairNpcOption> repairNpcs = this.availableRepairNpcs ??= this.runtime.GetAvailableRepairNpcs();
        ImGui.SetNextItemWidth(-1);
        if (!ImGui.BeginCombo("##repairLocation", selectedLocation, ImGuiComboFlags.HeightLarge))
            return;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##repairNpcFilter", "Search repair NPC or city", ref this.repairNpcFilter, 64);
        ImGui.Separator();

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

        string filter = this.repairNpcFilter.Trim();
        bool anyMatch = false;
        foreach (RepairNpcOption npc in repairNpcs)
        {
            if (filter.Length > 0 &&
                !npc.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !npc.Location.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            anyMatch = true;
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

        if (!anyMatch && filter.Length > 0)
            ImGui.TextDisabled("No repair NPC matches the filter.");

        ImGui.EndCombo();
    }

    private void DrawSessionStatus(LeaderSession? leader, bool idle, IReadOnlyList<LeaderPeerView> peers)
    {
        ImGui.TextDisabled("SESSION STATUS");
        ImGui.Separator();

        if (leader is not null)
        {
            ImGui.TextUnformatted($"Phase: {leader.Phase}");
            ImGui.TextUnformatted($"Runs: {leader.CompletedRuns} / {this.runtime.TargetRuns}");
            ImGui.TextUnformatted($"Session: {leader.SessionId ?? "-"}");
            if (leader.StopReason != StopReason.None)
                ImGui.TextColored(ImGuiColors.WarningForeground, $"Stop reason: {leader.StopReason}");
        }
        else
        {
            ImGui.TextDisabled("No session yet.");
        }

        if (this.runtime.LastSessionPhase is { } lastPhase)
        {
            string line = $"Last session: {lastPhase}; runs: {this.runtime.LastSessionCompletedRuns}; stop: {this.runtime.LastSessionStopReason}";
            if (!string.IsNullOrEmpty(this.runtime.LastSessionError))
                line += $" — {this.runtime.LastSessionError}";
            ImGui.TextWrapped(line);
        }

        ImGui.Spacing();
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

        string blocker = !idle
            ? $"Session active ({leader?.Phase})"
            : armedFollowers < 3
                ? $"{armedFollowers}/3 followers armed — followers press Start first"
                : this.runtime.LastPreflight is { Passed: false } preflight
                    ? $"Local preflight failed: {preflight.FailureSummary}"
                    : string.Empty;
        if (!string.IsNullOrEmpty(blocker))
            ImGui.TextWrapped(blocker);

        bool canRetry = idle &&
                        this.runtime.LastSessionPhase == LeaderPhase.Aborted &&
                        armedFollowers == 3 &&
                        this.runtime.LastSessionCompletedRuns < this.runtime.TargetRuns;
        if (this.runtime.LastSessionPhase == LeaderPhase.Aborted)
        {
            using (ImRaii.Disabled(!canRetry))
            {
                if (ImGui.Button("Retry / Resume"))
                    this.CallAction(() => this.runtime.RetryResumeAsync(), "Retry / Resume");
            }

            ImGui.SameLine();
            ImGui.TextDisabled(
                this.runtime.LastSessionCompletedRuns > 0
                    ? $"resume from {this.runtime.LastSessionCompletedRuns}/{this.runtime.TargetRuns} completed"
                    : "retry aborted session");
        }

        ImGui.Spacing();
        ImGui.TextDisabled("PEERS");
        this.DrawLeaderPeers(peers);
    }

    private void DrawLeaderPeers(IReadOnlyList<LeaderPeerView> peers)
    {
        if (peers.Count == 0)
        {
            ImGui.TextDisabled("No peers connected.");
            return;
        }

        using var table = ImRaii.Table(
            "leaderPeers"u8,
            4,
            ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;

        ImGui.TableSetupColumn("Member"u8, ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Link"u8, ImGuiTableColumnFlags.WidthFixed, 82f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("State"u8, ImGuiTableColumnFlags.WidthFixed, 100f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Gear"u8, ImGuiTableColumnFlags.WidthFixed, 54f * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();

        foreach (LeaderPeerView peer in peers)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            string world = string.IsNullOrEmpty(peer.WorldName) ? peer.WorldId.ToString() : peer.WorldName;
            ImGui.TextUnformatted($"{peer.Name}@{world}" + (peer.IsSelf ? " (you)" : string.Empty));
            if (ImGui.IsItemHovered())
            {
                using (ImRaii.Tooltip())
                    ImGui.TextWrapped(FormatPluginVersions(peer.PluginVersions));
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(peer.IsSelf ? "local" : peer.Connected ? "connected" : "offline");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(peer.Phase?.ToString() ?? (peer.IsSelf ? "ready" : "no report"));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(peer.LowestGearPercent is { } gear ? $"{gear:0}%" : "-");
        }

        foreach (LeaderPeerView peer in peers)
        {
            if (!string.IsNullOrEmpty(peer.Error))
            {
                string label = peer.IsSelf ? "Leader" : peer.Name;
                ImGui.TextColored(ImGuiColors.ErrorForeground, $"{label}: {peer.Error}");
            }
        }
    }

    private void DrawDependencyMatrix(IReadOnlyList<LeaderPeerView> peers)
    {
        ImGui.TextDisabled("DEPENDENCY MATRIX (ALL CLIENTS)");
        if (peers.Count == 0)
        {
            ImGui.TextDisabled("No peers connected.");
            return;
        }

        float rowHeight = ImGui.GetTextLineHeightWithSpacing();
        float matrixHeight = Math.Min(DependencyRows.Length + 1, 10) * rowHeight + 8f;
        using (var table = ImRaii.Table(
                   "dependencyMatrix"u8,
                   1 + peers.Count,
                   ImGuiTableFlags.BordersOuter |
                   ImGuiTableFlags.BordersInnerV |
                   ImGuiTableFlags.RowBg |
                   ImGuiTableFlags.SizingStretchProp |
                   ImGuiTableFlags.ScrollX |
                   ImGuiTableFlags.ScrollY,
                   new Vector2(0, matrixHeight)))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Check"u8, ImGuiTableColumnFlags.WidthStretch);
                foreach (LeaderPeerView peer in peers)
                {
                    string label = peer.IsSelf ? "Leader" : peer.Name;
                    ImGui.TableSetupColumn(
                        label,
                        ImGuiTableColumnFlags.WidthFixed,
                        92f * ImGuiHelpers.GlobalScale);
                }

                ImGui.TableHeadersRow();
                foreach ((string rowLabel, string[] ids, bool infoOnDetail) in DependencyRows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(rowLabel);
                    foreach (LeaderPeerView peer in peers)
                    {
                        ImGui.TableNextColumn();
                        DependencyCell cell = EvaluateDependencyCell(peer, ids, infoOnDetail);
                        Vector4 color = cell.Color;
                        ImGui.TextColored(color, cell.Marker);
                        if (!string.IsNullOrEmpty(cell.Detail) && ImGui.IsItemHovered())
                        {
                            using (ImRaii.Tooltip())
                                ImGui.TextWrapped(cell.Detail);
                        }
                    }
                }
            }
        }

        foreach (LeaderPeerView peer in peers)
        {
            string label = peer.IsSelf ? "Leader" : peer.Name;
            if (peer.PreflightChecks.Count == 0)
            {
                string message = !peer.IsSelf && !peer.Connected
                    ? $"{label}: offline"
                    : $"{label}: no dependency checks reported — press Refresh preflight on that client.";
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.WarningForeground))
                    ImGui.TextWrapped(message);
                continue;
            }

            foreach (PreflightCheck check in peer.PreflightChecks)
            {
                if (!check.Ok)
                {
                    string detail = string.IsNullOrEmpty(check.Detail) ? "failed" : check.Detail;
                    using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ErrorForeground))
                        ImGui.TextWrapped($"{label}: {check.Label} — {detail}");
                }
                else if (check.Id == "autoduty-multibox" && !string.IsNullOrEmpty(check.Detail))
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.WarningForeground))
                        ImGui.TextWrapped($"{label}: {check.Detail}");
                }
            }
        }
    }

    private static DependencyCell EvaluateDependencyCell(LeaderPeerView peer, string[] ids, bool infoOnDetail)
    {
        if (!peer.IsSelf && !peer.Connected)
            return new DependencyCell("[--]", ImGuiColors.DalamudGrey, "offline");
        if (peer.PreflightChecks.Count == 0)
            return new DependencyCell("[?]", ImGuiColors.WarningForeground, "no dependency checks reported");

        PreflightCheck? failure = null;
        string? infoDetail = null;
        foreach (string id in ids)
        {
            PreflightCheck? found = null;
            foreach (PreflightCheck check in peer.PreflightChecks)
            {
                if (check.Id != id)
                    continue;
                found = check;
                break;
            }

            if (found is null)
                return new DependencyCell("[?]", ImGuiColors.WarningForeground, $"missing check '{id}'");
            if (!found.Ok && failure is null)
                failure = found;
            if (string.IsNullOrEmpty(infoDetail) && !string.IsNullOrEmpty(found.Detail))
                infoDetail = $"{found.Label}: {found.Detail}";
        }

        if (failure is not null)
        {
            string detail = string.IsNullOrEmpty(failure.Detail) ? failure.Label : $"{failure.Label}: {failure.Detail}";
            return new DependencyCell("[FAIL]", ImGuiColors.ErrorForeground, detail);
        }

        if (infoOnDetail && infoDetail is not null)
            return new DependencyCell("[?]", ImGuiColors.WarningForeground, infoDetail);
        return new DependencyCell("[OK]", ImGuiColors.SuccessForeground, infoDetail);
    }

    private void DrawFollowerView()
    {
        FollowerSession? follower = this.runtime.Follower;
        PeerInfo? leader = this.runtime.LeaderPeer;
        ImGui.TextDisabled("FOLLOWER STATUS");
        ImGui.Separator();
        ImGui.TextUnformatted($"Leader: {leader?.Name ?? "(waiting for Welcome)"}");
        ImGui.TextUnformatted(
            $"Phase: {this.runtime.FollowerPhase?.ToString() ?? "Disconnected"}    Session: {this.runtime.SessionId ?? "-"}");

        int target = follower?.Config?.TargetRuns ?? this.runtime.TargetRuns;
        int run = this.runtime.FollowerRunNumber;
        ImGui.TextUnformatted($"Run: {(run > 0 ? run.ToString() : "-")} / {target}");
        Vector4 statusColor = this.runtime.FollowerConnected ? ImGuiColors.SuccessForeground : ImGuiColors.WarningForeground;
        ImGui.TextColored(
            statusColor,
            this.runtime.FollowerConnected ? "Connected to leader" : "Waiting for leader...");

        if (!string.IsNullOrEmpty(follower?.LatestReport?.Error))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ErrorForeground))
                ImGui.TextWrapped($"State error: {follower.LatestReport.Error}");
        }

        ImGui.Spacing();
        if (ImGui.Button("Start follower (arm)"))
            this.CallAction(() => this.runtime.StartAsync(), "Start follower");
        ImGui.SameLine();
        if (ImGui.Button("Emergency stop"))
            this.CallAction(() => this.runtime.StopAsync(), "Stop follower");
    }

    private void DrawPreflightPanel()
    {
        ImGui.Separator();
        ImGui.TextDisabled("PREFLIGHT (THIS CLIENT)");
        if (ImGui.Button("Refresh preflight"))
        {
            this.CallAction(
                () =>
                {
                    this.availablePaths = null;
                    this.availableDuties = null;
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
        Vector4 summaryColor = report.Passed ? ImGuiColors.SuccessForeground : ImGuiColors.ErrorForeground;
        ImGui.TextColored(
            summaryColor,
            report.Passed ? "PASS" : $"FAIL — {report.FailureSummary}");

        if (!ImGui.CollapsingHeader("Preflight details"u8, ImGuiTreeNodeFlags.DefaultOpen))
            return;

        using var child = ImRaii.Child("preflightChecks"u8, new Vector2(0, 120 * ImGuiHelpers.GlobalScale), true);
        if (!child)
            return;

        foreach (PreflightCheck check in report.Checks)
        {
            Vector4 markColor = check.Ok ? ImGuiColors.SuccessForeground : ImGuiColors.ErrorForeground;
            ImGui.TextColored(markColor, check.Ok ? "[OK]" : "[FAIL]");
            ImGui.SameLine();
            string detail = string.IsNullOrEmpty(check.Detail) ? string.Empty : $" — {check.Detail}";
            ImGui.TextWrapped($"{check.Label}{detail}");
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

    private readonly record struct DependencyCell(string Marker, Vector4 Color, string? Detail);
}
