using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Services.Styling;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class CadPreviewStyleServiceTests
{
    [Fact]
    public void SelectionStylesUseUserInteractionSettings()
    {
        var document = CadDocument.Create("Test");
        var settings = CadUserSettings.CreateDefault();
        settings.Interaction.SelectionWindowStrokeColor = CadColor.FromRgb(10, 20, 30);
        settings.Interaction.SelectionWindowFillColor = CadColor.FromArgb(40, 50, 60, 70);
        settings.Interaction.SelectionWindowStrokeWidth = 3.5;
        var service = new CadPreviewStyleService(document, settings);

        var style = service.CreateSelectionWindowStyle();

        Assert.Equal(settings.Interaction.SelectionWindowStrokeColor, style.StrokeColor);
        Assert.Equal(settings.Interaction.SelectionWindowFillColor, style.FillColor);
        Assert.Equal(3.5, style.StrokeWidth);
    }

    [Fact]
    public void DrawingAndGripAuxiliaryStyles_AreDashedAndUnfilled()
    {
        var document = CadDocument.Create("Auxiliary styles");
        var settings = CadUserSettings.CreateDefault();
        settings.Interaction.GripPreviewStrokeColor = CadColor.FromRgb(12, 34, 56);
        settings.Interaction.GripPreviewStrokeWidth = 2.5;
        var service = new CadPreviewStyleService(document, settings);

        var drawing = service.CreateDrawingAuxiliaryStyle(CadColor.Green);
        var grip = service.CreateGripAuxiliaryStyle();

        Assert.Equal(CadTransientLinePattern.Dash, drawing.LinePattern);
        Assert.Null(drawing.FillColor);
        Assert.Equal(CadColor.Green, drawing.StrokeColor);
        Assert.Equal(CadTransientLinePattern.Dash, grip.LinePattern);
        Assert.Null(grip.FillColor);
        Assert.Equal(settings.Interaction.GripPreviewStrokeColor, grip.StrokeColor);
        Assert.Equal(settings.Interaction.GripPreviewStrokeWidth, grip.StrokeWidth);
    }

    [Fact]
    public void EntityPreviewResolvesLayerAppearanceAndSolidFill()
    {
        var document = CadDocument.Create("Test");
        var layerId = document.CreateLayer(
            "Layer",
            CadColor.FromRgb(20, 40, 60),
            new CadLineWeight(2.25));
        var fillColor = CadColor.FromArgb(180, 80, 100, 120);
        var fillStyleId = document.CreateSolidFillStyle("Solid", fillColor);
        var circle = document.AddCircle(
            new CadPointD(5, 5),
            3,
            layerId,
            fillStyleId: fillStyleId);
        var service = new CadPreviewStyleService(
            document,
            CadUserSettings.CreateDefault());

        var style = service.CreateEntityPreviewStyle(circle);

        Assert.Equal(document.GetLayer(layerId).Color, style.StrokeColor);
        Assert.Equal(CadLineWeightDisplay.ToDips(2.25), style.StrokeWidth, 8);
        Assert.True(style.KeepStrokeWidthScreenConstant);
        Assert.Equal(fillColor, style.FillColor);
        Assert.Null(style.HatchFill);
    }

    [Fact]
    public void EntityPreviewKeepsTheLineTypeOfALineWithItsOwnCaps()
    {
        // The move/copy preview dropped the line type whenever the entity had its own stroke style; the renderer draws
        // the line type's dashes with the entity's caps and join.
        var document = CadDocument.Create("Dashed caps");
        var hidden = document.CreateLineType("Hidden", [2, -1]);
        var style = document.CreateGraphicStyle("Hidden style", CadColor.Blue, CadLineWeight.Default, hidden);
        var roundCaps = CadStrokeStyle.Default with
        {
            StartCap = CadStrokeCap.Round,
            EndCap = CadStrokeCap.Round,
            LineJoin = CadStrokeLineJoin.Round
        };
        new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style, strokeStyle: roundCaps).Execute(document);
        var line = Assert.Single(document.Entities.Values.OfType<CadLine>());
        var service = new CadPreviewStyleService(document, CadUserSettings.CreateDefault());

        var preview = service.CreateEntityPreviewStyle(line);

        Assert.Equal(roundCaps, preview.StrokeStyle);
        Assert.Equal("Hidden", Assert.IsType<CadLineTypeDefinition>(preview.LineType).Name);
    }

    [Fact]
    public void DrawingAndEntityPreviewsCarryAGradientOfSeveralColours()
    {
        // Only solid fills and hatches reached the preview, so a gradient-filled shape had no fill while drawn.
        var document = CadDocument.Create("Gradient preview");
        CadGradientStop[] stops = [new(0, CadColor.Red), new(0.25, CadColor.Green), new(1, CadColor.Blue)];
        // The scale and centre too: the preview lays the gradient out as the committed entity does.
        var fillStyleId = document.CreateGradientFillStyle("Gradient", CadGradientKind.Radial, stops, gradientAngle: 0.75,
            gradientScale: 1.5, gradientOrigin: new CadPointD(3, -2), isCentered: false);
        var rectangle = document.AddRectangle(CadRectD.FromXYWH(0, 0, 20, 10), fillStyleId: fillStyleId);
        var service = new CadPreviewStyleService(document, CadUserSettings.CreateDefault());

        var drawing = service.CreateEntityPreviewStyle(CadColor.Black, CadLineWeight.ByLayer, CadLineWeight.Default, fillStyleId);
        var entity = service.CreateEntityPreviewStyle(rectangle);

        foreach (var style in new[] { drawing, entity })
        {
            Assert.Null(style.FillColor);
            Assert.Null(style.HatchFill);
            var gradient = Assert.IsType<CadTransientGradientFill>(style.GradientFill);
            Assert.Equal(CadGradientKind.Radial, gradient.Kind);
            Assert.Equal(stops, gradient.Stops);
            Assert.Equal(0.75, gradient.GradientAngle);
            Assert.Equal(1.5, gradient.GradientScale);
            Assert.False(gradient.IsCentered);
            Assert.Equal(new CadPointD(3, -2), gradient.GradientOrigin);
        }
    }

    [Fact]
    public void ExplicitEntityLineWeightOverridesLayerForPreview()
    {
        var document = CadDocument.Create("Test");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        line.SetLineWeight(new CadLineWeight(4.5));
        var service = new CadPreviewStyleService(
            document,
            CadUserSettings.CreateDefault());

        var style = service.CreateEntityPreviewStyle(line);

        Assert.Equal(CadLineWeightDisplay.ToDips(4.5), style.StrokeWidth, 8);
        Assert.True(style.KeepStrokeWidthScreenConstant);
    }

    [Fact]
    public void EntityPreviewUsesOwnerWorldScaleInLayoutSpace()
    {
        var document = CadDocument.Create("Layout preview");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        line.SetLineWeight(new CadLineWeight(0.5));
        var service = new CadPreviewStyleService(
            document,
            CadUserSettings.CreateDefault(),
            keepEntityStrokeWidthScreenConstant: false,
            entityLineWeightWorldScale: 0.25);

        var style = service.CreateEntityPreviewStyle(line);

        Assert.False(style.KeepStrokeWidthScreenConstant);
        Assert.Equal(0.125, style.StrokeWidth, 8);
    }

    [Fact]
    public void CompositePathPreviewResolvesEntityGraphicAndFillStyles()
    {
        var document = CadDocument.Create("Test");
        var strokeColor = CadColor.FromRgb(12, 34, 56);
        var fillColor = CadColor.FromArgb(180, 78, 90, 123);
        var graphicStyleId = document.CreateGraphicStyle(
            "Composite path",
            strokeColor,
            new CadLineWeight(24),
            LineTypeId.Continuous);
        var fillStyleId = document.CreateSolidFillStyle("Composite fill", fillColor);
        var path = document.AddCompositePath(
            CadPointD.Origin,
            [
                new CadCompositeLineSegment(new CadPointD(20, 0)),
                new CadCompositeLineSegment(new CadPointD(20, 20))
            ],
            closed: true,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId);
        var service = new CadPreviewStyleService(
            document,
            CadUserSettings.CreateDefault());

        var style = service.CreateEntityPreviewStyle(path);

        Assert.Equal(strokeColor, style.StrokeColor);
        Assert.Equal(CadLineWeightDisplay.ToDips(24.0), style.StrokeWidth, 8);
        Assert.Equal(fillColor, style.FillColor);
    }
}
