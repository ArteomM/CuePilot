using System.IO;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>A dictaphone or a flash drive was connected and has recordings Replio has not seen yet.</summary>
public sealed record RemovableRecordings(string Root, string Name, IReadOnlyList<string> Files);

/// <summary>
/// Автоимпорт (Arteom 2026-11-28, plan v2, stage 1): finds recordings made outside Replio so they become meetings
/// by themselves. Two sources: a folder chosen in Settings (a dictaphone's sync folder, a phone's recordings synced to
/// the computer) — new files there are imported once they stop growing; and a dictaphone or flash drive connected to
/// the computer — Replio asks before taking its recordings. Every file is remembered by name, size and time, so it is
/// never offered twice (also when the same dictaphone comes back with another drive letter). Polls on a background
/// timer: no file system events, which miss cloud and network folders. Windows and Mac only.
/// </summary>
public sealed class RecordingWatcher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    /// <summary>A file still written to (a recorder, a sync client) is left until it has not changed for this long.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(15);

    /// <summary>Recordings on a connected drive older than this are someone's archive or music, not a new dictation.</summary>
    private static readonly TimeSpan RemovableMaxAge = TimeSpan.FromDays(45);

    private const int MaxDepth = 4;
    private const int MaxFiles = 4000;

    private static readonly string[] AudioExtensions = [".mp3", ".m4a", ".wav", ".ogg", ".opus", ".flac", ".aac", ".wma", ".amr", ".3gp", ".dss", ".ds2"];

    private readonly object _sync = new();
    private readonly string _seenPath;
    private readonly HashSet<string> _seen;
    private readonly Dictionary<string, long> _growing = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _timer;
    private string _folder = string.Empty;
    private bool _baselinePending;
    private bool _watchRemovable;
    private int _busy;
    private bool _disposed;

    public RecordingWatcher(string seenPath)
    {
        _seenPath = seenPath;
        _seen = LoadSeen(seenPath);
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(8), Interval);
    }

    /// <summary>New files of the chosen folder, ready to become meetings (already remembered as seen).</summary>
    public event Action<IReadOnlyList<string>>? FolderRecordingsFound;

    /// <summary>A connected drive with recordings not seen yet; the app asks and then calls <see cref="MarkSeen"/>.</summary>
    public event Action<RemovableRecordings>? RemovableRecordingsFound;

    public event Action<string>? Log;

    /// <summary>Whether this computer can watch at all (not the phone: it has its own call-recording import).</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>
    /// The folder to watch (empty = none) and whether to look at connected drives. <paramref name="justChosen"/>: the
    /// recordings already in the folder are left alone (they can be added by hand), only those that come later are new.
    /// A copied file keeps its old date, so «new» means «not there when the folder was chosen», not a date.
    /// </summary>
    public void Configure(string? folder, bool watchRemovable, bool justChosen = false)
    {
        lock (_sync)
        {
            _folder = folder?.Trim() ?? string.Empty;
            _baselinePending = justChosen && _folder.Length > 0;
            _watchRemovable = watchRemovable;
            _growing.Clear();
        }
    }

    /// <summary>Remembers files as handled: imported, or declined by the user.</summary>
    public void MarkSeen(IEnumerable<string> paths)
    {
        lock (_sync)
        {
            foreach (string path in paths)
            {
                if (Fingerprint(path) is { } key)
                {
                    _seen.Add(key);
                }
            }
        }

        SaveSeen();
    }

    /// <summary>The offer for this drive could not be shown now (a recording runs): look at it again on the next round.</summary>
    public void RetryVolume(string root)
    {
        lock (_sync)
        {
            _knownVolumes.Remove(root);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }

    private void Tick()
    {
        if (_disposed || Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            CheckFolder();
            CheckRemovable();
        }
        catch (Exception ex)
        {
            Log?.Invoke("[autoimport] Check failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private void CheckFolder()
    {
        string folder;
        bool baseline;
        lock (_sync)
        {
            folder = _folder;
            baseline = _baselinePending;
            _baselinePending = false;
        }

        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            return;
        }

        if (baseline)
        {
            List<string> existing = MediaFiles(folder, MediaTranscriptionService.IsMedia).Select(file => file.FullName).ToList();
            MarkSeen(existing);
            Log?.Invoke($"[autoimport] Folder chosen: {existing.Count} recording(s) already there are left as they are.");
            return;
        }

        var ready = new List<string>();
        DateTime settled = DateTime.Now - SettleTime;
        foreach (FileInfo file in MediaFiles(folder, MediaTranscriptionService.IsMedia))
        {
            string key = KeyOf(file);
            lock (_sync)
            {
                if (_seen.Contains(key))
                {
                    continue;
                }

                // Taken only when it stopped growing: the size is the same as on the last round and it is not fresh.
                bool same = _growing.TryGetValue(file.FullName, out long size) && size == file.Length;
                _growing[file.FullName] = file.Length;
                if (!same || file.LastWriteTime > settled || file.Length == 0)
                {
                    continue;
                }

                _growing.Remove(file.FullName);
                _seen.Add(key);
            }

            ready.Add(file.FullName);
        }

        if (ready.Count > 0)
        {
            SaveSeen();
            Log?.Invoke($"[autoimport] {ready.Count} new recording(s) in the folder.");
            FolderRecordingsFound?.Invoke(ready);
        }
    }

    private void CheckRemovable()
    {
        bool watch;
        lock (_sync)
        {
            watch = _watchRemovable;
        }

        List<(string Root, string Name)> volumes = watch ? RemovableVolumes() : [];
        List<(string Root, string Name)> added;
        lock (_sync)
        {
            added = volumes.Where(v => !_knownVolumes.Contains(v.Root)).ToList();
            _knownVolumes.Clear();
            foreach ((string root, _) in volumes)
            {
                _knownVolumes.Add(root);
            }
        }

        foreach ((string root, string name) in added)
        {
            DateTime oldest = DateTime.Now - RemovableMaxAge;
            List<string> files = [];
            foreach (FileInfo file in MediaFiles(root, IsAudio))
            {
                if (file.Length > 0 && file.LastWriteTime >= oldest)
                {
                    lock (_sync)
                    {
                        if (_seen.Contains(KeyOf(file)))
                        {
                            continue;
                        }
                    }

                    files.Add(file.FullName);
                }
            }

            if (files.Count > 0)
            {
                Log?.Invoke($"[autoimport] {files.Count} new recording(s) on a connected drive.");
                RemovableRecordingsFound?.Invoke(new RemovableRecordings(root, name, files.OrderBy(File.GetLastWriteTime).ToList()));
            }
        }
    }

    /// <summary>Connected drives a dictaphone shows up as: removable drives on Windows, external volumes on a Mac.</summary>
    private static List<(string Root, string Name)> RemovableVolumes()
    {
        var volumes = new List<(string, string)>();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType == DriveType.Removable && drive.IsReady)
                        {
                            string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name.TrimEnd('\\') : drive.VolumeLabel;
                            volumes.Add((drive.RootDirectory.FullName, label));
                        }
                    }
                    catch
                    {
                        // A card reader without a card and the like.
                    }
                }
            }
            else if (OperatingSystem.IsMacOS() && Directory.Exists("/Volumes"))
            {
                foreach (DirectoryInfo volume in new DirectoryInfo("/Volumes").EnumerateDirectories())
                {
                    // The startup disk is a link to «/»; disk images of installers are not recorders either.
                    if (volume.LinkTarget != null || volume.Name.StartsWith("Replio", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    volumes.Add((volume.FullName, volume.Name));
                }
            }
        }
        catch
        {
            // No drive list this round: the next one tries again.
        }

        return volumes;
    }

    private static IEnumerable<FileInfo> MediaFiles(string root, Func<string, bool> accepts)
    {
        var pending = new Stack<(DirectoryInfo Dir, int Depth)>();
        pending.Push((new DirectoryInfo(root), 0));
        int count = 0;
        while (pending.Count > 0 && count < MaxFiles)
        {
            (DirectoryInfo dir, int depth) = pending.Pop();
            FileSystemInfo[] entries;
            try
            {
                entries = dir.GetFileSystemInfos();
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                if (entry.Name.StartsWith('.') || entry.Name.StartsWith('$') || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue;
                }

                if (entry is DirectoryInfo sub)
                {
                    if (depth < MaxDepth && sub.LinkTarget == null)
                    {
                        pending.Push((sub, depth + 1));
                    }
                }
                else if (entry is FileInfo file && accepts(file.FullName))
                {
                    count++;
                    yield return file;
                }
            }
        }
    }

    private static bool IsAudio(string path) => AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Name, size and time of change: the same recording on another drive letter is still the same.</summary>
    private static string KeyOf(FileInfo file) =>
        $"{file.Name.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks / TimeSpan.TicksPerSecond}";

    private static string? Fingerprint(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? KeyOf(file) : null;
        }
        catch
        {
            return null;
        }
    }

    private static HashSet<string> LoadSeen(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? [], StringComparer.Ordinal);
            }
        }
        catch
        {
            // A broken list only means old files may be offered once more.
        }

        return new HashSet<string>(StringComparer.Ordinal);
    }

    private void SaveSeen()
    {
        List<string> copy;
        lock (_sync)
        {
            copy = [.. _seen];
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_seenPath)!);
            string temp = _seenPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(copy));
            File.Move(temp, _seenPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log?.Invoke("[autoimport] Seen list not saved: " + ex.Message);
        }
    }
}
