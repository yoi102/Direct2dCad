using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Edge paths of commands that the main suites reach only indirectly or not at all.</summary>
public sealed class CommandEdgePathCoverageTests
{
    [Fact]
    public void TransformRulesDescribeAndEnforceOleLimitsButAcceptOrdinaryEntities()
    {
        var document = CadDocument.Create("Rules");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var ole = document.AddOleObject(CadRectD.FromLTRB(0, 0, 4, 3), [1, 2, 3]);

        Assert.Equal("Rotation is not supported by transform_entities.", CadEntityTransformRules.GetRotationConstraint(ole));
        Assert.Equal("Any finite angle in degrees is supported.", CadEntityTransformRules.GetRotationConstraint(line));
        Assert.Equal("Only horizontal or vertical mirror axes are supported.", CadEntityTransformRules.GetMirrorConstraint(ole));
        Assert.Equal("Any finite mirror-axis angle is supported.", CadEntityTransformRules.GetMirrorConstraint(line));
        Assert.Contains("greater than zero", CadEntityTransformRules.GetScaleConstraint(line));

        CadEntityTransformRules.EnsureRotationSupported(line, 0.5);
        CadEntityTransformRules.EnsureScaleSupported(line, 2);
        CadEntityTransformRules.EnsureMirrorSupported(line, 0.3);
        CadEntityTransformRules.EnsureMirrorSupported(ole, Math.PI / 2);
        Assert.Throws<NotSupportedException>(() => CadEntityTransformRules.EnsureRotationSupported(ole, 0.5));
        Assert.Throws<NotSupportedException>(() => CadEntityTransformRules.EnsureMirrorSupported(ole, 0.3));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadEntityTransformRules.EnsureScaleSupported(line, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadEntityTransformRules.EnsureRotationSupported(line, double.NaN));
        Assert.Throws<ArgumentNullException>(() => CadEntityTransformRules.EnsureRotationSupported(null!, 0));
        Assert.Throws<ArgumentNullException>(() => CadEntityTransformRules.EnsureScaleSupported(null!, 1));
        Assert.Throws<ArgumentNullException>(() => CadEntityTransformRules.EnsureMirrorSupported(null!, 0));
    }

    [Fact]
    public void CreateLayerReexecutedWhileTheLayerExistsReappliesItsPriorityWithoutAddingALayer()
    {
        var document = CadDocument.Create("Layers");
        var command = new CreateLayerCommand("Walls", CadColor.Green, CadLineWeight.Default, drawingPriority: 7);
        Assert.Equal("Create Layer", command.Name);

        command.Execute(document);
        var layerId = command.LayerId!.Value;
        var layers = document.Layers.Count;
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        priorities.SetPriority(layerId, 42);

        var again = command.Execute(document);

        Assert.True(again.AffectsDocumentStructure);
        Assert.Equal(layers, document.Layers.Count);
        Assert.Equal(layerId, command.LayerId);
        Assert.Equal(7, priorities.GetPriority(layerId));
    }

    [Fact]
    public void CreateEntitiesInOwnerRejectsAMissingDestinationBeforeRunningTheInnerCommand()
    {
        var document = CadDocument.Create("Owner");
        var inner = new AddLineCommand(CadPointD.Origin, new CadPointD(5, 0));

        Assert.Throws<InvalidOperationException>(() =>
            new CreateEntitiesInOwnerCommand(inner, new BlockId(9999)).Execute(document));

        Assert.Empty(document.Entities);
    }

    [Fact]
    public void CreateEntitiesInOwnerClearsTheResolvedReferenceFlagButKeepsTheOtherChangeFlags()
    {
        var document = CadDocument.Create("Owner flags");
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var inner = new ResolvedReferenceFlaggingCommand(new AddLineCommand(CadPointD.Origin, new CadPointD(5, 0)));
        var command = new CreateEntitiesInOwnerCommand(inner, blockId);

        var executed = command.Execute(document);

        var created = Assert.Single(executed.EntityChanges).EntityId;
        Assert.Equal(blockId, document.GetEntity(created).OwnerBlockId);
        Assert.False(executed.HasResolvedBlockReferenceChanges);
        Assert.True(executed.AffectsDocumentStructure);
        Assert.True(executed.AffectsLayouts);
        Assert.True(executed.IsDerivedGeometry);
        Assert.Equal(CadDocumentTableChangeKind.BlockMetadata, executed.TableChanges);

        command.Undo(document);
        Assert.True(document.GetEntity(created).IsErased);
    }

