using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using S3Drive.Core;

namespace S3Drive.Service;

/// <summary>Accepts requests from GUIs of users signed in to this PC.</summary>
public sealed class PipeServer(DriveManager drives, ILogger<PipeServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await drives.StartAsync();
        var pipe = Create(first: true);
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(ct);
                // Always keep one instance open so nobody else can claim the name.
                var next = Create(first: false);
                _ = ServeAsync(pipe, ct);
                pipe = next;
            }
        }
        catch (OperationCanceledException) { }
        finally { await pipe.DisposeAsync(); }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        await drives.StopAsync();
    }

    static NamedPipeServerStream Create(bool first)
    {
        var sec = new PipeSecurity();
        void Rule(WellKnownSidType sid, PipeAccessRights r, AccessControlType t) =>
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), r, t));
        Rule(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(WellKnownSidType.BuiltinAdministratorsSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow);
        if (!WindowsServiceHelpers.IsWindowsService())
        {
            using var me = WindowsIdentity.GetCurrent();
            sec.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return NamedPipeServerStreamAcl.Create(Ipc.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 0, 0, sec);
    }

    async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        await using var _ = pipe;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        cts.CancelAfter(TimeSpan.FromSeconds(80));
        try
        {
            var req = await Ipc.ReadAsync<Request>(pipe, cts.Token);
            Response res;
            try { res = await drives.HandleAsync(req, Identify(pipe), cts.Token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "{Op} failed", req.Op);
                res = new Response { Error = "The service hit an error: " + e.Message };
            }
            await Ipc.WriteAsync(pipe, res, cts.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException) { }
        catch (Exception e) { logger.LogWarning(e, "Dropped a connection"); }
    }

    static Caller Identify(NamedPipeServerStream pipe)
    {
        Caller? c = null;
        pipe.RunAsClient(() =>
        {
            using var id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
            c = new Caller(id.User!.Value, new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator));
        });
        return c!;
    }
}
