using System;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace DesktopCapture
{
    /// <summary>
    /// Why a microphone gives Replio nothing on Windows. A refused microphone (privacy settings, the consent prompt for
    /// desktop apps, an antivirus that guards the microphone) opens with E_ACCESSDENIED or delivers digital silence; the
    /// recording then says so with «[mic-denied] …» and the app tells the user where to allow it.
    /// </summary>
    internal static class MicAccess
    {
        private const int AccessDenied = unchecked((int)0x80070005);

        /// <summary>True when the error (or one it wraps) is «access denied».</summary>
        public static bool IsAccessDenied(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e is UnauthorizedAccessException || e.HResult == AccessDenied)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The message with its HRESULT, so the log always shows the code Windows gave.</summary>
        public static string Describe(Exception ex)
        {
            string message = ex.Message ?? string.Empty;
            string code = "0x" + ex.HResult.ToString("X8");
            return message.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0 ? message : message + " (" + code + ")";
        }

        /// <summary>
        /// Which Windows privacy switch keeps the microphone from Replio, or null when none does (or it cannot be read).
        /// Settings → Privacy &amp; security → Microphone: «Microphone access» (the whole computer), «Let apps access your
        /// microphone», «Let desktop apps access your microphone», and the per-app switch of newer Windows 11 builds.
        /// </summary>
        public static string PrivacyBlock()
        {
#if WINDOWS
            try
            {
                const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
                if (IsDeny(Registry.LocalMachine, Store))
                {
                    return "microphone access is off for this computer";
                }

                if (IsDeny(Registry.CurrentUser, Store))
                {
                    return "microphone access is off for apps";
                }

                if (IsDeny(Registry.CurrentUser, Store + @"\NonPackaged"))
                {
                    return "microphone access is off for desktop apps";
                }

                string exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe) && IsDeny(Registry.CurrentUser, Store + @"\NonPackaged\" + exe.Replace('\\', '#')))
                {
                    return "microphone access is off for Replio";
                }

                using (RegistryKey policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy"))
                {
                    if (policy?.GetValue("LetAppsAccessMicrophone") is int forced && forced == 2)
                    {
                        return "microphone access is turned off by a policy";
                    }
                }
            }
            catch (Exception)
            {
                // Not readable: say nothing rather than guess.
            }
#endif
            return null;
        }

        /// <summary>
        /// «[mic-denied] reason» when Windows refused the microphone or a privacy switch is off. The app shows where to
        /// allow it. <paramref name="refused"/>: the last attempt to open a microphone failed with «access denied».
        /// </summary>
        public static bool ReportIfDenied(bool refused)
        {
            string block = PrivacyBlock();
            if (block == null && !refused)
            {
                return false;
            }

            Console.WriteLine("[mic-denied] " + (block ?? "Windows refused access to the microphone"));
            return true;
        }

#if WINDOWS
        private static bool IsDeny(RegistryKey root, string path)
        {
            using (RegistryKey key = root.OpenSubKey(path))
            {
                return key?.GetValue("Value") is string value && string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase);
            }
        }
#endif
    }
}
