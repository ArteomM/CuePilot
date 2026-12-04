using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace Replio.Avalonia.Views;

public partial class IndicatorWindow : Window
{
    private readonly LocalizationService _localizer = null!;
    private bool _overlayHidden;
    private bool _captureRunning;
    private readonly DispatcherTimer _snapshotResetTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private readonly DispatcherTimer _markResetTimer = new() { Interval = TimeSpan.FromSeconds(1.6) };
    // ⭐ or 📷 answered on its own button (the extras are open): the same news is not repeated in place of «Открыть чат».
    private DateTime _buttonAnsweredAt = DateTime.MinValue;

    private static readonly IBrush SavedBackground = Brush.Parse("#14302A");
    private static readonly IBrush SavedBorder = Brush.Parse("#245446");
    private static readonly IBrush SavedText = Brush.Parse("#5EF0C1");
    private static readonly IBrush FailedBackground = Brush.Parse("#3A2230");
    private static readonly IBrush FailedBorder = Brush.Parse("#7B4C5F");
    private static readonly IBrush FailedText = Brush.Parse("#FFD9E0");

    /// <summary>
    /// Whether the «Что спросить» overlay is on screen now. The button follows the real overlay, not its own last
    /// click: otherwise it got out of step and needed a second press.
    /// </summary>
    public Func<bool>? OverlayShown { get; set; }

    public event Action? HideRequested;
    public event Action? AskRequested;
    /// <summary>«Что сказать» on the bar: the answer now, without opening the window first.</summary>
    public event Action? ToggleCaptureRequested;
    public event Action? SnapshotRequested;
    /// <summary>⭐ «Важно»: mark the moment for the summary.</summary>
    public event Action? MarkRequested;
    public event Action? OpenMainRequested;

    public IndicatorWindow()
    {
        InitializeComponent();
    }

    // ---------- where the bar is (window units, like the rest of this app's placement code) ----------

    private Point? _anchor;
    private readonly DispatcherTimer _moveSettleTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _keepOnScreenTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    /// <summary>The user moved the bar (dragged it, or the move keys): its (left, bottom) to keep for the next launch.</summary>
    public event Action<double, double>? PlacementChanged;

    /// <summary>Set before the app really quits; until then closing the bar is refused (hidden when no recording runs).</summary>
    public bool AllowClose { get; set; }

    /// <summary>A place was given (saved, default or dragged).</summary>
    public bool IsPlaced => _anchor.HasValue;

    /// <summary>
    /// Puts the bar's bottom-left corner at (<paramref name="left"/>, <paramref name="bottom"/>), moved into the visible
    /// area of the nearest screen (a screen that is gone, a smaller screen, the Dock and the menu bar).
    /// </summary>
    public void PlaceAt(double left, double bottom)
    {
        (Rect area, _) = WorkAreaAt(new Point(left + 24, bottom - 24));
        _anchor = new Point(
            Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(bottom, Math.Min(area.Bottom, area.Top + Height), area.Bottom));
        ApplyAnchor();
    }

    /// <summary>The move keys: moves the bar and keeps the new place.</summary>
    public void MoveBy(double dx, double dy)
    {
        Point at = _anchor ?? CurrentPlace();
        PlaceAt(at.X + dx, at.Y + dy);
        PlacementChanged?.Invoke(_anchor!.Value.X, _anchor!.Value.Y);
    }

    /// <summary>Bottom-left corner of the window now, in window units.</summary>
    private Point CurrentPlace()
    {
        double scale = Screens.ScreenFromWindow(this)?.Scaling ?? Screens.Primary?.Scaling ?? 1;
        return new Point(Position.X / scale, Position.Y / scale + Height);
    }

    /// <summary>Where the window should be for the anchored bar, in screen pixels.</summary>
    private PixelPoint? AnchoredPosition()
    {
        if (_anchor is not { } anchor)
        {
            return null;
        }

        (Rect area, double scale) = WorkAreaAt(new Point(anchor.X + 24, anchor.Y - 24));
        double left = Math.Clamp(anchor.X, area.Left, Math.Max(area.Left, area.Right - Width));
        double top = Math.Clamp(anchor.Y - Height, area.Top, Math.Max(area.Top, area.Bottom - Height));
        return new PixelPoint((int)Math.Round(left * scale), (int)Math.Round(top * scale));
    }

