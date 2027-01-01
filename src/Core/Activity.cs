using System.Globalization;

namespace S3Drive.Core;

public enum TransferKind { Upload, Download, ServerCopy }

/// <summary>A file being sent or read right now.</summary>
public sealed record ActiveTransfer
{
    public TransferKind Kind { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long Bytes { get; init; }
    public double Speed { get; init; }
    public int? EtaSeconds { get; init; }
}

/// <summary>What a mounted drive is doing. Null on a drive that is idle.</summary>
public sealed record DriveActivity
{
    /// <summary>Bytes per second.</summary>
    public double UpSpeed { get; init; }
    public double DownSpeed { get; init; }
    public List<ActiveTransfer> Files { get; init; } = [];
    /// <summary>All files in progress; Files holds only the first few.</summary>
    public int FileCount { get; init; }
}

/// <summary>A finished transfer.</summary>
public sealed record HistoryItem
{
    public DateTimeOffset Finished { get; init; }
    public TransferKind Kind { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    /// <summary>Bytes moved. For reads this can be less than the size, because programs often read only part of a file.</summary>
    public long Bytes { get; init; }
    public double Seconds { get; init; }
    public string? Error { get; init; }
}

public static class Format
{
    /// <summary>1024-based with the same unit names as Explorer.</summary>
    public static string Size(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int u = 0;
        while (bytes >= 999.5 && u < units.Length - 1) { bytes /= 1024; u++; }
        return bytes.ToString(u == 0 || bytes >= 99.95 ? "0" : "0.0", CultureInfo.CurrentCulture) + " " + units[u];
    }

    public static string Speed(double bytesPerSecond) => Size(bytesPerSecond) + "/s";

    public static string Time(int seconds) =>
        seconds < 60 ? $"{seconds} s" : seconds < 3600 ? $"{seconds / 60} min {seconds % 60} s" : $"{seconds / 3600} h {seconds % 3600 / 60} min";
}
