using System.Runtime.InteropServices;

namespace NetAnything.UiHost;

/// <summary>
/// Gives the front back whenever the app takes it by itself. The app starts without the front, but a process started
/// from the window in use may still bring a window forward later (a dialog it shows); what is typed on this machine
/// then would go into the app. Actions that need the app in front say so with <see cref="Allow"/>.
/// </summary>
internal sealed class FrontGuard
{
    private readonly int _root;
    private readonly Thread _thread;
    private IntPtr _userFront;
    private volatile int _allowed;

    // The delegate is kept alive for as long as the hook is set.
    private readonly WinEventProc _onForeground;
    private readonly Pace _pace = new(10, TimeSpan.FromSeconds(1));

    private sealed class Pace(int most, TimeSpan per)
    {
        private readonly Queue<DateTime> _times = new();

        public bool Take()
        {
            var now = DateTime.UtcNow;
            while (_times.Count > 0 && now - _times.Peek() > per)
            {
                _times.Dequeue();
            }

            if (_times.Count >= most)
            {
                return false;
            }

            _times.Enqueue(now);
            return true;
        }
    }

    public FrontGuard(int root, IntPtr userFront)
    {
        _root = root;
        _userFront = userFront;
        _onForeground = OnForeground;
        _thread = new Thread(Run) { IsBackground = true, Name = "front guard" };
        _thread.Start();
    }

    /// <summary>While the returned object lives, the app may be in front.</summary>
    public IDisposable Allow()
    {
        Interlocked.Increment(ref _allowed);
        return new Allowance(this);
    }

    private sealed class Allowance(FrontGuard guard) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref guard._allowed);
            }
        }
    }

    private void Run()
    {
        var hook = SetWinEventHook(ForegroundEvent, ForegroundEvent, IntPtr.Zero, _onForeground, 0, 0, OutOfContext);
        try
        {
            // Out-of-context events arrive through this thread's message queue.
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            UnhookWinEvent(hook);
        }
    }

    private void OnForeground(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (window == IntPtr.Zero)
        {
            return;
        }

        var appThread = GetWindowThreadProcessId(window, out var process);
        var tree = ProcessTree.Of(_root);
        if (!tree.Contains((int)process))
        {
            // The user moved on to another window: that is the one to give the front back to. A window already gone
            // or not shown (the task switcher) is not one to go back to.
            if (process != 0 && IsWindowVisible(window))
            {
                _userFront = window;
            }

            return;
        }

        // Events arrive late: act only if the app is still in front and it was not meant to be, and not against an app
        // that keeps taking the front back (at most ten times a second).
        GetWindowThreadProcessId(GetForegroundWindow(), out var front);
        if (_allowed > 0 || !IsWindow(_userFront) || !tree.Contains((int)front) || !_pace.Take())
        {
            return;
        }

        // Attached to the input of the thread in front, this thread may set the front without a key press.
        var current = GetCurrentThreadId();
        var attached = AttachThreadInput(current, appThread, true);
        try
        {
            SetForegroundWindow(_userFront);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(current, appThread, false);
            }
        }
    }

    private const uint ForegroundEvent = 0x0003;
    private const uint OutOfContext = 0x0000;

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint to, bool doAttach);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
}
