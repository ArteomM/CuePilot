using System.Windows;
using System.Windows.Input;
using ReplioDesktop.Services;

namespace ReplioDesktop.Views;

/// <summary>Replaces the system MessageBox for confirmations and errors.</summary>
public partial class EchoDialog : Window
{
    private EchoDialog(Window? owner, string title, string message)
    {
        InitializeComponent();
        if (owner != null && owner.IsVisible)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ScreenShareProtection.Track(this);
    }

    /// <summary>Asks a yes/no question; the confirm button is red for destructive actions.</summary>
    public static bool Confirm(Window? owner, LocalizationService l, string title, string message, bool destructive)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = destructive ? l["DialogDelete"] : l["DialogYes"];
        dialog.CancelButton.Content = l["DialogCancel"];
        if (destructive)
        {
            dialog.OkButton.Style = (Style)dialog.FindResource("EchoButtonStyle");
            dialog.OkButton.SetResourceReference(BackgroundProperty, "EchoDangerSoftBrush");
            dialog.OkButton.SetResourceReference(BorderBrushProperty, "EchoDangerBorderBrush");
            dialog.OkButton.SetResourceReference(ForegroundProperty, "EchoDangerTextBrush");
            dialog.Marker.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "EchoDangerTextBrush");
        }

        return dialog.ShowDialog() == true;
    }

    /// <summary>A question with two answers of its own: 1 = the first (accent), 2 = the second, 0 = closed without an answer.</summary>
    public static int Choose(Window? owner, string title, string message, string first, string second)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = first;
        dialog.CancelButton.Content = second;
        // Neither Enter nor Esc picks an answer by itself: Esc closes the question without one.
        dialog.OkButton.IsDefault = false;
        dialog.CancelButton.IsCancel = false;
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                dialog._choice = 0;
                dialog.Close();
            }
        };
        dialog.ShowDialog();
        return dialog._choice;
    }

    private int _choice;

    public static void Notify(Window? owner, LocalizationService l, string title, string message, bool isError)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = l["DialogOk"];
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        if (isError)
        {
            dialog.Marker.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "EchoDangerTextBrush");
        }

        dialog.ShowDialog();
    }

    private void OkButton_OnClick(object sender, RoutedEventArgs e)
    {
        _choice = 1;
        DialogResult = true;
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        _choice = 2;
        DialogResult = false;
    }

    private void Window_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
