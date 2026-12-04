using System.Collections.ObjectModel;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// What MainViewModel needs from the UI platform. WPF implements these in MainViewModel.Wpf.cs,
/// the Avalonia app in its own MainViewModel.Avalonia.cs.
/// </summary>
public partial class MainViewModel
{
    private partial IFilteredListView CreateFilteredListView(
        ObservableCollection<SessionSummary> source,
        Predicate<object> filter,
        string groupProperty);

    private partial void SetClipboardText(string text);

    /// <summary>Returns the chosen files, or an empty list when the dialog is cancelled. Patterns look like "*.pdf;*.docx".</summary>
    private partial Task<IReadOnlyList<string>> PickFilesAsync(string title, string filterName, string patterns, bool multiple);

    private partial Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool multiple);

    /// <summary>Asks where to save and writes the bytes there; returns the file's name, or null when the dialog is cancelled.</summary>
    private partial Task<string?> SaveFileAsync(string title, string suggestedName, string filterName, string extension, string mimeType, byte[] content);

    /// <summary>The sound output for the meeting player (MeetingAudioPlayer); null when the platform has none.</summary>
    private partial IPcmOutput? CreatePcmOutput();

    /// <summary>«Кто говорит»: what finds the voices in a kept sound (DesktopCapture on a computer, the app on the phone).</summary>
    private partial IVoiceSeparator? CreateVoiceSeparator();

    /// <summary>«Начать запись?»: the call apps holding the microphone right now (CallApps names); null where calls are not watched.</summary>
    private partial Func<IReadOnlyList<string>>? CreateCallProbe();

    /// <summary>Recolors the app-wide palette resources (keys and colors in ThemePalette).</summary>
    private partial void ApplyPlatformPalette(bool dark);

    /// <summary>Checks that every hotkey text parses on this platform and that none repeat.</summary>
    private partial bool ValidateHotkeys(out List<string> errors);

    /// <summary>Telegram for the computer is installed and opens tg:// links (false on the phone: Telegram takes t.me links there).</summary>
    private partial bool HasTelegramApp();
}
