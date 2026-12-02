using System.Globalization;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Lang;

namespace Direct2dCad.CommandLine.Tests;

public sealed class CommandLineLocalizationReviewTests
{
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

    [Fact]
    public void ResultsAreWrittenInTheUiLanguage()
    {
        var service = new CadCommandLineService();
        var context = new Context();
        InCulture("zh-CN", () =>
        {
            Assert.Equal("没有可撤销的操作。", service.Execute("UNDO", context).Message);
            Assert.Equal("没有可重做的操作。", service.Execute("REDO", context).Message);
            Assert.Equal("未知命令“NOPE”。输入 HELP 列出可用命令。", service.Execute("NOPE", context).Message);
            Assert.Equal("请输入命令。输入 HELP 列出可用命令。", service.Execute(" ", context).Message);
            Assert.Equal("没有活动图纸。", service.Execute("LINE", null).Message);
            Assert.Equal("用法：ZOOM [EXTENTS|PREVIOUS|OBJECT]", service.Execute("ZOOM WINDOW", context).Message);
            Assert.Equal("未找到块：Missing", service.Execute("INSERT Missing", context).Message);
            Assert.Equal("已选择 3 个实体。", service.Execute("SELECTALL", context).Message);
            Assert.Equal("已复制 1 个实体，2 个块参照，1 个依赖的块定义。", service.Execute("COPY", context).Message);
            Assert.Equal("已接受数值。", service.Execute("12.5", context).Message);
            Assert.Equal("已接受点：12,5", service.Execute("12,5", context).Message);
            Assert.Equal("图纸：Test | 实体：3 | 已选择：1 | 模式：直线", service.Execute("STATUS", context).Message);
            Assert.StartsWith("已进入", service.Execute("LINE", context).Message);
            return 0;
        });
        // English keeps the texts existing scripts and tests read.
        Assert.Equal("Nothing to undo.", InCulture("en-US", () => service.Execute("UNDO", context).Message));
        Assert.Equal("Selected 3 entities.", InCulture("en-US", () => service.Execute("SELECTALL", context).Message));
    }

    [Theory]
    [InlineData("BACK")]
    [InlineData("SPLINECV")]
    [InlineData("DIMLINEAR")]
    [InlineData("DIMVERTICAL")]
    [InlineData("DIMALIGNED")]
    [InlineData("DIMRADIUS")]
    [InlineData("DIMDIAMETER")]
    [InlineData("DIMANGULAR")]
    [InlineData("LEADER")]
    [InlineData("LOCK")]
    [InlineData("UNLOCK")]
    public void HelpDescribesEveryCommandInTheUiLanguage(string command)
    {
        var service = new CadCommandLineService();
        var english = service.Commands.Single(descriptor => descriptor.Name == command).Description;
        var help = InCulture("ja-JP", () => service.Execute("HELP " + command, null).Message);
        Assert.DoesNotContain(english, help);
        Assert.Contains(InCulture("ja-JP", () => CadUiText.Get("L10nHelp" + command)), help);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    [InlineData("ja-JP")]
    public void ZoomHelpAndSyntaxNameEveryOption(string culture)
    {
        // They said only "ZOOM EXTENTS / Zoom to drawing extents" although PREVIOUS and OBJECT work too.
        var service = new CadCommandLineService();
        var help = InCulture(culture, () => service.Execute("HELP ZOOM", null).Message);
        var hint = InCulture(culture, () => service.GetInputHint("ZOOM"));
        var usage = InCulture(culture, () => service.Execute("ZOOM WINDOW", new Context()).Message);
        foreach (var text in new[] { help, hint!, usage })
        {
            Assert.Contains("PREVIOUS", text);
            Assert.Contains("OBJECT", text);
        }
        var description = InCulture(culture, () => CadUiText.Get("HelpZOOM"));
        Assert.Contains("PREVIOUS", description);
        Assert.Contains("OBJECT", description);
    }

    [Fact]
    public void EditCommandsSayTheDrawingIsReadOnly()
    {
        var service = new CadCommandLineService();
        var context = new Context { IsReadOnly = true };
        foreach (var command in new[] { "EXPLODE", "PURGE", "LOCK", "UNLOCK", "INSERT Pin" })
        {
            var result = InCulture("en-US", () => service.Execute(command, context));
            Assert.False(result.Success);
            Assert.Equal(InCulture("en-US", () => CadUiText.Get(LangKeys.CompatibilityReadOnly)), result.Message);
        }
    }

    [Fact]
    public void EveryListedCommandHasTranslatedHelp()
    {
        var service = new CadCommandLineService();
        var listing = InCulture("zh-CN", () => service.Execute("HELP", null).Message);
        foreach (var command in service.Commands.Where(descriptor => !descriptor.IsHidden))
            Assert.DoesNotContain(" - " + command.Description, listing);
    }

    [Fact]
    public void RenderStatsIsHiddenFromHelpAndCompletionButStillRuns()
    {
        var service = new CadCommandLineService();

        Assert.DoesNotContain("RENDERSTATS", service.Execute("HELP", null).Message);
        Assert.DoesNotContain("RENDERSTATS", service.Complete("R", 50));
        Assert.DoesNotContain("RENDERSTATS", service.Complete("RS", 50));
        Assert.DoesNotContain("HELP RENDERSTATS", service.Complete("HELP R", 50));
        Assert.Contains("REDO", service.Complete("R", 50));
        Assert.True(service.Commands.Single(command => command.Name == "RENDERSTATS").IsHidden);

        var context = new Context();
        Assert.Equal("Render statistics are not available yet.", InCulture("en-US", () => service.Execute("RS", context).Message));
        Assert.Contains("RENDERSTATS", service.Execute("HELP RENDERSTATS", null).Message);
        Assert.Null(service.GetInputHint("RENDERSTATS"));
        Assert.Null(service.GetInputHint("RS"));
    }

    [Fact]
    public void InputHintIsLocalizedLikeHelp()
    {
        var service = new CadCommandLineService();
        var english = service.Commands.Single(descriptor => descriptor.Name == "LINE").Description;
        var hint = InCulture("zh-CN", () => service.GetInputHint("LINE"));
        Assert.NotNull(hint);
        Assert.DoesNotContain(english, hint);
        Assert.Contains(InCulture("zh-CN", () => CadUiText.Get("HelpLINE")), hint);
    }

    private sealed class Context : ICadCommandLineContext
    {
        public bool IsReadOnly { get; init; }
        public string DocumentName => "Test";
        public int EntityCount => 3;
        public int SelectionCount => 1;
        public CadCommandLineDrawingMode ToolMode => CadCommandLineDrawingMode.Line;
        public bool CanUndo => false;
        public bool CanRedo => false;
        public CadCommandLinePoint? LastInputPoint => null;
        public CadUnit Unit => CadUnit.Millimeter;
        public void SetToolMode(CadCommandLineDrawingMode mode) { }
        public void Cancel() { }
        public void Undo() { }
        public void Redo() { }
        public void FitToWindow() { }
        public int SelectAll() => 3;
        public int DeleteSelection() => 0;
        public CadCommandLineClipboardSummary? CopySelection() => new(1, 2, 1);
        public CadCommandLineClipboardSummary? BeginPaste() => null;
        public bool SubmitDrawingPoint(CadCommandLinePoint point) => true;
        public bool SubmitScalarInput(double value) => true;
        public bool CompleteCurrentDrawing() => false;
        public CadCommandLineRenderStatistics? GetRenderStatistics() => null;
    }
}
