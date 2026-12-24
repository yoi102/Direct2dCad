using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Direct2dCad.ViewModels;

// This tool runs at development time. Generated views use typed compiled bindings;
// neither reflection nor runtime XAML loading is used to select a view in the app.
// Usage: Direct2dCad.Avalonia.Generate [repository] [--output <directory>]. The output directory mirrors the
// repository layout (default: the repository itself); scripts/testing/Test-GeneratedViews.ps1 compares a
// temporary output with the committed views.
var repo = Path.GetFullPath(args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "../..");
var outputOption = Array.IndexOf(args, "--output");
var outputRoot = outputOption >= 0 && outputOption + 1 < args.Length ? Path.GetFullPath(args[outputOption + 1]) : repo;
if (!File.Exists(Path.Combine(repo, "Direct2dCad.slnx"))) throw new DirectoryNotFoundException("Not a Direct2dCad checkout: " + repo);
var hostSource = Path.Combine(repo, "Direct2dCad.Avalonia.UI");
var client = Path.Combine(outputRoot, "Direct2dCad.Avalonia.UI");
Directory.CreateDirectory(Path.Combine(client, "Views", "Generated"));
var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
void Write(string path, string text)
{
    File.WriteAllText(path, text);
    written.Add(Path.GetFullPath(path));
}
var resourceKeys = XDocument.Load(Path.Combine(repo, "Direct2dCad.Lang", "Strings", "Strings.resx"))
    .Descendants("data")
    .Select(n => (string?)n.Attribute("name"))
    .Where(n => n is not null)
    .ToHashSet(StringComparer.Ordinal);
var types = typeof(MainViewModel).Assembly.GetTypes().Where(t => t.IsPublic).ToArray();
var typeIndex = types.ToDictionary(t => t.FullName!);
var allTypes = types.Concat(typeof(Direct2dCad.ViewModels.Services.Platform.IFileDialogService).Assembly.GetTypes())
    .Concat(typeof(Direct2dCad.ViewModels.Enums.CadCanvasToolMode).Assembly.GetTypes())
    .Distinct()
    .ToArray();
var generated = new Dictionary<Type, string>();
var audit = new List<string>();
var enumTypes = new HashSet<Type>();
var namespaces = new Dictionary<string, string>();
var iconFactory = typeof(MaterialDesignThemes.Wpf.PackIcon).Assembly.GetType("MaterialDesignThemes.Wpf.PackIconDataFactory")!;
var iconData = (System.Collections.IDictionary)iconFactory.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!
    .Invoke(null, null)!;
var commonIcons = new[]
{
    "Github",
    "Pin",
    "PinOff",
    "WeatherNight",
    "WeatherSunny",
    "Translate",
    "Close",
    "Minus",
    "WindowMaximize",
    "WindowRestore",
    "FileDocumentOutline",
    "FolderOpenOutline",
    "Refresh",
    "SelectAll",
    "RadioboxBlank",
    "CheckCircle",
    "CursorDefaultOutline",
    "Plus",
    "Delete",
    "Eye",
    "EyeOff",
    "Lock",
    "Unlocked",
    "Snowflake",
    "SnowflakeOff",
    "DotsVertical",
    "ConsoleLine",
    "FilterVariant",
    "Magnify",
    "VectorPolyline",
    "ShapeOutline",
    "ChatOutline",
    "RobotOutline",
    "History",
    "FormatListBulleted",
    "Layers",
    "Grid",
    "Magnet",
    "AngleRight",
    "AngleAcute",
    "Cog",
    "Check",
    "ContentSaveOutline",
    "OpenInApp",
    "HandWave",
    "FitToPageOutline",
    "Fullscreen",
    "ContentCopy",
    "ContentPaste",
    "OpenInNew",
    "Paperclip",
    "Send",
    "Stop",
    "Broom",
    "Target",
    "PrinterOutline",
    "ViewDashboardOutline",
    "Pencil",
    "InsertLink",
    "ExitRun",
    "HandWaveOutline",
    "Tune",
    "BackupRestore",
    "DockLeft",
    "DockRight",
    "DockBottom",
    "LinkVariant",
    "LinkVariantOff",
    "Update"
};
Write(
    Path.Combine(client, "CadIconData.cs"),
    "// WPF Material icon paths generated at development time; no runtime icon reflection.\nnamespace Direct2dCad.Avalonia;\ninternal static class CadIconData { public static string? Get(string? kind) => kind switch {\n" + string.Join("\n", commonIcons.Select(name => Enum.TryParse<MaterialDesignThemes.Wpf.PackIconKind>(name, out var key) && iconData.Contains(key) ? $"\"{name}\" => \"{iconData[key]}\"," : throw new InvalidOperationException("Unknown WPF icon " + name))) + "\n_ => null }; }\n");
var cadIconTemplates = XDocument.Load(Path.Combine(repo, "Direct2dCad.wpf", "Views", "CadToolIconResources.xaml")).Root!.Elements()
    .Where(e => e.Name.LocalName == "DataTemplate").ToDictionary(e => e.Attributes().Single(a => a.Name.LocalName == "Key").Value);
string Icon(XElement source)
{
    var template = Regex.Match(
        source.Attribute("ContentTemplate")?.Value
            ?? source.Descendants().Select(e => e.Attribute("ContentTemplate")?.Value).FirstOrDefault(value => value is not null)
            ?? "",
        @"StaticResource\s+(\w+)");
    if (template.Success && cadIconTemplates.TryGetValue(template.Groups[1].Value, out var iconTemplate))
        source = iconTemplate;
    var kind = source.Descendants().FirstOrDefault(n => n.Name.LocalName == "PackIcon")?.Attribute("Kind")?.Value
        ?? Regex.Match(source.Attribute("Content")?.Value ?? "", @"PackIcon\s+Kind=(\w+)").Groups[1].Value;
    if (CadDrawingIconNormalizer.Material(kind) is { } outlined)
        return outlined;
    if (kind is not null && Enum.TryParse<MaterialDesignThemes.Wpf.PackIconKind>(kind, out var key) && iconData.Contains(key))
        return $"<PathIcon Width=\"26\" Height=\"26\" Data=\"{SecurityElement.Escape((string?)iconData[key])}\" />";
    if (CadDrawingIconNormalizer.GeometryIcon(source) is { } normalized)
        return normalized;
    var canvas = source.Descendants().FirstOrDefault(n => n.Name.LocalName == "Canvas");
    var shapes = (canvas?.Elements() ?? source.Descendants()).Where(
        n => n.Name.LocalName is "Path" or "Ellipse" or "Rectangle" or "Line" or "Polyline" or "Polygon" or "TextBlock").ToArray();
    if (shapes.Length == 0)
        return "";
    var parts = new StringBuilder();
    foreach (var shape in shapes)
    {
        parts.Append('<').Append(shape.Name.LocalName);
        foreach (var attr in shape.Attributes()
            .Where(
                a => a.Name.NamespaceName.Length == 0
                    && a.Name.LocalName is "Data"
                        or "Width"
                        or "Height"
                        or "Canvas.Left"
                        or "Canvas.Top"
                        or "StrokeThickness"
                        or "StrokeDashArray"
                        or "Points"
                        or "X1"
                        or "Y1"
                        or "X2"
                        or "Y2"
                        or "Text"
                        or "FontSize"
                        or "FontWeight"
                        or "Opacity"))
        {
            if (!attr.Value.StartsWith('{') && attr.Name.LocalName is not ("X1" or "Y1" or "X2" or "Y2"))
                parts.Append(
                    $" {attr.Name.LocalName}=\"{SecurityElement.Escape(attr.Name.LocalName == "StrokeDashArray" ? attr.Value.Replace(' ', ',') : attr.Value)}\"");
        }
        if (shape.Name.LocalName == "Line")
            parts.Append(
                $" StartPoint=\"{shape.Attribute("X1")?.Value ?? "0"},{shape.Attribute("Y1")?.Value ?? "0"}\" EndPoint=\"{shape.Attribute("X2")?.Value ?? "0"},{shape.Attribute("Y2")?.Value ?? "0"}\"");
        var style = shape.Attribute("Style")?.Value ?? "";
        var stroke = shape.Attribute("Stroke") is not null || style.Contains("StrokePath");
        if (stroke)
            parts.Append(" Stroke=\"{DynamicResource MaterialBodyBrush}\" StrokeJoin=\"Round\" StrokeLineCap=\"Round\"");
        if (stroke && shape.Attribute("StrokeThickness") is null)
            parts.Append(" StrokeThickness=\"2\"");
        if (shape.Name.LocalName != "TextBlock")
            parts.Append(shape.Attribute("Fill")?.Value == "Transparent" || stroke ? " Fill=\"Transparent\"" : " Fill=\"{DynamicResource MaterialBodyBrush}\"");
        parts.Append(" />");
    }
    // A Path directly inside a WPF Viewbox measures its geometry. Wrapping it
    // in a made-up 32 px Canvas clips large coordinates (notably the spline).
    if (canvas is null && shapes.Length == 1)
        return $"<Viewbox Width=\"26\" Height=\"26\">{parts}</Viewbox>";
    return
        $"<Viewbox Width=\"26\" Height=\"26\"><Canvas Width=\"{canvas?.Attribute("Width")?.Value ?? "32"}\" Height=\"{canvas?.Attribute("Height")?.Value ?? "32"}\">{parts}</Canvas></Viewbox>";
}

