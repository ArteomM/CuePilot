using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using ReplioDesktop.ViewModels;

namespace Replio.Avalonia.Views;

/// <summary>
/// «Начать запись?» / «Звонок закончился»: one card at a time, top right under the menu bar where the Mac shows its
/// notifications. A question about a starting call goes away by itself after half a minute; the one about stopping
/// waits for an answer.
/// </summary>
public partial class CallPromptWindow : Window
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static CallPromptWindow? _current;

    private readonly DispatcherTimer? _timer;
    private bool _closed;

    public CallPromptWindow()
    {
        InitializeComponent();
    }

    private CallPromptWindow(CallPrompt prompt)
        : this()
    {
        TitleText.Text = prompt.Title;
        MessageText.Text = prompt.Text;
        PrimaryButton.Content = prompt.PrimaryText;
        SecondaryButton.Content = prompt.SecondaryText;
        PrimaryButton.Click += (_, _) => Answer(prompt.Primary);
        SecondaryButton.Click += (_, _) => Answer(prompt.Secondary);
        CloseButton.Click += (_, _) => Answer(prompt.Secondary);
        if (!prompt.Sticky)
        {
            _timer = new DispatcherTimer { Interval = Lifetime };
            _timer.Tick += (_, _) => CloseQuietly();
            _timer.Start();
        }

        SizeChanged += (_, _) => PlaceInCorner();
        Opened += (_, _) => PlaceInCorner();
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
    }

    public static void CloseCurrent() => _current?.CloseQuietly();

    private void PlaceInCorner()
    {
        Screen? screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null)
        {
            return;
        }

        PixelRect work = screen.WorkingArea;
        double scale = screen.Scaling;
        int width = (int)Math.Ceiling(Bounds.Width * scale);
        Position = new PixelPoint(work.Right - width - (int)(8 * scale), work.Y + (int)(8 * scale));
    }

    private void Answer(Action? action)
    {
        CloseQuietly();
        action?.Invoke();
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
}
