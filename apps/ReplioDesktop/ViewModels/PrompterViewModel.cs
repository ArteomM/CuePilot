using System.Collections.ObjectModel;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>One line of the other side on the prompter panel: the Russian translation large, the original small.</summary>
public sealed class PrompterSubtitle : ObservableObject
{
    private string _translation = string.Empty;
    private bool _isPending = true;

    public PrompterSubtitle(string original)
    {
        Original = original;
    }

    public string Original { get; }

    /// <summary>Waiting for the translation: the original is shown dimmed meanwhile.</summary>
    public bool IsPending
    {
        get => _isPending;
        private set
        {
            if (_isPending == value)
            {
                return;
            }

            _isPending = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MainOpacity));
        }
    }

    public string MainText => _translation.Length > 0 ? _translation : Original;

    public string SecondaryText => _translation.Length > 0 ? Original : string.Empty;

    public bool HasSecondary => _translation.Length > 0;

    public double MainOpacity => IsPending ? 0.55 : 1.0;

    /// <summary>The Russian translation arrived.</summary>
    public void SetTranslation(string russian)
    {
        _translation = (russian ?? string.Empty).Trim();
        IsPending = false;
        OnPropertyChanged(nameof(MainText));
        OnPropertyChanged(nameof(SecondaryText));
        OnPropertyChanged(nameof(HasSecondary));
    }

    /// <summary>Already Russian, or the translation failed: the original is the line.</summary>
    public void SetOriginalOnly() => SetTranslation(string.Empty);
}

/// <summary>
/// «Суфлёр» on the floating bar: the switch, the other side's language, the last 2–3 lines of the other side with their
/// Russian translation, and the user's last phrase translated into the other side's language. Shared by both platforms:
/// the window binds to it, MainViewModel.Prompter.cs fills it on the UI thread.
/// </summary>
public sealed class PrompterViewModel : ObservableObject
{
    public const int MaxSubtitles = 3;

    private readonly Action<bool> _onEnabledChanged;
    private readonly Action<string> _onLanguageChanged;
    private readonly Action<PrompterInput> _onHold;
    private readonly Action<string> _copy;
    private readonly UiTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _isEnabled;
    private string _languageCode;
    private IReadOnlyList<PrompterLanguageOption> _languages = [];
    private string _phraseText = string.Empty;
    private string _phraseOriginal = string.Empty;
    private string _phraseBadge = string.Empty;
    private string _statusText = string.Empty;
    private bool _isListening;
    private bool _isTranslating;
    private string _hintText = string.Empty;
    private string _holdHint = string.Empty;

