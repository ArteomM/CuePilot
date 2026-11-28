using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace ReplioDesktop.Services;

/// <summary>
/// The voice print model of «Кто говорит» (3D-Speaker CAM++, 28 MB, Apache-2.0): downloaded once into the speech
/// models folder the first time voices are looked for, checked by its SHA-256. The small segmentation model ships
/// with the app (DesktopCapture/VoiceModel, on the phone an asset).
/// </summary>
public static class VoiceModels
{
    public const string VoiceModelFile = "voice-prints.onnx";
    public const string SegmentationFile = "voice-segmentation.onnx";

    private const long VoiceModelBytes = 28281165;
    private const string VoiceModelSha256 = "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b";

    /// <summary>Mirrors, tried in turn: the sherpa-onnx release on GitHub, then its copy on Hugging Face.</summary>
    private static readonly string[] VoiceModelUrls =
    [
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx",
        "https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/main/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"
    ];

    private static readonly HttpClient DownloadClient = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Replio",
        "models",
        "voices");

    public static string VoiceModelPath => Path.Combine(Folder, VoiceModelFile);

    public static bool IsReady
    {
        get
        {
            try
            {
                var file = new FileInfo(VoiceModelPath);
                return file.Exists && file.Length == VoiceModelBytes;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Downloads the model when it is not there yet (one download at a time). Throws with the last network error when
    /// no mirror gave a good copy.
    /// </summary>
    public static async Task EnsureAsync(IProgress<double>? progress, CancellationToken token)
    {
        if (IsReady)
        {
            return;
        }

        await DownloadGate.WaitAsync(token);
        try
        {
            if (IsReady)
            {
                return;
            }

            Directory.CreateDirectory(Folder);
            string part = VoiceModelPath + ".part";
            Exception? last = null;
            foreach (string url in VoiceModelUrls)
            {
                try
                {
                    await DownloadAsync(url, part, progress, token);
                    if (!await HasHashAsync(part, VoiceModelSha256, token))
                    {
                        throw new InvalidDataException("The downloaded voice model is damaged.");
                    }

                    File.Move(part, VoiceModelPath, overwrite: true);
                    return;
                }
                catch (OperationCanceledException)
                {
                    TryDelete(part);
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    TryDelete(part);
                }
            }

            throw last ?? new IOException("The voice model could not be downloaded.");
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static async Task DownloadAsync(string url, string path, IProgress<double>? progress, CancellationToken token)
    {
        using HttpResponseMessage response = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? VoiceModelBytes;
        await using Stream source = await response.Content.ReadAsStreamAsync(token);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), token);
            done += read;
            progress?.Report(Math.Min(1, done / (double)Math.Max(1, total)));
        }
    }

    private static async Task<bool> HasHashAsync(string path, string expected, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, token);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}
