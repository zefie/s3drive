using System.Windows;
using S3Drive.Core;
using Forms = System.Windows.Forms;

namespace S3Drive.App;

public partial class App : Application
{
    Mutex? _single;
    EventWaitHandle? _show;
    Forms.NotifyIcon? _tray;
    MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // A development copy has its own pipe, and must not be mistaken for the installed app.
        var dev = Ipc.PipeName == Ipc.DefaultPipe ? "" : "." + Ipc.PipeName;
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\S3Drive.Show" + dev);
        _single = new Mutex(true, @"Local\S3Drive.App" + dev, out bool first);
        if (!first)
        {
            _show.Set(); // bring up the copy that is already running
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);

        _window = new MainWindow();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open S3 Drive", null, (_, _) => ShowWindow());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        using var icon = GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        _tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize),
            Text = "S3 Drive", Visible = true, ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) ShowWindow(); };
        _window.Alert += text => _tray.ShowBalloonTip(5000, "S3 Drive", text, Forms.ToolTipIcon.Warning);
        // Windows shows at most 127 characters.
        _window.TrayText += text => { if (text.Length > 127) text = text[..126] + "…"; if (_tray.Text != text) _tray.Text = text; };
        if (!e.Args.Contains("--tray")) ShowWindow();
    }

    void ShowWindow()
    {
        _window!.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void Quit()
    {
        _tray!.Dispose();
        Shutdown();
    }
}
