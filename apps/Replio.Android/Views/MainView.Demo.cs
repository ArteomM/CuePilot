using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Styling;
using Replio.Android.Platform;
using ReplioDesktop.Models;
using ReplioDesktop.ViewModels;

namespace Replio.Android.Views;

/// <summary>
/// «[ui] ready» in the log once the screen is drawn, and, in the emulator build of CI only, pages opened by an
/// intent extra (adb shell am start … --es replio_demo live) so that every screen can be photographed.
/// </summary>
public partial class MainView
{
    private static string? _pendingDemo;
    private static string? _pendingSession;
    private bool _readyLogged;
    private bool _demoLive;

    /// <summary>The screen of the app (one per process).</summary>
    public static MainView? Current { get; private set; }

    private void SetUpReadyLog()
    {
        Current = this;
        LayoutUpdated += (_, _) =>
        {
            if (_readyLogged || Bounds.Width <= 0)
            {
                return;
            }

            _readyLogged = true;
            Dispatcher.UIThread.Post(() =>
            {
                PhonePlatform.Log($"[ui] ready {Bounds.Width:0}x{Bounds.Height:0}");
                if (_pendingSession is { } session)
                {
                    _pendingSession = null;
                    OpenSessionById(session);
                }

                if (_pendingDemo is { } page)
                {
                    _pendingDemo = null;
                    ShowDemo(page);
                }
            }, DispatcherPriority.Background);
        };
    }

    /// <summary>Opens a page for a screenshot; before the screen exists the page waits for it.</summary>
    public static void RequestDemo(string page)
    {
        if (Current is { _readyLogged: true } view)
        {
            Dispatcher.UIThread.Post(() => view.ShowDemo(page));
        }
        else
        {
            _pendingDemo = page;
        }
    }

    /// <summary>«Итоги встречи готовы» was tapped: that meeting opens (once the screen exists).</summary>
    public static void OpenSessionFromOutside(string sessionId)
    {
        if (Current is { _readyLogged: true } view)
        {
            Dispatcher.UIThread.Post(() => view.OpenSessionById(sessionId));
        }
        else
        {
            _pendingSession = sessionId;
        }
    }

    private void OpenSessionById(string sessionId)
    {
        try
        {
            if (_viewModel.IsCapturing || _viewModel.PhoneFindSession(sessionId) is not SessionSummary session)
            {
                return;
            }

            CloseDialog();
            Execute(_viewModel.OpenSessionCommand, session);
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[ui] Meeting could not be opened: " + ex.Message);
        }
    }

