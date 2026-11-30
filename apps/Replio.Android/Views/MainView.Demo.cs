using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Threading;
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
                case "scroll_simple":
                    // The scroll test of CI: «Все встречи», then the frames of the next 14 s while adb flings the list.
                    // scroll_flat: without day headings; scroll_simple: cards of one line (what the cards cost).
                    Execute(_viewModel.GoHomeCommand);
                    _viewModel.SelectedTopicItem = _viewModel.TopicItems.FirstOrDefault();
#if REPLIO_DEMO
                    MainViewModel.DemoFlatList = page != "scroll";
                    _viewModel.DemoRefreshList();
                    if (page == "scroll_simple")
                    {
                        UseSimpleCards();
                    }
#endif
                    SessionsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToHome();
                    PhonePlatform.Log($"[perf] list: {_viewModel.CompletedSessions.Count} meetings");
                    DispatcherTimer.RunOnce(() => ProbeFrames(TimeSpan.FromSeconds(14), page), TimeSpan.FromSeconds(1));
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

    /// <summary>
    /// How smooth the screen is: the time between frames the UI thread gets to (a frame over 25 ms is a visible
    /// stutter on a 60 Hz screen), the garbage collections meanwhile and how far the list moved.
    /// </summary>
#if REPLIO_DEMO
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
#endif

    private void ProbeFrames(TimeSpan duration, string label)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            return;
        }

        var gaps = new List<double>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double last = -1;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long heap = GC.GetTotalMemory(false);
        PhonePlatform.Log("[perf] probe started " + label);

        void OnFrame(TimeSpan _)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (last >= 0)
            {
                gaps.Add(now - last);
            }

            last = now;
            if (clock.Elapsed < duration)
            {
                top.RequestAnimationFrame(OnFrame);
                return;
            }

            gaps.Sort();
            double At(double q) => gaps.Count == 0 ? 0 : gaps[Math.Min(gaps.Count - 1, (int)(gaps.Count * q))];
            ScrollViewer? scroller = SessionsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            PhonePlatform.Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "[perf] " + label + ": frames {0}, median {1:0.0} ms, p90 {2:0.0}, p99 {3:0.0}, max {4:0.0}, over 25 ms {5}, over 50 ms {6}; " +
                "GC {7}/{8}/{9}; heap {10:0} MB → {11:0} MB; list offset {12:0} of {13:0}",
                gaps.Count, At(0.5), At(0.9), At(0.99), gaps.Count == 0 ? 0 : gaps[^1],
                gaps.Count(g => g > 25), gaps.Count(g => g > 50),
                GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
                heap / 1048576.0, GC.GetTotalMemory(false) / 1048576.0,
                scroller?.Offset.Y ?? -1, scroller?.Extent.Height ?? -1));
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
