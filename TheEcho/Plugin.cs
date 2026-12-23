using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.DalamudServices;
using TheEcho.Core.Sync;
using TheEcho.Local;
using TheEcho.Sync;
using TheEcho.Windows;

namespace TheEcho;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/theecho";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("TheEcho");
    private readonly MainWindow mainWindow;
    private readonly DutyTracker dutyTracker;
    private readonly AutoDutyClient autoDuty;
    private readonly GameStateReader stateReader;
    private readonly EchoRuntime runtime;
    private bool disposed;

    public Plugin()
    {
        ECommonsMain.Init(PluginInterface, this, ECommons.Module.DalamudReflector);
        this.dutyTracker = new DutyTracker(Svc.DutyState, Svc.ClientState);
        this.autoDuty = new AutoDutyClient(PluginInterface);
        var addonActions = new AddonActions(Log);
        this.stateReader = new GameStateReader(PluginInterface, this.autoDuty, this.dutyTracker, Log);
        this.runtime = new EchoRuntime(PluginInterface, Log, this.autoDuty, this.stateReader, addonActions);
        this.mainWindow = new MainWindow(this.runtime, Log);

        this.windowSystem.AddWindow(this.mainWindow);
        PluginInterface.UiBuilder.Draw += this.OnDraw;
        PluginInterface.UiBuilder.OpenMainUi += this.OpenMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi += this.OpenMainWindow;
        Svc.Framework.Update += this.OnFrameworkUpdate;
        Commands.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "Toggle window. /theecho preflight | leader | follower | off | runs N | start | stop | status",
        });
    }

    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        Commands.RemoveHandler(CommandName);
        Svc.Framework.Update -= this.OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= this.OnDraw;
        PluginInterface.UiBuilder.OpenMainUi -= this.OpenMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi -= this.OpenMainWindow;
        this.runtime.Dispose();
        this.windowSystem.RemoveAllWindows();
        this.mainWindow.Dispose();
        this.dutyTracker.Dispose();
        ECommonsMain.Dispose();
    }

    private void OnDraw() => this.windowSystem.Draw();

    private void OpenMainWindow() => this.mainWindow.IsOpen = true;

    private void OnFrameworkUpdate(IFramework framework) => this.runtime.OnFrameworkUpdate();

    private void OnCommand(string command, string args)
    {
        string trimmed = args.Trim();
        if (string.Equals(trimmed, "preflight", StringComparison.OrdinalIgnoreCase))
        {
            Svc.Framework.RunOnTick(() =>
            {
                PreflightReport report = this.runtime.RefreshPreflight();
                Log.Information($"Preflight: {report.ToLogString()}");
            });
            return;
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "leader":
                this.RunRuntime(() => this.runtime.SetRoleAsync(EchoRole.Leader));
                Log.Information($"Echo role: {this.runtime.Role}");
                return;
            case "follower":
                this.RunRuntime(() => this.runtime.SetRoleAsync(EchoRole.Follower));
                Log.Information($"Echo role: {this.runtime.Role}");
                return;
            case "off":
                this.RunRuntime(() => this.runtime.SetRoleAsync(EchoRole.None));
                Log.Information("Echo role cleared.");
                return;
            case "start":
                this.RunRuntime(() => this.runtime.StartAsync());
                Log.Information("Echo start requested.");
                return;
            case "stop":
                this.RunRuntime(() => this.runtime.StopAsync());
                Log.Information("Echo stop requested.");
                return;
            case "status":
                this.LogStatus();
                return;
        }

        if (trimmed.StartsWith("runs ", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trimmed[5..].Trim(), out int runs) &&
            runs >= 1)
        {
            this.RunRuntime(() => this.runtime.SetTargetRunsAsync(runs));
            Log.Information($"Echo target runs: {this.runtime.TargetRuns}");
            return;
        }

        this.mainWindow.Toggle();
    }

    private void RunRuntime(Func<Task> action)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error($"Echo command failed: {ex.Message}");
        }
    }

    private void LogStatus()
    {
        string phase = this.runtime.Role switch
        {
            EchoRole.Leader => this.runtime.Leader?.Phase.ToString() ?? "no session",
            EchoRole.Follower => this.runtime.Follower?.Phase.ToString() ?? "no session",
            _ => "-",
        };
        Log.Information(
            $"Echo status: role={this.runtime.Role} targetRuns={this.runtime.TargetRuns} phase={phase} " +
            $"error={this.runtime.LastError ?? "none"}");
    }
}
