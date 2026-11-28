using System.Windows.Threading;
using Direct2dCad.Rendering;

namespace Direct2dCad.wpf.Controls;

// Read and driven by Direct2dCad.Windows.IntegrationTests (InternalsVisibleTo) instead of reaching the private
// members by reflection.
public partial class CadCanvas
{
    internal DispatcherTimer RenderCacheRetryTimer => _renderCacheRetryTimer;

    internal ICadRenderSession? RenderCacheRetrySession
    {
        get => _renderCacheRetrySession;
        set => _renderCacheRetrySession = value;
    }

    internal bool IsRenderCacheBuildScheduled => _renderCacheBuildScheduled;

    internal void FlushScheduledRenderForTesting() => FlushScheduledRender();

    internal void RequestRenderCacheBuildForTesting(object? sender) => OnRenderCacheBuildRequested(sender, EventArgs.Empty);
}
