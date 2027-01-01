using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using S3Drive.Core;
using S3Drive.Service;

// Installed: runs under the service manager as LocalSystem.
// Development: "S3Drive.Service.exe --console [data folder]" runs as the current user.
// Recovery: "--rclone-password key.ppk" shows the password to use with plain rclone, without this program.
if (args is ["--rclone-password", var ppk])
{
    Console.Error.Write("Key passphrase (empty if none): ");
    try { Console.WriteLine(PuttyKey.Load(ppk, Console.ReadLine() ?? "").EncryptionPassword); return 0; }
    catch (PuttyKeyException e) { Console.Error.WriteLine(e.Message); return 1; }
}

bool isService = WindowsServiceHelpers.IsWindowsService();
if (!isService && !args.Contains("--console"))
{
    Console.Error.WriteLine("This is the S3 Drive background service. Install it with the setup program, or use --console for development.");
    return 1;
}

var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "S3Drive");
if (!isService && args.SkipWhile(a => a != "--console").Skip(1).FirstOrDefault() is { } custom) data = Path.GetFullPath(custom);
Directory.CreateDirectory(data);
if (isService) LockDown(data);

var builder = Host.CreateApplicationBuilder();
builder.Services.AddWindowsService(o => o.ServiceName = Ipc.ServiceName);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(45));
builder.Services.AddSingleton(new Paths(data));
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<DriveManager>();
builder.Services.AddHostedService<PipeServer>();
await builder.Build().RunAsync();
return 0;

// Holds credentials and cached bucket contents: SYSTEM and administrators only.
static void LockDown(string dir)
{
    var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
    var sec = new DirectorySecurity();
    sec.SetOwner(admins);
    sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    foreach (var sid in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
        sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    new DirectoryInfo(dir).SetAccessControl(sec);
}
