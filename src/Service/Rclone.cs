using System.Diagnostics;
using System.Text;
using S3Drive.Core;

namespace S3Drive.Service;

/// <summary>Writes rclone's config and runs its short helper commands.</summary>
public static class Rclone
{
    /// <summary>
    /// Writes the connection for rclone. It has to be a file: when settings come from the environment, rclone puts a
    /// hash of them in its cache folder's name, so a changed key would strand files that were not uploaded yet.
    /// The data folder is readable by SYSTEM and administrators only, and callers delete the file as soon as they can.
    /// </summary>
    public static async Task WriteConfigAsync(Paths paths, string file, DriveSettings s, string secret, string? cryptPassword, CancellationToken ct)
    {
        var lines = new List<string>
        {
            "[s3]", "type = s3",
            "provider = " + (s.Endpoint == "" ? "AWS" : "Minio"),
            "region = " + s.Region,
            "access_key_id = " + s.AccessKey,
            "secret_access_key = " + secret,
            "force_path_style = " + (s.PathStyle ? "true" : "false"),
            "no_check_bucket = true",
            // HTTP/2 would send all parts over one connection, which is many times slower on a long or lossy line.
            "disable_http2 = true",
            "upload_concurrency = " + s.UploadParts,
        };
        if (s.Endpoint != "") lines.Add("endpoint = " + s.Endpoint);
        if (s.Encrypted)
        {
            if (string.IsNullOrEmpty(cryptPassword)) throw new InvalidOperationException("The drive's encryption key is missing.");
            var (code, obscured, _) = await RunAsync(paths, null, ["obscure", "-"], cryptPassword, ct);
            if (code != 0 || obscured.Trim() == "") throw new InvalidOperationException("rclone could not prepare the encryption key.");
            lines.AddRange(["[crypt]", "type = crypt", "remote = " + S3Path(s), "password = " + obscured.Trim(),
                "filename_encryption = standard", "directory_name_encryption = true"]);
        }
        await File.WriteAllLinesAsync(file, lines, ct);
    }

    static string S3Path(DriveSettings s) => "s3:" + s.Bucket + (s.Prefix == "" ? "" : "/" + s.Prefix);

    /// <summary>What to mount: the bucket, or the decrypting layer over it.</summary>
    public static string Remote(DriveSettings s) => s.Encrypted ? "crypt:" : S3Path(s);

    public static void CleanEnvironment(ProcessStartInfo psi, string? config)
    {
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(k);
        psi.Environment["RCLONE_CONFIG"] = config ?? "NUL";
    }

    /// <summary>
    /// rclone silently hides files it can't decrypt, so a wrong key looks like an empty drive. Refuse up front instead:
    /// returns an error when the target has files and the key opens none of them.
    /// </summary>
    public static async Task<string?> CheckKeyAsync(Paths paths, DriveSettings s, string secret, string cryptPassword, CancellationToken ct)
    {
        var (names, error) = await S3Probe.SampleNamesAsync(s, secret, ct);
        if (error is not null) return error;
        if (names!.Count == 0) return null;
        var file = Path.Combine(paths.Data, Guid.NewGuid().ToString("N") + ".conf");
        try
        {
            await WriteConfigAsync(paths, file, s, secret, cryptPassword, ct);
            var (code, output, err) = await RunAsync(paths, file, ["cryptdecode", "--", "crypt:", .. names], null, ct);
            if (code != 0) return "Could not check the encryption key: " + err.Trim();
            bool any = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(l => !l.TrimEnd().EndsWith("\t Failed to decrypt"));
            return any ? null
                : "This location already has files, and this key can't read any of them. Either they belong to another key or they " +
                  "aren't encrypted. Use the right key, or choose an empty bucket or a new folder.";
        }
        finally { File.Delete(file); }
    }

    static async Task<(int Code, string Out, string Err)> RunAsync(Paths paths, string? config, string[] args, string? input, CancellationToken ct)
    {
        var utf8 = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(paths.Rclone, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        CleanEnvironment(psi, config);
        using var p = Process.Start(psi)!;
        try
        {
            Native.KillWithUs(p);
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(20));
            var o = p.StandardOutput.ReadToEndAsync(t.Token);
            var e = p.StandardError.ReadToEndAsync(t.Token);
            if (input is not null) await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
            await p.WaitForExitAsync(t.Token);
            return (p.ExitCode, await o, await e);
        }
        finally { if (!p.HasExited) p.Kill(); }
    }
}
