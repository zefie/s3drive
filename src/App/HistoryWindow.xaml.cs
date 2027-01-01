using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using S3Drive.Core;

namespace S3Drive.App;

/// <summary>One line of the history. A record, so unchanged lines compare equal and keep their place.</summary>
public sealed record HistoryRow(HistoryItem Item)
{
    public string Time => Item.Finished.LocalDateTime.ToString("g");
    public string What => Item.Kind switch { TransferKind.Upload => "↑ Upload", TransferKind.Download => "↓ Read", _ => "Server copy" };
    public string Name => Item.Name;
    public string Size => Item.Kind == TransferKind.Download && Item.Bytes < Item.Size
        ? $"{Format.Size(Item.Bytes)} of {Format.Size(Item.Size)}" : Format.Size(Item.Size);
    public string Speed => Item.Error is null && Item.Seconds >= 0.05 && Item.Bytes > 0 ? Format.Speed(Item.Bytes / Item.Seconds) : "";
    public string Result => Item.Error is null ? "Done" : "Failed";
    public string? Error => Item.Error;
    public Brush ResultBrush => Item.Error is null ? Brushes.SeaGreen : Brushes.IndianRed;
}

public partial class HistoryWindow : Window
{
    readonly Guid _id;
    readonly ObservableCollection<HistoryRow> _rows = [];
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _busy;

    public HistoryWindow(DriveItem drive)
    {
        InitializeComponent();
        _id = drive.Id;
        Title = $"History: {drive.Name} ({drive.Letter})";
        List.ItemsSource = _rows;
        Summary.Text = "Loading…";
        _timer.Tick += async (_, _) => await LoadAsync(Op.History);
        Loaded += async (_, _) => { await LoadAsync(Op.History); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    async Task LoadAsync(Op op)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var r = await Ipc.CallAsync(new Request { Op = op, Id = _id });
            if (r.History is null) { Summary.Text = r.Error ?? "No answer from the service."; return; }
            Show(r.History);
        }
        catch (Exception e) { Summary.Text = e.Message; }
        finally { _busy = false; }
    }

    void Show(List<HistoryItem> items)
    {
        var rows = items.Select(i => new HistoryRow(i)).ToList();
        var keep = rows.ToHashSet();
        // Change only what differs, so scrolling and selection survive.
        for (int i = _rows.Count - 1; i >= 0; i--) if (!keep.Contains(_rows[i])) _rows.RemoveAt(i);
        for (int i = 0; i < rows.Count; i++)
            if (i >= _rows.Count || _rows[i] != rows[i]) _rows.Insert(i, rows[i]);
        while (_rows.Count > rows.Count) _rows.RemoveAt(_rows.Count - 1);

        long Sum(TransferKind k) => items.Where(i => i.Kind == k && i.Error is null).Sum(i => i.Bytes);
        int failed = items.Count(i => i.Error is not null);
        Summary.Text = items.Count == 0 ? "Nothing yet. Finished uploads and reads appear here."
            : $"{items.Count} entries · {Format.Size(Sum(TransferKind.Upload))} uploaded · {Format.Size(Sum(TransferKind.Download))} read" +
              (failed == 0 ? "" : $" · {failed} failed");
        ClearButton.IsEnabled = items.Count > 0;
    }

    async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Clear this drive's history? Your files are not affected.", "S3 Drive",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        while (_busy) await Task.Delay(50);
        await LoadAsync(Op.ClearHistory);
    }
}
