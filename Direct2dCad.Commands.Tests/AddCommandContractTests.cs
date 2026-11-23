using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// Contract shared by every Add*Command: layer access is checked on execute and redo,
/// the change set reports the created/deleted entity, and display properties reach the entity.
/// </summary>
public sealed class AddCommandContractTests
{
    private static readonly CadPointD[] Points = [new(1, 2), new(7, 3), new(5, 9)];

    private static readonly CadStrokeStyle DashedRound = new(
        CadStrokeCap.Round, CadStrokeCap.Square, CadStrokeCap.Triangle, CadStrokeDashStyle.DashDot, CadStrokeLineJoin.Bevel);

    public static TheoryData<string> CommandNames => new()
    {
        "Line", "Circle", "Arc", "Ellipse", "EllipseArc", "Rectangle", "Polyline", "Polygon", "Spline",
        "Text", "ShapeText", "Image", "Ole", "CompositePath"
    };

    public static TheoryData<string> StrokedCommandNames => new()
    {
        "Line", "Circle", "Arc", "Ellipse", "EllipseArc", "Rectangle", "Polyline", "Polygon", "Spline"
    };

    private static ICadCommand Create(string kind, LayerId? layerId, CadStrokeStyle? strokeStyle = null) => kind switch
    {
        "Line" => new AddLineCommand(new(0, 0), new(10, 5), layerId, strokeStyle: strokeStyle),
        "Circle" => new AddCircleCommand(new(4, 5), 3, layerId, strokeStyle: strokeStyle),
        "Arc" => new AddArcCommand(new(3, 4), 6, 0.5, 1.25, layerId, strokeStyle: strokeStyle),
        "Ellipse" => new AddEllipseCommand(new(6, 8), 4, 2, layerId, strokeStyle: strokeStyle),
        "EllipseArc" => new AddEllipseArcCommand(new(2, 3), 5, 2, 0.25, 1.75, layerId, strokeStyle: strokeStyle),
        "Rectangle" => new AddRectangleCommand(CadRectD.FromLTRB(1, 2, 11, 8), layerId: layerId, strokeStyle: strokeStyle),
        "Polyline" => new AddPolylineCommand(Points, layerId: layerId, strokeStyle: strokeStyle),
        "Polygon" => new AddPolygonCommand(Points, layerId, strokeStyle: strokeStyle),
        "Spline" => new AddSplineCommand(Points, layerId: layerId, strokeStyle: strokeStyle),
        "Text" => new AddTextCommand("Text", new(1, 1), 2, layerId: layerId),
        "ShapeText" => new AddShapeTextCommand("Shape", new(1, 1), 2, layerId: layerId),
        "Image" => new AddImageCommand(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4], layerId),
        "Ole" => new AddOleObjectCommand(CadRectD.FromLTRB(0, 0, 4, 4), [1, 2, 3], layerId),
        "CompositePath" => new AddCompositePathCommand(new(0, 0), [new CadCompositeLineSegment(new(5, 0)), new CadCompositeArcSegment(new(5, 2), Math.PI)], layerId: layerId),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void Execute_OnLockedExplicitLayerThrowsAndAddsNothing(string kind)
    {
        var document = CadDocument.Create("Locked");
        var layerId = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        document.GetLayer(layerId).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => Create(kind, layerId).Execute(document));

        Assert.Empty(document.Entities);
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void Execute_WithoutLayerChecksTheDefaultLayer(string kind)
    {
        var document = CadDocument.Create("Default locked");
        document.GetLayer(LayerId.Default).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => Create(kind, null).Execute(document));

        Assert.Empty(document.Entities);
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void Redo_AfterTheLayerWasLockedThrowsAndKeepsTheEntityErased(string kind)
    {
        var document = CadDocument.Create("Redo");
        var layerId = document.CreateLayer("Target", CadColor.Green, CadLineWeight.Default);
        var command = Create(kind, layerId);
        command.Execute(document);
        var entity = Assert.Single(document.Entities.Values);
        Assert.Equal(layerId, entity.LayerId);
        command.Undo(document);

        document.GetLayer(layerId).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => command.Execute(document));
        Assert.True(entity.IsErased);
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void ChangeSets_ReportCreationGeometryAndDeletionOfTheEntity(string kind)
    {
        var document = CadDocument.Create("Changes");
        var command = Create(kind, null);

        var executed = command.Execute(document);
        var entity = Assert.Single(document.Entities.Values);
        var created = Assert.Single(executed.EntityChanges);
        Assert.Equal(entity.Id, created.EntityId);
        Assert.True(created.Kind.HasFlag(CadEntityChangeKind.Created), created.Kind.ToString());
        Assert.True(created.Kind.HasFlag(CadEntityChangeKind.Geometry), created.Kind.ToString());
        Assert.True(created.Kind.HasFlag(CadEntityChangeKind.Appearance), created.Kind.ToString());

        var undone = Assert.Single(command.Undo(document).EntityChanges);
        Assert.Equal(entity.Id, undone.EntityId);
        Assert.True(undone.Kind.HasFlag(CadEntityChangeKind.Deleted), undone.Kind.ToString());
        Assert.True(undone.Kind.HasFlag(CadEntityChangeKind.Visibility), undone.Kind.ToString());

        var redone = Assert.Single(command.Execute(document).EntityChanges);
        Assert.Equal(entity.Id, redone.EntityId);
        Assert.True(redone.Kind.HasFlag(CadEntityChangeKind.Created), redone.Kind.ToString());
        Assert.True(redone.Kind.HasFlag(CadEntityChangeKind.Visibility), redone.Kind.ToString());
        Assert.False(entity.IsErased);
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void Undo_BeforeExecuteIsANoOp(string kind)
    {
        var document = CadDocument.Create("Undo first");

        var result = Create(kind, null).Undo(document);

        Assert.False(result.DocumentChanged);
        Assert.Empty(document.Entities);
    }

    [Theory]
    [MemberData(nameof(StrokedCommandNames))]
    public void Execute_AppliesTheStrokeStyle(string kind)
    {
        var document = CadDocument.Create("Stroke");

        Create(kind, null, DashedRound).Execute(document);

        Assert.Equal(DashedRound, Assert.Single(document.Entities.Values).StrokeStyle);
    }

    [Fact]
    public void AddLineCommand_AppliesDisplayProperties()
    {
        var document = CadDocument.Create("Line");
        var command = new AddLineCommand(
            new CadPointD(1, 2), new CadPointD(8, 13), name: "Line1",
            lineWeight: new CadLineWeight(2.5), zIndex: 7, isVisible: false);

        command.Execute(document);

        var line = Assert.IsType<CadLine>(Assert.Single(document.Entities.Values));
        Assert.Equal(new CadPointD(1, 2), line.Start);
        Assert.Equal(new CadPointD(8, 13), line.End);
        Assert.Equal("Line1", line.Name);
        Assert.Equal(new CadLineWeight(2.5), line.LineWeight);
        Assert.Equal(7, line.ZIndex);
        Assert.False(line.IsVisible);
    }

    [Fact]
    public void AddPolylineCommand_AcceptsTwoPointOpenPolyline()
    {
        var document = CadDocument.Create("Two points");

        new AddPolylineCommand([new(0, 0), new(5, 0)]).Execute(document);

        var polyline = Assert.IsType<CadPolyline>(Assert.Single(document.Entities.Values));
        Assert.Equal(2, polyline.Points.Count);
        Assert.False(polyline.Closed);
    }
}
