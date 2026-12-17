using Client.Session;

namespace Client.Tests;

public class AccessStateTests
{
    [Fact]
    public void New_state_allows_nothing()
    {
        var s = new AccessState();
        Assert.False(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
    }

    [Fact]
    public void Control_requires_explicit_grant()
    {
        var s = new AccessState();
        s.Grant(AccessKind.View);
        Assert.True(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
    }

    [Fact]
    public void Granting_control_does_not_grant_view()
    {
        var s = new AccessState();
        s.Grant(AccessKind.Control);
        Assert.True(s.ControlAllowed);
        Assert.False(s.ViewAllowed);
    }

    [Fact]
    public void RevokeAll_clears_both_kinds()
    {
        var s = new AccessState();
        s.Grant(AccessKind.View);
        s.Grant(AccessKind.Control);
        s.RevokeAll();
        Assert.False(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
    }

    [Fact]
    public void Revoke_control_keeps_view()
    {
        var s = new AccessState();
        s.Grant(AccessKind.View);
        s.Grant(AccessKind.Control);
        s.Revoke(AccessKind.Control);
        Assert.True(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
    }

    [Fact]
    public void Revoke_view_also_clears_control()
    {
        var s = new AccessState();
        s.Grant(AccessKind.View);
        s.Grant(AccessKind.Control);
        int changes = 0;
        bool controlSeenInHandler = true;
        s.Changed += () => { changes++; controlSeenInHandler = s.ControlAllowed; };
        s.Revoke(AccessKind.View);
        Assert.False(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
        Assert.Equal(1, changes);
        Assert.False(controlSeenInHandler);
    }

    [Fact]
    public void Close_clears_and_blocks_any_later_grant()
    {
        var s = new AccessState();
        s.Grant(AccessKind.Control);
        s.Close();
        Assert.False(s.ControlAllowed);
        s.Grant(AccessKind.View);
        s.Grant(AccessKind.Control);
        Assert.False(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
        Assert.True(s.IsClosed);
    }

    [Fact]
    public void Changed_is_raised_on_grant_and_revoke()
    {
        var s = new AccessState();
        int n = 0;
        s.Changed += () => n++;
        s.Grant(AccessKind.View);
        s.RevokeAll();
        Assert.Equal(2, n);
    }

    [Fact]
    public void Unknown_kind_is_rejected()
    {
        var s = new AccessState();
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Grant((AccessKind)7));
        Assert.False(s.ControlAllowed);
    }

    // ---- consent decision (Ruling B) ----

    [Fact]
    public void Consent_default_is_nothing()
    {
        Assert.False(ConsentDecision.None.View);
        Assert.False(ConsentDecision.None.Control);
        Assert.Equal(ConsentDecision.None, default(ConsentDecision));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, false, false)] // control without view is not granted
    public void Consent_confirmed_maps_toggles_exactly(bool view, bool control, bool expView, bool expControl)
    {
        var d = ConsentDecision.FromUser(view, control, confirmed: true);
        Assert.Equal(expView, d.View);
        Assert.Equal(expControl, d.Control);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Consent_not_confirmed_grants_nothing(bool view, bool control)
    {
        Assert.Equal(ConsentDecision.None, ConsentDecision.FromUser(view, control, confirmed: false));
    }

    [Fact]
    public void Consent_control_without_view_applies_as_none()
    {
        var s = new AccessState();
        new ConsentDecision(View: false, Control: true).ApplyTo(s);
        Assert.False(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
        Assert.False(new ConsentDecision(false, true).GrantsAnything);
    }

    [Fact]
    public void No_public_member_can_grant_access()
    {
        var publicGrants = typeof(AccessState).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(m => m.Name is "Grant")
            .Concat(typeof(ConsentDecision).GetMethods().Where(m => m.Name is "ApplyTo"));
        Assert.Empty(publicGrants);
        Assert.Null(typeof(AccessState).GetProperty(nameof(AccessState.ControlAllowed))!.SetMethod);
    }

    [Fact]
    public void Consent_apply_grants_only_what_was_chosen()
    {
        var s = new AccessState();
        ConsentDecision.FromUser(true, false, true).ApplyTo(s);
        Assert.True(s.ViewAllowed);
        Assert.False(s.ControlAllowed);
    }
}
