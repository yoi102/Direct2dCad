using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Core;
using AvalonDock.Core.Serialization;
using AvalonDock.Layout;
using AvalonDock.Serializer.Json;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.wpf.Services.Application;

public sealed class ToolboxLayoutPersistenceService
{
    private readonly IToolboxLayoutSettingsStore _toolboxSettingsStore;
    private readonly string _layoutFilePath;
    private readonly Func<IReadOnlyList<CadScreenWorkArea>>? _screens;
    private readonly Func<IReadOnlyList<DesktopWorkAreas.MonitorWorkArea>>? _monitors;

    public ToolboxLayoutPersistenceService(IToolboxLayoutSettingsStore toolboxSettingsStore)
        : this(
            toolboxSettingsStore,
            ApplicationSettingsPathResolver.Resolve("toolbox-layout.json"))
    {
    }

    internal ToolboxLayoutPersistenceService(
        IToolboxLayoutSettingsStore toolboxSettingsStore,
        string layoutFilePath,
        Func<IReadOnlyList<CadScreenWorkArea>>? screens = null)
    {
        _toolboxSettingsStore = toolboxSettingsStore ??
                                throw new ArgumentNullException(nameof(toolboxSettingsStore));
        ArgumentException.ThrowIfNullOrWhiteSpace(layoutFilePath);
        _layoutFilePath = layoutFilePath;
        _screens = screens;
        _monitors = screens is null ? DesktopWorkAreas.GetMonitors : null;
    }

    public void Save(ToggleDockingManager dockingManager, IEnumerable<IDockable> anchorables)
    {
        ArgumentNullException.ThrowIfNull(dockingManager);
        ArgumentNullException.ThrowIfNull(anchorables);

        try
        {
            var toolboxes = CollectToolboxes(anchorables).Values.ToArray();
            SynchronizeToolboxZones(dockingManager);
            foreach (var toolbox in toolboxes)
                toolbox.IsOpenByDefault = toolbox.IsOpen;

            _toolboxSettingsStore.Save(toolboxes.Select(toolbox =>
                new KeyValuePair<string, CadToolboxState>(
                    toolbox.Id!,
                    new CadToolboxState
                    {
                        Zone = toolbox.Zone.ToString(),
                        IsOpen = toolbox.IsOpen
                    })));

            SaveDockLayout(dockingManager);
        }
        catch (Exception ex) when (IsPersistenceException(ex))
        {
            Trace.TraceWarning($"Failed to save toolbox settings: {ex}");
        }
    }

    public bool Restore(ToggleDockingManager dockingManager, IEnumerable<IDockable> anchorables)
    {
        ArgumentNullException.ThrowIfNull(dockingManager);
        ArgumentNullException.ThrowIfNull(anchorables);

        if (!File.Exists(_layoutFilePath))
            return false;

        try
        {
            var toolboxes = CollectToolboxes(anchorables);
            var startupDocuments = CaptureStartupDocuments(dockingManager);
            var startupToolboxes = dockingManager.Layout.Descendents()
                .OfType<LayoutAnchorable>()
                .Where(item => item.Content is IToolbox)
                .ToArray();
            using var stream = new FileStream(
                _layoutFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            var serializer = new JsonLayoutSerializer(dockingManager);
            serializer.LayoutSerializationCallback += (_, args) =>
                RestoreLayoutContent(args, toolboxes, startupDocuments);
            serializer.Deserialize(stream);
            var monitors = _monitors?.Invoke();
            var screens = monitors is not null ? DesktopWorkAreas.ToUniformDipAreas(monitors) : _screens!();
            KeepFloatingWindowsOnScreen(dockingManager, screens, monitors);

            EnsureStartupDocuments(dockingManager, startupDocuments.Values);
            EnsureNewToolboxes(dockingManager, startupToolboxes);

            SynchronizeToolboxZones(dockingManager);
            return true;
        }
        catch (Exception ex) when (IsPersistenceException(ex))
        {
            Trace.TraceWarning($"Failed to restore toolbox layout: {ex}");
            return false;
        }
    }

    private void SaveDockLayout(ToggleDockingManager dockingManager)
    {
        var directory = Path.GetDirectoryName(_layoutFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temporaryFilePath = $"{_layoutFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                       temporaryFilePath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                new JsonLayoutSerializer(dockingManager).Serialize(stream);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryFilePath, _layoutFilePath, overwrite: true);
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryFilePath);
        }
    }

