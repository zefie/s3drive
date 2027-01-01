using System.Text.RegularExpressions;

namespace S3Drive.Core;

/// <summary>Everything about a drive except its secret key, which only ever travels GUI -> service.</summary>
public sealed record DriveSettings
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    /// <summary>Server URL. Empty means Amazon S3.</summary>
    public string Endpoint { get; init; } = "";
    public string Region { get; init; } = "us-east-1";
    public string Bucket { get; init; } = "";
    /// <summary>Optional folder inside the bucket to use as the drive root.</summary>
    public string Prefix { get; init; } = "";
    public string AccessKey { get; init; } = "";
    public bool PathStyle { get; init; } = true;
    public bool SkipTlsVerify { get; init; }
    public string Letter { get; init; } = "S";
    public bool ReadOnly { get; init; }
    public bool AutoMount { get; init; } = true;
    public bool AllUsers { get; init; }
    public bool NetworkDrive { get; init; } = true;
    /// <summary>Use the upload time as "date modified", which avoids one request per file when listing.</summary>
    public bool FastListing { get; init; } = true;
    public int CacheLimitGb { get; init; } = 10;
    /// <summary>How many pieces of one large file are sent at the same time, each on its own connection.</summary>
    public int UploadParts { get; init; } = 16;
    /// <summary>Total size to show in Explorer, because S3 can't report one. 0 shows no real sizes.</summary>
    public int DriveSizeGb { get; init; }
    /// <summary>Fingerprint of the PuTTY key that encrypts this drive. Empty means not encrypted. Fixed once the drive exists.</summary>
    public string KeyFingerprint { get; init; } = "";
    public string KeyComment { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Encrypted => KeyFingerprint != "";

    public DriveSettings Normalized() => this with
    {
        Name = (Name ?? "").Trim(),
        Endpoint = (Endpoint ?? "").Trim().TrimEnd('/'),
        Region = string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region.Trim(),
        Bucket = (Bucket ?? "").Trim(),
        Prefix = (Prefix ?? "").Trim().Replace('\\', '/').Trim('/'),
        AccessKey = (AccessKey ?? "").Trim(),
        KeyFingerprint = (KeyFingerprint ?? "").Trim(),
        KeyComment = new string((KeyComment ?? "").Where(c => !char.IsControl(c)).Take(100).ToArray()),
        Letter = (Letter ?? "").Trim().TrimEnd(':').ToUpperInvariant(),
    };

    /// <summary>True when both settings point at the same data, so cached files stay valid.</summary>
    public bool SameTarget(DriveSettings o) =>
        Endpoint == o.Endpoint && Bucket == o.Bucket && Prefix == o.Prefix;

    /// <summary>Checks the connection fields only. Returns an error message or null.</summary>
    public string? ValidateConnection()
    {
        if (Endpoint != "")
        {
            if (Endpoint.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return "The server address can't contain spaces.";
            if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
                return "The server address must start with http:// or https://, for example http://192.168.1.10:9000.";
            if (u.UserInfo != "" || u.Query != "" || u.Fragment != "" || u.AbsolutePath != "/")
                return "The server address must be only the host and port, for example http://192.168.1.10:9000.";
        }
        if (!Regex.IsMatch(Region, @"\A[A-Za-z0-9-]{1,64}\z")) return "The region contains invalid characters.";
        if (Unsupported(AccessKey)) return "This access key contains a sequence that isn't supported (%( or a leading ` or \"\"\").";
        if (AccessKey == "" || AccessKey.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return "Enter an access key.";
        return null;
    }

    /// <summary>S3 keys never contain spaces; one usually means a bad copy and paste.</summary>
    public static string? ValidateSecret(string? secret) =>
        secret is null ? null
        : secret.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? "The secret key can't contain spaces."
        : Unsupported(secret) ? "This secret key contains a sequence that isn't supported (%( or a leading ` or \"\"\")."
        : null;

    /// <summary>rclone's config format rewrites these, and has no way to escape them.</summary>
    static bool Unsupported(string key) => key.Contains("%(") || key.StartsWith('`') || key.StartsWith("\"\"\"");

    public string? Validate()
    {
        if (Name == "") return "Enter a name.";
        if (Name.Length > 32) return "The name can be at most 32 characters.";
        if (Name.Any(c => char.IsControl(c) || "\\/:*?\"<>|,".Contains(c)))
            return "The name can't contain \\ / : * ? \" < > | or commas.";
        if (ValidateConnection() is { } e) return e;
        if (!Regex.IsMatch(Bucket, @"\A[A-Za-z0-9][A-Za-z0-9._-]{1,62}\z")) return "Enter a valid bucket name.";
        if (Prefix.Any(char.IsControl) || Prefix.Split('/').Any(p => p is "." or ".."))
            return "The folder contains invalid characters.";
        if (!Regex.IsMatch(Letter, @"\A[D-Z]\z")) return "Choose a drive letter from D to Z.";
        if (Encrypted && !Regex.IsMatch(KeyFingerprint, @"\ASHA256:[A-Za-z0-9+/]{43}\z")) return "The key fingerprint is invalid.";
        if (CacheLimitGb is < 1 or > 100_000) return "The cache limit must be at least 1 GB.";
        if (UploadParts is < 1 or > 64) return "Parallel parts must be between 1 and 64.";
        if (DriveSizeGb is < 0 or > 10_000_000) return "Enter the drive size in whole GB, or leave it empty.";
        return null;
    }
}

public enum DriveState { Unmounted, Connecting, Mounted, Retrying, Stopping }

public sealed record DriveStatus
{
    public required DriveSettings Settings { get; init; }
    public DriveState State { get; init; }
    public string? Message { get; init; }
    /// <summary>Files written to the drive that have not reached the server yet.</summary>
    public int PendingUploads { get; init; }
    public DriveActivity? Activity { get; init; }
    public bool CanEdit { get; init; }
}

public enum Op { List, Save, Remove, Mount, Unmount, Test, Log, History, ClearHistory }

public sealed record Request
{
    public Op Op { get; init; }
    public Guid Id { get; init; }
    public DriveSettings? Settings { get; init; }
    /// <summary>Null keeps the secret that is already stored.</summary>
    public string? Secret { get; init; }
    /// <summary>Password derived from the PuTTY key. Needed only when adding an encrypted drive.</summary>
    public string? CryptPassword { get; init; }
    /// <summary>Go ahead even if files that were not uploaded yet would be lost.</summary>
    public bool Force { get; init; }
}

public sealed record Response
{
    public string? Error { get; init; }
    /// <summary>The request was refused only because of pending uploads; Force overrides.</summary>
    public bool NeedsForce { get; init; }
    public List<DriveStatus>? Drives { get; init; }
    public List<string>? Buckets { get; init; }
    public string? Message { get; init; }
    public string? Log { get; init; }
    /// <summary>Newest first.</summary>
    public List<HistoryItem>? History { get; init; }
    public bool WinFspInstalled { get; init; }
}
