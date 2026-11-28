using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Xml.Linq;
using Direct2dCad.wpf.Views.Dialogs;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Every Button or ToggleButton whose content is not text must expose an accessible name,
/// otherwise a screen reader announces only "button". Views and their item templates are
/// instantiated inside the real application theme so style-provided names are included.
/// </summary>
[Collection(WpfBindingDiagnosticsCollection.Name)]
public sealed class AccessibilityNameReviewTests
{
    [Fact]
    public void EveryIconOnlyButtonInTheWpfViewsHasAnAccessibleName()
    {
        WpfTestDispatcher.Run(() =>
        {
            var application = System.Windows.Application.Current!;
            var theme = new ResourceDictionary();
            application.Resources.MergedDictionaries.Add(theme);
            try
            {
                LoadApplicationTheme(theme);
                var missing = new List<string>();
                var checkedButtons = 0;
                foreach (var (name, create) in Views())
                {
                    FrameworkElement view;
                    try { view = create(); }
                    catch (Exception exception) { throw new InvalidOperationException($"{name} could not be created.", exception); }
                    try
                    {
                        foreach (var button in Buttons(view).Distinct())
                        {
                            checkedButtons++;
                            if (!HasAccessibleName(button))
                                missing.Add($"{name}: {button.GetType().Name} {AutomationProperties.GetAutomationId(button)} {Describe(button.Content)}");
                        }
                    }
                    finally { (view as Window)?.Close(); }
                }
                Assert.True(checkedButtons > 100, $"Only {checkedButtons} buttons were found; the view walk is incomplete.");
                Assert.True(missing.Count == 0, $"{missing.Count} of {checkedButtons} buttons have no accessible name:{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
            }
            finally { application.Resources.MergedDictionaries.Remove(theme); }
        });
    }

    [Fact]
    public void MainWindowTitleBarIconButtonsDeclareAnAccessibleName()
    {
        // The main window needs the whole host composition, so its source is checked instead.
        var root = XDocument.Parse(ReadEmbedded("Direct2dCad.wpf.MainWindow.xaml")).Root!;
        var buttons = root.Descendants().Where(element => element.Name.LocalName is "Button" or "ToggleButton").ToArray();
        Assert.NotEmpty(buttons);
        var unnamed = buttons.Where(button => button.Attribute("Content")?.Value is not { } content || content.StartsWith('{'))
            .Where(button => !button.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            .Where(button => button.Attribute(XName.Get("AutomationProperties.Name")) is null)
            .Select(button => button.ToString().Split('\n')[0]).ToArray();
        Assert.True(unnamed.Length == 0, string.Join(Environment.NewLine, unnamed));
    }

    private static IEnumerable<(string Name, Func<FrameworkElement> Create)> Views()
    {
        var assembly = typeof(MessageDialog).Assembly;
        foreach (var type in assembly.GetTypes().Where(type => type is { IsAbstract: false, IsGenericTypeDefinition: false }
                     && type.Namespace?.StartsWith("Direct2dCad.wpf.Views", StringComparison.Ordinal) == true
                     && (typeof(UserControl).IsAssignableFrom(type) || typeof(Window).IsAssignableFrom(type))).OrderBy(type => type.FullName))
        {
            if (type.GetConstructor(BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes) is { } constructor)
                yield return (type.Name, () => (FrameworkElement)constructor.Invoke(null));
        }
        yield return (nameof(MessageDialog), () => new MessageDialog("Header", "Message", MessageDialogButton.OKCancel));
        yield return (nameof(FileConflictDialog), () => new FileConflictDialog(@"C:\drawing.dxf"));
        yield return (nameof(UnsavedDocumentDialog), () => new UnsavedDocumentDialog("Drawing"));
        yield return (nameof(UnsavedDocumentsDialog), () => new UnsavedDocumentsDialog([]));
    }

    private static bool HasAccessibleName(ButtonBase button)
    {
        if (BindingOperations.IsDataBound(button, AutomationProperties.NameProperty)) return true;
        var name = UIElementAutomationPeer.CreatePeerForElement(button)?.GetName();
        return !string.IsNullOrWhiteSpace(name) || HasText(button.Content);
    }

    private static bool HasText(object? content) => content switch
    {
        string text => !string.IsNullOrWhiteSpace(text),
        TextBlock text => !string.IsNullOrWhiteSpace(text.Text) || BindingOperations.IsDataBound(text, TextBlock.TextProperty),
        AccessText text => !string.IsNullOrWhiteSpace(text.Text),
        DependencyObject element => LogicalTreeHelper.GetChildren(element).OfType<object>().Any(HasText),
        _ => false
    };

    private static string Describe(object? content) => content switch
    {
        null => "(no content)",
        FrameworkElement element => element.GetType().Name + (element.ToolTip is { } tip ? $" tip={tip}" : ""),
        _ => content.GetType().Name
    };

    /// <summary>Buttons in the logical tree plus those in item, content and resource templates.</summary>
    private static IEnumerable<ButtonBase> Buttons(DependencyObject root)
    {
        var pending = new Stack<object>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current)) continue;
            if (current is ButtonBase button and (Button or ToggleButton) && button is not CheckBox && button is not RadioButton)
                yield return button;
            if (current is not DependencyObject element) continue;
            foreach (var template in Templates(element))
                if (Load(template) is { } loaded) pending.Push(loaded);
            if (element is ButtonBase { Content: DependencyObject content }) pending.Push(content);
            if (element is FrameworkElement { ContextMenu: { } menu }) pending.Push(menu);
            foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<object>()) pending.Push(child);
        }
    }

    private static IEnumerable<FrameworkTemplate> Templates(DependencyObject element)
    {
        if (element is ItemsControl { ItemTemplate: { } item }) yield return item;
        if (element is ContentControl { ContentTemplate: { } content }) yield return content;
        if (element is ContentPresenter { ContentTemplate: { } presenter }) yield return presenter;
        if (element is ListView { View: GridView grid })
            foreach (var column in grid.Columns)
                if (column.CellTemplate is { } cell) yield return cell;
        if (element is DataGrid dataGrid)
            foreach (var column in dataGrid.Columns.OfType<DataGridTemplateColumn>())
                if (column.CellTemplate is { } cell) yield return cell;
        if (element is FrameworkElement framework)
            foreach (var value in ResourceValues(framework.Resources))
                if (value is DataTemplate template) yield return template;
    }

    private static IEnumerable<object> ResourceValues(ResourceDictionary resources)
    {
        foreach (DictionaryEntry entry in resources) if (entry.Value is not null) yield return entry.Value;
        foreach (var merged in resources.MergedDictionaries)
            foreach (var value in ResourceValues(merged)) yield return value;
    }

    private static readonly Dictionary<FrameworkTemplate, DependencyObject?> LoadedTemplates = new(ReferenceEqualityComparer.Instance);

    private static DependencyObject? Load(FrameworkTemplate template)
    {
        if (LoadedTemplates.TryGetValue(template, out var loaded)) return loaded;
        loaded = template.LoadContent();
        LoadedTemplates[template] = loaded;
        return loaded;
    }

    /// <summary>
    /// Adds the resources of App.xaml to <paramref name="target"/> one dictionary at a time, as the
    /// application does, so later dictionaries resolve static resources from earlier ones.
    /// </summary>
    internal static void LoadApplicationTheme(ResourceDictionary target)
    {
        var application = XDocument.Parse(ReadEmbedded("Direct2dCad.wpf.App.xaml")).Root!;
        var dictionary = application.Elements().Single(element => element.Name.LocalName == "Application.Resources").Elements().Single();
        // Prefixes used only inside markup extensions are not carried over by XElement on its own.
        var namespaces = application.Attributes().Where(attribute => attribute.IsNamespaceDeclaration && attribute.Name.LocalName != "local").ToArray();
        // XAML namespace URIs only resolve against assemblies that are already loaded.
        foreach (var assemblyName in new[] { "MahApps.Metro", "MaterialDesignThemes.Wpf", "MaterialDesignThemes.MahApps", "Direct2dCad.wpf.Controls" })
            Assembly.Load(assemblyName);
        var context = new ParserContext { BaseUri = new Uri("pack://application:,,,/Direct2dCad;component/App.xaml") };
        XElement Declare(XElement element)
        {
            foreach (var declaration in namespaces) element.SetAttributeValue(declaration.Name, declaration.Value);
            return element;
        }
        var merged = dictionary.Elements().Single(element => element.Name.LocalName == "ResourceDictionary.MergedDictionaries");
        foreach (var source in merged.Elements())
        {
            // MahAppsBundledTheme registers with ControlzEx, whose theme collection view belongs to whichever test
            // thread touched it first; the plain Material theme provides the same palette without it.
            var copy = new XElement(source);
            foreach (var element in copy.DescendantsAndSelf().Where(element => element.Name.LocalName.StartsWith("MahAppsBundledTheme", StringComparison.Ordinal)))
                element.Name = element.Name.Namespace + element.Name.LocalName.Replace("MahAppsBundledTheme", "BundledTheme");
            target.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(Declare(copy).ToString(), context));
        }
        var local = new XElement(dictionary.Name, dictionary.Elements().Where(element => element != merged).Select(element => new XElement(element)));
        target.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(Declare(local).ToString(), context));
    }

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(AccessibilityNameReviewTests).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
