using System.Globalization;
using Direct2dCad.CommandLine;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels.Tests;

public sealed class InvariantNumberInputTests
{
    [Fact]
    public void DynamicInputShowsAndReadsNumbersLikeTheCommandLine()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            using var context = new CadToolboxTestContext();
            var vm = context.Document;
            vm.SetViewportSize(800, 600);
            vm.SetToolMode(CadCanvasToolMode.Line);
            vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(new CadPointD(10, 20)));
            var x = vm.DynamicInputFields.Single(field => field.Key == "X");

            x.Text = "1.25";
            Assert.True(vm.SubmitDynamicInput());
            Assert.Equal(1.25, vm.DrawingAnchor!.Value.X);

            vm.Escape();
            vm.SetToolMode(CadCanvasToolMode.Line);
            vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(new CadPointD(10.5, 20)));
            x = vm.DynamicInputFields.Single(field => field.Key == "X");
            Assert.DoesNotContain(",", x.Text);
            // "12,5" is the point syntax on the command line, so it is not 12.5 here either.
            x.Text = "12,5";
            Assert.False(vm.SubmitDynamicInput());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void FilletSizeStepRejectsPointSyntaxInsteadOfCommittingWithTheOldRadius()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        var first = vm.CadEditor.AddLine(default, new CadPointD(100, 0));
        var second = vm.CadEditor.AddLine(default, new CadPointD(0, 100));
        vm.SelectEntities([first, second]);
        vm.SetToolMode(CadCanvasToolMode.Fillet);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        var result = new CadCommandLineService().Execute("12,5", vm);

        Assert.False(result.Success);
        Assert.Contains("number is expected", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.True(new CadCommandLineService().Execute("12.5", vm).Success);
        Assert.Equal(12.5, vm.EditDistance);
    }
}
