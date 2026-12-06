using System.Globalization;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Updates;
using Direct2dCad.ViewModels.Settings.UserSettings;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>What the main window does with an update check's result; the check itself is a fake (no network).</summary>
public sealed class UpdateCheckReviewTests
{
    private static readonly Uri Page = new("https://github.com/yoi102/Direct2dCad/releases/tag/0.3.0");

    [Fact]
    public async Task ANewerReleaseFoundAtStartupIsAnnouncedOnceAndOfferedInTheTitleBar()
    {
        var updates = new FakeUpdateCheck { Due = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page) };
        using var context = new MainWindowTestContext(updateCheck: updates);

        context.ViewModel.CheckForUpdatesAtStartup();
        await WaitUntil(() => context.ViewModel.HasAvailableUpdate);

        Assert.Equal(1, updates.DueChecks);
        Assert.Equal(0, updates.NowChecks);
        Assert.Equal("0.3.0", context.ViewModel.AvailableUpdateVersion);
        Assert.Contains("0.3.0", context.ViewModel.AvailableUpdateToolTip);
        var notice = Assert.Single(context.Context.Platform.SnackbarMessages);
        Assert.Equal(CadUiText.Format(LangKeys.UpdateAvailableNoticeFormat, "0.3.0"), notice.Content);
        Assert.Empty(context.Dialogs.Errors);

