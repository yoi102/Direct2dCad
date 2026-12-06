namespace Direct2dCad.ViewModels;

public partial class MainViewModel
{
    /// <summary>How often open drawings write recovery copies.</summary>
    public static TimeSpan RecoveryCaptureInterval { get; } = TimeSpan.FromSeconds(60);

    private CadApplicationExit? _applicationExit;

    /// <summary>The window-close protocol; hosts call <see cref="CadApplicationExit.OnClosing"/> from Closing.</summary>
    public CadApplicationExit ApplicationExit => _applicationExit ??= new(ConfirmApplicationExitAsync, CompleteApplicationExitAsync);

    /// <summary>
    /// Always confirms exiting first, then resolves unsaved drawings. True when the application may exit. Recovery
    /// copies stay until <see cref="CompleteApplicationExitAsync"/>, so an exit that fails or is abandoned after this
    /// keeps them and keeps writing them.
    /// </summary>
    public async Task<bool> ConfirmApplicationExitAsync()
    {
        if (!await _dialogService.ShowExitConfirmation())
            return false;
        return await ResolveUnsavedDocumentsAsync();
    }

    /// <summary>The exit's last step, after the host saved its layout: closing is now certain.</summary>
    private async Task CompleteApplicationExitAsync()
    {
        // Copies left behind are offered at the next start; failing to delete them must not keep the window open.
        try { await CompleteRecoverySessionAsync(); }
        catch (Exception exception) { System.Diagnostics.Trace.TraceWarning($"Recovery cleanup at exit failed: {exception}"); }
        await ShutdownServicesAsync();
    }

    /// <summary>The periodic recovery-copy writer; the host starts it once its window is up and disposes it on close.</summary>
    public CadPeriodicWork CreateRecoveryCapture(Action<Exception> onError) =>
        new(RecoveryCaptureInterval, CaptureRecoveryCopiesAsync, onError);
}
