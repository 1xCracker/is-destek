using System.Drawing;
using Client.Input;
using Shared;

namespace Client.Tests;

public class LocalInputPriorityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Nothing_is_busy_before_any_local_input()
    {
        var p = new LocalInputPriority();
        Assert.False(p.IsLocalBusy(T0));
    }

    [Fact]
    public void Busy_for_one_second_after_local_input_then_free()
    {
        var p = new LocalInputPriority();
        p.NoteLocalInput(T0);

        Assert.True(p.IsLocalBusy(T0));
        Assert.True(p.IsLocalBusy(T0.AddMilliseconds(999)));
        Assert.False(p.IsLocalBusy(T0.AddSeconds(1)));
        Assert.False(p.IsLocalBusy(T0.AddSeconds(5)));
    }

    [Fact]
    public void Each_new_local_input_restarts_the_hold()
    {
        var p = new LocalInputPriority();
        p.NoteLocalInput(T0);
        p.NoteLocalInput(T0.AddMilliseconds(800));

        Assert.True(p.IsLocalBusy(T0.AddMilliseconds(1500)));
        Assert.False(p.IsLocalBusy(T0.AddMilliseconds(1800)));
    }

    [Fact]
    public void A_late_older_note_does_not_shorten_the_hold()
    {
        var p = new LocalInputPriority();
        p.NoteLocalInput(T0.AddSeconds(2));
        p.NoteLocalInput(T0);   // arrives late

        Assert.True(p.IsLocalBusy(T0.AddSeconds(2).AddMilliseconds(500)));
    }

    [Fact]
    public void Injector_refuses_remote_input_while_the_customer_is_active_and_sends_nothing()
    {
        var priority = new LocalInputPriority();
        priority.NoteLocalInput(DateTimeOffset.UtcNow);
        int sends = 0;
        var injector = new InputInjector(inputs => { sends++; return (inputs.Length, 0); }, priority);

        var result = injector.TryInject(new InputEvent(InputKind.MouseMove, 100, 100, 0, 0, false),
            new Rectangle(0, 0, 1920, 1080), () => true);

        Assert.Equal(InjectionResult.LocalBusy, result);
        Assert.Equal(0, sends);
    }

    [Fact]
    public void Injector_sends_again_once_the_customer_has_been_idle()
    {
        var priority = new LocalInputPriority();
        priority.NoteLocalInput(DateTimeOffset.UtcNow.AddSeconds(-5));
        int sends = 0;
        var injector = new InputInjector(inputs => { sends++; return (inputs.Length, 0); }, priority);

        var result = injector.TryInject(new InputEvent(InputKind.MouseMove, 100, 100, 0, 0, false),
            new Rectangle(0, 0, 1920, 1080), () => true);

        Assert.Equal(InjectionResult.Injected, result);
        Assert.Equal(1, sends);
    }
}
