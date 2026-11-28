using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels;

/// <summary>One coalesced frame request for a document's render session.</summary>
internal readonly record struct CadRenderRequest(
    CadRenderInvalidation Invalidation,
    bool DrawGripHandles,
    bool UpdateHandleScene,
    bool BaseSceneChanged);

/// <summary>
/// Coalesces render requests into one pending frame and hands it to the host's scheduler, or renders at once
/// when no scheduler is set. Invalidations are unioned and the handle and base-scene flags accumulate until the
/// frame runs; the grip-handle flag is the latest request's. A scheduler that is replaced, or a queue that is
/// closed, drops the callbacks already handed out.
/// </summary>
internal sealed class CadRenderRequestQueue(Action<CadRenderRequest> render)
{
    private Action<Action>? _scheduler;
    private bool _hasPendingRender;
    private bool _renderScheduled;
    private bool _closed;
    private long _schedulerVersion;
    private CadRenderInvalidation _pendingInvalidation = CadRenderInvalidation.Empty;
    private bool _pendingDrawGripHandles = true;
    private bool _pendingUpdateHandleScene;
    private bool _pendingBaseSceneChanged;

    public bool HasPendingRender => _hasPendingRender;

    public void SetScheduler(Action<Action>? scheduler)
    {
        if (_closed)
            return;
        _scheduler = scheduler;
        _renderScheduled = false;
        _schedulerVersion = unchecked(_schedulerVersion + 1);
        if (scheduler is not null)
            SchedulePendingRender();
    }

    public void Request(CadRenderInvalidation invalidation, bool drawGripHandles, bool updateHandleScene,
        bool baseSceneChanged)
    {
        if (_closed)
            return;
        if (_hasPendingRender)
            _pendingInvalidation = _pendingInvalidation.Union(invalidation);
        else
            _pendingInvalidation = invalidation;

        _hasPendingRender = true;
        _pendingDrawGripHandles = drawGripHandles;
        _pendingUpdateHandleScene |= updateHandleScene;
        _pendingBaseSceneChanged |= baseSceneChanged;
        SchedulePendingRender();
    }

    /// <summary>Stops rendering for good: drops the pending frame and every scheduled callback.</summary>
    public void Close()
    {
        _closed = true;
        _scheduler = null;
        _hasPendingRender = false;
        _renderScheduled = false;
        _schedulerVersion = unchecked(_schedulerVersion + 1);
    }

    private void SchedulePendingRender()
    {
        if (!_hasPendingRender || _renderScheduled)
            return;

        if (_scheduler is null)
        {
            FlushPendingRender();
            return;
        }

        _renderScheduled = true;
        var schedulerVersion = _schedulerVersion;
        _scheduler(() =>
        {
            if (_closed || schedulerVersion != _schedulerVersion)
                return;

            _renderScheduled = false;
            FlushPendingRender();
        });
    }

    private void FlushPendingRender()
    {
        if (!_hasPendingRender || _closed)
            return;

        var request = new CadRenderRequest(_pendingInvalidation, _pendingDrawGripHandles,
            _pendingUpdateHandleScene, _pendingBaseSceneChanged);
        _hasPendingRender = false;
        _pendingInvalidation = CadRenderInvalidation.Empty;
        _pendingUpdateHandleScene = false;
        _pendingBaseSceneChanged = false;

        render(request);
    }
}
