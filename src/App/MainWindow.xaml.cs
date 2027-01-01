using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using S3Drive.Core;

namespace S3Drive.App;

public partial class MainWindow : Window
{
    readonly ObservableCollection<DriveItem> _items = [];
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool _polling;

    /// <summary>Raised when a drive goes offline, for a tray notification.</summary>
    public event Action<string>? Alert;
    /// <summary>Raised after each refresh with the text for the tray icon's tooltip.</summary>
    public event Action<string>? TrayText;

    const string SettingsKey = @"HKEY_CURRENT_USER\Software\S3Drive";

    public MainWindow()
    {
        InitializeComponent();
        AdvancedBox.IsChecked = Registry.GetValue(SettingsKey, "Advanced", 0) is 1;
        List.ItemsSource = _items;
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing only hides the window; Exit is in the tray menu. Drives stay mounted either way.
        e.Cancel = true;
        Hide();
    }

    async Task RefreshAsync()
    {
        if (_polling) return;
        _polling = true;
        try { Apply(await Ipc.CallAsync(new Request { Op = Op.List })); }
        catch (ServiceUnavailableException e) { ShowBanner(e.Message, "Start service"); }
        catch (Exception e) { ShowBanner(e.Message, null); }
        finally { _polling = false; }
    }

    void ShowBanner(string text, string? button)
    {
        BannerText.Text = text;
        BannerButton.Content = button;
        BannerButton.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
        Banner.Visibility = Visibility.Visible;
        AddButton.IsEnabled = false;
        _items.Clear();
        TrayText?.Invoke("S3 Drive\n" + text);
        EmptyText.Visibility = Visibility.Collapsed;
    }

    void Apply(Response r)
    {
        if (r.Drives is null) return;
        if (r.WinFspInstalled) Banner.Visibility = Visibility.Collapsed;
        else ShowBannerKeepList("WinFsp, the driver that makes drives possible, is missing. Run the S3 Drive setup again to install it.");
        AddButton.IsEnabled = true;

        foreach (var gone in _items.Where(i => r.Drives.All(d => d.Settings.Id != i.Id)).ToList()) _items.Remove(gone);
        for (int n = 0; n < r.Drives.Count; n++)
        {
            var d = r.Drives[n];
            var item = _items.FirstOrDefault(i => i.Id == d.Settings.Id);
            if (item is null)
            {
                _items.Insert(n, new DriveItem(d));
                if (d.State == DriveState.Mounted) NotifyExplorer(d.Settings.Letter, true);
                continue;
            }
            var before = item.Status;
            item.Update(d);
            if (_items.IndexOf(item) != n) _items.Move(_items.IndexOf(item), n);
            bool was = before.State == DriveState.Mounted, now = d.State == DriveState.Mounted;
            if (was != now) NotifyExplorer(was ? before.Settings.Letter : d.Settings.Letter, now);
            if (was && d.State == DriveState.Retrying) Alert?.Invoke($"{d.Settings.Name} ({d.Settings.Letter}:) went offline. {d.Message}");
        }
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TrayText?.Invoke(string.Join("\n", _items.Select(i => i.TrayText).Prepend("S3 Drive")));
    }

    void Advanced_Changed(object sender, RoutedEventArgs e)
    {
        DriveItem.Advanced = AdvancedBox.IsChecked == true;
        foreach (var i in _items) i.Refresh();
        if (IsLoaded) Registry.SetValue(SettingsKey, "Advanced", DriveItem.Advanced ? 1 : 0);
    }

    void History_Click(object sender, RoutedEventArgs e) => new HistoryWindow(Item(sender)) { Owner = this }.Show();

    void ShowBannerKeepList(string text)
    {
        BannerText.Text = text;
        BannerButton.Visibility = Visibility.Collapsed;
        Banner.Visibility = Visibility.Visible;
    }

    void Banner_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("sc.exe", $"start {Ipc.ServiceName}")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Win32Exception) { } // the user declined the prompt
    }

    /// <summary>Sends a request, showing errors. Asks before anything that would lose unsent files.</summary>
    async Task<Response?> SendAsync(Request r)
    {
        try
        {
            var res = await Ipc.CallAsync(r);
            if (res.NeedsForce)
            {
                if (MessageBox.Show(this, res.Error + "\n\nContinue and lose them?", "S3 Drive",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return null;
                res = await Ipc.CallAsync(r with { Force = true });
            }
            if (res.Error is not null) { ShowError(res.Error); return null; }
            Apply(res);
            return res;
        }
        catch (Exception e) { ShowError(e.Message); return null; }
    }

    void ShowError(string m) => MessageBox.Show(this, m, "S3 Drive", MessageBoxButton.OK, MessageBoxImage.Error);

    static DriveItem Item(object sender) => (DriveItem)((FrameworkElement)sender).DataContext;

    void Add_Click(object sender, RoutedEventArgs e) =>
        new EditWindow(null, _items.Select(i => i.Status.Settings)) { Owner = this }.ShowDialogThen(RefreshAsync);

    void Edit_Click(object sender, RoutedEventArgs e) =>
        new EditWindow(Item(sender).Status.Settings, _items.Select(i => i.Status.Settings)) { Owner = this }.ShowDialogThen(RefreshAsync);

    void Open_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Item(sender).Letter + "\\") { UseShellExecute = true }); }
        catch (Win32Exception ex) { ShowError(ex.Message); }
    }

    async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        var b = (Button)sender;
        b.IsHitTestVisible = false;
        await SendAsync(new Request { Op = item.Status.State == DriveState.Unmounted ? Op.Mount : Op.Unmount, Id = item.Id });
        b.IsHitTestVisible = true;
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        b.ContextMenu!.DataContext = b.DataContext;
        b.ContextMenu.PlacementTarget = b;
        b.ContextMenu.IsOpen = true;
    }

    async void Log_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        if (await SendAsync(new Request { Op = Op.Log, Id = item.Id }) is not { } r) return;
        var box = new TextBox
        {
            Text = string.IsNullOrEmpty(r.Log) ? "The log is empty." : r.Log, IsReadOnly = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        box.Loaded += (_, _) => box.ScrollToEnd();
        new Window { Title = $"Log: {item.Name}", Width = 900, Height = 500, Content = box, Owner = this, Icon = Icon }.Show();
    }

    async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        if (MessageBox.Show(this, $"Remove the drive \"{item.Name}\" ({item.Letter})?\n\nFiles in the bucket are not deleted." +
                (item.Status.Settings.Encrypted ? $"\n\nThey are encrypted. To open them again you need the PuTTY key {item.Status.Settings.KeyComment}\n{item.Status.Settings.KeyFingerprint}" : ""),
                "S3 Drive", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            await SendAsync(new Request { Op = Op.Remove, Id = item.Id });
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    static extern void SHChangeNotify(int ev, uint flags, string path, nint unused);

    /// <summary>The service lives in another session, so tell this user's Explorer that a drive came or went.</summary>
    static void NotifyExplorer(string letter, bool added) =>
        SHChangeNotify(added ? 0x100 : 0x80, 0x0005, letter + ":\\", 0); // SHCNE_DRIVEADD / DRIVEREMOVED, SHCNF_PATHW
}

static class DialogExtensions
{
    public static async void ShowDialogThen(this Window w, Func<Task> after)
    {
        if (w.ShowDialog() == true) await after();
    }
}
