using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using S3Drive.Core;

namespace S3Drive.Service;

/// <summary>Keeps one drive mounted: runs rclone, watches it, and retries until stopped.</summary>
public sealed class MountSession
{
    readonly StoredDrive _drive;
    readonly Paths _paths;
    readonly CancellationTokenSource _stop = new();
    readonly Task _loop;
    readonly DriveLog _log;
    readonly TransferHistory _history;
    /// <summary>Time since an upload last moved, or since there was nothing to upload.</summary>
    readonly Stopwatch _progress = Stopwatch.StartNew();

    public DriveState State { get; private set; } = DriveState.Connecting;
    public string? Message { get; private set; }
    public int PendingUploads { get; private set; }
    public DriveActivity? Activity { get; private set; }

    public MountSession(StoredDrive drive, Paths paths, DriveLog log, TransferHistory history, int pending)
    {
        (_drive, _paths, _log, _history, PendingUploads) = (drive, paths, log, history, pending);
        _loop = Task.Run(RunAsync);
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        (State, Message) = (DriveState.Stopping, null);
        await _loop;
    }

    void Set(DriveState s, string? msg)
    {
        if (_stop.IsCancellationRequested) return;
        if (msg is not null && msg != Message) _log.Add("S3 Drive: " + msg);
        (State, Message) = (s, msg);
    }

