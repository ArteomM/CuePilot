namespace ReplioDesktop.ViewModels;

/// <summary>
/// Windows refused the microphone (the privacy switches, the consent prompt for desktop apps, an antivirus guarding the
/// microphone) or it sends only digital silence. DesktopCapture says so («[mic-denied]», «[mic-zero]», MicAccess.cs
/// there); the recording bar then says what to do, with a link to Windows' microphone settings. The recording goes on,
/// and once the microphone is allowed DesktopCapture picks it up by itself («[mic-restored]»). The sound check in
/// Settings says the same and shows the link under its verdict. Windows only: the Mac has its own permission checks.
/// </summary>
public partial class MainViewModel
{
    private const string WindowsMicrophoneSettings = "ms-settings:privacy-microphone";

    private bool _micRefusedShown;
    private string _micBarNotice = string.Empty;
    private bool _soundCheckMicDenied;
    private bool _soundCheckMicZero;
    private bool _showMicSettingsLink;
    private RelayCommand? _openMicSettingsCommand;

    /// <summary>«Открыть настройки микрофона» under the sound check's verdict, after Windows refused the microphone.</summary>
    public bool ShowMicSettingsLink
    {
        get => _showMicSettingsLink;
        private set
        {
            if (_showMicSettingsLink == value)
            {
                return;
            }

            _showMicSettingsLink = value;
            OnPropertyChanged();
        }
    }

    public RelayCommand OpenMicSettingsCommand => _openMicSettingsCommand ??= new RelayCommand(OpenWindowsMicrophoneSettings);

    private void OpenWindowsMicrophoneSettings() => OpenUrl(WindowsMicrophoneSettings);

    /// <summary>A recording starts or ends: the previous recording's microphone notice goes.</summary>
    private void ResetMicAccessNotice()
    {
        _micRefusedShown = false;
        if (_micBarNotice.Length > 0 && Prompter.BarNoticeText == _micBarNotice)
        {
            Prompter.ClearBarNotice();
        }

        _micBarNotice = string.Empty;
    }

    /// <summary>«[mic-denied] …», «[mic-zero] name» during a recording: once per recording, on the bar with the link.</summary>
    private bool OnMicAccessLine(string line)
    {
        if (line.StartsWith("[mic-restored]", StringComparison.Ordinal))
        {
            ResetMicAccessNotice();
            string name = line["[mic-restored]".Length..].Trim();
            OverlayNoticeRequested?.Invoke(string.Format(L["MicRestoredNotice"], name));
            return true;
        }

        bool denied = line.StartsWith("[mic-denied]", StringComparison.Ordinal);
        bool zero = line.StartsWith("[mic-zero]", StringComparison.Ordinal);
        if (!denied && !zero)
        {
            return false;
        }

        if (!OperatingSystem.IsWindows() || _micRefusedShown)
        {
            return true;
        }

        _micRefusedShown = true;
        string micName = zero ? line["[mic-zero]".Length..].Trim() : string.Empty;
        string text = denied ? L["MicDeniedNotice"] : string.Format(L["MicZeroNotice"], micName.Length > 0 ? micName : L["MicZeroUnnamed"]);
        _micBarNotice = text;
        Prompter.ShowBarNotice(text, L["MicOpenWindowsSettings"], OpenWindowsMicrophoneSettings, null);
        return true;
    }

    /// <summary>Lines of the sound check: «[mic-denied]» and «[mic-zero]» change its verdict on the microphone.</summary>
    private void OnSoundCheckMicLine(string line)
    {
        if (line.Contains("[mic-denied]", StringComparison.Ordinal))
        {
            _soundCheckMicDenied = true;
        }
        else if (line.Contains("[mic-zero]", StringComparison.Ordinal))
        {
            _soundCheckMicZero = true;
        }
    }

    private void ResetSoundCheckMicAccess()
    {
        _soundCheckMicDenied = false;
        _soundCheckMicZero = false;
        ShowMicSettingsLink = false;
    }

    /// <summary>The verdict on the microphone when it was not heard: refused, digital silence, or simply quiet.</summary>
    private string SoundCheckMicSilentVerdict()
    {
        if (OperatingSystem.IsWindows() && (_soundCheckMicDenied || _soundCheckMicZero))
        {
            ShowMicSettingsLink = true;
            return L[_soundCheckMicDenied ? "SoundCheckMicDenied" : "SoundCheckMicZero"];
        }

        return L["SoundCheckMicSilent"];
    }
}
