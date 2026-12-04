using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

// Same namespace as the shared partial class, so this completes ReplioDesktop.ViewModels.MainViewModel.
namespace ReplioDesktop.ViewModels;

/// <summary>Phone side of MainViewModel: clipboard, file pickers (copied into the app), theme variant, the session list.</summary>
public partial class MainViewModel
{
    private static TopLevel? MainTopLevel =>
        TopLevel.GetTopLevel((Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime)?.MainView);

    /// <summary>Picked documents are copied here: Android hands out content links, the parsers need files.</summary>
    public static string ImportsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Replio", "imports");

    /// <summary>«1.1.4 (113)»: the version with the build number, so the phone shows which APK is installed.</summary>
    public string PhoneVersionText { get; } = BuildPhoneVersionText();

    private static string BuildPhoneVersionText()
    {
        try
        {
            global::Android.Content.Context context = global::Android.App.Application.Context;
#pragma warning disable CA1422, CS0618 // Older calls kept for Android 8 and 9.
            global::Android.Content.PM.PackageInfo? info = context.PackageManager?.GetPackageInfo(context.PackageName ?? string.Empty, 0);
            long build = info == null ? 0 : OperatingSystem.IsAndroidVersionAtLeast(28) ? info.LongVersionCode : info.VersionCode;
#pragma warning restore CA1422, CS0618
            return build > 0 ? $"{AppVersion} ({build})" : AppVersion;
        }
        catch (Exception)
        {
            return AppVersion;
        }
    }

    private partial IFilteredListView CreateFilteredListView(
        ObservableCollection<SessionSummary> source,
        Predicate<object> filter,
        string groupProperty) => new PhoneFilteredListView(source, filter, groupProperty);

    private partial void SetClipboardText(string text) => _ = MainTopLevel?.Clipboard?.SetTextAsync(text);

    private partial IPcmOutput? CreatePcmOutput() => new Replio.Android.Platform.AndroidPcmOutput();

    private partial IVoiceSeparator? CreateVoiceSeparator() => Replio.Android.Platform.PhoneVoiceSeparator.IsSupported ? new Replio.Android.Platform.PhoneVoiceSeparator() : null;

    /// <summary>«Начать запись?» is for computers; on the phone the call button over the call does this.</summary>
    private partial Func<IReadOnlyList<string>>? CreateCallProbe() => null;

    /// <summary>
    /// «Папка данных» on the phone: a folder in the phone's own storage (a cloud sync app such as FolderSync keeps it
    /// equal to the computer's cloud folder). The data is copied there like on the computer, a folder not named
    /// Replio gets a Replio folder inside, and Replio works there after a restart.
    /// </summary>
    internal Task MoveDataToPhoneFolderAsync(string folder)
    {
        string target = folder;
        if (!string.Equals(Path.GetFileName(target.TrimEnd('/')), "Replio", StringComparison.OrdinalIgnoreCase))
        {
            target = Path.Combine(target, "Replio");
        }

        return MoveDataAsync(target);
    }

    internal void ShowPhoneDataFolderStatus(string text) => SetDataFolderStatus(text);

    /// <summary>The meeting being recorded now; empty when nothing records.</summary>
    internal string PhoneRecordingSessionId => IsCapturing ? _currentSessionId : string.Empty;

    /// <summary>Something was already heard in the recording (a hint about nothing would be made up).</summary>
    internal bool PhoneRecordingHasSpeech => _sessionLifecycleService.GetById(PhoneRecordingSessionId)?.Transcript.Count > 0;

    internal SessionSummary? PhoneFindSession(string sessionId) => _sessionLifecycleService.GetById(sessionId);

    /// <summary>
    /// A hint asked over a call is about that call: during a recording the meeting being recorded becomes the
    /// selected one, even when the user had opened an older meeting in the app.
    /// </summary>
    internal void PhoneSelectRecordingSession()
    {
        if (IsCapturing && _currentSessionId.Length > 0 && SelectedSession?.Id != _currentSessionId)
        {
            OpenActiveSession();
        }
    }

