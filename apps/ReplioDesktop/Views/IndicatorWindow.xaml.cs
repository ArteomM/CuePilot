using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = global::System.Windows.Forms;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace ReplioDesktop.Views;

public partial class IndicatorWindow : Window
{
    private readonly LocalizationService _localizer;
    private bool _overlayHidden;
    private bool _captureRunning;
    private readonly DispatcherTimer _snapshotResetTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private readonly DispatcherTimer _markResetTimer = new() { Interval = TimeSpan.FromSeconds(1.6) };
    // ⭐ or 📷 answered on its own button (the extras are open): the same news is not repeated in place of «Открыть чат».
    private DateTime _buttonAnsweredAt = DateTime.MinValue;

    private static readonly Brush SavedBackground = Frozen("#14302A");
    private static readonly Brush SavedBorder = Frozen("#245446");
    private static readonly Brush SavedText = Frozen("#5EF0C1");
    private static readonly Brush FailedBackground = Frozen("#3A2230");
    private static readonly Brush FailedBorder = Frozen("#7B4C5F");
    private static readonly Brush FailedText = Frozen("#FFD9E0");

    /// <summary>
    /// Whether the «Что спросить» overlay is on screen now. The button follows the real overlay, not its own last
    /// click: otherwise it got out of step and needed a second press.
    /// </summary>
    public Func<bool>? OverlayShown { get; set; }

    public event Action? HideRequested;
    public event Action? AskRequested;
    public event Action? ToggleCaptureRequested;
    public event Action? SnapshotRequested;
    /// <summary>⭐ «Важно»: mark the moment for the summary.</summary>
    public event Action? MarkRequested;
    public event Action? OpenMainRequested;