    private void ShowDemo(string page)
    {
        try
        {
            PhonePlatform.Log("[demo] page " + page);
#if REPLIO_DEMO
            Replio.Android.Platform.Calls.CallAssistant.Instance.DemoOverlay(page);
#endif
            CloseDialog();
            CallSetupSheet.IsVisible = false;
            KnowledgeSheet.IsVisible = false;
            _demoLive = false;
            _viewModel.SessionQuery = string.Empty;
            _viewModel.IsTopicTabSessions = true;
            switch (page)
            {
                case "settings":
                    Execute(_viewModel.OpenSettingsCommand);
                    break;
                case "about":
                    Execute(_viewModel.OpenSettingsCommand);
                    _viewModel.IsSettingsData = true;
                    break;
                case "setup":
                    Execute(_viewModel.GoHomeCommand);
                    CallSetup_OnClick(null, new global::Avalonia.Interactivity.RoutedEventArgs());
                    break;
                case "group":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault(i => i.IsTopic) ?? _viewModel.SelectedTopicItem;
                    _viewModel.IsTopicTabSessions = true;
                    break;
                case "groups":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
                    ShowGroupPicker();
                    break;
                case "homemenu":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault(i => i.IsTopic) ?? _viewModel.SelectedTopicItem;
                    ListMenu_OnClick(null, new global::Avalonia.Interactivity.RoutedEventArgs());
                    break;
                case "tasks":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
                    _viewModel.IsTopicTabTasks = true;
                    break;
                case "search":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
                    _viewModel.SessionQuery = "поставк";
                    break;
                case "session":
                    OpenDemoSession();
                    _assistTab = false;
                    _viewModel.SelectedSessionTab = "Summary";
                    UpdateSessionPanels();
                    break;
                case "live":
                    OpenDemoSession();
                    _demoLive = true;
                    _assistTab = true;
                    DemoChat();
                    UpdateSessionPanels();
                    break;
                case "livetext":
                    OpenDemoSession();
                    _demoLive = true;
                    _assistTab = false;
                    _viewModel.SelectedSessionTab = "Transcript";
                    UpdateSessionPanels();
                    break;
                case "callmenu":
                case "callhint":
                case "callstart":
                case "callmenuidle":
                    Execute(_viewModel.GoHomeCommand);
                    break;
                case "scroll":
                case "scroll_flat":
                case "scroll_nofocus":
                case "scroll_lite":
                case "scroll_text":
                case "scroll_simple":
                    // The scroll test of CI: «Все встречи», 5 s of the list moving by itself at one speed (the same
                    // distance for every kind of card), then the frames of the next 14 s while adb flings the list.
                    // scroll_flat: without day headings; scroll_nofocus: cards that take no focus; scroll_lite: also a
                    // plain box for the card's button (no hover layer, no transitions); scroll_text: the card's text
                    // without its button and box; scroll_simple: cards of one line.
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
#if REPLIO_DEMO
                    MainViewModel.DemoFlatList = page != "scroll";
                    _viewModel.DemoRefreshList();
                    if (page == "scroll_nofocus")
                    {
                        SessionsList.Styles.Add(new global::Avalonia.Styling.Style(x => x.OfType<Button>().Class("sessionCard"))
                        {
                            Setters = { new global::Avalonia.Styling.Setter(global::Avalonia.Input.InputElement.FocusableProperty, false) }
                        });
                    }
                    else if (page == "scroll_lite")
                    {
                        UseLiteCardButtons();
                    }
                    else if (page == "scroll_text")
                    {
                        UseTextCards();
                    }
                    else if (page == "scroll_simple")
                    {
                        UseSimpleCards();
                    }
#endif
                    SessionsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToHome();
                    PhonePlatform.Log($"[perf] list: {_viewModel.CompletedSessions.Count} meetings");
                    DispatcherTimer.RunOnce(() => ProbeFrames(TimeSpan.FromSeconds(5), page + " auto", autoScroll: true, done: () =>
                    {
                        SessionsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToHome();
                        DispatcherTimer.RunOnce(() =>
                        {
                            PhonePlatform.Log("[perf] probe started " + page);
                            ProbeFrames(TimeSpan.FromSeconds(14), page);
                        }, TimeSpan.FromSeconds(1));
                    }), TimeSpan.FromSeconds(1));
                    break;
                case "actions":
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
                    if (_viewModel.CompletedSessions.FirstOrDefault() is { } first)
                    {
                        ShowSessionActions(first);
                    }

                    break;
                default:
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
                    break;
            }
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[demo] " + page + " failed: " + ex);
        }
    }

#if REPLIO_DEMO
    /// <summary>Cards of one line on a plain box: what the list costs without the card.</summary>
    private void UseSimpleCards()
    {
        SessionsList.DataTemplates.Clear();
        SessionsList.DataTemplates.Add(new global::Avalonia.Controls.Templates.FuncDataTemplate<SessionSummary>((_, _) => new Border
        {
            Height = 96,
            Margin = new global::Avalonia.Thickness(0, 0, 0, 8),
            Padding = new global::Avalonia.Thickness(16, 12),
            CornerRadius = new global::Avalonia.CornerRadius(18),
            Background = global::Avalonia.Media.Brushes.DimGray,
            Child = new TextBlock { [!TextBlock.TextProperty] = new global::Avalonia.Data.Binding(nameof(SessionSummary.Title)) }
        }));
        object? items = SessionsList.ItemsSource;
        SessionsList.ItemsSource = null;
        SessionsList.ItemsSource = (System.Collections.IEnumerable?)items;
    }

