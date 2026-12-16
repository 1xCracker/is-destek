using Shared;

namespace Support.Viewer;

/// <summary>
/// What the supporter currently holds down on the remote machine (mouse buttons and keys), plus the last
/// normalized pointer position. The window uses it so that an up event is never sent without a down, and so
/// that losing mouse capture, losing focus or deactivating the window releases everything still held:
/// otherwise the customer's machine would be left with a stuck button or key. UI thread only.
/// </summary>
public sealed class HeldInput
{
    private readonly HashSet<int> _buttons = new();
    private readonly HashSet<int> _keys = new();
    private int _x, _y;

    public bool AnyButtonDown => _buttons.Count > 0;

    public void NoteMove(int x, int y) { _x = x; _y = y; }

    public InputEvent ButtonDown(int button, int x, int y)
    {
        NoteMove(x, y);
        _buttons.Add(button);
        return new InputEvent(InputKind.MouseButton, x, y, button, 0, true);
    }

    /// <summary>The up event, or null when that button is not held (nothing to send).</summary>
    public InputEvent? ButtonUp(int button, int x, int y)
    {
        NoteMove(x, y);
        return _buttons.Remove(button) ? new InputEvent(InputKind.MouseButton, x, y, button, 0, false) : null;
    }

    public InputEvent KeyDown(int vk)
    {
        _keys.Add(vk);
        return new InputEvent(InputKind.Key, 0, 0, 0, vk, true);
    }

    /// <summary>The up event, or null when that key is not held (nothing to send).</summary>
    public InputEvent? KeyUp(int vk)
        => _keys.Remove(vk) ? new InputEvent(InputKind.Key, 0, 0, 0, vk, false) : null;

    /// <summary>Up events for every held button, at the last known position; the set is cleared.</summary>
    public IReadOnlyList<InputEvent> ReleaseButtons()
    {
        var ups = _buttons.Select(b => new InputEvent(InputKind.MouseButton, _x, _y, b, 0, false)).ToList();
        _buttons.Clear();
        return ups;
    }

    /// <summary>Up events for every held key; the set is cleared.</summary>
    public IReadOnlyList<InputEvent> ReleaseKeys()
    {
        var ups = _keys.Select(vk => new InputEvent(InputKind.Key, 0, 0, 0, vk, false)).ToList();
        _keys.Clear();
        return ups;
    }

    /// <summary>Forgets everything without producing events (control is gone; nothing can be sent).</summary>
    public void Clear()
    {
        _buttons.Clear();
        _keys.Clear();
    }
}
