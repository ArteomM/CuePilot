using System.Diagnostics;
using System.Runtime.InteropServices;
using ReplioDesktop.Services;

namespace Replio.Avalonia.Platform;

/// <summary>
/// The two macOS privacy permissions a recording needs: the microphone (your voice) and
/// «Screen &amp; System Audio Recording» (the other side of the call, captured by ScreenCaptureKit).
/// </summary>
public static class MacPermissions
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string AvFoundationPath = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    /// <summary>CFBundleIdentifier in macos/Info.plist: macOS keeps the permissions under this name.</summary>
    private const string BundleId = "app.replio.desktop";
    public const string MicrophoneService = "Microphone";
    public const string ScreenCaptureService = "ScreenCapture";

    public enum MicrophoneState
    {
        NotDetermined = 0,
        Restricted = 1,
        Denied = 2,
        Authorized = 3
    }

    /// <summary>True once the user allowed it; macOS reports a new grant only after Replio restarts.</summary>
    public static bool ScreenCaptureGranted
    {
        get
        {
            try
            {
                return CGPreflightScreenCaptureAccess();
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[permissions] screen check failed: " + ex.Message);
                return true;
            }
        }
    }

    /// <summary>Shows the system prompt the first time and lists Replio in System Settings; returns the current state.</summary>
    public static bool RequestScreenCapture()
    {
        try
        {
            return CGRequestScreenCaptureAccess();
        }
        catch (Exception ex)
        {
            Trace.WriteLine("[permissions] screen request failed: " + ex.Message);
            return false;
        }
    }

    public static MicrophoneState Microphone
    {
        get
        {
            try
            {
                NativeLibrary.Load(AvFoundationPath);
                IntPtr deviceClass = objc_getClass("AVCaptureDevice");
                IntPtr mediaType = objc_msgSend_string(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), "soun"); // AVMediaTypeAudio
                long status = objc_msgSend_long(deviceClass, sel_registerName("authorizationStatusForMediaType:"), mediaType);
                return (MicrophoneState)status;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[permissions] microphone check failed: " + ex.Message);
                return MicrophoneState.Authorized;
            }
        }
    }

    /// <summary>
    /// Starts the microphone prompt through the audio helper (inside Replio.app, so macOS asks on behalf of Replio).
    /// Returns the helper process, which exits once the user answered, or null when it could not start.
    /// </summary>
    public static Process? StartMicrophoneRequest(string helperPath) => StartHelper(helperPath, "request-mic");

    /// <summary>
    /// Asks for «Screen &amp; System Audio Recording» from the audio helper. A new process each time, so macOS shows the
    /// prompt and lists Replio in System Settings again even after Replio itself asked once (or after a reset).
    /// Falls back to asking from Replio itself when the helper is missing.
    /// </summary>
    public static void RequestScreenCaptureThroughHelper(string helperPath)
    {
        Process? process = StartHelper(helperPath, "request-screen");
        if (process == null)
        {
            RequestScreenCapture();
            return;
        }

        process.Dispose();
    }

    /// <summary>
    /// Starts «replio-audio check-screen», which exits with 0 when the permission is on. Replio's own check keeps the
    /// answer it got at start-up (macOS applies a new grant to a running app only after a restart), while the sound of
    /// the call is captured by the helper, a new process each time: its answer is the one that counts.
    /// </summary>
    public static Process? StartScreenCaptureCheck(string helperPath) => StartHelper(helperPath, "check-screen");

    /// <summary>
    /// macOS keeps each privacy permission together with the app's signature (its «designated requirement»). Up to
    /// 1.1.5 Replio was signed ad hoc, a new signature in every build, so after an update macOS no longer took it for
    /// the app the user had allowed: System Settings still showed Replio as allowed, the app was refused and asked
    /// again, and turning the switch off and on did not help. When the signature differs from the one of the previous
    /// launch, Replio clears its own old entries once, so the next recording asks again and the answer sticks. Builds
    /// signed with Replio's certificate (macos/ci-signing.sh) keep one signature, so this happens once after 1.1.5.
    /// Runs off the UI thread: codesign and tccutil take a moment.
    /// </summary>
    public static void ResetStaleGrantsAfterUpdate(Action<string> log)
    {
        string? bundle = AppBundlePath();
        if (bundle == null)
        {
            return; // Not started from Replio.app (dotnet run): there is no signature of the app to compare.
        }

        string? requirement = DesignatedRequirement(bundle);
        if (string.IsNullOrEmpty(requirement))
        {
            log("[permissions] The signature of Replio.app could not be read.");
            return;
        }

        string marker = Path.Combine(DataLocation.ConfigRoot, "mac-signature.txt");
        string previous = string.Empty;
        try
        {
            if (File.Exists(marker))
            {
                previous = File.ReadAllText(marker).Trim();
            }
        }
        catch (Exception ex)
        {
            log("[permissions] The saved signature could not be read: " + ex.Message);
        }

        if (previous == requirement)
        {
            return;
        }

        ResetGrant(MicrophoneService, log);
        ResetGrant(ScreenCaptureService, log);
        try
        {
            Directory.CreateDirectory(DataLocation.ConfigRoot);
            File.WriteAllText(marker, requirement);
        }
        catch (Exception ex)
        {
            log("[permissions] The signature could not be saved: " + ex.Message);
        }

        log(previous.Length == 0
            ? "[permissions] First launch of this signature: old microphone and screen permissions of Replio cleared."
            : "[permissions] Replio's signature changed: old microphone and screen permissions cleared, macOS asks again at the next recording.");
    }

    /// <summary>
    /// Removes Replio's entry for one permission («tccutil reset Microphone app.replio.desktop»), as the «−» button in
    /// System Settings does. Only Replio's own entry and only for this user; the next request shows the macOS prompt again.
    /// </summary>
    public static bool ResetGrant(string service, Action<string> log)
    {
        (int ExitCode, string Output)? result = Run("/usr/bin/tccutil", "reset", service, BundleId);
        if (result is { ExitCode: 0 })
        {
            log($"[permissions] {service}: Replio's old entry cleared.");
            return true;
        }

        log($"[permissions] {service}: the old entry could not be cleared ({result?.Output.Trim() ?? "tccutil did not run"}).");
        return false;
    }

    /// <summary>…/Replio.app when Replio runs from its bundle (Contents/MacOS), otherwise null.</summary>
    private static string? AppBundlePath()
    {
        string bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
        return bundle.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(bundle) ? bundle.TrimEnd('/') : null;
    }

    /// <summary>
    /// The designated requirement macOS stores with a permission: «cdhash H"…"» for an ad-hoc signature,
    /// «identifier "app.replio.desktop" and certificate root = H"…"» for Replio's certificate.
    /// </summary>
    private static string? DesignatedRequirement(string bundle)
    {
        (int ExitCode, string Output)? result = Run("/usr/bin/codesign", "-d", "-r-", bundle);
        if (result is not { ExitCode: 0 })
        {
            return null;
        }

        const string Prefix = "designated =>";
        foreach (string line in result.Value.Output.Split('\n'))
        {
            int index = line.IndexOf(Prefix, StringComparison.Ordinal);
            if (index >= 0)
            {
                return line[(index + Prefix.Length)..].Trim();
            }
        }

        return null;
    }

    private static Process? StartHelper(string helperPath, string command)
    {
        if (!File.Exists(helperPath))
        {
            return null;
        }

        try
        {
            return Process.Start(new ProcessStartInfo(helperPath, command) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[permissions] replio-audio {command} failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Runs a system tool and returns its exit code with stdout and stderr together; null when it did not run.</summary>
    private static (int ExitCode, string Output)? Run(string file, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using Process? process = Process.Start(info);
            if (process == null)
            {
                return null;
            }

            Task<string> error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                    // Already gone.
                }

                return null;
            }

            return (process.ExitCode, output + error.Result);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[permissions] {file} failed: " + ex.Message);
            return null;
        }
    }

    public static void OpenMicrophoneSettings() =>
        OpenUrl("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone");

    public static void OpenScreenCaptureSettings() =>
        OpenUrl("x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture");

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open", url) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Trace.WriteLine("[permissions] cannot open System Settings: " + ex.Message);
        }
    }

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightScreenCaptureAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGRequestScreenCaptureAccess();

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_string(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern long objc_msgSend_long(IntPtr receiver, IntPtr selector, IntPtr argument);
}
