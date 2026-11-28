using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ReplioDesktop.Services;

namespace Replio.Avalonia.Platform;

/// <summary>
/// «Начать запись?» on the Mac: which call apps hold the microphone. macOS 14.2 and later list the processes that
/// take audio input (the orange dot in the menu bar comes from the same place); on older systems the microphone being
/// busy plus an open call app is taken as a call. Reading this needs no permission.
/// </summary>
internal static class MacMicrophoneUse
{
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint SystemObject = 1;
    private const uint Utf8 = 0x08000100;

    private static readonly uint ScopeGlobal = Code("glob");
    private static readonly uint ProcessObjectList = Code("prs#");
    private static readonly uint ProcessPid = Code("ppid");
    private static readonly uint ProcessBundleId = Code("pbid");
    private static readonly uint ProcessIsRunningInput = Code("piri");
    private static readonly uint DefaultInputDevice = Code("dIn ");
    private static readonly uint DeviceIsRunningSomewhere = Code("gone");

    public static IReadOnlyList<string> CallAppsUsingMic()
    {
        var apps = new List<string>();
        var list = Address(ProcessObjectList);
        if (AudioObjectHasProperty(SystemObject, ref list))
        {
            foreach (uint process in ObjectList(SystemObject, ProcessObjectList))
            {
                if (UInt32Of(process, ProcessIsRunningInput) != 1)
                {
                    continue;
                }

                int pid = (int)UInt32Of(process, ProcessPid);
                if (pid == Environment.ProcessId)
                {
                    continue;
                }

                string? app = CallApps.NameOf(StringOf(process, ProcessBundleId)) ?? CallApps.NameOf(ProcessName(pid));
                if (app != null && !apps.Contains(app))
                {
                    apps.Add(app);
                }
            }

            return apps;
        }

        // Before macOS 14.2: the microphone is busy and a call app is open.
        uint device = UInt32Of(SystemObject, DefaultInputDevice);
        if (device == 0 || UInt32Of(device, DeviceIsRunningSomewhere) != 1)
        {
            return apps;
        }

        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                string? app = CallApps.NameOf(SafeName(process));
                if (app != null && app != CallApps.Browser && !apps.Contains(app))
                {
                    apps.Add(app);
                }
            }
        }

        return apps;
    }

    private static uint Code(string fourChars) =>
        (uint)(fourChars[0] << 24 | fourChars[1] << 16 | fourChars[2] << 8 | fourChars[3]);

    private static PropertyAddress Address(uint selector) => new() { Selector = selector, Scope = ScopeGlobal, Element = 0 };

    private static uint[] ObjectList(uint target, uint selector)
    {
        var address = Address(selector);
        if (AudioObjectGetPropertyDataSize(target, ref address, 0, IntPtr.Zero, out uint size) != 0 || size == 0)
        {
            return [];
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (AudioObjectGetPropertyData(target, ref address, 0, IntPtr.Zero, ref size, buffer) != 0)
            {
                return [];
            }

            var ids = new int[size / sizeof(uint)];
            Marshal.Copy(buffer, ids, 0, ids.Length);
            return ids.Select(id => (uint)id).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static uint UInt32Of(uint target, uint selector)
    {
        var address = Address(selector);
        uint size = sizeof(uint);
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            return AudioObjectGetPropertyData(target, ref address, 0, IntPtr.Zero, ref size, buffer) == 0
                ? (uint)Marshal.ReadInt32(buffer)
                : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? StringOf(uint target, uint selector)
    {
        var address = Address(selector);
        uint size = (uint)IntPtr.Size;
        IntPtr buffer = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            if (AudioObjectGetPropertyData(target, ref address, 0, IntPtr.Zero, ref size, buffer) != 0)
            {
                return null;
            }

            IntPtr text = Marshal.ReadIntPtr(buffer);
            if (text == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var bytes = new byte[512];
                return CFStringGetCString(text, bytes, bytes.Length, Utf8)
                    ? Encoding.UTF8.GetString(bytes, 0, Math.Max(0, Array.IndexOf(bytes, (byte)0)))
                    : null;
            }
            finally
            {
                CFRelease(text);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? ProcessName(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return SafeName(process);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? SafeName(Process process)
    {
        try
        {
            return process.ProcessName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [DllImport(CoreAudio)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool AudioObjectHasProperty(uint objectId, ref PropertyAddress address);

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyDataSize(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier, out uint size);

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyData(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier, ref uint size, IntPtr data);

    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFStringGetCString(IntPtr text, byte[] buffer, long bufferSize, uint encoding);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);
}
