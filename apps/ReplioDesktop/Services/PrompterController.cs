using System.Diagnostics;

namespace ReplioDesktop.Services;

/// <summary>What the prompter key (or the «Держите и говорите» button, or Space in Replio's windows) did.</summary>
public enum PrompterInput
{
    /// <summary>The key went down.</summary>
    Press,

    /// <summary>The key came up.</summary>
    Release,

    /// <summary>Another key while it is held (Ctrl+C…): not a prompter phrase.</summary>
    Combo,

    /// <summary>Esc while it is held: the phrase is dropped.</summary>
    Cancel
}

public enum PrompterPhase
{
    Idle,

    /// <summary>The key is held: the call hears the room tone, Replio hears the phrase.</summary>
    Listening,

    /// <summary>Released after a real phrase: recognition and translation are on their way.</summary>
    Recognizing,

    /// <summary>A short press or a key combination: nothing was taken.</summary>
    Ignored,

    /// <summary>Esc or the end of the recording while the key was held.</summary>
    Cancelled
}

/// <summary>
/// The prompter's hold logic, the same on every platform. Press closes the gate of «Микрофон Replio» at once and starts
/// taking the phrase («prompter start» to DesktopCapture); release opens the gate and either has the phrase recognised
/// («prompter stop») or, for a press shorter than 250 ms or a key combination, gives the sound back to the transcript
/// («prompter ignore»). Esc drops it («prompter cancel»). Called on the key's own thread: nothing here waits for the UI.
/// </summary>
public sealed class PrompterController
{
    public const int MinHoldMilliseconds = 250;

    private readonly object _sync = new();
    private readonly Action<bool> _setGate;
    private readonly Action<string> _sendCapture;
    private bool _armed;
    private bool _holding;
    private bool _settled;
    private long _pressedAt;

    /// <param name="setGate">true closes the gate (room tone), false opens it (voice).</param>
    /// <param name="sendCapture">«start», «stop», «ignore» or «cancel» for DesktopCapture.</param>
    public PrompterController(Action<bool> setGate, Action<string> sendCapture)
    {
        _setGate = setGate;
        _sendCapture = sendCapture;
    }

    /// <summary>Raised on the thread that reported the key.</summary>
    public event Action<PrompterPhase>? PhaseChanged;

    public bool IsHolding
    {
        get
        {
            lock (_sync)
            {
                return _holding && !_settled;
            }
        }
    }

    /// <summary>On while the prompter is enabled and a recording runs. Turning it off mid-phrase drops the phrase.</summary>
    public bool IsArmed
    {
        get
        {
            lock (_sync)
            {
                return _armed;
            }
        }
        set
        {
            PrompterPhase? phase = null;
            lock (_sync)
            {
                _armed = value;
                if (!value && _holding)
                {
                    _holding = false;
                    if (!_settled)
                    {
                        _settled = true;
                        _setGate(false);
                        _sendCapture("cancel");
                        phase = PrompterPhase.Cancelled;
                    }
                }
            }

            Raise(phase);
        }
    }

    public void Handle(PrompterInput input)
    {
        PrompterPhase? phase = null;
        lock (_sync)
        {
            switch (input)
            {
                case PrompterInput.Press:
                    if (!_armed || _holding)
                    {
                        return;
                    }

                    _holding = true;
                    _settled = false;
                    _pressedAt = Stopwatch.GetTimestamp();
                    // The gate first: the first syllable must not reach the call.
                    _setGate(true);
                    _sendCapture("start");
                    phase = PrompterPhase.Listening;
                    break;

                case PrompterInput.Combo:
                case PrompterInput.Cancel:
                    if (!_holding || _settled)
                    {
                        return;
                    }

                    _settled = true;
                    _setGate(false);
                    _sendCapture(input == PrompterInput.Combo ? "ignore" : "cancel");
                    phase = input == PrompterInput.Combo ? PrompterPhase.Ignored : PrompterPhase.Cancelled;
                    break;

                case PrompterInput.Release:
                    if (!_holding)
                    {
                        return;
                    }

                    _holding = false;
                    if (_settled)
                    {
                        return;
                    }

                    _settled = true;
                    _setGate(false);
                    if (Stopwatch.GetElapsedTime(_pressedAt).TotalMilliseconds < MinHoldMilliseconds)
                    {
                        _sendCapture("ignore");
                        phase = PrompterPhase.Ignored;
                    }
                    else
                    {
                        _sendCapture("stop");
                        phase = PrompterPhase.Recognizing;
                    }

                    break;
            }
        }

        Raise(phase);
    }

    private void Raise(PrompterPhase? phase)
    {
        if (phase is { } value)
        {
            PhaseChanged?.Invoke(value);
        }
    }
}
