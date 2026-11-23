using System.Collections.Concurrent;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Ole.Windows;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.wpf.Services.Ole;
using Direct2dCad.wpf.Services.Printing;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;
using CadOleDrawData = Direct2dCad.ViewModels.Services.Platform.CadOleDrawData;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// WPF print and print preview render on a throwaway STA thread, but OLE objects and the host's
/// render-session cache are shared with the screen renderer on the UI thread. Every OLE draw made
/// for the print must therefore run on the UI thread, and the session it leaves behind must still
/// draw for the screen once the print thread has exited.
/// </summary>
public sealed class OlePrintThreadReviewTests
{
    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task PrintPreviewDrawsOleObjectsOnTheUiThreadAndLeavesALiveSessionForTheScreen()
    {
        var oleBytes = await CreateOleBytesAsync();
        Fixture fixture = null!;
        var uiThread = 0;
        WpfTestDispatcher.Run(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            fixture = new Fixture(oleBytes);
        });
        try
        {
            await CadPrintService.RunOnStaThreadAsync(() => CadPrintService.CreatePreviewImage(fixture.Request));

            Assert.NotEmpty(fixture.Host.DrawThreads);
            Assert.All(fixture.Host.DrawThreads, thread => Assert.Equal(uiThread, thread));
            Assert.All(fixture.Host.Results, result => Assert.NotNull(result));
            WpfTestDispatcher.Run(() => Assert.NotNull(fixture.Controller.Draw(new CadOleRenderRequest(
                CadOleRenderKey.ForEntity(fixture.Entity.Id), fixture.Entity.OleMemory, 64, 48, 0, 0, 64, 48))));
        }
        finally
        {
            WpfTestDispatcher.Run(fixture.Dispose);
        }
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task HostRefusesOleDrawsFromAThreadOtherThanTheUiThread()
    {
        var oleBytes = await CreateOleBytesAsync();
        OleHostService host = null!;
        WpfTestDispatcher.Run(() => host = new OleHostService(new NullPublisher()));
        try
        {
            var request = new CadOleDrawRequest(new EntityId(1), Guid.Empty, oleBytes, 32, 32, 0, 0, 32, 32);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CadPrintService.RunOnStaThreadAsync(() => host.DrawOleObject(Guid.NewGuid(), request)));
        }
        finally
        {
            WpfTestDispatcher.Run(host.Dispose);
        }
    }

    private static async Task<byte[]> CreateOleBytesAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-OlePrint-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, "Direct2dCad OLE print thread");
            return await CadPrintService.RunOnStaThreadAsync(() =>
            {
                using var initialization = OleInitializationScope.Enter();
                using var source = DrawableOleObjectFactory.CreateFromFile(path);
                return source.GetBackingStorageBytes();
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly OleHostService _ole;

        public Fixture(byte[] oleBytes)
        {
            var services = new ServiceCollection();
            services.AddMessagePipe();
            _provider = services.BuildServiceProvider();
            _ole = new OleHostService(_provider.GetRequiredService<IPublisher<CadOleObjectUpdatedMessage>>());
            Host = new RecordingHost(_ole);
            var editor = new CadEditor(CadDocument.Create("OLE print"));
            Entity = editor.Document.AddOleObject(CadRectD.FromXYWH(10, 10, 40, 30), oleBytes);
            Controller = new CadOleSessionController(editor, Host,
                _provider.GetRequiredService<ISubscriber<CadOleObjectUpdatedMessage>>(), _ => { });
            Request = new CadPrintRequest("OLE print", editor.Document, CadRectD.FromXYWH(0, 0, 60, 50),
                editor.Document.Layouts.Keys.First(), Controller.Draw) { IsModelSpace = true };
        }

        public RecordingHost Host { get; }
        public Direct2dCad.Db.Data.Entities.CadOleObject Entity { get; }
        public CadOleSessionController Controller { get; }
        public CadPrintRequest Request { get; }

        public void Dispose()
        {
            Controller.Dispose();
            _ole.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class RecordingHost(IOleHostService inner) : IOleHostService
    {
        public ConcurrentQueue<int> DrawThreads { get; } = new();
        public ConcurrentQueue<CadOleDrawData?> Results { get; } = new();
        public CadOleImportData? LoadFromClipboard() => inner.LoadFromClipboard();
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request)
        {
            DrawThreads.Enqueue(Environment.CurrentManagedThreadId);
            var result = inner.DrawOleObject(sessionId, request);
            Results.Enqueue(result);
            return result;
        }
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) => inner.BeginEdit(sessionId, entityId, oleBytes, objectName);
        public void EndEditSession(Guid sessionId, EntityId entityId) => inner.EndEditSession(sessionId, entityId);
        public void EndEditSessions(Guid sessionId) => inner.EndEditSessions(sessionId);
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) => inner.ReleaseRenderSession(sessionId, entityId);
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) => inner.ReleaseTransientRenderSession(sessionId, renderId);
        public void ReleaseRenderSessions(Guid sessionId) => inner.ReleaseRenderSessions(sessionId);
    }

    private sealed class NullPublisher : IPublisher<CadOleObjectUpdatedMessage>
    {
        public void Publish(CadOleObjectUpdatedMessage message) { }
    }
}
