using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// Execute/undo/redo, access checks and reported changes for the single-property commands.
/// </summary>
public sealed class PropertyCommandContractTests
{
    private static readonly CadStrokeStyle Dashed = new(
        CadStrokeCap.Round, CadStrokeCap.Round, CadStrokeCap.Flat, CadStrokeDashStyle.Dash, CadStrokeLineJoin.Round);

    [Fact]
    public void SetEntityStrokeStyle_AppliesUndoesAndRedoesPerEntity()
    {
        var document = CadDocument.Create("Stroke");
        var first = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var second = document.AddCircle(new CadPointD(5, 5), 2);
        var firstStyle = Dashed with { DashStyle = CadStrokeDashStyle.Dot };
        first.SetStrokeStyle(firstStyle);
        var command = new SetEntityStrokeStyleCommand([first.Id, second.Id, first.Id], Dashed);

        var executed = command.Execute(document);

        Assert.Equal(Dashed, first.StrokeStyle);
        Assert.Equal(Dashed, second.StrokeStyle);
        AssertEntityChanges(executed, CadEntityChangeKind.Appearance, first.Id, second.Id);

        var undone = command.Undo(document);
        Assert.Equal(firstStyle, first.StrokeStyle);
        Assert.Equal(CadStrokeStyle.Default, second.StrokeStyle);
        AssertEntityChanges(undone, CadEntityChangeKind.Appearance, first.Id, second.Id);

        command.Execute(document);
        Assert.Equal(Dashed, first.StrokeStyle);
        Assert.Equal(Dashed, second.StrokeStyle);
    }

    [Fact]
    public void SetEntityVisibility_AppliesUndoesAndRedoesPerEntity()
    {
        var document = CadDocument.Create("Visibility");
        var visible = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var hidden = document.AddCircle(new CadPointD(5, 5), 2);
        hidden.SetVisible(false);
        var command = new SetEntityVisibilityCommand([visible.Id, hidden.Id], false);

        var executed = command.Execute(document);

        Assert.False(visible.IsVisible);
        Assert.False(hidden.IsVisible);
        AssertEntityChanges(executed, CadEntityChangeKind.Visibility, visible.Id, hidden.Id);

        var undone = command.Undo(document);
        Assert.True(visible.IsVisible);
        Assert.False(hidden.IsVisible);
        AssertEntityChanges(undone, CadEntityChangeKind.Visibility, visible.Id, hidden.Id);
    }

    [Fact]
    public void SetEntityZIndex_AppliesUndoesAndRedoesPerEntity()
    {
        var document = CadDocument.Create("Z");
        var first = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var second = document.AddCircle(new CadPointD(5, 5), 2);
        first.SetZIndex(3);
        var command = new SetEntityZIndexCommand([first.Id, second.Id], 9);

        var executed = command.Execute(document);

        Assert.Equal(9, first.ZIndex);
        Assert.Equal(9, second.ZIndex);
        AssertEntityChanges(executed, CadEntityChangeKind.DrawOrder, first.Id, second.Id);

        command.Undo(document);
        Assert.Equal(3, first.ZIndex);
        Assert.Equal(0, second.ZIndex);
    }

    public static TheoryData<string> LockedEntityCommands => new()
    {
        "StrokeStyle", "Visibility", "ZIndex", "Opacity", "Rename", "ChangeLayer", "Delete", "LineGeometry", "CornerRadius", "Orientation"
    };

