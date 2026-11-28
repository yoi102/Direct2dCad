using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Windows.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

// Snapshots of what the properties panel shows (panel type, then every public property in reflection
// order with its value) for each selection mode and entity kind. They were recorded on the code before
// EntityPropertiesToolboxViewModel.Refresh was split into panel builders, so any change in which panel is
// chosen, whether it is reused, or what it shows fails here. Set D2CAD_UPDATE_PROPERTY_SNAPSHOTS=1 to
// rewrite the files after an intended change.
public sealed class EntityPropertyPanelSnapshotReviewTests
{
    public static IEnumerable<object[]> ToolModes =>
    [
        [CadCanvasToolMode.Line], [CadCanvasToolMode.ArcThreePoint], [CadCanvasToolMode.ArcContinue],
        [CadCanvasToolMode.CircleCenterRadius], [CadCanvasToolMode.CircleThreePoint], [CadCanvasToolMode.EllipseCenter],
        [CadCanvasToolMode.EllipseArc], [CadCanvasToolMode.Rectangle], [CadCanvasToolMode.Polyline],
        [CadCanvasToolMode.Polygon], [CadCanvasToolMode.Spline], [CadCanvasToolMode.SplineCv], [CadCanvasToolMode.Text],
        [CadCanvasToolMode.Offset], [CadCanvasToolMode.Trim], [CadCanvasToolMode.DimAligned], [CadCanvasToolMode.SetOrigin]
    ];

    [Theory]
    [MemberData(nameof(CadEntityTestCases.All), MemberType = typeof(CadEntityTestCases))]
    public void TheSingleEntityPanelMatchesItsSnapshot(TestEntityKind kind) => WithInvariantCulture(() =>
    {
        using var context = new CadToolboxTestContext();
        var entity = CadEntityTestCases.Add(context.Document.CadEditor.Document, kind);
        context.Document.SelectEntities([entity.Id]);
        context.Properties.Attach(context.Document);
        AssertSnapshot("entity-" + kind, Describe(context.Properties.Entity));
    });

    [Theory]
    [MemberData(nameof(ToolModes))]
    public void TheDrawingToolPanelMatchesItsSnapshot(CadCanvasToolMode mode) => WithInvariantCulture(() =>
    {
        using var context = new CadToolboxTestContext();
        var line = context.Document.CadEditor.Document.AddLine(new(0, 0), new(10, 5));
        context.Document.SelectEntities([line.Id]);
        context.Properties.Attach(context.Document);
        var handled = context.Document.SetToolMode(mode).Handled;
        AssertSnapshot("tool-" + mode, "handled: " + handled + "\n" + Describe(context.Properties.Entity));
    });

