using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Direct2dCad.Server.Configuration;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Storage;

/// <summary>
/// Zero-dependency AWS S3 / MinIO / Cloudflare R2 compatible <see cref="ICadBlobStore"/>
/// implementing AWS Signature Version 4 request signing over <see cref="HttpClient"/>.
/// </summary>
public sealed class S3CompatibleBlobStore : ICadBlobStore, IDisposable
{
    private readonly CloudServerOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _endpointUri;

    public S3CompatibleBlobStore(IOptions<CloudServerOptions> options, HttpClient? httpClient = null)
    {
        _options = options.Value;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

        var rawEndpoint = string.IsNullOrWhiteSpace(_options.S3Endpoint)
            ? $"https://s3.{_options.S3Region}.amazonaws.com"
            : _options.S3Endpoint.Trim();
        _endpointUri = new Uri(rawEndpoint.TrimEnd('/') + "/", UriKind.Absolute);
    }

    public async Task<string> PutBlobAsync(byte[] content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var objectKey = BuildObjectKey($"blobs/{sha256[..2]}/{sha256}.d2cad");
        await PutObjectAsync(objectKey, content, "application/octet-stream", ct);
        return sha256;
    }

    public async Task<byte[]?> TryReadBlobAsync(string sha256, CancellationToken ct = default)
    {
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            return null;
        var lower = sha256.ToLowerInvariant();
        var objectKey = BuildObjectKey($"blobs/{lower[..2]}/{lower}.d2cad");
        return await TryGetObjectAsync(objectKey, ct);
    }

    public async Task PutCacheAsync(string cacheKey, byte[] content, CancellationToken ct = default)
    {
        var safe = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)));
        var objectKey = BuildObjectKey($"cache/{safe[..2]}/{safe}.bin");
        await PutObjectAsync(objectKey, content, "application/octet-stream", ct);
    }

    public async Task<byte[]?> TryReadCacheAsync(string cacheKey, CancellationToken ct = default)
    {
        var safe = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)));
        var objectKey = BuildObjectKey($"cache/{safe[..2]}/{safe}.bin");
        return await TryGetObjectAsync(objectKey, ct);
    }

    private string BuildObjectKey(string relative)
    {
        var prefix = (_options.S3KeyPrefix ?? string.Empty).Trim('/');
        return string.IsNullOrEmpty(prefix) ? relative : $"{prefix}/{relative}";
    }

    private Uri BuildObjectUri(string objectKey)
    {
        var encodedKey = string.Join('/', objectKey.Split('/').Select(Uri.EscapeDataString));
        if (_options.S3ForcePathStyle)
            return new Uri(_endpointUri, $"{Uri.EscapeDataString(_options.S3Bucket)}/{encodedKey}");

        var ub = new UriBuilder(_endpointUri)
        {
            Host = $"{_options.S3Bucket}.{_endpointUri.Host}",
            Path = "/" + encodedKey
        };
        return ub.Uri;
    }

    private async Task PutObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken ct)
    {
        var uri = BuildObjectUri(objectKey);
        using var req = new HttpRequestMessage(HttpMethod.Put, uri)
        {
            Content = new ByteArrayContent(content)
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        SignRequestV4(req, content, _options.S3AccessKey ?? string.Empty, _options.S3SecretKey ?? string.Empty, _options.S3Region, DateTimeOffset.UtcNow);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    private async Task<byte[]?> TryGetObjectAsync(string objectKey, CancellationToken ct)
    {
        var uri = BuildObjectUri(objectKey);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        SignRequestV4(req, [], _options.S3AccessKey ?? string.Empty, _options.S3SecretKey ?? string.Empty, _options.S3Region, DateTimeOffset.UtcNow);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    internal static void SignRequestV4(
        HttpRequestMessage request,
        byte[] payload,
        string accessKey,
        string secretKey,
        string region,
        DateTimeOffset utcNow)
    {
        var uri = request.RequestUri!;
        var amzDate = utcNow.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utcNow.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        request.Headers.Host = host;
        request.Headers.Remove("x-amz-date");
        request.Headers.Remove("x-amz-content-sha256");
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var canonicalUri = uri.AbsolutePath;
        var canonicalQuery = string.Empty;
        var canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalRequest = $"{request.Method.Method}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var canonicalHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{canonicalHash}";

        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, "s3");
        var kSigning = HmacSha256(kService, "aws4_request");
        var signature = Convert.ToHexStringLower(HmacSha256(kSigning, stringToSign));

        var authHeader = $"AWS4-HMAC-SHA256 Credential={accessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        request.Headers.TryAddWithoutValidation("Authorization", authHeader);
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
