namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The owner-draw timeout belongs to each controller. A short timeout given to one controller
/// (as the blocked-owner test does) must not shorten the wait of any other controller, including
/// those that other tests in this assembly create in parallel.
/// </summary>
public sealed partial class CadOleSessionThreadingReviewTests
{
    [Fact]
    public async Task OwnerDrawTimeoutIsPerControllerAndDoesNotLeakIntoOthers()
    {
        using var owner = new OwnerThread();
        using var impatient = owner.Invoke(() => new Context(TimeSpan.FromMilliseconds(50)));
        using var patient = owner.Invoke(() => new Context());
        using var release = new ManualResetEventSlim();
        owner.Post(release.Wait);
        try
        {
            Assert.Null(RunOnPrintThread(() => impatient.Controller.Draw(impatient.Request())));
            var patientDraw = Task.Run(() => RunOnPrintThread(() => patient.Controller.Draw(patient.Request())));
            // Longer than the impatient controller's timeout, far shorter than the default 10 s.
            Assert.NotSame(patientDraw, await Task.WhenAny(patientDraw, Task.Delay(500)));
            release.Set();
            Assert.Equal(new byte[] { 1, 2, 3, 255 }, (await patientDraw.WaitAsync(TimeSpan.FromSeconds(30)))?.Pixels);
        }
        finally
        {
            release.Set();
        }
        Assert.Empty(impatient.Host.DrawThreads);
        Assert.Equal([owner.ThreadId], patient.Host.DrawThreads);
    }
}