    public IndicatorWindow(LocalizationService localizer)
    {
        _localizer = localizer;
        InitializeComponent();
        // Hints over another app's window: the built-in tooltips only work in the active window.
        ReplioDesktop.Views.Controls.FloatingHints.Attach(this);
        _localizer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "Item[]")
            {
                RefreshOverlayToggleLabel();
            }
        };
        _snapshotResetTimer.Tick += (_, _) => ResetSnapshotButton();
        _markResetTimer.Tick += (_, _) =>
        {
            _markResetTimer.Stop();
            MarkButton.Content = "⭐";
            MarkButton.ClearValue(BackgroundProperty);
            MarkButton.ClearValue(BorderBrushProperty);
            MarkButton.ClearValue(ForegroundProperty);
        };
        _noticeTimer.Tick += (_, _) => EndNotice();
        SetOverlayHidden(true);
        SetCaptureState(false);
        // The bar keeps the place the user gave it: the prompter panel and longer labels grow the window, never move the bar.
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ApplyAnchor();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ApplyAnchor();
            }
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsVisible)
            {
                ApplyAnchor();
            }
        }));
        _keepOnScreenTimer.Tick += (_, _) => KeepOnScreen();
    }

    // ---------- where the bar is ----------

    private double? _anchorLeft;
    private double? _anchorBottom;
    private bool _dragging;
    private readonly DispatcherTimer _keepOnScreenTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    /// <summary>The user moved the bar (dragged it, or Ctrl+arrows): its (left, bottom) to keep for the next launch.</summary>
    public event Action<double, double>? PlacementChanged;

    /// <summary>Set before the app really quits; until then Alt+F4 on the bar does not close it.</summary>
    public bool AllowClose { get; set; }

    /// <summary>A place was given (saved, default or dragged).</summary>
    public bool IsPlaced => _anchorLeft.HasValue;

    /// <summary>
    /// Puts the bar's bottom-left corner at (<paramref name="left"/>, <paramref name="bottom"/>), moved into the visible
    /// area of the nearest monitor (a monitor that is gone, a smaller screen, the taskbar).
    /// </summary>
    public void PlaceAt(double left, double bottom)
    {
        Rect area = WorkAreaAt(new Point(left + 24, bottom - 24));
        (double width, double height) = BarSize();
        _anchorLeft = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - width));
        _anchorBottom = Math.Clamp(bottom, Math.Min(area.Bottom, area.Top + height), area.Bottom);
        ApplyAnchor();
    }

    /// <summary>Ctrl+arrows: moves the bar and keeps the new place.</summary>
    public void MoveBy(double dx, double dy)
    {
        if (!_anchorLeft.HasValue || !_anchorBottom.HasValue)
        {
            RememberCurrentPlace();
        }

        PlaceAt(_anchorLeft!.Value + dx, _anchorBottom!.Value + dy);
        PlacementChanged?.Invoke(_anchorLeft!.Value, _anchorBottom!.Value);
    }

    private void RememberCurrentPlace()
    {
        _anchorLeft = Left;
        _anchorBottom = Top + (ActualHeight > 0 ? ActualHeight : BarSize().Height);
    }

    /// <summary>The window around the anchored bar: the prompter panel goes up from the bar, and up to the screen edge only.</summary>
    private void ApplyAnchor()
    {
        // Timers still tick inside the system move loop: the bar must not be pulled back from under the pointer.
        if (_dragging || !_anchorLeft.HasValue || !_anchorBottom.HasValue)
        {
            return;
        }

        double width = ActualWidth > 0 ? ActualWidth : BarSize().Width;
        double height = ActualHeight > 0 ? ActualHeight : BarSize().Height;
        Rect area = WorkAreaAt(new Point(_anchorLeft.Value + 24, _anchorBottom.Value - 24));
        double left = Math.Clamp(_anchorLeft.Value, area.Left, Math.Max(area.Left, area.Right - width));
        double top = Math.Clamp(_anchorBottom.Value - height, area.Top, Math.Max(area.Top, area.Bottom - height));
        if (double.IsNaN(Left) || Math.Abs(Left - left) > 0.5)
        {
            Left = left;
        }

        if (double.IsNaN(Top) || Math.Abs(Top - top) > 0.5)
        {
            Top = top;
        }
    }

    /// <summary>The bar itself (without the prompter panel above it), with its margin.</summary>
    private (double Width, double Height) BarSize()
    {
        double width = Bar.ActualWidth > 0 ? Bar.ActualWidth + Bar.Margin.Left + Bar.Margin.Right : 268;
        double height = Bar.ActualHeight > 0 ? Bar.ActualHeight + Bar.Margin.Top + Bar.Margin.Bottom : 54;
        return (width, height);
    }

    /// <summary>The work area (screen without the taskbar) of the monitor at or nearest to the point, in WPF units.</summary>
    private Rect WorkAreaAt(Point point)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0)
        {
            scale = 1;
        }

        Forms.Screen screen = Forms.Screen.FromPoint(new System.Drawing.Point((int)(point.X * scale), (int)(point.Y * scale)));
        System.Drawing.Rectangle work = screen.WorkingArea;
        return new Rect(work.Left / scale, work.Top / scale, work.Width / scale, work.Height / scale);
    }

    /// <summary>
    /// During a recording the bar is the way back to Replio and to its stop button, so it must not get lost: folded by
    /// Win+D/Win+M, dropped from the top by a full-screen app, or left on a monitor that was unplugged. Checked every
    /// 3 s; nothing is done while it is fine.
    /// </summary>
    private void KeepOnScreen()
    {
        if (!IsVisible)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && (GetWindowLongPtr(handle, GwlExStyle).ToInt64() & WsExTopmost) == 0)
        {
            Topmost = false;
            Topmost = true;
        }

        ApplyAnchor();
    }

    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    /// <summary>Alt+F4 on the bar: during a recording it stays (its stop button is needed); otherwise it is only hidden.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            if (!_captureRunning)
            {
                Hide();
            }

            return;
        }

        base.OnClosing(e);
    }

    /// <summary>A thin line along the bottom while the plan's remainder is 20 % or less: how much is left, in its colour.</summary>
    public void SetLimit(bool show, int percent, string color, string tooltip)
    {
        LimitLine.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            return;
        }

        int left = Math.Clamp(percent, 0, 100);
        LimitLine.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Star);
        LimitLine.ColumnDefinitions[1].Width = new GridLength(100 - left, GridUnitType.Star);
        LimitFill.Background = Frozen(color);
        LimitLine.ToolTip = tooltip;
    }

    /// <summary>The 📷 button answers at once: ⋯ while the screen is taken, ✓ and the number when saved, ✕ when not.</summary>
    public void SetSnapshotStage(SnapshotStage stage, int number)
    {
        _snapshotResetTimer.Stop();
        switch (stage)
        {
            case SnapshotStage.Busy:
                CaptureButton.Content = "⋯";
                CaptureButton.Opacity = 0.7;
                return;
            case SnapshotStage.Saved:
                Paint(number > 0 ? "✓ " + number : "✓", SavedBackground, SavedBorder, SavedText);
                break;
            default:
                Paint("✕", FailedBackground, FailedBorder, FailedText);
                break;
        }

        if (!ExtrasOpen)
        {
            // 📷 is folded away (the snapshot key was pressed): the answer goes in place of «Открыть чат» for a moment.
            ShowNotice(_localizer[stage == SnapshotStage.Saved ? "IndicatorSnapshotSavedNotice" : "IndicatorSnapshotFailedNotice"]);
        }
        else if (stage == SnapshotStage.Saved)
        {
            // «✓ N» on 📷 says it all: «Снимок N сохранён» that follows for the hidden chat window is not put on the bar.
            _buttonAnsweredAt = DateTime.UtcNow;
        }

        _snapshotResetTimer.Start();
    }

    /// <summary>
    /// A short message in place of «Открыть чат» for a few seconds: the overlay with its notices is hidden. The button keeps
    /// its width (Arteom 2026-12-04: «📷 Снимок 3 сохранён» widened it, the bar jerked and a quick second press on 📷 hit
    /// ⭐ instead): the text takes two small lines, cut with «…», and the whole of it is in the hint.
    /// </summary>
    public void ShowNotice(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || DateTime.UtcNow - _buttonAnsweredAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        if (!_noticeTimer.IsEnabled && HideAskButton.ActualWidth > 0)
        {
            HideAskButton.Width = HideAskButton.ActualWidth;
        }

        _noticeTimer.Stop();
        HideAskButton.Padding = NoticePadding;
        HideAskButton.Content = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            LineHeight = 14,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 28,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };
        HideAskButton.ToolTip = text;
        _noticeTimer.Start();
    }

    private static readonly Thickness NoticePadding = new(6, 1, 6, 1);

    /// <summary>The notice is over: «Открыть чат» or «Скрыть» again, at the same width as before.</summary>
    private void EndNotice()
    {
        _noticeTimer.Stop();
        HideAskButton.ClearValue(WidthProperty);
        HideAskButton.ClearValue(PaddingProperty);
        RefreshOverlayToggleLabel();
    }

    public void SetOverlayHidden(bool hidden)
    {
        _overlayHidden = hidden;
        RefreshOverlayToggleLabel();
    }

    public void SetCaptureState(bool isRunning)
    {
        _captureRunning = isRunning;
        if (isRunning)
        {
            _keepOnScreenTimer.Start();
        }
        else
        {
            _keepOnScreenTimer.Stop();
        }

        HomeLogo.IsAnimating = isRunning;
        StopButton.Content = CaptureGlyph(isRunning);
        if (!isRunning)
        {
            HomeLogo.Level = -1;
        }
        StopButton.ToolTip = isRunning ? _localizer["IndicatorStopHint"] : _localizer["IndicatorStartHint"];
    }

    private void RefreshOverlayToggleLabel()
    {
        if (_noticeTimer.IsEnabled)
        {
            return;
        }

        HideAskButton.Content = _overlayHidden ? _localizer["IndicatorAsk"] : _localizer["IndicatorHide"];
        HideAskButton.ToolTip = _overlayHidden ? _localizer["TipIndicatorAsk"] : _localizer["TipIndicatorHide"];
        MoreButton.ToolTip = _localizer[ExtrasOpen ? "TipIndicatorLess" : "TipIndicatorMore"];
        HomeButton.ToolTip = _localizer["IndicatorHomeHint"] + (_speechOnComputer ? Environment.NewLine + _localizer["IndicatorSpeechOnComputer"] : string.Empty);
        DevicesButton.ToolTip = _devicesTip ?? _localizer["TipIndicatorDevices"];
        CaptureButton.ToolTip = _localizer["IndicatorSnapshotHint"];
        MarkButton.ToolTip = _localizer["IndicatorMarkHint"];
        StopButton.ToolTip = _captureRunning ? _localizer["IndicatorStopHint"] : _localizer["IndicatorStartHint"];
    }

    private void HideAskButton_OnClick(object sender, RoutedEventArgs e)
    {
        EndNotice();
        if (OverlayShown != null)
        {
            _overlayHidden = !OverlayShown();
        }

        if (_overlayHidden)
        {
            AskRequested?.Invoke();
            SetOverlayHidden(false);
            return;
        }

        HideRequested?.Invoke();
        SetOverlayHidden(true);
    }

    private void StopButton_OnClick(object sender, RoutedEventArgs e)
    {
        ToggleCaptureRequested?.Invoke();
        SetCaptureState(!_captureRunning);
    }

    private bool ExtrasOpen => ExtrasPanel.Visibility == Visibility.Visible;

    /// <summary>«›» opens ⭐, 📷 and the microphone next to the bar, «‹» folds them again (Arteom 2026-11-30: the bar was too wide).</summary>
    private void MoreButton_OnClick(object sender, RoutedEventArgs e)
    {
        ExtrasPanel.Visibility = ExtrasOpen ? Visibility.Collapsed : Visibility.Visible;
        MoreButton.Content = ExtrasOpen ? "‹" : "›";
        MoreButton.ToolTip = _localizer[ExtrasOpen ? "TipIndicatorLess" : "TipIndicatorMore"];
    }

    private void CaptureButton_OnClick(object sender, RoutedEventArgs e)
    {
        SnapshotRequested?.Invoke();
    }

    private void MarkButton_OnClick(object sender, RoutedEventArgs e)
    {
        MarkRequested?.Invoke();
    }

    /// <summary>The ⭐ answers a mark (by the button or the key) with «✓ N» for a moment.</summary>
    public void ShowMarkAdded(int number)
    {
        if (number <= 0)
        {
            return;
        }

        if (!ExtrasOpen)
        {
            // ⭐ is folded away (the key Ctrl+Shift+B marks too): the answer goes in place of «Открыть чат» for a moment.
            ShowNotice(string.Format(_localizer["IndicatorMarkNotice"], number));
        }
        else
        {
            _buttonAnsweredAt = DateTime.UtcNow;
        }

        _markResetTimer.Stop();
        MarkButton.Content = "✓ " + number;
        MarkButton.Background = SavedBackground;
        MarkButton.BorderBrush = SavedBorder;
        MarkButton.Foreground = SavedText;
        _markResetTimer.Start();
    }

    private void Paint(string content, Brush background, Brush border, Brush text)
    {
        CaptureButton.Opacity = 1;
        CaptureButton.Content = content;
        CaptureButton.Background = background;
        CaptureButton.BorderBrush = border;
        CaptureButton.Foreground = text;
    }

    private void ResetSnapshotButton()
    {
        _snapshotResetTimer.Stop();
        CaptureButton.Opacity = 1;
        CaptureButton.Content = "📷";
        CaptureButton.ClearValue(BackgroundProperty);
        CaptureButton.ClearValue(BorderBrushProperty);
        CaptureButton.ClearValue(ForegroundProperty);
    }

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private void HomeButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenMainRequested?.Invoke();
    }

    private void Window_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        double left = Left, top = Top;
        _dragging = true;
        try
        {
            DragMove();
        }
        finally
        {
            _dragging = false;
        }

        if (Math.Abs(Left - left) < 1 && Math.Abs(Top - top) < 1)
        {
            return;
        }

        // Dropped: this is the bar's place from now on (back inside the screen if it was dropped partly outside).
        PlaceAt(Left, Top + ActualHeight);
        PlacementChanged?.Invoke(_anchorLeft!.Value, _anchorBottom!.Value);
    }

    private static readonly Brush GlyphBrush = MakeGlyphBrush();

    private static Brush MakeGlyphBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xE9, 0xEE, 0xF5));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Stop (a rounded square) and start (a triangle) are drawn, not typed: a ■ character comes out a different
    /// size in every font, and on macOS it was tiny. The same shapes are used on both systems.
    /// </summary>
    private static UIElement CaptureGlyph(bool isRunning) => isRunning
        ? new System.Windows.Shapes.Rectangle { Width = 11, Height = 11, RadiusX = 2.5, RadiusY = 2.5, Fill = GlyphBrush }
        : new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L10,6 L0,12 Z"), Fill = GlyphBrush, Margin = new Thickness(2, 0, 0, 0) };

    /// <summary>The lists for the device menu: (microphones, output devices), each with the chosen one marked.</summary>
    public Func<Task<(IReadOnlyList<AudioDeviceOption> Mics, IReadOnlyList<AudioDeviceOption> Outputs, string MicId, string OutputId)>>? DevicesProvider { get; set; }

    /// <summary>A device was picked in the menu: (is microphone, option).</summary>
    public event Action<bool, AudioDeviceOption>? DeviceChosen;

    /// <summary>Live sound level while recording (0–1): the Replio mark moves like an equalizer; below zero it is still.</summary>
    public void SetLevel(double level) => HomeLogo.Level = level;

    private PrompterViewModel? _prompter;
    private bool _holdingButton;

    /// <summary>
    /// «Суфлёр»: the switch on the bar and the panel above it bind to the shared PrompterViewModel. The panel grows and
    /// shrinks with its lines; the bar keeps its place, so the window grows upwards from it (see ApplyAnchor).
    /// </summary>
    public void AttachPrompter(PrompterViewModel prompter)
    {
        _prompter = prompter;
        DataContext = prompter;
    }

    private void PrompterLanguageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_prompter == null)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = PrompterLanguageButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = _localizer["PrompterLanguageTitle"], IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (PrompterLanguageOption option in _prompter.Languages)
        {
            var item = new MenuItem { Header = option.Title, IsCheckable = true, IsChecked = option.Code == _prompter.LanguageCode };
            item.Click += (_, _) => _prompter.LanguageCode = option.Code;
            menu.Items.Add(item);
        }

        PrompterLanguageButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>«Держите и говорите»: held with the mouse like the key; the window must not start dragging.</summary>
    private void PrompterHoldButton_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_prompter == null || _holdingButton)
        {
            return;
        }

        _holdingButton = true;
        PrompterHoldButton.CaptureMouse();
        PrompterHoldButton.Background = HoldBackground;
        PrompterHoldButton.BorderBrush = HoldBorder;
        _prompter.HoldButtonDown();
    }

    private void PrompterHoldButton_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        EndButtonHold();
    }

    private void PrompterHoldButton_OnLostMouseCapture(object sender, MouseEventArgs e) => EndButtonHold();

    private void EndButtonHold()
    {
        if (!_holdingButton)
        {
            return;
        }

        _holdingButton = false;
        PrompterHoldButton.ClearValue(BackgroundProperty);
        PrompterHoldButton.ClearValue(BorderBrushProperty);
        if (PrompterHoldButton.IsMouseCaptured)
        {
            PrompterHoldButton.ReleaseMouseCapture();
        }

        _prompter?.HoldButtonUp();
    }

    private static readonly Brush HoldBackground = Frozen("#243A33");
    private static readonly Brush HoldBorder = Frozen("#5EF0C1");

    private async void DevicesButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (DevicesProvider == null)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = DevicesButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        menu.Items.Add(new MenuItem { Header = _localizer["AudioDevicesLoading"], IsEnabled = false });
        DevicesButton.ContextMenu = menu;
        menu.IsOpen = true;
        (IReadOnlyList<AudioDeviceOption> mics, IReadOnlyList<AudioDeviceOption> outputs, string micId, string outputId) = await DevicesProvider();
        menu.Items.Clear();
        AddSection(menu, _localizer["AudioDeviceMic"], mics, micId, true);
        if (outputs.Count > 0)
        {
            menu.Items.Add(new Separator());
            AddSection(menu, _localizer["AudioDeviceOutput"], outputs, outputId, false);
        }
    }

    private void AddSection(ContextMenu menu, string title, IReadOnlyList<AudioDeviceOption> options, string chosenId, bool microphone)
    {
        menu.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (AudioDeviceOption option in options)
        {
            var item = new MenuItem { Header = DeviceRow(option.Name, option.Id == chosenId) };
            item.Click += (_, _) => DeviceChosen?.Invoke(microphone, option);
            menu.Items.Add(item);
        }
    }

    private static readonly Brush CheckBrush = Frozen("#5EF0C1");
    private static readonly Brush ChosenRowBrush = Frozen("#14302A");

    /// <summary>
    /// A device row: a mint check in a column of its own (the same width on every row, so names do not jump) and a soft
    /// background on the chosen device. The menu's template shows only the header, so the mark is drawn here.
    /// </summary>
    private static UIElement DeviceRow(string name, bool chosen)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var check = new TextBlock { Text = chosen ? "✓" : string.Empty, Foreground = CheckBrush, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = name, FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        row.Children.Add(check);
        row.Children.Add(text);
        return new Border
        {
            Child = row,
            Background = chosen ? ChosenRowBrush : Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(-8, -4, -8, -4),
            Padding = new Thickness(8, 4, 8, 4)
        };
    }

    /// <summary>The microphone button's hint says which microphone and which output device are in use right now.</summary>
    public void SetActiveDevices(string mic, string output)
    {
        string tip = _localizer["TipIndicatorDevices"];
        if (mic.Length > 0)
        {
            tip += Environment.NewLine + string.Format(_localizer["IndicatorMicNow"], mic);
        }

        if (output.Length > 0)
        {
            tip += Environment.NewLine + string.Format(_localizer["IndicatorOutputNow"], output);
        }

        _devicesTip = tip;
        DevicesButton.ToolTip = tip;
    }

    private string? _devicesTip;
    private bool _speechOnComputer;

    /// <summary>«Локально»: the Replio mark's hint adds «Речь распознаётся на этом компьютере».</summary>
    public void SetSpeechOnComputer(bool onComputer)
    {
        _speechOnComputer = onComputer;
        RefreshOverlayToggleLabel();
    }
}
