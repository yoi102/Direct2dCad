using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Updates;

namespace Direct2dCad.ViewModels;

public partial class MainViewModel
{
    private readonly ICadUpdateCheckService? _updateCheck;
    private Uri? _availableReleasePage;

    /// <summary>The newer release a check found; the title bar offers its release page while this is set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableUpdate), nameof(AvailableUpdateToolTip))]
    public partial string? AvailableUpdateVersion { get; private set; }

    public bool HasAvailableUpdate => AvailableUpdateVersion is not null;

    public string AvailableUpdateToolTip =>
        AvailableUpdateVersion is { } version ? CadUiText.Format(LangKeys.UpdateAvailableToolTipFormat, version) : string.Empty;

    /// <summary>
    /// The automatic check. Hosts call it once the main window has opened; it returns at once, asks GitHub at most once
    /// a day in the background and says nothing unless a newer release exists (failures only reach the running log).
    /// </summary>
    public void CheckForUpdatesAtStartup()
    {
        if (_updateCheck is null || !_userSettings.General.IsStartupUpdateCheckEnabled) return;
        CadTaskObserver.Observe(CheckForUpdatesAtStartupAsync(_updateCheck),
            exception => Trace.TraceWarning($"The startup update check failed: {exception}"));
    }

    internal async Task CheckForUpdatesAtStartupAsync(ICadUpdateCheckService updates)
    {
        if (await updates.CheckIfDueAsync() is not { Status: CadUpdateCheckStatus.UpdateAvailable } result) return;
        ShowAvailableUpdate(result);
        // A release already announced today stays in the title bar without being announced again.
        if (!result.IsFromCache)
            _snackbarService.Enqueue(CadUiText.Format(LangKeys.UpdateAvailableNoticeFormat, result.LatestVersion));
    }

    private bool CanCheckForUpdates() => _updateCheck is not null;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateCheck is null) return;
        var title = CadUiText.Get(LangKeys.CheckForUpdates);
        CadUpdateCheckResult result;
        try
        {
            result = await _updateCheck.CheckNowAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.TraceWarning($"The update check failed: {exception}");
            await _dialogService.ShowOrReplaceMessageDialogAsync(CadUiText.Format(LangKeys.UpdateCheckFailedFormat, exception.Message), title);
            return;
        }

        switch (result.Status)
        {
            case CadUpdateCheckStatus.UpdateAvailable:
                ShowAvailableUpdate(result);
                if (await _dialogService.ShowOrReplaceMessageDialogWithCancelAsync(
                        CadUiText.Format(LangKeys.UpdateAvailableMessageFormat, result.LatestVersion, result.CurrentVersion), title))
                    OpenReleasePage();
                break;
            case CadUpdateCheckStatus.UpToDate:
                _snackbarService.Enqueue(CadUiText.Format(LangKeys.UpdateUpToDateFormat, result.CurrentVersion));
                break;
            case CadUpdateCheckStatus.Disabled:
                _snackbarService.Enqueue(CadUiText.Get(LangKeys.UpdateCheckDisabled), level: CadMessageLevel.Warning);
                break;
            default:
                await _dialogService.ShowOrReplaceMessageDialogAsync(DescribeUpdateFailure(result), title);
                break;
        }
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        if (_updateCheck is null || _updateCheck.OpenReleasePage(_availableReleasePage)) return;
        _snackbarService.Enqueue(CadUiText.Format(LangKeys.UpdateReleasePageOpenFailedFormat,
            (_availableReleasePage ?? CadUpdateCheckService.LatestReleasePage).AbsoluteUri), level: CadMessageLevel.Warning);
    }

    private void ShowAvailableUpdate(CadUpdateCheckResult result)
    {
        _availableReleasePage = result.ReleasePage;
        AvailableUpdateVersion = result.LatestVersion;
    }

    /// <summary>Why a check failed, in the UI language; the system's own text follows as detail where it helps.</summary>
    internal static string DescribeUpdateFailure(CadUpdateCheckResult result)
    {
        var reason = result.Failure switch
        {
            CadUpdateCheckFailure.Timeout => CadUiText.Format(LangKeys.UpdateCheckTimeoutFormat, CadUpdateCheckService.RequestTimeout.TotalSeconds),
            CadUpdateCheckFailure.HttpStatus => CadUiText.Format(LangKeys.UpdateCheckHttpStatusFormat, result.Detail),
            CadUpdateCheckFailure.NoRelease => CadUiText.Get(LangKeys.UpdateCheckNoRelease),
            CadUpdateCheckFailure.InvalidResponse => CadUiText.Get(LangKeys.UpdateCheckInvalidResponse),
            CadUpdateCheckFailure.UnrecognizedVersion => CadUiText.Format(LangKeys.UpdateCheckUnrecognizedVersionFormat, result.Detail),
            _ => CadUiText.Get(LangKeys.UpdateCheckNetwork)
        };
        var sentence = CadUiText.Format(LangKeys.UpdateCheckFailedFormat, reason);
        return result.Failure is CadUpdateCheckFailure.Network or CadUpdateCheckFailure.InvalidResponse && !string.IsNullOrWhiteSpace(result.Detail)
            ? sentence + Environment.NewLine + Environment.NewLine + CadUiText.Format(LangKeys.L10nErrorDetailFormat, result.Detail)
            : sentence;
    }
}
