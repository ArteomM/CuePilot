using System.IO;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// Автоимпорт (Arteom 2026-11-28, plan v2, stage 1): recordings made outside Replio become meetings by themselves.
/// A folder chosen in «Настройки → Встречи» is watched for new files; a dictaphone or flash drive connected to the
/// computer is looked at, and Replio asks before taking its recordings (copied to the computer first, the drive may
/// be pulled out before they are transcribed). The phone has its own import of call recordings (CallAssistant).
/// </summary>
public partial class MainViewModel
{
    private RecordingWatcher? _recordingWatcher;

    public RelayCommand ChooseRecordingsFolderCommand { get; private set; } = null!;
    public RelayCommand StopWatchingRecordingsFolderCommand { get; private set; } = null!;
    public RelayCommand CreateGroupFoldersCommand { get; private set; } = null!;

    /// <summary>Settings show the card only where it works (the computer).</summary>
    public bool IsAutoImportSupported => RecordingWatcher.IsSupported;

    public string RecordingsWatchFolder => _settings.RecordingsWatchFolder ?? string.Empty;

    public bool HasRecordingsWatchFolder => RecordingsWatchFolder.Length > 0;

    public string RecordingsWatchFolderText => HasRecordingsWatchFolder ? RecordingsWatchFolder : L["AutoImportNoFolder"];

    public bool OfferDictaphoneRecordings
    {
        get => _settings.OfferDictaphoneRecordings;
        set
        {
            if (_settings.OfferDictaphoneRecordings == value)
            {
                return;
            }

            _settings.OfferDictaphoneRecordings = value;
            PersistSettingsQuietly();
            ConfigureRecordingWatcher();
            OnPropertyChanged();
        }
    }

    /// <summary>Copies of a dictaphone's recordings: on this computer, outside the meetings folder (it may sync to the cloud).</summary>
    private static string RecordingCopiesDirectory => Path.Combine(DataLocation.ConfigRoot, "imports", "dictaphone");

    private void InitializeAutoImport()
    {
        ChooseRecordingsFolderCommand = new RelayCommand(async () => await ChooseRecordingsFolderAsync());
        StopWatchingRecordingsFolderCommand = new RelayCommand(StopWatchingRecordingsFolder, () => HasRecordingsWatchFolder);
        CreateGroupFoldersCommand = new RelayCommand(CreateGroupFolders, () => HasRecordingsWatchFolder);
        if (!RecordingWatcher.IsSupported)
        {
            return;
        }

        _recordingWatcher = new RecordingWatcher(Path.Combine(DataLocation.ConfigRoot, "imported-recordings.json"));
        _recordingWatcher.Log += AppendLogFromWorker;
        _recordingWatcher.FolderRecordingsFound += files => RunOnUi(() => OnFolderRecordingsFound(files));
        _recordingWatcher.RemovableRecordingsFound += found => RunOnUi(() => OnRemovableRecordingsFound(found));
        ConfigureRecordingWatcher();
    }

    private void ConfigureRecordingWatcher(bool justChosen = false)
    {
        _recordingWatcher?.Configure(_settings.RecordingsWatchFolder, _settings.OfferDictaphoneRecordings, justChosen);
    }

    private async Task ChooseRecordingsFolderAsync()
    {
        IReadOnlyList<string> picked = await PickFoldersAsync(L["AutoImportPickTitle"], false);
        if (picked.Count == 0)
        {
            return;
        }

        _settings.RecordingsWatchFolder = picked[0];
        PersistSettingsQuietly();
        ConfigureRecordingWatcher(justChosen: true);
        OnRecordingsWatchFolderChanged();
        ShowFeedback(L["AutoImportFolderSet"]);
        AppendLog("[autoimport] Watching a folder for new recordings.");
    }

    private void StopWatchingRecordingsFolder()
    {
        _settings.RecordingsWatchFolder = string.Empty;
        PersistSettingsQuietly();
        ConfigureRecordingWatcher();
        OnRecordingsWatchFolderChanged();
    }

    private void OnRecordingsWatchFolderChanged()
    {
        OnPropertyChanged(nameof(RecordingsWatchFolder));
        OnPropertyChanged(nameof(HasRecordingsWatchFolder));
        OnPropertyChanged(nameof(RecordingsWatchFolderText));
        StopWatchingRecordingsFolderCommand.RaiseCanExecuteChanged();
        CreateGroupFoldersCommand.RaiseCanExecuteChanged();
    }