    [Fact]
    public void OffsetOfAnOpenLineAndArcPathKeepsTheArcSweepAndJoinsTheCorners()
    {
        var document = CadDocument.Create("Offset path");
        // A "D": bottom edge, a half circle bulging to the right, then the top edge back.
        var path = document.AddCompositePath(
            CadPointD.Origin,
            [
                new CadCompositeLineSegment(new CadPointD(10, 0)),
                new CadCompositeArcSegment(new CadPointD(10, 5), Math.PI),
                new CadCompositeLineSegment(new CadPointD(0, 10))
            ]);

        var plan = CadCurveEditing.Offset(path, 1, new CadPointD(17, 5));

        var shape = Assert.Single(plan.Creations).Shape;
        Assert.False(shape.Closed);
        Assert.Equal(3, shape.Segments.Count);
        Assert.True(shape.Segments[0].IsLine);
        Assert.True(CadGeometryTolerance.Coincident(new CadPointD(0, -1), shape.Segments[0].Start));
        var arc = shape.Segments[1];
        Assert.False(arc.IsLine);
        Assert.Equal(6, arc.Radius, 9);
        Assert.Equal(Math.PI, arc.Sweep, 9);
        Assert.True(CadGeometryTolerance.Coincident(new CadPointD(0, 11), shape.Segments[2].End));

        var command = new EditCurvesCommand("Offset", plan);
        command.Execute(document);
        var copy = Assert.IsType<CadCompositePath>(document.GetEntity(Assert.Single(command.ResultEntityIds)));
        Assert.False(path.IsErased);
        Assert.Equal(3, copy.Segments.Count);
    }

    [Fact]
    public void ExplodingARotatedRoundedRectangleWithUnequalRadiiCreatesRotatedEllipticalCorners()
    {
        var document = CadDocument.Create("Rounded");
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10), 3, 1.5);
        rectangle.SetRotation(0.4);
        var command = new ExplodeEntitiesCommand([rectangle.Id]);

        command.Execute(document);

        var created = command.CreatedEntityIds.Select(document.GetEntity).ToArray();
        Assert.Equal(4, created.OfType<CadLine>().Count());
        var corners = created.OfType<CadEllipseArc>().ToArray();
        Assert.Equal(4, corners.Length);
        Assert.All(corners, corner =>
        {
            Assert.Equal(3, corner.RadiusX, 9);
            Assert.Equal(1.5, corner.RadiusY, 9);
            Assert.Equal(0.4, corner.RotationRadians, 9);
            Assert.Equal(Math.PI / 2, corner.SweepAngleRadians, 9);
        });
        Assert.True(rectangle.IsErased);

        command.Undo(document);
        Assert.False(rectangle.IsErased);
        Assert.All(created, entity => Assert.True(entity.IsErased));
    }

    [Fact]
    public void ExplodingARegionInsideABlockCreatesEllipsesCirclesAndArcsInThatBlock()
    {
        var document = CadDocument.Create("Region");
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var region = document.AddRegion(
        [
            new CadRegionContour([CadPlanarPrimitive.EllipseArc(new CadPointD(0, 0), 6, 3, 0.3, 0, Math.PI * 2)]),
            new CadRegionContour([CadPlanarPrimitive.Arc(new CadPointD(30, 0), 4, 0, Math.PI * 2)]),
            new CadRegionContour(
            [
                CadPlanarPrimitive.Line(new CadPointD(50, 0), new CadPointD(60, 0)),
                CadPlanarPrimitive.Arc(new CadPointD(55, 0), 5, 0, Math.PI)
            ])
        ]);
        document.MoveEntityToBlock(region.Id, blockId);
        var command = new ExplodeEntitiesCommand([region.Id]);

        command.Execute(document);

        var created = command.CreatedEntityIds.Select(document.GetEntity).ToArray();
        Assert.All(created, entity => Assert.Equal(blockId, entity.OwnerBlockId));
        var ellipse = Assert.Single(created.OfType<CadEllipse>());
        Assert.Equal(6, ellipse.RadiusX, 9);
        Assert.Equal(3, ellipse.RadiusY, 9);
        Assert.Equal(0.3, ellipse.RotationRadians, 9);
        Assert.Equal(4, Assert.Single(created.OfType<CadCircle>()).Radius, 9);
        Assert.Equal(5, Assert.Single(created.OfType<CadArc>()).Radius, 9);
        Assert.Single(created.OfType<CadLine>());
        Assert.True(region.IsErased);
    }

    private sealed class ResolvedReferenceFlaggingCommand(ICadCommand inner) : ICadCommand
    {
        public string Name => inner.Name;

        public CadDocumentChangeSet Execute(CadDocument document)
        {
            var result = inner.Execute(document);
            return new CadDocumentChangeSet(result.EntityChanges)
            {
                HasResolvedBlockReferenceChanges = true,
                IsDerivedGeometry = true,
                AffectsDocumentStructure = true,
                AffectsLayouts = true,
                TableChanges = CadDocumentTableChangeKind.BlockMetadata
            };
        }

        public CadDocumentChangeSet Undo(CadDocument document) => inner.Undo(document);
    }
}
