using System.IO;
using System.Windows;
using System.Windows.Media;
using S3Drive.Core;

namespace S3Drive.App;

public partial class EditWindow : Window
{
    readonly DriveSettings _start;

    public EditWindow(DriveSettings? existing, IEnumerable<DriveSettings> all)
    {
        InitializeComponent();
        Title = existing is null ? "Add drive" : "Edit drive";
        SecretHint.Visibility = existing is null ? Visibility.Collapsed : Visibility.Visible;

        var used = DriveInfo.GetDrives().Select(d => d.Name[..1])
            .Concat(all.Select(s => s.Letter)).Where(l => l != existing?.Letter).ToHashSet();
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => ((char)c).ToString()).Where(l => !used.Contains(l)).ToList();
        LetterBox.ItemsSource = free.Select(l => l + ":");

        _start = existing ?? new DriveSettings { Letter = free.Contains("S") ? "S" : free.LastOrDefault() ?? "" };
        NameBox.Text = _start.Name;
        EndpointBox.Text = existing is null ? "http://" : _start.Endpoint;
        AccessBox.Text = _start.AccessKey;
        BucketBox.Text = _start.Bucket;
        PrefixBox.Text = _start.Prefix;
        LetterBox.SelectedItem = _start.Letter + ":";
        AutoBox.IsChecked = _start.AutoMount;
        ReadOnlyBox.IsChecked = _start.ReadOnly;
        AllUsersBox.IsChecked = _start.AllUsers;
        RegionBox.Text = _start.Region;
        CacheBox.Text = _start.CacheLimitGb.ToString();
        PartsBox.Text = _start.UploadParts.ToString();
        SizeBox.Text = _start.DriveSizeGb > 0 ? _start.DriveSizeGb.ToString() : "";
        PathStyleBox.IsChecked = _start.PathStyle;
        TlsBox.IsChecked = _start.SkipTlsVerify;
        NetworkBox.IsChecked = _start.NetworkDrive;
        FastBox.IsChecked = _start.FastListing;
        EncryptBox.IsChecked = _start.Encrypted;
        if (existing is null)
            KeyInfo.Text = "Back up this key file. Without it the files can never be read again, and it can't be swapped for another key later.";
        else
        {
            EncryptBox.IsEnabled = false; // fixed once the drive exists
            KeyInput.Visibility = Visibility.Collapsed;
            KeyInfo.Text = $"Encrypted with the PuTTY key {_start.KeyComment}\n{_start.KeyFingerprint}";
        }
        Loaded += (_, _) => NameBox.Focus();
    }

    DriveSettings Read()
    {
        return (_start with
        {
            Name = NameBox.Text,
            Endpoint = EndpointBox.Text,
            AccessKey = AccessBox.Text,
            Bucket = BucketBox.Text,
            Prefix = PrefixBox.Text,
            Letter = LetterBox.SelectedItem as string ?? "",
            AutoMount = AutoBox.IsChecked == true,
            ReadOnly = ReadOnlyBox.IsChecked == true,
            AllUsers = AllUsersBox.IsChecked == true,
            Region = RegionBox.Text,
            CacheLimitGb = int.TryParse(CacheBox.Text, out var gb) ? gb : 0,
            UploadParts = int.TryParse(PartsBox.Text, out var parts) ? parts : 0,
            DriveSizeGb = SizeBox.Text.Trim() == "" ? 0 : int.TryParse(SizeBox.Text, out var size) ? size : -1,
            PathStyle = PathStyleBox.IsChecked == true,
            SkipTlsVerify = TlsBox.IsChecked == true,
            NetworkDrive = NetworkBox.IsChecked == true,
            FastListing = FastBox.IsChecked == true,
        }).Normalized();
    }

    void Encrypt_Changed(object sender, RoutedEventArgs e) =>
        EncryptPanel.Visibility = EncryptBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "PuTTY private keys (*.ppk)|*.ppk|All files|*.*" };
        if (d.ShowDialog(this) == true) KeyBox.Text = d.FileName;
    }

    /// <summary>
    /// Adds the encryption key for a new drive. The key file is read here, as the signed-in user; the service only
    /// receives the password derived from it. Returns null after showing any error.
    /// </summary>
    async Task<Request?> WithKeyAsync(Request r)
    {
        if (EncryptBox.IsChecked != true || _start.Id != Guid.Empty) return r;
        var (path, pass) = (KeyBox.Text.Trim().Trim('"'), PassphraseBox.Password);
        if (path == "") { Show("Choose a PuTTY key file (.ppk).", false); return null; }
        IsEnabled = false;
        Show("Reading the key…", null);
        try
        {
            var key = await Task.Run(() => PuttyKey.Load(path, pass)); // the passphrase check is slow on purpose
            return r with
            {
                CryptPassword = key.EncryptionPassword,
                Settings = (r.Settings! with { KeyFingerprint = key.Fingerprint, KeyComment = key.Comment }).Normalized(),
            };
        }
        catch (PuttyKeyException e) { Show(e.Message, false); return null; }
        finally { IsEnabled = true; }
    }

    void Show(string text, bool? good)
    {
        ResultText.Text = text;
        if (good is null) ResultText.ClearValue(ForegroundProperty);
        else ResultText.Foreground = good.Value ? Brushes.SeaGreen : Brushes.IndianRed;
    }

    /// <summary>Runs one request with the buttons disabled. Returns null after showing any error.</summary>
    async Task<Response?> SendAsync(Request r, string busy)
    {
        TestButton.IsEnabled = SaveButton.IsEnabled = BucketsButton.IsEnabled = false;
        Show(busy, null);
        try
        {
            var res = await Ipc.CallAsync(r);
            if (res.NeedsForce)
            {
                if (MessageBox.Show(this, res.Error + "\n\nContinue and lose them?", "S3 Drive",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) { Show("", null); return null; }
                res = await Ipc.CallAsync(r with { Force = true });
            }
            if (res.Error is null) return res;
            Show(res.Error, false);
        }
        catch (Exception e) { Show(e.Message, false); }
        finally { TestButton.IsEnabled = SaveButton.IsEnabled = BucketsButton.IsEnabled = true; }
        return null;
    }

    Request Make(Op op, DriveSettings s) =>
        new() { Op = op, Id = s.Id, Settings = s, Secret = SecretBox.Password == "" ? null : SecretBox.Password };

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (await WithKeyAsync(Make(Op.Test, Read())) is not { } q) return;
        if (await SendAsync(q, "Connecting…") is { } r) Show(r.Message ?? "Connected.", true);
    }

    async void Buckets_Click(object sender, RoutedEventArgs e)
    {
        if (await SendAsync(Make(Op.Test, Read() with { Bucket = "" }), "Connecting…") is not { } r) return;
        var typed = BucketBox.Text;
        BucketBox.ItemsSource = r.Buckets;
        BucketBox.Text = typed;
        Show(r.Message ?? "", true);
        BucketBox.IsDropDownOpen = r.Buckets?.Count > 0;
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = Read();
        if (s.Validate() is { } bad) { Show(bad, false); return; }
        if (await WithKeyAsync(Make(Op.Save, s)) is not { } q) return;
        if (await SendAsync(q, "Saving…") is not null) DialogResult = true;
    }
}
