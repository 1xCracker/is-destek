using Shared;

namespace Client.Session;

public enum CodePhase
{
    /// <summary>Nothing running (before Start, or after Shutdown).</summary>
    Idle,
    /// <summary>A fresh code is being generated locally (transient).</summary>
    Generating,
    /// <summary>The session runs (hash, Create) but the relay has not answered Created yet. Nothing is shown.</summary>
    WaitingForCreated,
    /// <summary>Created arrived: the code and its countdown are on screen.</summary>
    Showing,
    /// <summary>A supporter joined (SPAKE2 / consent pending). The code is consumed and hidden; no rollover.</summary>
    Pairing,
    /// <summary>The customer granted access. No rollover.</summary>
    Active,
    /// <summary>The session finished; a new code is started at once (transient).</summary>
    Ended,
    /// <summary>The code could not be registered (Created timeout or early failure). Waits for <see cref="CodeLifecycle.Retry"/>.</summary>
    Failed,
}

/// <summary>Why the machine is Failed: no Created in time, the session ended before Created (relay unreachable or
/// refused), the relay connection ended while the code was shown, or no usable code could be generated.</summary>
public enum CodeFailure { None, CreatedTimeout, RegistrationFailed, SessionEnded, CodeGenerationFailed }

/// <summary>Runs one <see cref="ClientSession"/> per attempt. Implemented by the main window.</summary>
public interface ICodeSessionHost
{
    /// <summary>Start a session for <paramref name="code"/>. Its events must be reported back with <paramref name="attempt"/>.</summary>
    void Launch(long attempt, string code);

    /// <summary>Disconnect the session of <paramref name="attempt"/> (no-op if it already ended).</summary>
    void Stop(long attempt);
}

/// <summary>
/// Host-side session-code lifecycle (Task 9, Rulings D, H, I):
/// idle -> generating -> waiting-for-Created -> showing(countdown) -> pairing/active -> ended -> new code.
/// The code is shown only after the relay's Created for the current attempt; if Created does not arrive within
/// <see cref="CreatedTimeout"/> the attempt is stopped and nothing is shown. A shown code is replaced by a new one
/// after <see cref="CodeLifetime"/>, and after a session ends. Pairing/Active never roll over.
/// Every event carries the attempt number it belongs to; events of any other attempt are ignored, so a stopped
/// session can never put its (old) code back on screen.
/// Not thread-safe: call every member from one thread (the UI thread).
/// </summary>
public sealed class CodeLifecycle
{
    /// <summary>Lifetime of a code at the relay (RelayHub.DefaultTtl), counted from the relay receiving Create.</summary>
    public static readonly TimeSpan RelayCodeTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How much earlier than the relay the client retires a code. The client clock starts at Created, which is
    /// later than the relay's (Create receipt) by up to <see cref="CreatedTimeout"/>; the margin covers that plus
    /// slack, so the client always rolls over before the relay expires the code and no supporter is left typing
    /// a code that the relay has already dropped.
    /// </summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(15);

    /// <summary>Displayed lifetime of a code on the client: 4:45.</summary>
    public static readonly TimeSpan CodeLifetime = RelayCodeTtl - ExpiryMargin;

    public static readonly TimeSpan CreatedTimeout = TimeSpan.FromSeconds(10);

    private readonly ICodeSessionHost _host;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string> _generate;
    private long _attempt;
    private bool _running;        // the current attempt has a live session that has not reported Ended
    private bool _shutDown;
    private string? _code;        // raw code of the current attempt; exposed only while Showing
    private string? _previousCode;
    private DateTimeOffset _launchedAt;
    private DateTimeOffset _expiresAt;

    public CodeLifecycle(ICodeSessionHost host, Func<DateTimeOffset> now, Func<string>? generate = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _generate = generate ?? SessionCode.Generate;
    }

    public CodePhase Phase { get; private set; } = CodePhase.Idle;

    public CodeFailure Failure { get; private set; }

    /// <summary>Reason of the last session end of a current attempt, or None. Cleared when a fresh code is shown.</summary>
    public SessionEndReason LastEndReason { get; private set; }

    /// <summary>True while the code on screen (or being prepared) replaces one whose session with a supporter just ended.</summary>
    public bool NewCodeAfterSession { get; private set; }

    /// <summary>The 4-4-4 display form, only while <see cref="CodePhase.Showing"/>.</summary>
    public string? DisplayCode => Phase == CodePhase.Showing && _code is not null ? SessionCode.FormatForDisplay(_code) : null;

    /// <summary>Time left on the shown code, only while <see cref="CodePhase.Showing"/>.</summary>
    public TimeSpan? Remaining
    {
        get
        {
            if (Phase != CodePhase.Showing) return null;
            var left = _expiresAt - _now();
            return left < TimeSpan.Zero ? TimeSpan.Zero : left;
        }
    }

