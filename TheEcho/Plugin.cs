using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.DalamudServices;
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
    private bool disposed;

    public Plugin()
    {
        ECommonsMain.Init(PluginInterface, this);
        this.windowSystem.AddWindow(this.mainWindow);
        PluginInterface.UiBuilder.Draw += this.OnDraw;
        Commands.AddHandler(CommandName, new CommandInfo(this.OnCommand) { HelpMessage = "Toggle The Echo window." });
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
        ECommonsMain.Dispose();
    }

    private void OnDraw() => this.windowSystem.Draw();

    private void OnCommand(string command, string args) => this.mainWindow.Toggle();
}
