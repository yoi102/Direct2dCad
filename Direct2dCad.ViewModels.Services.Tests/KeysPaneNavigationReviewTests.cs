using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class KeysPaneNavigationReviewTests
{
    private static readonly Func<CadPane, bool> All = _ => true;

    [Fact]
    public void F6CyclesCanvasCommandLineToolPanelAndAiPanelInBothDirections()
    {
        Assert.Equal(new[] { CadPane.Canvas, CadPane.CommandLine, CadPane.ToolPanel, CadPane.AiAssistant }, CadPaneNavigation.Order);
        var forward = new List<CadPane>(); CadPane? pane = null;
        for (var i = 0; i < 5; i++) forward.Add((pane = CadPaneNavigation.Next(pane, backwards: false, All))!.Value);
        Assert.Equal(new[] { CadPane.Canvas, CadPane.CommandLine, CadPane.ToolPanel, CadPane.AiAssistant, CadPane.Canvas }, forward);
        var backward = new List<CadPane>(); pane = null;
        for (var i = 0; i < 5; i++) backward.Add((pane = CadPaneNavigation.Next(pane, backwards: true, All))!.Value);
        Assert.Equal(new[] { CadPane.AiAssistant, CadPane.ToolPanel, CadPane.CommandLine, CadPane.Canvas, CadPane.AiAssistant }, backward);
    }

    [Fact]
    public void F6SkipsPanesThatAreNotShownAndDoesNothingWithoutAnotherPane()
    {
        bool NoToolOrAi(CadPane pane) => pane is CadPane.Canvas or CadPane.CommandLine;
        Assert.Equal(CadPane.Canvas, CadPaneNavigation.Next(CadPane.CommandLine, backwards: false, NoToolOrAi));
        Assert.Equal(CadPane.CommandLine, CadPaneNavigation.Next(CadPane.Canvas, backwards: true, NoToolOrAi));
        Assert.Equal(CadPane.AiAssistant, CadPaneNavigation.Next(CadPane.Canvas, backwards: false, p => p == CadPane.AiAssistant));
        Assert.Null(CadPaneNavigation.Next(CadPane.Canvas, backwards: false, p => p == CadPane.Canvas));
        Assert.Null(CadPaneNavigation.Next(null, backwards: true, _ => false));
        Assert.Equal(CadPane.CommandLine, CadPaneNavigation.Next(CadShortcutAction.NextPane, CadPane.Canvas, All));
        Assert.Equal(CadPane.AiAssistant, CadPaneNavigation.Next(CadShortcutAction.PreviousPane, CadPane.Canvas, All));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadPaneNavigation.Next(CadShortcutAction.Confirm, null, All));
    }

    [Fact]
    public void F6IsAnApplicationGestureThatNoOtherScopeShadows()
    {
        Assert.Equal(CadShortcutAction.NextPane, CadShortcuts.Find(CadShortcutScope.Application, CadKey.F6, CadKeyModifiers.None)?.Action);
        Assert.Equal(CadShortcutAction.PreviousPane, CadShortcuts.Find(CadShortcutScope.Application, CadKey.F6, CadKeyModifiers.Shift)?.Action);
        Assert.Null(CadShortcuts.Find(CadShortcutScope.Application, CadKey.F6, CadKeyModifiers.Control));
        Assert.Equal("F6", CadShortcuts.All.First(s => s.Action == CadShortcutAction.NextPane).DisplayGesture);
        Assert.Equal("Shift+F6", CadShortcuts.All.First(s => s.Action == CadShortcutAction.PreviousPane).DisplayGesture);
        Assert.All(CadShortcuts.All.Where(s => s.Key == CadKey.F6), s => Assert.Equal(CadShortcutScope.Application, s.Scope));
    }
}
