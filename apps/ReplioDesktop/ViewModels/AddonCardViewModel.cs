using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Подробнее» about an add-on: a small card inside the main window (never a window over everything, no sound, no prices).
/// Three lines of what it gives, «Подключить на replio.ru» (or, for a member of a «Команда», who connects it),
/// «Попробовать 30 минут» for the prompter while the server offers the trial, «Больше не показывать» and «×».
/// Shared by both platforms; MainViewModel.Addons.cs fills it.
/// </summary>
public sealed class AddonCardViewModel : ObservableObject
{
    private readonly Action<string> _connect;
    private readonly Func<Task<string>> _startTrial;
    private readonly Action<string> _neverShow;
    private string _kind = string.Empty;
    private bool _isOpen;
    private bool _isBusy;
    private string _error = string.Empty;
    private bool _showTrial;
    private bool _teamMember;

    public AddonCardViewModel(LocalizationService localizer, Action<string> connect, Func<Task<string>> startTrial, Action<string> neverShow)
    {
        L = localizer;
        _connect = connect;
        _startTrial = startTrial;
        _neverShow = neverShow;
        ConnectCommand = new RelayCommand(() => _connect(_kind));
        TrialCommand = new RelayCommand(async () => await StartTrialAsync(), () => !_isBusy);
        NeverShowCommand = new RelayCommand(() =>
        {
            _neverShow(_kind);
            Close();
        });
        CloseCommand = new RelayCommand(Close);
    }

    public LocalizationService L { get; }

    /// <summary>«prompter» or «local».</summary>
    public string Kind => _kind;

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (_isOpen == value)
            {
                return;
            }

            _isOpen = value;
            OnPropertyChanged();
        }
    }

    public string Title => _kind == "local" ? L["AddonLocalTitle"] : L["AddonPrompterTitle"];

    public string Line1 => L[_kind == "local" ? "AddonLocalLine1" : "AddonPrompterLine1"];

    public string Line2 => L[_kind == "local" ? "AddonLocalLine2" : "AddonPrompterLine2"];

    public string Line3 => L[_kind == "local" ? "AddonLocalLine3" : "AddonPrompterLine3"];

    /// <summary>«Подключить на replio.ru»: not for a member of a «Команда», who cannot pay for it.</summary>
    public bool ShowConnect => !_teamMember;

    /// <summary>«Подключает тот, кто оплачивает команду».</summary>
    public bool ShowTeamNote => _teamMember;

    /// <summary>«Попробовать 30 минут»: the prompter only, while the server offers the trial.</summary>
    public bool ShowTrial => _showTrial;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            _isBusy = value;
            OnPropertyChanged();
            TrialCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>What the server said when the trial was refused (shown as it is).</summary>
    public string Error
    {
        get => _error;
        private set
        {
            _error = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error.Length > 0;

    public RelayCommand ConnectCommand { get; }

    public RelayCommand TrialCommand { get; }

    public RelayCommand NeverShowCommand { get; }

    public RelayCommand CloseCommand { get; }

    public void Open(string kind, bool trialAvailable, bool teamMember)
    {
        _kind = kind == "local" ? "local" : "prompter";
        _showTrial = _kind == "prompter" && trialAvailable;
        _teamMember = teamMember;
        Error = string.Empty;
        foreach (string name in new[] { nameof(Kind), nameof(Title), nameof(Line1), nameof(Line2), nameof(Line3), nameof(ShowConnect), nameof(ShowTeamNote), nameof(ShowTrial) })
        {
            OnPropertyChanged(name);
        }

        IsOpen = true;
    }

    public void Close()
    {
        IsOpen = false;
        Error = string.Empty;
    }

    private async Task StartTrialAsync()
    {
        IsBusy = true;
        Error = string.Empty;
        try
        {
            string error = await _startTrial();
            if (error.Length == 0)
            {
                Close();
            }
            else
            {
                Error = error;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
