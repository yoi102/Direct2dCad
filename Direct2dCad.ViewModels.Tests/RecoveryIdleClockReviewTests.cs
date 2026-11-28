using Direct2dCad.ViewModels.Services.Documents;
using Microsoft.Extensions.Time.Testing;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// A recovery copy is written once the drawing has been idle for <see cref="EditorTabViewModel.RecoveryIdleDelay"/>,
/// measured on the tab's clock, so tests advance a fake clock instead of sleeping for five real seconds.
/// </summary>
public sealed class RecoveryIdleClockReviewTests
{
    [Fact]
    public async Task RecoveryCopyWaitsForTheIdleDelayOnTheTabsClock()
    {
        var directory = Path.Combine(Path.GetTempPath(), "RecoveryIdleClock-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new CadRecoveryStore(directory, trackSession: true);
            using var context = new MainWindowTestContext(store);
            var (tab, _) = context.AddDocument("Idle");
            tab.CadDocumentViewModel.CadEditor.AddLine(default, new(10, 10));
            var clock = new FakeTimeProvider(tab.CadDocumentViewModel.LastInteractionAtUtc);
            tab.RecoveryClock = clock;

            clock.Advance(EditorTabViewModel.RecoveryIdleDelay - TimeSpan.FromMilliseconds(1));
            await tab.TryWriteRecoveryAsync(store);
            Assert.Empty(store.List());

            clock.Advance(TimeSpan.FromMilliseconds(1));
            await tab.TryWriteRecoveryAsync(store);
            Assert.Equal(tab.CadDocumentViewModel.CadEditor.Document.Id.ToString(), Assert.Single(store.List()).DocumentId);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
