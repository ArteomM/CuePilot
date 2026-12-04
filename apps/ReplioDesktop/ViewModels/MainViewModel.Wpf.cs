using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// WPF side of MainViewModel: clipboard, file dialogs, app palette, collection view and global hotkeys.
/// The shared code calls these partial methods; the Avalonia app implements its own.
/// </summary>
public partial class MainViewModel
{
    private partial IFilteredListView CreateFilteredListView(
        ObservableCollection<SessionSummary> source,
        Predicate<object> filter,
        string groupProperty)
    {
        ICollectionView view = CollectionViewSource.GetDefaultView(source);
        view.Filter = filter;
        view.GroupDescriptions.Add(new PropertyGroupDescription(groupProperty));
        return new WpfFilteredListView(view);
    }

    private partial void SetClipboardText(string text) => Clipboard.SetText(text);

    private partial IPcmOutput? CreatePcmOutput() => new WaveOutPcmOutput();

    private partial IVoiceSeparator? CreateVoiceSeparator() => new VoiceSeparationProcess(VoiceCaptureDirectory);

    /// <summary>The meeting player's output on Windows: NAudio's waveOut on the default device, pulling 16 kHz mono.</summary>
    private sealed class WaveOutPcmOutput : IPcmOutput, NAudio.Wave.IWaveProvider
    {
        private NAudio.Wave.WaveOutEvent? _out;
        private Func<short[], int, int, int>? _read;
        private short[] _samples = new short[MeetingAudioPlayer.Rate];
        private volatile bool _stopping;

        public NAudio.Wave.WaveFormat WaveFormat { get; } = new(MeetingAudioPlayer.Rate, 16, 1);

        public double LatencySeconds => 0.2;

        public event Action? Finished;

        public bool Start(Func<short[], int, int, int> read)
        {
            try
            {
                _read = read;
                _out = new NAudio.Wave.WaveOutEvent { DesiredLatency = 200, NumberOfBuffers = 3 };
                _out.PlaybackStopped += (_, _) =>
                {
                    if (!_stopping)
                    {
                        Finished?.Invoke();
                    }
                };
                _out.Init(this);
                _out.Play();
                return true;
            }
            catch (Exception)
            {
                _out?.Dispose();
                _out = null;
                return false;
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int wanted = count / 2;
            if (_samples.Length < wanted)
            {
                _samples = new short[wanted];
            }

            int got = _stopping || _read == null ? 0 : _read(_samples, 0, wanted);
            Buffer.BlockCopy(_samples, 0, buffer, offset, got * 2);
            return got * 2;
        }

        public void Stop()
        {
            _stopping = true;
            _out?.Stop();
        }

        public void Dispose()
        {
            _stopping = true;
            _out?.Dispose();
            _out = null;
        }
    }

    private partial Task<IReadOnlyList<string>> PickFilesAsync(string title, string filterName, string patterns, bool multiple)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filterName + "|" + patterns,
            Multiselect = multiple
        };

        IReadOnlyList<string> files = dialog.ShowDialog() == true ? dialog.FileNames : [];
        return Task.FromResult(files);
    }

    private partial Task<string?> SaveFileAsync(string title, string suggestedName, string filterName, string extension, string mimeType, byte[] content)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            FileName = suggestedName,
            DefaultExt = "." + extension,
            AddExtension = true,
            OverwritePrompt = true,
            Filter = filterName + "|*." + extension
        };
        if (dialog.ShowDialog() != true)
        {
            return Task.FromResult<string?>(null);
        }

        System.IO.File.WriteAllBytes(dialog.FileName, content);
        return Task.FromResult<string?>(System.IO.Path.GetFileName(dialog.FileName));
    }

    private partial Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool multiple)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = multiple };
        IReadOnlyList<string> folders = dialog.ShowDialog() == true ? dialog.FolderNames : [];
        return Task.FromResult(folders);
    }

    /// <summary>Swaps the app-level palette brushes; overlay windows keep their own night palette.</summary>
    private partial void ApplyPlatformPalette(bool dark)
    {
        Application? app = Application.Current;
        if (app == null)
        {
            return;
        }

        foreach ((string key, string darkColor, string lightColor) in ThemePalette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkColor : lightColor));
            brush.Freeze();
            app.Resources[key] = brush;
        }
    }

    private partial bool ValidateHotkeys(out List<string> errors) => TryBuildHotkeyMap(out _, out errors);

    /// <summary>Telegram Desktop registers the tg: link type (for the user or for the whole computer).</summary>
    private partial bool HasTelegramApp()
    {
        try
        {
            using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(@"tg\shell\open\command");
            return key?.GetValue(null) is string command && command.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool TryBuildHotkeyMap(out Dictionary<int, HotkeyGesture> map, out List<string> errors)
    {
        map = new Dictionary<int, HotkeyGesture>();
        errors = [];

        AddHotkey(map, errors, HotkeyIds.ToggleOverlay, "Overlay", ToggleOverlayHotkeyText);
        AddHotkey(map, errors, HotkeyIds.ToggleCapture, "Capture", ToggleCaptureHotkeyText);
        AddHotkey(map, errors, HotkeyIds.Ask, "Ask", AskHotkeyText);
        AddHotkey(map, errors, HotkeyIds.ClearChat, "ClearChat", ClearChatHotkeyText);
        AddHotkey(map, errors, HotkeyIds.MoveLeft, "MoveLeft", MoveLeftHotkeyText);
        AddHotkey(map, errors, HotkeyIds.MoveRight, "MoveRight", MoveRightHotkeyText);
        AddHotkey(map, errors, HotkeyIds.MoveUp, "MoveUp", MoveUpHotkeyText);
        AddHotkey(map, errors, HotkeyIds.MoveDown, "MoveDown", MoveDownHotkeyText);
        AddHotkey(map, errors, HotkeyIds.ScrollUp, "ScrollUp", ScrollUpHotkeyText);
        AddHotkey(map, errors, HotkeyIds.ScrollDown, "ScrollDown", ScrollDownHotkeyText);
        AddHotkey(map, errors, HotkeyIds.Snapshot, "Snapshot", SnapshotHotkeyText);
        AddHotkey(map, errors, HotkeyIds.Mark, "Mark", MarkHotkeyText);

        var duplicates = map
            .GroupBy(kvp => $"{kvp.Value.Modifiers}:{kvp.Value.VirtualKey}")
            .Where(g => g.Count() > 1)
            .ToList();
        if (duplicates.Count > 0)
        {
            errors.Add("Some hotkeys are duplicated. Each action must have unique key combination.");
        }

        return errors.Count == 0;
    }

    private static void AddHotkey(
        IDictionary<int, HotkeyGesture> map,
        ICollection<string> errors,
        int id,
        string label,
        string text)
    {
        if (!HotkeyGesture.TryParse(text, out HotkeyGesture? gesture, out string error))
        {
            errors.Add($"{label}: {error}");
            return;
        }

        if (gesture != null)
        {
            map[id] = gesture;
        }
    }
    private sealed class WpfFilteredListView(ICollectionView view) : IFilteredListView
    {
        public object View => view;

        public IEnumerable<object> VisibleItems => view.Cast<object>();

        public void Refresh() => view.Refresh();
    }
}
