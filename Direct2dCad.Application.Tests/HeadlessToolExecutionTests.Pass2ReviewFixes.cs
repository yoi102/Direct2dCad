using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public void ToolDocumentSession_EditBlockDefinition_RejectsReadOnlyDocument()
    {
        var document = CadDocument.Create("ReadOnlySession");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        using var session = new CadToolDocumentSession(document);
        var blockId = session.CadEditor.CreateBlock([line.Id], "Part", CadPointD.Origin, LayerId.Default).CreatedBlockId!.Value;
        document.SetCompatibilityReadOnly("Read-only drawing.");

        var ex = Assert.Throws<InvalidOperationException>(() => session.EditBlockDefinition(blockId));
        Assert.Contains("Read-only", ex.Message);
    }

    [Fact]
    public async Task WorkspaceFillStyles_DistinctSolidColors_DoNotCollideOnStyleName()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("SolidColors").Session.CadEditor.Document;
        var c1 = document.AddCircle(new CadPointD(0, 0), 5);
        var c2 = document.AddCircle(new CadPointD(20, 0), 5);
        var executor = new CadWorkspaceToolExecutor(workspace);

        await Execute(executor, "set_entity_fill", new
        {
            entity_ids = new[] { c1.Id.Value },
            mode = "solid",
            color = "#FF0000"
        });
        await Execute(executor, "set_entity_fill", new
        {
            entity_ids = new[] { c2.Id.Value },
            mode = "solid",
            color = "#00FF00"
        });

        Assert.NotNull(c1.FillStyleId);
        Assert.NotNull(c2.FillStyleId);
        Assert.NotEqual(c1.FillStyleId, c2.FillStyleId);
        // Two styles were made before as well, both called "Solid Fill": the names are what tell them apart.
        Assert.NotEqual(document.Styles[c1.FillStyleId.Value].Name, document.Styles[c2.FillStyleId.Value].Name);
    }

    [Fact]
    public async Task WorkspaceFillStyles_NameAGradientTheSameInEveryCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // A decimal comma would give the same gradient another name on a German machine.
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            using var workspace = new HeadlessWorkspace();
            var document = workspace.CreateDocument("Gradient").Session.CadEditor.Document;
            var circle = document.AddCircle(new CadPointD(0, 0), 5);

            await Execute(new CadWorkspaceToolExecutor(workspace), "set_entity_fill", new
            {
                entity_ids = new[] { circle.Id.Value },
                mode = "gradient",
                gradient_kind = "Linear",
                gradient_scale = 0.5,
                stops = new object[] { new { offset = 0, color = "red" }, new { offset = 1, color = "blue" } }
            });

            Assert.Contains("scale 0.5 ", document.Styles[circle.FillStyleId!.Value].Name);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }
}
