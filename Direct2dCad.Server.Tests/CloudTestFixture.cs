using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Direct2dCad.Server.Tests;

internal sealed class CloudTestServer : IDisposable
{
    private readonly string _tempRoot;
    private readonly WebApplicationFactory<Program> _factory;

    public CloudTestServer(string? staticWebRoot = null, IDictionary<string, string?>? extraConfig = null)
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "d2dcad-cloud-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        var dbPath = Path.Combine(_tempRoot, "cloud.db");
        var blobPath = Path.Combine(_tempRoot, "blobs");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["CadCloud:DatabaseProvider"] = "Sqlite",
                    ["CadCloud:ConnectionString"] = $"Data Source={dbPath}",
                    ["CadCloud:BlobStorageRoot"] = blobPath,
                    ["CadCloud:StaticWebRoot"] = staticWebRoot ?? "",
                    ["CadCloud:JwtSigningKey"] = "Direct2dCad-Integration-Test-Signing-Key-2026-Super-Secret-32Bytes!",
                    ["CadCloud:AllowSelfRegistration"] = "true",
                    ["CadCloud:SeedDemoAccount"] = "false"
                };
                if (extraConfig is not null)
                {
                    foreach (var (k, v) in extraConfig)
                        settings[k] = v;
                }
                config.AddInMemoryCollection(settings);
            });
        });
    }

    public HttpClient CreateRawHttpClient() => _factory.CreateClient();

    public CadCloudApiClient CreateApiClient(string? accessToken = null)
    {
        var http = _factory.CreateClient();
        var client = new CadCloudApiClient(http.BaseAddress!.ToString(), http);
        if (!string.IsNullOrWhiteSpace(accessToken))
            client.SetAccessToken(accessToken);
        return client;
    }

    public CadCloudRealtimeClient CreateRealtimeClient(string accessToken)
    {
        var baseUri = _factory.Server.BaseAddress;
        return new CadCloudRealtimeClient(
            baseUri,
            () => Task.FromResult<string?>(accessToken),
            options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            });
    }

    public static async Task<byte[]> CreateSampleD2cadBytesAsync(int lineCount = 3)
    {
        var doc = CadDocument.Create("CloudTestDrawing");
        for (var i = 0; i < lineCount; i++)
        {
            doc.AddLine(new CadPointD(i * 15, 0), new CadPointD(i * 15 + 40, 35 + i * 10));
        }
        doc.AddCircle(new CadPointD(50, 50), 22);
        doc.AddRectangle(CadRectD.FromXYWH(-20, -10, 80, 45));

        using var ms = new MemoryStream();
        await new CadDocumentStorage().SaveAsync(doc, ms);
        return ms.ToArray();
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // SQLite file handles on Windows may release slightly after dispose.
        }
    }
}
