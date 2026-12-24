using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Source checks that the Avalonia host presents what the WPF host does. The Avalonia project has no test project
/// of its own; its behaviour is exercised end to end by its headless smoke run (--smoke-test-headless).
/// </summary>
public sealed class AvaloniaParityReviewTests
{
    private static readonly string[] InputTags = ["TextBox", "ComboBox", "CheckBox", "CadPropertyNumberBox", "ColorPicker", "DataGrid", "ListBox", "ToggleButton", "NumericUpDown"];
    private static readonly XName ClassName = XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml");
    private static readonly XName ElementName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");

    [Fact]
    public void EveryGeneratedFormInputHasAnAccessibleName()
    {
        var inputs = GeneratedViews().SelectMany(view => view.Root.Descendants().Where(e => InputTags.Contains(e.Name.LocalName))
            .Select(input => (view.Name, Input: input))).ToArray();
        Assert.True(inputs.Length > 250, $"Only {inputs.Length} generated inputs were found.");
        var unnamed = inputs.Where(entry => string.IsNullOrWhiteSpace((string?)entry.Input.Attribute("AutomationProperties.Name")))
            .Select(entry => $"{entry.Name}: {entry.Input.Name.LocalName} {(string?)entry.Input.Attribute("AutomationProperties.AutomationId")}").ToArray();
        Assert.True(unnamed.Length == 0, "Generated inputs without AutomationProperties.Name:\n" + string.Join("\n", unnamed));
    }

