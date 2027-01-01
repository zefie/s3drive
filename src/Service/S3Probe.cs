using System.Net;
using System.Net.Http;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using S3Drive.Core;

namespace S3Drive.Service;

/// <summary>Checks credentials and bucket before mounting, because rclone would mount a broken drive without complaint.</summary>
public static class S3Probe
{
    sealed class InsecureFactory : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig c) => new(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        }) { Timeout = TimeSpan.FromSeconds(15) };
        public override bool UseSDKHttpClientCaching(IClientConfig c) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig c) => true;
    }

    static AmazonS3Client Client(DriveSettings s, string secret)
    {
        var cfg = new AmazonS3Config
        {
            ForcePathStyle = s.PathStyle,
            Timeout = TimeSpan.FromSeconds(15),
            MaxErrorRetry = 1,
        };
        if (s.Endpoint == "") cfg.RegionEndpoint = RegionEndpoint.GetBySystemName(s.Region);
        else
        {
            cfg.ServiceURL = s.Endpoint;
            cfg.AuthenticationRegion = s.Region;
        }
        if (s.SkipTlsVerify) cfg.HttpClientFactory = new InsecureFactory();
        return new AmazonS3Client(new BasicAWSCredentials(s.AccessKey, secret), cfg);
    }

    /// <summary>Returns null when the bucket can be listed, otherwise a readable error.</summary>
    public static async Task<string?> CheckBucketAsync(DriveSettings s, string secret, CancellationToken ct)
    {
        try
        {
            using var c = Client(s, secret);
            await c.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = s.Bucket,
                Prefix = s.Prefix == "" ? null : s.Prefix + "/",
                MaxKeys = 1,
            }, ct);
            return null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return Explain(e, s); }
    }

    /// <summary>Some file and folder names from the top level of the drive.</summary>
    public static async Task<(List<string>? Names, string? Error)> SampleNamesAsync(DriveSettings s, string secret, CancellationToken ct)
    {
        try
        {
            using var c = Client(s, secret);
            var prefix = s.Prefix == "" ? "" : s.Prefix + "/";
            var r = await c.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = s.Bucket, Prefix = prefix == "" ? null : prefix, Delimiter = "/", MaxKeys = 50,
            }, ct);
            var names = (r.S3Objects ?? []).Select(o => o.Key).Concat(r.CommonPrefixes ?? [])
                .Select(k => k[prefix.Length..].TrimEnd('/')).Where(n => n != "" && !n.Any(char.IsControl)).Take(50).ToList();
            return (names, null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return (null, Explain(e, s)); }
    }

    public static async Task<(List<string>? Buckets, string? Error)> ListBucketsAsync(DriveSettings s, string secret, CancellationToken ct)
    {
        try
        {
            using var c = Client(s, secret);
            var r = await c.ListBucketsAsync(ct);
            return ((r.Buckets ?? []).Select(b => b.BucketName).Order().ToList(), null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return (null, Explain(e, s)); }
    }

    static string Explain(Exception e, DriveSettings s)
    {
        if (e is AmazonS3Exception a && !string.IsNullOrEmpty(a.ErrorCode))
        {
            return a.ErrorCode switch
            {
                "InvalidAccessKeyId" => "The server doesn't know this access key.",
                "SignatureDoesNotMatch" => "The secret key is wrong.",
                "NoSuchBucket" => $"The bucket \"{s.Bucket}\" doesn't exist.",
                "AccessDenied" => "Access denied: this access key isn't allowed to list the bucket.",
                "RequestTimeTooSkewed" => "This PC's clock and the server's clock are too far apart.",
                _ => $"The server answered: {a.Message} ({a.ErrorCode})",
            };
        }
        var inner = e;
        while (inner.InnerException is not null) inner = inner.InnerException;
        if (inner is System.Security.Authentication.AuthenticationException)
            return "The server's TLS certificate isn't trusted. For a self-signed certificate, turn on \"Accept any TLS certificate\".";
        if (e is OperationCanceledException or TimeoutException || inner is TimeoutException)
            return "The server didn't answer in time.";
        return $"Can't reach the server: {inner.Message}";
    }
}
