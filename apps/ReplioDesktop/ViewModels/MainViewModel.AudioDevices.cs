using System.Collections.ObjectModel;
using System.IO;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// One row of the device lists: empty id means «as in the system». Its name follows the device really in use
/// («Как в системе (наушники)» once a headset was put on), so it can change.
/// </summary>
public sealed class AudioDeviceOption(string id, string name) : ObservableObject
{
    private string _name = name;

    public string Id { get; } = id;

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value;
            OnPropertyChanged();
        }
    }

    public override string ToString() => Name;
}

/// <summary>
/// Settings → «Речь» → «Устройства»: the microphone and (Windows) the output device whose sound is recorded.
/// «Как в системе» follows the system default. A chosen device that is unplugged is shown as missing and the
/// recording uses the default one (DesktopCapture also falls back to any device that opens).
/// macOS records the sound of all apps at once, so there is no output choice there.
/// </summary>
public partial class MainViewModel
{
    private AudioDeviceOption? _selectedMicDevice;
    private AudioDeviceOption? _selectedOutputDevice;
    private bool _isLoadingAudioDevices;
    private DateTime _audioDevicesLoadedAt = DateTime.MinValue;
    private string _audioDevicesStatus = string.Empty;

    public ObservableCollection<AudioDeviceOption> MicDevices { get; } = [];
    public ObservableCollection<AudioDeviceOption> OutputDevices { get; } = [];

    public bool HasOutputDeviceChoice => OperatingSystem.IsWindows();

    public RelayCommand RefreshAudioDevicesCommand => _refreshAudioDevicesCommand ??= new RelayCommand(async () => await RefreshAudioDevicesAsync(force: true));
    private RelayCommand? _refreshAudioDevicesCommand;

    public string AudioDevicesStatus
    {
        get => _audioDevicesStatus;
        private set
        {
            _audioDevicesStatus = value;
            OnPropertyChanged();
        }
    }

    public AudioDeviceOption? SelectedMicDevice
    {
        get => _selectedMicDevice;
        set
        {
            if (value == null || ReferenceEquals(_selectedMicDevice, value))
            {
                return;
            }

            _selectedMicDevice = value;
            OnPropertyChanged();
            if (!_isLoadingAudioDevices && _settings.MicDeviceId != value.Id)
            {
                _settings.MicDeviceId = value.Id;
                PersistSettingsQuietly();
                AppendLog("[audio] Microphone set: " + (value.Id.Length == 0 ? "system default" : value.Name));
                // During a recording the new microphone takes over at once, in the same meeting.
                _captureOrchestrator.SwitchDevice("mic", value.Id);
                // «Микрофон Replio» sends the same microphone into the call.
                _micBridge.SetMicrophone(value.Id);
            }
        }
    }

    public AudioDeviceOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (value == null || ReferenceEquals(_selectedOutputDevice, value))
            {
                return;
            }

