using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Tests.UndoInvariants;

namespace Direct2dCad.Editor.Tests;

public sealed class UndoHistoryMemoryReviewTests
{
    [Fact]
    [Trait("Category", "Scale")]
    public void ManyLargeMovesStayUndoableWithinTheDefaultBudget()
    {
        // 120k entities is past the old 100k-object cap, where one move was charged the whole 256 MB budget.
        var document = CadDocument.Create("Large moves");
        for (var index = 0; index < 120_000; index++)
            document.AddLine(new(index * 0.731, index % 97 * 1.37), new(index * 0.731 + 4.3, index % 89 * 1.91));
        var ids = document.Entities.Keys.ToArray();
        var original = ids.Select(id => (CadLine)document.GetEntity(id)).Select(line => (line.Start, line.End)).ToArray();
        var editor = new CadEditor(document);
        Assert.Equal(256L * 1024 * 1024, editor.DocumentHistorySettings.MaximumUndoBytes);

        const int moves = 20;
        for (var move = 0; move < moves; move++)
            editor.MoveEntities(ids, move % 2 == 0 ? new CadVectorD(1, 0) : new CadVectorD(0.1 * move, -0.37));

        Assert.True(editor.DocumentCommands.EstimatedHistoryBytes < 64L * 1024 * 1024,
            $"{editor.DocumentCommands.EstimatedHistoryBytes / 1048576.0:F1} MB");
        for (var move = 0; move < moves; move++)
        {
            Assert.True(editor.DocumentCommands.CanUndo, $"only {move} of {moves} moves could be undone");
            editor.UndoDocument();
        }
        Assert.False(editor.DocumentCommands.CanUndo);
        for (var index = 0; index < ids.Length; index++)
        {
            var line = (CadLine)document.GetEntity(ids[index]);
            AssertBitEqual(original[index].Start, line.Start);
            AssertBitEqual(original[index].End, line.End);
        }
    }

    [Fact]
    [Trait("Category", "Scale")]
    public void HistoryIsStillTrimmedWhenTheRetainedPayloadExceedsTheBudget()
    {
        var document = CadDocument.Create("Trim");
        for (var index = 0; index < 30_000; index++)
            document.AddLine(new(index * 0.731, 1.3), new(index * 0.731 + 4.3, 2.9));
        var ids = document.Entities.Keys.ToArray();
        var editor = new CadEditor(document);
        // A rotation keeps every coordinate (about 40 bytes per line), so ten of them need about 12 MB.
        const long budget = 4L * 1024 * 1024;
        editor.DocumentHistorySettings.MaximumUndoBytes = budget;
        var states = new List<CanonicalDocumentSnapshot> { CanonicalDocumentSnapshot.Capture(document) };

        for (var step = 0; step < 10; step++)
        {
            editor.Execute(new RotateEntitiesCommand(ids, new CadPointD(3, 4), 0.1 + step * 0.01));
            states.Add(CanonicalDocumentSnapshot.Capture(document));
        }

        Assert.True(editor.DocumentCommands.EstimatedHistoryBytes <= budget);
        var kept = 0;
        for (; editor.DocumentCommands.CanUndo; kept++)
        {
            editor.UndoDocument();
            Assert.True(states[^(kept + 2)].ContentEquals(CanonicalDocumentSnapshot.Capture(document)));
        }
        Assert.InRange(kept, 2, 4);
    }

    [Fact]
    public void CompactTransformSnapshotsRestoreEveryEntityKindExactly()
    {
        var document = CadDocument.Create("Kinds");
        var block = document.CreateBlockDefinition("Part", CadPointD.Origin);
        var ids = new List<EntityId>
        {
            document.AddLine(new(0.1, 0.7), new(3.3, -2.9)).Id,
            document.AddCircle(new(-0.3, 1e-7), 2.5).Id,
            document.AddEllipse(new(5.5, 0.25), 3, 1.5).Id,
            document.AddEllipseArc(new(-4.4, 2.2), 2, 1, 0.3, 2.1).Id,
            document.AddArc(new(7.1, -3.3), 1.25, 0.5, 1.75).Id,
            document.AddRectangle(CadRectD.FromXYWH(-0.0, 0.3, 4.4, 2.2), 0.4, 0.3).Id,
            document.AddPolyline([new(0, 0), new(1e-9, 3.3), new(-7.77, 0.1)], isClosed: true).Id,
            document.AddSpline([new(0, 0), new(1.3, 2.7), new(4.1, -0.3), new(6.6, 1.9)]).Id,
            document.AddSpline([new(0, 0), new(2.3, 1.7), new(-1.1, 3.3)], closed: true).Id,
            document.AddText("unmeasured", new(1.1, 2.2), 1.8, 0.2).Id,
            document.AddShapeText("shape", new(-2.2, 4.4), 2.5, 0.4).Id,
            document.AddImage(CadRectD.FromXYWH(10.1, 10.3, 5, 4), 1, 1, 4, [1, 2, 3, 4]).Id,
            document.AddOleObject(CadRectD.FromXYWH(-10.1, 10.3, 5, 4), [1, 2, 3]).Id,
            document.AddBlockReference(block, new(20.2, -3.3), rotationRadians: 0.7, scaleX: 1.5, scaleY: 0.5).Id,
        };
        var measured = document.AddText("measured", new(3.3, -4.4), 2.2);
        measured.SetLocalBounds(CadRectD.FromXYWH(0, -0.4, 7.3, 2.6));
        ids.Add(measured.Id);
        document.RefreshBlockReferenceBounds();
        // OLE objects only move.
        var rotatable = ids.Where(id => document.GetEntity(id) is not CadOleObject).ToArray();
        var editor = new CadEditor(document);
        var before = CanonicalDocumentSnapshot.Capture(document);
        // Deltas far larger than the coordinates make "after - delta" lose bits, so those values must be kept.
        ICadCommand[] commands =
        [
            new MoveEntitiesCommand(ids, new CadVectorD(1, 0)),
            new MoveEntitiesCommand(ids, new CadVectorD(1e9 + 0.3, -0.1)),
            new MoveEntitiesCommand(ids, new CadVectorD(-0.0, 1e-300)),
            new RotateEntitiesCommand(rotatable, new CadPointD(0.3, -0.7), 0.37),
            new ScaleEntitiesCommand(rotatable, new CadPointD(1.1, 2.2), 1.0 / 3),
            new MirrorEntitiesCommand(rotatable, new CadPointD(-0.5, 0.25), 0.61),
        ];
        var afterEach = new List<CanonicalDocumentSnapshot>();
        foreach (var command in commands)
        {
            editor.Execute(command);
            afterEach.Add(CanonicalDocumentSnapshot.Capture(document));
        }

        for (var cycle = 0; cycle < 3; cycle++)
        {
            for (var index = commands.Length - 1; index >= 0; index--)
            {
                Assert.True(afterEach[index].ContentEquals(CanonicalDocumentSnapshot.Capture(document)),
                    CanonicalDocumentSnapshot.Describe(afterEach[index], CanonicalDocumentSnapshot.Capture(document)));
                editor.UndoDocument();
            }
            var restored = CanonicalDocumentSnapshot.Capture(document);
            Assert.True(before.ContentEquals(restored), CanonicalDocumentSnapshot.Describe(before, restored));
            foreach (var _ in commands)
                editor.RedoDocument();
        }
    }

    private static void AssertBitEqual(CadPointD expected, CadPointD actual)
    {
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.X), BitConverter.DoubleToInt64Bits(actual.X));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Y), BitConverter.DoubleToInt64Bits(actual.Y));
    }
}
