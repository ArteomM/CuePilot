using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Interactivity;
using Replio.Android.Platform;
using ReplioDesktop.ViewModels;

namespace Replio.Android.Views;

/// <summary>
/// Home, made simpler (variant B of «Проще Replio на Android», 2026-11-30): the list shown is the title in the app bar
/// («Все встречи ▾», a tap chooses a group), one field «Найти или спросить», «Итоги дня» and «Задачи» as two tiles on
/// «Все встречи», a group's three pages (Встречи, Задачи, Сводка) as tabs. Every other page (База знаний, Как помогать,
/// Граф, Вопросы, and the tiles' pages on «Все встречи») opens from «⋮» or a tile as a page with «Назад».
/// </summary>
public partial class MainView
{
    /// <summary>The pages a group shows as tabs; on «Все встречи» only the meetings are the list itself.</summary>
    private static readonly string[] GroupTabPages =
    [
        MainViewModel.TopicTabSessions,
        MainViewModel.TopicTabTasks,
        MainViewModel.TopicTabSummary
    ];

    /// <summary>A page of the list other than its tabs is open: the app bar shows «Назад» and the page's name.</summary>
    private bool IsHomeSubPage
    {
        get
        {
            if (_viewModel.SelectedMainPage != "Home")
            {
                return false;
            }

            string shown = _viewModel.ShownTopicTab;
            return _viewModel.HasGroupTabs
                ? Array.IndexOf(GroupTabPages, shown) < 0
                : shown != MainViewModel.TopicTabSessions;
        }
    }

    private string HomeSubPageTitle => _viewModel.ShownTopicTab switch
    {
        MainViewModel.TopicTabTasks => _viewModel.L["TopicTabTasks"],
        MainViewModel.TopicTabDay => _viewModel.L["TopicTabDay"],
        MainViewModel.TopicTabQuestions => _viewModel.L["TopicTabQuestions"],
        MainViewModel.TopicTabKnowledge => _viewModel.L["TopicTabKnowledge"],
        MainViewModel.TopicTabMeetings => _viewModel.L["TopicTabMeetings"],
        MainViewModel.TopicTabGraph => _viewModel.L["TopicTabGraph"],
        MainViewModel.TopicTabSummary => _viewModel.L["TopicTabSummary"],
        _ => _viewModel.LibraryTitle
    };

    /// <summary>The app bar and the bars over the list follow the list shown, its page and the search.</summary>
    private void UpdateHomeChrome()
    {
        bool home = _viewModel.SelectedMainPage == "Home";
        bool sub = IsHomeSubPage;
        bool searching = !string.IsNullOrWhiteSpace(_viewModel.SessionQuery);

        BackButton.IsVisible = !home || sub;
        HomeLogo.IsVisible = home && !sub;
        SettingsButton.IsVisible = home && !sub;
        HomeMenuButton.IsVisible = home && !sub;
        GroupTabsBar.IsVisible = home && _viewModel.HasGroupTabs && !sub;
        HomeTiles.IsVisible = home && !_viewModel.HasGroupTabs && !searching && !_viewModel.IsSelectionMode;
        AskFromSearchButton.IsVisible = searching && _viewModel.HasQuestionsTab;
        UpdatePageTitle();
    }

    /// <summary>«Назад» on Home: a page of the list → its meetings; a search → cleared; a group → «Все встречи».</summary>
    private bool HomeBack()
    {
        if (_viewModel.SelectedMainPage != "Home")
        {
            return false;
        }

        if (IsHomeSubPage)
        {
            _viewModel.IsTopicTabSessions = true;
            return true;
        }

        if (_viewModel.IsSelectionMode)
        {
            Execute(_viewModel.ToggleSelectionModeCommand);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_viewModel.SessionQuery))
        {
            _viewModel.SessionQuery = string.Empty;
            return true;
        }

        if (!_viewModel.IsAllMeetingsSelected && AllMeetingsItem is { } all)
        {
            _viewModel.SelectedTopicItem = all;
            _viewModel.IsTopicTabSessions = true;
            return true;
        }

