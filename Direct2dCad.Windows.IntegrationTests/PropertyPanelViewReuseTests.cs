using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using Direct2dCad.wpf.Views.Toolboxes;
using Direct2dCad.wpf.Views.Toolboxes.EntityProperty;
using MahApps.Metro.Controls;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The properties toolbox keeps one mounted view per panel kind and gives it the panel of the entity selected
/// now, instead of building a new view on every click. A view that changes its data context can write to the
/// panel it leaves or the one it gets (a selector clearing its selection, an editor clamping its value): the
/// selection must show the new entity and must not edit either one.
/// </summary>
[Collection(WpfBindingDiagnosticsCollection.Name)]
[Trait("Category", "WindowsIntegration")]
public sealed class PropertyPanelViewReuseTests
{
    [Fact]
    public void SelectingAnotherEntityOfTheSameKindReusesTheViewAndEditsNeitherEntity()
    {
        Run((context, view, host) =>
        {
            var document = context.Document.CadEditor.Document;
            var walls = document.CreateLayer("Walls", CadColor.Blue, CadLineWeight.Default);
            var fill = document.CreateSolidFillStyle("Solid red", CadColor.Red);
            var first = document.AddCircle(new(10, 10), 4, fillStyleId: fill, name: "First");
            var second = document.AddCircle(new(60, 30), 9, layerId: walls, name: "Second");
            context.Document.CadEditor.SetEntityStrokeStyle(second.Id, CadStrokeStyle.Default with
            {
                DashStyle = CadStrokeDashStyle.Dash,
                LineJoin = CadStrokeLineJoin.Round
            });
            var rectangle = document.AddRectangle(CadRectD.FromXYWH(100, 0, 30, 20), name: "Frame");
            var before = Snapshot(context, first, second, rectangle);

            Select(context, first.Id);
            var circleView = Assert.IsType<CirclePropertyView>(Assert.Single(Shown(host)));
            AssertShows(circleView, context.Properties.Entity!);
            Assert.Equal(before, Snapshot(context, first, second, rectangle));

            Select(context, second.Id);
            Assert.Same(circleView, Assert.Single(Shown(host)));
            var secondPanel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
            Assert.Equal(second.Id, secondPanel.EntityId);
            AssertShows(circleView, secondPanel);
            Assert.Equal(walls, secondPanel.SelectedLayerOption?.LayerId);
            Assert.Equal(CadStrokeDashStyle.Dash, secondPanel.SelectedDashStyleOption?.Value);
            Assert.Equal(before, Snapshot(context, first, second, rectangle));

            Select(context, rectangle.Id);
            var rectangleView = Assert.IsType<RectanglePropertyView>(Assert.Single(Shown(host)));
            AssertShows(rectangleView, context.Properties.Entity!);
            Assert.Equal(2, host.Children.Count);
            Assert.Equal(before, Snapshot(context, first, second, rectangle));

            Select(context, first.Id);
            Assert.Same(circleView, Assert.Single(Shown(host)));
            var firstPanel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
            AssertShows(circleView, firstPanel);
            Assert.Equal(LayerId.Default, firstPanel.SelectedLayerOption?.LayerId);
            Assert.Equal(CadStrokeDashStyle.Solid, firstPanel.SelectedDashStyleOption?.Value);
            Assert.Equal(2, host.Children.Count);
            Assert.Equal(before, Snapshot(context, first, second, rectangle));
        });
    }

