using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ReplioDesktop.Services;

/// <summary>
/// The prompter key on Windows. RegisterHotKey never says when a key is released, so this is a low-level keyboard hook
/// (WH_KEYBOARD_LL) on a thread of its own with its own message loop. The hook callback only queues the event and returns
/// at once (Windows drops a hook that is slow); a worker thread hands the events to the prompter.
/// • Modifiers (right Ctrl, Alt, Shift) are never swallowed: Ctrl+C and the like keep working everywhere.
/// • Any other key chosen (F8, Pause…) is swallowed, and only while the hook is installed (prompter on, recording).
/// • Esc while the key is held is swallowed (right Ctrl+Esc would open Start) and cancels the phrase; another
///   non-modifier key means a key combination, not a phrase.
/// • A release that never arrives (Win+L, a UAC prompt) is caught by polling the key state, so the gate cannot stay closed.
/// Installed only while the prompter is armed (MainViewModel.IsPrompterArmed). Excluded from the Avalonia build.
/// </summary>
public sealed class PrompterKeyHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint WmQuit = 0x0012;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;
    private const int VkEscape = 0x1B;
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(90);

    private readonly Action<PrompterInput> _sink;
    private readonly object _sync = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private BlockingCollection<PrompterInput>? _queue;
    private Thread? _worker;
    private LowLevelKeyboardProc? _proc;
    private IntPtr _hook;
    private volatile int _vk;
    private volatile bool _swallow;
    private volatile bool _down;

    public PrompterKeyHook(Action<PrompterInput> sink)
    {
        _sink = sink;
    }

    /// <summary>Error of the last <see cref="Start"/>, empty when the hook is in place.</summary>
    public string LastError { get; private set; } = string.Empty;

    public bool IsRunning => _hookThread != null;

    /// <summary>«RightCtrl», «F8»…: the virtual key and whether it is a modifier (never swallowed).</summary>
    public static bool TryGetKey(string code, out int vk, out bool modifier)
    {
        modifier = false;
        vk = code switch
        {
            "RightCtrl" => 0xA3,
            "RightAlt" => 0xA5,
            "RightShift" => 0xA1,
            "CapsLock" => 0x14,
            "F7" => 0x76,
            "F8" => 0x77,
            "F9" => 0x78,
            "Pause" => 0x13,
            "ScrollLock" => 0x91,
            _ => 0
        };
        modifier = vk is 0xA3 or 0xA5 or 0xA1;
        return vk != 0;
    }

    /// <summary>Installs the hook for this key (or moves it to another key). Returns quickly; false when Windows refused.</summary>
    public bool Start(string code)
    {
        if (!TryGetKey(code, out int vk, out bool modifier))
        {
            TryGetKey("RightCtrl", out vk, out modifier);
        }

        lock (_sync)
        {
            _vk = vk;
            _swallow = !modifier;
            if (_hookThread != null)
            {
                return true;
            }

            _down = false;
            _queue = new BlockingCollection<PrompterInput>();
            BlockingCollection<PrompterInput> queue = _queue;
            _worker = new Thread(() => Work(queue)) { IsBackground = true, Name = "prompter-key-worker" };
            _worker.Start();

            using var ready = new ManualResetEventSlim(false);
            bool installed = false;
            _proc = HookProc;
            _hookThread = new Thread(() =>
            {
                _hookThreadId = GetCurrentThreadId();
                _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
                installed = _hook != IntPtr.Zero;
                LastError = installed ? string.Empty : new Win32Exception(Marshal.GetLastWin32Error()).Message;
                ready.Set();
                if (!installed)
                {
                    return;
                }

                while (GetMessage(out Msg message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }

                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            })
            {
                IsBackground = true,
                Name = "prompter-key-hook"
            };
            _hookThread.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
            if (!installed)
            {
                StopLocked();
                return false;
            }

            return true;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopLocked();
        }
    }

    public void Dispose() => Stop();

    private void StopLocked()
    {
        Thread? hookThread = _hookThread;
        _hookThread = null;
        if (hookThread != null && _hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            hookThread.Join(1000);
        }

        _hookThreadId = 0;
        if (_down && _queue != null)
        {
            // Unhooked with the key down: the prompter must not keep the gate closed.
            _down = false;
            Post(_queue, PrompterInput.Release);
        }

        _queue?.CompleteAdding();
        _queue = null;
        _worker = null;
    }

    /// <summary>Runs on the hook thread: decides in microseconds and never waits for anything.</summary>
    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int message = wParam.ToInt32();
            if (message is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
            {
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                bool up = (data.Flags & LlkhfUp) != 0;
                bool injected = (data.Flags & LlkhfInjected) != 0;
                int vk = (int)data.VkCode;
                BlockingCollection<PrompterInput>? queue = _queue;
                if (!injected && queue != null && !queue.IsAddingCompleted)
                {
                    if (vk == _vk)
                    {
                        if (!up && !_down)
                        {
                            _down = true;
                            Post(queue, PrompterInput.Press);
                        }
                        else if (up && _down)
                        {
                            _down = false;
                            Post(queue, PrompterInput.Release);
                        }

                        if (_swallow)
                        {
                            return 1;
                        }
                    }
                    else if (_down && !up)
                    {
                        if (vk == VkEscape)
                        {
                            Post(queue, PrompterInput.Cancel);
                            return 1;
                        }

                        if (!IsModifier(vk))
                        {
                            Post(queue, PrompterInput.Combo);
                        }
                    }
                }
            }
        }

        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private static void Post(BlockingCollection<PrompterInput> queue, PrompterInput input)
    {
        try
        {
            queue.TryAdd(input);
        }
        catch (InvalidOperationException)
        {
            // Stopped in the meantime.
        }
    }

    /// <summary>Hands the events to the prompter; while the key is held, checks that it really still is.</summary>
    private void Work(BlockingCollection<PrompterInput> queue)
    {
        DateTime pressedAt = DateTime.MinValue;
        try
        {
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out PrompterInput input, 200))
                {
                    if (input == PrompterInput.Press)
                    {
                        pressedAt = DateTime.UtcNow;
                    }

                    Deliver(input);
                    continue;
                }

                if (!_down)
                {
                    continue;
                }

                // A swallowed key never reaches the key state, so only modifiers are polled; the time limit covers both.
                bool lost = !_swallow && (GetAsyncKeyState(_vk) & 0x8000) == 0;
                if (lost || DateTime.UtcNow - pressedAt > MaxHold)
                {
                    _down = false;
                    Deliver(PrompterInput.Release);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // The queue was completed while waiting.
        }
    }

    private void Deliver(PrompterInput input)
    {
        try
        {
            _sink(input);
        }
        catch (Exception)
        {
            // The prompter logs its own problems; the key thread must survive anything.
        }
    }

    private static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C or 0x14;

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
