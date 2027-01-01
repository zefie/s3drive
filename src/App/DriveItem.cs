using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using S3Drive.Core;

namespace S3Drive.App;

/// <summary>One file in progress, for the advanced view.</summary>
public sealed record TransferRow(ActiveTransfer T)
{
    public string Name => (T.Kind == TransferKind.Download ? "↓ " : "↑ ") + T.Name;
    public double Percent => T.Size > 0 ? Math.Min(100, 100.0 * T.Bytes / T.Size) : 0;
    /// <summary>For a file being read, how much is still wanted isn't known.</summary>
    public Visibility BarVisibility => T.Kind == TransferKind.Download ? Visibility.Collapsed : Visibility.Visible;
    public string Detail => T.Kind == TransferKind.Download ? $"reading · {Format.Speed(T.Speed)}" : $"{Percent:0}% of {Format.Size(T.Size)} · {Format.Speed(T.Speed)}" +
        (T.EtaSeconds is > 0 and var s ? $" · {Format.Time(s)} left" : "");
}

/// <summary>One row in the drive list.</summary>
public sealed class DriveItem(DriveStatus status) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public DriveStatus Status { get; private set; } = status;

    public void Update(DriveStatus s)
    {
        if (s == Status) return;
        Status = s;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    /// <summary>Whether rows show speeds and files in progress.</summary>
    public static bool Advanced { get; set; }
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public Visibility AdvancedVisibility => Advanced && IsMounted ? Visibility.Visible : Visibility.Collapsed;
    public string SpeedText => $"↑ {Format.Speed(Status.Activity?.UpSpeed ?? 0)}    ↓ {Format.Speed(Status.Activity?.DownSpeed ?? 0)}";
    public List<TransferRow> Transfers => Advanced ? Status.Activity?.Files.Select(f => new TransferRow(f)).ToList() ?? [] : [];
    public string MoreText => $"and {Status.Activity?.FileCount - Status.Activity?.Files.Count} more";
    public Visibility MoreVisibility => Status.Activity is { } a && a.FileCount > a.Files.Count ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>One line for the tray tooltip.</summary>
    public string TrayText
    {
        get
        {
            var what = Status.State switch
            {
                DriveState.Mounted when Status.Message is not null => "needs attention",
                DriveState.Mounted when Status.Activity is { } a => $"↑ {Format.Speed(a.UpSpeed)} ↓ {Format.Speed(a.DownSpeed)}",
                DriveState.Mounted => "idle",
                DriveState.Connecting => "connecting",
                DriveState.Stopping => "unmounting",
                DriveState.Retrying => "offline",
                _ => "not mounted",
            };
            return $"{Letter} {what}" + (Status.PendingUploads > 0 ? $", {Status.PendingUploads} to upload" : "");
        }
    }

    public Guid Id => Status.Settings.Id;
    public string Name => Status.Settings.Name;
    public string Letter => Status.Settings.Letter + ":";
    public string Location
    {
        get
        {
            var s = Status.Settings;
            var host = s.Endpoint == "" ? "Amazon S3" : new Uri(s.Endpoint).Authority;
            return $"{host} / {s.Bucket}{(s.Prefix == "" ? "" : "/" + s.Prefix)}{(s.Encrypted ? " · encrypted" : "")}";
        }
    }

    public string StateText
    {
        get
        {
            var text = Status.State switch
            {
                DriveState.Mounted => Status.Message ?? "Mounted",
                DriveState.Connecting => "Connecting…",
                DriveState.Stopping => "Unmounting…",
                DriveState.Retrying => $"{Status.Message} Trying again shortly.",
                _ => "Not mounted",
            };
            int n = Status.PendingUploads;
            if (n == 0) return text;
            var files = n == 1 ? "1 file" : $"{n} files";
            return Status.State == DriveState.Mounted && Status.Message is null ? $"{text} · uploading {files}" : $"{text} · {files} waiting to upload";
        }
    }

    public Brush StateBrush => Status.State switch
    {
        DriveState.Mounted => Status.Message is null ? Brushes.SeaGreen : Brushes.DarkOrange,
        DriveState.Retrying => Brushes.IndianRed,
        DriveState.Unmounted => Brushes.Gray,
        _ => Brushes.DarkOrange,
    };

    public bool IsMounted => Status.State == DriveState.Mounted;
    public string ToggleText => Status.State switch
    {
        DriveState.Unmounted => "Mount",
        DriveState.Mounted or DriveState.Stopping => "Unmount",
        _ => "Stop",
    };
    public bool CanToggle => Status.CanEdit && Status.State != DriveState.Stopping;
    public Visibility EditVisibility => Status.CanEdit ? Visibility.Visible : Visibility.Collapsed;
}
