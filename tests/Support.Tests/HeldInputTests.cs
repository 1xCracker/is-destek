using Shared;
using Support.Viewer;

namespace Support.Tests;

/// <summary>
/// The window's record of what is held down remotely. Losing mouse capture, losing focus or deactivating the
/// window releases every held button (and key) so nothing stays stuck on the customer's machine.
/// </summary>
public class HeldInputTests
{
    [Fact]
    public void Button_down_is_tracked_and_up_is_sent_once()
    {
        var held = new HeldInput();
        var down = held.ButtonDown(0, 10, 20);
        Assert.Equal(new InputEvent(InputKind.MouseButton, 10, 20, 0, 0, true), down);
        Assert.True(held.AnyButtonDown);
        Assert.Equal(new InputEvent(InputKind.MouseButton, 30, 40, 0, 0, false), held.ButtonUp(0, 30, 40));
        Assert.Null(held.ButtonUp(0, 30, 40));   // never an up without a down
        Assert.False(held.AnyButtonDown);
    }

    [Fact]
    public void Release_buttons_sends_up_for_every_held_button_at_the_last_position_and_clears()
    {
        var held = new HeldInput();
        held.ButtonDown(0, 10, 20);
        held.ButtonDown(2, 11, 21);
        held.NoteMove(500, 600);
        var ups = held.ReleaseButtons();
        Assert.Equal(2, ups.Count);
        Assert.All(ups, e => { Assert.Equal(InputKind.MouseButton, e.Kind); Assert.False(e.Down); Assert.Equal(500, e.X); Assert.Equal(600, e.Y); });
        Assert.Equal([0, 2], ups.Select(e => e.Button).Order());
        Assert.False(held.AnyButtonDown);
        Assert.Empty(held.ReleaseButtons());
    }

    [Fact]
    public void Release_keys_sends_up_for_every_held_key_and_clears()
    {
        var held = new HeldInput();
        Assert.Equal(new InputEvent(InputKind.Key, 0, 0, 0, 0x41, true), held.KeyDown(0x41));
        held.KeyDown(0x10);
        Assert.Null(held.KeyUp(0x20));
        var ups = held.ReleaseKeys();
        Assert.Equal([0x10, 0x41], ups.Select(e => e.KeyCode).Order());
        Assert.All(ups, e => Assert.False(e.Down));
        Assert.Empty(held.ReleaseKeys());
    }

    [Fact]
    public void Clear_forgets_everything_without_events()
    {
        var held = new HeldInput();
        held.ButtonDown(1, 1, 1);
        held.KeyDown(0x41);
        held.Clear();
        Assert.Empty(held.ReleaseButtons());
        Assert.Empty(held.ReleaseKeys());
    }
}