    [Fact]
    public void MultiSelectionBlockDefinitionInsertionAndPastePanelsMatchTheirSnapshots() => WithInvariantCulture(() =>
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        var document = vm.CadEditor.Document;
        var line = CadEntityTestCases.Add(document, TestEntityKind.Line);
        var otherLine = document.AddLine(new(5, 5), new(25, 5));
        var circle = CadEntityTestCases.Add(document, TestEntityKind.Circle);
        var block = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        context.Properties.Attach(vm);
        var text = new StringBuilder();

        text.AppendLine("## nothing selected").AppendLine(Describe(context.Properties.Entity));
        vm.SelectEntities([line.Id, circle.Id]);
        text.AppendLine("## line and circle").AppendLine(Describe(context.Properties.Entity));
        vm.SelectEntities([line.Id, otherLine.Id]);
        text.AppendLine("## two lines").AppendLine(Describe(context.Properties.Entity));
        vm.SelectEntities([]);
        context.GetService<IPublisher<CadBlockDefinitionSelectionChangedMessage>>()
            .Publish(new CadBlockDefinitionSelectionChangedMessage(vm, block.DefinitionBlockId));
        text.AppendLine("## block definition").AppendLine(Describe(context.Properties.Entity));
        vm.SelectEntities([circle.Id]);
        text.AppendLine("## entity selection wins over the definition").AppendLine(Describe(context.Properties.Entity));
        vm.SelectEntities([]);
        context.GetService<IPublisher<CadBlockDefinitionSelectionChangedMessage>>()
            .Publish(new CadBlockDefinitionSelectionChangedMessage(vm, BlockId.ModelSpace));
        text.AppendLine("## system block definition").AppendLine(Describe(context.Properties.Entity));

        Assert.True(vm.BeginBlockInsertion(block.DefinitionBlockId).Handled);
        text.AppendLine("## block insertion").AppendLine(Describe(context.Properties.Entity));
        vm.SetToolMode(CadCanvasToolMode.Select);

        vm.SelectEntities([line.Id]);
        Assert.NotNull(vm.CopySelection());
        Assert.True(vm.BeginClipboardPastePreview().Handled);
        text.AppendLine("## paste preview").AppendLine(Describe(context.Properties.Entity));
        AssertSnapshot("selection-modes", text.ToString());
    });

    [Fact]
    public void PanelsAreReusedAndReplacedInTheSameStepsAsBefore() => WithInvariantCulture(() =>
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        var editor = vm.CadEditor;
        var line = CadEntityTestCases.Add(editor.Document, TestEntityKind.Line);
        var circle = CadEntityTestCases.Add(editor.Document, TestEntityKind.Circle);
        var text = new StringBuilder();
        var previous = context.Properties.Entity;
        void Step(string name)
        {
            var current = context.Properties.Entity;
            text.Append("## ").Append(name).Append(": ")
                .AppendLine(current is null ? "null" : ReferenceEquals(previous, current) ? "reused" : "new")
                .AppendLine(Describe(current));
            previous = current;
        }

        context.Properties.Attach(vm);
        Step("attach");
        vm.SelectEntities([line.Id]);
        Step("select line");
        context.Properties.Attach(vm);
        Step("attach again");
        ((EntityPropertyViewModel)context.Properties.Entity!).EntityName = "Renamed";
        context.Publish();
        Step("rename through the panel");
        editor.Undo();
        context.Publish();
        Step("undo the rename");
        vm.SelectEntities([circle.Id]);
        Step("select circle");
        vm.SelectEntities([line.Id, circle.Id]);
        Step("select both");
        vm.SelectEntities([circle.Id, line.Id]);
        Step("select both in the other order");
        context.Publish();
        Step("publish without changes");
        vm.SetToolMode(CadCanvasToolMode.Line);
        Step("line tool");
        context.Publish();
        Step("line tool publish");
        vm.SetToolMode(CadCanvasToolMode.Rectangle);
        Step("rectangle tool");
        vm.SetToolMode(CadCanvasToolMode.Select);
        Step("back to select");
        vm.SelectEntities([]);
        Step("clear selection");
        context.Properties.Attach(null);
        Step("detach");
        AssertSnapshot("reuse-sequence", text.ToString());
    });

    private static void WithInvariantCulture(Action action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    internal static string Describe(object? panel)
    {
        if (panel is null)
            return "panel: null";
        var text = new StringBuilder("panel: ").AppendLine(panel.GetType().Name);
        foreach (var property in panel.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
                continue;
            string value;
            try { value = Format(property.GetValue(panel), 0); }
            catch (TargetInvocationException exception) { value = "!" + exception.InnerException?.GetType().Name; }
            text.Append(property.Name).Append(" = ").AppendLine(value);
        }
        return text.ToString();
    }

    private static string Format(object? value, int depth) => value switch
    {
        null => "null",
        string text => "\"" + text.Replace("\r", "\\r").Replace("\n", "\\n") + "\"",
        ICommand => "<command>",
        CadDocumentViewModel => "<document>",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable items when depth == 0 => "[" + string.Join(", ", items.Cast<object?>().Select(item => Format(item, 1))) + "]",
        IEnumerable => "<collection>",
        _ => value.ToString() ?? ""
    };

    private static void AssertSnapshot(string name, string actual)
    {
        actual = actual.ReplaceLineEndings("\n");
        var path = Path.Combine(Root(), "Direct2dCad.ViewModels.Tests", "Snapshots", "EntityPropertyPanels", name + ".txt");
        if (Environment.GetEnvironmentVariable("D2CAD_UPDATE_PROPERTY_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual.ReplaceLineEndings("\r\n"));
            return;
        }
        Assert.True(File.Exists(path), "Missing snapshot " + path);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
    }

    private static string Root()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("DIRECT2DCAD_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) && File.Exists(Path.Combine(configuredRoot, "Direct2dCad.slnx")))
            return Path.GetFullPath(configuredRoot);
        // CI maps source paths to /_/, so locate the checkout from the test assembly instead of CallerFilePath.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Direct2dCad.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Direct2dCad checkout for property panel snapshots.");
    }
}