    async Task RunAsync()
    {
        var ct = _stop.Token;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            string error;
            var started = Stopwatch.StartNew();
            try
            {
                if (failures == 0) Set(DriveState.Connecting, null);
                error = await MountOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { error = e.Message; }
            if (ct.IsCancellationRequested) break;

            failures = started.Elapsed > TimeSpan.FromMinutes(2) ? 1 : failures + 1;
            Set(DriveState.Retrying, error);
            // 2, 4, 8 ... 60 seconds
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(failures, 6)))), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Runs until the mount ends. Returns the reason; only a stop request is a normal end.</summary>
    async Task<string> MountOnceAsync(CancellationToken ct)
    {
        var s = _drive.Settings;
        if (!Native.WinFspInstalled()) return "WinFsp is not installed. Run the S3 Drive setup again to add it.";
        if (Native.LetterInUse(s.Letter)) return $"Drive letter {s.Letter}: is already in use.";
        var secret = _drive.RevealSecret();
        if (await S3Probe.CheckBucketAsync(s, secret, ct) is { } problem) return problem;

        int port = FreePort();
        var rcPass = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var rc = RcClient(port, rcPass);
        var conf = Path.Combine(_paths.Data, s.Id.ToString("N") + ".conf");
        using var p = new Process { StartInfo = BuildStart(s, conf, port, rcPass) };
        string? lastError = null;
        var tracker = new TransferTracker(_history);
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) _log.Add(e.Data); };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            _log.Add(e.Data);
            if (e.Data.Contains("ERROR") || e.Data.Contains("CRITICAL") || e.Data.Contains("Fatal")) lastError = e.Data;
        };
        try
        {
            await Rclone.WriteConfigAsync(_paths, conf, s, secret, _drive.RevealCryptPassword(), ct);
            p.Start();
            Native.KillWithUs(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            var wait = Stopwatch.StartNew();
            while (!Native.LetterInUse(s.Letter))
            {
                if (p.HasExited) return Reason();
                if (wait.Elapsed > TimeSpan.FromSeconds(45)) return "The drive did not appear within 45 seconds.";
                await Task.Delay(200, ct);
            }
            File.Delete(conf);
            Set(DriveState.Mounted, null);

            while (!p.HasExited)
            {
                // rclone remembers only its last 100 finished files, so look more often while many small ones go out.
                await PollAsync(rc, tracker, ct);
                await Task.WhenAny(p.WaitForExitAsync(ct), Task.Delay(PendingUploads > 0 ? 250 : 1000, ct));
                ct.ThrowIfCancellationRequested();
            }
            return Reason();
        }
        finally
        {
            // Catch what finished since the last look.
            if (State == DriveState.Mounted || ct.IsCancellationRequested)
                if (Started(p) && !p.HasExited) await PollAsync(rc, tracker, CancellationToken.None);
            Activity = null;
            _history.Save(true);
            await QuitAsync(p, rc);
            File.Delete(conf);
        }

        string Reason() => lastError is null ? $"rclone stopped unexpectedly (exit code {p.ExitCode})." : $"rclone stopped: {lastError}";
    }

    ProcessStartInfo BuildStart(DriveSettings s, string conf, int port, string rcPass)
    {
        var cache = _paths.Cache(s.Id);
        Directory.CreateDirectory(cache);
        var psi = new ProcessStartInfo(_paths.Rclone)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = cache,
        };
        // Every value is its own argument and the user's values are validated, so nothing can add options.
        string[] args =
        [
            "mount", Rclone.Remote(s), s.Letter + ":",
            "--volname=" + s.Name,
            "--vfs-cache-mode=full",
            "--cache-dir=" + cache,
            $"--vfs-cache-max-size={s.CacheLimitGb}G",
            // Files that still have to be uploaded may exceed the limit. Look often, so the excess goes soon after the upload.
            "--vfs-cache-poll-interval=10s",
            "--vfs-cache-max-age=168h",
            "--vfs-write-back=3s",
            "--dir-cache-time=30s",
            "--rc", $"--rc-addr=127.0.0.1:{port}",
            "--log-level=INFO",
            "-o", "FileSecurity=" + Sddl(s.AllUsers),
        ];
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (s.DriveSizeGb > 0)
        {
            // Counts the used space by listing the bucket, at most once per dir-cache-time.
            psi.ArgumentList.Add($"--vfs-disk-space-total-size={s.DriveSizeGb}G");
            psi.ArgumentList.Add("--vfs-used-is-size");
        }
        if (s.NetworkDrive) psi.ArgumentList.Add("--network-mode");
        if (s.ReadOnly) psi.ArgumentList.Add("--read-only");
        if (s.FastListing) psi.ArgumentList.Add("--use-server-modtime");
        if (s.SkipTlsVerify) psi.ArgumentList.Add("--no-check-certificate");

        Rclone.CleanEnvironment(psi, conf);
        // Through the environment, because command lines are visible to every user.
        psi.Environment["RCLONE_RC_USER"] = "s3drive";
        psi.Environment["RCLONE_RC_PASS"] = rcPass;
        return psi;
    }

    /// <summary>Who can open files on the drive: everyone, or the owner plus SYSTEM and administrators.</summary>
    string Sddl(bool everyone) => everyone
        ? "D:P(A;;FA;;;WD)"
        : $"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;{_drive.OwnerSid})";

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static HttpClient RcClient(int port, string pass)
    {
        var c = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(5),
        };
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes("s3drive:" + pass)));
        return c;
    }

    async Task PollAsync(HttpClient rc, TransferTracker tracker, CancellationToken ct)
    {
        async Task<JsonDocument> Call(string command)
        {
            using var r = await rc.PostAsync(command, null, ct);
            return JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        }
        try
        {
            Activity = await tracker.PollAsync(Call);
            _history.Save();
            using var doc = await Call("vfs/stats");
            if (!doc.RootElement.TryGetProperty("diskCache", out var d)) return;
            PendingUploads = d.GetProperty("uploadsInProgress").GetInt32() + d.GetProperty("uploadsQueued").GetInt32();
            if (PendingUploads == 0 || Activity is { UpSpeed: > 0 }) _progress.Restart();
            Set(DriveState.Mounted, d.TryGetProperty("outOfSpace", out var o) && o.GetBoolean()
                ? "The cache disk is full. Free some space on it."
                : _progress.Elapsed > TimeSpan.FromSeconds(30)
                ? "The server isn't taking uploads right now. They are safe on this PC and continue by themselves." : null);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is TaskCanceledException && !ct.IsCancellationRequested)) { }
    }

    static bool Started(Process p)
    {
        try { _ = p.Id; return true; }
        catch (InvalidOperationException) { return false; }
    }

    static async Task QuitAsync(Process p, HttpClient rc)
    {
        if (!Started(p) || p.HasExited) return;
        try { using var _ = await rc.PostAsync("core/quit", null); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        using var t = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(t.Token); }
        catch (OperationCanceledException)
        {
            // Unsent files are on disk in the cache and are uploaded on the next mount.
            p.Kill();
            await p.WaitForExitAsync();
        }
    }
}

/// <summary>Per-drive log file, capped at about 1 MB plus one older file.</summary>
public sealed class DriveLog(string path)
{
    readonly Lock _lock = new();

    public void Add(string line)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (new FileInfo(path) is { Exists: true, Length: > 1_000_000 }) File.Move(path, path + ".old", true);
                bool stamped = line.Length > 10 && char.IsAsciiDigit(line[0]) && line[4] == '/';
                File.AppendAllText(path, (stamped ? line : $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {line}") + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }

    public string Tail(int lines = 500)
    {
        lock (_lock) return File.Exists(path) ? string.Join(Environment.NewLine, File.ReadLines(path).TakeLast(lines)) : "";
    }

    public void Delete()
    {
        lock (_lock) { File.Delete(path); File.Delete(path + ".old"); }
    }
}
