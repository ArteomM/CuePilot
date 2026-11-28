using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ReplioDesktop.Models;

namespace ReplioDesktop;

/// <summary>«Кто говорит» in «Транскрипт»: the menu of the button and the «Кто это?» box (MainViewModel.Voices.cs).</summary>
public partial class MainWindow
{
    /// <summary>«Кто говорит ▾»: find the voices, or say how many people spoke.</summary>
    private void VoicesButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        menu.Items.Add(CreateMenuItem(_viewModel.L["VoicesAuto"], () => _viewModel.FindVoicesCommand.Execute(0)));
        menu.Items.Add(new Separator());
        for (int count = 2; count <= 6; count++)
        {
            int speakers = count;
            menu.Items.Add(CreateMenuItem(_viewModel.L["VoicesCount" + count], () => _viewModel.FindVoicesCommand.Execute(speakers)));
        }

        menu.IsOpen = true;
    }

    private void SpeakerHeader_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SessionTranscriptItem line } element || !_viewModel.BeginRenameSpeaker(line))
        {
            return;
        }

        SpeakerRenamePopup.PlacementTarget = element;
        SpeakerRenamePopup.IsOpen = true;
    }

    private void SpeakerRenamePopup_OnOpened(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SpeakerRenameBox.Focus();
            SpeakerRenameBox.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void SpeakerRenameBox_OnKeyDown(object sender, KeyEventArgs e)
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

    private void SpeakerSuggestion_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string name })
        {
            SpeakerRenamePopup.IsOpen = false;
            _viewModel.ApplyRenameSpeaker(name);
        }
    }

    private void SpeakerRenameSave_OnClick(object sender, RoutedEventArgs e)
    {
        SpeakerRenamePopup.IsOpen = false;
        _viewModel.ApplyRenameSpeaker();
    }

    private void SpeakerRenameCancel_OnClick(object sender, RoutedEventArgs e) => SpeakerRenamePopup.IsOpen = false;
}
