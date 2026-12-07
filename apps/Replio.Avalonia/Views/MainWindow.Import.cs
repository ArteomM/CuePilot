using System.IO;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ReplioDesktop.Services;

namespace Replio.Avalonia.Views;

/// <summary>
/// Audio or video files dropped anywhere on the window (outside «База знаний», which takes them as sources) become
/// meetings: MainViewModel.Import.cs. As on Windows.
/// </summary>
public partial class MainWindow
{
    /// <summary>«Ещё итоги ▾»: the templates; a pick writes that summary in the background (MainViewModel.SummaryVariants.cs).</summary>
    private void ShowMoreSummariesMenu()
    {
        var menu = new global::Avalonia.Controls.ContextMenu { Placement = global::Avalonia.Controls.PlacementMode.Bottom };
        menu.Items.Add(new global::Avalonia.Controls.MenuItem { Header = _viewModel.L["MoreSummariesTitle"], IsEnabled = false, FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (ReplioDesktop.ViewModels.SummaryTemplateOption template in _viewModel.SummaryTemplates)
        {
            menu.Items.Add(CreateMenuItem(template.Title, () => _ = _viewModel.MakeSummaryVariantAsync(template.Id)));
        }

        MoreSummariesButton.ContextMenu = menu;
        menu.Open(MoreSummariesButton);
    }

    /// <summary>«Сохранить ▾» on «Итоги», «Транскрипт» and «Письмо»: the formats (MainViewModel.Export.cs); the tab is in Tag.</summary>
    private void ExportButton_OnClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not global::Avalonia.Controls.Button button || button.Tag is not string what)
        {
            return;
        }

        var menu = new global::Avalonia.Controls.ContextMenu { Placement = global::Avalonia.Controls.PlacementMode.Bottom };
        menu.Items.Add(new global::Avalonia.Controls.MenuItem { Header = _viewModel.L["ExportMenuTitle"], IsEnabled = false, FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (ReplioDesktop.ViewModels.ExportFormatOption option in _viewModel.ExportFormatsFor(what))
        {
            menu.Items.Add(CreateMenuItem(option.Title, () => _ = _viewModel.ExportAsync(what, option.Format)));
        }

        if (_viewModel.HasTelegramChats)
        {
            menu.Items.Add(new global::Avalonia.Controls.Separator());
            AddTelegramItems(menu, what);
        }

        if (what == ReplioDesktop.ViewModels.MainViewModel.ExportSummary && _viewModel.CrmDealTitleFor(_viewModel.SelectedSession) is { } deal && _viewModel.SelectedSession is { } session)
        {
            menu.Items.Add(new global::Avalonia.Controls.Separator());
            menu.Items.Add(CreateMenuItem(string.Format(_viewModel.L["CrmSendTo"], deal), () => _ = _viewModel.SendMeetingToCrmAsync(session.Id, quiet: false)));
        }

        button.ContextMenu = menu;
        menu.Open(button);
    }

    /// <summary>«В Telegram» on «Задачи», «Итоги дня» and «Отчёт» (Tag «tasks», «day», «report»): one chat gets it at once, else a pick.</summary>
    private void TelegramButton_OnClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not global::Avalonia.Controls.Button button || button.Tag is not string what || !_viewModel.HasTelegramChats)
        {
            return;
        }

        if (_viewModel.TelegramChats.Count == 1)
        {
            _ = _viewModel.ShareToTelegramAsync(what, _viewModel.TelegramChats[0]);
            return;
        }

        var menu = new global::Avalonia.Controls.ContextMenu { Placement = global::Avalonia.Controls.PlacementMode.Bottom };
        AddTelegramItems(menu, what);
        button.ContextMenu = menu;
        menu.Open(button);
    }

    private void AddTelegramItems(global::Avalonia.Controls.ContextMenu menu, string what)
    {
        menu.Items.Add(new global::Avalonia.Controls.MenuItem { Header = _viewModel.L["TelegramMenuTitle"], IsEnabled = false, FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (ReplioDesktop.Services.TelegramChat chat in _viewModel.TelegramChats.ToList())
        {
            menu.Items.Add(CreateMenuItem(chat.Display, () => _ = _viewModel.ShareToTelegramAsync(what, chat)));
        }
    }

    private void InitializeRecordingDropUi()
    {
        MoreSummariesButton.Click += (_, _) => ShowMoreSummariesMenu();
        DragDrop.SetAllowDrop(this, true);
        // Tunnel first: the overlay is shown again below only where nothing inside took the drag.
        AddHandler(DragDrop.DragEnterEvent, Window_OnPreviewDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, Window_OnPreviewDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragEnterEvent, Window_OnDragOver);
        AddHandler(DragDrop.DragOverEvent, Window_OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, Window_OnDragLeave);
        AddHandler(DragDrop.DropEvent, Window_OnDrop);
    }

    private static string[] DroppedRecordings(IDataObject data)
    {
        if (data.Contains(SessionDragFormat) || !data.Contains(DataFormats.Files))
        {
            return [];
        }

        return (data.GetFiles() ?? [])
            .Select(item => item.TryGetLocalPath())
            .OfType<string>()
            .Where(path => File.Exists(path) && MediaTranscriptionService.IsMedia(path))
            .ToArray();
    }

    private void Window_OnPreviewDragOver(object? sender, DragEventArgs e)
    {
        RecordingDropOverlay.IsVisible = false;
    }

    private void Window_OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled || DroppedRecordings(e.Data).Length == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        RecordingDropOverlay.IsVisible = true;
        e.Handled = true;
    }

    private void Window_OnDragLeave(object? sender, DragEventArgs e)
    {
        // Moving between elements raises DragLeave too: hide only when the pointer has left the window.
        var point = e.GetPosition(this);
        if (point.X <= 0 || point.Y <= 0 || point.X >= Bounds.Width || point.Y >= Bounds.Height)
        {
            RecordingDropOverlay.IsVisible = false;
        }
    }

    private void Window_OnDrop(object? sender, DragEventArgs e)
    {
        RecordingDropOverlay.IsVisible = false;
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
