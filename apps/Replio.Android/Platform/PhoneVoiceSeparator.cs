using System.Runtime.InteropServices;
using ReplioDesktop.Services;
using ReplioVoices;

namespace Replio.Android.Platform;

/// <summary>
/// «Кто говорит» on the phone: VoiceSeparation (the same code as DesktopCapture's) runs in the app's background, on two
/// cores, 10 minutes of sound at a time. The small segmentation model is an asset copied next to the downloaded voice
/// model. 64-bit phones only (the sherpa-onnx libraries exist for arm64 and x86_64).
/// </summary>
internal sealed class PhoneVoiceSeparator : IVoiceSeparator
{
    public static bool IsSupported =>
        RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64;

    public Task<IReadOnlyList<VoiceStretch>> SeparateAsync(
        string soundPath,
        int speakers,
        IProgress<double>? progress,
        Action<string>? log,
        CancellationToken token)
    {
        return Task.Run<IReadOnlyList<VoiceStretch>>(() =>
        {
            string segmentation = Path.Combine(VoiceModels.Folder, VoiceModels.SegmentationFile);
            if (!File.Exists(segmentation))
            {
                Directory.CreateDirectory(VoiceModels.Folder);
                string part = segmentation + ".part";
                using (Stream asset = global::Android.App.Application.Context.Assets!.Open(VoiceModels.SegmentationFile))
                using (var file = File.Create(part))
                {
                    asset.CopyTo(file);
                }

                File.Move(part, segmentation, overwrite: true);
            }

            List<VoiceSegment> segments = VoiceSeparation.Run(
                soundPath,
                segmentation,
                VoiceModels.VoiceModelPath,
                speakers,
                threads: 2,
                (done, total) => progress?.Report(total > 0 ? Math.Clamp(done / total, 0, 1) : 0),
                () => token.IsCancellationRequested);
            log?.Invoke($"[voices] {segments.Count} stretches, {segments.Select(s => s.Voice).DefaultIfEmpty(0).Max()} voices.");
            return segments.Select(s => new VoiceStretch(s.Start, s.End, s.Voice)).ToList();
        }, token);
    }
}
