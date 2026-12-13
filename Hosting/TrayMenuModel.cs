namespace Cyberdyne.Hosting;

public enum TrayMenuActionKind
{
    None,
    OpenDashboard,
    OpenWorkspaceUi,
    CopyWorkspaceMcpUrl,
    OpenWorkspaceFolder,
    OpenLogs,
    ToggleAutoStart,
    Quit
}

public sealed record TrayMenuAction(TrayMenuActionKind Kind, string? Target = null);

public sealed record TrayMenuItem(
    string? Label,
    bool IsSeparator = false,
    bool IsEnabled = true,
    bool IsChecked = false,
    TrayMenuAction? Action = null,
    IReadOnlyList<TrayMenuItem>? Children = null)
{
    public bool IsSubMenu => Children is not null;

    public static TrayMenuItem Separator() => new(Label: null, IsSeparator: true);

    public static TrayMenuItem Header(string label) => new(Label: label, IsEnabled: false);

    public static TrayMenuItem Command(
        string label,
        TrayMenuAction action,
        bool isChecked = false,
        bool isEnabled = true) =>
        new(Label: label, IsEnabled: isEnabled, IsChecked: isChecked, Action: action);

    public static TrayMenuItem SubMenu(string label, IReadOnlyList<TrayMenuItem> children) =>
        new(Label: label, Children: children);
}

/// <summary>
/// Platform-independent representation of the tray context menu,
/// built purely from a status snapshot and auto-start state.
/// </summary>
public sealed record TrayMenuModel(IReadOnlyList<TrayMenuItem> Items)
{
    public static TrayMenuModel Build(
        TrayStatusSnapshot snapshot,
        bool autoStartEnabled,
        Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var checkDir = directoryExists ?? Directory.Exists;

        var items = new List<TrayMenuItem>
        {
            TrayMenuItem.Header(TrayStatusFormatter.FormatStatsSummary(snapshot)),
            TrayMenuItem.Separator(),
            TrayMenuItem.Command("Open Cyberdyne", new TrayMenuAction(TrayMenuActionKind.OpenDashboard))
        };

        if (snapshot.Workspaces.Count > 0)
        {
            var workspaceMenus = new List<TrayMenuItem>(snapshot.Workspaces.Count);
            foreach (var ws in snapshot.Workspaces)
            {
                var wsChildren = new List<TrayMenuItem>(3)
                {
                    TrayMenuItem.Command("Open UI", new TrayMenuAction(TrayMenuActionKind.OpenWorkspaceUi, ws.UiUrl)),
                    TrayMenuItem.Command("Copy MCP URL", new TrayMenuAction(TrayMenuActionKind.CopyWorkspaceMcpUrl, ws.McpUrl))
                };

                if (!string.IsNullOrWhiteSpace(ws.RootPath) && checkDir(ws.RootPath))
                {
                    wsChildren.Add(TrayMenuItem.Command(
                        "Open Folder",
                        new TrayMenuAction(TrayMenuActionKind.OpenWorkspaceFolder, ws.RootPath)));
                }

                workspaceMenus.Add(TrayMenuItem.SubMenu($"{ws.Name} ({ws.Key})", wsChildren));
            }

            items.Add(TrayMenuItem.SubMenu("Workspaces", workspaceMenus));
        }

        items.Add(TrayMenuItem.Command("Open Logs", new TrayMenuAction(TrayMenuActionKind.OpenLogs)));
        items.Add(TrayMenuItem.Separator());
        items.Add(TrayMenuItem.Command(
            "Start with Windows",
            new TrayMenuAction(TrayMenuActionKind.ToggleAutoStart),
            isChecked: autoStartEnabled));
        items.Add(TrayMenuItem.Separator());
        items.Add(TrayMenuItem.Command("Quit", new TrayMenuAction(TrayMenuActionKind.Quit)));

        return new TrayMenuModel(items);
    }
}
