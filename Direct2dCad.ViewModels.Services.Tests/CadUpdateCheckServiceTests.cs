using System.ComponentModel;
using System.Net;
using System.Text;
using Direct2dCad.ViewModels.Services.Platform.Updates;
using Microsoft.Extensions.Time.Testing;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>
/// The update check against a fake GitHub: every request goes to <see cref="FakeGitHub"/>, never to the network.
/// </summary>
public sealed class CadUpdateCheckServiceTests : IDisposable
{
    private const string Current = "0.2.2";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2cad-update-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly List<Uri> _opened = [];

    private string StatePath => Path.Combine(_directory, CadUpdateCheckService.StateFileName);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("V10.0.12", 10, 0, 12)]
    [InlineData(" 0.2.2 ", 0, 2, 2)]
    [InlineData("0.2.2+5f0c1a7", 0, 2, 2)]
    [InlineData("v0.3.0+build.7", 0, 3, 0)]
    public void ReleaseVersionsParse(string text, int major, int minor, int patch)
    {
        Assert.True(CadReleaseVersion.TryParse(text, out var version));
        Assert.Equal(new CadReleaseVersion(major, minor, patch), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.2.3-beta")]
    [InlineData("v0.3.0-rc.1")]
    [InlineData("1..3")]
    [InlineData("1.2.x")]
    [InlineData("-1.2.3")]
    [InlineData("1.2.3 beta")]
    [InlineData("latest")]
    [InlineData("1234567890.0.0")]
    public void PrereleasesAndGarbageAreNotReleaseVersions(string? text) =>
        Assert.False(CadReleaseVersion.TryParse(text, out _));

    [Theory]
    [InlineData("0.2.2", "0.2.2", 0)]
    [InlineData("0.2.2", "v0.2.2+abc", 0)]
    [InlineData("0.2.10", "0.2.9", 1)]
    [InlineData("0.3.0", "0.2.99", 1)]
    [InlineData("1.0.0", "0.99.99", 1)]
    [InlineData("0.2.1", "0.2.2", -1)]
    public void VersionsCompareNumerically(string left, string right, int sign)
    {
        Assert.True(CadReleaseVersion.TryParse(left, out var a));
        Assert.True(CadReleaseVersion.TryParse(right, out var b));
        Assert.Equal(sign, Math.Sign(a.CompareTo(b)));
        Assert.Equal(sign > 0, a > b);
        Assert.Equal(sign < 0, a < b);
    }

    [Fact]
    public async Task ANewerReleaseIsReadFromGitHubsReplyWithOnlyAProductUserAgent()
    {
        var github = FakeGitHub.Release("v0.3.0", "https://github.com/yoi102/Direct2dCad/releases/tag/v0.3.0");
        using var service = Create(github, currentVersion: "0.2.2+5f0c1a7");

        var result = await service.CheckNowAsync();

        Assert.Equal(CadUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("0.2.2", result.CurrentVersion);
        Assert.Equal("0.3.0", result.LatestVersion);
        Assert.Equal(new Uri("https://github.com/yoi102/Direct2dCad/releases/tag/v0.3.0"), result.ReleasePage);
        var request = Assert.Single(github.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("https://api.github.com/repos/yoi102/Direct2dCad/releases/latest"), request.RequestUri);
        Assert.Equal("Direct2dCad/0.2.2", request.UserAgent);
        // Nothing about the user or the computer goes with the request.
        Assert.Equal(new[] { "Accept", "User-Agent", "X-GitHub-Api-Version" }, request.HeaderNames);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData("0.2.2")]
    [InlineData("v0.2.2")]
    [InlineData("0.2.1")]
    [InlineData("0.1.9")]
    public async Task TheSameOrAnOlderReleaseIsUpToDate(string tag)
    {
        using var service = Create(FakeGitHub.Release(tag));

        var result = await service.CheckNowAsync();

        Assert.Equal(CadUpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(Current, result.CurrentVersion);
    }

    [Fact]
    public async Task APrereleaseOrDraftInTheReplyIsNotOffered()
    {
        using var prerelease = Create(new FakeGitHub(_ => FakeGitHub.Json("""{"tag_name":"v9.0.0","prerelease":true}""")));
        Assert.Equal(CadUpdateCheckStatus.UpToDate, (await prerelease.CheckNowAsync()).Status);
        using var draft = Create(new FakeGitHub(_ => FakeGitHub.Json("""{"tag_name":"v9.0.0","draft":true}""")));
        Assert.Equal(CadUpdateCheckStatus.UpToDate, (await draft.CheckNowAsync()).Status);
    }

    [Theory]
    [InlineData("v0.3.0-beta.1")]
    [InlineData("nightly")]
    public async Task AnUnrecognizedTagIsReportedOnDemand(string tag)
    {
        using var service = Create(FakeGitHub.Release(tag));

        var result = await service.CheckNowAsync();

        Assert.Equal(CadUpdateCheckStatus.Failed, result.Status);
        Assert.Equal(CadUpdateCheckFailure.UnrecognizedVersion, result.Failure);
        Assert.Equal(tag, result.Detail);
    }

    [Fact]
    public async Task OnlyThisRepositorysReleasePagesAreKept()
    {
        foreach (var url in new[] { "https://example.com/yoi102/Direct2dCad/releases/tag/v0.3.0", "http://github.com/yoi102/Direct2dCad/releases/tag/v0.3.0",
                     "https://github.com/someone/else/releases/tag/v0.3.0", "https://github.com:8443/yoi102/Direct2dCad/releases/x", "not a url" })
        {
            using var service = Create(FakeGitHub.Release("0.3.0", url));
            Assert.Equal(CadUpdateCheckService.LatestReleasePage, (await service.CheckNowAsync()).ReleasePage);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, CadUpdateCheckFailure.NoRelease, null)]
    [InlineData(HttpStatusCode.Forbidden, CadUpdateCheckFailure.HttpStatus, "403 Forbidden")]
    [InlineData(HttpStatusCode.InternalServerError, CadUpdateCheckFailure.HttpStatus, "500 Internal Server Error")]
    public async Task ErrorStatusesAreReportedOnDemand(HttpStatusCode status, CadUpdateCheckFailure failure, string? detail)
    {
        using var service = Create(new FakeGitHub(_ => new HttpResponseMessage(status)));

        var result = await service.CheckNowAsync();

        Assert.Equal(CadUpdateCheckStatus.Failed, result.Status);
        Assert.Equal(failure, result.Failure);
        Assert.Equal(detail, result.Detail);
    }

    [Fact]
    public async Task NetworkTimeoutAndMalformedRepliesAreReportedOnDemand()
    {
        using (var offline = Create(new FakeGitHub(_ => throw new HttpRequestException("No such host is known."))))
        {
            var result = await offline.CheckNowAsync();
            Assert.Equal(CadUpdateCheckStatus.Failed, result.Status);
            Assert.Equal(CadUpdateCheckFailure.Network, result.Failure);
            Assert.Equal("No such host is known.", result.Detail);
        }
        using (var slow = Create(new FakeGitHub(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))))
            Assert.Equal(CadUpdateCheckFailure.Timeout, (await slow.CheckNowAsync()).Failure);
        using (var html = Create(new FakeGitHub(_ => FakeGitHub.Json("<html>rate limited</html>"))))
            Assert.Equal(CadUpdateCheckFailure.InvalidResponse, (await html.CheckNowAsync()).Failure);
        using (var empty = Create(new FakeGitHub(_ => FakeGitHub.Json("{}"))))
            Assert.Equal(CadUpdateCheckFailure.InvalidResponse, (await empty.CheckNowAsync()).Failure);
    }

    [Fact]
    public async Task TheStartupCheckAsksAtMostOnceADayAndRemembersWhatItFound()
    {
        var github = FakeGitHub.Release("v0.3.0", "https://github.com/yoi102/Direct2dCad/releases/tag/v0.3.0");
        using (var first = Create(github))
        {
            var result = await first.CheckIfDueAsync();
            Assert.NotNull(result);
            Assert.False(result.IsFromCache);
            Assert.Equal("0.3.0", result.LatestVersion);
        }
        Assert.Single(github.Requests);

        // Later the same day (another start): no request, the release found earlier is still offered.
        _time.Advance(TimeSpan.FromHours(23));
        using (var second = Create(github))
        {
            var remembered = await second.CheckIfDueAsync();
            Assert.NotNull(remembered);
            Assert.True(remembered.IsFromCache);
            Assert.Equal(new Uri("https://github.com/yoi102/Direct2dCad/releases/tag/v0.3.0"), remembered.ReleasePage);
        }
        Assert.Single(github.Requests);

        _time.Advance(TimeSpan.FromHours(1));
        using (var nextDay = Create(github))
            Assert.False((await nextDay.CheckIfDueAsync())!.IsFromCache);
        Assert.Equal(2, github.Requests.Count);
    }

    [Fact]
    public async Task TheStartupCheckIsSilentWhenUpToDateOrOfflineAndStillWaitsADay()
    {
        var upToDate = FakeGitHub.Release(Current);
        using (var service = Create(upToDate))
            Assert.Null(await service.CheckIfDueAsync());
        Assert.Single(upToDate.Requests);

        _time.Advance(TimeSpan.FromDays(1));
        var offline = new FakeGitHub(_ => throw new HttpRequestException("The network is unreachable."));
        using (var service = Create(offline))
            Assert.Null(await service.CheckIfDueAsync());
        Assert.Single(offline.Requests);

        // The failed attempt counts: an offline computer does not ask again on every start.
        _time.Advance(TimeSpan.FromHours(2));
        using (var service = Create(offline))
            Assert.Null(await service.CheckIfDueAsync());
        Assert.Single(offline.Requests);
    }

    [Fact]
    public async Task AClockSetBackMakesTheCheckDue()
    {
        var github = FakeGitHub.Release(Current);
        using (var service = Create(github))
            await service.CheckIfDueAsync();
        using (var service = Create(github, time: new FakeTimeProvider(_time.GetUtcNow().AddDays(-3))))
            await service.CheckIfDueAsync();
        Assert.Equal(2, github.Requests.Count);
    }

    [Fact]
    public async Task AnUnreadableStateFileOnlyMeansCheckingAgain()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(StatePath, "{ not json");
        var github = FakeGitHub.Release("0.3.0");
        using var service = Create(github);

        Assert.NotNull(await service.CheckIfDueAsync());
        Assert.Single(github.Requests);
        // A malformed state file is replaced rather than kept as a backup like a settings file.
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("1", null, true)]
    [InlineData("true", null, true)]
    [InlineData("yes", null, true)]
    [InlineData("0", null, false)]
    [InlineData("false", null, false)]
    [InlineData("", null, false)]
    [InlineData(null, null, false)]
    [InlineData(null, "--smoke-test-headless", true)]
    [InlineData(null, "--smoke-test", true)]
    [InlineData(null, "--gpu-test-offscreen", true)]
    [InlineData(null, "--mcp-port", false)]
    public async Task TestAndAcceptanceRunsNeverAskGitHub(string? variable, string? argument, bool disabled)
    {
        var github = FakeGitHub.Release("0.3.0");
        string[] commandLine = argument is null ? ["Direct2dCad.exe"] : ["Direct2dCad.exe", argument, "report.json"];
        using var service = Create(github, commandLine: commandLine,
            environment: name => name == CadUpdateCheckService.DisableEnvironmentVariable ? variable : null);

        Assert.Equal(disabled, service.IsDisabled);
        var due = await service.CheckIfDueAsync();
        var now = await service.CheckNowAsync();

        if (disabled)
        {
            Assert.Null(due);
            Assert.Equal(CadUpdateCheckStatus.Disabled, now.Status);
            Assert.Empty(github.Requests);
            Assert.False(File.Exists(StatePath));
        }
        else
        {
            Assert.Equal(CadUpdateCheckStatus.UpdateAvailable, now.Status);
            Assert.Equal(2, github.Requests.Count);
        }
    }

    [Fact]
    public void OnlyThisRepositorysReleasePagesAreOpened()
    {
        using var service = Create(FakeGitHub.Release(Current));
        var page = new Uri("https://github.com/yoi102/Direct2dCad/releases/tag/0.3.0");

        Assert.True(service.OpenReleasePage(page));
        Assert.True(service.OpenReleasePage(new Uri("https://example.com/download.exe")));
        Assert.True(service.OpenReleasePage(null));

        Assert.Equal(new[] { page, CadUpdateCheckService.LatestReleasePage, CadUpdateCheckService.LatestReleasePage }, _opened);
    }

    [Fact]
    public void ABrowserThatCannotStartIsReported()
    {
        using var service = Create(FakeGitHub.Release(Current), openBrowser: _ => throw new Win32Exception(2));
        Assert.False(service.OpenReleasePage(CadUpdateCheckService.LatestReleasePage));
    }

    private CadUpdateCheckService Create(FakeGitHub github, string currentVersion = Current, string[]? commandLine = null,
        Func<string, string?>? environment = null, Action<Uri>? openBrowser = null, TimeProvider? time = null) =>
        new(StatePath, github, time ?? _time, currentVersion, commandLine ?? ["Direct2dCad.exe"], environment ?? (_ => null),
            openBrowser ?? _opened.Add);

    /// <summary>Answers every request itself and records it; nothing leaves the process.</summary>
    private sealed class FakeGitHub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        public static FakeGitHub Release(string tag, string url = "https://github.com/yoi102/Direct2dCad/releases/tag/x") =>
            new(_ => Json($$"""{"url":"https://api.github.com/repos/yoi102/Direct2dCad/releases/1","html_url":"{{url}}","tag_name":"{{tag}}","name":"Direct2dCad {{tag}}","draft":false,"prerelease":false,"assets":[{"name":"Direct2dCad-Avalonia-x-win-x64.zip","size":1}],"body":"Notes"}"""));

        public static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.Method, request.RequestUri, request.Headers.UserAgent.ToString(),
                request.Headers.Select(header => header.Key).Order(StringComparer.Ordinal).ToArray(), request.Content));
            return Task.FromResult(respond(request));
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri? RequestUri, string UserAgent, string[] HeaderNames, HttpContent? Body);
}