    /// <summary>The real card in a button of one box and the content, no hover layer and no transitions.</summary>
    private void UseLiteCardButtons()
    {
        SessionsList.Styles.Add(new global::Avalonia.Styling.Style(x => x.OfType<Button>().Class("sessionCard"))
        {
            Setters =
            {
                new global::Avalonia.Styling.Setter(global::Avalonia.Animation.Animatable.TransitionsProperty, null),
                new global::Avalonia.Styling.Setter(Button.TemplateProperty, new global::Avalonia.Controls.Templates.FuncControlTemplate<Button>((_, scope) =>
                {
                    var presenter = new global::Avalonia.Controls.Presenters.ContentPresenter
                    {
                        Name = "PART_ContentPresenter",
                        [!global::Avalonia.Controls.Presenters.ContentPresenter.ContentProperty] = new global::Avalonia.Data.TemplateBinding(Button.ContentProperty),
                        [!global::Avalonia.Controls.Presenters.ContentPresenter.ContentTemplateProperty] = new global::Avalonia.Data.TemplateBinding(Button.ContentTemplateProperty),
                        [!global::Avalonia.Controls.Presenters.ContentPresenter.PaddingProperty] = new global::Avalonia.Data.TemplateBinding(Button.PaddingProperty),
                        HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch
                    };
                    scope.Register(presenter.Name, presenter);
                    return new Border
                    {
                        [!Border.BackgroundProperty] = new global::Avalonia.Data.TemplateBinding(Button.BackgroundProperty),
                        [!Border.BorderBrushProperty] = new global::Avalonia.Data.TemplateBinding(Button.BorderBrushProperty),
                        [!Border.BorderThicknessProperty] = new global::Avalonia.Data.TemplateBinding(Button.BorderThicknessProperty),
                        [!Border.CornerRadiusProperty] = new global::Avalonia.Data.TemplateBinding(Button.CornerRadiusProperty),
                        Child = presenter
                    };
                }))
            }
        });
    }

    /// <summary>
    /// The card's text as in the real card (title of two lines, time and length, one line of the summary) on a plain
    /// box: no button, check box or bindings to the page, to see what the text alone costs.
    /// </summary>
    private void UseTextCards()
    {
        SessionsList.DataTemplates.Clear();
        SessionsList.DataTemplates.Add(new global::Avalonia.Controls.Templates.FuncDataTemplate<SessionSummary>((_, _) => new Border
        {
            Margin = new global::Avalonia.Thickness(0, 0, 0, 8),
            Padding = new global::Avalonia.Thickness(16, 12),
            CornerRadius = new global::Avalonia.CornerRadius(18),
            Background = global::Avalonia.Media.Brushes.DimGray,
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        FontSize = 16, FontWeight = global::Avalonia.Media.FontWeight.Bold, LineHeight = 22,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, MaxLines = 2,
                        TextTrimming = global::Avalonia.Media.TextTrimming.CharacterEllipsis,
                        [!TextBlock.TextProperty] = new global::Avalonia.Data.Binding(nameof(SessionSummary.Title))
                    },
                    new TextBlock
                    {
                        Margin = new global::Avalonia.Thickness(0, 5, 0, 0), FontSize = 13.5,
                        [!TextBlock.TextProperty] = new global::Avalonia.Data.Binding(nameof(SessionSummary.DurationBadgeText))
                    },
                    new TextBlock
                    {
                        Margin = new global::Avalonia.Thickness(0, 4, 0, 0), FontSize = 13.5, LineHeight = 19, MaxLines = 1,
                        TextTrimming = global::Avalonia.Media.TextTrimming.CharacterEllipsis,
                        [!TextBlock.TextProperty] = new global::Avalonia.Data.Binding(nameof(SessionSummary.SummaryText))
                        {
                            Converter = SummaryPreviewConverter.Instance
                        }
                    }
                }
            }
        }, supportsRecycling: true));
        object? items = SessionsList.ItemsSource;
        SessionsList.ItemsSource = null;
        SessionsList.ItemsSource = (System.Collections.IEnumerable?)items;
    }
