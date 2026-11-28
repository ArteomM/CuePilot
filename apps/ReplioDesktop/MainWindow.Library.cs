using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ReplioDesktop.Models;
using ReplioDesktop.ViewModels;

namespace ReplioDesktop;

/// <summary>Session library: drag sessions onto topics, card menus, topic rename, title bar theme.</summary>
public partial class MainWindow
{
    private const string SessionDragFormat = "Replio.SessionIds";
    private const int DwmUseImmersiveDarkMode = 20;

    private Point _dragStartPoint;
    private SessionSummary? _dragCandidate;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void InitializeLibraryUi()
    {
        _viewModel.ThemeApplied += dark => Dispatcher.Invoke(() => ApplyTitleBarTheme(dark));
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsEditingTopicName) && _viewModel.IsEditingTopicName)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    TopicNameEditTextBox.Focus();
                    TopicNameEditTextBox.SelectAll();
                }, System.Windows.Threading.DispatcherPriority.Input);
            }

            if (e.PropertyName == nameof(MainViewModel.SelectedUiLanguage))
            {
                Language = System.Windows.Markup.XmlLanguage.GetLanguage(System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag);
            }
        };
        SourceInitialized += (_, _) => ApplyTitleBarTheme(!_viewModel.IsLightTheme);
    }

    /// <summary>Dark or light system title bar to match the palette (Windows 10 2004+ / 11; ignored elsewhere).</summary>
    private void ApplyTitleBarTheme(bool dark)
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        int value = dark ? 1 : 0;
        try
        {
            DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch (Exception)
        {
            // Older Windows: keep the system title bar.
        }
    }

    private void SessionCard_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Selecting text in the comment box or clicking the comment must not drag the meeting.
        if (IsInsideNestedControl(e.OriginalSource, sender as DependencyObject))
        {
            _dragCandidate = null;
            return;
        }

        _dragStartPoint = e.GetPosition(this);
        _dragCandidate = (sender as FrameworkElement)?.DataContext as SessionSummary;
    }

    private static bool IsInsideTextBox(DependencyObject? node, DependencyObject card)
    {
        while (node != null && !ReferenceEquals(node, card))
        {
            if (node is System.Windows.Controls.Primitives.TextBoxBase)
            {
                return true;
            }

            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>The press is on a text box or a button inside the card (the comment), not on the card itself.</summary>
    private static bool IsInsideNestedControl(object? source, DependencyObject? card)
    {
        var node = source as DependencyObject;
        while (node != null && !ReferenceEquals(node, card))
        {
            if (node is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    // ---------- the comment of a meeting, edited in place in the list (MainViewModel.SessionComment.cs) ----------

    /// <summary>The box opened: the keyboard goes into it, the caret to the end.</summary>
    private void ListComment_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox box && box.IsVisible && box.DataContext is SessionSummary { IsEditingComment: true })
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (box.IsVisible)
                {
                    box.Focus();
                    box.CaretIndex = box.Text.Length;
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    /// <summary>Esc drops what was typed since the last automatic save and closes the box; Enter is a new line.</summary>
    private void ListComment_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.EndListCommentEdit(save: false);
        }
    }

    /// <summary>Arrows and paging stay in the box: the list must not take them to another meeting.</summary>
    private void ListComment_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            e.Handled = true;
        }
    }

    /// <summary>The box never scrolls by itself: the wheel over it scrolls the list.</summary>
    private void ListComment_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not UIElement box || System.Windows.Media.VisualTreeHelper.GetParent(box) is not UIElement parent)
        {
            return;
        }

        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = box });
    }

    /// <summary>
    /// The keyboard left the box (another meeting, the page): what was typed is saved and the box closes. Not when Replio
    /// itself lost the keyboard (another app), and not for the box's own context menu.
    /// </summary>
    private void ListComment_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is null or MenuItem or System.Windows.Controls.ContextMenu ||
            sender is not TextBox box || box.DataContext is not SessionSummary session ||
            !ReferenceEquals(session, _viewModel.ListCommentSession))
        {
            return;
        }

        _viewModel.EndListCommentEdit(save: true);
    }

    private void SessionCard_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null || sender is not Button card)
        {
            return;
        }

        Vector moved = e.GetPosition(this) - _dragStartPoint;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        SessionSummary session = _dragCandidate;
        _dragCandidate = null;
        string[] ids = _viewModel.GetActionSessionIds(session).ToArray();
        var data = new DataObject(SessionDragFormat, ids);
        DragDrop.DoDragDrop(card, data, DragDropEffects.Move);
        // The drag swallowed the mouse-up: release the card so it does not stay pressed or open the session.
        card.ReleaseMouseCapture();
        ClearDropTargets();
    }

    private void TopicRow_OnDragEnter(object sender, DragEventArgs e)
    {
        UpdateDropTarget(sender, e, true);
    }

    private void TopicRow_OnDragOver(object sender, DragEventArgs e)
    {
        UpdateDropTarget(sender, e, true);
    }

    private void TopicRow_OnDragLeave(object sender, DragEventArgs e)
    {
        UpdateDropTarget(sender, e, false);
    }

    private void TopicRow_OnDrop(object sender, DragEventArgs e)
    {
        ClearDropTargets();
        if ((sender as FrameworkElement)?.DataContext is not TopicItemViewModel target ||
            !target.AcceptsDrop ||
            e.Data.GetData(SessionDragFormat) is not string[] ids)
        {
            return;
        }

        _viewModel.MoveSessionsToTopic(ids, target);
        e.Handled = true;
    }

    private static void UpdateDropTarget(object sender, DragEventArgs e, bool over)
    {
        var target = (sender as FrameworkElement)?.DataContext as TopicItemViewModel;
        bool accepts = target?.AcceptsDrop == true && e.Data.GetDataPresent(SessionDragFormat);
        e.Effects = accepts ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (target != null)
        {
            target.IsDropTarget = accepts && over;
        }
    }

    private void ClearDropTargets()
    {
        foreach (TopicItemViewModel item in _viewModel.TopicItems)
        {
            item.IsDropTarget = false;
        }
    }

    /// <summary>Right-click on a session card: open, move to a topic, delete.</summary>
    private void SessionCard_OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button card || card.DataContext is not SessionSummary session || card.ContextMenu == null)
        {
            return;
        }

        // The comment box keeps its own menu (cut, copy, paste).
        if (e.OriginalSource is DependencyObject source && IsInsideTextBox(source, card))
        {
            e.Handled = true;
            return;
        }

        IReadOnlyList<string> ids = _viewModel.GetActionSessionIds(session);
        ContextMenu menu = card.ContextMenu;
        menu.Items.Clear();
        if (ids.Count == 1)
        {
            menu.Items.Add(CreateMenuItem(_viewModel.L["MenuOpenSession"], () => _viewModel.OpenSessionCommand.Execute(session)));
            menu.Items.Add(new Separator());
        }

        AddMoveItems(menu, ids, session.TopicId);
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem(
            ids.Count == 1 ? _viewModel.L["MenuDeleteSession"] : _viewModel.DeleteCheckedText,
            () =>
            {
                if (ids.Count == 1)
                {
                    _viewModel.DeleteSessionCommand.Execute(session);
                }
                else
                {
                    _viewModel.DeleteCheckedSessionsCommand.Execute(null);
                }
            }));
    }

    private void MoveCheckedButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        List<string> ids = _viewModel.CompletedSessions.Where(s => s.IsChecked).Select(s => s.Id).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        AddMoveItems(menu, ids, currentTopicId: null);
        menu.IsOpen = true;
    }

    /// <summary>One flat item per topic (no submenus), plus «Без темы» and «Новая тема».</summary>
    private void AddMoveItems(ContextMenu menu, IReadOnlyList<string> ids, string? currentTopicId)
    {
        foreach (TopicItemViewModel item in _viewModel.TopicItems.Where(i => i.IsTopic))
        {
            MenuItem menuItem = CreateMenuItem(
                string.Format(_viewModel.L["MenuMoveToTopic"], item.Name),
                () => _viewModel.MoveSessionsToTopic(ids, item));
            menuItem.IsEnabled = item.Topic!.Id != currentTopicId;
            menu.Items.Add(menuItem);
        }

        // currentTopicId is null for a bulk action and empty for a session that has no topic.
        if (currentTopicId != string.Empty)
        {
            TopicItemViewModel? unsorted = _viewModel.TopicItems.FirstOrDefault(i => i.Kind == TopicItemKind.Unsorted);
            menu.Items.Add(CreateMenuItem(_viewModel.L["MenuRemoveFromTopic"], () => _viewModel.MoveSessionsToTopic(ids, unsorted)));
        }

        menu.Items.Add(CreateMenuItem(_viewModel.L["MenuMoveToNewTopic"], () =>
        {
            _viewModel.CreateTopicCommand.Execute(null);
            _viewModel.MoveSessionsToTopic(ids, _viewModel.SelectedTopicItem);
        }));
    }

    private void TopicMoreButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(CreateMenuItem(_viewModel.L["TopicDeleteMenu"], () =>
        {
            if (_viewModel.DeleteTopicCommand.CanExecute(null))
            {
                _viewModel.DeleteTopicCommand.Execute(null);
            }
        }));
        menu.IsOpen = true;
    }

    private static MenuItem CreateMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void TopicTitle_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.StartRenameTopicCommand.CanExecute(null))
        {
            _viewModel.StartRenameTopicCommand.Execute(null);
        }
    }

    private void TopicNameEditTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.CommitTopicRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelTopicRename();
        }
    }

    private void TopicNameEditTextBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _viewModel.CommitTopicRename();
    }
}
