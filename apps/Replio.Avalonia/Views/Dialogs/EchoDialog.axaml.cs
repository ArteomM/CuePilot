using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using ReplioDesktop.Services;

namespace Replio.Avalonia.Views.Dialogs;

/// <summary>Replaces the system message box for confirmations and errors.</summary>
public partial class EchoDialog : Window
{
    private bool _result;
    private int _choice;

    public EchoDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) =>
        {
            _result = true;
            _choice = 1;
            Close();
        };
        CancelButton.Click += (_, _) =>
        {
            _choice = 2;
            Close();
        };
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        };
    }

    private EchoDialog(Window? owner, string title, string message)
        : this()
    {
        if (owner is not { IsVisible: true })
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
    }

    /// <summary>Asks a yes/no question; the confirm button is red for destructive actions.</summary>
    public static bool Confirm(Window? owner, LocalizationService l, string title, string message, bool destructive)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = destructive ? l["DialogDelete"] : l["DialogYes"];
        dialog.CancelButton.Content = l["DialogCancel"];
        if (destructive)
        {
            dialog.OkButton.Classes.Remove("accent");
            dialog.OkButton.Bind(BackgroundProperty, dialog.GetResourceObservable("EchoDangerSoftBrush"));
            dialog.OkButton.Bind(Button.BorderBrushProperty, dialog.GetResourceObservable("EchoDangerBorderBrush"));
            dialog.OkButton.Bind(ForegroundProperty, dialog.GetResourceObservable("EchoDangerTextBrush"));
            dialog.Marker.Bind(Shape.FillProperty, dialog.GetResourceObservable("EchoDangerTextBrush"));
        }

        ModalRunner.Run(dialog, owner);
        return dialog._result;
    }

    /// <summary>A question with its own confirm button text (for example «Открыть настройки»).</summary>
    public static bool Ask(Window? owner, LocalizationService l, string title, string message, string confirmText)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = confirmText;
        dialog.CancelButton.Content = l["DialogCancel"];
        ModalRunner.Run(dialog, owner);
        return dialog._result;
    }

    /// <summary>A question with two answers of its own: 1 = the first (accent), 2 = the second, 0 = closed without an answer.</summary>
    public static int Choose(Window? owner, string title, string message, string first, string second)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = first;
        dialog.CancelButton.Content = second;
        dialog.OkButton.IsDefault = false;
        dialog.CancelButton.IsCancel = false;
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                dialog._choice = 0;
                dialog.Close();
            }
        };
        ModalRunner.Run(dialog, owner);
        return dialog._choice;
    }

    public static void Notify(Window? owner, LocalizationService l, string title, string message, bool isError)
    {
        var dialog = new EchoDialog(owner, title, message);
        dialog.OkButton.Content = l["DialogOk"];
        dialog.CancelButton.IsVisible = false;
        if (isError)
        {
            dialog.Marker.Bind(Shape.FillProperty, dialog.GetResourceObservable("EchoDangerTextBrush"));
        }

        ModalRunner.Run(dialog, owner);
    }
}
