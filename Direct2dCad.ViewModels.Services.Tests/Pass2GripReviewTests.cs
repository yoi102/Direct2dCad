using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.ViewModels.Services.Geometry;
using Direct2dCad.ViewModels.Services.Interactions;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class Pass2GripReviewTests
{
    [Fact]
    public void RotatedShapeTextGripResize_KeepsOppositeCornerPinnedInRotatedSpace()
    {
        var document = CadDocument.Create("Rotated shape text grip");
        var text = document.AddShapeText("ABCD", new CadPointD(10, 20), height: 10, rotationRadians: Math.PI / 2.0);
        var builder = new CadHandleSceneBuilder();
        var handles = builder.BuildSelectionHandles(document, [text.Id]).OfType<CadGripHandle>().ToArray();
        var corners = handles.Where(h => h.Type == CadHandleType.BoundsCorner).ToArray();
        Assert.Equal(4, corners.Length);

        var topRight = corners.OrderByDescending(c => c.Position.DistanceTo(text.Position)).First();
        var target = text.Position + (topRight.Position - text.Position) * 2.0;
        var drag = new GripDragState(topRight, topRight.Position, -1, new HashSet<EntityId>())
        {
            CurrentPointerWorld = target
        };

        Assert.True(CadGripDragGeometryFactory.TryCreateShapeTextGripGeometry(text, drag, out var newPos, out var newHeight));
        Assert.True(newHeight > text.Height * 1.8 && newHeight < text.Height * 2.2, $"Expected ~2x height, got {newHeight}.");
        Assert.True(newPos.DistanceTo(text.Position) < 1.0, $"Expected anchor near original Position, got {newPos}.");
    }

    [Fact]
    public void DimensionPreviewStrokes_MatchDocumentDimensionWithoutCreatingDocument()
    {
        var definition = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 0)), new CadDimensionAnchor(new CadPointD(25, 0))],
            new CadPointD(12.5, 6),
            new CadDimensionStyle());

        var document = CadDocument.Create("Compare dim");
        var actual = document.AddDimension(definition);
        var preview = CadDimension.CreatePreviewStrokes(definition);

        Assert.Equal(actual.Strokes.Count, preview.Count);
        for (var i = 0; i < actual.Strokes.Count; i++)
        {
            Assert.Equal(actual.Strokes[i].Start, preview[i].Start);
            Assert.Equal(actual.Strokes[i].End, preview[i].End);
        }
    }
}