        context.ViewModel.OpenReleasePageCommand.Execute(null);
        Assert.Equal(new Uri?[] { Page }, updates.Opened);
    }

    [Fact]
    public async Task AReleaseRememberedFromEarlierTodayIsShownWithoutAnnouncingItAgain()
    {
        var updates = new FakeUpdateCheck { Due = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page, IsFromCache: true) };
        using var context = new MainWindowTestContext(updateCheck: updates);

        context.ViewModel.CheckForUpdatesAtStartup();
        await WaitUntil(() => context.ViewModel.HasAvailableUpdate);

        Assert.Empty(context.Context.Platform.SnackbarMessages);
    }

    [Fact]
    public async Task NothingNewOrAFailureAtStartupStaysSilent()
    {
        var updates = new FakeUpdateCheck { Due = null };
        using var context = new MainWindowTestContext(updateCheck: updates);

        context.ViewModel.CheckForUpdatesAtStartup();
        await WaitUntil(() => updates.DueChecks == 1);
        await Task.Delay(50);

        Assert.False(context.ViewModel.HasAvailableUpdate);
        Assert.Empty(context.Context.Platform.SnackbarMessages);
        Assert.Empty(context.Dialogs.Errors);

        // A check that throws (it should not) is only traced.
        var throwing = new FakeUpdateCheck { DueFailure = new InvalidOperationException("boom") };
        using var other = new MainWindowTestContext(updateCheck: throwing);
        other.ViewModel.CheckForUpdatesAtStartup();
        await WaitUntil(() => throwing.DueChecks == 1);
        await Task.Delay(50);
        Assert.Empty(other.Context.Platform.SnackbarMessages);
        Assert.Empty(other.Dialogs.Errors);
    }

    [Fact]
    public async Task TurningTheSettingOffInTheSettingsDialogStopsTheStartupCheck()
    {
        var updates = new FakeUpdateCheck { Due = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page) };
        using var context = new MainWindowTestContext(updateCheck: updates);
        context.ViewModel.OpenUserSettingsDialogCommand.Execute(null);
        var settings = Assert.IsType<UserSettingsViewModel>(context.Dialogs.UserSettings);
        Assert.True(settings.General.IsStartupUpdateCheckEnabled);

        settings.General.IsStartupUpdateCheckEnabled = false;
        Assert.True(settings.TryApply());

        Assert.False(context.Settings.Saved[^1].General.IsStartupUpdateCheckEnabled);
        // Saved settings are read back through Clone, which must carry the choice.
        Assert.False(context.Settings.Saved[^1].Clone().General.IsStartupUpdateCheckEnabled);
        context.ViewModel.CheckForUpdatesAtStartup();
        await Task.Delay(50);
        Assert.Equal(0, updates.DueChecks);
        Assert.False(context.ViewModel.HasAvailableUpdate);

        // The dialog shows the saved choice when it opens again; new settings start with the check on.
        context.ViewModel.OpenUserSettingsDialogCommand.Execute(null);
        var again = Assert.IsType<UserSettingsViewModel>(context.Dialogs.UserSettings);
        Assert.False(again.General.IsStartupUpdateCheckEnabled);
        Assert.True(new GeneralUserSettingsViewModel(new()).IsStartupUpdateCheckEnabled);
    }

    [Fact]
    public async Task AgentsAndMcpClientsCanTurnTheStartupCheckOff()
    {
        var updates = new FakeUpdateCheck();
        using var context = new MainWindowTestContext(updateCheck: updates);
        var workspace = context.CreateToolWorkspace();

        var before = await WorkspaceAiCoverageTests.Call(workspace, "get_application_settings", new { });
        Assert.True(before.GetProperty("result").GetProperty("settings").GetProperty("general").GetProperty("is_startup_update_check_enabled").GetBoolean());
        var after = await WorkspaceAiCoverageTests.Call(workspace, "set_application_settings",
            new { settings = new { general = new { is_startup_update_check_enabled = false } } });

        Assert.False(after.GetProperty("result").GetProperty("settings").GetProperty("general").GetProperty("is_startup_update_check_enabled").GetBoolean());
        Assert.False(context.Settings.Saved[^1].General.IsStartupUpdateCheckEnabled);
        context.ViewModel.CheckForUpdatesAtStartup();
        await Task.Delay(50);
        Assert.Equal(0, updates.DueChecks);
    }

    [Fact]
    public async Task CheckingFromTheHelpMenuOffersTheReleasePage()
    {
        var updates = new FakeUpdateCheck { Now = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page) };
        using var context = new MainWindowTestContext(updateCheck: updates);
        context.Dialogs.ConfirmationResult = true;

        await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(1, updates.NowChecks);
        Assert.Equal(0, updates.DueChecks);
        Assert.True(context.ViewModel.HasAvailableUpdate);
        Assert.Equal(new Uri?[] { Page }, updates.Opened);

        context.Dialogs.ConfirmationResult = false;
        await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Single(updates.Opened);
    }

    [Fact]
    public async Task CheckingFromTheHelpMenuSaysWhenThisCopyIsUpToDateOrChecksAreOff()
    {
        var updates = new FakeUpdateCheck { Now = new(CadUpdateCheckStatus.UpToDate, "0.2.2", "0.2.2", Page) };
        using var context = new MainWindowTestContext(updateCheck: updates);

        await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
        var upToDate = Assert.Single(context.Context.Platform.SnackbarMessages);
        Assert.Equal(CadUiText.Format(LangKeys.UpdateUpToDateFormat, "0.2.2"), upToDate.Content);
        Assert.Equal(CadMessageLevel.Information, upToDate.Level);

        updates.Now = new(CadUpdateCheckStatus.Disabled, "0.2.2");
        await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal((CadUiText.Get(LangKeys.UpdateCheckDisabled), CadMessageLevel.Warning),
            ((string)context.Context.Platform.SnackbarMessages[^1].Content, context.Context.Platform.SnackbarMessages[^1].Level));
        Assert.False(context.ViewModel.HasAvailableUpdate);
        Assert.Empty(context.Dialogs.Errors);
        Assert.Empty(updates.Opened);
    }

    [Fact]
    public async Task AFailedCheckFromTheHelpMenuIsReportedInTheUiLanguage()
    {
        var updates = new FakeUpdateCheck
        {
            Now = new(CadUpdateCheckStatus.Failed, "0.2.2", Failure: CadUpdateCheckFailure.Network, Detail: "No such host is known.")
        };
        using var context = new MainWindowTestContext(updateCheck: updates);
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
            var message = Assert.Single(context.Dialogs.Errors);
            Assert.StartsWith(CadUiText.Format(LangKeys.UpdateCheckFailedFormat, CadUiText.Get(LangKeys.UpdateCheckNetwork)), message);
            Assert.EndsWith("详细信息：No such host is known.", message);

            updates.Now = new(CadUpdateCheckStatus.Failed, "0.2.2", Failure: CadUpdateCheckFailure.HttpStatus, Detail: "403 Forbidden");
            await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal("无法检查更新。GitHub 返回了 HTTP 403 Forbidden。", context.Dialogs.Errors[^1]);

            updates.NowFailure = new InvalidOperationException("unexpected");
            await context.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal("无法检查更新。unexpected", context.Dialogs.Errors[^1]);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
        Assert.False(context.ViewModel.HasAvailableUpdate);
    }

    [Theory]
    [InlineData(CadUpdateCheckFailure.Timeout, "GitHub did not answer within 10 seconds.")]
    [InlineData(CadUpdateCheckFailure.NoRelease, "No release has been published yet.")]
    [InlineData(CadUpdateCheckFailure.InvalidResponse, "GitHub's reply could not be read.")]
    [InlineData(CadUpdateCheckFailure.UnrecognizedVersion, "\"nightly\" is not a release version (major.minor.patch).")]
    public void EveryFailureSaysWhatWentWrong(CadUpdateCheckFailure failure, string reason)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var detail = failure == CadUpdateCheckFailure.UnrecognizedVersion ? "nightly" : null;
            Assert.Equal("Could not check for updates. " + reason,
                MainViewModel.DescribeUpdateFailure(new(CadUpdateCheckStatus.Failed, "0.2.2", Failure: failure, Detail: detail)));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public async Task ABrowserThatCannotOpenNamesTheReleasePage()
    {
        var updates = new FakeUpdateCheck { Due = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page, IsFromCache: true), CanOpen = false };
        using var context = new MainWindowTestContext(updateCheck: updates);
        context.ViewModel.CheckForUpdatesAtStartup();
        await WaitUntil(() => context.ViewModel.HasAvailableUpdate);

        context.ViewModel.OpenReleasePageCommand.Execute(null);

        var warning = Assert.Single(context.Context.Platform.SnackbarMessages);
        Assert.Equal(CadMessageLevel.Warning, warning.Level);
        Assert.Contains(Page.AbsoluteUri, (string)warning.Content);
    }

    [Fact]
    public async Task TheTitleBarToolTipFollowsTheUiLanguage()
    {
        var updates = new FakeUpdateCheck { Due = new(CadUpdateCheckStatus.UpdateAvailable, "0.2.2", "0.3.0", Page, IsFromCache: true) };
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            using var context = new MainWindowTestContext(updateCheck: updates, initialCultureLcid: 1033, applyRealCulture: true);
            context.ViewModel.CheckForUpdatesAtStartup();
            await WaitUntil(() => context.ViewModel.HasAvailableUpdate);
            var english = context.ViewModel.AvailableUpdateToolTip;
            var changed = new List<string?>();
            context.ViewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            context.ViewModel.ChangeCultureCommand.Execute("1041");

            Assert.Contains(nameof(MainViewModel.AvailableUpdateToolTip), changed);
            Assert.NotEqual(english, context.ViewModel.AvailableUpdateToolTip);
            Assert.Equal(CadUiText.Format(LangKeys.UpdateAvailableToolTipFormat, "0.3.0"), context.ViewModel.AvailableUpdateToolTip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CadUiText.NotifyLanguageChanged();
        }
    }

    [Fact]
    public void WithoutAnUpdateServiceTheMenuItemIsDisabled()
    {
        using var context = new MainWindowTestContext();
        Assert.False(context.ViewModel.CheckForUpdatesCommand.CanExecute(null));
        context.ViewModel.CheckForUpdatesAtStartup();
        Assert.False(context.ViewModel.HasAvailableUpdate);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500 && !condition(); attempt++)
            await Task.Delay(10);
        Assert.True(condition(), "The condition was not met in time.");
    }

    private sealed class FakeUpdateCheck : ICadUpdateCheckService
    {
        public bool IsDisabled => false;
        public string CurrentVersion => "0.2.2";
        public CadUpdateCheckResult? Due { get; set; }
        public Exception? DueFailure { get; set; }
        public CadUpdateCheckResult Now { get; set; } = new(CadUpdateCheckStatus.UpToDate, "0.2.2", "0.2.2");
        public Exception? NowFailure { get; set; }
        public bool CanOpen { get; set; } = true;
        public int DueChecks { get; private set; }
        public int NowChecks { get; private set; }
        public List<Uri?> Opened { get; } = [];

        public Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken cancellationToken = default)
        {
            DueChecks++;
            return DueFailure is null ? Task.FromResult(Due) : Task.FromException<CadUpdateCheckResult?>(DueFailure);
        }

        public Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default)
        {
            NowChecks++;
            return NowFailure is null ? Task.FromResult(Now) : Task.FromException<CadUpdateCheckResult>(NowFailure);
        }

        public bool OpenReleasePage(Uri? releasePage)
        {
            Opened.Add(releasePage);
            return CanOpen;
        }
    }
}
