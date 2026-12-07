using System.IO;
using System.Windows;
using ReplioDesktop.Services;

namespace ReplioDesktop;

/// <summary>
/// Audio or video files dropped anywhere on the window (outside «База знаний», which takes them as sources) become
/// meetings: MainViewModel.Import.cs.
/// </summary>
public partial class MainWindow
{
    /// <summary>«Ещё итоги ▾»: the templates; a pick writes that summary in the background (MainViewModel.SummaryVariants.cs).</summary>
    private void MoreSummariesButton_OnClick(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = MoreSummariesButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = _viewModel.L["MoreSummariesTitle"], IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (ViewModels.SummaryTemplateOption template in _viewModel.SummaryTemplates)
        {
            menu.Items.Add(CreateMenuItem(template.Title, () => _ = _viewModel.MakeSummaryVariantAsync(template.Id)));
        }

        menu.IsOpen = true;
    }

    /// <summary>«Сохранить ▾» on «Итоги», «Транскрипт» and «Письмо»: the formats (MainViewModel.Export.cs); the tab is in Tag.</summary>
    private void ExportButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string what)
        {
            return;
        }

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = _viewModel.L["ExportMenuTitle"], IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (ViewModels.ExportFormatOption option in _viewModel.ExportFormatsFor(what))
        {
            menu.Items.Add(CreateMenuItem(option.Title, () => _ = _viewModel.ExportAsync(what, option.Format)));
        }

        if (_viewModel.HasTelegramChats)
        {
            menu.Items.Add(new System.Windows.Controls.Separator());
            AddTelegramItems(menu, what);
        }

        if (what == ViewModels.MainViewModel.ExportSummary && _viewModel.CrmDealTitleFor(_viewModel.SelectedSession) is { } deal && _viewModel.SelectedSession is { } session)
        {
            menu.Items.Add(new System.Windows.Controls.Separator());
            menu.Items.Add(CreateMenuItem(string.Format(_viewModel.L["CrmSendTo"], deal), () => _ = _viewModel.SendMeetingToCrmAsync(session.Id, quiet: false)));
        }

        menu.IsOpen = true;
    }

    /// <summary>«В Telegram» on «Задачи», «Итоги дня» and «Отчёт» (Tag «tasks», «day», «report»): one chat gets it at once, else a pick.</summary>
    private void TelegramButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string what || !_viewModel.HasTelegramChats)
        {
            return;
        }

        if (_viewModel.TelegramChats.Count == 1)
        {
            _ = _viewModel.ShareToTelegramAsync(what, _viewModel.TelegramChats[0]);
            return;
        }

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        AddTelegramItems(menu, what);
        menu.IsOpen = true;
    }

    private void AddTelegramItems(System.Windows.Controls.ContextMenu menu, string what)
    {
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = _viewModel.L["TelegramMenuTitle"], IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (TelegramChat chat in _viewModel.TelegramChats.ToList())
        {
            menu.Items.Add(CreateMenuItem(chat.Display, () => _ = _viewModel.ShareToTelegramAsync(what, chat)));
        }
    }

    private static string[] DroppedRecordings(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop) || data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return [];
        }

        return paths.Where(path => File.Exists(path) && MediaTranscriptionService.IsMedia(path)).ToArray();
    }

    /// <summary>
    /// Runs first on every move: the overlay is shown again by <see cref="Window_OnDragOver"/> only where nothing
    /// inside took the drag («База знаний», a group row).
    /// </summary>
    private void Window_OnPreviewDragOver(object sender, DragEventArgs e)
    {
        RecordingDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_OnDragOver(object sender, DragEventArgs e)
    {
        // A meeting dragged to a group is not a file: that drag is left as the group rows set it.
        if (e.Handled || DroppedRecordings(e.Data).Length == 0)
        {
            return;
        }

        e.Effects = DragDropEffects.Copy;
        RecordingDropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void Window_OnDragLeave(object sender, DragEventArgs e)
    {
        // Moving between elements raises DragLeave too: hide only when the cursor has left the window.
        Point point = e.GetPosition(this);
        if (point.X <= 0 || point.Y <= 0 || point.X >= ActualWidth || point.Y >= ActualHeight)
        {
            RecordingDropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void Window_OnDrop(object sender, DragEventArgs e)
    {
        RecordingDropOverlay.Visibility = Visibility.Collapsed;
        if (e.Handled)
        {
            return;
        }

        string[] recordings = DroppedRecordings(e.Data);
        if (recordings.Length > 0)
        {
            _viewModel.ImportRecordingsAsMeetings(recordings);
            e.Handled = true;
        }
    }
}