    public PrompterViewModel(
        LocalizationService localizer,
        bool enabled,
        string languageCode,
        Action<bool> onEnabledChanged,
        Action<string> onLanguageChanged,
        Action<PrompterInput> onHold,
        Action<string> copy)
    {
        L = localizer;
        _isEnabled = enabled;
        _languageCode = PrompterLanguages.Normalize(languageCode);
        _onEnabledChanged = onEnabledChanged;
        _onLanguageChanged = onLanguageChanged;
        _onHold = onHold;
        _copy = copy;
        CopyPhraseCommand = new RelayCommand(() => _copy(PhraseText), () => HasPhrase);
        ClosePhraseCommand = new RelayCommand(ClearPhrase);
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            if (!_isListening && !_isTranslating)
            {
                StatusText = string.Empty;
            }
        };
        Subtitles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowPanelContent));
        L.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "Item[]")
            {
                _languages = [];
                OnPropertyChanged(nameof(Languages));
                OnPropertyChanged(nameof(LanguageButtonText));
            }
        };
    }

    public LocalizationService L { get; }

    public ObservableCollection<PrompterSubtitle> Subtitles { get; } = [];

    public RelayCommand CopyPhraseCommand { get; }

    public RelayCommand ClosePhraseCommand { get; }

    private bool _isAvailable = true;

    /// <summary>
    /// The plan has «Суфлёр» (the add-on, a trial or the owner's account; MainViewModel.Addons.cs). Without it the bar
    /// has no switch and no panel; the user's own switch setting is kept for when it comes back.
    /// </summary>
    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            if (_isAvailable == value)
            {
                return;
            }

            _isAvailable = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(ShowPanelContent));
            if (!value)
            {
                Reset();
            }
        }
    }

    /// <summary>The panel above the bar: the switch is on and the plan has the prompter.</summary>
    public bool IsShown => _isEnabled && _isAvailable;

    /// <summary>The «Суфлёр» switch; saved in Settings.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(ShowPanelContent));
            if (!value)
            {
                Reset();
            }

            _onEnabledChanged(value);
        }
    }

    public IReadOnlyList<PrompterLanguageOption> Languages
    {
        get
        {
            if (_languages.Count == 0)
            {
                var list = new List<PrompterLanguageOption> { new(PrompterLanguages.Auto, L["PrompterLanguageAuto"]) };
                list.AddRange(PrompterLanguages.All.Select(l => new PrompterLanguageOption(l.Code, l.Title)));
                _languages = list;
            }

            return _languages;
        }
    }

    public string LanguageCode
    {
        get => _languageCode;
        set
        {
            string code = PrompterLanguages.Normalize(value);
            if (_languageCode == code)
            {
                return;
            }

            _languageCode = code;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LanguageButtonText));
            _onLanguageChanged(code);
        }
    }

    /// <summary>«Язык собеседника: Авто ▾».</summary>
    public string LanguageButtonText => string.Format(L["PrompterLanguageButton"],
        Languages.FirstOrDefault(l => l.Code == _languageCode)?.Title ?? _languageCode);

    /// <summary>«Правый Ctrl» — the key held for a phrase, shown next to the hold button.</summary>
    public string HoldHint
    {
        get => _holdHint;
        set
        {
            if (_holdHint == value)
            {
                return;
            }

            _holdHint = value;
            OnPropertyChanged();
        }
    }

    public string PhraseText
    {
        get => _phraseText;
        private set
        {
            _phraseText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPhrase));
            OnPropertyChanged(nameof(ShowPanelContent));
            CopyPhraseCommand.RaiseCanExecuteChanged();
        }
    }

    public string PhraseOriginal
    {
        get => _phraseOriginal;
        private set
        {
            _phraseOriginal = value;
            OnPropertyChanged();
        }
    }

    /// <summary>«EN», «DE»: the language the phrase was translated into.</summary>
    public string PhraseBadge
    {
        get => _phraseBadge;
        private set
        {
            _phraseBadge = value;
            OnPropertyChanged();
        }
    }

    public bool HasPhrase => _phraseText.Length > 0;

    /// <summary>«Слушаю…», «Перевожу…» or a short notice.</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value)
            {
                return;
            }

            _statusText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatus));
            OnPropertyChanged(nameof(ShowPanelContent));
        }
    }

    public bool HasStatus => _statusText.Length > 0;

    public bool IsListening
    {
        get => _isListening;
        private set
        {
            if (_isListening == value)
            {
                return;
            }

            _isListening = value;
            OnPropertyChanged();
        }
    }

    public bool IsTranslating
    {
        get => _isTranslating;
        private set
        {
            if (_isTranslating == value)
            {
                return;
            }

            _isTranslating = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Without «Микрофон Replio»: «Выключите микрофон в звонке, пока говорите по-русски».</summary>
    public string HintText
    {
        get => _hintText;
        private set
        {
            if (_hintText == value)
            {
                return;
            }

            _hintText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHint));
            OnPropertyChanged(nameof(HasHintLink));
            OnPropertyChanged(nameof(ShowPanelContent));
        }
    }

    public bool HasHint => _hintText.Length > 0;

    private string _hintLinkText = string.Empty;

    /// <summary>«Настроить микрофон Replio» after the mute hint (Windows: opens the set-up); empty = no link.</summary>
    public string HintLinkText
    {
        get => _hintLinkText;
        set
        {
            if (_hintLinkText == value)
            {
                return;
            }

            _hintLinkText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHintLink));
        }
    }

    public bool HasHintLink => _hintLinkText.Length > 0 && HasHint;

    /// <summary>The link of the mute hint was pressed.</summary>
    public RelayCommand? HintLinkCommand { get; set; }

    // ---------- a quiet line above the bar (add-on hints, «Суфлёр отключён») ----------

    private string _noticeText = string.Empty;
    private string _noticeLinkText = string.Empty;
    private Action? _noticeLink;
    private Action? _noticeClosed;

    /// <summary>The line above the bar; it stays until its «×» or its link, and is shown whatever the switch is.</summary>
    public string BarNoticeText
    {
        get => _noticeText;
        private set
        {
            _noticeText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasBarNotice));
        }
    }

    public string BarNoticeLinkText
    {
        get => _noticeLinkText;
        private set
        {
            _noticeLinkText = value;
            OnPropertyChanged();
        }
    }

    public bool HasBarNotice => _noticeText.Length > 0;

    public RelayCommand BarNoticeLinkCommand => _barNoticeLinkCommand ??= new RelayCommand(() =>
    {
        Action? link = _noticeLink;
        ClearBarNotice();
        link?.Invoke();
    });

    public RelayCommand BarNoticeCloseCommand => _barNoticeCloseCommand ??= new RelayCommand(() =>
    {
        Action? closed = _noticeClosed;
        ClearBarNotice();
        closed?.Invoke();
    });

    private RelayCommand? _barNoticeLinkCommand;
    private RelayCommand? _barNoticeCloseCommand;

    /// <summary>Shows a line above the bar with a link («Подробнее», «Продлить») and «×».</summary>
    public void ShowBarNotice(string text, string linkText, Action? onLink, Action? onClose)
    {
        _noticeLink = onLink;
        _noticeClosed = onClose;
        BarNoticeLinkText = linkText;
        BarNoticeText = text;
    }

    public void ClearBarNotice()
    {
        _noticeLink = null;
        _noticeClosed = null;
        BarNoticeText = string.Empty;
        BarNoticeLinkText = string.Empty;
    }

    private string _recognizedText = string.Empty;

    /// <summary>The Russian Replio heard, shown while the translation is on its way (pieces arrive while the key is held).</summary>
    public string RecognizedText
    {
        get => _recognizedText;
        private set
        {
            if (_recognizedText == value)
            {
                return;
            }

            _recognizedText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRecognized));
        }
    }

    public bool HasRecognized => _recognizedText.Length > 0;

    public void ShowRecognized(string russian) => RecognizedText = (russian ?? string.Empty).Trim();

    /// <summary>Lines, a phrase or a status to show above the bar.</summary>
    public bool ShowPanelContent => IsShown && (Subtitles.Count > 0 || HasPhrase || HasStatus || HasHint);

    // ---------- input from the window ----------

    /// <summary>The «Держите и говорите» button went down / up.</summary>
    public void HoldButtonDown() => _onHold(PrompterInput.Press);

    public void HoldButtonUp() => _onHold(PrompterInput.Release);

    // ---------- updates from MainViewModel (UI thread) ----------

    public PrompterSubtitle AddSubtitle(string original)
    {
        var subtitle = new PrompterSubtitle(original);
        Subtitles.Add(subtitle);
        while (Subtitles.Count > MaxSubtitles)
        {
            Subtitles.RemoveAt(0);
        }

        return subtitle;
    }

    public void SetListening(string hint)
    {
        _noticeTimer.Stop();
        RecognizedText = string.Empty;
        IsTranslating = false;
        IsListening = true;
        HintText = hint;
        StatusText = L["PrompterListening"];
    }

    /// <summary>
    /// A real phrase was taken: the previous translation goes away now (not on the press itself, so a Ctrl+C or a short tap
    /// does not wipe the text the user is reading).
    /// </summary>
    public void SetTranslating()
    {
        _noticeTimer.Stop();
        ClearPhrase();
        IsListening = false;
        HintText = string.Empty;
        IsTranslating = true;
        StatusText = L["PrompterTranslating"];
    }

    /// <summary>The translation to read out stays until the next phrase or until it is closed.</summary>
    public void ShowPhrase(string translation, string russian, string languageCode)
    {
        RecognizedText = string.Empty;
        IsListening = false;
        IsTranslating = false;
        HintText = string.Empty;
        StatusText = string.Empty;
        PhraseOriginal = russian;
        PhraseBadge = PrompterLanguages.Badge(languageCode);
        PhraseText = translation;
    }

    /// <summary>A short message in the status line that goes away by itself.</summary>
    /// <param name="sticky">An error stays until the next press, so it can be read; other notices go after 3 s.</param>
    public void ShowNotice(string text, bool sticky = false)
    {
        RecognizedText = string.Empty;
        IsListening = false;
        IsTranslating = false;
        HintText = string.Empty;
        StatusText = text;
        _noticeTimer.Stop();
        if (!sticky)
        {
            _noticeTimer.Start();
        }
    }

    public void ClearStatus()
    {
        RecognizedText = string.Empty;
        IsListening = false;
        IsTranslating = false;
        HintText = string.Empty;
        StatusText = string.Empty;
    }

    public void ClearPhrase()
    {
        PhraseText = string.Empty;
        PhraseOriginal = string.Empty;
        PhraseBadge = string.Empty;
    }

    /// <summary>A new recording starts with an empty panel.</summary>
    public void Reset()
    {
        _noticeTimer.Stop();
        Subtitles.Clear();
        ClearPhrase();
        ClearStatus();
    }
}
