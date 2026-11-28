using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using ReplioVoices;

namespace DesktopCapture
{
    partial class Program
    {
        /// <summary>
        /// --separate-voices &lt;sound.ogg&gt; --voice-models &lt;dir&gt; [--voices N]: «Кто говорит» for a kept meeting
        /// (VoiceSeparation.cs). Prints <c>[voices-progress] &lt;done&gt; &lt;total&gt;</c>, then <c>[voice] &lt;start&gt; &lt;end&gt; &lt;n&gt;</c>
        /// per stretch and <c>[voices-done] count=&lt;people&gt;</c>, or <c>[voices-error] &lt;reason&gt;</c>. Runs below normal
        /// priority on half of the cores, so a meeting being recorded meanwhile keeps its speed. A line on stdin stops it.
        /// Exit code: 0 done, 2 stopped, 3 failed.
        /// </summary>
        private static int SeparateVoices(RuntimeOptions options)
        {
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception)
            {
            }

            int stopRequested = 0;
            new Thread(() =>
            {
                try
                {
                    Console.In.ReadLine();
                }
                catch
                {
                }

                Interlocked.Exchange(ref stopRequested, 1);
            }) { IsBackground = true }.Start();

            CultureInfo invariant = CultureInfo.InvariantCulture;
            try
            {
                // The voice model is downloaded by the app (VoiceModels.cs); the small segmentation model ships with DesktopCapture.
                string modelsDirectory = options.VoiceModelsDirectory ?? AppContext.BaseDirectory;
                string segmentation = Path.Combine(modelsDirectory, VoiceSeparation.SegmentationFile);
                if (!File.Exists(segmentation))
                {
                    segmentation = Path.Combine(AppContext.BaseDirectory, VoiceSeparation.SegmentationFile);
                }

                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                var segments = VoiceSeparation.Run(
                    Path.GetFullPath(options.SeparateVoicesPath),
                    segmentation,
                    Path.Combine(modelsDirectory, VoiceSeparation.VoiceModelFile),
                    options.VoiceCount,
                    threads,
                    (done, total) => Console.WriteLine("[voices-progress] " + done.ToString("0.#", invariant) + " " + total.ToString("0.#", invariant)),
                    () => Volatile.Read(ref stopRequested) == 1);
                int people = 0;
                foreach (VoiceSegment segment in segments)
                {
                    Console.WriteLine("[voice] " + segment.Start.ToString("0.##", invariant) + " " + segment.End.ToString("0.##", invariant) + " " + segment.Voice.ToString(invariant));
                    people = Math.Max(people, segment.Voice);
                }

                Console.WriteLine("[voices-done] count=" + people.ToString(invariant));
                return 0;
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("[voices-error] stopped");
                return 2;
            }
            catch (Exception ex)
            {
                // No models, a damaged file, a computer without the instructions onnxruntime needs.
                Console.WriteLine("[voices-error] " + ex.GetType().Name + ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
                return 3;
            }
        }
    }
}