        return false;
    }

    private TopicItemViewModel? AllMeetingsItem => _viewModel.TopicItems.FirstOrDefault(item => item.Kind == TopicItemKind.All);

    private void GroupTitle_OnClick(object? sender, RoutedEventArgs e) => ShowGroupPicker();

    /// <summary>
    /// The groups as a sheet: «Все встречи», «Без группы», the user's groups with their counts, «Новая группа». The
    /// shown one in the accent colour; press and hold a group for its actions (rename, delete).
    /// </summary>
    private void ShowGroupPicker()
    {
        _dialogDismissed = null;
        DialogContent.Children.Clear();
        DialogContent.Children.Add(new Border
        {
            Width = 40,
            Height = 4,
            Margin = new Thickness(0, 0, 0, 14),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = Brush("EchoBorderBrush")
        });
        TextBlock heading = TitleBlock(MobileText.Get("GroupsTitle"));
        heading.FontSize = 15;
        heading.Foreground = Brush("EchoMutedBrush");
        heading.Margin = new Thickness(4, 0, 4, 6);
        DialogContent.Children.Add(heading);

        var rows = new StackPanel();
        TopicItemViewModel? shown = _viewModel.SelectedTopicItem ?? AllMeetingsItem;
        foreach (TopicItemViewModel item in _viewModel.TopicItems)
        {
            bool current = ReferenceEquals(item, shown);
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            line.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = 16.5,
                FontWeight = current ? FontWeight.Bold : FontWeight.SemiBold,
                TextAlignment = TextAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush(current ? "EchoAccentTextBrush" : "EchoTextBrush")
            });
            var count = new TextBlock
            {
                Text = item.SessionCount.ToString(System.Globalization.CultureInfo.CurrentCulture),
                FontSize = 14,
                Margin = new Thickness(12, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush("EchoMutedBrush")
            };
            Grid.SetColumn(count, 1);
            line.Children.Add(count);

            var row = new Button
            {
                Content = line,
                DataContext = item,
                MinHeight = 52,
                Padding = new Thickness(4, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            row.Classes.Add("ghost");
            if (item.IsTopic)
            {
                row.Classes.Add("longPress");
            }

            row.Click += (_, _) =>
            {
                CloseDialog();
                _viewModel.SelectedTopicItem = item;
                _viewModel.IsTopicTabSessions = true;
            };
            rows.Children.Add(row);
        }

        // A long list of groups scrolls inside the sheet; «Новая группа» stays under it.
        DialogContent.Children.Add(new ScrollViewer
        {
            MaxHeight = Math.Max(220, Bounds.Height * 0.55),
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = rows
        });

        var add = new Button
        {
            Content = MobileText.Get("NewGroupRow"),
            MinHeight = 52,
            Padding = new Thickness(4, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 16.5,
            FontWeight = FontWeight.Bold,
            Foreground = Brush("EchoAccentTextBrush")
        };
        add.Classes.Add("ghost");
        add.Click += (_, _) =>
        {
            CloseDialog();
            Execute(_viewModel.CreateTopicCommand);
        };
        DialogContent.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 4),
            Background = Brush("EchoBorderBrush")
        });
        DialogContent.Children.Add(add);
        OpenDialogLayer(Motion.Kind.Sheet);
    }

    /// <summary>«Спросить» inside the search field: the typed words become a question about the meetings shown.</summary>
    private void AskFromSearch_OnClick(object? sender, RoutedEventArgs e)
    {
        string question = _viewModel.SessionQuery?.Trim() ?? string.Empty;
        if (question.Length == 0 || !_viewModel.HasQuestionsTab)
        {
            return;
        }

        TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
        _viewModel.SessionQuery = string.Empty;
        _viewModel.IsTopicTabQuestions = true;
        _viewModel.TopicQuestionText = question;
        Execute(_viewModel.AskTopicCommand);
    }

    private void DayTile_OnClick(object? sender, RoutedEventArgs e) => _viewModel.IsTopicTabDay = true;

    private void TasksTile_OnClick(object? sender, RoutedEventArgs e) => _viewModel.IsTopicTabTasks = true;

    /// <summary>
    /// «⋮» in the app bar: a recording from a file and «Выбрать несколько» for any list; «Вопросы»; for a group its
    /// other pages (База знаний, Как помогать, Граф) and its actions.
    /// </summary>
    private void ListMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        var actions = new List<(string, Action, bool)>
        {
            // An audio or video file from the phone becomes a meeting (MainViewModel.Import.cs).
            (_viewModel.L["ImportRecording"], () => Execute(_viewModel.ImportRecordingCommand), false),
            (_viewModel.L["SelectSessions"], () => Execute(_viewModel.ToggleSelectionModeCommand), false)
        };
        if (_viewModel.HasQuestionsTab)
        {
            actions.Add((MobileText.Get("MenuQuestions"), () => _viewModel.IsTopicTabQuestions = true, false));
        }

        if (_viewModel.IsTopicSelected)
        {
            actions.Add((_viewModel.L["TopicTabKnowledge"], () => _viewModel.IsTopicTabKnowledge = true, false));
            actions.Add((_viewModel.L["TopicTabMeetings"], () => _viewModel.IsTopicTabMeetings = true, false));
            actions.Add((_viewModel.L["TopicTabGraph"], () => _viewModel.IsTopicTabGraph = true, false));
            actions.AddRange(GroupActions());
        }

        ShowActions(_viewModel.LibraryTitle, actions);
    }

    private IEnumerable<(string, Action, bool)> GroupActions() =>
    [
        (_viewModel.L["TopicRename"], () => Execute(_viewModel.StartRenameTopicCommand), false),
        (_viewModel.L["TopicDelete"], () => RunConfirmable(() => Execute(_viewModel.DeleteTopicCommand)), true)
    ];
}
