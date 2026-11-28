using System.IO;
using System.Text.Json;
using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>&lt;data folder&gt;\home.json (see DataLocation): questions about all meetings and the day summaries.</summary>
public class JsonHomeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;

    public JsonHomeStore()
    {
        string root = DataLocation.Root;
        Directory.CreateDirectory(root);
        _path = Path.Combine(root, "home.json");
    }

    public HomeData Load()
    {
        if (!File.Exists(_path))
        {
            return new HomeData();
        }

        try
        {
            using FileStream stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize<HomeData>(stream, JsonOptions) ?? new HomeData();
        }
        catch
        {
            // A broken file must not take the home screen down; keep a copy and start empty.
            try
            {
                File.Copy(_path, _path + ".broken", overwrite: true);
            }
            catch
            {
            }

            return new HomeData();
        }
    }

    public void Save(HomeData data)
    {
        string tempPath = _path + ".tmp";
        File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions));
        File.Move(tempPath, _path, overwrite: true);
    }
}
