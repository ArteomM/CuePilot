using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ReplioDesktop.Models;

namespace Replio.Avalonia.Views;

/// <summary>«Кто говорит» in «Транскрипт»: the menu of the button and the «Кто это?» box (MainViewModel.Voices.cs).</summary>
public partial class MainWindow
{
    /// <summary>«Кто говорит ▾»: find the voices, or say how many people spoke.</summary>
    private void VoicesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.Items.Add(CreateMenuItem(_viewModel.L["VoicesAuto"], () => _viewModel.FindVoicesCommand.Execute(0)));
        menu.Items.Add(new Separator());
        for (int count = 2; count <= 6; count++)
        {
            int speakers = count;
            menu.Items.Add(CreateMenuItem(_viewModel.L["VoicesCount" + count], () => _viewModel.FindVoicesCommand.Execute(speakers)));
        }

        button.ContextMenu = menu;
        menu.Open(button);
    }

    private void SpeakerHeader_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SessionTranscriptItem line } control || !_viewModel.BeginRenameSpeaker(line))
        {
            return;
        }

        SpeakerRenamePopup.PlacementTarget = control;
        SpeakerRenamePopup.IsOpen = true;
        Dispatcher.UIThread.Post(() =>
        {
            SpeakerRenameBox.Focus();
            SpeakerRenameBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void SpeakerRenameBox_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SpeakerRenameSave_OnClick(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SpeakerRenamePopup.IsOpen = false;
        }
    }

    private void SpeakerSuggestion_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string name })
        {
            SpeakerRenamePopup.IsOpen = false;
            _viewModel.ApplyRenameSpeaker(name);
        }
    }

    private void SpeakerRenameSave_OnClick(object? sender, RoutedEventArgs e)
    {
        SpeakerRenamePopup.IsOpen = false;
        _viewModel.ApplyRenameSpeaker();
    }

    private void SpeakerRenameCancel_OnClick(object? sender, RoutedEventArgs e) => SpeakerRenamePopup.IsOpen = false;
}
