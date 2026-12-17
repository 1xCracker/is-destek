using System.Runtime.InteropServices;

namespace Client.Input;

/// <summary>
/// Low-level mouse and keyboard hooks on their own message-loop thread. They only observe: every event is
/// passed on unchanged. Events flagged as injected (our SendInput, including the supporter's remote input)
/// are ignored, so only the customer's physical input feeds <see cref="LocalInputPriority"/>.
/// Start once at app start and stop on exit. Nothing is logged and no key or position is kept.
/// </summary>
public sealed class LocalInputHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const uint LlmhfInjected = 0x01;   // MSLLHOOKSTRUCT.flags
    private const uint LlkhfInjected = 0x10;   // KBDLLHOOKSTRUCT.flags
    private const uint WmQuit = 0x0012;

    private readonly LocalInputPriority _priority;
    private readonly object _gate = new();
    private Thread? _thread;
    private uint _threadId;
    private bool _disposed;
    private volatile bool _installed;   // set before the start signal, so Start reads the real outcome

    // Kept as fields so the delegates are never collected while the hooks are installed.
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;

    public LocalInputHook(LocalInputPriority priority)
    {
        _priority = priority ?? throw new ArgumentNullException(nameof(priority));
        _mouseProc = MouseCallback;
        _keyboardProc = KeyboardCallback;
    }

    /// <summary>Starts the hook thread. Returns false if the hooks could not be installed (the session still works,
    /// but local input would not pause remote control).</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed || _thread is not null) return _thread is not null;
            var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() => RunMessageLoop(ready)) { IsBackground = true, Name = "LocalInputHook" };
            _thread = thread;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(5));
            if (!_installed) _thread = null;
            return _installed;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_thread is null) return;
            PostThreadMessage(_threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
            _thread.Join(TimeSpan.FromSeconds(2));
            _thread = null;
        }
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
    }

    private void RunMessageLoop(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        IntPtr mouse = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
        IntPtr keyboard = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, GetModuleHandle(null), 0);
        bool ok = mouse != IntPtr.Zero && keyboard != IntPtr.Zero;
        _installed = ok;
        ready.Set();
        try
        {
            if (ok)
                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0) { }   // hook callbacks run inside here
        }
        finally
        {
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
        }
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & LlmhfInjected) == 0) _priority.NoteLocalInput(DateTimeOffset.UtcNow);
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & LlkhfInjected) == 0) _priority.NoteLocalInput(DateTimeOffset.UtcNow);
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr extraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr extraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
