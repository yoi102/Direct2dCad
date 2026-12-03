using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using Direct2dCad.wpf.Views.Toolboxes.EntityProperty;
using MahApps.Metro.Controls;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A locked entity (or a selection with one) makes the property panel read-only. The panel disabled itself as a
/// whole, its Locked checkbox included, so the panel could not unlock what it showed as locked. The checkbox follows
/// only whether the lock may change; everything else stays read-only.
/// </summary>
public sealed class EntityLockCheckboxBindingTests
{
    public static TheoryData<string, bool> Views()
    {
        var data = new TheoryData<string, bool>();
        foreach (var view in new[]
                 {
                     "Arc", "BlockReference", "Circle", "CommonEntity", "Ellipse", "Image", "Line", "Polyline",
                     "Rectangle", "Spline", "Text", "MultiEntity", "OleObject"
                 })
        {
            data.Add(view, true);
            data.Add(view, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void OnlyTheLockCheckboxOfAReadOnlyPanelIsEnabledWhenTheLockMayChange(string view, bool canChangeLock)
    {
        RunSta(() =>
        {
            UserControl control = view switch
            {
                "Arc" => new ArcPropertyView(),
                "BlockReference" => new BlockReferencePropertyView(),
                "Circle" => new CirclePropertyView(),
                "CommonEntity" => new CommonEntityPropertyView(),
                "Ellipse" => new EllipsePropertyView(),
                "Image" => new ImagePropertyView(),
                "Line" => new LinePropertyView(),
                "Polyline" => new PolylinePropertyView(),
                "Rectangle" => new RectanglePropertyView(),
                "Spline" => new SplinePropertyView(),
                "Text" => new TextPropertyView(),
                // WPF has no OLE view of its own: the toolbox template for the OLE model names the one it uses. The
                // Avalonia OLE form is generated from that view (AvaloniaParityReviewTests checks its lock).
                "OleObject" => OleObjectView(),
                _ => new MultiEntityPropertyView()
            };
            control.DataContext = new LockedModel(canChangeLock);
            // A templated MahApps colour picker views the static recent-colour palette on this thread's dispatcher;
            // DrawingAppearanceBindingTests then changes that palette from its own thread and fails. The pickers'
            // enabled state needs no template.
            foreach (var picker in LogicalDescendants(control).OfType<ColorPicker>())
                picker.Template = null;
            Layout(control);
            // Collapsed expanders build no content; open them all so every editor is in the tree.
            for (var round = 0; round < 4; round++)
            {
                var closed = VisualDescendants(control).OfType<Expander>().Where(expander => !expander.IsExpanded).ToArray();
                if (closed.Length == 0)
                    break;
                foreach (var expander in closed)
                    expander.IsExpanded = true;
                Layout(control);
            }

            var lockId = view == "MultiEntity" ? "MultiEntityLockedCheckBox" : "EntityLockedCheckBox";
            var editors = VisualDescendants(control).OfType<Control>().Where(IsEditor).ToArray();
            var lockBox = Assert.Single(editors, editor => AutomationProperties.GetAutomationId(editor) == lockId);
            // IsVisible needs a window; the SupportsEntityLock binding sets Visibility.
            Assert.True(lockBox.Visibility == Visibility.Visible, $"{view}: the Locked checkbox is not shown.");
            Assert.Equal(canChangeLock, lockBox.IsEnabled);
            var enabled = editors.Where(editor => editor != lockBox && editor.IsEnabled)
                .Select(editor => $"{editor.GetType().Name} {AutomationProperties.GetName(editor)}")
                .ToArray();
            Assert.True(enabled.Length == 0, $"{view}: editable while read-only: {string.Join(", ", enabled)}");
            Assert.True(editors.Length > 4, $"{view}: only {editors.Length} editors were found.");
        });
    }

    // The toolbox itself needs the application resources, so its template for the OLE model is read from its source.
    private static UserControl OleObjectView()
    {
        var toolbox = System.Xml.Linq.XElement.Load(Path.Combine(RepositoryRoot(), "Direct2dCad.wpf", "Views", "Toolboxes", "EntityPropertiesToolboxView.xaml"));
        var view = toolbox.Descendants().Single(e => e.Name.LocalName == "DataTemplate" &&
            ((string?)e.Attribute("DataType"))?.EndsWith(":" + nameof(OleObjectPropertyViewModel) + "}", StringComparison.Ordinal) == true).Elements().Single();
        var type = typeof(ImagePropertyView).Assembly.GetType(typeof(ImagePropertyView).Namespace + "." + view.Name.LocalName, throwOnError: true)!;
        return Assert.IsAssignableFrom<UserControl>(Activator.CreateInstance(type));
    }

    private static string RepositoryRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("DIRECT2DCAD_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) && File.Exists(Path.Combine(configuredRoot, "Direct2dCad.slnx")))
            return Path.GetFullPath(configuredRoot);
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Direct2dCad.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Direct2dCad checkout.");
    }

    // What a user edits with. Template parts belong to their control; read-only text only shows a value.
    private static bool IsEditor(Control control) =>
        control.TemplatedParent is null &&
        control is TextBoxBase { IsReadOnly: false } or NumericUpDown or ComboBox or ButtonBase or ColorPicker or DataGrid or Slider;

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(420, 4000));
        element.Arrange(new Rect(0, 0, 420, 4000));
        element.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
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

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "WPF lock checkbox test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // A locked entity, or a selection with one: nothing is editable but the lock. The multi-selection view reads
    // CanChangeLock, the single-entity views CanChangeEntityLock.
    private sealed class LockedModel(bool canChangeLock) : IEntitySettingsPropertySectionViewModel
    {
        public int ZIndex { get; set; }
        public bool IsVisible { get; set; } = true;
        public bool IsEditable => false;
        public bool SupportsEntityLock => true;
        public bool CanChangeEntityLock => canChangeLock;
        public bool CanChangeLock => canChangeLock;
        public bool IsLocked { get; set; } = true;
    }
}