    // AvalonDock only checks a restored floating window against the bounding box of all monitors,
    // so a window saved on a monitor that is gone (or in a gap between monitors) can stay out of reach.
    // The model positions are corrected for windows created later; windows that AvalonDock already
    // created while applying the layout are moved directly.
    private static void KeepFloatingWindowsOnScreen(
        DockingManager dockingManager,
        IReadOnlyList<CadScreenWorkArea> screens,
        IReadOnlyList<DesktopWorkAreas.MonitorWorkArea>? monitors)
    {
        if (screens.Count == 0)
            return;

        var layout = dockingManager.Layout;
        foreach (var element in layout.Descendents()
                     .Concat(layout.FloatingWindows.SelectMany(window => window.Descendents()))
                     .Distinct())
        {
            // AvalonDock's shared floating-bounds interface is internal; its public implementers are these.
            switch (element)
            {
                case LayoutContent content:
                    Place(content.FloatingLeft, content.FloatingTop, content.FloatingWidth, content.FloatingHeight, placed =>
                        (content.FloatingLeft, content.FloatingTop, content.FloatingWidth, content.FloatingHeight) = placed);
                    break;
                case LayoutAnchorablePane pane:
                    Place(pane.FloatingLeft, pane.FloatingTop, pane.FloatingWidth, pane.FloatingHeight, placed =>
                        (pane.FloatingLeft, pane.FloatingTop, pane.FloatingWidth, pane.FloatingHeight) = placed);
                    break;
                case LayoutAnchorablePaneGroup group:
                    Place(group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight, placed =>
                        (group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight) = placed);
                    break;
                case LayoutDocumentPane pane:
                    Place(pane.FloatingLeft, pane.FloatingTop, pane.FloatingWidth, pane.FloatingHeight, placed =>
                        (pane.FloatingLeft, pane.FloatingTop, pane.FloatingWidth, pane.FloatingHeight) = placed);
                    break;
                case LayoutDocumentPaneGroup group:
                    Place(group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight, placed =>
                        (group.FloatingLeft, group.FloatingTop, group.FloatingWidth, group.FloatingHeight) = placed);
                    break;
            }
        }

        void Place(double left, double top, double width, double height, Action<(double, double, double, double)> apply)
        {
            var saved = new CadWindowBounds(left, top, width, height);
            var placed = CadFloatingWindowPlacement.EnsureReachable(saved, screens);
            if (placed != saved)
                apply((placed.X, placed.Y, placed.Width, placed.Height));
        }

        foreach (var window in dockingManager.FloatingWindows)
        {
            var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
            var height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
            var current = new CadWindowBounds(window.Left, window.Top, width, height);
            var windowScreens = monitors is { Count: > 0 }
                ? DesktopWorkAreas.ToDipAreasForScale(monitors, VisualTreeHelper.GetDpi(window).DpiScaleX)
                : screens;
            var placed = CadFloatingWindowPlacement.EnsureReachable(current, windowScreens);
            if (placed == current)
                continue;

            window.Left = placed.X;
            window.Top = placed.Y;
            if (placed.Width < current.Width) window.Width = placed.Width;
            if (placed.Height < current.Height) window.Height = placed.Height;
        }
    }

    private static void EnsureNewToolboxes(
        ToggleDockingManager manager, IEnumerable<LayoutAnchorable> startupToolboxes)
    {
        var restoredIds = manager.Layout.Descendents().OfType<LayoutAnchorable>()
            .Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
        foreach (var item in startupToolboxes)
        {
            if (restoredIds.Contains(item.ContentId) || item.Content is not IToolbox toolbox)
                continue;

            // Reuse the startup anchor so its MVVM bindings survive an upgrade.
            // Only add missing panels; retain existing positions, sizes and visibility.
            var side = toolbox.Zone.ToString().StartsWith("Right", StringComparison.Ordinal)
                ? AnchorableShowStrategy.Right
                : toolbox.Zone.ToString().StartsWith("Left", StringComparison.Ordinal)
                    ? AnchorableShowStrategy.Left : AnchorableShowStrategy.Bottom;
            item.Parent?.RemoveChild(item);
            item.AddToLayout(manager, side);
            if (!toolbox.IsOpenByDefault) item.Hide();
        }
    }

