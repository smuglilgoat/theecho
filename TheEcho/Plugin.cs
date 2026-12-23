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
using TheEcho.Windows;

namespace TheEcho;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/theecho";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("TheEcho");
    private readonly MainWindow mainWindow = new();
    private readonly DutyTracker dutyTracker;
    private readonly AutoDutyClient autoDuty;
    private readonly AddonActions addonActions;
    private readonly GameStateReader stateReader;
    private bool disposed;

    public Plugin()
    {
        ECommonsMain.Init(PluginInterface, this);
        this.dutyTracker = new DutyTracker(Svc.DutyState, Svc.ClientState);
        this.autoDuty = new AutoDutyClient(PluginInterface);
        this.addonActions = new AddonActions(Log);
        this.stateReader = new GameStateReader(PluginInterface, this.autoDuty, this.dutyTracker, Log);

        this.windowSystem.AddWindow(this.mainWindow);
        PluginInterface.UiBuilder.Draw += this.OnDraw;
        Commands.AddHandler(CommandName, new CommandInfo(this.OnCommand) { HelpMessage = "Toggle The Echo window. Use /theecho preflight to run local checks." });
    }

    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        Commands.RemoveHandler(CommandName);
        PluginInterface.UiBuilder.Draw -= this.OnDraw;
        this.windowSystem.RemoveAllWindows();
        this.mainWindow.Dispose();
        this.dutyTracker.Dispose();
        ECommonsMain.Dispose();
    }

    private void OnDraw() => this.windowSystem.Draw();

    private void OnCommand(string command, string args)
    {
        if (string.Equals(args.Trim(), "preflight", StringComparison.OrdinalIgnoreCase))
        {
            Svc.Framework.RunOnTick(() =>
            {
                PreflightReport report = this.stateReader.CapturePreflight();
                this.mainWindow.SetPreflight(report);
                Log.Information($"Preflight: {report.ToLogString()}");
            });
            return;
        }

        this.mainWindow.Toggle();
    }
}
