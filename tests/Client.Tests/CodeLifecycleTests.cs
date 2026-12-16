using Client.Session;
using Shared;

namespace Client.Tests;

/// <summary>
/// The host-side code lifecycle (Task 9): idle -> generating -> waiting-for-Created -> showing(countdown)
/// -> pairing/active -> ended -> new code. Driven with a manual clock and a recording session host.
/// </summary>
public class CodeLifecycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    private sealed class FakeHost : ICodeSessionHost
    {
        public readonly List<(long Attempt, string Code)> Launched = new();
        public readonly List<long> Stopped = new();
        public void Launch(long attempt, string code) => Launched.Add((attempt, code));
        public void Stop(long attempt) => Stopped.Add(attempt);
        public (long Attempt, string Code) Last => Launched[^1];
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = T0;
        public readonly FakeHost Host = new();
        public readonly CodeLifecycle Life;
        public readonly List<CodePhase> Phases = new();

        public Rig(Func<string>? generate = null)
        {
            Life = new CodeLifecycle(Host, () => Now, generate);
            Life.Changed += () => Phases.Add(Life.Phase);
        }

        public void Advance(TimeSpan by) { Now += by; Life.Tick(); }

        /// <summary>Start and let the relay acknowledge: the code is on screen.</summary>
        public (long Attempt, string Code) StartShowing()
        {
            Life.Start();
            var l = Host.Last;
            Life.OnCodeReady(l.Attempt);
            return l;
        }
    }

    [Fact]
    public void Constants_match_the_rulings()
    {
        Assert.Equal(TimeSpan.FromSeconds(285), CodeLifecycle.CodeLifetime);
        Assert.Equal(TimeSpan.FromSeconds(15), CodeLifecycle.ExpiryMargin);
        Assert.Equal(TimeSpan.FromSeconds(10), CodeLifecycle.CreatedTimeout);
    }

    [Fact]
    public void Client_expiry_is_strictly_earlier_than_the_relay_ttl()
    {
        // The real relay constant, not a copy: the client must retire a code before the relay drops it.
        Assert.Equal(Relay.Sessions.RelayHub.DefaultTtl, CodeLifecycle.RelayCodeTtl);
        Assert.True(CodeLifecycle.CodeLifetime < Relay.Sessions.RelayHub.DefaultTtl);
        // Worst case: Created arrives just before the Created timeout, i.e. the relay's clock started that much earlier.
        Assert.True(CodeLifecycle.CreatedTimeout + CodeLifecycle.CodeLifetime < Relay.Sessions.RelayHub.DefaultTtl);
    }

    [Fact]
    public void Client_rolls_over_at_its_own_expiry_before_the_relay_ttl()
    {
        var r = new Rig();
        r.Life.Start();
        r.Advance(CodeLifecycle.CreatedTimeout - TimeSpan.FromMilliseconds(1));   // slowest accepted Created
        var old = r.Host.Last;
        r.Life.OnCodeReady(old.Attempt);

        r.Advance(CodeLifecycle.CodeLifetime);

        Assert.True(r.Now - T0 < CodeLifecycle.RelayCodeTtl);
        Assert.Equal(new[] { old.Attempt }, r.Host.Stopped);
        Assert.Equal(2, r.Host.Launched.Count);
    }

    [Theory]
    [InlineData(SessionEndReason.NetworkError)]
    [InlineData(SessionEndReason.PeerLeft)]
    public void End_while_showing_within_the_margin_of_expiry_rolls_over(SessionEndReason reason)
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Advance(CodeLifecycle.CodeLifetime - TimeSpan.FromSeconds(10));

        r.Life.OnSessionEnded(l.Attempt, reason);

        Assert.Equal(2, r.Host.Launched.Count);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Equal(CodeFailure.None, r.Life.Failure);
        Assert.False(r.Life.NewCodeAfterSession);   // no supporter session: no "session ended" text
        Assert.Null(r.Life.DisplayCode);
    }

    [Fact]
    public void End_while_showing_outside_the_margin_still_fails()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Advance(CodeLifecycle.CodeLifetime - CodeLifecycle.ExpiryMargin - TimeSpan.FromSeconds(1));

        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.NetworkError);

        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Single(r.Host.Launched);
    }

    [Fact]
    public void Initial_state_is_idle_with_nothing_shown()
    {
        var r = new Rig();
        Assert.Equal(CodePhase.Idle, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
        Assert.Null(r.Life.Remaining);
        Assert.Empty(r.Host.Launched);
    }

    [Fact]
    public void Start_generates_a_valid_code_and_launches_it_without_showing_it()
    {
        var r = new Rig();
        r.Life.Start();

        Assert.Single(r.Host.Launched);
        Assert.True(SessionCode.IsValidFormat(r.Host.Last.Code));
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Equal(new[] { CodePhase.Generating, CodePhase.WaitingForCreated }, r.Phases);
        Assert.Null(r.Life.DisplayCode);
        Assert.Null(r.Life.Remaining);
    }

    [Fact]
    public void Nothing_is_shown_before_Created_even_as_time_passes()
    {
        var r = new Rig();
        r.Life.Start();
        r.Advance(TimeSpan.FromSeconds(9.9));

        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
        Assert.Null(r.Life.Remaining);
        Assert.Empty(r.Host.Stopped);
    }

    [Fact]
    public void Created_shows_the_formatted_code_and_a_five_minute_countdown()
    {
        var r = new Rig();
        r.Life.Start();
        r.Advance(TimeSpan.FromSeconds(2));
        var (attempt, code) = r.Host.Last;

        r.Life.OnCodeReady(attempt);

        Assert.Equal(CodePhase.Showing, r.Life.Phase);
        Assert.Equal(SessionCode.FormatForDisplay(code), r.Life.DisplayCode);
        Assert.Equal(CodeLifecycle.CodeLifetime, r.Life.Remaining);

        r.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(CodeLifecycle.CodeLifetime - TimeSpan.FromSeconds(61), r.Life.Remaining);
    }

    [Fact]
    public void CodeReady_for_a_stale_attempt_is_ignored()
    {
        var r = new Rig();
        r.Life.Start();
        r.Life.OnCodeReady(r.Host.Last.Attempt + 1);
        r.Life.OnCodeReady(r.Host.Last.Attempt - 1);

        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
    }

    [Fact]
    public void Created_timeout_stops_the_session_and_fails_without_showing_the_code()
    {
        var r = new Rig();
        r.Life.Start();
        var attempt = r.Host.Last.Attempt;

        r.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Equal(CodeFailure.CreatedTimeout, r.Life.Failure);
        Assert.Equal(new[] { attempt }, r.Host.Stopped);
        Assert.Null(r.Life.DisplayCode);

        // A Created that arrives after the timeout must not reveal the abandoned code.
        r.Life.OnCodeReady(attempt);
        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
        Assert.Single(r.Host.Launched);   // no automatic retry loop
    }

    [Fact]
    public void Retry_after_failure_runs_the_whole_sequence_with_a_new_code()
    {
        var r = new Rig();
        r.Life.Start();
        var first = r.Host.Last;
        r.Advance(TimeSpan.FromSeconds(10));

        r.Life.Retry();

        Assert.Equal(2, r.Host.Launched.Count);
        Assert.NotEqual(first.Attempt, r.Host.Last.Attempt);
        Assert.NotEqual(first.Code, r.Host.Last.Code);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Equal(CodeFailure.None, r.Life.Failure);
        Assert.Null(r.Life.DisplayCode);
    }

    [Fact]
    public void Retry_is_ignored_unless_failed()
    {
        var r = new Rig();
        r.StartShowing();
        r.Life.Retry();
        Assert.Single(r.Host.Launched);
        Assert.Equal(CodePhase.Showing, r.Life.Phase);
    }

    [Fact]
    public void Expiry_stops_the_old_session_and_starts_a_new_code_hidden_until_Created()
    {
        var r = new Rig();
        var old = r.StartShowing();

        r.Advance(CodeLifecycle.CodeLifetime - TimeSpan.FromMilliseconds(1));
        Assert.Equal(CodePhase.Showing, r.Life.Phase);
        Assert.Single(r.Host.Launched);

        r.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(new[] { old.Attempt }, r.Host.Stopped);
        Assert.Equal(2, r.Host.Launched.Count);
        var fresh = r.Host.Last;
        Assert.NotEqual(old.Code, fresh.Code);
        Assert.NotEqual(old.Attempt, fresh.Attempt);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);   // old code gone, new one not yet confirmed

        r.Life.OnCodeReady(old.Attempt);   // stale
        Assert.Null(r.Life.DisplayCode);

        r.Life.OnCodeReady(fresh.Attempt);
        Assert.Equal(SessionCode.FormatForDisplay(fresh.Code), r.Life.DisplayCode);
        Assert.Equal(CodeLifecycle.CodeLifetime, r.Life.Remaining);
    }

    [Fact]
    public void Old_session_ending_after_rollover_does_not_disturb_the_new_code()
    {
        var r = new Rig();
        var old = r.StartShowing();
        r.Advance(CodeLifecycle.CodeLifetime);
        var fresh = r.Host.Last;
        r.Life.OnCodeReady(fresh.Attempt);

        r.Life.OnSessionEnded(old.Attempt, SessionEndReason.LocalDisconnect);
        r.Life.OnSessionState(old.Attempt, ClientSessionState.AwaitingConsent);

        Assert.Equal(CodePhase.Showing, r.Life.Phase);
        Assert.Equal(SessionCode.FormatForDisplay(fresh.Code), r.Life.DisplayCode);
        Assert.Equal(2, r.Host.Launched.Count);
    }

    [Fact]
    public void A_generator_repeating_the_previous_code_is_asked_again()
    {
        var codes = new Queue<string>(new[] { "111122223333", "111122223333", "444455556666" });
        var r = new Rig(() => codes.Dequeue());
        r.StartShowing();
        r.Advance(CodeLifecycle.CodeLifetime);

        Assert.Equal("444455556666", r.Host.Last.Code);
    }

    [Fact]
    public void Invalid_generator_output_fails_visibly_without_throwing()
    {
        var r = new Rig(() => "12345");
        r.Life.Start();   // must not throw into the dispatcher

        Assert.Empty(r.Host.Launched);
        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Equal(CodeFailure.CodeGenerationFailed, r.Life.Failure);
        Assert.Null(r.Life.DisplayCode);
    }

    [Fact]
    public void Throwing_generator_fails_visibly_and_retry_can_recover()
    {
        bool broken = true;
        var r = new Rig(() => broken ? throw new InvalidOperationException("rng") : SessionCode.Generate());
        r.Life.Start();
        Assert.Equal(CodeFailure.CodeGenerationFailed, r.Life.Failure);
        Assert.Empty(r.Host.Launched);

        broken = false;
        r.Life.Retry();
        Assert.Single(r.Host.Launched);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Equal(CodeFailure.None, r.Life.Failure);
    }

    [Fact]
    public void Generator_failure_on_rollover_hides_the_old_code()
    {
        int calls = 0;
        var r = new Rig(() => ++calls == 1 ? "111122223333" : "bad");
        r.StartShowing();
        r.Advance(CodeLifecycle.CodeLifetime);

        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Equal(CodeFailure.CodeGenerationFailed, r.Life.Failure);
        Assert.Null(r.Life.DisplayCode);
        Assert.Single(r.Host.Stopped);
    }

    [Theory]
    [InlineData(ClientSessionState.Securing)]
    [InlineData(ClientSessionState.AwaitingConsent)]
    public void Pairing_hides_the_code_and_never_rolls_over(ClientSessionState s)
    {
        var r = new Rig();
        var l = r.StartShowing();

        r.Life.OnSessionState(l.Attempt, s);
        Assert.Equal(CodePhase.Pairing, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
        Assert.Null(r.Life.Remaining);

        r.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(CodePhase.Pairing, r.Life.Phase);
        Assert.Single(r.Host.Launched);
        Assert.Empty(r.Host.Stopped);
    }

    [Fact]
    public void Active_session_never_rolls_over_and_its_end_brings_a_new_code()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.OnSessionState(l.Attempt, ClientSessionState.Securing);
        r.Life.OnSessionState(l.Attempt, ClientSessionState.AwaitingConsent);
        r.Life.OnSessionState(l.Attempt, ClientSessionState.Active);
        Assert.Equal(CodePhase.Active, r.Life.Phase);

        r.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(CodePhase.Active, r.Life.Phase);
        Assert.Single(r.Host.Launched);

        r.Life.OnSessionState(l.Attempt, ClientSessionState.Ended);
        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.PeerLeft);

        Assert.Equal(SessionEndReason.PeerLeft, r.Life.LastEndReason);
        Assert.Contains(CodePhase.Ended, r.Phases);
        Assert.Equal(2, r.Host.Launched.Count);
        Assert.NotEqual(l.Code, r.Host.Last.Code);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
        Assert.True(r.Life.NewCodeAfterSession);

        // Under the fresh code: the neutral notice stays, the old end reason is gone.
        r.Life.OnCodeReady(r.Host.Last.Attempt);
        Assert.Equal(CodePhase.Showing, r.Life.Phase);
        Assert.Equal(SessionEndReason.None, r.Life.LastEndReason);
        Assert.True(r.Life.NewCodeAfterSession);

        // The next plain rollover drops the notice.
        r.Advance(CodeLifecycle.CodeLifetime);
        Assert.False(r.Life.NewCodeAfterSession);
    }

    [Fact]
    public void Denied_consent_ends_the_session_and_brings_a_new_code()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.OnSessionState(l.Attempt, ClientSessionState.AwaitingConsent);
        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.ConsentDenied);

        Assert.Equal(2, r.Host.Launched.Count);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
    }

    [Fact]
    public void Session_ending_before_Created_fails_without_a_retry_loop()
    {
        var r = new Rig();
        r.Life.Start();
        r.Life.OnSessionEnded(r.Host.Last.Attempt, SessionEndReason.NetworkError);

        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Equal(CodeFailure.RegistrationFailed, r.Life.Failure);
        Assert.Equal(SessionEndReason.NetworkError, r.Life.LastEndReason);
        Assert.Single(r.Host.Launched);
        Assert.Null(r.Life.DisplayCode);

        r.Advance(TimeSpan.FromSeconds(30));   // a later tick does not resurrect anything
        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Empty(r.Host.Stopped);
    }

    [Fact]
    public void Connection_lost_while_showing_fails_and_hides_the_code()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.NetworkError);

        Assert.Equal(CodePhase.Failed, r.Life.Phase);
        Assert.Equal(CodeFailure.SessionEnded, r.Life.Failure);
        Assert.Null(r.Life.DisplayCode);
        Assert.Null(r.Life.Remaining);
        Assert.Single(r.Host.Launched);
    }

    [Fact]
    public void Relay_expiring_the_code_while_showing_brings_a_new_code()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.CodeExpired);

        Assert.Equal(2, r.Host.Launched.Count);
        Assert.Equal(CodePhase.WaitingForCreated, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);
    }

    [Fact]
    public void Start_is_ignored_while_a_session_is_in_progress()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.Start();
        r.Life.OnSessionState(l.Attempt, ClientSessionState.Active);
        r.Life.Start();

        Assert.Single(r.Host.Launched);
        Assert.Equal(CodePhase.Active, r.Life.Phase);
    }

    [Fact]
    public void Shutdown_stops_the_current_session_and_freezes_the_machine()
    {
        var r = new Rig();
        var l = r.StartShowing();
        r.Life.OnSessionState(l.Attempt, ClientSessionState.Active);

        r.Life.Shutdown();

        Assert.Equal(new[] { l.Attempt }, r.Host.Stopped);
        Assert.Equal(CodePhase.Idle, r.Life.Phase);
        Assert.Null(r.Life.DisplayCode);

        r.Life.OnSessionEnded(l.Attempt, SessionEndReason.LocalDisconnect);
        r.Life.Start();
        r.Life.Retry();
        r.Advance(TimeSpan.FromMinutes(10));
        r.Life.Shutdown();

        Assert.Single(r.Host.Launched);
        Assert.Single(r.Host.Stopped);
        Assert.Equal(CodePhase.Idle, r.Life.Phase);
    }

    [Fact]
    public void Shutdown_when_idle_stops_nothing()
    {
        var r = new Rig();
        r.Life.Shutdown();
        Assert.Empty(r.Host.Stopped);
    }
}