    [Fact]
    public void GeneratedLabelsAreLocalizedRatherThanPropertyNames()
    {
        // Axis letters, the column index, the WPF "ID" label and the paper template names are literal in WPF too.
        static bool Literal(string value) => value is "X" or "Y" or "#" or "ID" or "▾" or "▼" or "LT" || Regex.IsMatch(value, @"^(A\d|Letter)\b");
        var raw = GeneratedViews().SelectMany(view => view.Root.DescendantsAndSelf().SelectMany(e => e.Attributes())
                .Where(a => a.Name.LocalName is "Text" or "Content" or "Header" or "ToolTip.Tip" or "PlaceholderText" or "AutomationProperties.Name")
                .Where(a => !a.Value.StartsWith('{') && !Literal(a.Value))
                .Select(a => $"{view.Name}: {a.Name.LocalName}=\"{a.Value}\"")).ToArray();
        Assert.True(raw.Length == 0, "Unlocalized generated labels:\n" + string.Join("\n", raw));
        Assert.Equal("", File.ReadAllText(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "view-generation-audit.txt")).Trim());
    }

    [Fact]
    public void EveryEntityFormKeepsItsLockUsableWhileTheRestIsReadOnly()
    {
        // WPF shows an OLE object through ImagePropertyView, lock included. The generated OLE form was a hand-built
        // list without a lock whose root bound IsEditable, so a locked OLE object could not be unlocked in Avalonia.
        string[] expected =
        [
            "ArcPropertyView", "BlockReferencePropertyView", "CirclePropertyView", "CommonEntityPropertyView", "EllipsePropertyView",
            "ImagePropertyView", "LinePropertyView", "MultiEntityPropertyView", "OleObjectPropertyView", "PolylinePropertyView",
            "RectanglePropertyView", "SplinePropertyView", "TextPropertyView"
        ];
        var forms = GeneratedViews().Where(view => expected.Contains(view.Name)).ToArray();
        Assert.Equal(expected.Length, forms.Length);
        foreach (var (name, root) in forms)
        {
            var lockId = name == "MultiEntityPropertyView" ? "MultiEntityLockedCheckBox" : "EntityLockedCheckBox";
            var lockBox = root.Descendants().SingleOrDefault(e => (string?)e.Attribute("AutomationProperties.AutomationId") == lockId);
            Assert.True(lockBox is not null, $"{name} has no Locked checkbox.");
            Assert.Equal(name == "MultiEntityPropertyView" ? "{Binding CanChangeLock}" : "{Binding CanChangeEntityLock}", (string?)lockBox.Attribute("IsEnabled"));
            Assert.True(!lockBox.Ancestors().Any(EditableScope), $"{name}: the Locked checkbox follows IsEditable, so a locked entity stays locked.");
            var unscoped = root.Descendants().Where(e => InputTags.Contains(e.Name.LocalName) && e != lockBox &&
                    (string?)e.Attribute("IsReadOnly") != "True" && !e.AncestorsAndSelf().Any(EditableScope))
                .Select(e => $"{e.Name.LocalName} {(string?)e.Attribute("AutomationProperties.Name")}").ToArray();
            Assert.True(unscoped.Length == 0, $"{name}: editable while read-only: {string.Join(", ", unscoped)}");
        }

        static bool EditableScope(XElement element) => (string?)element.Attribute("IsEnabled") == "{Binding IsEditable}";
    }

    [Fact]
    public void MultiSelectionFormShowsEveryWpfMultipleValuesHint()
    {
        // A mixed-colour selection showed the first entity's colour as if every entity had it: the generator dropped
        // the WPF "Multiple values" lines.
        var wpf = XElement.Load(Path.Combine(Root(), "Direct2dCad.wpf", "Views", "Toolboxes", "EntityProperty", "MultiEntityPropertyView.xaml"));
        var wpfFlags = wpf.Descendants().Where(e => e.Name.LocalName == "TextBlock" && ((string?)e.Attribute("Text"))?.Contains("LangKeys.MultipleValues") == true)
            .Select(e => Regex.Match((string?)e.Attribute("Visibility") ?? "", @"\{Binding (\w+)").Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(8, wpfFlags.Length);
        Assert.All(wpfFlags, flag => Assert.StartsWith("HasMixed", flag));

        var view = GeneratedViews().Single(entry => entry.Name == "MultiEntityPropertyView").Root;
        var hints = view.Descendants().Where(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "{local:Loc MultipleValues}").ToArray();
        Assert.Equal(wpfFlags, hints.Select(e => Regex.Match((string?)e.Attribute("IsVisible") ?? "", @"^\{Binding (\w+)\}$").Groups[1].Value)
            .Order(StringComparer.Ordinal));
        // Each sits right above the editor it describes, as in WPF.
        Assert.All(hints, hint => Assert.Contains(hint.ElementsAfterSelf().FirstOrDefault()?.DescendantsAndSelf() ?? [],
            e => InputTags.Contains(e.Name.LocalName)));
    }

    [Fact]
    public void TerminalOutputCopiesItsSelectedLinesLikeWpf()
    {
        // WPF copies the selected output lines on Ctrl+C; the Avalonia output list had no copy at all. The headless smoke
        // run presses Ctrl+C on the real view.
        const string line = "$\"{entry.Timestamp:HH:mm:ss} {entry.Text}\"";
        var wpf = Source("Direct2dCad.wpf", "Views", "Toolboxes", "CommandLineToolboxView.xaml.cs");
        Assert.Contains("OutputList.KeyDown += OnOutputListKeyDown;", wpf);
        Assert.Contains(line, wpf);
        var avalonia = Source("Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "TerminalView.axaml.cs");
        Assert.Matches(@"Output\.AddHandler\(KeyDownEvent,\s*CopyOutput", avalonia);
        Assert.Matches(@"e\.Key != Key\.C \|\| e\.KeyModifiers != KeyModifiers\.Control", avalonia);
        Assert.Contains(line, avalonia);
    }

    [Fact]
    public void EveryGeneratedViewIsReachable()
    {
        var client = Path.Combine(Root(), "Direct2dCad.Avalonia.UI");
        var known = Regex.Matches(File.ReadAllText(Path.Combine(client, "KnownViews.cs")), @"([\w.]+)\s+vm\s*=>")
            .Select(m => m.Groups[1].Value.Split('.')[^1]).ToHashSet(StringComparer.Ordinal);
        var dispatched = Regex.Matches(File.ReadAllText(Path.Combine(client, "GeneratedViews.cs")), @"([\w.]+)\s+vm\s*=>\s*new Views\.Generated\.(\w+)")
            .Select(m => (Model: m.Groups[1].Value.Split('.')[^1], View: m.Groups[2].Value)).ToArray();
        var shadowed = dispatched.Where(entry => known.Contains(entry.Model)).Select(entry => entry.View).ToArray();
        Assert.True(shadowed.Length == 0, "Generated views KnownViews handles first: " + string.Join(", ", shadowed));

        var handWritten = string.Join("\n", HandWrittenAvaloniaSources().Select(entry => entry.Text));
        var unused = GeneratedViews().Select(view => view.Name)
            .Where(name => !dispatched.Any(entry => entry.View == name) && !Regex.IsMatch(handWritten, $@"(?:Generated\.|\b\w+:){name}\b")).ToArray();
        Assert.True(unused.Length == 0, "Generated views nothing uses: " + string.Join(", ", unused));
    }

    [Fact]
    public void StatusBarShowsTheStepPromptAndInputErrorLikeWpf()
    {
        var window = XElement.Load(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "MainView.axaml"));
        var step = window.Descendants().Single(e => (string?)e.Attribute(ElementName) == "StepText");
        Assert.Contains(step.Elements(), e => (string?)e.Attribute(ElementName) == "StepError");
        Assert.Contains(step.Elements(), e => (string?)e.Attribute(ElementName) == "StepPrompt");
        var code = Source("Direct2dCad.Avalonia.UI", "MainView.axaml.cs");
        Assert.Matches(@"StepError\.Text\s*=\s*_statusDocument\?\.StepInputError", code);
        Assert.Matches(@"StepPrompt\.Text\s*=\s*_statusDocument\?\.CurrentStepPrompt", code);
        Assert.Matches(@"showStep\s*=.*HasActiveDrawingTool.*IsGripEditing.*IsPastePreviewActive", code);
        Assert.Contains("StepPrompt.IsVisible = showStep", code);
        // Like the WPF 20 px row, the line is always laid out so a tool change does not resize the canvas.
        Assert.Null(step.Attribute("IsVisible"));
        Assert.NotNull(step.Attribute("Height"));
    }

    [Fact]
    public void BothHostsRunTheSharedRecoveryStartup()
    {
        Assert.Contains("_model.ShowRecoveryAtStartup();", Source("Direct2dCad.Avalonia.UI", "MainView.axaml.cs"));
        Assert.Contains("_viewModel.ShowRecoveryAtStartup();", Source("Direct2dCad.wpf", "MainWindow.xaml.cs"));
    }

    [Fact]
    public void BothHostsCheckForUpdatesAtStartupAndFromTheHelpMenu()
    {
        Assert.Contains("_viewModel.CheckForUpdatesAtStartup();", Source("Direct2dCad.wpf", "MainWindow.xaml.cs"));
        Assert.Contains("Opened += (_, _) => _shell.OnHostOpened();", Source("Direct2dCad.Avalonia", "MainWindow.axaml.cs"));
        Assert.Contains("_model.CheckForUpdatesAtStartup();", Source("Direct2dCad.Avalonia.UI", "MainView.axaml.cs"));

        // The same menu, item and title-bar button, with the same automation ids, in both title bars.
        var wpf = XElement.Load(Path.Combine(Root(), "Direct2dCad.wpf", "MainWindow.xaml"));
        var avalonia = XElement.Load(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "MainView.axaml"));
        foreach (var window in new[] { wpf, avalonia })
        {
            XElement ById(string id) => Assert.Single(window.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);
            var help = ById("WindowHelpMenu");
            Assert.Contains("KeysMenuHelp", (string?)help.Attribute("Header"));
            var check = ById("HelpMenuCheckForUpdatesItem");
            Assert.Same(help, check.Parent);
            Assert.Equal("{Binding CheckForUpdatesCommand}", (string?)check.Attribute("Command"));
            Assert.Contains("CheckForUpdates}", (string?)check.Attribute("Header"));
            var update = ById("UpdateAvailableButton");
            Assert.Equal("{Binding OpenReleasePageCommand}", (string?)update.Attribute("Command"));
            Assert.Equal("{Binding AvailableUpdateToolTip}", (string?)update.Attribute("AutomationProperties.Name"));
        }
        Assert.Equal("{Binding HasAvailableUpdate}", (string?)avalonia.Descendants()
            .Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "UpdateAvailableButton").Attribute("IsVisible"));

        var setting = Assert.Single(GeneratedViews().Single(view => view.Name == "GeneralUserSettingsView").Root.Descendants(),
            e => e.Name.LocalName == "CheckBox" && (string?)e.Attribute("IsChecked") == "{Binding IsStartupUpdateCheckEnabled, Mode=TwoWay}");
        Assert.Equal("StartupUpdateCheckCheckBox", (string?)setting.Attribute("AutomationProperties.AutomationId"));
    }

    [Fact]
    public void DocumentTabsShowTheFilePathLikeWpf()
    {
        // WPF's tab shows EditorTabViewModel.ToolTip (the file's path, or the name of an unsaved drawing); the Avalonia
        // tab had no tooltip at all.
        Assert.Contains("{Binding Model.ToolTip}", Source("Direct2dCad.wpf", "MainWindow.xaml"));
        var code = Source("Direct2dCad.Avalonia.UI", "MainView.axaml.cs");
        Assert.Contains("ToolTip.SetTip(tab, document.ToolTip);", code);
        Assert.Matches(@"PropertyName == nameof\(EditorTabViewModel\.ToolTip\)\)\s*ToolTip\.SetTip\(tab, document\.ToolTip\);", code);
    }

    [Fact]
    public void DocumentTabMenuUsesTheSharedCloseCommands()
    {
        var menus = Source("Direct2dCad.Avalonia.UI", "MainView.Menus.cs");
        Assert.Contains("_model.CloseOtherEditorDocumentsCommand, document", menus);
        Assert.Contains("_model.CloseAllEditorDocumentsCommand", menus);
        Assert.DoesNotContain("CloseDocumentsAsync", menus);
    }

    [Fact]
    public void UnsavedDrawingsDialogShowsTitleMessagePathsAndSaveAll()
    {
        var dialogs = Source("Direct2dCad.Avalonia.UI", "Services", "DialogService.cs");
        foreach (var key in new[] { "UnsavedDocumentsTitle", "UnsavedDocumentsMessage", "UnsavedDocumentNoPath", "SaveAll", "UnsavedDocumentTitle", "UnsavedDocumentMessageFormat" })
            Assert.Contains($"T(\"{key}\")", dialogs);
        Assert.Contains("document.FilePath", dialogs);
    }

    [Fact]
    public void DxfUnitDialogIsLocalizedWithNothingChosen()
    {
        var dialogs = Source("Direct2dCad.Avalonia.UI", "Services", "DialogService.cs");
        var method = Regex.Match(dialogs, @"ChooseDxfSourceUnitAsync\(\)[\s\S]*?\n    }").Value;
        Assert.Contains("T(\"DxfSourceUnit\")", method);
        Assert.Contains("T(\"DxfUnitDescription\")", method);
        Assert.Contains("CadOptionText.WithSymbol", method);
        Assert.Contains("unit != CadUnit.Unitless", method);
        Assert.Contains("SelectedIndex = -1", method);
        Assert.DoesNotContain("CadUnit.Millimeter", method);
    }

    [Fact]
    public void ErrorDialogsAreKeptInTheMessagesPanel()
    {
        var dialogs = Source("Direct2dCad.Avalonia.UI", "Services", "DialogService.cs");
        Assert.Matches(@"ShowOrReplaceMessageDialogAsync\(string message[^\n]*\n\s*\{[\s\S]{0,200}messageLog\.Add\(message, CadMessageLevel\.Error", dialogs);
    }

    [Fact]
    public void RecoveryPanelSaysWhenThereIsNothingToRecover()
    {
        var view = XElement.Load(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "RecoveryView.axaml"));
        var hint = Assert.Single(view.Descendants(), e => (string?)e.Attribute("Text") == "{local:Loc NoRecoveryDrawings}");
        Assert.Equal("{Binding !Workspace.RecoveryEntries.Count}", (string?)hint.Attribute("IsVisible"));
        Assert.Equal("False", (string?)hint.Attribute("IsHitTestVisible"));
    }

    [Fact]
    public void AiPanelCanPasteAnImage()
    {
        var view = XElement.Load(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "AiView.axaml"));
        var paste = Assert.Single(view.Descendants(), e => e.Name.LocalName == "Button" && (string?)e.Attribute("Command") == "{Binding PasteFileCommand}");
        Assert.Equal("{local:Loc AiPasteImage}", (string?)paste.Attribute("ToolTip.Tip"));
        Assert.Contains(paste.Descendants(), e => (string?)e.Attribute("Kind") == "ContentPaste");
        Assert.Contains("\"ContentPaste\" =>", Source("Direct2dCad.Avalonia.UI", "CadIconData.cs"));
    }

    [Fact]
    public void AvaloniaReadsEveryWpfSettingsStoreUntilItSavesItsOwn()
    {
        var app = Source("Direct2dCad.Avalonia", "App.axaml.cs");
        foreach (var option in new[] { "UserSettingsFallbackPath", "WorkspaceSettingsFallbackPath", "ToolboxSettingsFallbackPath", "AiSettingsFallbackPath" })
            Assert.Matches(option + @" = settings\.IsOverridden \? null : SettingsPath\.Wpf", app);
    }

    [Fact]
    public void EveryCadIconNameHasGeneratedPathData()
    {
        // CadIcon draws nothing for a name missing from CadIconData, so the button shows only its tooltip. Names
        // come from the generator's commonIcons list, which the Search "select all results", Layers "set as
        // current" and fallback cursor badge icons were never added to.
        var ui = Path.Combine(Root(), "Direct2dCad.Avalonia.UI");
        var known = Regex.Matches(File.ReadAllText(Path.Combine(ui, "CadIconData.cs")), "^\"(\\w+)\" =>", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var sources = new[] { "Direct2dCad.Avalonia.UI", "Direct2dCad.Avalonia", "Direct2dCad.Browser" }
            .Select(project => Path.Combine(Root(), project))
            .Where(Directory.Exists)
            .SelectMany(project => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".axaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
                .Where(f => Path.GetRelativePath(project, f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj")));
        // An element (<controls:CadIcon ... />) or an initializer (new CadIcon { ... }), then its literal names.
        var used = sources.SelectMany(file => Regex.Matches(File.ReadAllText(file), @"<[\w:]*CadIcon\b[^>]*>|\bCadIcon\s*\{[^}]*\}")
                .SelectMany(icon => Regex.Matches(icon.Value, @"\b(?:On)?Kind\s*=\s*""(\w+)"""))
                .Select(m => (File: Path.GetFileName(file), Name: m.Groups[1].Value)))
            .ToArray();

        Assert.True(used.Length > 40, $"Only {used.Length} CadIcon names were found.");
        var missing = used.Where(u => !known.Contains(u.Name)).Select(u => $"{u.File}: {u.Name}").Distinct().ToArray();
        Assert.True(missing.Length == 0, "CadIcon names without path data (add them to commonIcons in the generator):\n" + string.Join("\n", missing));
    }

    [Fact]
    public void CurveEditPanelIsHostedOnceOverTheCanvasLikeWpf()
    {
        // WPF hosts the Offset/Trim/Fillet/... panel once, over the canvas; its properties toolbox hosts only the
        // annotation parameters. A second live copy in the Avalonia inspector also duplicated EditStepPrompt and
        // EditFeedback for UI automation.
        Assert.Contains("<local:CadEditParametersView", Source("Direct2dCad.wpf", "Views", "CadDocumentView.xaml"));
        Assert.DoesNotContain("CadEditParametersView", Source("Direct2dCad.wpf", "Views", "Toolboxes", "EntityPropertiesToolboxView.xaml"));

        var hosts = HandWrittenAvaloniaSources()
            .Where(file => !file.Path.StartsWith("Diagnostics", StringComparison.Ordinal))
            .SelectMany(file => Regex.Matches(file.Text, @"<\w+:CadEditParametersView\b|new\s+(?:[\w.]+\.)?CadEditParametersView\b").Select(_ => file.Path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Views", "EditorView.axaml") }, hosts);
        var editor = XElement.Load(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "Views", "EditorView.axaml"));
        var host = Assert.Single(editor.Descendants(), e => e.Name.LocalName == "CadEditParametersView").Parent!;
        Assert.Equal("EditHudHost", (string?)host.Attribute(ElementName));
        Assert.Equal("{Binding CadDocumentViewModel.HasEditHudSurface}", (string?)host.Attribute("IsVisible"));
    }

    [Fact]
    public void CurveEditPanelClicksReturnTheKeyboardToTheCanvasLikeWpf()
    {
        // WPF: every panel button and toggle raises RequestCanvasFocus and the document view focuses the canvas, so
        // Enter does not click the button again and single-key canvas shortcuts reach the canvas.
        var wpfPanel = XElement.Load(Path.Combine(Root(), "Direct2dCad.wpf", "Views", "CadEditParametersView.xaml"));
        var actions = wpfPanel.Descendants().Where(e => e.Name.LocalName is "Button" or "ToggleButton").ToArray();
        Assert.True(actions.Length >= 6, $"Only {actions.Length} WPF edit-panel actions were found.");
        Assert.All(actions, action => Assert.Equal("Action_OnClick", (string?)action.Attribute("Click")));
        Assert.Contains("RequestCanvasFocus?.Invoke", Source("Direct2dCad.wpf", "Views", "CadEditParametersView.xaml.cs"));
        Assert.Matches(@"EditParameters_OnRequestCanvasFocus\([^)]*\)\s*=>\s*cadCanvas\.Focus\(\)", Source("Direct2dCad.wpf", "Views", "CadDocumentView.xaml.cs"));

        // Avalonia: the canvas host catches the bubbling Click of every generated button and check box.
        var editor = Source("Direct2dCad.Avalonia.UI", "Views", "EditorView.axaml.cs");
        Assert.Matches(@"EditHudHost\.AddHandler\(Button\.ClickEvent,\s*EditHudClicked\)", editor);
        Assert.Matches(@"void EditHudClicked\([^)]*\)\s*\{[^}]*\bCanvas\.Focus\(\);", editor);
    }

    [Fact]
    public void StatusBarAndCurveEditPanelCarryEveryWpfAutomationId()
    {
        static HashSet<string> Ids(params string[] files) => files
            .SelectMany(file => Regex.Matches(Source(file.Split('/')), @"AutomationProperties\.AutomationId=""(\w+)""|SetAutomationId\([^,]+,\s*""(\w+)""\)"))
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToHashSet(StringComparer.Ordinal);

        // CloseViewSettingsButton included: the Avalonia details flyout has the close button of WPF's popup as well.
        var wpfStatus = Ids("Direct2dCad.wpf/Views/MainStatusBarView.xaml");
        Assert.True(wpfStatus.Count > 25, $"Only {wpfStatus.Count} WPF status bar ids were found.");
        Assert.Contains("CloseViewSettingsButton", wpfStatus);
        var statusMissing = wpfStatus
            .Except(Ids(
                "Direct2dCad.Avalonia.UI/MainView.axaml", "Direct2dCad.Avalonia.UI/Views/StatusControls.axaml",
                "Direct2dCad.Avalonia.UI/Views/StatusDetails.axaml"))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.True(statusMissing.Length == 0, "Status bar ids WPF sets but Avalonia lacks: " + string.Join(", ", statusMissing));

        var wpfEdit = Ids("Direct2dCad.wpf/Views/CadEditParametersView.xaml");
        Assert.Contains("EditAdvanceButton", wpfEdit);
        var editMissing = wpfEdit.Except(Ids("Direct2dCad.Avalonia.UI/Views/Generated/CadEditParametersView.axaml"))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.True(editMissing.Length == 0, "Edit panel ids WPF sets but Avalonia lacks: " + string.Join(", ", editMissing));
    }

    /// <summary>The Avalonia UI and host's own .cs and .axaml files, without build output and generated views.</summary>
    private static IEnumerable<(string Path, string Text)> HandWrittenAvaloniaSources()
    {
        return new[] { "Direct2dCad.Avalonia.UI", "Direct2dCad.Avalonia" }
            .Select(project => Path.Combine(Root(), project))
            .SelectMany(client => Directory.EnumerateFiles(client, "*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
                .Select(f => Path.GetRelativePath(client, f))
                .Where(f => f.Split(Path.DirectorySeparatorChar) is var parts && parts[0] is not ("bin" or "obj") &&
                    !(parts.Length > 1 && parts[0] == "Views" && parts[1] == "Generated") && Path.GetFileName(f) != "GeneratedViews.cs")
                .Order(StringComparer.Ordinal)
                .Select(f => (f, File.ReadAllText(Path.Combine(client, f)))));
    }

    private static IEnumerable<(string Name, XElement Root)> GeneratedViews() =>
        Directory.EnumerateFiles(Path.Combine(Root(), "Direct2dCad.Avalonia.UI", "Views", "Generated"), "*.axaml").Order(StringComparer.Ordinal)
            .Select(file => XElement.Load(file))
            .Select(root => (((string?)root.Attribute(ClassName) ?? "").Split('.')[^1], root));

    private static string Source(params string[] path) => File.ReadAllText(Path.Combine([Root(), .. path]));

    private static string Root()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("DIRECT2DCAD_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) && File.Exists(Path.Combine(configuredRoot, "Direct2dCad.slnx")))
            return Path.GetFullPath(configuredRoot);
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Direct2dCad.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Direct2dCad checkout for Avalonia parity checks.");
    }
}
