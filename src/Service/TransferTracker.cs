using System.Diagnostics;
using System.Text.Json;
using S3Drive.Core;

namespace S3Drive.Service;

/// <summary>Turns rclone's counters into current speeds and finished transfers. One per rclone process.</summary>
public sealed class TransferTracker(TransferHistory history)
{
    const int MaxShown = 5;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    Dictionary<(TransferKind, string), long> _active = [];
    HashSet<string> _seen = [];
    ActiveTransfer? _reading;
    /// <summary>Speeds are averages over this long, which evens out bursts and still drops to zero soon after the last byte.</summary>
    static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    readonly Queue<(TimeSpan At, long Up, long Down)> _samples = new([(TimeSpan.Zero, 0, 0)]);
    (long, long, long, int) _counters;

    /// <summary>Returns the current activity, or null when idle. <paramref name="call"/> runs an rclone control command.</summary>
    public async Task<DriveActivity?> PollAsync(Func<string, Task<JsonDocument>> call)
    {
        var active = new List<ActiveTransfer>();
        (long, long, long, int) counters;
        using (var stats = await call("core/stats"))
        {
            var root = stats.RootElement;
            if (root.TryGetProperty("transferring", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var t in list.EnumerateArray())
                    active.Add(new ActiveTransfer
                    {
                        Kind = Kind(t), Name = Text(t, "name"), Size = Number(t, "size"), Bytes = Number(t, "bytes"),
                        Speed = t.TryGetProperty("speed", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 0,
                        EtaSeconds = t.TryGetProperty("eta", out var e) && e.TryGetInt32Safe(out int eta) ? eta : null,
                    });
            counters = (Number(root, "bytes"), Number(root, "transfers"), Number(root, "errors"), active.Count);
        }

        long up = 0;
        void Count(TransferKind k, string name, long bytes)
        {
            if (k == TransferKind.Upload) up += Math.Max(0, bytes - _active.GetValueOrDefault((k, name)));
        }

        // The list of finished transfers can be long, so fetch it only when something happened.
        if (counters != _counters)
        {
            using var done = await call("core/transferred");
            var seen = new HashSet<string>();
            if (done.RootElement.TryGetProperty("transferred", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var t in list.EnumerateArray())
                {
                    if (t.TryGetProperty("checked", out var c) && c.ValueKind == JsonValueKind.True) continue;
                    var (kind, name) = (Kind(t), Text(t, "name"));
                    var key = $"{kind}|{Text(t, "started_at")}|{name}";
                    seen.Add(key);
                    if (_seen.Contains(key)) continue;
                    long bytes = Number(t, "bytes");
                    Count(kind, name, bytes);
                    if (kind == TransferKind.Download) _reading = new ActiveTransfer { Kind = kind, Name = name, Size = Number(t, "size") };
                    _ = DateTimeOffset.TryParse(Text(t, "started_at"), out var from);
                    if (!DateTimeOffset.TryParse(Text(t, "completed_at"), out var to)) to = DateTimeOffset.Now;
                    history.Add(new HistoryItem
                    {
                        Kind = kind, Name = name, Size = Number(t, "size"), Bytes = bytes, Finished = to,
                        Seconds = Math.Max(0, (to - from).TotalSeconds),
                        Error = Text(t, "error") is { Length: > 0 } error ? error : null,
                    });
                }
            _seen = seen;
        }
        foreach (var a in active) Count(a.Kind, a.Name, a.Bytes);
        // rclone counts a mounted drive's reads only in the overall total, so they are what the uploads don't explain.
        long down = Math.Max(0, counters.Item1 - _counters.Item1 - up);
        if (down < up / 50) down = 0; // the two counters are read a moment apart
        _counters = counters;
        _active = [];
        foreach (var a in active) _active[(a.Kind, a.Name)] = a.Bytes;

        var now = _clock.Elapsed;
        _samples.Enqueue((now, up, down));
        while (_samples.Count > 2 && now - _samples.Peek().At > Window) _samples.Dequeue();
        // Each sample covers the time since the one before it, so the oldest only marks the start.
        double seconds = Math.Max(0.5, (now - _samples.Peek().At).TotalSeconds);
        double upSpeed = _samples.Skip(1).Sum(x => x.Up) / seconds, downSpeed = _samples.Skip(1).Sum(x => x.Down) / seconds;
        // It doesn't list files being read either, only finished pieces. The latest one is the best guess at the name.
        if (downSpeed == 0) _reading = null;
        else if (_reading is not null) active.Add(_reading with { Speed = downSpeed });
        if (active.Count == 0 && upSpeed == 0 && downSpeed == 0) return null;
        return new DriveActivity { UpSpeed = upSpeed, DownSpeed = downSpeed, FileCount = active.Count, Files = active.Take(MaxShown).ToList() };
    }

    /// <summary>Uploads go from the cache to the server, reads have no destination, and renames copy within the server.</summary>
    static TransferKind Kind(JsonElement t)
    {
        var to = Text(t, "dstFs");
        return to == "" ? TransferKind.Download : to == Text(t, "srcFs") ? TransferKind.ServerCopy : TransferKind.Upload;
    }

    static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static long Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

static class JsonExtensions
{
    public static bool TryGetInt32Safe(this JsonElement e, out int v)
    {
        v = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out v);
    }
}

/// <summary>The last finished transfers of one drive, newest last. Kept on disk across restarts.</summary>
public sealed class TransferHistory
{
    const int Max = 1000;
    readonly string _path;
    readonly Lock _lock = new();
    readonly List<HistoryItem> _items;
    readonly Stopwatch _sinceSave = Stopwatch.StartNew();
    bool _dirty;

    public TransferHistory(string path)
    {
        _path = path;
        try { _items = File.Exists(path) ? JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllBytes(path), Ipc.Json) ?? [] : []; }
        catch (Exception e) when (e is JsonException or IOException) { _items = []; }
    }

    public void Add(HistoryItem i)
    {
        lock (_lock)
        {
            // One file read in many pieces, or an upload failing again and again, is one line.
            int same = _items.FindLastIndex(o => o.Kind == i.Kind && o.Name == i.Name);
            if (same >= 0 && _items[same] is var old && i.Finished - old.Finished < TimeSpan.FromMinutes(1)
                && (i.Error is not null ? i.Error == old.Error : i.Kind == TransferKind.Download && old.Error is null))
            {
                _items.RemoveAt(same);
                if (i.Error is null) i = i with { Bytes = old.Bytes + i.Bytes, Seconds = old.Seconds + i.Seconds };
            }
            _items.Add(i);
            if (_items.Count > Max) _items.RemoveRange(0, _items.Count - Max);
            _dirty = true;
        }
    }

    public List<HistoryItem> Newest() { lock (_lock) return Enumerable.Reverse(_items).ToList(); }

    public void Clear() { lock (_lock) { _items.Clear(); _dirty = true; } Save(true); }

    /// <summary>Writes changes, at most every 10 seconds unless forced.</summary>
    public void Save(bool now = false)
    {
        lock (_lock)
        {
            if (!_dirty || (!now && _sinceSave.Elapsed < TimeSpan.FromSeconds(10))) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(_path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_items, Ipc.Json));
                File.Move(_path + ".tmp", _path, true);
                _dirty = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // tried again later
            _sinceSave.Restart();
        }
    }

    public void Delete() { lock (_lock) { _items.Clear(); _dirty = false; File.Delete(_path); } }
}
