using System.IO;
using System.Text.Json;

namespace Support.Session;

/// <summary>
/// One connection as the supporter sees it in the list. Only the last four digits of the code are kept:
/// a code is single use and expires, and the full value is never written to disk.
/// </summary>
public sealed record RecentEntry(Guid Id, DateTimeOffset StartedAt, string CodeTail, SupportEndReason? Outcome);

/// <summary>
/// Local list of the supporter's most recent connections, newest first, stored as JSON in the user's
/// local application data. It holds no secret and no screen content. Unreadable or missing files load as
/// an empty list, and a failed save is ignored: the history is convenience, never a reason to fail a session.
/// </summary>
public sealed class RecentSessionStore
{
    public const int DefaultLimit = 10;

    private readonly string _path;
    private readonly int _limit;
    private readonly object _gate = new();

    public RecentSessionStore(string path, int limit = DefaultLimit)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        _limit = limit;
    }

    /// <summary>The per-user store used by the app.</summary>
    public static RecentSessionStore Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteSupport", "recent-sessions.json"));

    public IReadOnlyList<RecentEntry> Load()
    {
        lock (_gate) return ReadUnlocked();
    }

    /// <summary>Records a connection that is starting. <paramref name="codeTail"/> must be exactly four digits.</summary>
    public Guid Start(string codeTail, DateTimeOffset now)
    {
        if (codeTail is null || codeTail.Length != 4 || !codeTail.All(c => c is >= '0' and <= '9'))
            throw new ArgumentException("Only the last four digits of a code are stored.", nameof(codeTail));

        lock (_gate)
        {
            var entries = ReadUnlocked();
            var id = Guid.NewGuid();
            entries.Insert(0, new RecentEntry(id, now, codeTail, null));
            if (entries.Count > _limit) entries.RemoveRange(_limit, entries.Count - _limit);
            WriteUnlocked(entries);
            return id;
        }
    }

    /// <summary>Records how a connection ended. Unknown ids are ignored (the entry may have been trimmed).</summary>
    public void Finish(Guid id, SupportEndReason reason)
    {
        lock (_gate)
        {
            var entries = ReadUnlocked();
            int index = entries.FindIndex(e => e.Id == id);
            if (index < 0) return;
            entries[index] = entries[index] with { Outcome = reason };
            WriteUnlocked(entries);
        }
    }

    private List<RecentEntry> ReadUnlocked()
    {
        try
        {
            if (!File.Exists(_path)) return new List<RecentEntry>();
            var items = JsonSerializer.Deserialize<List<RecentEntry>>(File.ReadAllText(_path));
            return items is null ? new List<RecentEntry>() : items.Where(IsWellFormed).Take(_limit).ToList();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return new List<RecentEntry>();
        }
    }

    private void WriteUnlocked(List<RecentEntry> entries)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the list simply does not update this time.
        }
    }

    private static bool IsWellFormed(RecentEntry e) =>
        e.CodeTail is { Length: 4 } tail && tail.All(c => c is >= '0' and <= '9');
}
