using System.Windows;
using System.Windows.Threading;
using ReplioDesktop.ViewModels;

namespace ReplioDesktop.Views;

/// <summary>
/// «Начать запись?» / «Звонок закончился»: one card at a time, bottom right above the taskbar. A question about a
/// starting call goes away by itself after half a minute; the one about stopping waits for an answer.
/// </summary>
public partial class CallPromptWindow : Window
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static CallPromptWindow? _current;

    private readonly CallPrompt _prompt;
    private readonly DispatcherTimer? _timer;
    private bool _closed;

    private CallPromptWindow(CallPrompt prompt)
    {
        InitializeComponent();
        _prompt = prompt;
        TitleText.Text = prompt.Title;
        MessageText.Text = prompt.Text;
        PrimaryButton.Content = prompt.PrimaryText;
        SecondaryButton.Content = prompt.SecondaryText;
        if (!prompt.Sticky)
        {
            _timer = new DispatcherTimer { Interval = Lifetime };
            _timer.Tick += (_, _) => CloseQuietly();
            _timer.Start();
        }

        SizeChanged += (_, _) => PlaceInCorner();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer?.Stop();
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };
    }

    public static void ShowPrompt(CallPrompt prompt)
    {
        _current?.CloseQuietly();
        _current = new CallPromptWindow(prompt);
        _current.Show();
        _current.PlaceInCorner();
    }

    public static void CloseCurrent() => _current?.CloseQuietly();

    private void PlaceInCorner()
    {
        Rect work = SystemParameters.WorkArea;
        Left = work.Right - ActualWidth - 8;
        Top = work.Bottom - ActualHeight - 8;
    }

    private void CloseQuietly()
    {
        _timer?.Stop();
        if (!_closed)
        {
            _closed = true;
            Close();
        }
    }

    private void PrimaryButton_OnClick(object sender, RoutedEventArgs e)
    {
        CloseQuietly();
        _prompt.Primary();
    }

    private void SecondaryButton_OnClick(object sender, RoutedEventArgs e)
    {
        CloseQuietly();
        _prompt.Secondary?.Invoke();
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        CloseQuietly();
        _prompt.Secondary?.Invoke();
    }
}