    private void ApplyAnchor()
    {
        if (AnchoredPosition() is { } target && target != Position)
        {
            Position = target;
        }
    }

    /// <summary>The bar stood still after a move: a move by the user is its new place (back inside the screen if needed).</summary>
    private void OnMoveSettled()
    {
        if (!IsVisible || AnchoredPosition() is not { } expected)
        {
            return;
        }

        if (Math.Abs(Position.X - expected.X) <= 2 && Math.Abs(Position.Y - expected.Y) <= 2)
        {
            return;
        }

        Point at = CurrentPlace();
        PlaceAt(at.X, at.Y);
        PlacementChanged?.Invoke(_anchor!.Value.X, _anchor!.Value.Y);
    }

    /// <summary>The work area (without the Dock and the menu bar) of the screen at or nearest to the point, and its scaling.</summary>
    private (Rect Area, double Scale) WorkAreaAt(Point point)
    {
        (Rect Area, double Scale)? best = null;
        double bestDistance = double.MaxValue;
        foreach (Screen screen in Screens.All)
        {
            double scale = screen.Scaling > 0 ? screen.Scaling : 1;
            PixelRect work = screen.WorkingArea;
            var area = new Rect(work.X / scale, work.Y / scale, work.Width / scale, work.Height / scale);
            double dx = Math.Max(0, Math.Max(area.Left - point.X, point.X - area.Right));
            double dy = Math.Max(0, Math.Max(area.Top - point.Y, point.Y - area.Bottom));
            double distance = dx * dx + dy * dy;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = (area, scale);
            }
        }