    public event Action? Changed;

    /// <summary>Begin with a new code. Ignored unless Idle (never twice, never during a session) or after Shutdown.</summary>
    public void Start()
    {
        if (_shutDown || Phase != CodePhase.Idle) return;
        Begin();
    }

    /// <summary>After a failure, run the whole sequence again with a new code.</summary>
    public void Retry()
    {
        if (_shutDown || Phase != CodePhase.Failed) return;
        Begin();
    }

    public void OnCodeReady(long attempt)
    {
        if (!IsCurrent(attempt) || Phase != CodePhase.WaitingForCreated) return;
        _expiresAt = _now() + CodeLifetime;
        LastEndReason = SessionEndReason.None;   // an old end reason never sits under a fresh code
        SetPhase(CodePhase.Showing);
    }

    public void OnSessionState(long attempt, ClientSessionState state)
    {
        if (!IsCurrent(attempt)) return;
        switch (state)
        {
            case ClientSessionState.Securing or ClientSessionState.AwaitingConsent
                when Phase is CodePhase.Showing or CodePhase.WaitingForCreated:
                ForgetCode();
                SetPhase(CodePhase.Pairing);
                break;
            case ClientSessionState.Active when Phase is CodePhase.Pairing or CodePhase.Showing:
                ForgetCode();
                SetPhase(CodePhase.Active);
                break;
        }
    }

    public void OnSessionEnded(long attempt, SessionEndReason reason)
    {
        if (!IsCurrent(attempt) || !_running) return;
        _running = false;
        LastEndReason = reason;
        var was = Phase;
        ForgetCode();

        bool hadPeer = was is CodePhase.Pairing or CodePhase.Active;
        // The relay ends an expired host room with a plain close, not an "Expired" error, so an end while
        // showing a code that is within ExpiryMargin of its client expiry is treated as expiry and rolls over.
        bool nearExpiry = was == CodePhase.Showing
            && (reason == SessionEndReason.CodeExpired || _expiresAt - _now() <= ExpiryMargin);
        if (hadPeer || nearExpiry)
        {
            SetPhase(CodePhase.Ended);
            Begin(afterSession: hadPeer);
        }
        else
        {
            // Before Created, or the relay connection broke while showing: no automatic loop.
            Failure = was == CodePhase.WaitingForCreated ? CodeFailure.RegistrationFailed : CodeFailure.SessionEnded;
            SetPhase(CodePhase.Failed);
        }
    }

    /// <summary>Call periodically (UI timer). Enforces the Created timeout and the rollover at CodeLifetime (4:45, before the relay TTL).</summary>
    public void Tick()
    {
        if (_shutDown) return;
        var now = _now();
        if (Phase == CodePhase.WaitingForCreated && now - _launchedAt >= CreatedTimeout)
        {
            StopCurrent();
            ForgetCode();
            Failure = CodeFailure.CreatedTimeout;
            SetPhase(CodePhase.Failed);
        }
        else if (Phase == CodePhase.Showing && now >= _expiresAt)
        {
            StopCurrent();
            Begin();
        }
        else if (Phase == CodePhase.Showing)
        {
            Changed?.Invoke();   // countdown refresh
        }
    }

    /// <summary>App exit: disconnect the current session and ignore everything afterwards.</summary>
    public void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        StopCurrent();
        ForgetCode();
        _previousCode = null;
        SetPhase(CodePhase.Idle);
    }

    private void Begin(bool afterSession = false)
    {
        NewCodeAfterSession = afterSession;
        if (!afterSession) LastEndReason = SessionEndReason.None;
        Failure = CodeFailure.None;
        SetPhase(CodePhase.Generating);

        string? code;
        try
        {
            code = _generate();
            if (code == _previousCode) code = _generate();   // a shown code is never handed out again
        }
        catch (Exception) { code = null; }
        if (code is null || !SessionCode.IsValidFormat(code) || code == _previousCode)
        {
            // Never throw into the dispatcher: fail visibly, show no code, allow Retry.
            _code = null;
            NewCodeAfterSession = false;
            Failure = CodeFailure.CodeGenerationFailed;
            SetPhase(CodePhase.Failed);
            return;
        }

        _attempt++;
        _code = code;
        _previousCode = code;
        _launchedAt = _now();
        _running = true;
        SetPhase(CodePhase.WaitingForCreated);
        _host.Launch(_attempt, code);
    }

    private void StopCurrent()
    {
        if (!_running) return;
        _running = false;
        _host.Stop(_attempt);
    }

    private void ForgetCode() => _code = null;

    private bool IsCurrent(long attempt) => !_shutDown && attempt == _attempt && _attempt != 0;

    private void SetPhase(CodePhase p)
    {
        Phase = p;
        Changed?.Invoke();
    }
}