    private static void RestoreLayoutContent(
        LayoutSerializationCallbackEventArgs args,
        IReadOnlyDictionary<string, IToolbox> toolboxes,
        IReadOnlyDictionary<string, StartupDocument> startupDocuments)
    {
        if (args.Model is ISerializableLayoutAnchorable)
        {
            var contentId = args.Model.ContentId?.Trim();
            if (!string.IsNullOrWhiteSpace(contentId) &&
                toolboxes.TryGetValue(contentId, out var toolbox))
            {
                args.Content = toolbox;
            }
            else
            {
                args.Cancel = true;
            }

            return;
        }

        if (args.Model is ISerializableLayoutDocument document)
        {
            var contentId = document.ContentId?.Trim();
            if (!string.IsNullOrWhiteSpace(contentId) &&
                startupDocuments.TryGetValue(contentId, out var content))
            {
                args.Content = content.Content;
            }
            else
            {
                // Stored editor tabs are restored by document services, not by
                // the toolbox layout.
                args.Cancel = true;
            }
        }
    }

    private static IReadOnlyDictionary<string, StartupDocument> CaptureStartupDocuments(
        ToggleDockingManager dockingManager)
    {
        return dockingManager.Layout
            .Descendents()
            .OfType<LayoutDocument>()
            .Where(document =>
                !string.IsNullOrWhiteSpace(document.ContentId) &&
                document.Content is not null)
            .GroupBy(document => document.ContentId.Trim(), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => new StartupDocument(
                    group.Key,
                    group.First().Title,
                    group.First().ToolTip,
                    group.First().Content!),
                StringComparer.Ordinal);
    }

    private static void EnsureStartupDocuments(
        ToggleDockingManager dockingManager,
        IEnumerable<StartupDocument> startupDocuments)
    {
        var documentPane = dockingManager.Layout
            .Descendents()
            .OfType<LayoutDocumentPane>()
            .FirstOrDefault();
        if (documentPane is null)
            return;

        foreach (var startupDocument in startupDocuments)
        {
            var exists = dockingManager.Layout
                .Descendents()
                .OfType<LayoutDocument>()
                .Any(document => string.Equals(
                    document.ContentId,
                    startupDocument.ContentId,
                    StringComparison.Ordinal));
            if (exists)
                continue;

            documentPane.Children.Add(new LayoutDocument
            {
                ContentId = startupDocument.ContentId,
                Title = startupDocument.Title,
                ToolTip = startupDocument.ToolTip,
                Content = startupDocument.Content
            });
        }
    }

    private sealed record StartupDocument(
        string ContentId,
        string? Title,
        object? ToolTip,
        object Content);

    private static Dictionary<string, IToolbox> CollectToolboxes(
        IEnumerable<IDockable> anchorables)
    {
        var toolboxes = new Dictionary<string, IToolbox>(StringComparer.Ordinal);
        foreach (var toolbox in anchorables.OfType<IToolbox>())
        {
            var contentId = toolbox.Id?.Trim();
            if (!string.IsNullOrWhiteSpace(contentId))
                toolboxes[contentId] = toolbox;
        }

        return toolboxes;
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Failed to delete temporary toolbox layout file: {ex}");
        }
    }

    private static bool IsPersistenceException(Exception exception) =>
        exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            InvalidOperationException or
            NotSupportedException or
            System.Security.SecurityException or
            JsonException;

    private static void SynchronizeToolboxZones(DependencyObject root)
    {
        foreach (var buttonBar in FindVisualChildren<ToggleDockButtonBar>(root))
        {
            foreach (var button in buttonBar.Items.OfType<ToggleDockButton>())
            {
                if (button.Anchorable?.Content is IToolbox toolbox)
                    toolbox.Zone = button.Zone;
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
                yield return match;

            foreach (var descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }
}
