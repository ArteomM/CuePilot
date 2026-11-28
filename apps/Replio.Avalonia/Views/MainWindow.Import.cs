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
    private void InitializeRecordingDropUi()
    {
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
