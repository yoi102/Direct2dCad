using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Drawing;
using Direct2dCad.ViewModels.Services.Geometry;
using Direct2dCad.ViewModels.Services.Styling;
using Direct2dCad.ViewModels.Services.Text;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>
/// Drawing with an explicit colour needs a graphic style, and drawing with a fill default a fill style and perhaps a
/// hatch pattern. They belong to the entity's undo step: undo removes them, redo brings back the same ids, and
/// drawing never leaves styles behind in the document or a saved file.
/// </summary>
public sealed class DrawingStyleUndoTests
{
    private static readonly CadColor Red = CadColor.FromRgb(200, 30, 40);

    public static TheoryData<string> Tools => ["Line", "Rectangle", "Circle", "Arc", "Ellipse", "EllipseArc", "Polyline", "Spline", "Polygon", "Text"];

    [Theory]
    [MemberData(nameof(Tools))]
    public void UndoRemovesTheStyleWithTheEntityAndRedoRestoresTheSameId(string tool)
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { UseLayerColor = false, StrokeColor = Red });
        var document = editor.Document;
        var stylesBefore = document.Styles.Keys.ToHashSet();

        Draw(creator, tool);

        var entity = Assert.Single(document.Entities.Values);
        var styleId = Assert.NotNull(entity.GetGraphicStyleId());
        var style = Assert.IsType<CadGraphicStyle>(document.Styles[styleId]);
        Assert.Equal(Red, style.StrokeColor);
        Assert.DoesNotContain(styleId, stylesBefore);
        Assert.Equal(stylesBefore.Count + 1, document.Styles.Count);
        // One undo step, named after the entity rather than "Command Batch".
        Assert.StartsWith("Add ", editor.DocumentCommands.NextUndoName);

        editor.Undo();
        Assert.True(entity.IsErased);
        Assert.True(stylesBefore.SetEquals(document.Styles.Keys));
        Assert.False(editor.DocumentCommands.CanUndo);

        editor.Redo();
        Assert.False(entity.IsErased);
        Assert.Same(style, document.Styles[styleId]);
        Assert.Equal(styleId, entity.GetGraphicStyleId());
    }

    [Fact]
    public void RepeatedDrawAndUndoLeavesNoStyles()
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { UseLayerColor = false, StrokeColor = Red });
        var stylesBefore = editor.Document.Styles.Count;

        for (var i = 0; i < 5; i++)
        {
            creator.AddLine(new(0, i), new(10, i));
            editor.Undo();
        }

        Assert.Equal(stylesBefore, editor.Document.Styles.Count);
    }

    [Fact]
    public void DrawingAgainInTheSameColourReusesTheStyle()
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { UseLayerColor = false, StrokeColor = Red });
        var document = editor.Document;
        var stylesBefore = document.Styles.Count;

        creator.AddLine(new(0, 0), new(10, 0));
        creator.AddLine(new(0, 5), new(10, 5));
        var styleIds = document.Entities.Values.Select(entity => entity.GetGraphicStyleId()).Distinct().ToArray();
        var styleId = Assert.NotNull(Assert.Single(styleIds));
        Assert.Equal(stylesBefore + 1, document.Styles.Count);

        editor.Undo();
        Assert.True(document.Styles.ContainsKey(styleId));
        editor.Undo();
        Assert.Equal(stylesBefore, document.Styles.Count);
        editor.Redo();
        editor.Redo();
        Assert.All(document.Entities.Values, entity => Assert.Equal(styleId, entity.GetGraphicStyleId()));
    }

    [Fact]
    public void FailedCreationLeavesNeitherStyleNorHistory()
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { UseLayerColor = false, StrokeColor = Red });
        var document = editor.Document;
        document.GetLayer(LayerId.Default).SetLocked(true);
        var stylesBefore = document.Styles.Count;

        Assert.Throws<InvalidOperationException>(() => creator.AddLine(new(0, 0), new(10, 0)));

        Assert.Equal(stylesBefore, document.Styles.Count);
        Assert.DoesNotContain(document.Entities.Values, entity => !entity.IsErased);
        Assert.False(editor.DocumentCommands.CanUndo);
    }

    [Fact]
    public void LayerColourAndPreviewsCreateNoStyle()
    {
        var (editor, creator, resolver) = Create(new TestDrawingDefaults { UseLayerColor = true, StrokeColor = Red });
        var stylesBefore = editor.Document.Styles.Count;

        _ = resolver.CreateLineTransientStyle();
        _ = resolver.CreateCircleTransientStyle();
        _ = resolver.CreatePolylineTransientStyle(includeFill: true);
        _ = resolver.CreateTextTransientStyle();
        creator.AddLine(new(0, 0), new(10, 0));

        Assert.Equal(stylesBefore, editor.Document.Styles.Count);
        Assert.Null(Assert.Single(editor.Document.Entities.Values).GetGraphicStyleId());
    }

    public static TheoryData<string> FillTools => ["Rectangle", "Circle", "Ellipse", "Polyline", "Spline", "Polygon"];

    private static readonly FillStyleChoice RedSolid =
        new(new FillStyleOption(null, "Solid Fill", FillStyleOptionKind.Solid, "Solid Fill"), Red);

    private static readonly FillStyleChoice RedGrid =
        new(new FillStyleOption(null, "Grid", FillStyleOptionKind.Hatch, "Grid"), Red);

    [Theory]
    [MemberData(nameof(FillTools))]
    public void UndoRemovesTheFillStyleAndPatternWithTheEntityAndRedoRestoresThem(string tool)
    {
        // The fill default is only a description; the style and its hatch pattern belong to the entity's undo step.
        var (editor, creator, _) = Create(new TestDrawingDefaults { Fill = RedGrid, Closed = true });
        var document = editor.Document;
        var stylesBefore = document.Styles.Keys.ToHashSet();
        var patternsBefore = document.HatchPatterns.Keys.ToHashSet();

        Draw(creator, tool);

        var entity = Assert.Single(document.Entities.Values);
        var styleId = Assert.NotNull(entity.GetFillStyleId());
        var style = Assert.IsType<CadHatchFillStyle>(document.Styles[styleId]);
        var pattern = document.HatchPatterns[style.PatternId];
        Assert.Equal(Red, style.ForegroundColor);
        Assert.Equal("Grid", pattern.Name);
        Assert.DoesNotContain(styleId, stylesBefore);
        Assert.DoesNotContain(pattern.Id, patternsBefore);
        Assert.StartsWith("Add ", editor.DocumentCommands.NextUndoName);

        editor.Undo();
        Assert.True(entity.IsErased);
        Assert.True(stylesBefore.SetEquals(document.Styles.Keys));
        Assert.True(patternsBefore.SetEquals(document.HatchPatterns.Keys));
        Assert.False(editor.DocumentCommands.CanUndo);

        editor.Redo();
        Assert.False(entity.IsErased);
        Assert.Equal(styleId, entity.GetFillStyleId());
        Assert.Same(style, document.Styles[styleId]);
        Assert.Same(pattern, document.HatchPatterns[pattern.Id]);
    }

    [Fact]
    public void DrawingAgainWithTheSameFillReusesTheStyle()
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { Fill = RedSolid });
        var document = editor.Document;
        var stylesBefore = document.Styles.Count;

        creator.AddCircleIfValid(new(0, 0), 5);
        creator.AddCircleIfValid(new(20, 0), 5);
        var styleIds = document.Entities.Values.Select(entity => entity.GetFillStyleId()).Distinct().ToArray();
        var styleId = Assert.NotNull(Assert.Single(styleIds));
        Assert.Equal(stylesBefore + 1, document.Styles.Count);

        editor.Undo();
        Assert.True(document.Styles.ContainsKey(styleId));
        editor.Undo();
        Assert.Equal(stylesBefore, document.Styles.Count);
        editor.Redo();
        editor.Redo();
        Assert.All(document.Entities.Values, entity => Assert.Equal(styleId, entity.GetFillStyleId()));
    }

    [Fact]
    public void AnEqualFillStyleAlreadyInTheDocumentIsReused()
    {
        var (editor, creator, _) = Create(new TestDrawingDefaults { Fill = RedSolid });
        var document = editor.Document;
        var existing = document.CreateSolidFillStyle("Site red", Red);
        var stylesBefore = document.Styles.Count;

        creator.AddRectangleIfValid(CadRectD.FromLTRB(0, 0, 10, 10));

        Assert.Equal(existing, Assert.Single(document.Entities.Values).GetFillStyleId());
        Assert.Equal(stylesBefore, document.Styles.Count);
    }

    [Theory]
    [InlineData("Solid")]
    [InlineData("Hatch")]
    [InlineData("Gradient")]
    public void FillPreviewsCreateNothingAndShowTheFillTheDrawnEntityGets(string kind)
    {
        var document = CadDocument.Create("Fill preview");
        var fill = kind switch
        {
            "Solid" => RedSolid,
            "Hatch" => RedGrid,
            _ => new FillStyleChoice(
                new FillStyleOption(
                    document.CreateGradientFillStyle("Sky", CadGradientKind.Linear, [new(0, Red), new(1, CadColor.Blue)]),
                    "Sky",
                    FillStyleOptionKind.Gradient),
                Red)
        };
        var (editor, creator, resolver) = Create(new TestDrawingDefaults { Fill = fill, Closed = true }, document);
        var stylesBefore = document.Styles.Count;
        var patternsBefore = document.HatchPatterns.Count;

        var preview = resolver.CreateCircleTransientStyle();
        _ = resolver.CreatePolygonTransientStyle();
        _ = resolver.CreatePolylineTransientStyle(includeFill: true);
        Assert.Equal(stylesBefore, document.Styles.Count);
        Assert.Equal(patternsBefore, document.HatchPatterns.Count);
        Assert.False(editor.DocumentCommands.CanUndo);

        creator.AddCircleIfValid(new(0, 0), 5);
        var drawn = new CadPreviewStyleService(document, CadUserSettings.CreateDefault())
            .CreateEntityPreviewStyle(Assert.Single(document.Entities.Values));
        Assert.True(drawn.FillColor is not null || drawn.HatchFill is not null || drawn.GradientFill is not null);
        Assert.Equal(drawn.FillColor, preview.FillColor);
        Assert.Equal(drawn.HatchFill?.ForegroundColor, preview.HatchFill?.ForegroundColor);
        Assert.Equal(drawn.HatchFill?.HatchScale, preview.HatchFill?.HatchScale);
        Assert.Equal(drawn.HatchFill?.HatchAngle, preview.HatchFill?.HatchAngle);
        Assert.Equal(drawn.HatchFill?.HatchOrigin, preview.HatchFill?.HatchOrigin);
        Assert.Equal(drawn.HatchFill?.Lines ?? [], preview.HatchFill?.Lines ?? []);
        Assert.Equal(drawn.GradientFill?.Kind, preview.GradientFill?.Kind);
        Assert.Equal(drawn.GradientFill?.Stops ?? [], preview.GradientFill?.Stops ?? []);
    }

    private static void Draw(CadDrawingEntityCreator creator, string tool)
    {
        CadPointD[] points = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        switch (tool)
        {
            case "Line": creator.AddLine(points[0], points[2]); break;
            case "Rectangle": creator.AddRectangleIfValid(CadRectD.FromLTRB(0, 0, 10, 10)); break;
            case "Circle": creator.AddCircleIfValid(points[0], 5); break;
            case "Arc": creator.AddArcIfValid(new ArcDrawingGeometry(points[0], 5, 0, Math.PI / 2)); break;
            case "Ellipse": creator.AddEllipseIfValid(points[0], 8, 4); break;
            case "EllipseArc": creator.AddEllipseArcIfValid(new EllipseArcDrawingGeometry(points[0], 8, 4, 0, Math.PI)); break;
            case "Polyline": creator.AddPolyline(points); break;
            case "Spline": creator.AddSpline(points); break;
            case "Polygon": creator.AddPolygon(points); break;
            case "Text": creator.AddText(points[0], "Note", null, CadText.DefaultInvertedMarginFactor, 0); break;
            default: throw new ArgumentOutOfRangeException(nameof(tool));
        }
    }

    private static (CadEditor Editor, CadDrawingEntityCreator Creator, CadDrawingStyleResolver Resolver) Create(
        TestDrawingDefaults defaults, CadDocument? drawing = null)
    {
        var editor = new CadEditor(drawing ?? CadDocument.Create("Drawing styles"));
        var document = editor.Document;
        var resolver = new CadDrawingStyleResolver(
            document,
            document.GetLayer(LayerId.Default),
            defaults,
            new CadPreviewStyleService(document, CadUserSettings.CreateDefault()));
        var creator = new CadDrawingEntityCreator(
            editor,
            LayerId.Default,
            defaults,
            resolver,
            new CadTextMeasurementService(document, new UnmeasuredText(), editor.Viewport),
            () => { });
        return (editor, creator, resolver);
    }

    private sealed class UnmeasuredText : ICadTextMetrics
    {
        public IReadOnlyList<CadTextBoundsMeasurement> MeasurePendingTextBounds(CadDocument document) => [];

        public bool TryMeasureTextBounds(CadDocument document, string text, CadPointD position, double height,
            StyleId? textStyleId, out CadRectD bounds)
        {
            bounds = CadRectD.Empty;
            return false;
        }
    }

    /// <summary>Every tool draws with the same colour and fill settings and otherwise plain defaults.</summary>
    private sealed class TestDrawingDefaults : ICadDrawingDefaults
    {
        public CadColor StrokeColor { get; init; } = CadColor.White;
        public bool UseLayerColor { get; init; } = true;
        public FillStyleChoice? Fill { get; init; }
        public bool Closed { get; init; }

        public CadStrokeStyle LineStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle PolylineStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle PolygonStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle SplineStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle CircleStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle EllipseStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle RectangleStrokeStyle => CadStrokeStyle.Default;
        public CadStrokeStyle ArcStrokeStyle => CadStrokeStyle.Default;
        public string EntityName => "Drawn";
        public CadColor LineStrokeColor => StrokeColor;
        public bool LineUseLayerColor => UseLayerColor;
        public double LineLineWeight => 0.25;
        public bool LineUseLayerLineWeight => true;
        public int LineZIndex => 0;
        public bool LineIsVisible => true;
        public CadColor PolylineStrokeColor => StrokeColor;
        public bool PolylineUseLayerColor => UseLayerColor;
        public double PolylineLineWeight => 0.25;
        public bool PolylineUseLayerLineWeight => true;
        public int PolylineZIndex => 0;
        public bool PolylineIsVisible => true;
        public bool PolylineClosed => Closed;
        public FillStyleChoice? PolylineFill => Fill;
        public CadColor PolygonStrokeColor => StrokeColor;
        public bool PolygonUseLayerColor => UseLayerColor;
        public double PolygonLineWeight => 0.25;
        public bool PolygonUseLayerLineWeight => true;
        public int PolygonZIndex => 0;
        public bool PolygonIsVisible => true;
        public FillStyleChoice? PolygonFill => Fill;
        public CadColor SplineStrokeColor => StrokeColor;
        public bool SplineUseLayerColor => UseLayerColor;
        public double SplineLineWeight => 0.25;
        public bool SplineUseLayerLineWeight => true;
        public int SplineZIndex => 0;
        public bool SplineIsVisible => true;
        public bool SplineClosed => Closed;
        public FillStyleChoice? SplineFill => Fill;
        public CadColor CircleStrokeColor => StrokeColor;
        public bool CircleUseLayerColor => UseLayerColor;
        public double CircleLineWeight => 0.25;
        public bool CircleUseLayerLineWeight => true;
        public int CircleZIndex => 0;
        public bool CircleIsVisible => true;
        public FillStyleChoice? CircleFill => Fill;
        public CadColor EllipseStrokeColor => StrokeColor;
        public bool EllipseUseLayerColor => UseLayerColor;
        public double EllipseLineWeight => 0.25;
        public bool EllipseUseLayerLineWeight => true;
        public int EllipseZIndex => 0;
        public bool EllipseIsVisible => true;
        public FillStyleChoice? EllipseFill => Fill;
        public CadColor RectangleStrokeColor => StrokeColor;
        public bool RectangleUseLayerColor => UseLayerColor;
        public double RectangleLineWeight => 0.25;
        public bool RectangleUseLayerLineWeight => true;
        public int RectangleZIndex => 0;
        public bool RectangleIsVisible => true;
        public FillStyleChoice? RectangleFill => Fill;
        public double RectangleCornerRadiusX => 0;
        public double RectangleCornerRadiusY => 0;
        public string Text => "Note";
        public double TextRotationDegrees => 0;
        public bool TextInverted => false;
        public double TextInvertedMarginFactor => CadText.DefaultInvertedMarginFactor;
        public CadColor TextStrokeColor => StrokeColor;
        public bool TextUseLayerColor => UseLayerColor;
        public double TextLineWeight => 0.25;
        public bool TextUseLayerLineWeight => true;
        public int TextZIndex => 0;
        public bool TextIsVisible => true;
        public StyleId? TextStyleId => null;
        public CadColor ArcStrokeColor => StrokeColor;
        public bool ArcUseLayerColor => UseLayerColor;
        public double ArcLineWeight => 0.25;
        public bool ArcUseLayerLineWeight => true;
        public int ArcZIndex => 0;
        public bool ArcIsVisible => true;
    }
}