// Read the existing WPF radial catalog at development time and compile its drawing resources.
var radialCatalog = File.ReadAllText(Path.Combine(repo, "Direct2dCad.wpf", "Controls", "CadRadialMenuActionIcon.cs"));
var radialTemplates = Regex.Matches(radialCatalog, @"CadRadialMenuAction\.(\w+) => ""(\w+)""")
    .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
var radialFallbacks = new Dictionary<string, string>();
foreach (Match arm in Regex.Matches(radialCatalog, @"((?:CadRadialMenuAction\.\w+(?:\s+or\s+)?)+) => PackIconKind\.(\w+)"))
{
    foreach (Match action in Regex.Matches(arm.Groups[1].Value, @"CadRadialMenuAction\.(\w+)"))
        radialFallbacks[action.Groups[1].Value] = arm.Groups[2].Value;
}
var radialResources = new StringBuilder();
foreach (var action in Enum.GetNames<Direct2dCad.Client.Common.Settings.CadRadialMenuAction>().Where(name => name != "None"))
{
    var source = radialTemplates.TryGetValue(action, out var templateKey)
        ? new XElement("ContentControl", new XAttribute("ContentTemplate", "{StaticResource " + templateKey + "}"))
        : new XElement("ContentControl", new XElement("PackIcon", new XAttribute("Kind", radialFallbacks.GetValueOrDefault(action, "Cancel"))));
    radialResources.Append(
        $"<DataTemplate x:Key=\"{action}\">{Icon(source).Replace("Width=\"26\" Height=\"26\"", "Width=\"28\" Height=\"28\"").Replace("{DynamicResource MaterialBodyBrush}", "White").Replace("<PathIcon ", "<PathIcon Foreground=\"White\" ")}</DataTemplate>\n");
}
Write(
    Path.Combine(client, "Views", "Generated", "RadialIconResources.axaml"),
    "<UserControl xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" x:Class=\"Direct2dCad.Avalonia.Views.Generated.RadialIconResources\"><UserControl.Resources>" + radialResources + "</UserControl.Resources></UserControl>");
Write(
    Path.Combine(client, "Views", "Generated", "RadialIconResources.axaml.cs"),
    "namespace Direct2dCad.Avalonia.Views.Generated; public partial class RadialIconResources : global::Avalonia.Controls.UserControl { public RadialIconResources() => InitializeComponent(); }");
var cursorResources = new StringBuilder();
foreach (var mode in Enum.GetNames<Direct2dCad.ViewModels.Enums.CadCanvasToolMode>().Append("Paste"))
{
    if (!cadIconTemplates.ContainsKey("Cad" + mode + "IconTemplate"))
        continue;
    var source = new XElement("ContentControl", new XAttribute("ContentTemplate", "{StaticResource Cad" + mode + "IconTemplate}"));
    cursorResources.Append(
        $"<DataTemplate x:Key=\"{mode}\">{Icon(source).Replace("{DynamicResource MaterialBodyBrush}", "White").Replace("<PathIcon ", "<PathIcon Foreground=\"White\" ")}</DataTemplate>\n");
}
Write(
    Path.Combine(client, "Views", "Generated", "CursorIconResources.axaml"),
    "<UserControl xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" x:Class=\"Direct2dCad.Avalonia.Views.Generated.CursorIconResources\"><UserControl.Resources>" + cursorResources + "</UserControl.Resources></UserControl>");
Write(
    Path.Combine(client, "Views", "Generated", "CursorIconResources.axaml.cs"),
    "namespace Direct2dCad.Avalonia.Views.Generated; public partial class CursorIconResources : global::Avalonia.Controls.UserControl { public CursorIconResources() => InitializeComponent(); }");
string Ns(Type type)
{
    var key = $"clr-namespace:{type.Namespace};assembly={type.Assembly.GetName().Name}";
    if (!namespaces.TryGetValue(key, out var alias))
        namespaces[key] = alias = "t" + namespaces.Count;
    return alias;
}
string E(string text) => SecurityElement.Escape(text) ?? "";
string TypeName(Type type) => (Nullable.GetUnderlyingType(type) ?? type).FullName!.Replace('+', '.');
string BindingPath(string? text)
{
    if (text is null || !text.StartsWith("{Binding"))
        return "";
    var match = Regex.Match(text, @"^\{Binding\s+(?:Path=)?([^,} ]+)");
    var path = match.Success ? match.Groups[1].Value : "";
    return path.StartsWith("ViewModel.") ? path[10..] : path;
}
PropertyInfo? Property(Type type, string path)
{
    PropertyInfo? result = null;
    foreach (var part in path.Split('.'))
    {
        result = type.GetProperty(part);
        if (result is null)
            return null;
        type = Nullable.GetUnderlyingType(result.PropertyType) ?? result.PropertyType;
    }
    return result;
}
Type? ItemType(Type type) =>
    type.GetInterfaces().Append(type).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GenericTypeArguments[0];
// A label for a property with no label in the WPF source: its own resource key, a Parity* key added for the
// Avalonia forms, or (reported in the audit) its name split into words.
string NameLabel(string name, string owner)
{
    var resourceKey = name.Replace("Command", "");
    if (resourceKey.Length == 0)
        return "";
    if (resourceKey == "SelectedColorSourceOption")
        resourceKey = "ColorSource";
    if (resourceKey == "SourceName")
        resourceKey = "Source";
    if (resourceKeys.Contains(resourceKey))
        return "{local:Loc " + resourceKey + "}";
    if (resourceKeys.Contains("Parity" + resourceKey))
        return "{local:Loc Parity" + resourceKey + "}";
    audit.Add($"{owner}: unlocalized label {name}");
    return Regex.Replace(name, "([a-z])([A-Z])", "$1 $2").Replace("Command", "");
}
static bool IsMultipleValuesHint(XElement element) =>
    element.Name.LocalName == "TextBlock" &&
    element.Attribute("Text")?.Value.Contains("LangKeys.MultipleValues", StringComparison.Ordinal) == true;
// The "Multiple values" hints placed above their editors; a hint left out is reported in the audit.
var placedHints = new HashSet<XElement>();
static bool IsInputControl(XElement element) =>
    element.Name.LocalName is "TextBox" or "NumericUpDown" or "Slider" or "CheckBox" or "ToggleButton" or "RadioButton" or "ToggleSwitch" or "ColorPicker" or "ComboBox" or "ListBox" or "ItemsControl" or "DataGrid" or "EditableTextBlock";