    /// <summary>The speech recognition a recording would start with now: the microphone test in Settings uses it.</summary>
    public CaptureStartOptions BuildSpeechTestOptions()
    {
        (_, _, string whisperModel, _) = ResolveCaptureTools();
        bool api = EffectiveUseApiStt;
        (string url, string model, string key, string headers) = api ? ResolveSttApi(null) : (string.Empty, string.Empty, string.Empty, string.Empty);
        return new CaptureStartOptions
        {
            WhisperModel = whisperModel,
            Language = _settings.CaptureLanguage,
            SilenceThreshold = _settings.SttSilenceThreshold,
            UseApiStt = api && key.Length > 0,
            SttApiUrl = url,
            SttApiModel = model,
            SttApiKey = key,
            SttExtraHeaders = headers,
            SttGlossary = SttGlossary
        };
    }

    private async partial Task<IReadOnlyList<string>> PickFilesAsync(string title, string filterName, string patterns, bool multiple)
    {
        if (MainTopLevel?.StorageProvider is not { } storage)
        {
            return [];
        }

        // No type filter: Android filters by MIME type and would hide .md, .docx and the like on some phones.
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = multiple
        });

        var paths = new List<string>();
        foreach (IStorageFile file in files)
        {
            string? path = await CopyIntoAppAsync(file);
            if (path != null)
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    /// <summary>
    /// A phone folder is a content tree, not a path: its supported documents (and those of its subfolders) are
    /// copied into the app with the same layout, and that copy is parsed like a folder on the computer. The copy
    /// runs off the UI thread, since a big folder on a memory card can take a while.
    /// </summary>
    /// <summary>The phone's «Сохранить как» (the system's document picker: Downloads, Drive…).</summary>
    private async partial Task<string?> SaveFileAsync(string title, string suggestedName, string filterName, string extension, string mimeType, byte[] content)
    {
        if (MainTopLevel?.StorageProvider is not { } storage)
        {
            return null;
        }

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = extension,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(filterName) { Patterns = ["*." + extension], MimeTypes = [mimeType] }]
        });
        if (file == null)
        {
            return null;
        }

        await using (System.IO.Stream stream = await file.OpenWriteAsync())
        {
            await stream.WriteAsync(content);
            if (stream.CanSeek)
            {
                stream.SetLength(content.Length);
            }
        }

        return file.Name;
    }

    private async partial Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool multiple)
    {
        if (MainTopLevel?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return [];
        }

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = multiple
        });
        if (folders.Count == 0)
        {
            return [];
        }

        ShowFeedback(Replio.Android.Platform.MobileText.Get("CopyingFolder"));
        var paths = new List<string>();
        foreach (IStorageFolder folder in folders)
        {
            string? path = await Task.Run(() => CopyFolderIntoAppAsync(folder));
            if (path != null)
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private const int MaxFolderFiles = 400;

    private static async Task<string?> CopyFolderIntoAppAsync(IStorageFolder folder)
    {
        try
        {
            string root = Path.Combine(NewImportFolder(), SafeName(folder.Name, "folder"));
            Directory.CreateDirectory(root);
            int copied = 0;
            var pending = new Queue<(IStorageFolder Folder, string Target)>();
            pending.Enqueue((folder, root));
            while (pending.Count > 0 && copied < MaxFolderFiles)
            {
                (IStorageFolder current, string target) = pending.Dequeue();
                await foreach (IStorageItem item in current.GetItemsAsync())
                {
                    if (item.Name.StartsWith('.') || item.Name.StartsWith("~$", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (item is IStorageFolder child)
                    {
                        string childTarget = Path.Combine(target, SafeName(child.Name, "folder"));
                        Directory.CreateDirectory(childTarget);
                        pending.Enqueue((child, childTarget));
                    }
                    else if (item is IStorageFile file && DocumentParser.IsSupported(file.Name) && copied < MaxFolderFiles)
                    {
                        if (await CopyFileAsync(file, Path.Combine(target, SafeName(file.Name, "document"))))
                        {
                            copied++;
                        }
                    }
                }
            }

            return root;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<string?> CopyIntoAppAsync(IStorageFile file)
    {
        string target = Path.Combine(NewImportFolder(), SafeName(file.Name, "document"));
        return await CopyFileAsync(file, target) ? target : null;
    }

    private static async Task<bool> CopyFileAsync(IStorageFile file, string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using Stream source = await file.OpenReadAsync();
            await using FileStream copy = File.Create(target);
            await source.CopyToAsync(copy);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string NewImportFolder() =>
        Path.Combine(ImportsDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);

    private static string SafeName(string name, string fallback)
    {
        string safe = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim();
        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }

    /// <summary>The Echo palette lives in theme dictionaries (Themes/EchoPalette.axaml), so switching the variant recolors it.</summary>
    private partial void ApplyPlatformPalette(bool dark)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }

    /// <summary>No global hotkeys on a phone.</summary>
    private partial bool ValidateHotkeys(out List<string> errors)
    {
        errors = [];
        return true;
    }

    /// <summary>On the phone the t.me link goes to Telegram by itself.</summary>
    private partial bool HasTelegramApp() => false;

    /// <summary>Filtered copy of the source list with a day header before each day, like the grouped list on Windows.</summary>
#if REPLIO_DEMO
    /// <summary>The scroll test of CI: the list without day headings, to see what the headings cost.</summary>
    internal static bool DemoFlatList;

    internal void DemoRefreshList() => _completedSessionsView.Refresh();
#endif

    private sealed class PhoneFilteredListView : IFilteredListView
    {
        private readonly ObservableCollection<SessionSummary> _source;
        private readonly Predicate<object> _filter;
        private readonly Func<SessionSummary, string>? _groupOf;
        private readonly ObservableCollection<object> _view = [];
        private readonly List<SessionSummary> _visible = [];

        public PhoneFilteredListView(ObservableCollection<SessionSummary> source, Predicate<object> filter, string groupProperty)
        {
            _source = source;
            _filter = filter;
            System.Reflection.PropertyInfo? property = typeof(SessionSummary).GetProperty(groupProperty);
            if (property != null)
            {
                _groupOf = item => property.GetValue(item)?.ToString() ?? string.Empty;
            }

            // The list of meetings is filled one by one (Clear and then Add for each): one rebuild after the last of them,
            // not one per meeting.
            _source.CollectionChanged += (_, _) => ScheduleRefresh();
            Refresh();
        }

        private bool _refreshPending;

        private void ScheduleRefresh()
        {
            if (_refreshPending)
            {
                return;
            }

            _refreshPending = true;
            global::Avalonia.Threading.Dispatcher.UIThread.Post(Refresh, global::Avalonia.Threading.DispatcherPriority.Background);
        }

        public object View => _view;

        public IEnumerable<object> VisibleItems => _visible;

        public void Refresh()
        {
            _refreshPending = false;
            _visible.Clear();
            _visible.AddRange(_source.Where(i => _filter(i)));

            var items = new List<object>(_visible.Count + 8);
            bool flat = _groupOf == null;
#if REPLIO_DEMO
            flat |= DemoFlatList;
#endif
            if (flat)
            {
                items.AddRange(_visible);
            }
            else
            {
                var headers = new Dictionary<string, List<SessionSummary>>();
                var order = new List<string>();
                foreach (SessionSummary item in _visible)
                {
                    string group = _groupOf(item);
                    if (!headers.TryGetValue(group, out List<SessionSummary>? members))
                    {
                        headers[group] = members = [];
                        order.Add(group);
                    }

                    members.Add(item);
                }

                foreach (string group in order)
                {
                    items.Add(new SessionGroupHeader(group));
                    items.AddRange(headers[group]);
                }
            }

            Apply(items);
        }

        /// <summary>
        /// Only what changed reaches the list: the same meetings in the same order change nothing, one new or removed
        /// meeting is one insert or removal. Rebuilding the whole list made it recreate every card and jump while scrolled.
        /// </summary>
        private void Apply(List<object> items)
        {
            int prefix = 0;
            while (prefix < _view.Count && prefix < items.Count && Equals(_view[prefix], items[prefix]))
            {
                prefix++;
            }

            int suffix = 0;
            while (suffix < _view.Count - prefix && suffix < items.Count - prefix &&
                   Equals(_view[_view.Count - 1 - suffix], items[items.Count - 1 - suffix]))
            {
                suffix++;
            }

            int remove = _view.Count - prefix - suffix;
            int insert = items.Count - prefix - suffix;
            if (remove + insert > 60)
            {
                _view.Clear();
                foreach (object item in items)
                {
                    _view.Add(item);
                }

                return;
            }

            for (int i = 0; i < remove; i++)
            {
                _view.RemoveAt(prefix);
            }

            for (int i = 0; i < insert; i++)
            {
                _view.Insert(prefix + i, items[prefix + i]);
            }
        }
    }
}

/// <summary>Day header in the session list.</summary>
public sealed record SessionGroupHeader(string Name);
