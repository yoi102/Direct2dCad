using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// The batch forms a command that adds or removes thousands of line types uses (EXPLODE at many reference scales):
/// they check names once for all, and find what is in use in one pass, with the rules of the one-at-a-time forms.
/// </summary>
public sealed class LineTypeBatchTests
{
    [Fact]
    public void AddingLineTypesBackChecksEveryNameAndAddsAllOrNone()
    {
        var document = CadDocument.Create("line types");
        var dashed = document.GetLineType(document.CreateLineType("Dashed", [2, -1]));
        var hidden = document.GetLineType(document.CreateLineType("Hidden", [1, -1]));
        Assert.True(document.RemoveLineTypeCore(dashed.Id));
        Assert.True(document.RemoveLineTypeCore(hidden.Id));
        var clash = document.CreateLineType("HIDDEN", [3, -1]);

        // Names compare as CreateLineType compares them, ignoring case; nothing is added when one clashes.
        Assert.Throws<InvalidOperationException>(() => document.AddLineTypesCore([dashed, hidden]));
        Assert.False(document.LineTypes.ContainsKey(dashed.Id));

        Assert.True(document.RemoveLineTypeCore(clash));
        document.AddLineTypesCore([dashed, hidden]);
        Assert.Same(dashed, document.GetLineType(dashed.Id));
        Assert.Same(hidden, document.GetLineType(hidden.Id));
        Assert.Throws<InvalidOperationException>(() => document.AddLineTypesCore([dashed]));
        Assert.Throws<InvalidOperationException>(() => document.RemoveLineTypeCore(LineTypeId.Continuous));
    }

    [Fact]
    public void TheLineTypesAndHatchPatternsInUseAreTheOnesTheirReferenceCountsCount()
    {
        var document = CadDocument.Create("in use");
        var used = document.CreateLineType("Used", [2, -1]);
        document.CreateLineType("Unused", [1, -1]);
        document.CreateGraphicStyle("Pen", CadColor.Red, CadLineWeight.Default, used);
        var pattern = document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(2));
        document.CreateHatchPattern("Spare", CadHatchPatternLines.Horizontal(3));
        document.CreateHatchFillStyle("Fill", pattern, CadColor.Green);

        var lineTypes = document.GetLineTypeIdsInUse();
        Assert.All(document.LineTypes.Keys, id => Assert.Equal(document.GetLineTypeReferenceCount(id) > 0, lineTypes.Contains(id)));
        Assert.Contains(used, lineTypes);
        var patterns = document.GetHatchPatternIdsInUse();
        Assert.All(document.HatchPatterns.Keys, id => Assert.Equal(document.GetHatchPatternReferenceCount(id) > 0, patterns.Contains(id)));
        Assert.Equal([pattern], patterns);
    }
}
