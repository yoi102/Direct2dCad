using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class OleLifecycleIntegrationTests
{
    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task OleObject_CreatePersistReloadAdviseDrawAndDisposeCompletesLifecycle()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"Direct2dCad-Ole-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, "Direct2dCad OLE lifecycle integration");

            await RunOnStaThreadAsync(() =>
            {
                using var apartment = new OleApartment();
                byte[] persistedBytes;
                using (var source = OleSession.FromFile(path))
                {
                    var firstDraw = source.Draw(320, 180, 0, 0, 320, 180);
                    Assert.Equal(320 * 180 * 4, firstDraw.Length);
                    persistedBytes = source.CreateSnapshot().Payload;
                    Assert.NotEmpty(persistedBytes);
                }

                var payload = OlePayload.Decode(persistedBytes);
                Assert.Equal(Path.GetFileName(path), payload.Name);
                var notifications = new List<bool>();
                var reloaded = OleSession.Load(payload.Storage, payload.Aspect);
                reloaded.Changed = notifications.Add;
                var adviseSink = reloaded.Site!;

                adviseSink.OnViewChange(1, -1);
                adviseSink.OnClose();
                var region = reloaded.Draw(640, 360, 120, 80, 200, 140);

                // A view change is not persisted; closing the server is.
                Assert.Equal([false, true], notifications);
                Assert.Equal(200 * 140 * 4, region.Length);

                reloaded.Dispose();
                Assert.Throws<ObjectDisposedException>(() => reloaded.Draw(32, 32, 0, 0, 32, 32));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Task RunOnStaThreadAsync(Action action)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
