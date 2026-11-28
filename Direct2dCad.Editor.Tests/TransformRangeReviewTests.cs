using Direct2dCad.Commands;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Tests.UndoInvariants;

namespace Direct2dCad.Editor.Tests;

/// <summary>
/// The editor's own move, rotate, scale, mirror, duplicate and array commands (the path the canvas and
/// grips use) refuse a result outside the finite coordinate range, or one so far out that the entity's
/// size rounds away. Only the Agent tools used to check this, so the editor could leave an entity that
/// could not be drawn, saved or undone faithfully.
/// </summary>
public sealed class TransformRangeReviewTests
{
    private const double Limit = CadTransformFiniteGuard.CoordinateLimit;

    public static TheoryData<string> Operations => new()
    {
        "move far", "move size loss", "scale huge", "rotate far pivot", "mirror far axis", "duplicate far", "rectangular array", "polar array"
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public void OutOfRangeTransformLeavesDocumentAndHistoryUnchanged(string operation)
    {
        var editor = new CadEditor(CadDocument.Create("Range"));
        var line = editor.AddLine(new(0, 0), new(10, 10));
        var circle = editor.AddCircle(new(20, 0), 5);
        editor.MoveEntities([line], new CadVectorD(1, 1));
        var document = CanonicalDocumentSnapshot.Capture(editor.Document);
        var history = editor.CreateDocumentHistorySnapshot();

        var error = Assert.Throws<CadTransformRangeException>(() =>
        {
            switch (operation)
            {
                case "move far": editor.MoveEntities([line, circle], new CadVectorD(2 * Limit, 0)); break;
                case "move size loss": editor.MoveEntities([line, circle], new CadVectorD(0, 1e300)); break;
                case "scale huge": editor.Execute(new ScaleEntitiesCommand([line, circle], CadPointD.Origin, 5e306)); break;
                case "rotate far pivot": editor.Execute(new RotateEntitiesCommand([line, circle], new CadPointD(0.6 * Limit, 0), Math.PI)); break;
                case "mirror far axis": editor.Execute(new MirrorEntitiesCommand([line, circle], new CadPointD(0.6 * Limit, 0), Math.PI / 2)); break;
                case "duplicate far": editor.DuplicateEntities([line, circle], new CadVectorD(2 * Limit, 0)); break;
                case "rectangular array": editor.Execute(new ArrayEntitiesCommand([line, circle], 1, 3, Limit, 1)); break;
                default: editor.Execute(new ArrayEntitiesCommand([line, circle], new CadPointD(0.6 * Limit, 0), 4, Math.PI * 2)); break;
            }
        });

        Assert.Contains("nothing was changed", error.Message);
        var after = CanonicalDocumentSnapshot.Capture(editor.Document);
        Assert.True(document.ContentEquals(after), CanonicalDocumentSnapshot.Describe(document, after));
        Assert.True(editor.DocumentHistoryEquals(history));
        editor.Undo();
        Assert.Equal(new CadPointD(0, 0), ((Direct2dCad.Db.Data.Entities.CadLine)editor.Document.GetEntity(line)).Start);
    }

    [Fact]
    public void InRangeTransformsStillRunAndUndo()
    {
        var editor = new CadEditor(CadDocument.Create("Range"));
        var line = editor.AddLine(new(0, 0), new(10, 10));
        var document = CanonicalDocumentSnapshot.Capture(editor.Document);

        editor.MoveEntities([line], new CadVectorD(1e6, -1e6));
        editor.Execute(new ScaleEntitiesCommand([line], CadPointD.Origin, 1e10));
        editor.Execute(new RotateEntitiesCommand([line], new CadPointD(5, 5), 1.2));
        editor.Execute(new MirrorEntitiesCommand([line], new CadPointD(3, 3), 0.7));
        for (var i = 0; i < 4; i++)
            editor.Undo();

        Assert.True(document.ContentEquals(CanonicalDocumentSnapshot.Capture(editor.Document)));
    }
}
