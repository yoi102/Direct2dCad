using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Right-clicking a layer opens the same menu in both hosts. Avalonia's Layers list had one (set as current, add,
/// delete, visible, locked, frozen, move up and down, refresh); WPF's had none, so those actions were only on the
/// toolbar buttons and the row's own toggles.
/// </summary>
[Collection(WpfBindingDiagnosticsCollection.Name)]
[Trait("Category", "WindowsIntegration")]
public sealed partial class LayerContextMenuParityTests
{
    [Fact]
    public void WpfLayerRowsOfferTheMenuAvaloniaLayerRowsOffer()
    {
        var root = RepositoryRoot();
        var avalonia = File.ReadAllText(Path.Combine(root, "Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "LayersView.axaml.cs"));
        var avaloniaKeys = MenuKey().Matches(avalonia).Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(
            ["SetAsCurrentLayer", "AddLayer", "DeleteLayer", "Visible", "Locked", "Frozen", "MoveUp", "MoveDown", "Refresh"],
            avaloniaKeys);

        var view = XElement.Load(Path.Combine(root, "Direct2dCad.wpf", "Views", "Toolboxes", "LayersToolboxView.xaml"));
        var rowStyle = view.Descendants().Single(e => e.Name.LocalName == "ListBox.ItemContainerStyle");
        var menu = Assert.Single(rowStyle.Descendants(), e => e.Name.LocalName == "ContextMenu");
        var items = menu.Elements().Where(e => e.Name.LocalName == "MenuItem").ToList();

        // The same entries in the same order, each bound to the command or flag Avalonia's entry uses.
        Assert.Equal(avaloniaKeys, items.Select(item => HeaderKey().Match((string?)item.Attribute("Header") ?? "").Groups[1].Value));
        string?[] expected =
        [
            "SetAsCurrentCommand", "Tag.AddLayerCommand", "Tag.DeleteSelectedLayerCommand", "IsVisible", "IsLocked", "IsFrozen",
            "Tag.MoveSelectedLayerUpCommand", "Tag.MoveSelectedLayerDownCommand", "Tag.RefreshCommand"
        ];
        Assert.Equal(expected, items.Select(item => BindingPath().Match(
            (string?)item.Attribute("Command") ?? (string?)item.Attribute("IsChecked") ?? "").Groups[1].Value));
        Assert.All(items.Where(item => item.Attribute("IsChecked") is not null),
            item => Assert.Equal("True", (string?)item.Attribute("IsCheckable")));
    }

    [Fact]
    public void TheWpfLayerMenuActsOnItsRowAndOnTheToolbox()
    {
        // Opened on each row of the real view: the layer's own entries bind to that layer, the list
        // entries to the toolbox, and "Set as current" is off on the current layer, as in Avalonia.
        // Runs in the suite's one Application (WpfTestDispatcher): a test that made its own left the process unable to
        // create the Application every later WPF test needs. The view resolves four base styles by key when it is
        // built; plain placeholders stand in for them for this test only (as StatusBarLayoutTests does), so no theme's
        // implicit styles reach other tests.
        WpfTestDispatcher.Run(() =>
        {
            var application = System.Windows.Application.Current!;
            var placeholders = new Dictionary<string, Type>
            {
                ["MaterialDesignFlatButton"] = typeof(Button),
                ["MaterialDesignActionSecondaryToggleButton"] = typeof(System.Windows.Controls.Primitives.ToggleButton),
                ["MaterialDesignNavigationListBox"] = typeof(ListBox),
                ["MaterialDesignNavigationListBoxItem"] = typeof(ListBoxItem)
            };
            var previous = placeholders.Keys.ToDictionary(key => key, key => application.Resources.Contains(key) ? application.Resources[key] : null);
            try
            {
                foreach (var (key, type) in placeholders)
                    application.Resources[key] = new Style(type);

                var toolbox = new FakeToolbox();
                var view = new Direct2dCad.wpf.Views.Toolboxes.LayersToolboxView { DataContext = toolbox };
                var window = new Window
                {
                    Content = view, Width = 300, Height = 400, ShowActivated = false, ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None, Left = -10000, Top = -10000
                };
                window.Show();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var list = FindList(view)!;
                for (var index = 0; index < toolbox.Layers.Count; index++)
                {
                    var layer = toolbox.Layers[index];
                    var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
                    toolbox.SelectedLayer = layer;
                    var menu = Assert.IsType<ContextMenu>(container.ContextMenu);
                    menu.PlacementTarget = container;
                    menu.IsOpen = true;
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    MenuItem Item(string id) => menu.Items.OfType<MenuItem>().Single(item =>
                        (string)item.GetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty) == id);

                    Assert.Equal(!layer.IsCurrentDrawingLayer, Item("SetAsCurrentLayerMenuItem").IsEnabled);
                    Assert.Equal(layer.IsLocked, Item("LayerLockedMenuItem").IsChecked);
                    Assert.Equal(layer.IsVisible, Item("LayerVisibleMenuItem").IsChecked);
                    toolbox.Calls.Clear();
                    foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Command is not null && item.IsEnabled))
                        item.Command.Execute(item.CommandParameter);
                    Assert.Equal(["add", "delete", "up", "down", "refresh"], toolbox.Calls);
                    Assert.Equal(layer.IsCurrentDrawingLayer ? 0 : 1, layer.SetCurrentCalls);
                    var wasLocked = layer.IsLocked;
                    Item("LayerLockedMenuItem").IsChecked = !wasLocked;
                    Assert.Equal(!wasLocked, layer.IsLocked);
                    menu.IsOpen = false;
                }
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
    }

    public sealed class FakeLayer
    {
        public string Name { get; set; } = "Layer";
        public bool IsVisible { get; set; } = true;
        public bool IsLocked { get; set; }
        public bool IsFrozen { get; set; }
        public bool IsCurrentDrawingLayer { get; init; }
        public int SetCurrentCalls { get; private set; }
        public ICommand SetAsCurrentCommand => new RelayCommand(() => SetCurrentCalls++);
    }

    public sealed class FakeToolbox
    {
        public bool HasDocument => true;
        public ObservableCollection<FakeLayer> Layers { get; } =
            [new FakeLayer { Name = "Walls" }, new FakeLayer { Name = "Doors", IsCurrentDrawingLayer = true, IsLocked = true }];
        public FakeLayer? SelectedLayer { get; set; }
        public List<string> Calls { get; } = [];
        public ICommand AddLayerCommand => new RelayCommand(() => Calls.Add("add"));
        public ICommand DeleteSelectedLayerCommand => new RelayCommand(() => Calls.Add("delete"));
        public ICommand MoveSelectedLayerUpCommand => new RelayCommand(() => Calls.Add("up"));
        public ICommand MoveSelectedLayerDownCommand => new RelayCommand(() => Calls.Add("down"));
        public ICommand RefreshCommand => new RelayCommand(() => Calls.Add("refresh"));
    }

    private static ListBox? FindList(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is ListBox list) return list;
            if (FindList(child) is { } found) return found;
        }
        return null;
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

    // Avalonia's entries: CadListContextMenu.Item(menu, "Key") and the toggles' State("Key", ...).
    [GeneratedRegex("""(?:CadListContextMenu\.Item\(menu, |State\()"(\w+)"(?=[,)])""")]
    private static partial Regex MenuKey();

    [GeneratedRegex(@"LangKeys\.(\w+)")]
    private static partial Regex HeaderKey();

    [GeneratedRegex(@"\{Binding ([\w.]+)")]
    private static partial Regex BindingPath();
}
