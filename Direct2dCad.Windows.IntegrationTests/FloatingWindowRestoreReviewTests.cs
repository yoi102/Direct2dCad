using System.Windows;
using AvalonDock;
using AvalonDock.Core;
using AvalonDock.Layout;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.wpf.Services.Application;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A floating panel saved on a monitor that is no longer connected must reopen where it can be
/// grabbed; one saved on a monitor that is still connected must stay where it was.
/// </summary>
public sealed class FloatingWindowRestoreReviewTests
{
    private static readonly CadScreenWorkArea Primary = new(new(0, 0, 1920, 1040), true);
    private static readonly CadScreenWorkArea Secondary = new(new(1920, 0, 1280, 984), false);

    [Fact]
    public void FloatingPanelSavedOnADisconnectedMonitorIsMovedOntoThePrimaryScreen()
    {
        var pane = SaveAndRestore(left: 4200, top: 300, [Primary]);
        Assert.True(CadFloatingWindowPlacement.IsReachable(
            new(pane.FloatingLeft, pane.FloatingTop, pane.FloatingWidth, pane.FloatingHeight), [Primary]));
        Assert.InRange(pane.FloatingLeft, 0, 1920 - 320);
        Assert.Equal(300, pane.FloatingTop);
        Assert.Equal(320, pane.FloatingWidth);
    }

    [Fact]
    public void FloatingPanelOnAConnectedSecondaryMonitorKeepsItsPosition()
    {
        var pane = SaveAndRestore(left: 2400, top: 120, [Primary, Secondary]);
        Assert.Equal(2400, pane.FloatingLeft);
        Assert.Equal(120, pane.FloatingTop);
    }

    private static LayoutAnchorablePane SaveAndRestore(double left, double top, IReadOnlyList<CadScreenWorkArea> screens)
    {
        LayoutAnchorablePane? restored = null;
        RunSta(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad-floating-layout-{Guid.NewGuid():N}");
            try
            {
                var store = new InMemoryStore();
                var path = Path.Combine(directory, "toolbox-layout.json");
                var docked = new TestToolbox(store, "toolbox.docked");
                var floating = new TestToolbox(store, "toolbox.floating");
                new ToolboxLayoutPersistenceService(store, path, () => screens)
                    .Save(new ToggleDockingManager { Layout = CreateLayout(docked, floating, left, top) }, [docked, floating]);

                var target = new ToggleDockingManager { Layout = CreateLayout(docked, floating, 0, 0) };
                Assert.True(new ToolboxLayoutPersistenceService(store, path, () => screens).Restore(target, [docked, floating]));
                restored = target.Layout.FloatingWindows.SelectMany(window => window.Descendents())
                    .OfType<LayoutAnchorablePane>().Single(pane => pane.Children.Any(child => child.ContentId == floating.Id));
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
        });
        return restored!;
    }

    private static LayoutRoot CreateLayout(IToolbox docked, IToolbox floating, double left, double top)
    {
        var dockedPane = new LayoutAnchorablePane { DockWidth = new GridLength(240) };
        dockedPane.Children.Add(new LayoutAnchorable { Title = docked.Title, ContentId = docked.Id, Content = docked });
        var rootPanel = new LayoutPanel(new LayoutDocumentPaneGroup(new LayoutDocumentPane()));
        rootPanel.Children.Add(new LayoutAnchorablePaneGroup(dockedPane));

        var floatingPane = new LayoutAnchorablePane { FloatingLeft = left, FloatingTop = top, FloatingWidth = 320, FloatingHeight = 240 };
        floatingPane.Children.Add(new LayoutAnchorable { Title = floating.Title, ContentId = floating.Id, Content = floating });
        var root = new LayoutRoot { RootPanel = rootPanel };
        root.FloatingWindows.Add(new LayoutAnchorableFloatingWindow { RootPanel = new LayoutAnchorablePaneGroup(floatingPane) });
        return root;
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw failure;
    }

    private sealed class TestToolbox : CadToolboxViewModelBase
    {
        public TestToolbox(IToolboxLayoutSettingsStore store, string id) : base(store, id, DockZone.LeftTop, true) => Title = id;
    }

    private sealed class InMemoryStore : IToolboxLayoutSettingsStore
    {
        private Dictionary<string, CadToolboxState> _states = new(StringComparer.Ordinal);
        public CadToolboxState? Load(string contentId) => _states.TryGetValue(contentId, out var state) ? state.Clone() : null;
        public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> toolboxes) =>
            _states = toolboxes.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
    }
}
