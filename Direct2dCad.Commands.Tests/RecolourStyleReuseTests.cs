using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Commands.Tests;

/// <summary>Picking colours one after another used to add a new "Color r,g,b,a" style every time.</summary>
public sealed class RecolourStyleReuseTests
{
    private static int ColorStyleCount(CadDocument document) =>
        document.Styles.Values.Count(style => style.Name.StartsWith("Color ", StringComparison.Ordinal));

    [Fact]
    public void RecolouringToAColourThatAlreadyHasAStyleReusesIt()
    {
        var document = CadDocument.Create("recolour");
        var first = document.AddLine(new(0, 0), new(10, 0));
        var second = document.AddLine(new(0, 5), new(10, 5));
        new SetEntityColorCommand([first.Id], CadColor.Red).Execute(document);

        new SetEntityColorCommand([second.Id], CadColor.Red).Execute(document);

        Assert.Equal(1, ColorStyleCount(document));
        Assert.Equal(first.GetGraphicStyleId(), second.GetGraphicStyleId());
    }

    [Fact]
    public void PickingColoursOneAfterAnotherLeavesOneStyleAndUndoBringsEachBack()
    {
        var document = CadDocument.Create("recolour");
        var line = document.AddLine(new(0, 0), new(10, 0));
        var red = new SetEntityColorCommand([line.Id], CadColor.Red);
        var blue = new SetEntityColorCommand([line.Id], CadColor.Blue);
        var green = new SetEntityColorCommand([line.Id], CadColor.Green);
        red.Execute(document);
        blue.Execute(document);
        green.Execute(document);

        Assert.Equal(1, ColorStyleCount(document));
        Assert.Equal(CadColor.Green, document.GetStyle<CadGraphicStyle>(line.GetGraphicStyleId()!.Value).StrokeColor);

        green.Undo(document);
        Assert.Equal(1, ColorStyleCount(document));
        Assert.Equal(CadColor.Blue, document.GetStyle<CadGraphicStyle>(line.GetGraphicStyleId()!.Value).StrokeColor);
        blue.Undo(document);
        Assert.Equal(CadColor.Red, document.GetStyle<CadGraphicStyle>(line.GetGraphicStyleId()!.Value).StrokeColor);
        blue.Execute(document);
        green.Execute(document);
        Assert.Equal(1, ColorStyleCount(document));
        Assert.Equal(CadColor.Green, document.GetStyle<CadGraphicStyle>(line.GetGraphicStyleId()!.Value).StrokeColor);
    }

    [Fact]
    public void AReplacedStyleThatAnErasedEntityStillUsesIsKept()
    {
        // Undoing the erase must find the style again.
        var document = CadDocument.Create("recolour");
        var kept = document.AddLine(new(0, 0), new(10, 0));
        var erased = document.AddLine(new(0, 5), new(10, 5));
        new SetEntityColorCommand([kept.Id, erased.Id], CadColor.Red).Execute(document);
        var redStyle = kept.GetGraphicStyleId()!.Value;
        erased.Erase();

        new SetEntityColorCommand([kept.Id], CadColor.Blue).Execute(document);

        Assert.True(document.Styles.ContainsKey(redStyle));
    }

    [Fact]
    public void StylesNotMadeByARecolourAreNeverRemoved()
    {
        var document = CadDocument.Create("recolour");
        var userStyle = document.CreateGraphicStyle("Outline", CadColor.Red, CadLineWeight.ByLayer, LineTypeId.Continuous);
        var line = document.AddLine(new(0, 0), new(10, 0), graphicStyleId: userStyle);

        new SetEntityColorCommand([line.Id], CadColor.Blue).Execute(document);

        Assert.True(document.Styles.ContainsKey(userStyle));
    }
}