    [Fact]
    public void EveryPanelKindTakesTurnsInItsOneViewWithoutEditingAnything()
    {
        Run((context, view, host) =>
        {
            var document = context.Document.CadEditor.Document;
            var walls = document.CreateLayer("Walls", CadColor.Blue, CadLineWeight.Default);
            var fill = document.CreateSolidFillStyle("Solid red", CadColor.Red);
            var symbol = document.CreateBlockDefinition("Symbol", default);
            document.MoveEntityToBlock(document.AddLine(new(-2, 0), new(2, 0)).Id, symbol);
            var other = document.CreateBlockDefinition("Other", default);
            document.MoveEntityToBlock(document.AddCircle(new(0, 0), 2).Id, other);
            // Two of every kind with a panel of its own, differing in what the panel shows. The elliptical arcs
            // get the common panel.
            CadEntity[][] pairs =
            [
                [document.AddLine(new(0, 0), new(10, 5), name: "A"), document.AddLine(new(3, 80), new(40, 60), walls, name: "B")],
                [document.AddCircle(new(10, 10), 4, fillStyleId: fill), document.AddCircle(new(60, 30), 9, walls)],
                [document.AddArc(new(0, 0), 5, 0.2, 1.1), document.AddArc(new(30, 0), 12, 1.0, 2.5, walls)],
                [document.AddEllipse(new(0, 0), 5, 3, fillStyleId: fill), document.AddEllipse(new(40, 40), 15, 6, walls)],
                [
                    document.AddRectangle(CadRectD.FromXYWH(100, 0, 30, 20)),
                    document.AddRectangle(CadRectD.FromXYWH(0, 100, 55, 35), 4, 4, walls, fillStyleId: fill)
                ],
                [
                    document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]),
                    document.AddPolyline([new(0, 0), new(20, 0), new(20, 20), new(0, 20), new(-5, 8)], true, walls, fillStyleId: fill)
                ],
                [
                    document.AddSpline([new(0, 0), new(10, 8), new(20, 0)]),
                    document.AddSpline([new(0, 0), new(10, 8), new(20, 0), new(30, 12), new(40, 0)], layerId: walls)
                ],
                [document.AddText("First", new(0, 0), 3), document.AddText("Second\nline", new(50, 50), 7, 0.4, walls)],
                [document.AddBlockReference(symbol, new(5, 5)), document.AddBlockReference(other, new(70, 20), walls, rotationRadians: 0.5, scaleX: 2, scaleY: 2)],
                [document.AddEllipseArc(new(0, 0), 5, 3, 0.1, 1.2), document.AddEllipseArc(new(9, 9), 8, 2, 1.0, 2.0, walls)]
            ];
            foreach (var pair in pairs.Where(pair => pair[1] is not CadText and not CadBlockReference))
                context.Document.CadEditor.SetEntityStrokeStyle(pair[1].Id, CadStrokeStyle.Default with
                {
                    DashStyle = CadStrokeDashStyle.DashDot,
                    LineJoin = CadStrokeLineJoin.Round
                });
            var all = pairs.SelectMany(pair => pair).ToArray();
            var before = Snapshot(context, all);
            var views = new Dictionary<Type, FrameworkElement>();

            void Show(params CadEntity[] selection)
            {
                Select(context, selection.Select(entity => entity.Id).ToArray());
                var panel = context.Properties.Entity!;
                var shown = Assert.Single(Shown(host));
                if (views.TryGetValue(panel.GetType(), out var known))
                    Assert.Same(known, shown);
                else
                    views.Add(panel.GetType(), shown);
                AssertShows(shown, panel, minimumEditors: 1);
                Assert.True(before == Snapshot(context, all),
                    $"Selecting {string.Join(", ", selection.Select(entity => entity.GetType().Name))} edited the drawing.");
            }

            // Each view goes from one entity to the other of its kind, to another kind's, and back.
            foreach (var pair in pairs)
            {
                Show(pair[0]);
                Show(pair[1]);
            }
            foreach (var pair in pairs.Reverse())
                Show(pair[1]);
            foreach (var pair in pairs)
                Show(pair[0]);
            Show(pairs[0][0], pairs[1][0]);
            Show(pairs[0][1], pairs[1][1], pairs[4][1]);
            Show(pairs[1][0]);
            Show(all);
            Show(pairs[7][1]);

            Assert.Equal(pairs.Length + 1, views.Count);
            Assert.Equal(views.Count, views.Values.Distinct().Count());
            Assert.Equal(views.Count, host.Children.Count);
        });
    }

    [Fact]
    public void ClearingTheSelectionHidesTheViewAndLeavingTheDocumentUnbindsEveryView()
    {
        Run((context, view, host) =>
        {
            var document = context.Document.CadEditor.Document;
            var circle = document.AddCircle(new(10, 10), 4);
            var line = document.AddLine(new(0, 0), new(10, 5));

            Select(context, circle.Id);
            Select(context, line.Id);
            Assert.Equal(2, host.Children.Count);
            Assert.IsType<LinePropertyView>(Assert.Single(Shown(host)));

            Select(context);
            Assert.Null(context.Properties.Entity);
            Assert.Empty(Shown(host));

            // A hidden view that kept its panel kept the panel's document: a closed drawing stayed in memory
            // until an entity of the same kind was selected in another one.
            Select(context, circle.Id);
            context.Properties.Attach(null);
            Flush();
            Assert.Empty(Shown(host));
            Assert.All(host.Children.Cast<FrameworkElement>(), child => Assert.Null(child.DataContext));

            context.Properties.Attach(context.Document);
            Flush();
            var shown = Assert.IsType<CirclePropertyView>(Assert.Single(Shown(host)));
            AssertShows(shown, context.Properties.Entity!);
            Assert.Equal(2, host.Children.Count);
        });
    }

    private static void Select(Context context, params EntityId[] ids)
    {
        context.Document.SelectEntities(ids);
        Flush();
    }

    private static FrameworkElement[] Shown(Panel host) =>
        host.Children.Cast<FrameworkElement>().Where(child => child.Visibility == Visibility.Visible).ToArray();

    /// <summary>
    /// The view is bound to the panel and every selector and number editor in it shows the value its binding
    /// reads now: a selector left empty or an editor left on the previous entity's value fails here.
    /// </summary>
    private static void AssertShows(FrameworkElement view, object panel, int minimumEditors = 4)
    {
        Assert.Same(panel, view.DataContext);
        ExpandAll(view);
        var checkedEditors = 0;
        foreach (var element in VisualDescendants(view).OfType<FrameworkElement>())
        {
            var property = element switch
            {
                ComboBox => Selector.SelectedItemProperty,
                NumericUpDown => NumericUpDown.ValueProperty,
                _ => null
            };
            if (property is null || BindingOperations.GetBindingExpression(element, property) is not { } binding ||
                binding.ResolvedSource is not { } source || binding.ResolvedSourcePropertyName is not { } name)
                continue;

            var expected = source.GetType().GetProperty(name)!.GetValue(source);
            var actual = element.GetValue(property);
            if (expected is IConvertible and not string && actual is IConvertible and not string)
                Assert.True(Math.Abs(Convert.ToDouble(expected) - Convert.ToDouble(actual)) <= 1e-9,
                    $"{element.GetType().Name} bound to {name} shows {actual}, its panel has {expected}.");
            else
                Assert.True(Equals(expected, actual),
                    $"{element.GetType().Name} bound to {name} shows {actual ?? "nothing"}, its panel has {expected ?? "nothing"}.");
            checkedEditors++;
        }
        Assert.True(checkedEditors >= minimumEditors, $"Only {checkedEditors} bound editors were found in {view.GetType().Name}.");
    }

    private static State Snapshot(Context context, params CadEntity[] entities) => new(
        context.Document.CadEditor.DocumentChangeVersion,
        string.Join("|", entities.Select(entity =>
            $"{entity.Id.Value}:{entity.LayerId.Value}:{entity.Name}:{entity.ColorSource}:{entity.StrokeStyle}:" +
            $"{(entity as ICadFillStyledEntity)?.FillStyleId?.Value}:{(entity as ICadGraphicStyledEntity)?.GraphicStyleId?.Value}:" +
            $"{entity.Bounds}:{entity.IsVisible}:{entity.IsLocked}")),
        context.Document.CadEditor.Document.Styles.Count);

    // Every document command raises the change version, so an equal state means nothing was executed.
    private readonly record struct State(long ChangeVersion, string Entities, int StyleCount);

    private static void ExpandAll(FrameworkElement view)
    {
        for (var round = 0; round < 4; round++)
        {
            var closed = VisualDescendants(view).OfType<Expander>().Where(expander => !expander.IsExpanded).ToArray();
            if (closed.Length == 0)
                return;
            foreach (var expander in closed)
                expander.IsExpanded = true;
            Flush();
        }
    }

    private static void Flush() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in VisualDescendants(child))
                yield return descendant;
        }
    }

    // Runs in the suite's one Application (see WpfTestDispatcher). The toolbox view resolves three base styles
    // by key when it is built; plain placeholders stand in for them for this test only, so no theme's implicit
    // styles reach other tests.
    private static void Run(Action<Context, EntityPropertiesToolboxView, Panel> test) => WpfTestDispatcher.Run(() =>
    {
        var application = System.Windows.Application.Current!;
        var placeholders = new Dictionary<string, Type>
        {
            ["MaterialDesignScrollBarMinimal"] = typeof(ScrollBar),
            ["MaterialDesignOutlinedButton"] = typeof(Button),
            ["MaterialDesignFlatButton"] = typeof(Button)
        };
        var previous = placeholders.Keys.ToDictionary(key => key,
            key => application.Resources.Contains(key) ? application.Resources[key] : null);
        try
        {
            foreach (var (key, type) in placeholders)
                application.Resources[key] = new Style(type);

            using var context = new Context();
            context.Properties.Attach(context.Document);
            var view = new EntityPropertiesToolboxView { PropertyViewCreated = UseOwnRecentColors, DataContext = context.Properties };
            var window = new Window
            {
                Content = view, Width = 420, Height = 900, ShowActivated = false, ShowInTaskbar = false,
                WindowStyle = WindowStyle.None, Left = -10000, Top = -10000
            };
            window.Show();
            Flush();
            var host = Assert.IsAssignableFrom<Panel>(view.FindName("EntityPropertyHost"));
            test(context, view, host);
        }
        finally
        {
            foreach (var (key, style) in previous)
            {
                if (style is null) application.Resources.Remove(key);
                else application.Resources[key] = style;
            }
        }
    });

    // MahApps colour pickers add every colour they are given to one static "recent colours" list, and a templated
    // picker views that list on its own thread. Other tests of this assembly change the list from their threads, and
    // either side then fails with "CollectionView does not support changes from another thread". The pickers of
    // these tests keep a list of their own.
    private static void UseOwnRecentColors(FrameworkElement view)
    {
        foreach (var picker in LogicalDescendants(view).OfType<ColorPicker>())
            picker.RecentColorPaletteItemsSource = new System.Collections.ObjectModel.ObservableCollection<Color?>();
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalDescendants(child))
                yield return descendant;
        }
    }

    private sealed class Context : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly PlatformStub _platform = new();
        public CadDocumentViewModel Document { get; }
        public EntityPropertiesToolboxViewModel Properties { get; }

        public Context()
        {
            var services = new ServiceCollection();
            services.AddMessagePipe();
            services.AddSingleton<ICadRenderSessionFactory>(new Direct2DRenderSessionFactory(new CadRenderResourceBudget()));
            services.AddSingleton<IImageImportService>(_platform);
            services.AddSingleton<IClipboardTextService>(_platform);
            services.AddSingleton<IOleHostService>(_platform);
            services.AddSingleton<ISnackbarService>(_platform);
            _services = services.BuildServiceProvider();
            Document = ActivatorUtilities.CreateInstance<CadDocumentViewModel>(_services, new CadClipboardStore());
            Document.SetViewportSize(800, 600);
            Properties = new EntityPropertiesToolboxViewModel(_platform, _platform,
                _services.GetRequiredService<ISubscriber<CadDocumentInteractionStateChangedMessage>>(),
                _services.GetRequiredService<ISubscriber<CadBlockDefinitionSelectionChangedMessage>>(),
                _platform, _platform);
        }

        public void Dispose()
        {
            Properties.Dispose();
            Document.Dispose();
            _services.Dispose();
        }
    }

    private sealed class PlatformStub : IImageImportService, IClipboardTextService, IOleHostService, ISnackbarService,
        IToolboxIconProvider, IToolboxLayoutSettingsStore, ISystemFontCatalog
    {
        public IReadOnlyList<string> FontFamilies => ["Arial"];
        public CadToolboxState? Load(string contentId) => null;
        public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> toolboxes) { }
        public object Explorer => ""; public object Layers => ""; public object Blocks => ""; public object Terminal => "";
        public object Search => ""; public object Filter => ""; public object Git => ""; public object Problems => "";
        public object Assistant => ""; public object Messages => "";
        public CadImageImportData LoadFromFile(string filePath) => throw new NotSupportedException();
        CadImageImportData? IImageImportService.LoadFromClipboard() => null;
        public string CreatePngDataUrl(CadImageImportData image) => throw new NotSupportedException();
        string? IClipboardTextService.LoadFromClipboard() => null;
        CadOleImportData? IOleHostService.LoadFromClipboard() => null;
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request) => null;
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) { }
        public void EndEditSession(Guid sessionId, EntityId entityId) { }
        public void EndEditSessions(Guid sessionId) { }
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) { }
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
        public void ReleaseRenderSessions(Guid sessionId) { }
        public void Enqueue(object content, TimeSpan? durationOverride = null, bool promote = false, bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
        public void EnqueueInAll(object content, TimeSpan? durationOverride = null, bool promote = false, bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
        public void Enqueue(object identifier, object content, TimeSpan? durationOverride = null, bool promote = false, bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
    }
}
