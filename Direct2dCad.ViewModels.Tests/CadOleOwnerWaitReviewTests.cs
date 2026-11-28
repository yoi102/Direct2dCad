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
/// A print-thread OLE draw that the UI thread had already started was waited for with no limit after the
/// timed wait gave up, so an OLE server that hung mid-draw blocked printing for good.
/// </summary>
public sealed class CadOleOwnerWaitReviewTests
{
    [Fact]
    public void ADrawThatHangsOnTheOwnerIsGivenUpAfterABoundedWait()
    {
        using var owner = new OwnerThread();
        using var context = owner.Invoke(() => new Context());
        try
        {
            var print = StartPrintThread(() => context.Controller.Draw(context.Request()));
            Assert.True(context.Host.DrawStarted.Wait(TimeSpan.FromSeconds(10)));

            Assert.True(print.Thread.Join(TimeSpan.FromSeconds(30)), "The print thread was still waiting for the hung draw.");
            Assert.Null(print.Failure);
            Assert.Null(print.Result);
        }
        finally
        {
            context.Host.ReleaseDraw.Set();
        }

        // The late draw finishes on the owner without failing there, and the owner keeps working.
        Assert.Equal(0, owner.Invoke(() => 0));
        Assert.Empty(owner.Failures);
        Assert.Single(context.Host.DrawThreads);
    }

    private static PrintRun StartPrintThread(Func<CadOleRenderData?> action)
    {
        var run = new PrintRun();
        run.Thread = new Thread(() =>
        {
            try { run.Result = action(); }
            catch (Exception exception) { run.Failure = exception; }
        }) { IsBackground = true, Name = "Test print worker" };
        run.Thread.Start();
        return run;
    }

    private sealed class PrintRun
    {
        public Thread Thread { get; set; } = null!;
        public CadOleRenderData? Result { get; set; }
        public Exception? Failure { get; set; }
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
            Controller = new(Editor, Host, _provider.GetRequiredService<ISubscriber<CadOleObjectUpdatedMessage>>(), _ => { },
                ownerDrawTimeout: TimeSpan.FromMilliseconds(100));
        }

        public CadOleRenderRequest Request() =>
            new(CadOleRenderKey.ForEntity(Entity.Id), Entity.OleMemory, 1, 1, 0, 0, 1, 1);

        public void Dispose()
        {
            Controller.Dispose();
            _provider.Dispose();
        }
    }

    /// <summary>An OLE host whose draw blocks, as a hung OLE server would, until the test releases it.</summary>
    private sealed class Host : IOleHostService
    {
        public ManualResetEventSlim DrawStarted { get; } = new();
        public ManualResetEventSlim ReleaseDraw { get; } = new();
        public ConcurrentQueue<int> DrawThreads { get; } = new();
        public CadOleImportData? LoadFromClipboard() => null;
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request)
        {
            DrawThreads.Enqueue(Environment.CurrentManagedThreadId);
            DrawStarted.Set();
            ReleaseDraw.Wait(TimeSpan.FromSeconds(60));
            return new(1, 1, 4, [1, 2, 3, 255]);
        }
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) { }
        public void EndEditSession(Guid sessionId, EntityId entityId) { }
        public void EndEditSessions(Guid sessionId) { }
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) { }
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
        public void ReleaseRenderSessions(Guid sessionId) { }
    }

    /// <summary>A UI-like thread with a message-pumping SynchronizationContext that records callback failures.</summary>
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
                {
                    try { callback(state); }
                    catch (Exception exception) { Failures.Enqueue(exception); }
                }
            }) { IsBackground = true, Name = "Test UI thread" };
            _thread.Start();
        }

        public ConcurrentQueue<Exception> Failures { get; } = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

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
