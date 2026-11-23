using System.Globalization;
using Direct2dCad.Db.Cad.Settings;

namespace Direct2dCad.CommandLine.Tests;

public sealed class CadCommandLineServiceInputTests
{
    [Theory]
    [InlineData("12,5")]
    [InlineData("@3,4")]
    [InlineData("10<45")]
    public void PointSyntaxIsReportedWhenTheStepExpectsANumber(string input)
    {
        var context = new RecordingContext { ExpectsScalarInput = true };

        var result = new CadCommandLineService().Execute(input, context);

        Assert.False(result.Success);
        Assert.Contains("number is expected", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(context.Points);
        Assert.Empty(context.Scalars);
    }

    [Fact]
    public void NumbersAndPointsStillWorkWhereEachIsAccepted()
    {
        var service = new CadCommandLineService();
        var scalarStep = new RecordingContext { ExpectsScalarInput = true };
        Assert.True(service.Execute("12.5", scalarStep).Success);
        Assert.Equal([12.5], scalarStep.Scalars);

        var pointStep = new RecordingContext();
        Assert.True(service.Execute("12,5", pointStep).Success);
        Assert.Equal([new CadCommandLinePoint(12, 5)], pointStep.Points);
    }

    [Fact]
    public void NullInputWithAnActiveDocumentIsAnOrdinaryFailure()
    {
        var context = new RecordingContext();

        var result = new CadCommandLineService().Execute(null!, context);

        Assert.False(result.Success);
        Assert.Empty(context.Points);
    }

    [Fact]
    public void PointEchoUsesInvariantNumbersWhateverTheCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var result = new CadCommandLineService().Execute("1.5,-2.25", new RecordingContext());

            Assert.True(result.Success);
            Assert.Equal("Point accepted: 1.5,-2.25", result.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("x<45", "Polar point format must be distance<angle.")]
    [InlineData("@x<45", "Polar point format must be @distance<angle.")]
    public void PolarErrorNamesTheFormThatWasTyped(string input, string expected)
    {
        Assert.False(CadCommandLinePointParser.TryParse(input, new CadCommandLinePoint(0, 0), out _, out var error));
        Assert.Equal(expected, error);
    }

    private sealed class RecordingContext : ICadCommandLineContext
    {
        public List<CadCommandLinePoint> Points { get; } = [];
        public List<double> Scalars { get; } = [];
        public bool ExpectsScalarInput { get; init; }
        public string DocumentName => "Test";
        public int EntityCount => 0;
        public int SelectionCount => 0;
        public CadCommandLineDrawingMode ToolMode => CadCommandLineDrawingMode.Line;
        public bool CanUndo => false;
        public bool CanRedo => false;
        public CadCommandLinePoint? LastInputPoint => new CadCommandLinePoint(0, 0);
        public CadUnit Unit => CadUnit.Millimeter;
        public void SetToolMode(CadCommandLineDrawingMode mode) { }
        public void Cancel() { }
        public void Undo() { }
        public void Redo() { }
        public void FitToWindow() { }
        public int SelectAll() => 0;
        public int DeleteSelection() => 0;
        public CadCommandLineClipboardSummary? CopySelection() => null;
        public CadCommandLineClipboardSummary? BeginPaste() => null;
        public bool SubmitDrawingPoint(CadCommandLinePoint point)
        {
            Points.Add(point);
            return true;
        }
        public bool SubmitScalarInput(double value)
        {
            Scalars.Add(value);
            return true;
        }
        public bool CompleteCurrentDrawing() => false;
        public CadCommandLineRenderStatistics? GetRenderStatistics() => null;
    }
}
