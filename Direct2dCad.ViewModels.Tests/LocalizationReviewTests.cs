using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using System.Text.RegularExpressions;
using Direct2dCad.Commands;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Settings.UserSettings;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

public sealed class LocalizationReviewTests
{
    private static readonly ResourceManager Resources = Direct2dCad.Lang.Strings.Strings.ResourceManager;

    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            return action();
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    private static Dictionary<string, string> Entries(string culture) =>
        Resources.GetResourceSet(culture.Length == 0 ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture), true, false)!
            .Cast<DictionaryEntry>().Where(entry => entry.Value is string)
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    private static string Placeholders(string text) => string.Join(",",
        Regex.Matches(text, @"\{(\d+)(?:,[^}:]*)?(?::[^}]*)?\}").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct().Order());

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("ja-JP")]
    public void EveryResourceKeyHasTextInEveryLanguageWithTheSamePlaceholders(string culture)
    {
        var english = Entries("");
        var translated = Entries(culture);

        Assert.Empty(english.Keys.Except(translated.Keys).Order());
        Assert.Empty(translated.Keys.Except(english.Keys).Order());
        Assert.All(english, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(translated[entry.Key]), $"{culture} {entry.Key} is empty");
            Assert.True(Placeholders(entry.Value) == Placeholders(translated[entry.Key]),
                $"{culture} {entry.Key}: placeholders {Placeholders(translated[entry.Key])} instead of {Placeholders(entry.Value)}");
        });
    }

    [Fact]
    public void ChineseAndJapaneseUseOneWordForADrawing()
    {
        var chinese = Entries("zh-CN");
        var japanese = Entries("ja-JP");

        Assert.Empty(chinese.Where(entry => entry.Value.Contains("文档", StringComparison.Ordinal)).Select(entry => entry.Key));
        Assert.Empty(japanese.Where(entry => entry.Value.Contains("ドキュメント", StringComparison.Ordinal)).Select(entry => entry.Key));
        Assert.Equal("图纸", chinese[LangKeys.Documents]);
        Assert.Equal("図面", japanese[LangKeys.Documents]);
        // Paper (a sheet) is no longer the same word as a drawing.
        Assert.Equal("纸张", chinese[LangKeys.Paper]);
        Assert.Equal("温度", japanese[LangKeys.Temperature]);
    }

    [Fact]
    public void ErrorMessagesSayWhatFailedAndKeepTheEngineTextAsDetail()
    {
        InCulture("zh-CN", () =>
        {
            var denied = CadErrorMessages.Describe(CadFailedOperation.SaveDrawing, new UnauthorizedAccessException("Access to the path 'C:\\x.d2cad' is denied."));
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorWriteAccessDenied), denied);
            Assert.EndsWith("详细信息：Access to the path 'C:\\x.d2cad' is denied.", denied);
            Assert.Equal("保存失败", CadErrorMessages.Title(CadFailedOperation.SaveDrawing));

            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorReadAccessDenied),
                CadErrorMessages.Describe(CadFailedOperation.OpenDrawing, new UnauthorizedAccessException("denied")));
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorWriteFile),
                CadErrorMessages.Describe(CadFailedOperation.SaveDrawing, new IOException("disk full")));
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorReadFile),
                CadErrorMessages.Describe(CadFailedOperation.InsertImage, new IOException("sharing violation")));

            // The reader's own message wins over the serializer's wrapper.
            var invalid = CadErrorMessages.Describe(CadFailedOperation.OpenDrawing,
                new JsonException("failed to deserialize", new InvalidDataException("Entity 7 refers to a missing layer.")));
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorInvalidDrawing), invalid);
            Assert.EndsWith("Entity 7 refers to a missing layer.", invalid);
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorInvalidDxf),
                CadErrorMessages.Describe(CadFailedOperation.ImportDxf, new InvalidDataException("Unsupported DXF version: AC1006")));

            var path = Path.Combine(Path.GetTempPath(), "cad-conflict-" + Guid.NewGuid() + ".d2cad");
            var conflict = CadErrorMessages.Describe(CadFailedOperation.SaveDrawing, new CadFileConflictException(CadFileRevision.Capture(path)));
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorFileConflict), conflict);

            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorPrint),
                CadErrorMessages.Describe(CadFailedOperation.Print, new InvalidOperationException("No printer")));
            Assert.DoesNotContain("Save failed", CadErrorMessages.Title(CadFailedOperation.SaveDrawing));
            return 0;
        });
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    [InlineData("ja-JP")]
    public void SvgPdfAndPngExportErrorsDoNotBlameADxfFile(string culture)
    {
        // All three used the DXF export sentence ("The DXF file could not be written").
        InCulture(culture, () =>
        {
            Assert.Contains("DXF", CadErrorMessages.Describe(CadFailedOperation.ExportDxf, new InvalidOperationException("x")));
            foreach (var operation in new[] { CadFailedOperation.ExportSvg, CadFailedOperation.ExportPdf, CadFailedOperation.ExportPng })
            {
                var message = CadErrorMessages.Describe(operation, new InvalidOperationException("x"));
                Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorExportFile), message);
                Assert.DoesNotContain("DXF", message);
            }
            return 0;
        });
    }

    [Fact]
    public async Task ASaveFailureShowsALocalizedSentenceAndTheEngineDetail()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var files = new RecordingFileDialogs { SavePath = Path.Combine(Path.GetTempPath(), "cad-l10n-" + Guid.NewGuid() + ".d2cad") };
        var writer = new RecordingDocumentWriter { Failure = new IOException("disk full") };
        using var tab = context.CreateEditorTab(dialogs, files, writer);
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            await tab.SaveAsFileCommand.ExecuteAsync(null);
            var message = Assert.Single(dialogs.Errors);
            Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorWriteFile), message);
            Assert.EndsWith("詳細: disk full", message);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public async Task FireAndForgetFailuresAreObservedAndCancellationIsNot()
    {
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        CadTaskObserver.Observe(Task.FromException(new ArgumentOutOfRangeException("port")), exception => reported.TrySetResult(exception));
        Assert.IsType<ArgumentOutOfRangeException>(await reported.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        var cancelled = false;
        CadTaskObserver.Observe(Task.FromCanceled(new CancellationToken(true)), _ => cancelled = true);
        CadTaskObserver.Observe(Task.CompletedTask, _ => cancelled = true);
        await Task.Delay(50);
        Assert.False(cancelled);
    }

    [Fact]
    public async Task AnMcpPortThatCannotBeAppliedIsLoggedAsAnError()
    {
        var mcp = new FailingMcpService();
        using var context = new MainWindowTestContext(mcpService: mcp);
        context.ViewModel.OpenUserSettingsDialogCommand.Execute(null);
        var settings = Assert.IsType<UserSettingsViewModel>(context.Dialogs.UserSettings);
        settings.Mcp.IsEnabled = !settings.Mcp.IsEnabled;

        Assert.True(settings.TryApply());

        var messages = context.Context.Platform.SnackbarMessages;
        for (var attempt = 0; attempt < 200 && !messages.Any(message => message.Level == CadMessageLevel.Error); attempt++)
            await Task.Delay(10);
        var error = Assert.Single(messages, message => message.Level == CadMessageLevel.Error);
        Assert.StartsWith(CadUiText.Get(LangKeys.L10nErrorMcpConfigure), (string)error.Content);
        Assert.Contains("port", (string)error.Content);
    }

    [Fact]
    public void StrokeOptionsAndColorSourcesUseTheUiLanguage()
    {
        InCulture("zh-CN", () =>
        {
            using var context = new CadToolboxTestContext();
            var editor = context.Document.CadEditor;
            editor.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            context.Document.SelectEntities(editor.Document.Entities.Keys);
            context.Properties.Attach(context.Document);
            var model = Assert.IsAssignableFrom<EntityPropertyViewModel>(context.Properties.Entity);

            Assert.Equal("双点划线", model.StrokeDashStyleOptions.Single(option => option.Value == CadStrokeDashStyle.DashDotDot).Name);
            Assert.Equal("斜接", model.StrokeLineJoinOptions.Single(option => option.Value == CadStrokeLineJoin.Miter).Name);
            Assert.Equal("平头", model.StrokeCapOptions.Single(option => option.Value == CadStrokeCap.Flat).Name);
            Assert.Equal(CadUiText.Get(LangKeys.ByLayer), model.ColorSourceOptions.Single(option => option.Value == Direct2dCad.Db.Cad.CadColorSource.ByLayer).Name);
            Assert.DoesNotContain(model.StrokeDashStyleOptions, option => option.Name == option.Value.ToString() && option.Value != CadStrokeDashStyle.Solid);
            Assert.Equal("毫米 (mm)", CadOptionText.WithSymbol(CadUnit.Millimeter));
            Assert.Equal("无单位", CadOptionText.WithSymbol(CadUnit.Unitless));
            return 0;
        });
        Assert.Equal("Miter or bevel", InCulture("en-US", () => CadOptionText.Get(CadStrokeLineJoin.MiterOrBevel)));
    }

    [Fact]
    public void UndoAndRedoNameTheCommandInTheUiLanguage()
    {
        InCulture("zh-CN", () =>
        {
            Assert.Equal("移动实体", CadCommandDisplayNames.Get("Move Entities"));
            Assert.Equal("添加圆弧", CadCommandDisplayNames.Get("Add Arc"));
            Assert.Equal("Some Future Command", CadCommandDisplayNames.Get("Some Future Command"));
            Assert.Equal("撤销Some Future Command", CadCommandDisplayNames.Undo("Some Future Command"));

            using var context = new CadToolboxTestContext();
            using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
            Assert.Equal("没有可撤销的操作", tab.UndoToolTip);
            Assert.Equal("没有可重做的操作", tab.RedoToolTip);
            var changed = new List<string?>();
            tab.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            tab.CadDocumentViewModel.CadEditor.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            Assert.Equal("撤销添加直线", tab.UndoToolTip);
            Assert.Contains(nameof(EditorTabViewModel.UndoToolTip), changed);

            tab.UndoCommand.Execute(null);
            Assert.Equal("重做添加直线", tab.RedoToolTip);
            Assert.Equal("没有可撤销的操作", tab.UndoToolTip);
            return 0;
        });
        Assert.Equal("Undo Add Line", InCulture("en-US", () => CadCommandDisplayNames.Undo("Add Line")));
    }

    [Fact]
    public void EveryListedCommandNameHasTextInEveryLanguage()
    {
        foreach (var culture in new[] { "en-US", "zh-CN", "ja-JP" })
            InCulture(culture, () =>
            {
                Assert.All(CadCommandDisplayNames.KnownNames, name =>
                    Assert.True(culture == "en-US" || CadCommandDisplayNames.Get(name) != name, $"{culture}: {name}"));
                return 0;
            });
    }

    [Fact]
    public void DxfReportKeysAreShownInTheUiLanguageAndUnknownKeysStayRaw()
    {
        InCulture("zh-CN", () =>
        {
            Assert.Equal("已省略填充", CadDxfReportText.Describe("Fill omitted"));
            Assert.Equal("无效的 SPLINE", CadDxfReportText.Describe("Invalid SPLINE"));
            Assert.Equal("无效的 多段线", CadDxfReportText.Describe("Invalid polyline"));
            Assert.Equal("半径为零或负数的 CIRCLE", CadDxfReportText.Describe("CIRCLE with zero or negative radius"));
            Assert.Equal("MTEXT", CadDxfReportText.Describe("MTEXT"));
            Assert.Equal("Something new", CadDxfReportText.Describe("Something new"));
            Assert.Equal(["已省略实体锁定：2", "MTEXT：1"],
                CadDxfReportText.Lines(new Dictionary<string, int> { ["Entity lock omitted"] = 2, ["MTEXT"] = 1 }).ToArray());
            return 0;
        });
    }

    [Fact]
    public void ExportLossesOfARealDrawingAreAllTranslated()
    {
        var document = Direct2dCad.Db.Cad.CadDocument.Create("Losses");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        line.SetLocked(true);
        line.SetStrokeStyle(CadStrokeStyle.Default with { DashStyle = CadStrokeDashStyle.DashDotDot, EndCap = CadStrokeCap.Round });
        document.DocumentSettings.SetUnit(CadUnit.Unitless);
        // A gradient of three stops, which AutoCAD's two-colour gradient cannot hold.
        var gradient = document.CreateGradientFillStyle("Three", Direct2dCad.Db.Data.Styles.FillStyles.CadGradientKind.Linear,
            [new(0, Direct2dCad.Db.Cad.CadColor.Red), new(0.5, Direct2dCad.Db.Cad.CadColor.Green), new(1, Direct2dCad.Db.Cad.CadColor.Blue)]);
        document.AddRegion([new([CadPlanarPrimitive.Arc(default, 10, 0, 2 * Math.PI)])], fillStyleId: gradient);
        var losses = new Direct2dCad.IO.Dxf.CadDxfStorage().AnalyzeExport(document);

        Assert.Contains("Gradient simplified to two colours", losses.Keys);
        InCulture("ja-JP", () =>
        {
            Assert.All(losses.Keys, key => Assert.NotEqual(key, CadDxfReportText.Describe(key)));
            return 0;
        });
    }

    [Fact]
    public void SwitchingTheLanguageRefreshesPanelTitlesOptionNamesAndUndoText()
    {
        using var context = new MainWindowTestContext();
        var (tab, _) = context.AddDocument("Language");
        var document = tab.CadDocumentViewModel;
        document.CadEditor.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        document.SelectEntities(document.CadEditor.Document.Entities.Keys);
        context.ViewModel.EntityProperties.Attach(null);
        context.ViewModel.EntityProperties.Attach(document);
        var properties = Assert.IsAssignableFrom<EntityPropertyViewModel>(context.ViewModel.EntityProperties.Entity);
        var dashStyle = properties.SelectedDashStyleOption?.Value;
        var tabChanges = new List<string?>();
        tab.PropertyChanged += (_, e) => tabChanges.Add(e.PropertyName);
        var englishLayers = context.ViewModel.Layers.Title;
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            context.ViewModel.ChangeCultureCommand.Execute("2052");

            Assert.NotEqual(englishLayers, context.ViewModel.Layers.Title);
            Assert.Equal("图层", context.ViewModel.Layers.Title);
            Assert.Equal(CadUiText.Get(LangKeys.Messages), context.ViewModel.Messages.Title);
            Assert.Equal(CadUiText.Get(LangKeys.Terminal), context.ViewModel.CommandLine.Title);
            Assert.Equal(CadUiText.Get(LangKeys.Property), context.ViewModel.EntityProperties.Title);
            Assert.Equal(CadUiText.Get(LangKeys.DrawingRecovery), context.ViewModel.DrawingRecovery.Title);
            Assert.Equal(CadUiText.Get(LangKeys.AiAssistant), context.ViewModel.AiAssistant.Title);
            Assert.Equal("双点划线", properties.StrokeDashStyleOptions.Single(option => option.Value == CadStrokeDashStyle.DashDotDot).Name);
            Assert.Equal(dashStyle, properties.SelectedDashStyleOption?.Value);
            Assert.Contains(properties.SelectedDashStyleOption, properties.StrokeDashStyleOptions);
            Assert.Equal("撤销添加直线", tab.UndoToolTip);
            Assert.Contains(nameof(EditorTabViewModel.UndoToolTip), tabChanges);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void StartupCultureAndLiveSwitchingRefreshAllToolboxesMultiPropertiesAndDrawingPrompts()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            // Toolboxes are constructed while en-US is active, then MainViewModel applies saved zh-CN.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            using var context = new MainWindowTestContext(initialCultureLcid: 2052, applyRealCulture: true);
            Assert.Equal("图层", context.ViewModel.Layers.Title);
            Assert.Equal(CadUiText.Get(LangKeys.AiAssistant), context.ViewModel.AiAssistant.Title);
            Assert.Equal(CadUiText.Get(LangKeys.StartAiChecking), context.ViewModel.AiAssistant.ConnectionStatus);
            Assert.Equal(CadUiText.Get(LangKeys.Line),
                context.ViewModel.SelectionFilter.Types.Single(item => item.EntityType == typeof(CadLine)).DisplayName);

            var (tab, _) = context.AddDocument("LiveSwitch");
            var document = tab.CadDocumentViewModel;
            var first = document.CadEditor.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            var second = document.CadEditor.AddLine(new CadPointD(0, 5), new CadPointD(10, 5));
            document.SelectEntities([first, second]);
            context.ViewModel.EntityProperties.Attach(document);
            context.ViewModel.EntitySearch.Attach(document);
            var multi = Assert.IsType<MultiEntityPropertyViewModel>(context.ViewModel.EntityProperties.Entity);
            Assert.Equal("双点划线", multi.StrokeDashStyleOptions.Single(option => option.Value == CadStrokeDashStyle.DashDotDot).Name);

            var (lineTab, _) = context.AddDocument("LineTool");
            var lineDocument = lineTab.CadDocumentViewModel;
            lineDocument.SetToolMode(Direct2dCad.ViewModels.Enums.CadCanvasToolMode.Line);
            var zhTool = lineDocument.CurrentToolNameDisplay;
            var zhPrompt = lineDocument.CurrentStepPrompt;
            var zhSearchScope = context.ViewModel.EntitySearch.ScopeText;
            var zhAiStatus = context.ViewModel.AiAssistant.ConnectionStatus;

            context.ViewModel.ChangeCultureCommand.Execute("1041");

            Assert.Equal(CadUiText.Get(LangKeys.AiAssistant), context.ViewModel.AiAssistant.Title);
            Assert.NotEqual(zhAiStatus, context.ViewModel.AiAssistant.ConnectionStatus);
            Assert.Equal(CadUiText.Get(LangKeys.StartAiChecking), context.ViewModel.AiAssistant.ConnectionStatus);
            Assert.Equal(CadUiText.Get(LangKeys.Line),
                context.ViewModel.SelectionFilter.Types.Single(item => item.EntityType == typeof(CadLine)).DisplayName);
            Assert.NotEqual(zhSearchScope, context.ViewModel.EntitySearch.ScopeText);
            Assert.Equal(CadUiText.Get(LangKeys.EntitySearchScope), context.ViewModel.EntitySearch.ScopeText);
            Assert.Equal(CadOptionText.Get(CadStrokeDashStyle.DashDotDot),
                multi.StrokeDashStyleOptions.Single(option => option.Value == CadStrokeDashStyle.DashDotDot).Name);
            Assert.NotEqual(zhTool, lineDocument.CurrentToolNameDisplay);
            Assert.NotEqual(zhPrompt, lineDocument.CurrentStepPrompt);

            // Closed-entity FillStyleOptions also refresh on live language switching.
            var circle = document.CadEditor.AddCircle(new CadPointD(0, 0), 5);
            document.SelectEntities([circle]);
            context.ViewModel.EntityProperties.Attach(document);
            var circleProps = Assert.IsType<CirclePropertyViewModel>(context.ViewModel.EntityProperties.Entity);
            var jaNoneFill = circleProps.FillStyleOptions[0].Name;
            context.ViewModel.ChangeCultureCommand.Execute("2052");
            Assert.NotEqual(jaNoneFill, circleProps.FillStyleOptions[0].Name);
            Assert.False(string.IsNullOrWhiteSpace(CadUiText.Get(LangKeys.LayoutViewport)));
            Assert.False(string.IsNullOrWhiteSpace(CadUiText.Get(LangKeys.StartAngle)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CadUiText.NotifyLanguageChanged();
        }
    }

    [Fact]
    public void BlocksSearchExplorerLayersAndAiChatRefreshOnLiveLanguageSwitch()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            using var context = new MainWindowTestContext(initialCultureLcid: 1033, applyRealCulture: true);
            var (tab, _) = context.AddDocument("LiveL10n");
            var document = tab.CadDocumentViewModel;
            var line = document.CadEditor.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            var blockId = document.CadEditor.Document.CreateBlockDefinition("Bolt", CadPointD.Origin);
            document.CadEditor.Document.MoveEntityToBlock(document.CadEditor.AddCircle(CadPointD.Origin, 2), blockId);
            var blockRef = document.CadEditor.InsertBlockReference(blockId, new CadPointD(5, 5), Direct2dCad.Db.LayerId.Default);

            context.ViewModel.DocumentExplorer.RefreshDocuments();
            context.ViewModel.Blocks.Attach(document);
            context.ViewModel.Layers.Attach(document);
            context.ViewModel.EntitySearch.IsOpen = true;
            context.ViewModel.EntitySearch.Attach(document);
            var blockDefProps = new BlockDefinitionPropertyViewModel(document, blockId, context.Context.Platform);
            document.SelectEntities([blockRef]);
            context.ViewModel.EntityProperties.Attach(document);
            var blockRefProps = Assert.IsType<BlockReferencePropertyViewModel>(context.ViewModel.EntityProperties.Entity);
            var chatItem = new Direct2dCad.ViewModels.Toolboxes.AiChatItemViewModel(
                Direct2dCad.ViewModels.Toolboxes.AiChatItemKind.User, "hello");
            var roleNotified = false;
            chatItem.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(chatItem.Role)) roleNotified = true; };

            var enBlocksInsert = context.ViewModel.Blocks.InsertLabel;
            var enDefTitle = blockDefProps.Title;
            var enRefTitle = blockRefProps.Title;
            var enDocPath = context.ViewModel.DocumentExplorer.Documents.Single().DisplayPath;
            var enLayerTip = context.ViewModel.Layers.Layers.First().ToolTipText;
            var enSearchType = context.ViewModel.EntitySearch.Results.Single(r => r.EntityId == line).EntityType;
            var enSearchStatus = context.ViewModel.EntitySearch.Results.Single(r => r.EntityId == line).StatusText;
            var enChatRole = chatItem.Role;

            context.ViewModel.ChangeCultureCommand.Execute("2052");

            Assert.NotEqual(enBlocksInsert, context.ViewModel.Blocks.InsertLabel);
            Assert.NotEqual(enDefTitle, blockDefProps.Title);
            Assert.NotEqual(enRefTitle, blockRefProps.Title);
            Assert.NotEqual(enDocPath, context.ViewModel.DocumentExplorer.Documents.Single().DisplayPath);
            Assert.NotEqual(enLayerTip, context.ViewModel.Layers.Layers.First().ToolTipText);
            Assert.NotEqual(enSearchType, context.ViewModel.EntitySearch.Results.Single(r => r.EntityId == line).EntityType);
            Assert.NotEqual(enSearchStatus, context.ViewModel.EntitySearch.Results.Single(r => r.EntityId == line).StatusText);
            Assert.True(roleNotified);
            Assert.NotEqual(enChatRole, chatItem.Role);

            // Search matches localized Chinese entity type name while keeping invariant type filter key.
            context.ViewModel.EntitySearch.SearchText = CadUiText.Get(LangKeys.Line);
            Assert.Contains(context.ViewModel.EntitySearch.Results, r => r.EntityId == line);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CadUiText.NotifyLanguageChanged();
        }
    }

    [Fact]
    public void TheTerminalGreetsAndReportsTheDocumentInTheUiLanguage()
    {
        InCulture("ja-JP", () =>
        {
            using var context = new MainWindowTestContext();
            context.ViewModel.CommandLine.FlushPendingEntries(1000);
            var entries = context.ViewModel.CommandLine.Entries.Select(entry => entry.Text).ToArray();
            Assert.Contains("Direct2dCad のコマンドラインの準備ができました。HELP でターミナルコマンド、TOOLS で CAD ツールを表示します。", entries);
            Assert.DoesNotContain(entries, text => text.Contains("command line ready", StringComparison.Ordinal));
            context.AddDocument("Plan");
            context.ViewModel.CommandLine.FlushPendingEntries(1000);
            Assert.Contains("現在の図面: Plan", context.ViewModel.CommandLine.Entries.Select(entry => entry.Text));
            return 0;
        });
    }

    [Fact]
    public void LanguageChangesReachOnlyLiveOwnersOnTheirOwnThread()
    {
        var owner = new Counter();
        CadUiText.Track(owner, static counter => counter.Calls++);
        var other = new Thread(CadUiText.NotifyLanguageChanged);
        other.Start();
        other.Join();
        Assert.Equal(0, owner.Calls);
        CadUiText.NotifyLanguageChanged();
        Assert.Equal(1, owner.Calls);

        var weak = Track();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        CadUiText.NotifyLanguageChanged();
        Assert.False(weak.TryGetTarget(out _));
        GC.KeepAlive(owner);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference<Counter> Track()
        {
            var counter = new Counter();
            CadUiText.Track(counter, static value => value.Calls++);
            return new(counter);
        }
    }

    [Fact]
    public async Task NewOpenSaveAndLayerPrintOneLocalizedLineInsteadOfToolJson()
    {
        using var workspace = new ToolExecutionWorkspace();
        var service = new CadToolCommandLineService(workspace);
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            Assert.Equal("已新建图纸“First drawing”。", await Run("NEW \"First drawing\""));
            Assert.Equal("已新建图层“Walls”。", await Run("LAYER NEW Walls"));
            Assert.Equal("当前图层：“Walls”。", await Run("LAYER SET Walls"));
            Assert.Equal("图层“Walls”已锁定。", await Run("LAYER LOCK Walls"));
            Assert.Equal("图层“Walls”已解锁。", await Run("LAYER UNLOCK Walls"));
            Assert.Equal("图层“Walls”已冻结。", await Run("LAYER FREEZE Walls"));
            Assert.Equal("图层（2）：DefaultLayer，Walls (冻结)", await Run("LAYER LIST"));
            Assert.Equal("图层“Walls”已解冻。", await Run("LAYER THAW Walls"));
            Assert.Equal("图层已命名为“Outer”。", await Run("LAYER RENAME Walls Outer"));
            Assert.Equal(@"已将“First drawing”保存到 C:\l10n drawing.d2cad", await Run(@"SAVE ""C:\l10n drawing.d2cad"""));
            Assert.Equal("已打开“second”。", await Run(@"OPEN ""C:\second.d2cad"""));
            var failure = await service.TryExecuteAsync("LAYER SET Missing");
            Assert.NotNull(failure);
            Assert.False(failure.Success);
            Assert.DoesNotContain("{", failure.Message);
        }
        finally { CultureInfo.CurrentUICulture = previous; }

        async Task<string> Run(string command)
        {
            var result = await service.TryExecuteAsync(command);
            Assert.NotNull(result);
            Assert.True(result.Success, command + ": " + result.Message);
            Assert.DoesNotContain(Environment.NewLine, result.Message);
            return result.Message;
        }
    }

    private sealed class Counter { public int Calls; }

    private sealed class FailingMcpService : ICadMcpService
    {
        public CadMcpStatus Status => new(CadMcpState.Stopped);
        public event EventHandler? StatusChanged { add { } remove { } }
        public Task ConfigureAsync(bool enabled, int port, string? accessToken = null) =>
            Task.FromException(new ArgumentOutOfRangeException(nameof(port), port, "The MCP port must be between 1024 and 65535."));
        public Task<string?> PrepareAsync(bool enabled, int port, string? accessToken = null) => Task.FromResult<string?>(null);
    }
}
