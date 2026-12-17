using System.Drawing;
using System.Runtime.InteropServices;
using Shared;

namespace Client.Input;

/// <summary>LocalBusy: the customer is using their own mouse/keyboard, so remote input is paused (not an error).</summary>
public enum InjectionResult { Injected, NotAllowed, Blocked, Rejected, LocalBusy }

/// <summary>Details of a blocked injection; LastError is the Win32 error right after SendInput returned 0.</summary>
public sealed record InjectionBlockedInfo(InputEvent Event, int LastError);

/// <summary>
/// Injects remote input via SendInput. Refuses unless the caller-supplied live
/// consent check returns true at send time (re-read under the held-input gate). SendInput returning 0 (UAC /
/// secure desktop / UIPI) is reported as InjectionResult.Blocked and raises
/// <see cref="InjectionBlocked"/>; it never throws.
/// </summary>
public sealed class InputInjector
{
    private readonly Func<NativeInput[], (int Sent, int Error)> _send;
    private readonly LocalInputPriority _priority;

    public InputInjector() : this(Native.Send, LocalInputPriority.Shared) { }
    internal InputInjector(Func<NativeInput[], (int Sent, int Error)> send, LocalInputPriority? priority = null)
    {
        _send = send;
        _priority = priority ?? LocalInputPriority.Shared;
    }

    // HeldState: updated only by successful injections, cleared by ReleaseAll.
    private readonly object _heldGate = new();
    private readonly HashSet<int> _heldButtons = new();
    private readonly HashSet<(int Vk, bool Extended)> _heldKeys = new();

    private void TrackHeld(InputEvent e)
    {
        if (e.Kind == InputKind.MouseButton)
        {
            if (e.Down) _heldButtons.Add(e.Button); else _heldButtons.Remove(e.Button);
        }
        else if (e.Kind == InputKind.Key)
        {
            var k = (e.KeyCode, IsExtended(e));
            if (e.Down) _heldKeys.Add(k); else _heldKeys.Remove(k);
        }
    }

    public event Action<InjectionBlockedInfo>? InjectionBlocked;

    /// <summary>Maps normalized [0,65535] coordinates onto the monitor, in virtual-screen pixels.</summary>
    public static Point ToScreen(InputEvent e, Rectangle monitor)
    {
        long x = Math.Clamp(e.X, 0, InputEvent.NormMax);
        long y = Math.Clamp(e.Y, 0, InputEvent.NormMax);
        int px = monitor.X + (int)((x * monitor.Width + InputEvent.NormMax / 2) / InputEvent.NormMax);
        int py = monitor.Y + (int)((y * monitor.Height + InputEvent.NormMax / 2) / InputEvent.NormMax);
        return new Point(Math.Min(px, monitor.Right - 1), Math.Min(py, monitor.Bottom - 1));
    }

    public bool Inject(InputEvent e, Rectangle monitorBounds, Func<bool> isControlAllowed)
        => TryInject(e, monitorBounds, isControlAllowed) == InjectionResult.Injected;

    /// <summary>Number of mouse buttons and keys currently held down by injected input.</summary>
    internal int HeldCount { get { lock (_heldGate) return _heldButtons.Count + _heldKeys.Count; } }

    /// <summary>
    /// Sends the up event for every mouse button and key this injector pressed and has not released,
    /// then forgets them. Not gated by consent: it only releases. Returns the number of up events sent.
    /// Idempotent: a second call with nothing held sends nothing.
    /// </summary>
    public int ReleaseAll()
    {
        lock (_heldGate)
        {
            var ups = new List<NativeInput>();
            foreach (int b in _heldButtons)
                ups.AddRange(Build(new InputEvent(InputKind.MouseButton, 0, 0, b, 0, false), Rectangle.Empty));
            foreach (var (vk, ext) in _heldKeys)
                ups.AddRange(Build(new InputEvent(InputKind.Key, 0, 0, ext ? 1 : 0, vk, false), Rectangle.Empty));
            _heldButtons.Clear();
            _heldKeys.Clear();
            if (ups.Count == 0) return 0;
            // Nothing more can be done if this fails (secure desktop); the state is cleared regardless.
            try { _send(ups.ToArray()); } catch { }
            return ups.Count;
        }
    }