    [Theory]
    [MemberData(nameof(LockedEntityCommands))]
    public void EntityCommands_RejectALockedEntityWithoutChangingAnything(string kind)
    {
        var document = CadDocument.Create("Locked");
        var target = document.CreateLayer("Target", CadColor.Green, CadLineWeight.Default);
        var free = document.AddRectangle(CadRectD.FromLTRB(0, 0, 10, 5));
        var locked = kind is "Opacity"
            ? (CadEntity)document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4])
            : kind is "LineGeometry"
                ? document.AddLine(CadPointD.Origin, new CadPointD(10, 0))
                : document.AddRectangle(CadRectD.FromLTRB(20, 0, 30, 5));
        locked.SetLocked(true);
        var snapshot = Snapshot(free, locked);
        ICadCommand command = kind switch
        {
            "StrokeStyle" => new SetEntityStrokeStyleCommand([free.Id, locked.Id], Dashed),
            "Visibility" => new SetEntityVisibilityCommand([free.Id, locked.Id], false),
            "ZIndex" => new SetEntityZIndexCommand([free.Id, locked.Id], 5),
            "Opacity" => new SetEntityOpacityCommand([locked.Id], 0.5),
            "Rename" => new RenameEntityCommand(locked.Id, "Renamed"),
            "ChangeLayer" => new ChangeLayerCommand([free.Id, locked.Id], target),
            "Delete" => new DeleteEntitiesCommand([free.Id, locked.Id]),
            "LineGeometry" => new SetLineGeometryCommand(locked.Id, new CadPointD(1, 1), new CadPointD(2, 2)),
            "CornerRadius" => new SetRectangleCornerRadiusCommand(locked.Id, 1, 1),
            "Orientation" => new SetEntityOrientationCommand(locked.Id, 0.5),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Assert.Throws<InvalidOperationException>(() => command.Execute(document));

        Assert.Equal(snapshot, Snapshot(free, locked));
    }

    [Fact]
    public void EntityCommands_RejectAnEmptyEntityList()
    {
        Assert.Throws<ArgumentException>(() => new SetEntityStrokeStyleCommand([], Dashed));
        Assert.Throws<ArgumentException>(() => new SetEntityVisibilityCommand([], true));
        Assert.Throws<ArgumentException>(() => new SetEntityZIndexCommand([], 1));
        Assert.Throws<ArgumentException>(() => new SetEntityOpacityCommand([], 0.5));
        Assert.Throws<ArgumentException>(() => new SetEntityLockedCommand([], true));
        Assert.Throws<ArgumentException>(() => new SetEntityLineWeightCommand([], null));
        Assert.Throws<ArgumentException>(() => new ChangeLayerCommand([], LayerId.Default));
        Assert.Throws<ArgumentException>(() => new DeleteEntitiesCommand([]));
        Assert.Throws<ArgumentException>(() => new MoveEntitiesCommand([], new CadVectorD(1, 0)));
        Assert.Throws<ArgumentException>(() => new DuplicateEntitiesCommand([], new CadVectorD(1, 0)));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void SetEntityOpacity_RejectsNonFiniteOpacity(double opacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetEntityOpacityCommand([new EntityId(1)], opacity));
    }

    [Fact]
    public void ChangeLayer_RejectsALockedTargetLayerAndReportsLayerChanges()
    {
        var document = CadDocument.Create("Layers");
        var target = document.CreateLayer("Target", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        document.GetLayer(target).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new ChangeLayerCommand([line.Id], target).Execute(document));
        Assert.Equal(LayerId.Default, line.LayerId);

        document.GetLayer(target).SetLocked(false);
        var command = new ChangeLayerCommand([line.Id], target);
        var executed = command.Execute(document);
        Assert.Equal(target, line.LayerId);
        AssertEntityChanges(executed, CadEntityChangeKind.Layer | CadEntityChangeKind.Appearance, line.Id);

        var undone = command.Undo(document);
        Assert.Equal(LayerId.Default, line.LayerId);
        AssertEntityChanges(undone, CadEntityChangeKind.Layer | CadEntityChangeKind.Appearance, line.Id);
    }

    [Fact]
    public void DeleteEntities_ReportsDeletionAndUndoRestoresPreviouslyErasedState()
    {
        var document = CadDocument.Create("Delete");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var command = new DeleteEntitiesCommand([line.Id]);

        var executed = command.Execute(document);
        Assert.True(line.IsErased);
        AssertEntityChanges(executed, CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility, line.Id);

        var undone = Assert.Single(command.Undo(document).EntityChanges);
        Assert.False(line.IsErased);
        Assert.Equal(line.Id, undone.EntityId);
        Assert.True(undone.Kind.HasFlag(CadEntityChangeKind.Visibility), undone.Kind.ToString());
    }

    [Fact]
    public void SetEntityLocked_LockingRequiresAnEditableEntityButUnlockingDoesNot()
    {
        var document = CadDocument.Create("Lock");
        var layerId = document.CreateLayer("Locked layer", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), layerId);
        var lockedEntity = document.AddLine(CadPointD.Origin, new CadPointD(5, 0), layerId);
        lockedEntity.SetLocked(true);
        document.GetLayer(layerId).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new SetEntityLockedCommand([line.Id], true).Execute(document));
        Assert.False(line.IsLocked);

        // Re-locking an already locked entity and unlocking are allowed on a locked layer.
        new SetEntityLockedCommand([lockedEntity.Id], true).Execute(document);
        Assert.True(lockedEntity.IsLocked);
        var unlock = new SetEntityLockedCommand([lockedEntity.Id, line.Id], false);
        var executed = unlock.Execute(document);
        Assert.False(lockedEntity.IsLocked);
        AssertEntityChanges(executed, CadEntityChangeKind.Metadata, lockedEntity.Id, line.Id);

        unlock.Undo(document);
        Assert.True(lockedEntity.IsLocked);
        Assert.False(line.IsLocked);
    }

    [Fact]
    public void SetEntityLocked_RejectsAnErasedEntity()
    {
        var document = CadDocument.Create("Erased");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        line.Erase();

        Assert.Throws<InvalidOperationException>(() => new SetEntityLockedCommand([line.Id], false).Execute(document));
    }

    [Fact]
    public void RenameEntity_RenamesUndoesAndKeepsTheOriginalNameAcrossRedo()
    {
        var document = CadDocument.Create("Rename");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), name: "Original");
        var command = new RenameEntityCommand(line.Id, "Renamed");

        Assert.False(command.Undo(document).DocumentChanged);
        Assert.Equal("Original", line.Name);

        var executed = command.Execute(document);
        Assert.Equal("Renamed", line.Name);
        AssertEntityChanges(executed, CadEntityChangeKind.Metadata, line.Id);

        AssertEntityChanges(command.Undo(document), CadEntityChangeKind.Metadata, line.Id);
        Assert.Equal("Original", line.Name);

        command.Execute(document);
        command.Undo(document);
        Assert.Equal("Original", line.Name);

        new RenameEntityCommand(line.Id, null!).Execute(document);
        Assert.Equal(string.Empty, line.Name);
    }

    [Fact]
    public void RenameLayer_RenamesUndoesAndReportsLayerMetadata()
    {
        var document = CadDocument.Create("Rename layer");
        var layerId = document.CreateLayer("Before", CadColor.Green, CadLineWeight.Default);
        var command = new RenameLayerCommand(layerId, "After");

        Assert.False(command.Undo(document).DocumentChanged);

        var executed = command.Execute(document);
        Assert.Equal("After", document.GetLayer(layerId).Name);
        Assert.Equal(CadDocumentTableChangeKind.LayerMetadata, executed.TableChanges);

        var undone = command.Undo(document);
        Assert.Equal("Before", document.GetLayer(layerId).Name);
        Assert.Equal(CadDocumentTableChangeKind.LayerMetadata, undone.TableChanges);

        command.Execute(document);
        command.Undo(document);
        Assert.Equal("Before", document.GetLayer(layerId).Name);
    }

    [Fact]
    public void SetLineGeometry_SetsUndoesAndRejectsOtherEntityTypes()
    {
        var document = CadDocument.Create("Line geometry");
        var line = document.AddLine(new CadPointD(1, 2), new CadPointD(3, 4));
        var circle = document.AddCircle(CadPointD.Origin, 1);
        var command = new SetLineGeometryCommand(line.Id, new CadPointD(10, 20), new CadPointD(30, 40));

        Assert.False(command.Undo(document).DocumentChanged);
        Assert.Equal(new CadPointD(1, 2), line.Start);

        var executed = command.Execute(document);
        Assert.Equal(new CadPointD(10, 20), line.Start);
        Assert.Equal(new CadPointD(30, 40), line.End);
        AssertEntityChangesInclude(executed, CadEntityChangeKind.Geometry, line.Id);

        AssertEntityChangesInclude(command.Undo(document), CadEntityChangeKind.Geometry, line.Id);
        Assert.Equal(new CadPointD(1, 2), line.Start);
        Assert.Equal(new CadPointD(3, 4), line.End);

        Assert.Throws<InvalidOperationException>(() =>
            new SetLineGeometryCommand(circle.Id, CadPointD.Origin, new CadPointD(1, 1)).Execute(document));
    }

    [Fact]
    public void SetRectangleCornerRadius_SetsUndoesAndRejectsOtherEntityTypes()
    {
        var document = CadDocument.Create("Corner radius");
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10));
        rectangle.SetCornerRadius(1, 0.5);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        var command = new SetRectangleCornerRadiusCommand(rectangle.Id, 3, 2);

        Assert.False(command.Undo(document).DocumentChanged);

        var executed = command.Execute(document);
        Assert.Equal(3, rectangle.CornerRadiusX);
        Assert.Equal(2, rectangle.CornerRadiusY);
        AssertEntityChanges(executed, CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, rectangle.Id);

        var undone = command.Undo(document);
        Assert.Equal(1, rectangle.CornerRadiusX);
        Assert.Equal(0.5, rectangle.CornerRadiusY);
        AssertEntityChanges(undone, CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, rectangle.Id);

        Assert.Throws<InvalidOperationException>(() => new SetRectangleCornerRadiusCommand(line.Id, 1, 1).Execute(document));
    }

    [Fact]
    public void SetEntityOrientation_RotatesSupportedEntitiesAndUndoRestores()
    {
        var document = CadDocument.Create("Orientation");
        var ellipse = document.AddEllipse(new CadPointD(5, 5), 4, 2);
        var ellipseArc = document.AddEllipseArc(new CadPointD(5, 5), 4, 2, 0, Math.PI);
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10));
        ellipse.SetRotation(0.1);

        foreach (var entity in new CadEntity[] { ellipse, ellipseArc, rectangle })
        {
            var before = SetEntityOrientationCommand.Rotation(entity);
            var command = new SetEntityOrientationCommand(entity.Id, 0.75);

            var executed = command.Execute(document);
            Assert.Equal(0.75, SetEntityOrientationCommand.Rotation(entity), 12);
            AssertEntityChangesInclude(executed, CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, entity.Id);

            var undone = command.Undo(document);
            Assert.Equal(before, SetEntityOrientationCommand.Rotation(entity), 12);
            AssertEntityChangesInclude(undone, CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, entity.Id);
        }

        Assert.Equal(0.1, ellipse.RotationRadians, 12);
    }

    [Fact]
    public void SetEntityOrientation_RejectsNonFiniteAnglesAndUnsupportedEntities()
    {
        var document = CadDocument.Create("Orientation errors");
        var ellipse = document.AddEllipse(new CadPointD(5, 5), 4, 2);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));

        Assert.Throws<ArgumentOutOfRangeException>(() => new SetEntityOrientationCommand(ellipse.Id, double.NaN).Execute(document));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetEntityOrientationCommand(ellipse.Id, double.PositiveInfinity).Execute(document));
        Assert.Equal(0, ellipse.RotationRadians);
        Assert.Throws<NotSupportedException>(() => new SetEntityOrientationCommand(line.Id, 0.5).Execute(document));
    }

    [Fact]
    public void SetBackgroundColor_SetsUndoesAndReportsViewSettings()
    {
        var document = CadDocument.Create("Background");
        var original = document.ViewSettings.BackgroundColor;
        var command = new SetBackgroundColorCommand(CadColor.Red);

        Assert.False(command.Undo(document).DocumentChanged);
        Assert.Equal(original, document.ViewSettings.BackgroundColor);

        Assert.True(command.Execute(document).AffectsViewSettings);
        Assert.Equal(CadColor.Red, document.ViewSettings.BackgroundColor);

        Assert.True(command.Undo(document).AffectsViewSettings);
        Assert.Equal(original, document.ViewSettings.BackgroundColor);
    }

    [Fact]
    public void SetOriginPosition_SetsUndoesAndRejectsNonFiniteCoordinates()
    {
        var document = CadDocument.Create("Origin");
        var original = document.ViewSettings.Origin.Position;
        var command = new SetOriginPositionCommand(new CadPointD(12, -3));

        Assert.False(command.Undo(document).DocumentChanged);

        Assert.True(command.Execute(document).AffectsViewSettings);
        Assert.Equal(new CadPointD(12, -3), document.ViewSettings.Origin.Position);
        Assert.True(command.Undo(document).AffectsViewSettings);
        Assert.Equal(original, document.ViewSettings.Origin.Position);

        Assert.Throws<ArgumentOutOfRangeException>(() => new SetOriginPositionCommand(new CadPointD(double.NaN, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetOriginPositionCommand(new CadPointD(0, double.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetOriginPositionCommand(new CadPointD(double.PositiveInfinity, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetOriginPositionCommand(new CadPointD(0, double.NegativeInfinity)));
    }

    [Fact]
    public void SetSnapSettings_ValidatesSetsAndUndoRestores()
    {
        var document = CadDocument.Create("Snap");
        var original = document.ViewSettings.Snap;
        var updated = new CadSnapSettings { GridEnabled = true, ScreenTolerance = 20, Modes = CadObjectSnapModes.Nearest };
        var command = new SetSnapSettingsCommand(updated);

        Assert.True(command.Execute(document).AffectsViewSettings);
        Assert.Same(updated, document.ViewSettings.Snap);
        Assert.True(command.Undo(document).AffectsViewSettings);
        Assert.Same(original, document.ViewSettings.Snap);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SetSnapSettingsCommand(new CadSnapSettings { ScreenTolerance = 1 }).Execute(document));
        Assert.Same(original, document.ViewSettings.Snap);
    }

    [Fact]
    public void SetSnapSettings_UndoBeforeExecuteKeepsTheCurrentSettings()
    {
        var document = CadDocument.Create("Snap undo");
        var original = document.ViewSettings.Snap;

        new SetSnapSettingsCommand(new CadSnapSettings { GridEnabled = true }).Undo(document);

        Assert.Same(original, document.ViewSettings.Snap);
    }

    [Fact]
    public void SetLayerDrawingPriorities_ReplacesPrioritiesAndUndoRestoresTheOriginalTable()
    {
        var document = CadDocument.Create("Priorities");
        var first = document.CreateLayer("First", CadColor.Green, CadLineWeight.Default);
        var second = document.CreateLayer("Second", CadColor.Red, CadLineWeight.Default);
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        priorities.SetDefaultPriority(5);
        priorities.SetPriority(first, 1);
        var command = new SetLayerDrawingPrioritiesCommand(new Dictionary<LayerId, int> { [second] = 7 }, defaultPriority: 3);

        Assert.False(command.Undo(document).DocumentChanged);

        var executed = command.Execute(document);
        Assert.Equal(CadDocumentTableChangeKind.LayerOrder, executed.TableChanges);
        Assert.Equal(3, priorities.DefaultPriority);
        Assert.Equal(new Dictionary<LayerId, int> { [second] = 7 }, priorities.Priorities);

        var undone = command.Undo(document);
        Assert.Equal(CadDocumentTableChangeKind.LayerOrder, undone.TableChanges);
        Assert.Equal(5, priorities.DefaultPriority);
        Assert.Equal(new Dictionary<LayerId, int> { [first] = 1 }, priorities.Priorities);

        // Redo captures nothing new: a second undo still restores the original table.
        command.Execute(document);
        Assert.Equal(3, priorities.DefaultPriority);
        command.Undo(document);
        Assert.Equal(5, priorities.DefaultPriority);
        Assert.Equal(new Dictionary<LayerId, int> { [first] = 1 }, priorities.Priorities);
    }

    private static void AssertEntityChanges(CadDocumentChangeSet changes, CadEntityChangeKind kind, params EntityId[] ids)
    {
        Assert.Equal(ids.Order(), changes.EntityChanges.Select(change => change.EntityId).Order());
        Assert.All(changes.EntityChanges, change => Assert.Equal(kind, change.Kind));
    }

    private static void AssertEntityChangesInclude(CadDocumentChangeSet changes, CadEntityChangeKind kind, EntityId id)
    {
        var change = Assert.Single(changes.EntityChanges, change => change.EntityId == id);
        Assert.True((change.Kind & kind) == kind, change.Kind.ToString());
    }

    private static string Snapshot(params CadEntity[] entities) => string.Join(";", entities.Select(entity =>
        $"{entity.Id}:{entity.LayerId}:{entity.Name}:{entity.IsErased}:{entity.IsVisible}:{entity.ZIndex}:{entity.StrokeStyle}:{entity.Bounds}:" +
        (entity switch
        {
            CadImage image => image.Opacity.ToString(),
            CadRectangle rectangle => $"{rectangle.CornerRadiusX},{rectangle.RotationRadians}",
            _ => ""
        })));
}
