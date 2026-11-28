using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// Quarter-turn rotations, uniform scales, translations and mirrors about horizontal, vertical
/// or 45-degree axes map an axis-aligned box onto an axis-aligned box, so for every entity type
/// the transformed bounds must equal the transformed original bounds; undo must restore them.
/// </summary>
public sealed class TransformBoundsContractTests
{
    private static readonly CadPointD Pivot = new(3, -2);
    private static readonly CadVectorD Delta = new(7.5, -4.25);

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        string[] kinds =
        [
            "Line", "Circle", "Ellipse", "EllipseArc", "Arc", "Rectangle", "Polyline", "Spline", "Region",
            "CompositePath", "Text", "ShapeText", "Image", "Ole", "BlockReference"
        ];
        string[] operations = ["Move", "Rotate90", "RotateMinus90", "Scale", "MirrorHorizontal", "MirrorVertical", "MirrorDiagonal"];
        foreach (var kind in kinds)
        foreach (var operation in operations)
        {
            if (kind == "Ole" && operation is "Rotate90" or "RotateMinus90" or "MirrorDiagonal")
                continue;
            // Mirrored text stays readable (see TextMirrorReflectsPositionAndDirection).
            if (kind is "Text" or "ShapeText" && operation.StartsWith("Mirror", StringComparison.Ordinal))
                continue;
            data.Add(kind, operation);
        }

