namespace Client.Session;

public enum AccessKind { View, Control }

/// <summary>
/// What the customer has allowed in the current session. View and control are tracked
/// separately; both start false and only <see cref="Grant"/> (driven by the consent window)
/// turns them on. <see cref="Close"/> ends the state for good: every later grant is ignored,
/// so a late consent result can never re-open access after a disconnect.
/// Thread-safe: read from the network loop, written from the UI thread.
/// </summary>
public sealed class AccessState
{
    private readonly object _gate = new();
    private volatile bool _view;
    private volatile bool _control;
    private volatile bool _closed;

    public bool ViewAllowed => _view;

    /// <summary>Read this at the moment of use; never cache it.</summary>
    public bool ControlAllowed => _control;

    public bool IsClosed => _closed;

    /// <summary>Raised after any change. Handlers must not throw; exceptions are swallowed.</summary>
    public event Action? Changed;

    /// <summary>Internal: only the consent flow (ConsentDecision.ApplyTo) may grant.</summary>
    internal void Grant(AccessKind kind)
    {
        if (kind is not (AccessKind.View or AccessKind.Control))
            throw new ArgumentOutOfRangeException(nameof(kind));
        lock (_gate)
        {
            if (_closed) return;
            if (kind == AccessKind.View) _view = true;
            else _control = true;
        }
        RaiseChanged();
    }

    public void Revoke(AccessKind kind)
    {
        if (kind is not (AccessKind.View or AccessKind.Control))
            throw new ArgumentOutOfRangeException(nameof(kind));
        lock (_gate)
        {
            // Control without view is none (ConsentDecision invariant): revoking view also revokes control.
            if (kind == AccessKind.View) { _control = false; _view = false; }
            else _control = false;
        }
        RaiseChanged();
    }

    public void RevokeAll()
    {
        lock (_gate)
        {
            // Control first: there is never a moment where control is on and view was just cleared.
            _control = false;
            _view = false;
        }
        RaiseChanged();
    }

    /// <summary>Revokes everything and refuses all future grants (session over).</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _control = false;
            _view = false;
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch { /* a UI handler must never stop access from being cleared */ }
    }
}

/// <summary>
/// The customer's answer in the consent window. The default value grants nothing.
/// Control is granted only when the user ticked control, ticked view, and confirmed.
/// </summary>
public readonly record struct ConsentDecision(bool View, bool Control)
{
    public static ConsentDecision None => default;

    public static ConsentDecision FromUser(bool viewChecked, bool controlChecked, bool confirmed)
    {
        if (!confirmed || !viewChecked) return None;
        return new ConsentDecision(true, controlChecked);
    }

    /// <summary>Control without view is meaningless and is treated as no consent at all.</summary>
    public bool GrantsAnything => View;

    internal void ApplyTo(AccessState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!View) return;   // Control=true with View=false is treated as None
        state.Grant(AccessKind.View);
        if (Control) state.Grant(AccessKind.Control);
    }
}
