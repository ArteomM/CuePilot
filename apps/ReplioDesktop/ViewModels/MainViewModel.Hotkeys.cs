using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// One-time switch off the old global keys. Until 1.1.5 «Что сказать» was Ctrl+Enter («Отправить» in mail and chats)
/// and the snapshot Ctrl+Shift+S («Сохранить как»), taken from every program. New installs get Ctrl+Shift+Enter and
/// Ctrl+Shift+F; settings kept from an older version are never changed without asking, so the person is asked once.
/// On Mac the old keys use ⌃ Control, which other apps hardly use, so nothing is asked there.
/// </summary>
public partial class MainViewModel
{
    private const string LegacyAskHotkey = "Ctrl+Enter";
    private const string LegacySnapshotHotkey = "Ctrl+Shift+S";

    /// <summary>True once per install, when the old keys are still set and nothing is being recorded.</summary>
    public bool ShouldOfferHotkeyUpgrade =>
        OperatingSystem.IsWindows() &&
        !_settings.HotkeyUpgradeOffered &&
        !_captureOrchestrator.IsRunning &&
        (IsSameHotkey(AskHotkeyText, LegacyAskHotkey) || IsSameHotkey(SnapshotHotkeyText, LegacySnapshotHotkey));

    public string HotkeyUpgradeMessage
    {
        get
        {
            var defaults = new AppSettings();
            return string.Format(
                L["HotkeyUpgradeMessage"],
                HotkeyDisplay.Format(defaults.AskHotkey),
                HotkeyDisplay.Format(defaults.SnapshotHotkey));
        }
    }

    /// <summary>The answer to the offer; either way it is not asked again.</summary>
    public void ApplyHotkeyUpgrade(bool accept)
    {
        _settings.HotkeyUpgradeOffered = true;
        if (!accept)
        {
            _settingsService.Save(_settings);
            AppendLog("[hotkey] Kept the old keys.");
            return;
        }

        var defaults = new AppSettings();
        if (IsSameHotkey(AskHotkeyText, LegacyAskHotkey))
        {
            AskHotkeyText = defaults.AskHotkey;
        }

        if (IsSameHotkey(SnapshotHotkeyText, LegacySnapshotHotkey))
        {
            SnapshotHotkeyText = defaults.SnapshotHotkey;
        }

        // Saves the flag with the keys and re-registers them.
        SaveSettingsCore(manual: false);
        AppendLog("[hotkey] Switched to the new keys.");
    }

    private static bool IsSameHotkey(string? text, string other) =>
        string.Equals((text ?? string.Empty).Replace(" ", string.Empty), other, StringComparison.OrdinalIgnoreCase);
}
