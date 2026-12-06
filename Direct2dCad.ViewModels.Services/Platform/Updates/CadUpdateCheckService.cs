using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Direct2dCad.ViewModels.Services.Platform.Updates;

/// <summary>A release version: major.minor.patch, as the repository tags its releases.</summary>
public readonly record struct CadReleaseVersion(int Major, int Minor, int Patch) : IComparable<CadReleaseVersion>
{
    /// <summary>
    /// Reads "1.2.3", "v1.2.3" or "1.2.3+commit" (build metadata is ignored). A pre-release such as "1.2.3-beta", fewer
    /// or more parts, or anything else is not a release version.
    /// </summary>
    public static bool TryParse(string? text, out CadReleaseVersion version)
    {
        version = default;
        if (text is null) return false;
        var span = text.AsSpan().Trim();
        if (!span.IsEmpty && span[0] is 'v' or 'V') span = span[1..];
        var metadata = span.IndexOf('+');
        if (metadata >= 0) span = span[..metadata];
        Span<Range> parts = stackalloc Range[4];
        if (span.Split(parts, '.') != 3) return false;
        Span<int> numbers = stackalloc int[3];
        for (var index = 0; index < 3; index++)
        {
            var part = span[parts[index]];
            if (part.IsEmpty || part.Length > 9 || part.ContainsAnyExceptInRange('0', '9')) return false;
            numbers[index] = int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        version = new(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public int CompareTo(CadReleaseVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major)
        : Minor != other.Minor ? Minor.CompareTo(other.Minor)
        : Patch.CompareTo(other.Patch);

    public static bool operator <(CadReleaseVersion left, CadReleaseVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(CadReleaseVersion left, CadReleaseVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(CadReleaseVersion left, CadReleaseVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(CadReleaseVersion left, CadReleaseVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

public enum CadUpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
    /// <summary>This process does not check (<see cref="CadUpdateCheckService.DisableEnvironmentVariable"/> or a smoke run).</summary>
    Disabled
}

public enum CadUpdateCheckFailure
{
    None,
    /// <summary>GitHub could not be reached; <see cref="CadUpdateCheckResult.Detail"/> has the system's message.</summary>
    Network,
    Timeout,
    /// <summary>GitHub answered with an error status; <see cref="CadUpdateCheckResult.Detail"/> names it.</summary>
    HttpStatus,
    /// <summary>The repository has no published release.</summary>
    NoRelease,
    InvalidResponse,
    /// <summary><see cref="CadUpdateCheckResult.Detail"/> is not a major.minor.patch version (the release tag, or this build's).</summary>
    UnrecognizedVersion
}

/// <param name="CurrentVersion">This build's version.</param>
/// <param name="LatestVersion">The latest published release, when the check got that far.</param>
/// <param name="ReleasePage">That release's page on github.com.</param>
/// <param name="IsFromCache">The result of an earlier check today, remembered instead of asking again.</param>
public sealed record CadUpdateCheckResult(
    CadUpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    Uri? ReleasePage = null,
    CadUpdateCheckFailure Failure = CadUpdateCheckFailure.None,
    string? Detail = null,
    bool IsFromCache = false);

/// <summary>Asks GitHub for the latest published release. It never downloads or installs anything.</summary>
public interface ICadUpdateCheckService
{
    /// <summary>True when this process must not contact GitHub at all (tests, smoke and acceptance runs).</summary>
    bool IsDisabled { get; }

    /// <summary>This build's version.</summary>
    string CurrentVersion { get; }

    /// <summary>
    /// The automatic check: asks GitHub when the last check is a day old or more, otherwise returns what that check
    /// found. Null when disabled or there is nothing newer to report. Failures come back as a result, never thrown.
    /// </summary>
    Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken cancellationToken = default);

    /// <summary>The check the user asks for: asks GitHub now (unless <see cref="IsDisabled"/>).</summary>
    Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens <paramref name="releasePage"/>, or the latest release when it is not a page of this repository.</summary>
    /// <returns>False when no browser could be started.</returns>
    bool OpenReleasePage(Uri? releasePage);
}

/// <summary>
/// Reads https://api.github.com/repos/yoi102/Direct2dCad/releases/latest (published, non-draft, non-prerelease) and
/// compares its tag with this build's version. The request carries only a "Direct2dCad/&lt;version&gt;" User-Agent;
/// the time of the last check and what it found are kept in <see cref="StateFileName"/> beside the settings.
/// </summary>
public sealed class CadUpdateCheckService : ICadUpdateCheckService, IDisposable
{
    public const string Repository = "yoi102/Direct2dCad";

    /// <summary>Set to anything but 0 or false to turn every update check off (the test and acceptance scripts do).</summary>
    public const string DisableEnvironmentVariable = "DIRECT2DCAD_DISABLE_UPDATE_CHECK";

    public const string StateFileName = "update-check.json";
    public static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/" + Repository + "/releases/latest");
    public static readonly Uri LatestReleasePage = new("https://github.com/" + Repository + "/releases/latest");
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    // A release's JSON (notes and asset list included) is a few kilobytes.
    private const int MaximumResponseBytes = 2 * 1024 * 1024;

    private readonly string _stateFilePath;
    private readonly TimeProvider _time;
    private readonly Action<Uri> _openBrowser;
    private readonly Lazy<HttpClient> _client;

    /// <param name="stateFilePath">Where the last check is remembered.</param>
    /// <param name="handler">Sends the request (tests pass a fake); the default uses the system's proxy settings.</param>
    /// <param name="currentVersion">Defaults to this assembly's informational version.</param>
    /// <param name="commandLine">Defaults to this process's arguments.</param>
    /// <param name="environment">Reads an environment variable; defaults to the process environment.</param>
    /// <param name="openBrowser">Opens a page; defaults to the shell's default browser.</param>
    public CadUpdateCheckService(string stateFilePath, HttpMessageHandler? handler = null, TimeProvider? time = null,
        string? currentVersion = null, IReadOnlyList<string>? commandLine = null, Func<string, string?>? environment = null,
        Action<Uri>? openBrowser = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        _stateFilePath = stateFilePath;
        _time = time ?? TimeProvider.System;
        _openBrowser = openBrowser ?? OpenInDefaultBrowser;
        CurrentVersion = DisplayVersion(currentVersion
            ?? typeof(CadUpdateCheckService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        IsDisabled = IsDisabledFor(commandLine ?? Environment.GetCommandLineArgs(),
            (environment ?? Environment.GetEnvironmentVariable)(DisableEnvironmentVariable));
        _client = new(() => CreateClient(handler, CurrentVersion));
    }

    public bool IsDisabled { get; }

    public string CurrentVersion { get; }

    public async Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisabled) return null;
        // The settings file and the request stay off the caller's (UI) thread.
        return await Task.Run(async () =>
        {
            var state = ReadState();
            var now = _time.GetUtcNow();
            // A clock set back past the last check makes it due rather than silent for days.
            if (state?.LastCheckUtc is { } last && last <= now && now - last < Interval)
                return Remembered(state);
            var result = await CheckAndRememberAsync(state, cancellationToken).ConfigureAwait(false);
            return result.Status == CadUpdateCheckStatus.UpdateAvailable ? result : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisabled) return new(CadUpdateCheckStatus.Disabled, CurrentVersion);
        return await Task.Run(() => CheckAndRememberAsync(ReadState(), cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public bool OpenReleasePage(Uri? releasePage)
    {
        var target = IsReleasePage(releasePage) ? releasePage! : LatestReleasePage;
        try
        {
            _openBrowser(target);
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or PlatformNotSupportedException or FileNotFoundException)
        {
            Trace.TraceWarning($"The release page {target} could not be opened: {exception.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_client.IsValueCreated) _client.Value.Dispose();
    }

    /// <summary>
    /// Smoke runs (--smoke-test, --smoke-test-headless), the offscreen GPU probe and any process with
    /// <see cref="DisableEnvironmentVariable"/> set never check.
    /// </summary>
    internal static bool IsDisabledFor(IEnumerable<string> commandLine, string? disableVariable)
    {
        var value = disableVariable?.Trim();
        if (!string.IsNullOrEmpty(value) && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return true;
        return commandLine.Any(argument => argument.StartsWith("--smoke-test", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("--gpu-test-offscreen", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Only release pages of this repository on github.com are opened; anything else in a reply is ignored.</summary>
    internal static bool IsReleasePage(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/" + Repository + "/releases/", StringComparison.OrdinalIgnoreCase);

    private static string DisplayVersion(string? informational)
    {
        if (CadReleaseVersion.TryParse(informational, out var version)) return version.ToString();
        var text = informational?.Trim() ?? "";
        var metadata = text.IndexOf('+', StringComparison.Ordinal);
        text = metadata >= 0 ? text[..metadata] : text;
        return text.Length == 0 ? "0.0.0" : text;
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler, string version)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        client.Timeout = RequestTimeout;
        client.MaxResponseContentBufferSize = MaximumResponseBytes;
        // GitHub requires a User-Agent; it names the program and version only.
        client.DefaultRequestHeaders.UserAgent.Add(ProductInfoHeaderValue.TryParse("Direct2dCad/" + version, out var agent)
            ? agent : new ProductInfoHeaderValue("Direct2dCad", null));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private async Task<CadUpdateCheckResult> CheckAndRememberAsync(CadUpdateCheckState? previous, CancellationToken cancellationToken)
    {
        // The attempt counts, not only a success: an offline computer still asks at most once a day. What an earlier
        // check found is kept until a later one succeeds.
        var state = previous ?? new CadUpdateCheckState();
        state.LastCheckUtc = _time.GetUtcNow();
        WriteState(state);
        var result = await QueryAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status is CadUpdateCheckStatus.UpToDate or CadUpdateCheckStatus.UpdateAvailable)
        {
            state.LatestVersion = result.LatestVersion;
            state.ReleasePage = result.ReleasePage?.AbsoluteUri;
            WriteState(state);
        }
        else
        {
            Trace.TraceWarning($"Update check failed: {result.Failure} {result.Detail}".TrimEnd());
        }
        return result;
    }

    private async Task<CadUpdateCheckResult> QueryAsync(CancellationToken cancellationToken)
    {
        if (!CadReleaseVersion.TryParse(CurrentVersion, out var current))
            return Failed(CadUpdateCheckFailure.UnrecognizedVersion, CurrentVersion);
        CadGitHubRelease? release;
        try
        {
            using var response = await _client.Value.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return Failed(CadUpdateCheckFailure.NoRelease);
            if (!response.IsSuccessStatusCode)
                return Failed(CadUpdateCheckFailure.HttpStatus,
                    string.Create(CultureInfo.InvariantCulture, $"{(int)response.StatusCode} {response.ReasonPhrase}").Trim());
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
                release = await JsonSerializer.DeserializeAsync(stream, CadUpdateJsonContext.Default.CadGitHubRelease, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout ends the request this way.
            return Failed(CadUpdateCheckFailure.Timeout);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Failed(CadUpdateCheckFailure.Network, exception.Message);
        }
        catch (JsonException exception)
        {
            return Failed(CadUpdateCheckFailure.InvalidResponse, exception.Message);
        }

        if (string.IsNullOrWhiteSpace(release?.TagName)) return Failed(CadUpdateCheckFailure.InvalidResponse);
        // /releases/latest never returns these; should it, there is no newer stable release to offer.
        if (release.Draft || release.Prerelease) return new(CadUpdateCheckStatus.UpToDate, CurrentVersion);
        if (!CadReleaseVersion.TryParse(release.TagName, out var latest))
            return Failed(CadUpdateCheckFailure.UnrecognizedVersion, release.TagName.Trim());
        var page = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var html) && IsReleasePage(html) ? html : LatestReleasePage;
        return new(latest > current ? CadUpdateCheckStatus.UpdateAvailable : CadUpdateCheckStatus.UpToDate,
            CurrentVersion, latest.ToString(), page);
    }

    private CadUpdateCheckResult? Remembered(CadUpdateCheckState state) =>
        CadReleaseVersion.TryParse(state.LatestVersion, out var latest) && CadReleaseVersion.TryParse(CurrentVersion, out var current) && latest > current
            ? new(CadUpdateCheckStatus.UpdateAvailable, CurrentVersion, latest.ToString(),
                Uri.TryCreate(state.ReleasePage, UriKind.Absolute, out var page) && IsReleasePage(page) ? page : LatestReleasePage,
                IsFromCache: true)
            : null;

    private CadUpdateCheckResult Failed(CadUpdateCheckFailure failure, string? detail = null) =>
        new(CadUpdateCheckStatus.Failed, CurrentVersion, Failure: failure, Detail: detail);

    // A missing, locked or malformed file only means the next start checks again.
    private CadUpdateCheckState? ReadState() =>
        CadSettingsFile.Read(_stateFilePath, CadUpdateJsonContext.Default.CadUpdateCheckState, backUpCorrupt: false);

    private void WriteState(CadUpdateCheckState state)
    {
        try
        {
            CadSettingsFile.WriteAtomically(_stateFilePath, state, CadUpdateJsonContext.Default.CadUpdateCheckState);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"The update check could not record its time in '{_stateFilePath}': {exception.Message}");
        }
    }

    private static void OpenInDefaultBrowser(Uri uri) =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
}

/// <summary>The contents of <see cref="CadUpdateCheckService.StateFileName"/>.</summary>
internal sealed class CadUpdateCheckState
{
    public DateTimeOffset? LastCheckUtc { get; set; }
    public string? LatestVersion { get; set; }
    public string? ReleasePage { get; set; }
}

/// <summary>The fields of a GitHub release the check reads; everything else in the reply is ignored.</summary>
internal sealed class CadGitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
}

[JsonSerializable(typeof(CadUpdateCheckState))]
[JsonSerializable(typeof(CadGitHubRelease))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class CadUpdateJsonContext : JsonSerializerContext;