        return data;
    }

    [Theory]
    [InlineData("Text", 0.0)]
    [InlineData("Text", Math.PI / 4)]
    [InlineData("ShapeText", Math.PI / 2)]
    public void TextMirrorReflectsPositionAndDirectionButKeepsGlyphsReadable(string kind, double axisAngle)
    {
        var document = CadDocument.Create("Text mirror");
        var entity = Create(document, kind);
        var (position, rotation) = TextPlacement(entity);
        var command = new MirrorEntitiesCommand([entity.Id], Pivot, axisAngle);

        command.Execute(document);

        var mirrored = Operation(axisAngle == 0 ? "MirrorHorizontal" : axisAngle < 1 ? "MirrorDiagonal" : "MirrorVertical", entity.Id).Map(position);
        var (newPosition, newRotation) = TextPlacement(entity);
        Assert.Equal(mirrored.X, newPosition.X, 9);
        Assert.Equal(mirrored.Y, newPosition.Y, 9);
        Assert.Equal(2 * axisAngle - rotation, newRotation, 9);

        command.Undo(document);
        Assert.Equal((position, rotation), TextPlacement(entity));
    }

    private static (CadPointD Position, double Rotation) TextPlacement(CadEntity entity) => entity switch
    {
        CadText text => (text.Position, text.RotationRadians),
        CadShapeText shapeText => (shapeText.Position, shapeText.RotationRadians),
        _ => throw new ArgumentOutOfRangeException(nameof(entity))
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void TransformedBoundsMatchTheTransformedOriginalBoundsAndUndoRestoresThem(string kind, string operation)
    {
        var document = CadDocument.Create("Transform");
        var entity = Create(document, kind);
        var original = entity.Bounds;
        Assert.False(original.IsEmpty);
        var (command, map) = Operation(operation, entity.Id);

        command.Execute(document);

        var expected = MapRect(original, map);
        Assert.True(expected.NearEquals(entity.Bounds, 1e-6), $"{kind} {operation}: expected {Describe(expected)}, actual {Describe(entity.Bounds)}");

        command.Undo(document);
        Assert.True(original.NearEquals(entity.Bounds, 1e-9), $"{kind} {operation} undo: expected {Describe(original)}, actual {Describe(entity.Bounds)}");

        command.Execute(document);
        Assert.True(expected.NearEquals(entity.Bounds, 1e-6), $"{kind} {operation} redo: actual {Describe(entity.Bounds)}");
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("ShapeText")]
    [InlineData("Image")]
    [InlineData("BlockReference")]
    [InlineData("EllipseArc")]
    public void RotationAddsTheAngleToDirectedEntities(string kind)
    {
        var document = CadDocument.Create("Directed");
        var entity = Create(document, kind);
        var before = Rotation(entity);

        new RotateEntitiesCommand([entity.Id], Pivot, 0.3).Execute(document);

        Assert.Equal(before + 0.3, Rotation(entity), 9);
    }

    [Theory]
    [InlineData("Text", 2.5)]
    [InlineData("ShapeText", 2.5)]
    [InlineData("BlockReference", 2.5)]
    [InlineData("Rectangle", 0.5)]
    public void UniformScaleScalesSizeDependentProperties(string kind, double factor)
    {
        var document = CadDocument.Create("Scale");
        var entity = Create(document, kind);
        var before = Size(entity);

        new ScaleEntitiesCommand([entity.Id], Pivot, factor).Execute(document);

        var after = Size(entity);
        Assert.Equal(before.A * factor, after.A, 9);
        Assert.Equal(before.B * factor, after.B, 9);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ScaleRejectsNonPositiveOrNonFiniteFactorsWithoutChanges(double factor)
    {
        var document = CadDocument.Create("Scale errors");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));

        var error = Record.Exception(() => new ScaleEntitiesCommand([line.Id], Pivot, factor).Execute(document));

        Assert.IsAssignableFrom<ArgumentException>(error);
        Assert.Equal(new CadPointD(1, 1), line.Start);
        Assert.Equal(new CadPointD(4, 5), line.End);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    public void RotateAndMirrorRejectNonFiniteAnglesWithoutChanges(double angle)
    {
        var document = CadDocument.Create("Angle errors");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));

        Assert.IsAssignableFrom<ArgumentException>(Record.Exception(() =>
            new RotateEntitiesCommand([line.Id], Pivot, angle).Execute(document)));
        Assert.IsAssignableFrom<ArgumentException>(Record.Exception(() =>
            new MirrorEntitiesCommand([line.Id], Pivot, angle).Execute(document)));

        Assert.Equal(new CadPointD(1, 1), line.Start);
        Assert.Equal(new CadPointD(4, 5), line.End);
    }

    [Theory]
    [InlineData("Polyline")]
    [InlineData("Spline")]
    [InlineData("Ellipse")]
    [InlineData("Text")]
    [InlineData("BlockReference")]
    public void ScaleThatOverflowsRejectsTheWholeSelectionWithoutChanges(string kind)
    {
        var document = CadDocument.Create("Overflow");
        var small = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));
        var huge = Create(document, kind);
        // Scaled out rather than moved far away: there the entity's size would round away, which the commands refuse.
        new ScaleEntitiesCommand([huge.Id], CadPointD.Origin, 1e150).Execute(document);
        var hugeBounds = huge.Bounds;

        Assert.ThrowsAny<ArgumentException>(() => new ScaleEntitiesCommand([small.Id, huge.Id], CadPointD.Origin, 1e158).Execute(document));

        Assert.Equal(new CadPointD(1, 1), small.Start);
        Assert.Equal(new CadPointD(4, 5), small.End);
        Assert.Equal(hugeBounds, huge.Bounds);
    }

    [Fact]
    public void OleObjectRejectsObliqueMirrorWithoutChanges()
    {
        var document = CadDocument.Create("Ole mirror");
        var ole = document.AddOleObject(CadRectD.FromLTRB(0, 0, 4, 2), [1, 2, 3]);

        Assert.Throws<NotSupportedException>(() => new MirrorEntitiesCommand([ole.Id], Pivot, Math.PI / 4).Execute(document));

        Assert.Equal(CadRectD.FromLTRB(0, 0, 4, 2), ole.Bounds);
    }

    private static CadEntity Create(CadDocument document, string kind) => kind switch
    {
        "Line" => document.AddLine(new CadPointD(1, 2), new CadPointD(9, 5)),
        "Circle" => document.AddCircle(new CadPointD(5, 4), 2),
        "Ellipse" => document.AddEllipse(new CadPointD(5, 4), 4, 1.5),
        "EllipseArc" => document.AddEllipseArc(new CadPointD(5, 4), 4, 1.5, 0.2, 2.1),
        "Arc" => document.AddArc(new CadPointD(5, 4), 3, 0.3, 1.9),
        "Rectangle" => document.AddRectangle(CadRectD.FromLTRB(1, 2, 9, 5), 1, 0.5),
        "Polyline" => document.AddPolyline([new(1, 2), new(6, 3), new(4, 8)]),
        "Spline" => document.AddSpline([new(1, 2), new(6, 3), new(4, 8), new(9, 9)]),
        "Region" => document.AddRegion(CadRegionBoolean.Compute(
            [document.AddCircle(new CadPointD(5, 4), 3), document.AddCircle(new CadPointD(6, 4), 1)],
            CadBooleanOperation.Difference)),
        "CompositePath" => document.AddCompositePath(
            new CadPointD(1, 2),
            [new CadCompositeLineSegment(new CadPointD(8, 2)), new CadCompositeArcSegment(new CadPointD(8, 6), Math.PI / 2)]),
        "Text" => document.AddText("Text", new CadPointD(2, 3), 2, rotationRadians: 0.1),
        "ShapeText" => document.AddShapeText("Shape", new CadPointD(2, 3), 2, rotationRadians: 0.1),
        "Image" => document.AddImage(CadRectD.FromLTRB(1, 2, 9, 5), 1, 1, 4, [1, 2, 3, 4]),
        "Ole" => document.AddOleObject(CadRectD.FromLTRB(1, 2, 9, 5), [1, 2, 3]),
        "BlockReference" => CreateBlockReference(document),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static CadEntity CreateBlockReference(CadDocument document)
    {
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 1));
        document.MoveEntityToBlock(child.Id, blockId);
        var reference = document.AddBlockReference(blockId, new CadPointD(2, 3), rotationRadians: 0.1, scaleX: 1.5, scaleY: 1.5);
        return reference;
    }

    private static (ICadCommand Command, Func<CadPointD, CadPointD> Map) Operation(string operation, EntityId id) => operation switch
    {
        "Move" => (new MoveEntitiesCommand([id], Delta), point => point + Delta),
        "Rotate90" => (new RotateEntitiesCommand([id], Pivot, Math.PI / 2),
            point => new CadPointD(Pivot.X - (point.Y - Pivot.Y), Pivot.Y + (point.X - Pivot.X))),
        "RotateMinus90" => (new RotateEntitiesCommand([id], Pivot, -Math.PI / 2),
            point => new CadPointD(Pivot.X + (point.Y - Pivot.Y), Pivot.Y - (point.X - Pivot.X))),
        "Scale" => (new ScaleEntitiesCommand([id], Pivot, 2.5),
            point => new CadPointD(Pivot.X + 2.5 * (point.X - Pivot.X), Pivot.Y + 2.5 * (point.Y - Pivot.Y))),
        "MirrorHorizontal" => (new MirrorEntitiesCommand([id], Pivot, 0),
            point => new CadPointD(point.X, 2 * Pivot.Y - point.Y)),
        "MirrorVertical" => (new MirrorEntitiesCommand([id], Pivot, Math.PI / 2),
            point => new CadPointD(2 * Pivot.X - point.X, point.Y)),
        "MirrorDiagonal" => (new MirrorEntitiesCommand([id], Pivot, Math.PI / 4),
            point => new CadPointD(Pivot.X + (point.Y - Pivot.Y), Pivot.Y + (point.X - Pivot.X))),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static CadRectD MapRect(CadRectD rect, Func<CadPointD, CadPointD> map)
    {
        CadPointD[] corners =
        [
            map(new CadPointD(rect.MinX, rect.MinY)), map(new CadPointD(rect.MaxX, rect.MinY)),
            map(new CadPointD(rect.MaxX, rect.MaxY)), map(new CadPointD(rect.MinX, rect.MaxY))
        ];
        return CadRectD.FromLTRB(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y));
    }

    private static double Rotation(CadEntity entity) => entity switch
    {
        CadText text => text.RotationRadians,
        CadShapeText shapeText => shapeText.RotationRadians,
        CadImage image => image.RotationRadians,
        CadBlockReference reference => reference.RotationRadians,
        CadEllipseArc arc => arc.RotationRadians,
        _ => throw new ArgumentOutOfRangeException(nameof(entity))
    };

    private static (double A, double B) Size(CadEntity entity) => entity switch
    {
        CadText text => (text.Height, text.Height),
        CadShapeText shapeText => (shapeText.Height, shapeText.Height),
        CadBlockReference reference => (reference.ScaleX, reference.ScaleY),
        CadRectangle rectangle => (rectangle.CornerRadiusX, rectangle.CornerRadiusY),
        _ => throw new ArgumentOutOfRangeException(nameof(entity))
    };

    private static string Describe(CadRectD rect) => $"[{rect.MinX:G6},{rect.MinY:G6} .. {rect.MaxX:G6},{rect.MaxY:G6}]";
}
