using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using System;

namespace MogPlaylistHelper;

public sealed class Plugin : IDalamudPlugin
{
    public string Name => "Mog Playlist Helper";

    private const string CommandName = "/mplh";

    [PluginService] public static ICommandManager CommandManager { get; private set; } = null!;

    private readonly WindowSystem _windowSystem;
    private readonly MainWindow _mainWindow;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        _windowSystem = new WindowSystem("MogPlaylistHelper");
        _mainWindow = new MainWindow(pluginInterface);
        _windowSystem.AddWindow(_mainWindow);

        pluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += () => _mainWindow.IsOpen = true;

        try
        {
            CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "打开主窗口"
            });
        }
        catch { }
    }

    private void OnCommand(string command, string args)
    {
        _mainWindow.IsOpen = !_mainWindow.IsOpen;
    }

    public void Dispose()
    {
        try { CommandManager.RemoveHandler(CommandName); } catch { }
        _windowSystem.RemoveAllWindows();
    }
}