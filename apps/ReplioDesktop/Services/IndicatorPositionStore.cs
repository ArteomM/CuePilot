using System.IO;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>
/// Where the user left the floating bar (the «мини-панель»), kept between launches in
/// %LocalAppData%\Replio\mini-panel-position.json (this computer only: monitors differ between computers).
/// The bottom-left corner is kept, because the prompter panel makes the window grow upwards from the bar.
/// Kept in window units (DIPs) on both systems; the window fits it into the visible area of the nearest
/// monitor when it is used, so a monitor that is gone or a changed layout never leaves the bar off screen.
/// Read and written off the UI thread.
/// </summary>
public sealed class IndicatorPositionStore
{
    private readonly object _writeSync = new();
    private IndicatorPlacement? _latest;
    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Replio",
        "mini-panel-position.json");

    public IndicatorPlacement? Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            IndicatorPlacement? placement = JsonSerializer.Deserialize<IndicatorPlacement>(File.ReadAllText(_filePath));
            return placement != null && double.IsFinite(placement.Left) && double.IsFinite(placement.Bottom) ? placement : null;
        }
        catch (Exception)
        {
            // A broken file only means the default place.
            return null;
        }
    }

    /// <summary>Writes in the background; the latest call wins.</summary>
    public void SaveInBackground(double left, double bottom)
    {
        Volatile.Write(ref _latest, new IndicatorPlacement { Left = Math.Round(left, 1), Bottom = Math.Round(bottom, 1) });
        _ = Task.Run(() =>
        {
            lock (_writeSync)
            {
                try
                {
                    // Several quick moves: whichever write runs last writes the newest place.
                    IndicatorPlacement placement = Volatile.Read(ref _latest)!;
                    Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                    File.WriteAllText(_filePath, JsonSerializer.Serialize(placement));
                }
                catch (Exception)
                {
                    // The position is a convenience: a locked or read-only file must not disturb the bar.
                }
            }
        });
    }
}

public sealed class IndicatorPlacement
{
    /// <summary>Left edge of the floating bar.</summary>
    public double Left { get; set; }

    /// <summary>Bottom edge of the floating bar's window.</summary>
    public double Bottom { get; set; }
}
