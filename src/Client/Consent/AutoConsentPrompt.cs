using Client.Session;

namespace Client.Consent;

/// <summary>
/// Grants view and control as soon as the pairing succeeds, without a prompt. The one-time code the customer
/// reads to the supporter is the authorisation. The customer can end the session at any time from the main
/// window, and their own mouse or keyboard pauses remote input (see <c>LocalInputPriority</c>).
/// A cancelled request still grants nothing.
/// </summary>
public sealed class AutoConsentPrompt : IConsentPrompt
{
    public Task<ConsentDecision> RequestAsync(CancellationToken ct)
        => Task.FromResult(ct.IsCancellationRequested ? ConsentDecision.None : new ConsentDecision(View: true, Control: true));
}
