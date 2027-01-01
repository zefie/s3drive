using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using S3Drive.Core;

namespace S3Drive.Service;

public sealed record Caller(string Sid, bool IsAdmin);

/// <summary>Owns the list of drives and applies requests from the GUI.</summary>
public sealed class DriveManager(ConfigStore store, Paths paths, ILogger<DriveManager> logger)
{
    sealed class Entry
    {
        public required StoredDrive Drive;
        public required DriveLog Log;
        public required TransferHistory History;
        public MountSession? Session;
        /// <summary>Files left in the cache by the last session.</summary>
        public int LeftOver;
        public int Pending => Session?.PendingUploads ?? LeftOver;
    }

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ConcurrentDictionary<Guid, Entry> _drives = new();

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var d in store.Load())
            {
                var e = NewEntry(d);
                _drives[d.Settings.Id] = e;
                if (d.Settings.AutoMount) Start(e);
            }
        }
        finally { _gate.Release(); }
        logger.LogInformation("Loaded {Count} drives", _drives.Count);
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await Task.WhenAll(_drives.Values.Select(StopAsync)); }
        finally { _gate.Release(); }
    }

    public async Task<Response> HandleAsync(Request r, Caller caller, CancellationToken ct)
    {
        // None of these change a drive, so they never wait behind a slow unmount.
        if (r.Op == Op.List) return List(caller);
        if (r.Op is Op.History or Op.ClearHistory)
        {
            if (Find(r.Id, caller) is not { } h) return Fail("This drive doesn't exist or belongs to another user.");
            if (r.Op == Op.ClearHistory) h.History.Clear();
            return new Response { History = h.History.Newest() };
        }
        if (r.Op == Op.Test) return await TestAsync(r, caller, ct);

        await _gate.WaitAsync(ct);
        try
        {
            if (r.Op == Op.Save) return await SaveAsync(r, caller);
            if (Find(r.Id, caller) is not { } e) return Fail("This drive doesn't exist or belongs to another user.");
            switch (r.Op)
            {
                case Op.Mount:
                    if (e.Session is null) Start(e);
                    break;
                case Op.Unmount:
                    await StopAsync(e);
                    break;
                case Op.Log:
                    return new Response { Log = e.Log.Tail() };
                case Op.Remove:
                    if (e.Pending > 0 && !r.Force) return Pending(e.Pending);
                    await StopAsync(e);
                    if (e.LeftOver > 0 && !r.Force) return Pending(e.LeftOver);
                    store.Save(_drives.Values.Where(x => x != e).Select(x => x.Drive));
                    _drives.TryRemove(r.Id, out _);
                    DeleteCache(r.Id);
                    e.Log.Delete();
                    e.History.Delete();
                    break;
            }
            return List(caller);
        }
        finally { _gate.Release(); }
    }

    static Response Fail(string m) => new() { Error = m };
    static Response Pending(int n) => new()
    {
        NeedsForce = true,
        Error = $"{n} file{(n == 1 ? " has" : "s have")} not been uploaded yet and would be lost.",
    };

    Entry NewEntry(StoredDrive d) => new()
    {
        Drive = d, Log = new DriveLog(paths.Log(d.Settings.Id)), LeftOver = CountUnsent(d.Settings.Id),
        History = new TransferHistory(paths.History(d.Settings.Id)),
    };

    Entry? Find(Guid id, Caller c) =>
        _drives.TryGetValue(id, out var e) && MayEdit(e, c) ? e : null;

    static bool MayEdit(Entry e, Caller c) => c.IsAdmin || e.Drive.OwnerSid == c.Sid;

    Response List(Caller c) => new()
    {
        WinFspInstalled = Native.WinFspInstalled(),
        Drives = _drives.Values
            .Where(e => MayEdit(e, c) || e.Drive.Settings.AllUsers)
            .OrderBy(e => e.Drive.Settings.Letter)
            .Select(e =>
            {
                var s = e.Session;
                bool edit = MayEdit(e, c);
                return new DriveStatus
                {
                    Settings = edit ? e.Drive.Settings : e.Drive.Settings with { AccessKey = "" },
                    State = s?.State ?? DriveState.Unmounted,
                    Message = s?.Message,
                    PendingUploads = e.Pending,
                    Activity = s?.Activity,
                    CanEdit = edit,
                };
            }).ToList(),
    };

    async Task<Response> TestAsync(Request r, Caller c, CancellationToken ct)
    {
        if (r.Settings?.Normalized() is not { } s) return Fail("Missing settings.");
        if ((s.ValidateConnection() ?? DriveSettings.ValidateSecret(r.Secret)) is { } bad) return Fail(bad);
        var secret = string.IsNullOrEmpty(r.Secret) ? Find(s.Id, c)?.Drive.RevealSecret() : r.Secret;
        if (string.IsNullOrEmpty(secret)) return Fail("Enter a secret key.");

        if (s.Bucket == "")
        {
            var (buckets, err) = await S3Probe.ListBucketsAsync(s, secret, ct);
            return err is null
                ? new Response { Buckets = buckets, Message = $"Connected. Found {buckets!.Count} bucket{(buckets.Count == 1 ? "" : "s")}." }
                : Fail(err);
        }
        if (await S3Probe.CheckBucketAsync(s, secret, ct) is { } e) return Fail(e);
        if (!s.Encrypted) return new Response { Message = "Connected. The bucket is accessible." };
        var crypt = string.IsNullOrEmpty(r.CryptPassword) ? Find(s.Id, c)?.Drive.RevealCryptPassword() : r.CryptPassword;
        if (string.IsNullOrEmpty(crypt)) return Fail("Choose a key file.");
        return await Rclone.CheckKeyAsync(paths, s, secret, crypt, ct) is { } wrong
            ? Fail(wrong) : new Response { Message = "Connected. The bucket is accessible and the key fits." };
    }

    async Task<Response> SaveAsync(Request r, Caller c)
    {
        if (r.Settings?.Normalized() is not { } s) return Fail("Missing settings.");
        if ((s.Validate() ?? DriveSettings.ValidateSecret(r.Secret)) is { } bad) return Fail(bad);
        Entry? old = null;
        if (s.Id != Guid.Empty && (old = Find(s.Id, c)) is null)
            return Fail("This drive doesn't exist or belongs to another user.");
        if (old is null && string.IsNullOrEmpty(r.Secret)) return Fail("Enter a secret key.");

        var others = _drives.Values.Where(e => e != old).Select(e => e.Drive.Settings).ToList();
        if (others.Any(o => o.Letter == s.Letter)) return Fail($"Another S3 drive already uses {s.Letter}:.");
        // The name becomes the network share name, which must be unique.
        if (others.Any(o => o.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase))) return Fail("Another S3 drive already has this name.");

        // A different key would hide every file already on the drive.
        if (old is not null && s.KeyFingerprint != old.Drive.Settings.KeyFingerprint)
            return Fail("Encryption can't be changed on an existing drive. Add a new drive instead and copy the files over.");
        if (old is null && s.Encrypted && string.IsNullOrEmpty(r.CryptPassword)) return Fail("Choose a key file.");
        if (s.Encrypted && (old is null || !s.SameTarget(old.Drive.Settings)))
        {
            var secret = string.IsNullOrEmpty(r.Secret) ? old!.Drive.RevealSecret() : r.Secret;
            var crypt = old is null ? r.CryptPassword! : old.Drive.RevealCryptPassword()!;
            if (await Rclone.CheckKeyAsync(paths, s, secret, crypt, CancellationToken.None) is { } wrong) return Fail(wrong);
        }

        if (old is null)
        {
            s = s with { Id = Guid.NewGuid() };
            var e = NewEntry(new StoredDrive { Settings = s, OwnerSid = c.Sid, Secret = StoredDrive.Protect(r.Secret!),
                CryptPassword = s.Encrypted ? StoredDrive.Protect(r.CryptPassword!) : null });
            store.Save(_drives.Values.Select(x => x.Drive).Append(e.Drive));
            _drives[s.Id] = e;
            Start(e);
            return List(c);
        }

        bool moved = !s.SameTarget(old.Drive.Settings);
        if (moved && old.Pending > 0 && !r.Force) return Pending(old.Pending);
        bool wasRunning = old.Session is not null;
        await StopAsync(old);
        if (moved && old.LeftOver > 0 && !r.Force)
        {
            if (wasRunning) Start(old);
            return Pending(old.LeftOver);
        }
        var updated = old.Drive with
        {
            Settings = s,
            Secret = string.IsNullOrEmpty(r.Secret) ? old.Drive.Secret : StoredDrive.Protect(r.Secret),
        };
        store.Save(_drives.Values.Select(x => x == old ? updated : x.Drive));
        old.Drive = updated;
        if (moved) { DeleteCache(s.Id); old.LeftOver = 0; }
        if (wasRunning) Start(old);
        return List(c);
    }

    void Start(Entry e) => e.Session = new MountSession(e.Drive, paths, e.Log, e.History, e.LeftOver);

    async Task StopAsync(Entry e)
    {
        if (e.Session is not { } s) return;
        await s.StopAsync();
        e.LeftOver = CountUnsent(e.Drive.Settings.Id);
        e.Session = null;
    }

    void DeleteCache(Guid id)
    {
        try { if (Directory.Exists(paths.Cache(id))) Directory.Delete(paths.Cache(id), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogWarning(e, "Could not delete the cache of {Id}", id); }
    }

    /// <summary>rclone marks cached files that still need uploading as "Dirty" in its metadata.</summary>
    int CountUnsent(Guid id)
    {
        var meta = Path.Combine(paths.Cache(id), "vfsMeta");
        if (!Directory.Exists(meta)) return 0;
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(meta, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(f));
                if (doc.RootElement.TryGetProperty("Dirty", out var d) && d.ValueKind == JsonValueKind.True) n++;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return n;
    }
}
