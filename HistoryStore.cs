using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace NReader;

public enum StoreChange
{
    /// <summary>New notifications were recorded.</summary>
    Added,
    /// <summary>The user deleted something.</summary>
    Removed,
    /// <summary>Everything was marked as read.</summary>
    Seen,
}

/// <summary>
/// The saved list of notifications, newest first. Everything here runs on the UI thread.
/// The file on disk is encrypted for the current Windows user, because it holds private messages.
/// </summary>
public sealed class HistoryStore
{
    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public List<NotificationEntry> Entries { get; set; } = new();
        public List<string> Ignored { get; set; } = new();
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NReader.history.v1");

    private readonly Settings _settings;
    private readonly string? _path;
    private readonly DispatcherTimer _saveTimer;

    private List<NotificationEntry> _entries = new();
    private readonly HashSet<string> _keys = new();

    // Keys of notifications the user deleted here while Windows was still holding them.
    // Without this list they would be recorded again on the next check.
    private readonly HashSet<string> _ignored = new();
    private HashSet<string>? _lastLive;

    private HistoryStore(Settings settings, string? path)
    {
        _settings = settings;
        _path = path;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) => Flush();
    }

    public IReadOnlyList<NotificationEntry> Entries => _entries;

    public int NewCount { get; private set; }

    public event Action<StoreChange>? Changed;

    /// <summary>Opens the saved history, or starts an empty one if there is none yet.</summary>
    public static HistoryStore Open(Settings settings, string path)
    {
        var store = new HistoryStore(settings, path);
        store.Load();
        return store;
    }

    /// <summary>A history that lives only in memory. Used for the demo mode.</summary>
    public static HistoryStore InMemory(Settings settings, IEnumerable<NotificationEntry> entries)
    {
        var store = new HistoryStore(settings, null);
        store._entries = entries.OrderByDescending(e => e.Time).ToList();
        foreach (var entry in store._entries) store._keys.Add(entry.Key);
        store.Recount();
        return store;
    }

    private void Load()
    {
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            byte[] json = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
            var model = JsonSerializer.Deserialize<FileModel>(json) ?? new FileModel();
            _entries = model.Entries.OrderByDescending(e => e.Time).ToList();
            foreach (var entry in _entries) _keys.Add(entry.Key);
            foreach (var key in model.Ignored) _ignored.Add(key);
            Prune();
            Recount();
        }
        catch (Exception ex)
        {
            // Keep the unreadable file aside instead of overwriting it, then start fresh.
            Log.Error("Could not read the saved history, starting empty", ex);
            try { File.Move(_path, _path + ".bad", overwrite: true); } catch { }
            _entries = new();
            _keys.Clear();
            _ignored.Clear();
        }
    }

    /// <summary>
    /// Takes the result of one check with Windows: the notifications not seen before,
    /// and the keys of everything Windows is holding right now.
    /// </summary>
    public void Apply(IReadOnlyList<NotificationEntry> fresh, HashSet<string> liveKeys)
    {
        _lastLive = liveKeys;

        // Once Windows has let go of a notification it cannot come back, so its tombstone can go too.
        bool dirty = _ignored.RemoveWhere(key => !liveKeys.Contains(key)) > 0;

        var cutoff = DateTimeOffset.Now.AddDays(-_settings.RetentionDays);
        int added = 0;
        foreach (var entry in fresh)
        {
            if (entry.Time < cutoff) continue;
            if (_settings.MutedApps.ContainsKey(entry.AppId)) continue;
            if (_ignored.Contains(entry.Key)) continue;
            if (!_keys.Add(entry.Key)) continue;

            entry.IsNew = true;
            _entries.Add(entry);
            added++;
        }

        if (added > 0)
        {
            _entries = _entries.OrderByDescending(e => e.Time).ToList();
            Prune();
            Recount();
            dirty = true;
        }

        if (dirty) ScheduleSave();
        if (added > 0) Changed?.Invoke(StoreChange.Added);
    }

    public void MarkAllSeen()
    {
        if (NewCount == 0) return;
        foreach (var entry in _entries) entry.IsNew = false;
        NewCount = 0;
        ScheduleSave();
        Changed?.Invoke(StoreChange.Seen);
    }

    public void Remove(NotificationEntry entry) => RemoveWhere(e => ReferenceEquals(e, entry));

    public void RemoveApp(string appId) =>
        RemoveWhere(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase));

    public void Clear() => RemoveWhere(_ => true);

    private void RemoveWhere(Predicate<NotificationEntry> match)
    {
        int removed = _entries.RemoveAll(entry =>
        {
            if (!match(entry)) return false;
            _keys.Remove(entry.Key);
            // Before the first check there is no way to know what Windows still holds, so remember them all.
            if (_lastLive == null || _lastLive.Contains(entry.Key)) _ignored.Add(entry.Key);
            return true;
        });
        if (removed == 0) return;

        Recount();
        ScheduleSave();
        Changed?.Invoke(StoreChange.Removed);
    }

    private void Prune()
    {
        var cutoff = DateTimeOffset.Now.AddDays(-_settings.RetentionDays);
        int keep = _entries.Count;
        while (keep > 0 && (_entries[keep - 1].Time < cutoff || keep > _settings.MaxEntries)) keep--;
        for (int i = keep; i < _entries.Count; i++) _keys.Remove(_entries[i].Key);
        _entries.RemoveRange(keep, _entries.Count - keep);
    }

    private void Recount() => NewCount = _entries.Count(e => e.IsNew);

    private void ScheduleSave()
    {
        if (_path == null) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Writes pending changes now. Safe to call when there are none.</summary>
    public void Flush()
    {
        if (!_saveTimer.IsEnabled || _path == null) return;
        _saveTimer.Stop();
        try
        {
            var model = new FileModel { Entries = _entries, Ignored = _ignored.ToList() };
            byte[] blob = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(model), Entropy, DataProtectionScope.CurrentUser);

            // Write beside the real file and swap, so a crash mid-write cannot leave half a file.
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllBytes(temp, blob);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save the history", ex);
        }
    }
}
