namespace ReplioDesktop.Services;

/// <summary>Ids of the global hotkey actions, shared by the platform hotkey layers and MainViewModel.HandleHotkey.</summary>
public static class HotkeyIds
{
    public const int ToggleOverlay = 1001;
    public const int ToggleCapture = 1002;
    public const int Ask = 1003;
    public const int ClearChat = 1004;
    public const int MoveLeft = 1005;
    public const int MoveRight = 1006;
    public const int MoveUp = 1007;
    public const int MoveDown = 1008;
    public const int ScrollUp = 1009;
    public const int ScrollDown = 1010;
    public const int Snapshot = 1011;
    public const int Mark = 1012;

    /// <summary>
    /// Only these are taken system-wide. Clear, move and the tab keys act while a Replio window has focus: taken
    /// globally they broke Ctrl+R, Alt+arrows and Ctrl+Shift+Up/Down (⌥←/→ on Mac) in every other program.
    /// </summary>
    public static bool IsGlobal(int id) => id is ToggleOverlay or ToggleCapture or Ask or Snapshot or Mark;

    /// <summary>Keys that also edit text (Ctrl+Shift+Up/Down selects lines): inside a text field they stay with the field.</summary>
    public static bool IsTextEditing(int id) => id is ScrollUp or ScrollDown;
}
