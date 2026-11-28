using Direct2dCad.AI.Contracts;
using Direct2dCad.CommandLine;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Input;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Tools;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The shortcut semantics both desktop hosts now share through the view models.</summary>
public sealed class KeysShortcutReviewTests
{
    [Fact]
    public void HeldEnterNeverConfirmsButAFreshPressCompletesThePolyline()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        StartPolyline(vm);
        var held = vm.HandleShortcut(CadShortcutAction.Confirm, isRepeat: true);
        Assert.True(held.Handled);
        Assert.DoesNotContain(vm.CadEditor.Document.Entities.Values, entity => !entity.IsErased);
        Assert.True(vm.CanCompletePointSequence);
        Assert.True(vm.HandleShortcut(CadShortcutAction.Confirm, isRepeat: false).Handled);
        Assert.Single(vm.CadEditor.Document.Entities.Values, entity => !entity.IsErased);
    }

    [Fact]
    public void EnterWithNothingToConfirmIsStillConsumedByTheCanvasButNotAConfirmation()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        Assert.False(vm.TryConfirmInteraction(out _));
        Assert.True(vm.HandleShortcut(CadShortcutAction.Confirm, isRepeat: false).Handled);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        vm.SetToolMode(CadCanvasToolMode.Polyline);
        Assert.True(vm.TryConfirmInteraction(out _));
        Assert.NotEmpty(vm.StepInputError);
    }

    [Fact]
    public void HeldEscapeKeepsThePendingDrawingAndAFreshPressCancelsAfterTheHostGesture()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        StartPolyline(vm);
        var ended = 0;
        Assert.True(vm.HandleShortcut(CadShortcutAction.Cancel, isRepeat: true, () => ended++).Handled);
        Assert.Equal(CadCanvasToolMode.Polyline, vm.CadCanvasToolMode); Assert.Equal(0, ended);
        var cancel = vm.HandleShortcut(CadShortcutAction.Cancel, isRepeat: false, () => ended++);
        Assert.True(cancel.Handled); Assert.True(cancel.ReleaseMouseCapture);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode); Assert.Equal(1, ended);
    }

    [Fact]
    public void TabIsUnhandledWhenThereIsNothingToCycleSoFocusCanLeaveTheCanvas()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        Assert.False(vm.HandleShortcut(CadShortcutAction.NextSelection, isRepeat: false).Handled);
        Assert.False(vm.HandleShortcut(CadShortcutAction.PreviousSelection, isRepeat: false).Handled);
        vm.CadEditor.AddLine(new(0, 0), new(100, 0)); vm.CadEditor.AddLine(new(0, 0), new(100, 0.01));
        Click(vm, new(50, 0));
        Assert.NotEmpty(vm.CadEditor.Selection.EntityIds);
        var first = vm.CadEditor.Selection.EntityIds.ToArray();
        Assert.True(vm.HandleShortcut(CadShortcutAction.NextSelection, isRepeat: false).Handled);
        Assert.NotEqual(first, vm.CadEditor.Selection.EntityIds.ToArray());
        vm.SetToolMode(CadCanvasToolMode.Line);
        Assert.False(vm.HandleShortcut(CadShortcutAction.NextSelection, isRepeat: false).Handled);
    }

    [Fact]
    public void ReselectAppliesOnlyToCurveEditTools()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var line = vm.CadEditor.AddLine(default, new(100, 0)); vm.SelectEntities([line]);
        vm.SetToolMode(CadCanvasToolMode.Line);
        Assert.False(vm.HandleShortcut(CadShortcutAction.Reselect, isRepeat: false).Handled);
        Assert.Equal(CadCanvasToolMode.Line, vm.CadCanvasToolMode);
        vm.SetToolMode(CadCanvasToolMode.Select); vm.SelectEntities([line]);
        Assert.False(vm.HandleShortcut(CadShortcutAction.Reselect, isRepeat: false).Handled);
        Assert.Equal(line, Assert.Single(vm.CadEditor.Selection.EntityIds));
        vm.SetToolMode(CadCanvasToolMode.Offset); Assert.True(vm.IsCurveEditTool);
        Assert.Equal(line, Assert.Single(vm.CadEditor.Selection.EntityIds));
        Assert.True(vm.HandleShortcut(CadShortcutAction.Reselect, isRepeat: false).Handled);
        Assert.Empty(vm.CadEditor.Selection.EntityIds);
    }

    [Fact]
    public void CutCopiesAndDeletesOnlyWhatCouldBeCopied()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        Assert.True(vm.HandleShortcut(CadShortcutAction.Cut, isRepeat: false).Handled);
        var line = vm.CadEditor.AddLine(default, new(100, 0)); vm.SelectEntities([line]);
        Assert.True(vm.HandleShortcut(CadShortcutAction.Cut, isRepeat: false).Handled);
        Assert.True(vm.CadEditor.Document.GetEntity(line).IsErased);
        Assert.True(vm.HandleShortcut(CadShortcutAction.Paste, isRepeat: false).Handled);
        Assert.True(vm.IsPastePreviewActive);
        Assert.False(vm.HandleShortcut(CadShortcutAction.SendPrompt, isRepeat: false).Handled);
    }

    [Fact]
    public void DynamicInputKeysFollowTheSharedRules()
    {
        Assert.Equal(0, CadDocumentViewModel.NextDynamicInputField(-1, 3, backwards: false));
        Assert.Equal(2, CadDocumentViewModel.NextDynamicInputField(-1, 3, backwards: true));
        Assert.Equal(0, CadDocumentViewModel.NextDynamicInputField(2, 3, backwards: false));
        Assert.Equal(2, CadDocumentViewModel.NextDynamicInputField(0, 3, backwards: true));
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        Assert.Equal(CadDynamicInputKeyOutcome.NotHandled, vm.HandleDynamicInputShortcut(CadShortcutAction.NextField, false, true, false));
        Assert.Equal(CadDynamicInputKeyOutcome.NotHandled, vm.HandleDynamicInputShortcut(CadShortcutAction.NextSnapCandidate, false, true, true));
        vm.SetToolMode(CadCanvasToolMode.CircleCenterRadius);
        Click(vm, new(0, 0)); Assert.True(vm.HasDynamicInput);
        Assert.Equal(CadDynamicInputKeyOutcome.NotHandled, vm.HandleDynamicInputShortcut(CadShortcutAction.NextField, false, false, false));
        Assert.Equal(CadDynamicInputKeyOutcome.PreviousField, vm.HandleDynamicInputShortcut(CadShortcutAction.PreviousField, false, true, false));
        // From the canvas, Enter and Escape belong to the canvas.
        Assert.Equal(CadDynamicInputKeyOutcome.NotHandled, vm.HandleDynamicInputShortcut(CadShortcutAction.Confirm, false, true, false));
        Assert.Equal(CadDynamicInputKeyOutcome.NotHandled, vm.HandleDynamicInputShortcut(CadShortcutAction.Cancel, false, true, false));
        vm.DynamicInputFields.First().Text = "25";
        Assert.Equal(CadDynamicInputKeyOutcome.Handled, vm.HandleDynamicInputShortcut(CadShortcutAction.Confirm, true, true, true));
        Assert.DoesNotContain(vm.CadEditor.Document.Entities.Values, entity => !entity.IsErased);
        Assert.Equal(CadDynamicInputKeyOutcome.Handled, vm.HandleDynamicInputShortcut(CadShortcutAction.Cancel, true, true, true));
        Assert.Equal(CadDynamicInputKeyOutcome.CancelInteraction, vm.HandleDynamicInputShortcut(CadShortcutAction.Cancel, false, true, true));
        Assert.Equal(CadDynamicInputKeyOutcome.FocusCanvas, vm.HandleDynamicInputShortcut(CadShortcutAction.Confirm, false, true, true));
        Assert.Single(vm.CadEditor.Document.Entities.Values, entity => !entity.IsErased);
    }

    [Fact]
    public void TerminalEnterRunsTheTypedTextUnlessASuggestionWasChosen()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        using var terminal = CreateTerminal(context, vm);
        terminal.CommandText = "LIN"; Assert.True(terminal.HasSuggestions); Assert.Null(terminal.SelectedSuggestion);
        Assert.Equal(CadTerminalKeyOutcome.Handled, terminal.HandleShortcut(CadShortcutAction.Confirm, isRepeat: false));
        Assert.Equal("", terminal.CommandText);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        terminal.CommandText = "LIN";
        Assert.Equal(CadTerminalKeyOutcome.SuggestionMoved, terminal.HandleShortcut(CadShortcutAction.SuggestionDown, isRepeat: false));
        var chosen = terminal.SelectedSuggestion; Assert.NotNull(chosen);
        Assert.Equal(CadTerminalKeyOutcome.Handled, terminal.HandleShortcut(CadShortcutAction.Confirm, isRepeat: true));
        Assert.Equal("LIN", terminal.CommandText);
        Assert.Equal(CadTerminalKeyOutcome.CaretToEnd, terminal.HandleShortcut(CadShortcutAction.Confirm, isRepeat: false));
        Assert.StartsWith(chosen!.Split(' ')[0], terminal.CommandText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TerminalTabAndEscapeAreLeftToTheHostWhenThereIsNothingToDo()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        using var terminal = CreateTerminal(context, vm);
        Assert.Equal(CadTerminalKeyOutcome.NotHandled, terminal.HandleShortcut(CadShortcutAction.Complete, isRepeat: false));
        Assert.Equal(CadTerminalKeyOutcome.NotHandled, terminal.HandleShortcut(CadShortcutAction.Cancel, isRepeat: false));
        Assert.Equal(CadTerminalKeyOutcome.Handled, terminal.HandleShortcut(CadShortcutAction.Cancel, isRepeat: true));
        terminal.CommandText = "CIR";
        Assert.Equal(CadTerminalKeyOutcome.Handled, terminal.HandleShortcut(CadShortcutAction.Cancel, isRepeat: false));
        Assert.False(terminal.HasSuggestions); Assert.Equal("CIR", terminal.CommandText);
        Assert.Equal(CadTerminalKeyOutcome.CaretToEnd, terminal.HandleShortcut(CadShortcutAction.SuggestionUp, isRepeat: false));
    }

    [Fact]
    public void AiPromptKeepsTextPasteHeldEnterAndIdleEscapeForTheHost()
    {
        var platform = new CadTestPlatform(); var files = new OneFileImport();
        using var ai = new AiAssistantToolboxViewModel(platform, platform, null!, null!, null!, new LmStudioSettings(),
            null!, null!, platform, files, null!) { UserInput = "draft", SelectedModel = "model" };
        var probed = 0;
        Assert.False(ai.HandlePromptShortcut(CadShortcutAction.PasteAttachment, false, () => { probed++; return false; }));
        Assert.Equal(1, probed); Assert.Empty(ai.Attachments);
        Assert.True(ai.HandlePromptShortcut(CadShortcutAction.PasteAttachment, false, () => true));
        Assert.Single(ai.Attachments);
        Assert.True(ai.HandlePromptShortcut(CadShortcutAction.SendPrompt, isRepeat: true, () => throw new InvalidOperationException()));
        Assert.Equal("draft", ai.UserInput); Assert.False(ai.IsBusy);
        Assert.False(ai.HandlePromptShortcut(CadShortcutAction.Cancel, false, () => false));
        Assert.False(ai.HandlePromptShortcut(CadShortcutAction.Confirm, false, () => false));
    }

    [Theory]
    [InlineData("KeysMenuFile", "File", 'F')]
    [InlineData("KeysMenuView", "View", 'V')]
    [InlineData("KeysMenuLanguage", "Language", 'L')]
    public void MainMenuHeadersCarryTheSameAccessKeyInEveryLanguage(string key, string plainKey, char accessKey)
    {
        string Text(string resource, string culture) =>
            Direct2dCad.Lang.Strings.Strings.ResourceManager.GetString(resource, System.Globalization.CultureInfo.GetCultureInfo(culture))!;
        Assert.Equal("_" + Text(plainKey, "en"), Text(key, "en"));
        Assert.Equal(accessKey, char.ToUpperInvariant(Text(key, "en")[1]));
        foreach (var culture in new[] { "zh-CN", "ja-JP" })
            Assert.Equal($"{Text(plainKey, culture)}(_{accessKey})", Text(key, culture));
    }

    [Fact]
    public void DefaultDraftingAidAndDrawingToolShortcutsExecuteOnCanvasAndDynamicInput()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);

        var lineShortcut = CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.L, CadKeyModifiers.None);
        Assert.NotNull(lineShortcut);
        var ended = 0;
        var lineResult = vm.HandleShortcut(lineShortcut!, isRepeat: false, () => ended++);
        Assert.True(lineResult.Handled);
        Assert.True(lineResult.ReleaseMouseCapture);
        Assert.Equal(1, ended);
        Assert.Equal(CadCanvasToolMode.Line, vm.CadCanvasToolMode);

        var selectShortcut = CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.V, CadKeyModifiers.None);
        Assert.NotNull(selectShortcut);
        var selectResult = vm.HandleShortcut(selectShortcut!, isRepeat: false, () => ended++);
        Assert.True(selectResult.Handled);
        Assert.True(selectResult.ReleaseMouseCapture);
        Assert.Equal(2, ended);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);

        var snapBefore = vm.IsObjectSnapEnabled;
        Assert.True(vm.HandleShortcut(CadShortcutAction.ToggleObjectSnap, isRepeat: false).Handled);
        Assert.Equal(!snapBefore, vm.IsObjectSnapEnabled);

        var orthoBefore = vm.IsOrthoEnabled;
        Assert.Equal(CadDynamicInputKeyOutcome.Handled,
            vm.HandleDynamicInputShortcut(CadShortcutAction.ToggleOrtho, isRepeat: false, isInputVisible: true, isInputFocused: true));
        Assert.Equal(!orthoBefore, vm.IsOrthoEnabled);

        // Repeat presses do not strobe drafting toggles.
        Assert.True(vm.HandleShortcut(CadShortcutAction.ToggleOrtho, isRepeat: true).Handled);
        Assert.Equal(!orthoBefore, vm.IsOrthoEnabled);

        var gridBefore = vm.CadEditor.Document.ViewSettings.Grid.Type;
        Assert.True(vm.HandleShortcut(CadShortcutAction.ToggleGridDisplay, isRepeat: false).Handled);
        Assert.Equal(Direct2dCad.Db.Cad.Settings.CadGridType.None, vm.CadEditor.Document.ViewSettings.Grid.Type);
        Assert.True(vm.HandleShortcut(CadShortcutAction.ToggleGridDisplay, isRepeat: false).Handled);
        Assert.Equal(gridBefore, vm.CadEditor.Document.ViewSettings.Grid.Type);
    }

    [Fact]
    public void ShortcutsSettingsViewModelSupportsRecordingConflictResolutionAndDifferentialSave()
    {
        var settings = Direct2dCad.Client.Common.Settings.CadUserSettings.CreateDefault();
        var vm = new Direct2dCad.ViewModels.Settings.UserSettings.ShortcutsUserSettingsViewModel(settings.Shortcuts);

        // Every definition resolves a localized label across en, zh-CN, and ja-JP.
        foreach (var definition in CadShortcuts.Definitions)
        {
            foreach (var culture in new[] { "en", "zh-CN", "ja-JP" })
                Assert.False(string.IsNullOrWhiteSpace(
                    Direct2dCad.Lang.Strings.Strings.ResourceManager.GetString(
                        definition.ResourceKey, System.Globalization.CultureInfo.GetCultureInfo(culture))),
                    $"Missing {culture} resource '{definition.ResourceKey}' for shortcut '{definition.Id}'.");
        }

        var spline = vm.AllItems.Single(i => i.Id == "tool.Spline");
        var line = vm.AllItems.Single(i => i.Id == "tool.Line");
        Assert.Equal(CadKey.None, spline.Key);
        Assert.Equal(CadKey.L, line.Key);

        // Esc cancels recording without modifying the item.
        vm.BeginRecordingCommand.Execute(spline);
        Assert.Same(spline, vm.RecordingItem);
        Assert.True(vm.TryCaptureGesture(CadKey.Escape, CadKeyModifiers.None));
        Assert.Null(vm.RecordingItem);
        Assert.Equal(CadKey.None, spline.Key);

        // Assigning a key already used by Line flags a resolvable conflict, then Replace reassigns cleanly.
        vm.BeginRecordingCommand.Execute(spline);
        Assert.True(vm.TryCaptureGesture(CadKey.L, CadKeyModifiers.None));
        Assert.True(vm.HasPendingConflict);
        Assert.NotNull(vm.ConflictMessage);
        Assert.Equal(CadKey.None, spline.Key);
        Assert.Equal(CadKey.L, line.Key);

        vm.ReplaceConflictingBindingCommand.Execute(null);
        Assert.False(vm.HasPendingConflict);
        Assert.Equal(CadKey.L, spline.Key);
        Assert.Equal(CadKey.None, line.Key);

        // Differential persistence: only modified items are written to CadUserSettings.Shortcuts.Bindings.
        var applied = Direct2dCad.Client.Common.Settings.CadUserSettings.CreateDefault();
        Assert.True(vm.TryApplyTo(applied));
        Assert.Equal(2, applied.Shortcuts.Bindings.Count);
        Assert.Equal("L", applied.Shortcuts.Bindings["tool.Spline"]);
        Assert.Equal(string.Empty, applied.Shortcuts.Bindings["tool.Line"]);

        var cloned = applied.Clone();
        Assert.Equal("L", cloned.Shortcuts.Bindings["tool.Spline"]);
        Assert.Equal(string.Empty, cloned.Shortcuts.Bindings["tool.Line"]);

        // Search and category filters work cleanly.
        vm.SelectedCategory = vm.CategoryOptions.Single(o => o.Category == CadShortcutCategory.Toolboxes);
        Assert.Equal(10, vm.FilteredItems.Count);
        vm.SearchText = "Layers";
        Assert.Single(vm.FilteredItems, i => i.Id == "toolbox.layers");
    }

    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    { var vm = context.Document; vm.SetViewportSize(800, 600); return vm; }

    private static void Click(CadDocumentViewModel vm, CadPointD point)
    {
        var screen = vm.CadEditor.Viewport.WorldToScreen(point); vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false); vm.PointerUp(screen, CadCanvasPointerButton.Left);
    }

    private static void StartPolyline(CadDocumentViewModel vm)
    {
        vm.SetToolMode(CadCanvasToolMode.Polyline);
        Click(vm, new(0, 0)); Click(vm, new(20, 0));
        Assert.True(vm.CanCompletePointSequence);
    }

    private static CommandLineToolboxViewModel CreateTerminal(CadToolboxTestContext context, CadDocumentViewModel vm)
    {
        var terminal = new CommandLineToolboxViewModel(context.Platform, context.Platform, new CadCommandLineService(), new NoTools(),
            context.GetService<IAsyncSubscriber<CadCommandActivityMessage>>(),
            context.GetService<IAsyncSubscriber<CadInteractionActivityMessage>>());
        terminal.Attach(vm);
        return terminal;
    }

    private sealed class NoTools : ICadToolCommandLineService
    {
        public Task<CadToolCommandLineExecution?> TryExecuteAsync(string commandLine, CancellationToken token = default) =>
            Task.FromResult<CadToolCommandLineExecution?>(null);
        public IReadOnlyList<string> Complete(string commandText, int maximumCount = 12) => [];
    }

    private sealed class LmStudioSettings : IAiAssistantSettingsStore
    {
        public AiAssistantSettings Load() => new() { Provider = AiAssistantProvider.LmStudio, Model = string.Empty };
        public void Save(AiAssistantSettings settings) { }
    }

    private sealed class OneFileImport : IAiFileImportService
    {
        public AiFileImportData Load(string filePath) => throw new NotSupportedException();
        public IReadOnlyList<AiFileImportData> LoadFilesFromClipboard() => [new("notes.txt", "text/plain", TextContent: "notes")];
    }
}
