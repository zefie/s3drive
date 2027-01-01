using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace S3Drive.Core;

/// <summary>One length-prefixed JSON request and response per named-pipe connection.</summary>
public static class Ipc
{
    public const string ServiceName = "S3Drive";
    public const string DefaultPipe = "S3Drive.Service";
    const int MaxMessage = 4 * 1024 * 1024;

    /// <summary>S3DRIVE_PIPE lets a development service run beside an installed one.</summary>
    public static string PipeName => Environment.GetEnvironmentVariable("S3DRIVE_PIPE") is { Length: > 0 } p ? p : DefaultPipe;

    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    public static async Task WriteAsync<T>(Stream s, T value, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        var buf = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf, body.Length);
        body.CopyTo(buf, 4);
        await s.WriteAsync(buf, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<T> ReadAsync<T>(Stream s, CancellationToken ct)
    {
        var head = new byte[4];
        await s.ReadExactlyAsync(head, ct);
        int len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len is <= 0 or > MaxMessage) throw new InvalidDataException("Bad message length.");
        var body = new byte[len];
        await s.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Empty message.");
    }

    /// <summary>Sends a request. Throws <see cref="ServiceUnavailableException"/> if the service can't be reached.</summary>
    public static async Task<Response> CallAsync(Request req, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        // Identification: the service may learn who we are but can't act as us.
        await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(1500, cts.Token);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            throw new ServiceUnavailableException("The S3 Drive service is not running.", e);
        }
        VerifyServer(pipe);
        try
        {
            await WriteAsync(pipe, req, cts.Token);
            return await ReadAsync<Response>(pipe, cts.Token);
        }
        catch (IOException e)
        {
            throw new ServiceUnavailableException("The S3 Drive service closed the connection.", e);
        }
    }

    /// <summary>We send secret keys, so refuse a pipe that some other unprivileged account created under our name.</summary>
    static void VerifyServer(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        using var me = WindowsIdentity.GetCurrent();
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner == me.User))
            throw new ServiceUnavailableException("Another program is using the S3 Drive service's name.", null);
    }
}

public sealed class ServiceUnavailableException(string message, Exception? inner) : Exception(message, inner);