    /// <param name="isControlAllowed">
    /// Live consent check (e.g. <c>() =&gt; access.ControlAllowed</c>). It is read once early (cheap
    /// refusal) and again, authoritatively, inside the held-input gate immediately before SendInput.
    /// </param>
    public InjectionResult TryInject(InputEvent e, Rectangle monitorBounds, Func<bool> isControlAllowed)
    {
        ArgumentNullException.ThrowIfNull(isControlAllowed);
        if (!isControlAllowed()) return InjectionResult.NotAllowed;
        ArgumentNullException.ThrowIfNull(e);
        if (_priority.IsLocalBusy(DateTimeOffset.UtcNow)) { ReleaseAll(); return InjectionResult.LocalBusy; }
        var inputs = Build(e, monitorBounds);
        if (inputs.Length == 0) return InjectionResult.Rejected;
        int sent, err;
        // Guarantee: the consent check and the send happen under the same gate as ReleaseAll. If control
        // is already off when the gate is taken, nothing is sent. If control is revoked after the check
        // but while this send is in progress, the press is tracked here and released by the ReleaseAll
        // that the revoke triggers (it waits for this gate), so it is never left held.
        lock (_heldGate)
        {
            if (!isControlAllowed()) return InjectionResult.NotAllowed;
            // Authoritative local-priority check, under the same gate: the customer may have started moving
            // the mouse after the cheap check above. Anything held so far is released, never left down.
            if (_priority.IsLocalBusy(DateTimeOffset.UtcNow)) { ReleaseAll(); return InjectionResult.LocalBusy; }
            (sent, err) = _send(inputs);
            if (sent > 0) TrackHeld(e);
        }
        if (sent == 0)
        {
            try { InjectionBlocked?.Invoke(new InjectionBlockedInfo(e, err)); }
            catch { // a faulty handler must never break injection; nothing is logged (no key/screen content)
            }
            return InjectionResult.Blocked;
        }
        return InjectionResult.Injected;
    }

    internal static NativeInput[] Build(InputEvent e, Rectangle monitor)
    {
        switch (e.Kind)
        {
            case InputKind.MouseMove:
            {
                var p = ToScreen(e, monitor);
                int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77);
                int vw = Math.Max(1, GetSystemMetrics(78)), vh = Math.Max(1, GetSystemMetrics(79));
                int nx = (int)((long)(p.X - vx) * 65535 / Math.Max(1, vw - 1));
                int ny = (int)((long)(p.Y - vy) * 65535 / Math.Max(1, vh - 1));
                return [Mouse(nx, ny, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK)];
            }
            case InputKind.MouseButton:
            {
                uint flag = (e.Button, e.Down) switch
                {
                    (0, true) => MOUSEEVENTF_LEFTDOWN, (0, false) => MOUSEEVENTF_LEFTUP,
                    (1, true) => MOUSEEVENTF_RIGHTDOWN, (1, false) => MOUSEEVENTF_RIGHTUP,
                    (2, true) => MOUSEEVENTF_MIDDLEDOWN, (2, false) => MOUSEEVENTF_MIDDLEUP,
                    _ => 0
                };
                return flag == 0 ? [] : [Mouse(0, 0, 0, flag)];
            }
            case InputKind.Wheel:
                return [Mouse(0, 0, unchecked((uint)e.Button), MOUSEEVENTF_WHEEL)];
            case InputKind.Key:
                if (e.KeyCode is < 1 or > 254) return [];
                return [Key((ushort)e.KeyCode, 0, (e.Down ? 0 : KEYEVENTF_KEYUP) | (IsExtended(e) ? KEYEVENTF_EXTENDEDKEY : 0))];
            case InputKind.Text:
                if (e.KeyCode is < 1 or > 0xFFFF) return [];
                return
                [
                    Key(0, (ushort)e.KeyCode, KEYEVENTF_UNICODE),
                    Key(0, (ushort)e.KeyCode, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP)
                ];
            default: return [];
        }
    }

    private static NativeInput Mouse(int dx, int dy, uint data, uint flags) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MouseInput { dx = dx, dy = dy, mouseData = data, dwFlags = flags } }
    };

    private static NativeInput Key(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KeyInput { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x1, MOUSEEVENTF_LEFTDOWN = 0x2, MOUSEEVENTF_LEFTUP = 0x4,
        MOUSEEVENTF_RIGHTDOWN = 0x8, MOUSEEVENTF_RIGHTUP = 0x10, MOUSEEVENTF_MIDDLEDOWN = 0x20,
        MOUSEEVENTF_MIDDLEUP = 0x40, MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_VIRTUALDESK = 0x4000,
        MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;

    // Extended keys by VK; numpad Enter shares VK_RETURN, so Key events with Button==1 mean "extended".
    private static bool IsExtended(InputEvent e) => e.KeyCode switch
    {
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E => true,
        0xA3 or 0xA5 or 0x6F or 0x90 or 0x2C => true,
        0x0D => e.Button == 1,
        _ => false
    };

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private static class Native
    {
        public static (int, int) Send(NativeInput[] inputs)
        {
            int n = (int)SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
            return (n, n == 0 ? Marshal.GetLastWin32Error() : 0);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint n, NativeInput[] inputs, int size);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInput { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeyInput ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyInput { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }
}
