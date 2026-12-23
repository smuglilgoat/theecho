using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace TheEcho.Windows;

public sealed class MainWindow : Window, IDisposable
{
    public MainWindow()
        : base("The Echo##theecho", ImGuiWindowFlags.NoCollapse)
    {
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 180),
            MaximumSize = new Vector2(900, 700),
        };
    }

    public override void Draw()
    {
        ImGui.TextUnformatted("The Echo");
        ImGui.Separator();
        ImGui.TextUnformatted("Not configured yet.");
    }

    public void Dispose()
    {
    }
}
