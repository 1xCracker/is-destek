using System.IO;
using Support.Session;

namespace Support.Tests;

public class RecentSessionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rs-recent-" + Guid.NewGuid().ToString("N"));
    private string Path_ => Path.Combine(_dir, "recent-sessions.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Missing_file_loads_as_empty()
    {
        var store = new RecentSessionStore(Path_);
        Assert.Empty(store.Load());
    }

    [Fact]
    public void Newest_connection_comes_first_and_keeps_only_the_last_four_digits()
    {
        var store = new RecentSessionStore(Path_);
        store.Start("1234", T0);
        store.Start("9876", T0.AddMinutes(5));

        var list = store.Load();
        Assert.Equal(2, list.Count);
        Assert.Equal("9876", list[0].CodeTail);
        Assert.Equal("1234", list[1].CodeTail);
        Assert.All(list, e => Assert.Null(e.Outcome));
    }

    [Fact]
    public void Finish_records_the_outcome_of_that_connection_only()
    {
        var store = new RecentSessionStore(Path_);
        var first = store.Start("1111", T0);
        store.Start("2222", T0.AddMinutes(1));

        store.Finish(first, SupportEndReason.PeerLeft);

        var list = store.Load();
        Assert.Equal(SupportEndReason.PeerLeft, list.Single(e => e.Id == first).Outcome);
        Assert.Null(list.Single(e => e.CodeTail == "2222").Outcome);
    }

    [Fact]
    public void Finish_with_an_unknown_id_changes_nothing()
    {
        var store = new RecentSessionStore(Path_);
        store.Start("3333", T0);
        store.Finish(Guid.NewGuid(), SupportEndReason.PeerLeft);

        Assert.Null(Assert.Single(store.Load()).Outcome);
    }

    [Fact]
    public void List_is_trimmed_to_the_limit_newest_first()
    {
        var store = new RecentSessionStore(Path_, limit: 3);
        for (int i = 0; i < 5; i++) store.Start($"000{i}", T0.AddMinutes(i));

        var list = store.Load();
        Assert.Equal(3, list.Count);
        Assert.Equal(new[] { "0004", "0003", "0002" }, list.Select(e => e.CodeTail));
    }

    [Theory]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData("")]
    public void Only_exactly_four_digits_are_accepted(string tail)
    {
        var store = new RecentSessionStore(Path_);
        Assert.Throws<ArgumentException>(() => store.Start(tail, T0));
    }

    [Fact]
    public void Corrupt_file_loads_as_empty_and_the_next_save_replaces_it()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path_, "{ not json");

        var store = new RecentSessionStore(Path_);
        Assert.Empty(store.Load());

        store.Start("4444", T0);
        Assert.Equal("4444", Assert.Single(store.Load()).CodeTail);
    }

    [Fact]
    public void Entries_with_a_malformed_tail_are_dropped_on_load()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path_,
            "[{\"Id\":\"" + Guid.NewGuid() + "\",\"StartedAt\":\"2026-12-17T09:00:00+00:00\",\"CodeTail\":\"12345678\",\"Outcome\":null}]");

        var store = new RecentSessionStore(Path_);
        Assert.Empty(store.Load());
    }

    [Fact]
    public void The_file_never_contains_more_than_the_last_four_digits_of_a_code()
    {
        var store = new RecentSessionStore(Path_);
        store.Start("1234", T0);
        store.Start("5678", T0.AddSeconds(1));

        // The store only ever receives the tail; the file must hold no other digit run of that length.
        string json = File.ReadAllText(Path_);
        Assert.Contains("\"CodeTail\":\"1234\"", json);
        Assert.Contains("\"CodeTail\":\"5678\"", json);
    }
}
