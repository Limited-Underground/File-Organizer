using Avalonia.Input;

namespace FileOrganizer.Desktop;

internal enum PaneCommand
{
    None,
    Back,
    Forward,
    Parent,
    Refresh,
    Cancel,
    FocusAddress
}

/// <summary>Keyboard shortcuts for one file pane. They act only on the pane that has focus.</summary>
internal static class PaneKeys
{
    public const string BackHint = "Back (Alt+Left)";
    public const string ForwardHint = "Forward (Alt+Right)";
    public const string ParentHint = "Up one folder (Alt+Up, or Backspace in the list)";
    public const string RefreshHint = "Read this folder again (F5)";
    public const string CancelHint = "Stop reading this folder (Esc)";
    public const string AddressHint = "Folder path (Ctrl+L)";

    /// <param name="editingText">True when the key went to a text box, where Backspace edits the text.</param>
    public static PaneCommand Map(Key key, KeyModifiers modifiers, bool editingText) => (key, modifiers) switch
    {
        (Key.Left, KeyModifiers.Alt) or (Key.BrowserBack, _) => PaneCommand.Back,
        (Key.Right, KeyModifiers.Alt) or (Key.BrowserForward, _) => PaneCommand.Forward,
        (Key.Up, KeyModifiers.Alt) => PaneCommand.Parent,
        (Key.Back, KeyModifiers.None) when !editingText => PaneCommand.Parent,
        (Key.F5, KeyModifiers.None) or (Key.BrowserRefresh, _) => PaneCommand.Refresh,
        (Key.Escape, KeyModifiers.None) => PaneCommand.Cancel,
        (Key.L, KeyModifiers.Control) or (Key.D, KeyModifiers.Alt) => PaneCommand.FocusAddress,
        _ => PaneCommand.None,
    };
}