    /// <summary>New files in the watched folder: meetings at once, without taking the screen.</summary>
    private void OnFolderRecordingsFound(IReadOnlyList<string> files)
    {
        // A file in a group's folder («Записи/Альфа-Банк/…») goes to that group; elsewhere, to no group: it does not
        // depend on which group happens to be open.
        int added = ImportRecordingsAsMeetings(files, open: false, topicFor: TopicOfWatchedFile);
        if (added > 0)
        {
            ShowFeedback(added == 1 ? L["AutoImportFolderOne"] : string.Format(L["AutoImportFolderMany"], added));
        }
    }

    /// <summary>The group whose folder (by name) holds the file inside the watched folder; null when none.</summary>
    private SessionTopic? TopicOfWatchedFile(string path)
    {
        string root = RecordingsWatchFolder;
        if (root.Length == 0)
        {
            return null;
        }

        try
        {
            string relative = Path.GetRelativePath(root, Path.GetDirectoryName(path) ?? string.Empty);
            if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                return null;
            }

            // The nearest folder with a group's name: «Альфа-Банк/2026-12» still belongs to «Альфа-Банк».
            foreach (string folder in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Reverse())
            {
                if (_topics.FirstOrDefault(t => string.Equals(GroupFolderName(t.Name), folder, StringComparison.CurrentCultureIgnoreCase)) is { } topic)
                {
                    return topic;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        return null;
    }

    /// <summary>The group's name as a folder name: characters a folder cannot have become «_».</summary>
    private static string GroupFolderName(string name)
    {
        char[] bad = [.. Path.GetInvalidFileNameChars(), '<', '>', ':', '"', '/', '\\', '|', '?', '*'];
        string folder = new string(name.Trim().Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return folder.Length == 0 ? "_" : folder;
    }

    /// <summary>
    /// «Папки групп»: a folder for every group inside the watched folder; a recording put there (from a phone, a
    /// dictaphone's sync, an iPhone shortcut) goes to that group. Folders that exist are left as they are.
    /// </summary>
    private void CreateGroupFolders()
    {
        string root = RecordingsWatchFolder;
        if (root.Length == 0)
        {
            return;
        }

        int made = 0;
        try
        {
            foreach (SessionTopic topic in _topics)
            {
                string folder = Path.Combine(root, GroupFolderName(topic.Name));
                if (!Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                    made++;
                }
            }

            ShowFeedback(made == 0 ? L["AutoImportGroupFoldersExist"] : string.Format(L["AutoImportGroupFoldersMade"], made));
            AppendLog($"[autoimport] Group folders made: {made}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog("[autoimport] Group folders not made: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], L["AutoImportGroupFoldersFailed"], true);
        }
    }

    /// <summary>
    /// A dictaphone or flash drive with new recordings: Replio asks first (it may be someone's music or an archive).
    /// During a recording the question waits: the drive is looked at again on the next round after it ends.
    /// </summary>
    private void OnRemovableRecordingsFound(RemovableRecordings found)
    {
        if (_recordingWatcher == null)
        {
            return;
        }

        if (IsCapturing)
        {
            _recordingWatcher.RetryVolume(found.Root);
            return;
        }

        bool take = ConfirmationRequested?.Invoke(
            L["AutoImportDriveTitle"],
            string.Format(L["AutoImportDriveMessage"], found.Name, found.Files.Count) + "\n\n" + L["AutoImportDriveNote"]) ?? false;
        // Asked once: declined recordings are not offered again, taken ones are not taken twice.
        _recordingWatcher.MarkSeen(found.Files);
        if (!take)
        {
            AppendLog("[autoimport] Recordings on the connected drive declined.");
            return;
        }

        ShowFeedback(L["AutoImportDriveCopying"]);
        _ = CopyAndImportAsync(found);
    }

    private async Task CopyAndImportAsync(RemovableRecordings found)
    {
        string folder = Path.Combine(RecordingCopiesDirectory, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        List<string> copies = await Task.Run(() =>
        {
            var done = new List<string>();
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                AppendLogFromWorker("[autoimport] Copy folder not created: " + ex.Message);
                return done;
            }

            foreach (string source in found.Files)
            {
                try
                {
                    string target = UniquePath(Path.Combine(folder, Path.GetFileName(source)));
                    File.Copy(source, target);
                    // The copy keeps the recording's time: the meeting gets the day it was recorded.
                    File.SetLastWriteTime(target, File.GetLastWriteTime(source));
                    done.Add(target);
                }
                catch (Exception ex)
                {
                    AppendLogFromWorker("[autoimport] Not copied: " + ex.Message);
                }
            }

            return done;
        });

        if (copies.Count == 0)
        {
            NotificationRequested?.Invoke(L["ErrorTitle"], L["AutoImportDriveCopyFailed"], true);
            return;
        }

        int added = ImportRecordingsAsMeetings(copies, open: !IsCapturing);
        if (added > 1)
        {
            ShowFeedback(string.Format(L["ImportRecordingAddedMany"], added));
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}