string Label(XElement node, string fallback, Type? model = null)
{
    var text = (string?)node.Attribute("AutomationProperties.Name")
        ?? (string?)node.Attribute("Header")
        ?? (string?)node.Attribute("ToolTip")
        ?? (string?)node.Attribute("Content");
    if (text is null)
    {
        var row = (string?)node.Attribute("Grid.Row") ?? "0";
        if (node.Parent?.Name.LocalName == "Grid")
        {
            text = node.Parent.Elements()
                .FirstOrDefault(n => n.Name.LocalName == "TextBlock" && !IsMultipleValuesHint(n) && ((string?)n.Attribute("Grid.Row") ?? "0") == row)
                ?.Attribute("Text")?.Value;
        }
        else
        {
            text = node.ElementsBeforeSelf()
                .LastOrDefault(n => n.Name.LocalName == "TextBlock" && !IsMultipleValuesHint(n))
                ?.Attribute("Text")?.Value;
            if (text is null
                && node.Parent?.Name.LocalName == "StackPanel"
                && node.Parent.Parent?.Name.LocalName == "Grid"
                && !node.ElementsBeforeSelf().Any(IsInputControl))
            {
                var parentRow = (string?)node.Parent.Attribute("Grid.Row") ?? "0";
                text = node.Parent.Parent.Elements()
                    .FirstOrDefault(n => n.Name.LocalName == "TextBlock" && !IsMultipleValuesHint(n) && ((string?)n.Attribute("Grid.Row") ?? "0") == parentRow)
                    ?.Attribute("Text")?.Value;
            }
        }
    }
    // A list titled by the TextBlock in the Grid row above it.
    if (text is null
        && node.Parent?.Name.LocalName == "Grid"
        && node.ElementsBeforeSelf().LastOrDefault() is { } previous
        && previous.Name.LocalName == "TextBlock"
        && !IsMultipleValuesHint(previous)
        && previous.Attribute("Text")?.Value.Contains("LangKeys.") == true)
        text = previous.Attribute("Text")!.Value;
    var key = Regex.Match(text ?? "", @"LangKeys\.([A-Za-z0-9_]+)");
    if (key.Success)
    {
        var labelKey = key.Groups[1].Value switch { "SourceName" => "Source", "IsVisible" => "Visible", "ZIndex" => "DrawOrder", var value => value };
        if (resourceKeys.Contains(labelKey))
            return "{local:Loc " + labelKey + "}";
    }
    // WPF binds some labels to localized view-model text (DefinitionLabel, EntitiesLabel, ...); a resource key of the
    // field's own name is preferred, as it follows a language change at once.
    var boundLabel = BindingPath(text);
    if (model is not null && boundLabel.EndsWith("Label", StringComparison.Ordinal) && Property(model, boundLabel)?.PropertyType == typeof(string))
        return resourceKeys.Contains(fallback) ? "{local:Loc " + fallback + "}" : "{Binding " + boundLabel + "}";
    if (!string.IsNullOrWhiteSpace(text) && !text.StartsWith('{'))
        return text;
    return NameLabel(fallback, model?.Name ?? "View");
}
string ItemTemplate(Type type, bool full = false, XElement? source = null)
{
    if (type == typeof(string) || type.IsEnum)
        return "";
    // Show what the WPF item template or DisplayMemberPath shows, not every property of the item.
    var shown = source?.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith(".ItemTemplate", StringComparison.Ordinal))?.Descendants().Where(
        e => e.Name.LocalName == "TextBlock")
        .Select(e => BindingPath(e.Attribute("Text")?.Value)).Where(p => p.Length > 0 && type.GetProperty(p) is not null).Distinct().ToArray();
    if (shown is not { Length: > 0 } && source?.Attribute("DisplayMemberPath")?.Value is { } member && type.GetProperty(member) is not null)
        shown = [member];
    if (shown is { Length: > 0 })
        full = false;
    var fields = shown is { Length: > 0 }
        ? shown.Select(p => type.GetProperty(p)!).ToArray()
        : full
            ? type.GetProperties()
                .Where(
                    p => p.GetMethod?.IsPublic == true
                        && (p.PropertyType == typeof(string)
                            || p.PropertyType == typeof(bool)
                            || p.PropertyType == typeof(double)
                            || p.PropertyType == typeof(int))
                        && p.Name is not ("AutomationId" or "ContentId" or "Id" or "Index"))
                .Take(10)
                .ToArray()
            : new[] { type.GetProperty("Name") ?? type.GetProperty("Title") ?? type.GetProperty("Text") ?? type.GetProperty("DisplayName") }.Where(
                p => p != null).Cast<PropertyInfo>().ToArray();
    if (fields.Length == 0)
        return "";
    var alias = Ns(type);
    var sb = new StringBuilder($"<DataTemplate x:DataType=\"{alias}:{type.Name}\"><StackPanel Spacing=\"4\">");
    foreach (var p in fields)
    {
        string Named() => E(NameLabel(p.Name, type.Name));
        if (p.PropertyType == typeof(bool))
            sb.Append($"<CheckBox Content=\"{Named()}\" IsChecked=\"{{Binding {p.Name}, Mode={(p.SetMethod?.IsPublic == true ? "TwoWay" : "OneWay")}}}\" />");
        else if (full && p.SetMethod?.IsPublic == true && p.Name is not "Text")
            sb.Append($"<TextBox Text=\"{{Binding {p.Name}, Mode=TwoWay}}\" PlaceholderText=\"{Named()}\" AutomationProperties.Name=\"{Named()}\" />");
        else
            sb.Append($"<TextBlock Text=\"{{Binding {p.Name}}}\" TextWrapping=\"Wrap\" />");
    }
    sb.Append("</StackPanel></DataTemplate>");
    return sb.ToString();
}
string StaticParameter(XElement node)
{
    var value = (string?)node.Attribute("CommandParameter");
    if (value is null)
        return "";
    var match = Regex.Match(value, @"\{x:Static\s+[^:]+:([\w]+)\.([\w]+)\}");
    if (match.Success)
    {
        var type = allTypes.FirstOrDefault(t => t.Name == match.Groups[1].Value);
        if (type is not null)
            return $" CommandParameter=\"{{x:Static {Ns(type)}:{type.Name}.{match.Groups[2].Value}}}\"";
        return "";
    }
    return value.StartsWith('{') ? "" : $" CommandParameter=\"{E(value)}\"";
}
string VisibilityAttribute(XElement node, Type model)
{
    var visibility = (string?)node.Attribute("Visibility");
    var condition = BindingPath(visibility);
    if (condition.Length == 0 || Property(model, condition) is not { } prop)
        return "";
    if (prop.PropertyType == typeof(bool))
    {
        var inverse = visibility!.Contains("DefaultToVisibilityConverter.CollapsedInstance", StringComparison.Ordinal);
        return $" IsVisible=\"{{Binding {(inverse ? "!" : "")}{condition}}}\"";
    }
    if (visibility!.Contains("DefaultToVisibilityConverter.NotCollapsedInstance", StringComparison.Ordinal))
        return $" IsVisible=\"{{Binding {condition}, Converter={{x:Static conv:ObjectConverters.IsNotNull}}}}\"";
    if (visibility.Contains("DefaultToVisibilityConverter.CollapsedInstance", StringComparison.Ordinal))
        return $" IsVisible=\"{{Binding {condition}, Converter={{x:Static conv:ObjectConverters.IsNull}}}}\"";
    return "";
}
// enabledScopes: the WPF view binds IsEnabled on parts of itself rather than on the whole view, so each row takes the
// IsEnabled bindings of its WPF ancestors, as it takes their Visibility. editableAtRoot: the generated view's root
// already binds IsEditable, so a row's own IsEditable binding would only repeat it.
string Controls(
    XElement source,
    Type model,
    bool ribbon = false,
    bool deferTextCommit = false,
    bool enabledScopes = false,
    bool editableAtRoot = false)
{
    var seen = new HashSet<string>();
    var content = new StringBuilder();
    IEnumerable<XElement> Nodes(XElement parent)
    {
        foreach (var node in parent.Name.LocalName == "Grid"
            ? parent.Elements().OrderBy(e => int.TryParse(e.Attribute("Grid.Row")?.Value, out var rowIndex) ? rowIndex : 0)
            : parent.Elements())
        {
            if (node.Name.LocalName.Contains("Resources")
                || node.Name.LocalName is "Style" or "ControlTemplate" or "DataTemplate" or "Setter"
                || node.Name.LocalName.EndsWith(".Style"))
                continue;
            if (node.Name.LocalName.EndsWith("PropertySection"))
            {
                var sectionFile = Path.Combine(repo, "Direct2dCad.wpf", "Views", "Toolboxes", "EntityProperty", node.Name.LocalName + ".xaml");
                if (File.Exists(sectionFile))
                {
                    var section = XDocument.Load(sectionFile).Root!;
                    foreach (var slot in section.Descendants().Where(e => e.Name.LocalName == "ContentPresenter").ToArray())
                    {
                        var name = BindingPath(slot.Attribute("Content")?.Value);
                        var supplied = node.Elements().FirstOrDefault(e => e.Name.LocalName == node.Name.LocalName + "." + name);
                        if (supplied is not null)
                            slot.ReplaceWith(supplied.Elements().Select(e => new XElement(e)));
                        else
                            slot.Remove();
                    }
                    node.ReplaceNodes(section.Elements().Select(n => new XElement(n)));
                }
            }
            // A ContentControl whose style trigger supplies a keyed DataTemplate (the image rotation row): inline the
            // template and show it under the trigger's condition.
            if (node.Name.LocalName == "ContentControl" && node.Descendants().FirstOrDefault(e => e.Name.LocalName == "DataTrigger") is { } trigger &&
                Regex.Match(
                    trigger.Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "Setter" && (string?)e.Attribute("Property") == "ContentTemplate")
                        ?.Attribute("Value")?.Value ?? "",
                    @"StaticResource\s+(\w+)") is { Success: true } templateKey &&
                node.Document?.Root?.Descendants().FirstOrDefault(
                    e => e.Name.LocalName == "DataTemplate"
                        && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == templateKey.Groups[1].Value)) is { } keyedTemplate)
            {
                // WPF builds the template only under the trigger, so a template binding what this model lacks is never
                // shown for it (the image rotation row in the OLE form, whose SupportsRotation is always false).
                if (keyedTemplate.Descendants().SelectMany(e => e.Attributes()).Select(a => BindingPath(a.Value))
                    .Any(p => p.Length > 0 && Property(model, p) is null))
                    continue;
                if ((string?)trigger.Attribute("Value") == "True" && BindingPath(trigger.Attribute("Binding")?.Value) is { Length: > 0 } triggerPath)
                    node.SetAttributeValue("Visibility", "{Binding " + triggerPath + "}");
                node.ReplaceNodes(keyedTemplate.Elements().Select(n => new XElement(n)));
            }
            yield return node;
            if (node.Name.LocalName is not ("Expander" or "GroupBox"))
            {
                foreach (var child in Nodes(node))
                    yield return child;
            }
        }
    }
    foreach (var node in Nodes(source))
    {
        var tag = node.Name.LocalName;
        if (!ribbon && tag == "GroupBox")
        {
            content.Append(
                Visible(
                    node,
                    $"<StackPanel Spacing=\"4\" Margin=\"0,8,0,8\"><TextBlock Text=\"{E(Label(node, "", model))}\" FontWeight=\"SemiBold\" Margin=\"0,0,0,6\" /><StackPanel Spacing=\"4\">{Controls(node, model, false, deferTextCommit, enabledScopes, editableAtRoot)}</StackPanel></StackPanel>") + "\n");
            continue;
        }
        if (!ribbon && tag == "Expander")
        {
            var expanded = node.Attribute("IsExpanded")?.Value == "True" ? "True" : "False";
            var expanderId = node.Attribute("AutomationProperties.AutomationId")?.Value;
            content.Append(
                Visible(
                    node,
                    $"<Expander Header=\"{E(Label(node, "", model))}\" IsExpanded=\"{expanded}\" HorizontalAlignment=\"Stretch\" HorizontalContentAlignment=\"Stretch\" Margin=\"0,2,0,4\"" + (expanderId is null ? "" : $" AutomationProperties.AutomationId=\"{E(expanderId)}\"") + $"><StackPanel Spacing=\"4\">{Controls(node, model, false, deferTextCommit, enabledScopes, editableAtRoot)}</StackPanel></Expander>") + "\n");
            continue;
        }
        if (!ribbon && tag == "TextBlock" && BindingPath(node.Attribute("Text")?.Value).Length == 0 &&
            (node.Attribute("Style")?.Value.Contains("PropertyTitle") == true || node.Attribute("FontWeight")?.Value == "SemiBold"))
        {
            var titleNode = new XElement(node);
            titleNode.SetAttributeValue("Content", node.Attribute("Text")?.Value);
            content.Append(Visible(node, $"<TextBlock Text=\"{E(Label(titleNode, ""))}\" FontWeight=\"SemiBold\" Margin=\"0,4,0,8\" />") + "\n");
            continue;
        }
        // A closing static note (the NURBS rebuild hint); labels before inputs are read by Label instead.
        if (!ribbon && tag == "TextBlock" && node.Attribute("Text")?.Value.Contains("LangKeys.") == true && node.Attribute("TextWrapping")?.Value == "Wrap" &&
            node.Parent?.Name.LocalName != "Grid"
            && !node.ElementsAfterSelf().Any()
            && Label(new XElement("TextBlock", new XAttribute("Content", node.Attribute("Text")!.Value)), "") is { } note
            && note.StartsWith("{local:Loc", StringComparison.Ordinal))
        {
            content.Append(Visible(node, $"<TextBlock Text=\"{E(note)}\" TextWrapping=\"Wrap\" Opacity=\"0.7\" FontSize=\"12\" />") + "\n");
            continue;
        }
        var command = BindingPath((string?)node.Attribute("Command"));
        if (command.Length > 0)
        {
            if (Property(model, command) is null)
            {
                audit.Add($"{model.Name}: unresolved command {command}");
                continue;
            }
            var parameter = StaticParameter(node);
            if (!seen.Add(command + parameter))
                continue;
            var label = Label(node, command.Split('.').Last(), model);
            var icon = ribbon ? Icon(node) : "";
            // Keep the WPF button's automation id (EditAdvanceButton, ...) so UI automation finds the same button.
            var buttonAutomation = (string?)node.Attribute("AutomationProperties.AutomationId");
            var buttonId = buttonAutomation is null || buttonAutomation.StartsWith('{') ? "" : $" AutomationProperties.AutomationId=\"{E(buttonAutomation)}\"";
            content.Append(
                Visible(
                    node,
                    icon.Length > 0
                        ? $"<Button Command=\"{{Binding {command}}}\"{parameter} ToolTip.Tip=\"{E(label)}\"{buttonId} MinWidth=\"64\"><StackPanel Spacing=\"5\">{icon}<TextBlock Text=\"{E(label)}\" FontSize=\"11\" TextWrapping=\"Wrap\" TextAlignment=\"Center\" MaxWidth=\"72\" HorizontalAlignment=\"Center\" /></StackPanel></Button>"
                        : $"<Button Command=\"{{Binding {command}}}\" Content=\"{E(label)}\"{parameter} ToolTip.Tip=\"{E(label)}\"{buttonId} />") + "\n");
            continue;
        }
        if (ribbon && tag is not ("ToggleButton" or "CheckBox" or "ComboBox" or "NumericUpDown" or "TextBox"))
            continue;
        var attr = tag switch
        {
            "TextBox" or "TextBlock" or "EditableTextBlock" => "Text",
            "NumericUpDown" or "Slider" => "Value",
            "CheckBox" or "ToggleButton" or "RadioButton" => "IsChecked",
            "ToggleSwitch" => "IsOn",
            "ColorPicker" => "SelectedColor",
            "ComboBox" => node.Attribute("SelectedItem") is null ? "SelectedValue" : "SelectedItem",
            "ListBox" or "ItemsControl" or "DataGrid" => "ItemsSource",
            _ => ""
        };
        if (attr.Length == 0)
            continue;
        var path = BindingPath((string?)node.Attribute(attr));
        if (model.Name == "InteractionUserSettingsViewModel" && path.StartsWith("RadialMenu."))
            continue; // Dedicated typed radial editor handles nested slot actions.
        var property = Property(model, path);
        if (path.Length == 0 || property is null)
        {
            if (path.Length > 0 && path != "EntityIdText")
                audit.Add($"{model.Name}: unresolved {path}");
            continue;
        }
        // A bound label in a Grid row is the label of that row's input (read by Label), not a value to show.
        if (tag == "TextBlock" && path.EndsWith("Label", StringComparison.Ordinal) && node.Parent?.Name.LocalName == "Grid" &&
            node.Parent.Elements().Any(n => n != node && ((string?)n.Attribute("Grid.Row") ?? "0") == ((string?)node.Attribute("Grid.Row") ?? "0")))
            continue;
        // The same value can have separate editable and ByLayer read-only presentations.
        if (!seen.Add(path + "|" + tag + "|" + node.Attribute("Visibility")?.Value))
            continue;
        var labelText = "";
        if (tag == "TextBlock")
        {
            if (node.Parent?.Name.LocalName == "Grid")
            {
                var gridRow = (string?)node.Attribute("Grid.Row") ?? "0";
                var siblingLabel = node.Parent.Elements()
                    .FirstOrDefault(n => n != node && n.Name.LocalName == "TextBlock" && !IsMultipleValuesHint(n)
                        && ((string?)n.Attribute("Grid.Row") ?? "0") == gridRow
                        && BindingPath(n.Attribute("Text")?.Value).Length == 0);
                if (siblingLabel is not null)
                    labelText = Label(node, path.Split('.').Last(), model);
            }
        }
        else
        {
            labelText = Label(node, path.Split('.').Last(), model);
        }
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var mode = property.SetMethod?.IsPublic == true
            && node.Attribute("IsReadOnly")?.Value != "True"
            && !((string?)node.Attribute(attr) ?? "").Contains("Mode=OneWay") ? "TwoWay" : "OneWay";
        var automation = node.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.AutomationId")?.Value;
        var id = automation is null || automation.StartsWith('{') ? "" : $" AutomationProperties.AutomationId=\"{E(automation)}\"";
        string field;
        if (tag == "ComboBox" || type.IsEnum)
        {
            var items = BindingPath((string?)node.Attribute("ItemsSource"));
            var itemsProperty = Property(model, items);
            string itemsValue;
            if (type.IsEnum)
            {
                enumTypes.Add(type);
                itemsValue = $"{{x:Static local:EnumValues.{type.Name}}}";
                itemsProperty = null;
            }
            else if (itemsProperty is not null)
                itemsValue = $"{{Binding {items}}}";
            else
            {
                audit.Add($"{model.Name}: no options for {path}");
                continue;
            }
            var item = itemsProperty is not null ? ItemType(itemsProperty.PropertyType) : null;
            var template = type.IsEnum
                ? $"<DataTemplate x:DataType=\"{Ns(type)}:{type.Name}\"><controls:CadEnumText Value=\"{{Binding .}}\" /></DataTemplate>"
                : item is null ? "" : ItemTemplate(item, source: node);
            var valuePath = attr == "SelectedValue" && !type.IsEnum ? (string?)node.Attribute("SelectedValuePath") : null;
            var selectedBinding = valuePath is not null && item is not null
                ? $"SelectedValue=\"{{Binding {path}, Mode={mode}}}\" SelectedValueBinding=\"{{CompiledBinding {valuePath}, DataType={{x:Type {Ns(item)}:{item.Name}}}}}\""
                : $"SelectedItem=\"{{Binding {path}, Mode={mode}}}\"";
            field = $"<ComboBox ItemsSource=\"{E(itemsValue)}\" {selectedBinding}{id}>"
                + (template.Length > 0 ? "<ComboBox.ItemTemplate>" + template + "</ComboBox.ItemTemplate>" : "")
                + "</ComboBox>";
        }
        else if (tag == "DataGrid" && ItemType(type) is { } rowType && rowType.GetProperty("X") is not null && rowType.GetProperty("Y") is not null)
        {
            var selected = BindingPath((string?)node.Attribute("SelectedItem"));
            var selection = Property(model, selected) is null ? "" : $" SelectedItem=\"{{Binding {selected}, Mode=TwoWay}}\"";
            var rowAlias = Ns(rowType);
            field =
                $"<DataGrid ItemsSource=\"{{Binding {path}}}\"{selection}{id} AutoGenerateColumns=\"False\" MaxHeight=\"220\" CanUserReorderColumns=\"False\"><DataGrid.Columns>";
            // The WPF columns (including the NURBS weight), else index and coordinates.
            var columns = node.Descendants().Where(c => c.Name.LocalName is "DataGridTextColumn" or "DataGridTemplateColumn")
                .Select(c => (Header: c.Attribute("Header")?.Value ?? "", Width: c.Attribute("Width")?.Value ?? "*",
                    Path: BindingPath(c.Attribute("Binding")?.Value) is { Length: > 0 } bound
                        ? bound
                        : c.Descendants().SelectMany(d => d.Attributes()).Select(a => BindingPath(a.Value)).FirstOrDefault(p => p.Length > 0) ?? ""))
                .Where(c => rowType.GetProperty(c.Path) is not null).ToArray();
            if (columns.Length == 0)
                columns = [("#", "36", "Index"), ("X", "*", "X"), ("Y", "*", "Y")];
            foreach (var (header, width, column) in columns)
            {
                if (rowType.GetProperty(column) is { } member)
                    field +=
                        $"<DataGridTextColumn Header=\"{E(header.StartsWith('{') ? Label(new XElement("Column", new XAttribute("Header", header)), column) : header)}\" Width=\"{E(width)}\" IsReadOnly=\"{(member.SetMethod?.IsPublic != true ? "True" : "False")}\" Binding=\"{{CompiledBinding {column}, Mode={(member.SetMethod?.IsPublic == true ? "TwoWay" : "OneWay")}, Converter={{x:Static local:CadGridNumberConverter.Instance}}, DataType={{x:Type {rowAlias}:{rowType.Name}}}}}\" />";
            }
            field += "</DataGrid.Columns></DataGrid>";
        }
        else if (tag is "ListBox" or "ItemsControl" or "DataGrid")
        {
            var item = ItemType(type);
            if (item is null)
                continue;
            var selected = BindingPath((string?)node.Attribute("SelectedItem"));
            var selection = Property(model, selected) is null ? "" : $" SelectedItem=\"{{Binding {selected}, Mode=TwoWay}}\"";
            var template = ItemTemplate(item, true, node);
            field = $"<ListBox ItemsSource=\"{{Binding {path}}}\"{selection}{id} MaxHeight=\"260\">"
                + (template.Length > 0 ? "<ListBox.ItemTemplate>" + template + "</ListBox.ItemTemplate>" : "")
                + "</ListBox>";
        }
        else if (type == typeof(bool))
            field = $"<CheckBox IsChecked=\"{{Binding {path}, Mode={mode}}}\" Content=\"{E(labelText)}\"{id} />";
        else if (type.FullName == "Direct2dCad.Db.Cad.CadColor")
            field = $"<ColorPicker Color=\"{{Binding {path}, Mode={mode}, Converter={{x:Static local:CadColorConverter.Instance}}}}\"{id} />";
        else if (tag == "TextBlock")
            field = $"<TextBlock Text=\"{{Binding {path}}}\" TextWrapping=\"Wrap\"{id} />";
        else if (type == typeof(string) || type.IsPrimitive || type == typeof(decimal))
        {
            var numberAttrs = new StringBuilder();
            foreach (var numberAttr in new[] { "Minimum", "Maximum", "Interval", "StringFormat" })
            {
                var value = node.Attribute(numberAttr)?.Value;
                if (numberAttr == "StringFormat" && value is null)
                    value = Regex.Match(node.Attribute(attr)?.Value ?? "", @"StringFormat=([^,}]+)").Groups[1].Value;
                if (string.IsNullOrEmpty(value))
                    continue;
                var bound = BindingPath(value);
                if (bound.Length > 0)
                {
                    if (Property(model, bound) is null)
                        continue;
                    value = "{Binding " + bound + "}";
                }
                else if (value.StartsWith('{'))
                    continue;
                numberAttrs.Append($" {(numberAttr == "StringFormat" ? "FormatString" : numberAttr)}=\"{E(value)}\"");
            }
            var integerAttr = type == typeof(int) ? " IsInteger=\"True\"" : "";
            var updateTrigger = deferTextCommit && mode == "TwoWay" && !((string?)node.Attribute(attr) ?? "").Contains("UpdateSourceTrigger=PropertyChanged", StringComparison.Ordinal)
                ? ", UpdateSourceTrigger=LostFocus"
                : "";
            field = type == typeof(double) || type == typeof(float) || type == typeof(decimal) || type == typeof(int)
                ? $"<controls:CadPropertyNumberBox Value=\"{{Binding {path}, Mode={mode}}}\"{numberAttrs}{integerAttr} ShowStepper=\"{(tag == "NumericUpDown" ? "True" : "False")}\" IsReadOnly=\"{(mode == "OneWay" ? "True" : "False")}\"{id} />"
                : $"<TextBox Text=\"{{Binding {path}, Mode={mode}{updateTrigger}}}\" IsReadOnly=\"{(mode == "OneWay" ? "True" : "False")}\""
                    + (node.Attribute("AcceptsReturn")?.Value == "True" ? " AcceptsReturn=\"True\"" : "")
                    + (node.Attribute("TextWrapping")?.Value == "Wrap" ? " TextWrapping=\"Wrap\"" : "")
                    + (double.TryParse(node.Attribute("MinHeight")?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ? $" MinHeight=\"{node.Attribute("MinHeight")!.Value}\"" : "")
                    + (double.TryParse(node.Attribute("MaxHeight")?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ? $" MaxHeight=\"{node.Attribute("MaxHeight")!.Value}\"" : "")
                    + $"{id} />";
        }
        else
        {
            audit.Add($"{model.Name}: unsupported field {path} ({type.Name})");
            continue;
        }
        // Screen readers announce the visible label (the WPF views set AutomationProperties.Name the same way).
        if (tag != "TextBlock" && labelText.Length > 0)
            field = field.Insert(field.IndexOf(' '), $" AutomationProperties.Name=\"{E(labelText)}\"");
        var enabled = BindingPath((string?)node.Attribute("IsEnabled"));
        if (enabled.Length == 0)
            enabled = BindingPath(
                node.Descendants().FirstOrDefault(n => n.Name.LocalName == "Setter" && (string?)n.Attribute("Property") == "IsEnabled")?.Attribute(
                    "Value")?.Value);
        if (Property(model, enabled)?.PropertyType == typeof(bool) && !(editableAtRoot && enabled == "IsEditable"))
            field = field.Insert(field.IndexOf(' '), $" IsEnabled=\"{{Binding {enabled}}}\"");
        var tip = BindingPath(node.Attribute("ToolTip")?.Value);
        if (Property(model, tip) is not null)
            field = field.Insert(field.IndexOf(' '), $" ToolTip.Tip=\"{{Binding {tip}}}\"");
        if (tag == "ColorPicker" && path == "StrokeColor" && Property(model, "SupportsColorSourceSelection") is not null)
        {
            // Mirror the WPF trigger: an explicit source is required when source selection is offered.
            var enabledBinding = Property(model, enabled)?.PropertyType == typeof(bool) ? $"<Binding Path=\"{enabled}\" />" : "";
            field =
                $"<Border><Border.IsEnabled><MultiBinding Converter=\"{{x:Static local:CadColorEditorEnabledConverter.Instance}}\"><Binding Path=\"SupportsColorSourceSelection\" /><Binding Path=\"IsExplicitColorSource\" />{enabledBinding}</MultiBinding></Border.IsEnabled>{field}</Border>";
        }
        // A multi-selection editor whose entities disagree shows the WPF "Multiple values" line above it (the TextBlock
        // before it, shown by a HasMixed* flag); without it the editor shows the first entity's value as everyone's.
        if (node.ElementsBeforeSelf().LastOrDefault() is { } hint && IsMultipleValuesHint(hint))
        {
            var mixed = VisibilityAttribute(hint, model);
            if (mixed.Length == 0)
            {
                audit.Add($"{model.Name}: unresolved multiple-values hint {(string?)hint.Attribute("Visibility")}");
            }
            else
            {
                field = $"<StackPanel><TextBlock Text=\"{{local:Loc MultipleValues}}\" FontStyle=\"Italic\" Opacity=\"0.7\" FontSize=\"12\" Margin=\"0,0,0,3\"{mixed} />{field}</StackPanel>";
                placedHints.Add(hint);
            }
        }
        var settingsForm = model.Namespace?.Contains(".Settings") == true;
        var labelWidth = settingsForm ? "190" : "84";
        if (settingsForm && type == typeof(bool))
            field = field.Replace($" Content=\"{E(labelText)}\"", "");
        var row = ribbon
            ? $"<StackPanel Width=\"130\" Margin=\"5,0\"><TextBlock Text=\"{E(labelText)}\" FontSize=\"11\" />{field}</StackPanel>\n"
            : tag is "ListBox" or "ItemsControl" or "DataGrid"
                ? $"<StackPanel Spacing=\"3\" Margin=\"0,3\"><TextBlock Text=\"{E(labelText)}\" Opacity=\"0.7\" FontSize=\"12\" />{field}</StackPanel>\n"
                : type == typeof(bool) && !settingsForm
                    ? field
                    : $"<Grid ColumnDefinitions=\"{labelWidth},*\" Margin=\"0,3\"><TextBlock Text=\"{E(labelText)}\" Opacity=\"0.75\" FontSize=\"12\" VerticalAlignment=\"Center\" TextWrapping=\"Wrap\" /><Border Grid.Column=\"1\">{field}</Border></Grid>\n";
        if (tag == "TextBlock" && labelText.Length == 0)
            row = field + "\n";
        content.Append(Visible(node, row, ownEnabledApplied: true));
    }
    return content.ToString();
    // Wraps a row in the visibility conditions of the WPF element and its ancestors, and with enabledScopes in their
    // IsEnabled conditions (a field has applied its own already).
    string Visible(XElement node, string row, bool ownEnabledApplied = false)
    {
        if (enabledScopes)
        {
            var enabledConditions = new List<string>();
            foreach (var ancestor in node.AncestorsAndSelf())
            {
                if (ancestor == source && source.Name.LocalName is "Expander" or "GroupBox")
                    break;
                var condition = BindingPath((string?)ancestor.Attribute("IsEnabled"));
                if ((ancestor != node || !ownEnabledApplied) && Property(model, condition)?.PropertyType == typeof(bool))
                    enabledConditions.Add(condition);
            }
            foreach (var condition in enabledConditions.Distinct())
                row = $"<Border IsEnabled=\"{{Binding {condition}}}\">{row}</Border>";
        }
        var conditions = new List<string>();
        foreach (var ancestor in node.AncestorsAndSelf())
        {
            if (ancestor == source && source.Name.LocalName is "Expander" or "GroupBox")
                break;
            var visibility = (string?)ancestor.Attribute("Visibility");
            var condition = BindingPath(visibility);
            if (Property(model, condition)?.PropertyType != typeof(bool))
                continue;
            var inverse = visibility!.Contains("DefaultToVisibilityConverter.CollapsedInstance");
            conditions.Add((inverse ? "!" : "") + condition);
        }
        foreach (var condition in conditions.Distinct())
            row = $"<Border IsVisible=\"{{Binding {condition}}}\">{row}</Border>";
        return row;
    }
}
string RibbonNode(XElement node)
{
    var tag = node.Name.LocalName;
    if (tag.Contains('.') || tag is "Style" or "ResourceDictionary")
        return "";
    if (tag is "Button" or "ToggleButton")
    {
        var command = BindingPath(node.Attribute("Command")?.Value);
        var menu = node.Elements().FirstOrDefault(e => e.Name.LocalName == "Button.ContextMenu")?.Descendants().FirstOrDefault(
            e => e.Name.LocalName == "ContextMenu");
        if (command.Length == 0 && menu is null)
            return "";
        if (command.Length > 0 && Property(typeof(MainViewModel), command) is null)
            throw new InvalidOperationException("Unresolved ribbon command: " + command);
        var label = Label(node, command.Split('.').Last());
        var icon = Icon(node);
        var size = node.Attribute("Width")?.Value == "80" || (node.Attribute("Style")?.Value.Contains("DropDown") ?? false) ? 80 : 34;
        if (size == 80)
            icon = icon.Replace(
                "Width=\"26\" Height=\"26\"",
                node.Attribute("AutomationProperties.AutomationId")?.Value == "SelectToolButton" ? "Width=\"32\" Height=\"32\"" : "Width=\"50\" Height=\"50\"");
        icon = icon
            .Replace(" Stroke=\"{DynamicResource MaterialBodyBrush}\"", " Classes=\"ribbonStroke\"")
            .Replace(" Fill=\"{DynamicResource MaterialBodyBrush}\"", " Classes=\"ribbonFill\"")
            .Replace("MaterialBodyBrush", "CadRibbonAccentBrush");
        var attrs = command.Length == 0 ? "" : $" Command=\"{{Binding {command}}}\"{StaticParameter(node)}";
        var check = BindingPath(node.Attribute("IsChecked")?.Value);
        var parameter = node.Attribute("CommandParameter")?.Value;
        if (tag == "ToggleButton" && Property(typeof(MainViewModel), check) is not null && parameter is not null)
            attrs +=
                $" IsChecked=\"{{Binding {check}, Mode=OneWay, Converter={{x:Static local:CadToolSelectionConverter.Instance}}, ConverterParameter={E(parameter)}}}\"";
        else
            tag = "Button";
        var id = node.Attribute("AutomationProperties.AutomationId")?.Value;
        if (id is not null)
            attrs += $" AutomationProperties.AutomationId=\"{E(id)}\"";
        attrs += VisibilityAttribute(node, typeof(MainViewModel));
        var body = icon.Length > 0 ? icon : $"<TextBlock Text=\"{E(label)}\" TextWrapping=\"Wrap\" FontSize=\"10\" MaxWidth=\"72\" />";
        if (size == 80)
            body =
                $"<StackPanel Spacing=\"5\" HorizontalAlignment=\"Center\">{body}<StackPanel Orientation=\"Horizontal\" HorizontalAlignment=\"Center\" Spacing=\"2\"><TextBlock Text=\"{E(label)}\" FontSize=\"11\" TextWrapping=\"Wrap\" TextAlignment=\"Center\" MaxWidth=\"72\" HorizontalAlignment=\"Center\" />" + (menu is null ? "" : "<TextBlock Text=\"▼\" FontSize=\"8\" VerticalAlignment=\"Center\" />") + "</StackPanel></StackPanel>";
        var flyout = menu is null
            ? ""
            : $"<Button.Flyout><MenuFlyout Placement=\"Bottom\">{string.Join("\n", menu.Elements().Select(item => MenuNode(item, typeof(MainViewModel))))}</MenuFlyout></Button.Flyout>";
        if (menu is not null)
            tag = "controls:CadRibbonDropDownButton";
        return
            $"<{tag}{attrs} Width=\"{size}\" Height=\"{size}\" Padding=\"3\" Margin=\"2\" ToolTip.Tip=\"{E(label)}\" AutomationProperties.Name=\"{E(label)}\">{flyout}{body}</{tag}>";
    }
    if (tag == "Border" && !node.HasElements)
        return "<Border Width=\"1\" Margin=\"10,2\" Background=\"{DynamicResource MaterialBodyLightBrush}\" Opacity=\"0.3\" />";
    var children = string.Join("\n", node.Elements().Select(RibbonNode));
    if (children.Length == 0)
        return "";
    if (tag is "StackPanel" or "WrapPanel")
    {
        var orientation = node.Attribute("Orientation")?.Value ?? (tag == "WrapPanel" ? "Horizontal" : "Vertical");
        var width = node.Attribute("Width")?.Value;
        var vis = VisibilityAttribute(node, typeof(MainViewModel));
        return $"<{tag} Orientation=\"{orientation}\"" + (width is null ? "" : $" Width=\"{E(width)}\"") + vis + $" Margin=\"2\">{children}</{tag}>";
    }
    return children;
}
var viewFiles = Directory.EnumerateFiles(Path.Combine(repo, "Direct2dCad.wpf", "Views"), "*.xaml", SearchOption.AllDirectories)
    .Order(StringComparer.Ordinal)
    .ToList();
// KnownViews.cs maps these models to hand-written views before GeneratedViews is consulted.
var knownViewModels = Regex.Matches(File.ReadAllText(Path.Combine(hostSource, "KnownViews.cs")), @"([\w.]+)\s+vm\s*=>")
    .Select(m => m.Groups[1].Value.Split('.')[^1])
    .ToHashSet(StringComparer.Ordinal);
var handWrittenSources = string.Join("\n", Directory.EnumerateFiles(hostSource, "*", SearchOption.AllDirectories)
    .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
    .Where(
        f => Path.GetRelativePath(hostSource, f).Split(Path.DirectorySeparatorChar) is var parts
            && parts[0] is not ("bin" or "obj")
            && !(parts.Length > 1 && parts[0] == "Views" && parts[1] == "Generated")
            && Path.GetFileName(f) != "GeneratedViews.cs")
    .Order(StringComparer.Ordinal).Select(File.ReadAllText));
bool ReferencedByName(string view) => Regex.IsMatch(handWrittenSources, $@"(?:Generated\.|\b\w+:){view}\b");
// WPF has no OLE view of its own: EntityPropertiesToolboxView shows an OLE object through the view its template names
// (ImagePropertyView). The OLE form is that view for the OLE model, so it keeps per-row IsEditable and the Locked
// checkbox that unlocks a locked object. A hand-built list here had disabled the whole form, lock included.
var oleFile = Path.Combine(client, "OleObjectPropertyView.xml");
var oleModel = typeof(Direct2dCad.ViewModels.Toolboxes.EntityProperty.OleObjectPropertyViewModel).Name;
var oleView = XDocument.Load(Path.Combine(repo, "Direct2dCad.wpf", "Views", "Toolboxes", "EntityPropertiesToolboxView.xaml")).Descendants()
    .Single(e => e.Name.LocalName == "DataTemplate" && ((string?)e.Attribute("DataType"))?.EndsWith(":" + oleModel + "}", StringComparison.Ordinal) == true)
    .Elements().Single().Name.LocalName;
var oleRoot = XDocument.Load(viewFiles.Single(f => Path.GetFileNameWithoutExtension(f) == oleView)).Root!;
var oleDesign = oleRoot.Attributes().Single(a => a.Name.LocalName == "DataContext");
oleDesign.Value = Regex.Replace(oleDesign.Value, @"(Type=\w+:)\w+", "${1}" + oleModel);
new XDocument(oleRoot).Save(oleFile);
viewFiles.Add(oleFile);
var layoutFile = Path.Combine(client, "LayoutOptions.source.xml");
var layoutModel = typeof(Direct2dCad.ViewModels.Layouts.LayoutWorkspaceViewModel);
var layoutRoot = new XElement("UserControl", new XAttribute("DataContext", "{d:DesignInstance Type=layout:LayoutWorkspaceViewModel}"));
// The WPF editor tab's layout panels label these properties; the last use of a binding there names it here.
var layoutLabels = new Dictionary<string, string>(StringComparer.Ordinal);
foreach (var layoutNode in XDocument.Load(Path.Combine(repo, "Direct2dCad.wpf", "Views", "EditorTabView.xaml")).Descendants()
    .Where(e => (string?)e.Attribute("DataContext") == "{Binding LayoutWorkspace}").SelectMany(e => e.DescendantsAndSelf()).Reverse())
{
    var boundPath = layoutNode.Attributes()
        .Where(a => a.Name.LocalName is "Text" or "IsChecked" or "SelectedColor" or "SelectedItem" or "Command")
        .Select(a => BindingPath(a.Value))
        .FirstOrDefault(p => p.Length > 0);
    if (boundPath is null)
        continue;
    var row = (string?)layoutNode.Attribute("Grid.Row") ?? "0";
    var text = new[]
    {
        (string?)layoutNode.Attribute("AutomationProperties.Name"),
        (string?)layoutNode.Attribute("ToolTip"),
        (string?)layoutNode.Attribute("Content"),
        layoutNode.Descendants().FirstOrDefault(d => d.Name.LocalName == "TextBlock")?.Attribute("Text")?.Value,
        layoutNode.Parent?.Name.LocalName == "Grid"
            ? layoutNode.Parent.Elements().FirstOrDefault(n => n.Name.LocalName == "TextBlock" && ((string?)n.Attribute("Grid.Row") ?? "0") == row)?.Attribute(
                "Text")?.Value
            : null,
        layoutNode.Ancestors().FirstOrDefault(a => a.Name.LocalName == "GroupBox")?.Attribute("Header")?.Value }.FirstOrDefault(
            t => t?.Contains("LangKeys.") == true);
    if (text is not null)
        layoutLabels.TryAdd(boundPath, text);
}
// Give distinct localized labels to controls whose WPF host only used shared section headings.
layoutLabels["IsSettingsOpen"] = "{I18N {x:Static r:LangKeys.ShowLayoutSettings}}";
layoutLabels["ToggleSettingsCommand"] = "{I18N {x:Static r:LangKeys.ToggleLayoutSettings}}";
layoutLabels["CurrentViewport"] = "{I18N {x:Static r:LangKeys.CurrentViewport}}";
layoutLabels["SelectedViewport"] = "{I18N {x:Static r:LangKeys.SelectedViewport}}";
XElement LayoutField(string tag, params XAttribute[] attributes)
{
    var element = new XElement(tag, attributes);
    var bound = attributes.Select(a => BindingPath(a.Value)).LastOrDefault(p => p.Length > 0);
    if (bound is not null && layoutLabels.TryGetValue(bound, out var label))
        element.Add(new XAttribute("AutomationProperties.Name", label));
    return element;
}
foreach (var property in layoutModel.GetProperties())
{
    var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
    var tag = typeof(System.Windows.Input.ICommand).IsAssignableFrom(type)
        ? "Button"
        : type == typeof(bool)
            ? "CheckBox"
            : type == typeof(string) || type.IsPrimitive ? "TextBox" : type.FullName == "Direct2dCad.Db.Cad.CadColor" ? "ColorPicker" : "";
    if (tag.Length == 0 || property.SetMethod?.IsPublic != true && tag != "Button")
        continue;
    var attr = tag switch { "Button" => "Command", "CheckBox" => "IsChecked", "ColorPicker" => "SelectedColor", _ => "Text" };
    layoutRoot.Add(LayoutField(tag, new XAttribute(attr, "{Binding " + property.Name + "}")));
}
layoutRoot.Add(
    LayoutField("ComboBox", new XAttribute("ItemsSource", "{Binding CurrentViewportOptions}"), new XAttribute("SelectedItem", "{Binding CurrentViewport}")));
layoutRoot.Add(LayoutField("ComboBox", new XAttribute("ItemsSource", "{Binding Viewports}"), new XAttribute("SelectedItem", "{Binding SelectedViewport}")));
layoutRoot.Add(new XElement("TextBlock", new XAttribute("Text", "{Binding ValidationError}")));
new XDocument(layoutRoot).Save(layoutFile);
viewFiles.Add(layoutFile);
foreach (var file in viewFiles)
{
    var root = XDocument.Load(file).Root!;
    var design = root.Attributes().FirstOrDefault(a => a.Name.LocalName == "DataContext")?.Value;
    var name = file == layoutFile ? "LayoutOptionsView" : Path.GetFileNameWithoutExtension(file);
    var match = Regex.Match(design ?? "", @"Type=(\w+):([\w]+)");
    var inferred = name is "CadEditParametersView" or "CadAnnotationParametersView"
        ? "CadDocumentViewModel"
        : name == "LayoutOptionsView" ? "LayoutWorkspaceViewModel" : name + "Model";
    var model = types.FirstOrDefault(t => t.Name == (match.Success ? match.Groups[2].Value : inferred));
    if (model is null || model.IsAbstract)
        continue;
    if (name == "DrawingRecoveryToolboxView")
        continue;
    if (name is "CadDocumentView" or "EditorTabView" or "UserSettingsView" or "EntityPropertiesToolboxView")
        continue;
    // A view whose model KnownViews handles, or that follows another view of the same model, is never
    // dispatched: it is generated only when the host names it directly.
    var dispatched = !knownViewModels.Contains(model.Name) && !generated.ContainsKey(model);
    if (!dispatched && !ReferencedByName(name))
        continue;
    namespaces.Clear();
    var ribbon = name == "MainRibbonView";
    // A view that binds IsEditable on parts of itself rather than on its root panel keeps its other parts usable
    // when its model is not editable (the lock of a locked entity): its rows take their WPF ancestors' IsEnabled.
    // Views that never bind it are disabled as a whole.
    var rootPanel = root.Elements().FirstOrDefault(e => !e.Name.LocalName.Contains('.'));
    var enabledScopes = model.GetProperty("IsEditable") is not null &&
                        BindingPath((string?)rootPanel?.Attribute("IsEnabled")) != "IsEditable" &&
                        root.Descendants().Any(e => BindingPath((string?)e.Attribute("IsEnabled")) == "IsEditable");
    var editableAtRoot = model.GetProperty("IsEditable") is not null && !enabledScopes;
    var editable = editableAtRoot
        ? " IsEnabled=\"{Binding IsEditable}\""
        : name == "CadAnnotationParametersView" ? " IsEnabled=\"{Binding CanEditDimensionParameters}\"" : "";
    var propertyForm = name.EndsWith("PropertyView", StringComparison.Ordinal);
    var deferTextCommit = propertyForm || name is "CadAnnotationParametersView" or "CadEditParametersView";
    var content = ribbon
        ? "<TabControl Height=\"150\" TabStripPlacement=\"Bottom\" Classes=\"ribbon\" SelectedIndex=\"{Binding TabControlSelectedIndex, Mode=TwoWay}\">"
            + string.Join(
                "\n",
                root.Descendants()
                    .Where(e => e.Name.LocalName == "TabItem")
                    .Select(
                        tab =>
                            $"<TabItem Header=\"{E(Label(tab, "Tools"))}\"{VisibilityAttribute(tab, typeof(MainViewModel))}><ScrollViewer HorizontalScrollBarVisibility=\"Auto\" VerticalScrollBarVisibility=\"Disabled\" AllowAutoHide=\"False\">{RibbonNode(tab)}</ScrollViewer></TabItem>"))
            + "</TabControl>"
        : $"<ScrollViewer><StackPanel Spacing=\"4\" Margin=\"12,8\"{editable}>{Controls(root, model, false, deferTextCommit, enabledScopes, editableAtRoot)}</StackPanel></ScrollViewer>";
    foreach (var hint in root.Descendants().Where(IsMultipleValuesHint).Where(hint => !placedHints.Contains(hint)))
        audit.Add($"{name}: multiple-values hint without an editor {(string?)hint.Attribute("Visibility")}");
    if (propertyForm)
        content = content.Replace("Spacing=\"4\"", "Spacing=\"2\"")
            .Replace("Margin=\"0,3\"", "Margin=\"0,1\"")
            .Replace("Margin=\"0,4,0,8\"", "Margin=\"0,0,0,6\"");
    var propertyClass = propertyForm ? " Classes=\"cadProperties\"" : "";
    // The WPF view's own id (EditParametersSurface, ...) names the generated view too.
    var rootAutomation = (string?)root.Attribute("AutomationProperties.AutomationId");
    var rootId = rootAutomation is null || rootAutomation.StartsWith('{') ? "" : $" AutomationProperties.AutomationId=\"{E(rootAutomation)}\"";
    Directory.CreateDirectory(Path.Combine(client, "Views", "Generated"));
    var declarations = string.Join(" ", namespaces.Select(p => $"xmlns:{p.Value}=\"{p.Key}\""));
    var convNs = content.Contains("conv:", StringComparison.Ordinal) ? " xmlns:conv=\"using:Avalonia.Data.Converters\"" : "";
    Write(
        Path.Combine(client, "Views", "Generated", name + ".axaml"),
        $"<UserControl xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:vm=\"clr-namespace:{model.Namespace};assembly=Direct2dCad.ViewModels\" xmlns:local=\"clr-namespace:Direct2dCad.Avalonia\" xmlns:controls=\"clr-namespace:Direct2dCad.Avalonia.Controls\"{convNs} {declarations}{propertyClass}{rootId} x:Class=\"Direct2dCad.Avalonia.Views.Generated.{name}\" x:DataType=\"vm:{model.Name}\" x:CompileBindings=\"True\">\n{content}\n</UserControl>");
    Write(
        Path.Combine(client, "Views", "Generated", name + ".axaml.cs"),
        $"// Generated by Direct2dCad.Avalonia.Generate from {Path.GetRelativePath(file == oleFile || file == layoutFile ? outputRoot : repo, file).Replace('\\', '/')}.\nnamespace Direct2dCad.Avalonia.Views.Generated;\npublic partial class {name} : global::Avalonia.Controls.UserControl {{ public {name}() {{ InitializeComponent(); }} }}\n");
    if (dispatched)
        generated.Add(model, name);
}
var editorMenuSource = XDocument.Load(Path.Combine(repo, "Direct2dCad.wpf", "Views", "EditorTabView.xaml"))
    .Descendants()
    .Single(element => element.Name.LocalName == "ContextMenu");
string? MenuGesture(XElement node)
{
    var raw = node.Attribute("InputGestureText")?.Value;
    if (!string.IsNullOrWhiteSpace(raw))
    {
        if (raw.StartsWith("{x:Static", StringComparison.Ordinal))
        {
            raw = Regex.Match(raw, @"\.(\w+)\}") is { Success: true } m
                ? m.Groups[1].Value switch
                {
                    "NewGesture" => Direct2dCad.ViewModels.Services.Input.CadShortcuts.NewGesture,
                    "OpenGesture" => Direct2dCad.ViewModels.Services.Input.CadShortcuts.OpenGesture,
                    "SaveGesture" => Direct2dCad.ViewModels.Services.Input.CadShortcuts.SaveGesture,
                    "SaveAsGesture" => Direct2dCad.ViewModels.Services.Input.CadShortcuts.SaveAsGesture,
                    "PrintGesture" => Direct2dCad.ViewModels.Services.Input.CadShortcuts.PrintGesture,
                    _ => null
                }
                : null;
        }
        return raw switch
        {
            "Esc" => "Escape",
            "Del" => "Delete",
            "Backspace" => "Back",
            _ => raw
        };
    }
    return BindingPath(node.Attribute("Command")?.Value) switch
    {
        "NewCommand" => "Ctrl+N",
        "OpenFileCommand" => "Ctrl+O",
        "CurrentEditorTabViewModel.SaveFileCommand" => "Ctrl+S",
        "CurrentEditorTabViewModel.SaveAsFileCommand" => "Ctrl+Shift+S",
        "CurrentEditorTabViewModel.PrintCommand" => "Ctrl+P",
        _ => null
    };
}
string MenuNode(XElement node, Type model)
{
    if (node.Name.LocalName == "Separator")
        return "<Separator />";
    if (node.Name.LocalName != "MenuItem")
        return "";
    var attrs = new StringBuilder($" Header=\"{E(Label(node, ""))}\"");
    if (MenuGesture(node) is { Length: > 0 } gesture)
        attrs.Append($" InputGesture=\"{E(gesture)}\"");
    attrs.Append(VisibilityAttribute(node, model));
    foreach (var name in new[] { "Command", "CommandParameter", "IsEnabled" })
    {
        if (node.Attribute(name) is not { } attr)
            continue;
        if (attr.Value.StartsWith("{Binding"))
        {
            var path = BindingPath(attr.Value);
            if (Property(model, path) is null)
                throw new InvalidOperationException($"Unresolved menu binding: {path}");
            attrs.Append($" {name}=\"{{Binding {path}}}\"");
        }
        else
            attrs.Append($" {name}=\"{E(attr.Value)}\"");
    }
    var hint = BindingPath(node.Attribute("ToolTip")?.Value);
    if (Property(model, hint) is not null)
        attrs.Append($" ToolTip.Tip=\"{{Binding {hint}}}\"");
    if (node.Attributes().FirstOrDefault(attr => attr.Name.LocalName == "AutomationProperties.AutomationId") is { } id)
        attrs.Append($" AutomationProperties.AutomationId=\"{E(id.Value)}\"");
    var iconSource = node.Elements().FirstOrDefault(element => element.Name.LocalName == "MenuItem.Icon");
    var icon = iconSource is null ? "" : Icon(iconSource);
    return $"<MenuItem{attrs}>"
        + (icon.Length == 0 ? "" : "<MenuItem.Icon>" + icon + "</MenuItem.Icon>")
        + string.Join("\n", node.Elements().Select(item => MenuNode(item, model)))
        + "</MenuItem>";
}
var editorMenuBody = string.Join("\n", editorMenuSource.Elements().Select(item => MenuNode(item, typeof(EditorTabViewModel))));
var editorMenuConvNs = editorMenuBody.Contains("conv:", StringComparison.Ordinal) ? " xmlns:conv=\"using:Avalonia.Data.Converters\"" : "";
Write(
    Path.Combine(client, "Views", "Generated", "EditorContextMenu.axaml"),
    $"<ContextMenu xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:vm=\"clr-namespace:Direct2dCad.ViewModels;assembly=Direct2dCad.ViewModels\" xmlns:local=\"clr-namespace:Direct2dCad.Avalonia\"{editorMenuConvNs} Classes=\"cadCanvasMenu\" x:Class=\"Direct2dCad.Avalonia.Views.Generated.EditorContextMenu\" x:DataType=\"vm:EditorTabViewModel\" x:CompileBindings=\"True\">\n{editorMenuBody}\n</ContextMenu>");
var sourceMenuCommandCount = editorMenuSource.Descendants().Count(element => element.Name.LocalName == "MenuItem" && element.Attribute("Command") is not null);
Write(
    Path.Combine(client, "Views", "Generated", "EditorContextMenu.axaml.cs"),
    $"// Generated from the WPF editor menu. All bindings are compiled.\nnamespace Direct2dCad.Avalonia.Views.Generated;\npublic partial class EditorContextMenu : global::Avalonia.Controls.ContextMenu {{ protected override global::System.Type StyleKeyOverride => typeof(global::Avalonia.Controls.ContextMenu); public const int SourceCommandCount = {sourceMenuCommandCount}; public EditorContextMenu() {{ InitializeComponent(); }} }}\n");
var mapping = string.Join("\n", generated.Select(p => $"        {TypeName(p.Key)} vm => new Views.Generated.{p.Value} {{ DataContext = vm }},"));
Write(
    Path.Combine(client, "GeneratedViews.cs"),
    "// Generated at development time. Static dispatch is NativeAOT safe.\nusing Avalonia.Controls;\nnamespace Direct2dCad.Avalonia;\ninternal static class GeneratedViews { public static Control? Create(object? model) => model switch {\n" + mapping + "\n        _ => null\n    }; }\n");

var localizedEnums = enumTypes.Concat(new[] { typeof(Direct2dCad.ViewModels.Enums.ViewModelCadUnit) }).Distinct();
var enumLabels = localizedEnums.SelectMany(
    type => type.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(
            field =>
                $"{TypeName(type)}.{field.Name} => \"{field.CustomAttributes.FirstOrDefault(attribute => attribute.AttributeType.Name == "LocalizedDescriptionAttribute")?.ConstructorArguments.FirstOrDefault().Value ?? field.Name}\","));
Write(
    Path.Combine(client, "CadEnumLabelData.cs"),
    "namespace Direct2dCad.Avalonia; internal static class CadEnumLabelData { public static string Key(object? value) => value switch {\n"
        + string.Join(
            "\n",
            enumLabels.Append(
                "Direct2dCad.Client.Common.Settings.CadRadialMenuAction action => Direct2dCad.Client.Common.Settings.CadRadialMenuActionCatalog.GetResourceKey(action),"))
        + "\n_ => value?.ToString() ?? \"\" }; }");
Write(
    Path.Combine(client, "EnumValues.cs"),
    "namespace Direct2dCad.Avalonia;\npublic static class EnumValues {\n"
        + string.Join("\n", enumTypes.Select(t => $"public static {TypeName(t)}[] {t.Name} {{ get; }} = System.Enum.GetValues<{TypeName(t)}>();"))
        + "\n}\n");
var distinctAudit = audit.Distinct().ToArray();
Write(Path.Combine(client, "view-generation-audit.txt"), string.Join("\n", distinctAudit));
// Views that are no longer generated are deleted, so a dead view cannot linger in the client.
foreach (var stale in Directory.EnumerateFiles(Path.Combine(client, "Views", "Generated")).Where(f => !written.Contains(Path.GetFullPath(f))))
    File.Delete(stale);
Console.WriteLine($"Generated {generated.Count} typed views. {distinctAudit.Length} items require review.");
if (distinctAudit.Length > 0)
{
    foreach (var item in distinctAudit)
        Console.Error.WriteLine("AUDIT: " + item);
    Environment.ExitCode = 1;
}






