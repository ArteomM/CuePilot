namespace ReplioDesktop.Services;

/// <summary>
/// Watches which call apps hold the microphone (a platform probe, asked every two seconds off the UI thread). A call
/// starts when an app is seen twice in a row, so a quick microphone check does not count, and ends when it has been
/// gone for ten seconds, so a reconnect does not end it.
/// </summary>
public sealed class CallWatcher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private const int PollsToStart = 2;
    private const int PollsToEnd = 5;

    private readonly Func<IReadOnlyList<string>> _probe;
    private readonly Dictionary<string, int> _seen = [];
    private readonly Dictionary<string, int> _missing = [];
    private readonly HashSet<string> _active = [];
    private readonly object _sync = new();
    private CancellationTokenSource? _stop;
    private bool _probeFailed;

    public CallWatcher(Func<IReadOnlyList<string>> probe)
    {
        _probe = probe;
    }

    /// <summary>A call app took the microphone (raised on a worker thread).</summary>
    public event Action<string>? CallStarted;

    /// <summary>The call app let the microphone go (raised on a worker thread).</summary>
    public event Action<string>? CallEnded;

    public event Action<string>? Log;

    public bool IsRunning => _stop != null;

    public void Start()
    {
        if (_stop != null)
        {
            return;
        }

        var stop = new CancellationTokenSource();
        _stop = stop;
        _ = Task.Run(() => RunAsync(stop.Token));
    }

    public void Stop()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        lock (_sync)
        {
            _seen.Clear();
            _missing.Clear();
            _active.Clear();
        }
    }

    public void Dispose() => Stop();

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                IReadOnlyList<string> apps;
                try
                {
                    apps = _probe();
                    _probeFailed = false;
                }
                catch (Exception ex)
                {
                    if (!_probeFailed)
                    {
                        Log?.Invoke("[calls] Microphone check failed: " + ex.Message);
                        _probeFailed = true;
                    }

                    continue;
                }

                lock (_sync)
                {
                    if (!token.IsCancellationRequested)
                    {
                        Update(apps);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Update(IReadOnlyList<string> apps)
    {
        foreach (string app in apps)
        {
            _missing.Remove(app);
            if (_active.Contains(app))
            {
                continue;
            }

            int seen = _seen.GetValueOrDefault(app) + 1;
            if (seen < PollsToStart)
            {
                _seen[app] = seen;
                continue;
            }

            _seen.Remove(app);
            _active.Add(app);
            Log?.Invoke($"[calls] {app} took the microphone.");
            CallStarted?.Invoke(app);
        }

        foreach (string app in _seen.Keys.Where(app => !apps.Contains(app)).ToList())
        {
            _seen.Remove(app);
        }

        foreach (string app in _active.Where(app => !apps.Contains(app)).ToList())
        {
            int missing = _missing.GetValueOrDefault(app) + 1;
            if (missing < PollsToEnd)
            {
                _missing[app] = missing;
                continue;
            }

            _missing.Remove(app);
            _active.Remove(app);
            Log?.Invoke($"[calls] {app} let the microphone go.");
            CallEnded?.Invoke(app);
        }
    }
}