#endif

    /// <summary>
    /// How smooth the screen is: the time between frames the UI thread gets to (a frame over 25 ms is a visible
    /// stutter on a 60 Hz screen), the garbage collections and memory taken meanwhile, the time spent in layout, how
    /// many cards were made ready for the list and how far it moved. With <paramref name="autoScroll"/> the list moves
    /// by itself at 2400 px a second.
    /// </summary>
    private void ProbeFrames(TimeSpan duration, string label, bool autoScroll = false, Action? done = null)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        ScrollViewer? scroller = SessionsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (top == null)
        {
            done?.Invoke();
            return;
        }

        var gaps = new List<double>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double last = -1;
        double frameStart = 0;
        long frameAlloc = 0;
        double layoutMs = 0, layoutMax = 0;
        long layoutAlloc = 0;
        int layouts = 0, prepared = 0, focus = 0;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long heap = GC.GetTotalMemory(false);
        long alloc0 = GC.GetTotalAllocatedBytes(false);
        bool running = true;

        void OnLayout(object? sender, EventArgs e)
        {
            if (!running || frameStart <= 0)
            {
                return;
            }

            double spent = clock.Elapsed.TotalMilliseconds - frameStart;
            layoutMs += spent;
            layoutMax = Math.Max(layoutMax, spent);
            layoutAlloc += GC.GetTotalAllocatedBytes(false) - frameAlloc;
            layouts++;
            frameStart = 0;
        }

        void OnPrepared(object? sender, global::Avalonia.Controls.ContainerPreparedEventArgs e) => prepared++;

        void OnFocus(object? sender, global::Avalonia.Input.GotFocusEventArgs e) => focus++;

        SessionsList.LayoutUpdated += OnLayout;
        SessionsList.ContainerPrepared += OnPrepared;
        top.AddHandler(global::Avalonia.Input.InputElement.GotFocusEvent, OnFocus, global::Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        void OnFrame(TimeSpan _)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (last >= 0)
            {
                gaps.Add(now - last);
            }

            last = now;
            if (autoScroll && scroller != null)
            {
                double max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new global::Avalonia.Vector(0, Math.Min(max, now * 2.4));
            }

            if (clock.Elapsed < duration)
            {
                frameStart = clock.Elapsed.TotalMilliseconds;
                frameAlloc = GC.GetTotalAllocatedBytes(false);
                top.RequestAnimationFrame(OnFrame);
                return;
            }

            running = false;
            SessionsList.LayoutUpdated -= OnLayout;
            SessionsList.ContainerPrepared -= OnPrepared;
            top.RemoveHandler(global::Avalonia.Input.InputElement.GotFocusEvent, OnFocus);
            gaps.Sort();
            double At(double q) => gaps.Count == 0 ? 0 : gaps[Math.Min(gaps.Count - 1, (int)(gaps.Count * q))];
            PhonePlatform.Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "[perf] " + label + ": frames {0}, median {1:0.0} ms, p90 {2:0.0}, p99 {3:0.0}, max {4:0.0}, over 25 ms {5}, over 50 ms {6}; " +
                "GC {7}/{8}/{9}; heap {10:0} MB → {11:0} MB; allocated {12:0.0} MB, in layout {13:0.0} MB; layout {14:0} ms in {15} passes, max {16:0.0}; " +
                "cards made {17}; focus {18}; list offset {19:0} of {20:0}",
                gaps.Count, At(0.5), At(0.9), At(0.99), gaps.Count == 0 ? 0 : gaps[^1],
                gaps.Count(g => g > 25), gaps.Count(g => g > 50),
                GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
                heap / 1048576.0, GC.GetTotalMemory(false) / 1048576.0,
                (GC.GetTotalAllocatedBytes(false) - alloc0) / 1048576.0, layoutAlloc / 1048576.0,
                layoutMs, layouts, layoutMax, prepared, focus,
                scroller?.Offset.Y ?? -1, scroller?.Extent.Height ?? -1));
            done?.Invoke();
        }

        top.RequestAnimationFrame(OnFrame);
    }

    private void OpenDemoSession()
    {
        Execute(_viewModel.GoHomeCommand);
        _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
        if (_viewModel.CompletedSessions.FirstOrDefault() is SessionSummary session)
        {
            Execute(_viewModel.OpenSessionCommand, session);
        }
    }

    private void DemoChat()
    {
        _chat.Clear();
        AppendChat(isUser: true, MobileText.Get("ActWhatToSay"));
        AppendChat(isUser: false, "Предложите зафиксировать срок 15 декабря и попросите прислать договор до пятницы: тогда отгрузка успеет до праздников.");
        AppendChat(isUser: true, "Какая скидка возможна?");
    }
}
