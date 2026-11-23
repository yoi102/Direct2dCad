using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

public sealed class EntityPropertyPanelBehaviorTests
{
    [Theory]
    [InlineData(TestEntityKind.Image)]
    [InlineData(TestEntityKind.Ole)]
    public void FrameEditsByEdgesAndBySizeAreUndoableAndUndoUpdatesThePanel(TestEntityKind kind)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var entity = CadEntityTestCases.Add(editor.Document, kind);
        var panel = new FramePanel(EntityPropertyContractTests.Select(context, entity));

        panel.Right = 60;
        Assert.Equal(CadRectD.FromLTRB(0, 0, 60, 30), panel.Bounds(entity));
        // Editing one edge keeps the centre and size fields in step.
        Assert.Equal(30, panel.CenterX);
        Assert.Equal(60, panel.Width);

        panel.Height = 10;
        Assert.Equal(CadRectD.FromLTRB(0, 10, 60, 20), panel.Bounds(entity));
        Assert.Equal(10, panel.Bottom);
        Assert.Equal(20, panel.Top);

        editor.Undo();
        context.Publish();
        Assert.Equal(CadRectD.FromLTRB(0, 0, 60, 30), panel.Bounds(entity));
        Assert.Equal(30, panel.Height);
        editor.Undo();
        context.Publish();
        Assert.Equal(CadRectD.FromLTRB(0, 0, 40, 30), panel.Bounds(entity));
        Assert.Equal(40, panel.Right);
        Assert.Equal(40, panel.Width);
    }

    [Theory]
    [InlineData(TestEntityKind.Image, "nan-edge")]
    [InlineData(TestEntityKind.Image, "collapsed")]
    [InlineData(TestEntityKind.Image, "zero-width")]
    [InlineData(TestEntityKind.Image, "nan-opacity")]
    [InlineData(TestEntityKind.Ole, "nan-edge")]
    [InlineData(TestEntityKind.Ole, "collapsed")]
    [InlineData(TestEntityKind.Ole, "zero-width")]
    [InlineData(TestEntityKind.Ole, "nan-opacity")]
    public void InvalidFrameInputIsRejectedAndThePanelShowsTheDocument(TestEntityKind kind, string input)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var entity = CadEntityTestCases.Add(editor.Document, kind);
        var panel = new FramePanel(EntityPropertyContractTests.Select(context, entity));
        var history = editor.CreateDocumentHistorySnapshot();

        switch (input)
        {
            case "nan-edge": panel.Left = double.NaN; break;
            case "collapsed": panel.Right = 0; break;
            case "zero-width": panel.Width = 0; break;
            case "nan-opacity": panel.Opacity = double.NaN; break;
        }

        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(CadRectD.FromLTRB(0, 0, 40, 30), panel.Bounds(entity));
        Assert.Equal(0, panel.Left);
        Assert.Equal(40, panel.Right);
        Assert.Equal(40, panel.Width);
        Assert.Equal(1, panel.Opacity);
    }

    [Theory]
    [InlineData(TestEntityKind.Image)]
    [InlineData(TestEntityKind.Ole)]
    public void OpacityIsClampedAndARejectedValueIsNotLeftInThePanel(TestEntityKind kind)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var entity = CadEntityTestCases.Add(editor.Document, kind);
        var panel = new FramePanel(EntityPropertyContractTests.Select(context, entity));

        panel.Opacity = -2;
        context.Publish();
        Assert.Equal(0, panel.EntityOpacity(entity));
        Assert.Equal(0, panel.Opacity);

        // Already at the lower limit, so nothing changes; the panel must still show the real value.
        var history = editor.CreateDocumentHistorySnapshot();
        panel.Opacity = -5;
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(0, panel.Opacity);

        editor.Undo();
        context.Publish();
        Assert.Equal(1, panel.EntityOpacity(entity));
        Assert.Equal(1, panel.Opacity);
    }

    [Fact]
    public void ImageRotationIsUndoableAndRejectsNonFiniteInput()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var image = (CadImage)CadEntityTestCases.Add(editor.Document, TestEntityKind.Image);
        var panel = Assert.IsType<ImagePropertyViewModel>(EntityPropertyContractTests.Select(context, image));
        Assert.Equal(1, panel.PixelWidth);
        Assert.True(panel.SupportsRotation);

        panel.RotationDegrees = 90;
        Assert.Equal(Math.PI / 2, image.RotationRadians, 9);

        var history = editor.CreateDocumentHistorySnapshot();
        panel.RotationDegrees = double.PositiveInfinity;
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(90, panel.RotationDegrees, 9);

        editor.Undo();
        context.Publish();
        Assert.Equal(0, image.RotationRadians);
        Assert.Equal(0, panel.RotationDegrees);
    }

    [Fact]
    public void FrameFieldsUseTheDocumentUnit()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        editor.Document.DocumentSettings.SetUnit(CadUnit.Centimeter);
        var image = (CadImage)CadEntityTestCases.Add(editor.Document, TestEntityKind.Image);
        var panel = Assert.IsType<ImagePropertyViewModel>(EntityPropertyContractTests.Select(context, image));
        Assert.Equal(4, panel.Right, 9);

        panel.Width = 10;

        Assert.Equal(100, image.FrameBounds.Width, 9);
        Assert.Equal(20, image.FrameBounds.Center.X, 9);
    }

    [Fact]
    public void BlockDefinitionPanelShowsTheDefinitionAndAppliesTheBasePointUndoably()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        document.DocumentSettings.SetUnit(CadUnit.Centimeter);
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        document.AddBlockReference(reference.DefinitionBlockId, new CadPointD(80, 0));
        var snackbar = new RecordingSnackbarService();
        var panel = new BlockDefinitionPropertyViewModel(context.Document, reference.DefinitionBlockId, snackbar);

        Assert.Equal("Fixture", panel.Name);
        Assert.Equal(1, panel.EntityCount);
        Assert.Equal(2, panel.ReferenceCount);
        Assert.True(panel.IsEditable);
        Assert.True(panel.ApplyBasePointCommand.CanExecute(null));

        panel.BasePointX = 1.5;
        panel.BasePointY = -2;
        panel.ApplyBasePointCommand.Execute(null);
        Assert.Equal(new CadPointD(15, -20), document.GetBlock(reference.DefinitionBlockId).BasePoint);

        editor.Undo();
        panel.RefreshFromDefinition();
        Assert.Equal(CadPointD.Origin, document.GetBlock(reference.DefinitionBlockId).BasePoint);
        Assert.Equal(0, panel.BasePointX);
        Assert.Equal(0, panel.BasePointY);
        Assert.Empty(snackbar.Messages);
    }

    [Fact]
    public void BlockDefinitionPanelRejectsNonFiniteAndReadOnlyDefinitions()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        var panel = new BlockDefinitionPropertyViewModel(context.Document, reference.DefinitionBlockId, new RecordingSnackbarService());
        var history = editor.CreateDocumentHistorySnapshot();

        panel.BasePointX = double.NaN;
        panel.ApplyBasePointCommand.Execute(null);
        Assert.True(editor.DocumentHistoryEquals(history));

        document.GetBlock(reference.DefinitionBlockId).SetReadOnly(true);
        panel.RefreshFromDefinition();
        Assert.False(panel.IsEditable);
        Assert.False(panel.ApplyBasePointCommand.CanExecute(null));

        document.GetBlock(reference.DefinitionBlockId).SetReadOnly(false);
        editor.DeleteEntities([reference.Id]);
        editor.DeleteBlock(reference.DefinitionBlockId);
        panel.RefreshFromDefinition();
        Assert.False(panel.IsEditable);
        Assert.False(panel.ApplyBasePointCommand.CanExecute(null));
    }

    [Fact]
    public void SelectingABlockDefinitionInTheToolboxShowsItsPanel()
    {
        using var context = new CadToolboxTestContext();
        var reference = (CadBlockReference)CadEntityTestCases.Add(context.Document.CadEditor.Document, TestEntityKind.Block);
        context.Properties.Attach(context.Document);

        context.GetService<IPublisher<CadBlockDefinitionSelectionChangedMessage>>()
            .Publish(new CadBlockDefinitionSelectionChangedMessage(context.Document, reference.DefinitionBlockId));

        var panel = Assert.IsType<BlockDefinitionPropertyViewModel>(context.Properties.Entity);
        Assert.Equal(reference.DefinitionBlockId, panel.BlockId);
    }

    [Fact]
    public void MultiSelectionShowsMixedValuesAndAppliesOneUndoableEditToAll()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var layer = document.CreateLayer("Target", CadColor.Blue, CadLineWeight.Default);
        var first = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var second = document.AddCircle(new CadPointD(20, 0), 5, layer);
        second.SetZIndex(3);
        var panel = SelectMany(context, first, second);

        Assert.False(panel.IsSameType);
        Assert.True(panel.HasMixedLayer);
        Assert.Null(panel.SelectedLayerOption);
        Assert.True(panel.HasMixedZIndex);
        Assert.Null(panel.ZIndex);
        Assert.False(panel.HasMixedVisibility);
        Assert.True(panel.IsVisible);
        Assert.False(panel.SupportsFill);
        Assert.Equal(2, panel.SelectedCount);

        panel.ZIndex = 7;
        Assert.Equal(7, first.ZIndex);
        Assert.Equal(7, second.ZIndex);
        context.Publish();
        Assert.False(panel.HasMixedZIndex);

        panel.SelectedLayerOption = panel.LayerOptions.Single(option => option.LayerId == layer);
        Assert.Equal(layer, first.LayerId);

        editor.Undo();
        context.Publish();
        Assert.Equal(LayerId.Default, first.LayerId);
        Assert.Equal(layer, second.LayerId);
        Assert.True(panel.HasMixedLayer);
        editor.Undo();
        context.Publish();
        Assert.Equal(0, first.ZIndex);
        Assert.Equal(3, second.ZIndex);
        Assert.True(panel.HasMixedZIndex);
    }

    [Fact]
    public void MultiSelectionFillAndColorSourceEditsCoverEveryEntity()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var circle = document.AddCircle(new CadPointD(0, 0), 5);
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(10, 0, 20, 10));
        var panel = SelectMany(context, circle, rectangle);
        Assert.True(panel.SupportsFill);
        Assert.False(panel.HasMixedFillStyle);

        panel.SelectedFillStyleOption = panel.FillStyleOptions.First(option => option.Kind == FillStyleOptionKind.Solid);
        Assert.NotNull(circle.FillStyleId);
        Assert.Equal(circle.FillStyleId, rectangle.FillStyleId);

        panel.SelectedColorSourceOption = panel.ColorSourceOptions.Single(option => option.Value == CadColorSource.Explicit);
        context.Publish();
        Assert.True(panel.ColorControlsEnabled);
        panel.StrokeColor = CadColor.Red;
        context.Publish();
        Assert.False(panel.HasMixedStrokeColor);
        Assert.Equal(CadColor.Red, panel.StrokeColor);

        editor.Undo();
        editor.Undo();
        editor.Undo();
        context.Publish();
        Assert.Null(circle.FillStyleId);
        Assert.Null(rectangle.FillStyleId);
        Assert.Equal(CadColorSource.ByLayer, circle.ColorSource);
        Assert.Equal(CadColorSource.ByLayer, panel.SelectedColorSourceOption!.Value);
    }

    [Fact]
    public void MultiSelectionRejectsInvalidOpacityAndLineWeightWithoutChangingTheDocument()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var image = CadEntityTestCases.Add(document, TestEntityKind.Image);
        var ole = CadEntityTestCases.Add(document, TestEntityKind.Ole);
        var panel = SelectMany(context, image, ole);
        Assert.True(panel.SupportsOpacity);
        Assert.Equal(1, panel.Opacity);
        var history = editor.CreateDocumentHistorySnapshot();

        panel.Opacity = double.NaN;

        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(1, panel.Opacity);

        panel.Opacity = 0.25;
        Assert.Equal(0.25, ((CadImage)image).Opacity);
        Assert.Equal(0.25, ((CadOleObject)ole).Opacity);

        var lines = new[]
        {
            document.AddLine(CadPointD.Origin, new CadPointD(10, 0)),
            document.AddLine(CadPointD.Origin, new CadPointD(0, 10))
        };
        var linePanel = SelectMany(context, lines[0], lines[1]);
        linePanel.UseByLayerLineWeight = false;
        context.Publish();
        var weight = linePanel.LineWeight;
        history = editor.CreateDocumentHistorySnapshot();

        linePanel.LineWeight = -1;

        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(weight, linePanel.LineWeight);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddedVertexLandsBetweenItsNeighboursInTheDocumentUnit(bool spline)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        document.DocumentSettings.SetUnit(CadUnit.Inch);
        CadPointD[] points = [new(0, 0), new(254, 0), new(254, 254)];
        CadEntity entity = spline ? document.AddSpline(points) : document.AddPolyline(points);
        var panel = EntityPropertyContractTests.Select(context, entity);

        if (panel is SplinePropertyViewModel splinePanel)
        {
            splinePanel.SelectedFitPoint = splinePanel.FitPoints[0];
            splinePanel.AddFitPointAfterSelectedCommand.Execute(null);
        }
        else
        {
            var polylinePanel = Assert.IsType<PolylinePropertyViewModel>(panel);
            polylinePanel.SelectedVertex = polylinePanel.Vertices[0];
            polylinePanel.AddVertexAfterSelectedCommand.Execute(null);
        }

        var stored = spline ? ((CadSpline)entity).FitPoints : ((CadPolyline)entity).Points;
        Assert.Equal(4, stored.Count);
        Assert.True(stored[1].NearEquals(new CadPointD(127, 0), 1e-6), $"Inserted at {stored[1]}");

        editor.Undo();
        context.Publish();
        stored = spline ? ((CadSpline)entity).FitPoints : ((CadPolyline)entity).Points;
        Assert.Equal(3, stored.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANonFiniteVertexIsRejectedAndTheFieldShowsTheStoredValue(bool spline)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var entity = CadEntityTestCases.Add(editor.Document, spline ? TestEntityKind.Spline : TestEntityKind.Polyline);
        var panel = EntityPropertyContractTests.Select(context, entity);
        var row = panel is SplinePropertyViewModel splinePanel
            ? splinePanel.FitPoints[1]
            : Assert.IsType<PolylinePropertyViewModel>(panel).Vertices[1];
        var history = editor.CreateDocumentHistorySnapshot();

        row.X = double.NaN;

        Assert.True(editor.DocumentHistoryEquals(history));
        var shown = panel is SplinePropertyViewModel refreshed ? refreshed.FitPoints[1] : ((PolylinePropertyViewModel)panel).Vertices[1];
        Assert.Equal(40, shown.X);
    }

    [Fact]
    public void PolylineVertexEditsAreUndoableAndInvalidVerticesAreRejected()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var polyline = (CadPolyline)CadEntityTestCases.Add(editor.Document, TestEntityKind.Polyline);
        var panel = Assert.IsType<PolylinePropertyViewModel>(EntityPropertyContractTests.Select(context, polyline));

        panel.Vertices[1].X = 50;
        Assert.Equal(new CadPointD(50, 0), polyline.Points[1]);

        var history = editor.CreateDocumentHistorySnapshot();
        panel.Vertices[1].Y = double.NaN;
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(0, panel.Vertices[1].Y);

        panel.SelectedVertex = panel.Vertices[1];
        panel.RemoveSelectedVertexCommand.Execute(null);
        Assert.Equal(3, polyline.Points.Count);
        panel.SelectedVertex = panel.Vertices[0];
        panel.RemoveSelectedVertexCommand.Execute(null);
        Assert.Equal(2, polyline.Points.Count);
        // An open polyline keeps at least two vertices.
        panel.RemoveSelectedVertexCommand.Execute(null);
        Assert.Equal(2, polyline.Points.Count);

        editor.Undo();
        editor.Undo();
        editor.Undo();
        context.Publish();
        Assert.Equal(4, polyline.Points.Count);
        Assert.Equal(new CadPointD(40, 0), polyline.Points[1]);
        Assert.Equal(4, panel.Vertices.Count);
        Assert.Equal(40, panel.Vertices[1].X);
    }

    [Fact]
    public void RectangleGeometryAndCornerRadiusEditsAreUndoableAndValidated()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var rectangle = (CadRectangle)CadEntityTestCases.Add(editor.Document, TestEntityKind.Rectangle);
        var panel = Assert.IsType<RectanglePropertyViewModel>(EntityPropertyContractTests.Select(context, rectangle));

        panel.CenterX = 30;
        Assert.Equal(CadRectD.FromLTRB(10, 0, 50, 30), rectangle.FrameBounds);
        Assert.Equal(10, panel.Left);

        panel.CornerRadiusX = 4;
        panel.CornerRadiusY = 4;
        Assert.Equal(4, rectangle.CornerRadiusX);
        Assert.Equal(4, rectangle.CornerRadiusY);

        var history = editor.CreateDocumentHistorySnapshot();
        panel.CornerRadiusX = -1;
        panel.Width = double.NaN;
        panel.Top = panel.Bottom;
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(4, panel.CornerRadiusX);
        Assert.Equal(40, panel.Width);
        Assert.Equal(30, panel.Top);

        editor.Undo();
        editor.Undo();
        editor.Undo();
        context.Publish();
        Assert.Equal(CadRectD.FromLTRB(0, 0, 40, 30), rectangle.FrameBounds);
        Assert.Equal(0, rectangle.CornerRadiusX);
        Assert.Equal(0, panel.CornerRadiusX);
        Assert.Equal(20, panel.CenterX);
    }

    [Fact]
    public void TextContentGeometryAndAppearanceAreUndoableAndInvalidGeometryIsRejected()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var text = (CadText)CadEntityTestCases.Add(editor.Document, TestEntityKind.Text);
        var panel = Assert.IsType<TextPropertyViewModel>(EntityPropertyContractTests.Select(context, text));

        panel.TextContent = "Edited";
        panel.Height = 20;
        panel.IsInverted = true;
        panel.InvertedMarginFactor = 0.5;
        Assert.Equal("Edited", text.Text);
        Assert.Equal(20, text.Height);
        Assert.True(text.IsInverted);
        Assert.Equal(0.5, text.InvertedMarginFactor);

        var history = editor.CreateDocumentHistorySnapshot();
        panel.Height = 0;
        panel.PositionX = double.NaN;
        panel.InvertedMarginFactor = -1;
        panel.LineWeight = 0;
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(20, panel.Height);
        Assert.Equal(0, panel.PositionX);
        Assert.Equal(0.5, panel.InvertedMarginFactor);

        editor.Undo();
        editor.Undo();
        editor.Undo();
        editor.Undo();
        context.Publish();
        Assert.Equal("CAD", text.Text);
        Assert.Equal(10, text.Height);
        Assert.False(text.IsInverted);
        Assert.Equal("CAD", panel.TextContent);
        Assert.Equal(10, panel.Height);
        Assert.False(panel.IsInverted);
    }

    [Fact]
    public void ChangingTheTextFontUsesAStyleWithThatFontAndUndoRestoresTheOldStyle()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var text = (CadText)CadEntityTestCases.Add(editor.Document, TestEntityKind.Text);
        var originalStyle = text.TextStyleId;
        var panel = Assert.IsType<TextPropertyViewModel>(EntityPropertyContractTests.Select(context, text));
        Assert.Contains("Arial", panel.FontFamilyOptions);

        panel.SelectedFontFamily = "Arial";

        var style = Assert.IsType<Direct2dCad.Db.Data.Styles.CadTextStyle>(editor.Document.Styles[text.TextStyleId!.Value]);
        Assert.Equal("Arial", style.FontFamily);
        Assert.Equal("Arial", panel.SelectedFontFamily);

        editor.Undo();
        context.Publish();
        Assert.Equal(originalStyle, text.TextStyleId);
    }

    private static MultiEntityPropertyViewModel SelectMany(CadToolboxTestContext context, params CadEntity[] entities)
    {
        context.Document.SelectEntities(entities.Select(entity => entity.Id).ToArray());
        context.Properties.Attach(context.Document);
        return Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
    }

    // Image and OLE panels expose the same frame fields; this lets one test drive both.
    private sealed class FramePanel(EntityPropertyViewModel panel)
    {
        private ImagePropertyViewModel? Image => panel as ImagePropertyViewModel;
        private OleObjectPropertyViewModel Ole => (OleObjectPropertyViewModel)panel;

        public double Left { get => Image?.Left ?? Ole.Left; set { if (Image is { } i) i.Left = value; else Ole.Left = value; } }
        public double Right { get => Image?.Right ?? Ole.Right; set { if (Image is { } i) i.Right = value; else Ole.Right = value; } }
        public double Bottom => Image?.Bottom ?? Ole.Bottom;
        public double Top => Image?.Top ?? Ole.Top;
        public double CenterX => Image?.CenterX ?? Ole.CenterX;
        public double Width { get => Image?.Width ?? Ole.Width; set { if (Image is { } i) i.Width = value; else Ole.Width = value; } }
        public double Height { get => Image?.Height ?? Ole.Height; set { if (Image is { } i) i.Height = value; else Ole.Height = value; } }
        public double Opacity { get => Image?.Opacity ?? Ole.Opacity; set { if (Image is { } i) i.Opacity = value; else Ole.Opacity = value; } }

        public CadRectD Bounds(CadEntity entity) => entity is CadImage image ? image.FrameBounds : ((CadOleObject)entity).Bounds;
        public double EntityOpacity(CadEntity entity) => entity is CadImage image ? image.Opacity : ((CadOleObject)entity).Opacity;
    }
}
