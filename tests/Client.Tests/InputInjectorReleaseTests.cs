using System.Drawing;
using Client.Input;
using Shared;

namespace Client.Tests;

public class InputInjectorReleaseTests
{
    private const uint LeftUp = 0x4, KeyUp = 0x2, Extended = 0x1;
    private static readonly Rectangle Mon = new(0, 0, 1920, 1080);

    private static (InputInjector Inj, List<InputInjector.NativeInput[]> Sent) Make(Func<int>? result = null)
    {
        var sent = new List<InputInjector.NativeInput[]>();
        var inj = new InputInjector(i => { sent.Add(i); int n = result?.Invoke() ?? i.Length; return (n, n == 0 ? 5 : 0); });
        return (inj, sent);
    }

    private static InputEvent Button(int b, bool down) => new(InputKind.MouseButton, 0, 0, b, 0, down);
    private static InputEvent Key(int vk, bool down, bool ext = false) => new(InputKind.Key, 0, 0, ext ? 1 : 0, vk, down);

    [Fact]
    public void ReleaseAll_sends_up_for_each_held_button_and_key_exactly_once()
    {
        var (inj, sent) = Make();
        inj.TryInject(Button(0, true), Mon, () => true);
        inj.TryInject(Key(0x41, true), Mon, () => true);
        inj.TryInject(Key(0x0D, true, ext: true), Mon, () => true); // numpad Enter
        Assert.Equal(3, inj.HeldCount);
        sent.Clear();

        int released = inj.ReleaseAll();

        Assert.Equal(3, released);
        Assert.Equal(0, inj.HeldCount);
        var all = sent.SelectMany(a => a).ToArray();
        Assert.Single(all, i => i.type == 0 && i.u.mi.dwFlags == LeftUp);
        Assert.Single(all, i => i.type == 1 && i.u.ki.wVk == 0x41 && i.u.ki.dwFlags == KeyUp);
        Assert.Single(all, i => i.type == 1 && i.u.ki.wVk == 0x0D && i.u.ki.dwFlags == (KeyUp | Extended));
        Assert.Equal(3, all.Length);
    }

    [Fact]
    public void ReleaseAll_twice_sends_nothing_the_second_time()
    {
        var (inj, sent) = Make();
        inj.TryInject(Button(1, true), Mon, () => true);
        inj.ReleaseAll();
        sent.Clear();
        Assert.Equal(0, inj.ReleaseAll());
        Assert.Empty(sent);
    }

    [Fact]
    public void ReleaseAll_with_nothing_held_sends_nothing()
    {
        var (inj, sent) = Make();
        Assert.Equal(0, inj.ReleaseAll());
        Assert.Empty(sent);
    }

    [Fact]
    public void Supporter_release_removes_from_held_state()
    {
        var (inj, sent) = Make();
        inj.TryInject(Button(1, true), Mon, () => true);
        inj.TryInject(Button(1, false), Mon, () => true);
        inj.TryInject(Key(0x41, true), Mon, () => true);
        inj.TryInject(Key(0x41, false), Mon, () => true);
        sent.Clear();
        Assert.Equal(0, inj.HeldCount);
        Assert.Equal(0, inj.ReleaseAll());
        Assert.Empty(sent);
    }

    [Fact]
    public void Only_successful_injections_update_held_state()
    {
        var (inj, _) = Make(() => 0); // SendInput blocked
        inj.TryInject(Button(0, true), Mon, () => true);
        inj.TryInject(Key(0x41, true), Mon, () => true);
        Assert.Equal(0, inj.HeldCount);

        var (inj2, _) = Make();
        inj2.TryInject(Button(0, true), Mon, () => false); // not allowed
        Assert.Equal(0, inj2.HeldCount);
    }

    [Fact]
    public void Control_revoked_between_first_and_second_read_sends_nothing()
    {
        var (inj, sent) = Make();
        int reads = 0;
        var result = inj.TryInject(Button(0, true), Mon, () => ++reads == 1); // true, then false
        Assert.Equal(InjectionResult.NotAllowed, result);
        Assert.True(reads >= 2);
        Assert.Empty(sent);
        Assert.Equal(0, inj.HeldCount);
    }

    [Fact]
    public void Control_is_read_while_holding_the_held_input_gate()
    {
        var (inj, _) = Make();
        bool heldGateTaken = false;
        inj.TryInject(Button(0, true), Mon, () =>
        {
            // ReleaseAll on another thread must block while the authoritative check runs.
            var other = Task.Run(() => inj.ReleaseAll());
            heldGateTaken |= !other.Wait(50);
            return true;
        });
        Assert.True(heldGateTaken);
    }

    [Fact]
    public void ReleaseAll_is_not_gated_and_clears_even_if_send_fails()
    {
        bool fail = false;
        var (inj, sent) = Make(() => fail ? 0 : 1);
        inj.TryInject(Button(0, true), Mon, () => true);
        fail = true;
        sent.Clear();
        inj.ReleaseAll();
        Assert.Single(sent);                 // the up event was attempted
        Assert.Equal(0, inj.HeldCount);      // and the state is cleared
        Assert.Contains(sent[0], i => i.u.mi.dwFlags == LeftUp);
    }
}
