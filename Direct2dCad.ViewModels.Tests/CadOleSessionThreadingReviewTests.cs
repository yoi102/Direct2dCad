using System.Collections.Concurrent;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Print, print preview and view capture render on their own STA threads. OLE objects and the
/// host's render-session cache belong to the UI thread, so those draws must be marshalled there.
/// </summary>
public sealed class CadOleSessionThreadingReviewTests
{
    [Fact]
    public void DrawFromAPrintThreadRunsOnTheOwnerThread()
    {
        using var owner = new OwnerThread();
        using var context = owner.Invoke(() => new Context());

        var result = RunOnPrintThread(() => context.Controller.Draw(context.Request()));

        Assert.Equal(new byte[] { 1, 2, 3, 255 }, result?.Pixels);
        Assert.Equal([context.Entity.Id], context.Host.DrawnEntities);
        Assert.Equal([owner.ThreadId], context.Host.DrawThreads);
    }

    [Fact]
    public void ReleaseFromAnotherThreadRunsOnTheOwnerThread()
    {
        using var owner = new OwnerThread();
        using var context = owner.Invoke(() => new Context());

        RunOnPrintThread(() => { context.Controller.Release(CadOleRenderKey.ForEntity(context.Entity.Id)); return 0; });
        owner.Invoke(() => 0); // drain the posted release

        Assert.Equal([owner.ThreadId], context.Host.ReleaseThreads);
    }

    [Fact]
    public void BlockedOwnerSkipsTheTileInsteadOfDrawingOffThread()
    {
        using var owner = new OwnerThread();
        using var context = owner.Invoke(() => new Context());
        using var release = new ManualResetEventSlim();
        owner.Post(release.Wait);
        var timeout = CadOleSessionController.OwnerDrawTimeout;
        CadOleSessionController.OwnerDrawTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            Assert.Null(RunOnPrintThread(() => context.Controller.Draw(context.Request())));
        }
        finally
        {
            CadOleSessionController.OwnerDrawTimeout = timeout;
            release.Set();
        }

        owner.Invoke(() => 0); // the abandoned draw must not run late either
        Assert.Empty(context.Host.DrawThreads);
    }

    [Fact]
    public void DrawOnTheOwnerThreadIsDirect()
    {
        using var owner = new OwnerThread();
        using var context = owner.Invoke(() => new Context());

        Assert.NotNull(owner.Invoke(() => context.Controller.Draw(context.Request())));
        Assert.Equal([owner.ThreadId], context.Host.DrawThreads);
    }

    private static T RunOnPrintThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception exception) { failure = exception; }
        }) { IsBackground = true, Name = "Test print worker" };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) throw failure;
        return result;
    }

    private sealed class Context : IDisposable
    {
        private readonly ServiceProvider _provider;
        public CadEditor Editor { get; } = new(CadDocument.Create("OLE"));
        public Direct2dCad.Db.Data.Entities.CadOleObject Entity { get; }
        public Host Host { get; } = new();
        public CadOleSessionController Controller { get; }

        public Context()
        {
            var services = new ServiceCollection();
            services.AddMessagePipe();
            _provider = services.BuildServiceProvider();
            Entity = Editor.Document.AddOleObject(CadRectD.FromXYWH(0, 0, 10, 10), [1]);
            Controller = new(Editor, Host, _provider.GetRequiredService<ISubscriber<CadOleObjectUpdatedMessage>>(), _ => { });
        }

        public CadOleRenderRequest Request() =>
            new(CadOleRenderKey.ForEntity(Entity.Id), Entity.OleMemory, 1, 1, 0, 0, 1, 1);

        public void Dispose()
        {
            Controller.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class Host : IOleHostService
    {
        public ConcurrentQueue<int> DrawThreads { get; } = new();
        public ConcurrentQueue<EntityId> DrawnEntities { get; } = new();
        public ConcurrentQueue<int> ReleaseThreads { get; } = new();
        public CadOleImportData? LoadFromClipboard() => null;
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request)
        {
            DrawThreads.Enqueue(Environment.CurrentManagedThreadId);
            DrawnEntities.Enqueue(request.EntityId!.Value);
            return new(1, 1, 4, [1, 2, 3, 255]);
        }
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) { }
        public void EndEditSession(Guid sessionId, EntityId entityId) { }
        public void EndEditSessions(Guid sessionId) { }
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) => ReleaseThreads.Enqueue(Environment.CurrentManagedThreadId);
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
        public void ReleaseRenderSessions(Guid sessionId) { }
    }

    /// <summary>A UI-like thread with a message-pumping SynchronizationContext.</summary>
    private sealed class OwnerThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public OwnerThread()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                    callback(state);
            }) { IsBackground = true, Name = "Test UI thread" };
            _thread.Start();
        }

        public int ThreadId => _thread.ManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Post(Action action) => Post(_ => action(), null);

        public T Invoke<T>(Func<T> action)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ =>
            {
                try { completion.SetResult(action()); }
                catch (Exception exception) { completion.SetException(exception); }
            }, null);
            return completion.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(30));
            _queue.Dispose();
        }
    }
}
