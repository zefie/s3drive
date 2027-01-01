using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using S3Drive.Core;

namespace S3Drive.Service;

public sealed record Paths(string Data)
{
    public string Config => Path.Combine(Data, "drives.json");
    public string Cache(Guid id) => Path.Combine(Data, "cache", id.ToString("N"));
    public string Log(Guid id) => Path.Combine(Data, "logs", id.ToString("N") + ".log");
    public string History(Guid id) => Path.Combine(Data, "history", id.ToString("N") + ".json");
    public string Rclone => Path.Combine(AppContext.BaseDirectory, "rclone.exe");
}

public sealed record StoredDrive
{
    public required DriveSettings Settings { get; init; }
    public required string OwnerSid { get; init; }
    /// <summary>DPAPI-encrypted for the service's own account.</summary>
    public required string Secret { get; init; }

    /// <summary>Password derived from the PuTTY key, protected the same way. Null when the drive isn't encrypted.</summary>
    public string? CryptPassword { get; init; }

    public string RevealSecret() => Reveal(Secret);
    public string? RevealCryptPassword() => CryptPassword is null ? null : Reveal(CryptPassword);

    static string Reveal(string v) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(v), null, DataProtectionScope.CurrentUser));

    public static string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
}

public sealed class ConfigStore(Paths paths)
{
    static readonly JsonSerializerOptions Json = new(Ipc.Json) { WriteIndented = true };

    public List<StoredDrive> Load() =>
        File.Exists(paths.Config)
            ? JsonSerializer.Deserialize<List<StoredDrive>>(File.ReadAllText(paths.Config), Json) ?? []
            : [];

    public void Save(IEnumerable<StoredDrive> drives)
    {
        // Write then swap, so a power cut can't leave a half-written file.
        var tmp = paths.Config + ".tmp";
        using (var f = File.Create(tmp))
        {
            JsonSerializer.Serialize(f, drives.ToList(), Json);
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, paths.Config, overwrite: true);
    }
}
