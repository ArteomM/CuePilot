namespace ReplioDesktop.ViewModels;

/// <summary>
/// First start: sign in → sound check → ready (UX audit 2026-11-27, №2). Before, the first «Запустить» on Windows opened
/// a technical three-step wizard and only then said «войдите в настройках»: nine steps to the first hint. Now the app
/// asks to sign in as soon as its window opens, then offers the 12-second sound check once, and «Запустить» without an
/// account asks to sign in on the spot. Each question is a two-button dialog shown by the window
/// (<see cref="WelcomePromptRequested"/>): true means the first, accent button.
/// </summary>
public partial class MainViewModel
{
    public enum WelcomeStep
    {
        SignIn,
        SoundCheck,
        SignInToRecord
    }

    /// <summary>The window shows the question for the step; true = «Войти» / «Проверить звук».</summary>
    public event Func<WelcomeStep, bool>? WelcomePromptRequested;

    private bool _welcomeAsked;

    public string WelcomeTitle(WelcomeStep step) => L[step switch
    {
        WelcomeStep.SignIn => "WelcomeSignInTitle",
        WelcomeStep.SoundCheck => "WelcomeSoundTitle",
        _ => "WelcomeRecordSignInTitle"
    }];

    public string WelcomeText(WelcomeStep step) => L[step switch
    {
        WelcomeStep.SignIn => "WelcomeSignInText",
        WelcomeStep.SoundCheck => "WelcomeSoundText",
        _ => "WelcomeRecordSignInText"
    }];

    public string WelcomeAccept(WelcomeStep step) => L[step == WelcomeStep.SoundCheck ? "WelcomeSoundAccept" : "WelcomeSignInAccept"];

    public string WelcomeDecline(WelcomeStep step) => L[step == WelcomeStep.SignInToRecord ? "WelcomeCancel" : "WelcomeLater"];

    /// <summary>Once per start, after the main window is shown: an account that is not signed in is asked to sign in.</summary>
    public async void StartWelcomeIfNeeded()
    {
        if (_welcomeAsked || !IsManagedAi || IsSigningIn)
        {
            return;
        }

        _welcomeAsked = true;
        if (IsSignedIn)
        {
            MarkWelcomeDone();
            return;
        }

        try
        {
            if (WelcomePromptRequested?.Invoke(WelcomeStep.SignIn) == true)
            {
                await SignInAndWelcomeAsync();
            }
        }
        catch (Exception ex)
        {
            AppendLog("[welcome] " + ex.Message);
        }
    }

    /// <summary>Signs in; the first time it worked, offers the sound check.</summary>
    private async Task SignInAndWelcomeAsync()
    {
        await SignInAsync();
        if (!IsSignedIn)
        {
            return;
        }

        bool first = !_settings.WelcomeDone;
        MarkWelcomeDone();
        if (!first || IsCapturing || _isSoundCheckRunning)
        {
            return;
        }

        if (WelcomePromptRequested?.Invoke(WelcomeStep.SoundCheck) == true)
        {
            SelectedMainPage = "Settings";
            SettingsSection = SettingsSpeech;
            RunAudioCaptureTest();
        }
    }

    /// <summary>«Запустить» without an account: sign in right from the question, not a notice and a trip to the settings.</summary>
    private void AskSignInToRecord()
    {
        if (WelcomePromptRequested == null)
        {
            NotificationRequested?.Invoke(L["WelcomeRecordSignInTitle"], L["AccountSignInRequired"], false);
            SelectedMainPage = "Settings";
            SettingsSection = SettingsAccount;
            return;
        }

        if (WelcomePromptRequested.Invoke(WelcomeStep.SignInToRecord))
        {
            _ = SignInAndWelcomeAsync();
        }
    }

    private void MarkWelcomeDone()
    {
        if (_settings.WelcomeDone)
        {
            return;
        }

        _settings.WelcomeDone = true;
        _settingsService.Save(_settings);
    }
}