            _selectedOutputDevice = value;
            OnPropertyChanged();
            if (!_isLoadingAudioDevices && _settings.OutputDeviceId != value.Id)
            {
                _settings.OutputDeviceId = value.Id;
                PersistSettingsQuietly();
                AppendLog("[audio] Output device set: " + (value.Id.Length == 0 ? "system default" : value.Name));
                _captureOrchestrator.SwitchDevice("system", value.Id);
            }
        }
    }

    private string CaptureWorkingDirectory()
    {
        string projectDir = Path.Combine(_projectRoot, "apps", "DesktopCapture");
        return Directory.Exists(projectDir) ? projectDir : _projectRoot;
    }

    /// <summary>Fills both lists; called when «Речь» opens (at most every 10 seconds) and by «Обновить список».</summary>
    private async Task RefreshAudioDevicesAsync(bool force)
    {
        if (_isLoadingAudioDevices || (!force && DateTime.UtcNow - _audioDevicesLoadedAt < TimeSpan.FromSeconds(10)))
        {
            return;
        }

        _isLoadingAudioDevices = true;
        AudioDevicesStatus = L["AudioDevicesLoading"];
        try
        {
            IReadOnlyList<AudioDeviceInfo> listed = await AudioDeviceCatalog.ListAsync(CaptureWorkingDirectory());
            _audioDevicesLoadedAt = DateTime.UtcNow;
            // VB-CABLE is how «Микрофон Replio» reaches the call: never Replio's own microphone or recorded output.
            OnReplioCableSeen(listed.Any(d => MicBridgeService.IsReplioCable(d.Name)));
            List<AudioDeviceInfo> devices = listed.Where(d => !MicBridgeService.IsReplioCable(d.Name)).ToList();
            Fill(MicDevices, devices.Where(d => d.IsInput).ToList(), _settings.MicDeviceId, option => _selectedMicDevice = option);
            Fill(OutputDevices, devices.Where(d => !d.IsInput).ToList(), _settings.OutputDeviceId, option => _selectedOutputDevice = option);
            OnPropertyChanged(nameof(SelectedMicDevice));
            OnPropertyChanged(nameof(SelectedOutputDevice));
            AudioDevicesStatus = devices.Any(d => d.IsInput) ? string.Empty : L["AudioDevicesNoMic"];
        }
        catch (Exception ex)
        {
            AppendLog("[audio] Device list failed: " + ex.Message);
            AudioDevicesStatus = L["AudioDevicesFailed"];
            if (MicDevices.Count == 0)
            {
                Fill(MicDevices, [], _settings.MicDeviceId, option => _selectedMicDevice = option);
                Fill(OutputDevices, [], _settings.OutputDeviceId, option => _selectedOutputDevice = option);
                OnPropertyChanged(nameof(SelectedMicDevice));
                OnPropertyChanged(nameof(SelectedOutputDevice));
            }
        }
        finally
        {
            _isLoadingAudioDevices = false;
        }
    }

    private void Fill(ObservableCollection<AudioDeviceOption> list, List<AudioDeviceInfo> devices, string chosenId, Action<AudioDeviceOption> select)
    {
        list.Clear();
        AudioDeviceInfo? systemDefault = devices.FirstOrDefault(d => d.IsDefault);
        bool input = ReferenceEquals(list, MicDevices);
        if (input)
        {
            _listedDefaultMic = systemDefault?.Name ?? string.Empty;
        }
        else
        {
            _listedDefaultOutput = systemDefault?.Name ?? string.Empty;
        }

        var fallback = new AudioDeviceOption(string.Empty, SystemDefaultLabel(input));
        list.Add(fallback);
        foreach (AudioDeviceInfo device in devices)
        {
            list.Add(new AudioDeviceOption(device.Id, device.Name));
        }

        AudioDeviceOption? chosen = list.FirstOrDefault(o => o.Id == (chosenId ?? string.Empty));
        if (chosen == null)
        {
            // Chosen earlier but not connected now: kept in Settings, the recording uses the default meanwhile.
            chosen = new AudioDeviceOption(chosenId!, L["AudioDeviceMissing"]);
            list.Add(chosen);
        }

        select(chosen);
    }

    private string _listedDefaultMic = string.Empty;
    private string _listedDefaultOutput = string.Empty;
    private string _activeMicName = string.Empty;
    private string _activeOutputName = string.Empty;

    /// <summary>The microphone Replio listens to right now (the recording's, else «Микрофон Replio»'s); empty when unknown.</summary>
    public string ActiveMicName =>
        IsCapturing && _activeMicName.Length > 0 ? _activeMicName
        : _micBridge.IsActive ? _micBridge.Detail
        : string.Empty;

    /// <summary>The output device the other side is recorded from right now; empty outside a recording.</summary>
    public string ActiveOutputName => IsCapturing ? _activeOutputName : string.Empty;

    /// <summary>The microphone or the output device in use changed (a headset was put on, the recording started).</summary>
    public event Action? ActiveDevicesChanged;

    /// <summary>
    /// «Как в системе (…)»: with «Как в системе» chosen, the device really in use (a headset just put on); otherwise the
    /// one Windows lists as the default.
    /// </summary>
    private string SystemDefaultLabel(bool input)
    {
        bool followsSystem = string.IsNullOrEmpty(input ? _settings.MicDeviceId : _settings.OutputDeviceId);
        string active = input ? ActiveMicName : ActiveOutputName;
        string name = followsSystem && active.Length > 0 ? active : input ? _listedDefaultMic : _listedDefaultOutput;
        return name.Length == 0 ? L["AudioDeviceSystemDefault"] : string.Format(L["AudioDeviceSystemDefaultNamed"], name);
    }

    /// <summary>«[mic-active] …» and the like from DesktopCapture, the bridge's microphone, the start and end of a recording.</summary>
    private void OnActiveDevicesChanged()
    {
        if (MicDevices.Count > 0)
        {
            MicDevices[0].Name = SystemDefaultLabel(true);
        }

        if (OutputDevices.Count > 0)
        {
            OutputDevices[0].Name = SystemDefaultLabel(false);
        }

        OnPropertyChanged(nameof(ActiveMicName));
        OnPropertyChanged(nameof(ActiveOutputName));
        ActiveDevicesChanged?.Invoke();
    }

    /// <summary>DesktopCapture says which devices it records and when it moved to another one by itself.</summary>
    private void OnCaptureDeviceLine(string line)
    {
        if (line.StartsWith("[mic-active] ", StringComparison.Ordinal))
        {
            _activeMicName = line["[mic-active] ".Length..].Trim();
            OnActiveDevicesChanged();
        }
        else if (line.StartsWith("[system-active] ", StringComparison.Ordinal))
        {
            _activeOutputName = line["[system-active] ".Length..].Trim();
            OnActiveDevicesChanged();
        }
        else if (line.StartsWith("[mic-follow] ", StringComparison.Ordinal))
        {
            // A headset was put on or taken off: the floating bar says which microphone Replio hears now.
            OverlayNoticeRequested?.Invoke(string.Format(L["MicChosenNotice"], line["[mic-follow] ".Length..].Trim()));
        }
        else if (line.StartsWith("[system-follow] ", StringComparison.Ordinal))
        {
            OverlayNoticeRequested?.Invoke(string.Format(L["OutputChosenNotice"], line["[system-follow] ".Length..].Trim()));
        }
    }

    /// <summary>Live level while recording (loudest of the microphone and the computer, 0–1) for the floating bar.</summary>
    public event Action<double>? LiveLevelChanged;

    /// <summary>While the prompter key is held the mark follows the microphone only: it shows that Replio listens to you.</summary>
    private void OnLiveLevel(double system, double mic) =>
        LiveLevelChanged?.Invoke(_prompterController.IsHolding ? mic : Math.Max(system, mic));

    /// <summary>
    /// The quick device menu of the floating bar: both lists (filled if needed) with the current choice.
    /// A device picked there is saved like in Settings and, during a recording, switched at once.
    /// </summary>
    public async Task<(IReadOnlyList<AudioDeviceOption> Mics, IReadOnlyList<AudioDeviceOption> Outputs)> GetAudioDevicesForMenuAsync()
    {
        await RefreshAudioDevicesAsync(force: MicDevices.Count == 0);
        return (MicDevices.ToList(), HasOutputDeviceChoice ? OutputDevices.ToList() : []);
    }

    public void ChooseAudioDevice(bool microphone, AudioDeviceOption option)
    {
        if (microphone)
        {
            SelectedMicDevice = option;
        }
        else
        {
            SelectedOutputDevice = option;
        }

        OverlayNoticeRequested?.Invoke(string.Format(L[microphone ? "MicChosenNotice" : "OutputChosenNotice"], option.Name));
    }

    private void OnSettingsSectionChangedForAudio()
    {
        if (IsSettingsSpeech)
        {
            _ = RefreshAudioDevicesAsync(force: false);
        }
    }
}