        return best ?? (new Rect(0, 0, 1440, 900), 1);
    }

    /// <summary>
    /// During a recording the bar is the way back to Replio and to its stop button, so it must not get lost (folded, or
    /// left on a screen that was unplugged). Checked every 3 s; nothing is done while it is fine.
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

        // Moved a moment ago (maybe still being dragged): the place is taken when it settles, not pulled back now.
        if (!_moveSettleTimer.IsEnabled)
        {
            ApplyAnchor();
        }
    }

    /// <summary>Shown again (a new recording): a screen may have gone meanwhile.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
        {
            ApplyAnchor();
        }
    }

    /// <summary>Closing the bar by hand: during a recording it stays (its stop button is needed); otherwise it is only hidden.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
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
        LimitLine.IsVisible = show;
        if (!show)
        {
            return;
        }

        int left = Math.Clamp(percent, 0, 100);
        LimitLine.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Star);
        LimitLine.ColumnDefinitions[1].Width = new GridLength(100 - left, GridUnitType.Star);
        LimitFill.Background = Brush.Parse(color);
        ToolTip.SetTip(LimitLine, tooltip);
    }

    public IndicatorWindow(LocalizationService localizer)
        : this()
    {
        _localizer = localizer;
        _localizer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "Item[]")
            {
                RefreshOverlayToggleLabel();
            }
        };
        HideAskButton.Click += (_, _) => HideAskButton_OnClick();
        MoreButton.Click += (_, _) => ToggleExtras();
        StopButton.Click += (_, _) =>
        {
            ToggleCaptureRequested?.Invoke();
            SetCaptureState(!_captureRunning);
        };
        CaptureButton.Click += (_, _) => SnapshotRequested?.Invoke();
        MarkButton.Click += (_, _) => MarkRequested?.Invoke();
        _markResetTimer.Tick += (_, _) =>
        {
            _markResetTimer.Stop();
            MarkButton.Content = "⭐";
            MarkButton.ClearValue(BackgroundProperty);
            MarkButton.ClearValue(BorderBrushProperty);
            MarkButton.ClearValue(ForegroundProperty);
        };
        DevicesButton.Click += async (_, _) => await ShowDevicesMenuAsync();
        HomeButton.Click += (_, _) => OpenMainRequested?.Invoke();
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        };
        // The system drag gives no «dropped» event on macOS: the place is taken once the bar has stood still for a moment.
        PositionChanged += (_, _) =>
        {
            _moveSettleTimer.Stop();
            _moveSettleTimer.Start();
        };
        _moveSettleTimer.Tick += (_, _) =>
        {
            _moveSettleTimer.Stop();
            OnMoveSettled();
        };
        Screens.Changed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
            {
                ApplyAnchor();
            }
        });
        _keepOnScreenTimer.Tick += (_, _) => KeepOnScreen();
        _snapshotResetTimer.Tick += (_, _) => ResetSnapshotButton();
        _noticeTimer.Tick += (_, _) => EndNotice();
        SetOverlayHidden(true);
        SetCaptureState(false);
    }

    // The window's width for the narrow bar and with ⭐, 📷 and the microphone open (the bar's own widths plus margins).
    private const double CollapsedWidth = 274;
    private const double ExpandedWidth = 414;

    private bool ExtrasOpen => ExtrasPanel.IsVisible;

    /// <summary>«›» opens ⭐, 📷 and the microphone next to the bar, «‹» folds them again (as on Windows).</summary>
    private void ToggleExtras()
    {
        ExtrasPanel.IsVisible = !ExtrasPanel.IsVisible;
        MoreButton.Content = ExtrasOpen ? "‹" : "›";
        ToolTip.SetTip(MoreButton, _localizer[ExtrasOpen ? "TipIndicatorLess" : "TipIndicatorMore"]);
        Width = ExtrasOpen ? ExpandedWidth : CollapsedWidth;
        ApplyAnchor();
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
    /// A short message in place of «Открыть чат» for a few seconds: the overlay with its notices is hidden. As on Windows
    /// (Arteom 2026-12-04) nothing on the bar moves: the text takes two small lines, cut with «…», and the whole of it is
    /// in the hint.
    /// </summary>
    public void ShowNotice(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || DateTime.UtcNow - _buttonAnsweredAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _noticeTimer.Stop();
        HideAskButton.Padding = NoticePadding;
        HideAskButton.Content = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            LineHeight = 14,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };
        ToolTip.SetTip(HideAskButton, text);
        _noticeTimer.Start();
    }

    private static readonly Thickness NoticePadding = new(6, 1, 6, 1);

    /// <summary>The notice is over: «Открыть чат» or «Скрыть» again.</summary>
    private void EndNotice()
    {
        _noticeTimer.Stop();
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
        if (!isRunning)
        {
            HomeLogo.Level = -1;
        }
        StopButton.Content = CaptureGlyph(isRunning);
        ToolTip.SetTip(StopButton, isRunning ? _localizer["IndicatorStopHint"] : _localizer["IndicatorStartHint"]);
    }

    private void RefreshOverlayToggleLabel()
    {
        if (_noticeTimer.IsEnabled)
        {
            return;
        }

        HideAskButton.Content = _overlayHidden ? _localizer["IndicatorAsk"] : _localizer["IndicatorHide"];
        ToolTip.SetTip(HideAskButton, _overlayHidden ? _localizer["TipIndicatorAsk"] : _localizer["TipIndicatorHide"]);
        ToolTip.SetTip(MoreButton, _localizer[ExtrasOpen ? "TipIndicatorLess" : "TipIndicatorMore"]);
        ToolTip.SetTip(HomeButton, _localizer["IndicatorHomeHint"] + (_speechOnComputer ? Environment.NewLine + _localizer["IndicatorSpeechOnComputer"] : string.Empty));
        ToolTip.SetTip(DevicesButton, _devicesTip ?? _localizer["TipIndicatorDevices"]);
        ToolTip.SetTip(CaptureButton, _localizer["IndicatorSnapshotHint"]);
        ToolTip.SetTip(MarkButton, _localizer["IndicatorMarkHint"]);
        ToolTip.SetTip(StopButton, _captureRunning ? _localizer["IndicatorStopHint"] : _localizer["IndicatorStartHint"]);
    }

    private void HideAskButton_OnClick()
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

    /// <summary>The ⭐ answers a mark (by the button or the key) with «✓ N» for a moment.</summary>
    public void ShowMarkAdded(int number)
    {
        if (number <= 0)
        {
            return;
        }

        if (!ExtrasOpen)
        {
            // ⭐ is folded away (the mark key was pressed): the answer goes in place of «Открыть чат» for a moment.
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

    private void Paint(string content, IBrush background, IBrush border, IBrush text)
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

    private static readonly IBrush GlyphBrush = Brush.Parse("#E9EEF5");

    /// <summary>
    /// Stop (a rounded square) and start (a triangle) are drawn, not typed: a ■ character comes out a different
    /// size in every font, and on macOS it was tiny. The same shapes are used on both systems.
    /// </summary>
    private static Control CaptureGlyph(bool isRunning) => isRunning
        ? new global::Avalonia.Controls.Shapes.Rectangle { Width = 11, Height = 11, RadiusX = 2.5, RadiusY = 2.5, Fill = GlyphBrush }
        : new global::Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M0,0 L10,6 L0,12 Z"), Fill = GlyphBrush, Margin = new global::Avalonia.Thickness(2, 0, 0, 0) };

    /// <summary>The lists for the device menu: (microphones, output devices), each with the chosen one marked.</summary>
    public Func<Task<(IReadOnlyList<AudioDeviceOption> Mics, IReadOnlyList<AudioDeviceOption> Outputs, string MicId, string OutputId)>>? DevicesProvider { get; set; }

    /// <summary>A device was picked in the menu: (is microphone, option).</summary>
    public event Action<bool, AudioDeviceOption>? DeviceChosen;

    /// <summary>Live sound level while recording (0–1): the Replio mark moves like an equalizer; below zero it is still.</summary>
    public void SetLevel(double level) => HomeLogo.Level = level;

    private bool _speechOnComputer;

    /// <summary>«Локально»: the Replio mark's hint adds «Речь распознаётся на этом компьютере».</summary>
    public void SetSpeechOnComputer(bool onComputer)
    {
        _speechOnComputer = onComputer;
        RefreshOverlayToggleLabel();
    }

    private async Task ShowDevicesMenuAsync()
    {
        if (DevicesProvider == null)
        {
            return;
        }

        (IReadOnlyList<AudioDeviceOption> mics, IReadOnlyList<AudioDeviceOption> outputs, string micId, string outputId) = await DevicesProvider();
        var menu = new ContextMenu { Placement = PlacementMode.Top };
        AddSection(menu, _localizer["AudioDeviceMic"], mics, micId, true);
        if (outputs.Count > 0)
        {
            menu.Items.Add(new Separator());
            AddSection(menu, _localizer["AudioDeviceOutput"], outputs, outputId, false);
        }

        DevicesButton.ContextMenu = menu;
        menu.Open(DevicesButton);
    }

    private void AddSection(ContextMenu menu, string title, IReadOnlyList<AudioDeviceOption> options, string chosenId, bool microphone)
    {
        menu.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontWeight = FontWeight.SemiBold });
        foreach (AudioDeviceOption option in options)
        {
            var item = new MenuItem { Header = DeviceRow(option.Name, option.Id == chosenId) };
            item.Click += (_, _) => DeviceChosen?.Invoke(microphone, option);
            menu.Items.Add(item);
        }
    }

    private static readonly IBrush CheckBrush = Brush.Parse("#5EF0C1");
    private static readonly IBrush ChosenRowBrush = Brush.Parse("#14302A");

    /// <summary>
    /// A device row, the same as on Windows: a mint check in a column of its own (the same width on every row, so names do
    /// not jump) and a soft background on the chosen device.
    /// </summary>
    private static Control DeviceRow(string name, bool chosen)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,Auto") };
        var check = new TextBlock { Text = chosen ? "✓" : string.Empty, Foreground = CheckBrush, FontWeight = FontWeight.Bold, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
        var text = new TextBlock { Text = name, FontWeight = chosen ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        row.Children.Add(check);
        row.Children.Add(text);
        return new Border
        {
            Child = row,
            Background = chosen ? ChosenRowBrush : Brushes.Transparent,
            CornerRadius = new global::Avalonia.CornerRadius(6),
            Margin = new global::Avalonia.Thickness(-8, -4, -8, -4),
            Padding = new global::Avalonia.Thickness(8, 4, 8, 4)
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
        ToolTip.SetTip(DevicesButton, tip);
    }

    private string? _devicesTip;
}
