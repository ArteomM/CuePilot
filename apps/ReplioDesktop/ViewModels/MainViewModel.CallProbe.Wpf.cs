using System.IO;
using Microsoft.Win32;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Начать запись?» on Windows: Windows itself records which apps use the microphone (Settings → Privacy →
/// Microphone shows the same list). An app is using it now while its LastUsedTimeStop is 0. Reading these keys
/// needs no rights and costs next to nothing.
/// </summary>
public partial class MainViewModel
{
    private partial Func<IReadOnlyList<string>>? CreateCallProbe() => WindowsMicrophoneUse.CallAppsUsingMic;

    private static class WindowsMicrophoneUse
    {
        private const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

        public static IReadOnlyList<string> CallAppsUsingMic()
        {
            var apps = new List<string>();
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(ConsentStore);
            if (root == null)
            {
                return apps;
            }

            foreach (string name in root.GetSubKeyNames())
            {
                if (string.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    // Desktop programs: «C:#Program Files#Zoom#bin#Zoom.exe».
                    using RegistryKey? programs = root.OpenSubKey(name);
                    foreach (string program in programs?.GetSubKeyNames() ?? [])
                    {
                        Check(programs!, program, Path.GetFileNameWithoutExtension(program.Replace('#', '\\')), apps);
                    }
                }
                else
                {
                    // Store apps: «MSTeams_8wekyb3d8bbwe».
                    Check(root, name, name, apps);
                }
            }

            return apps;
        }

        private static void Check(RegistryKey parent, string subKey, string program, List<string> apps)
        {
            using RegistryKey? key = parent.OpenSubKey(subKey);
            if (key?.GetValue("LastUsedTimeStop") is long stop && stop == 0 &&
                key.GetValue("LastUsedTimeStart") is long start && start > 0 &&
                CallApps.NameOf(program) is { } app &&
                !apps.Contains(app))
            {
                apps.Add(app);
            }
        }
    }
}
