using Direct2dCad.Application.Tools;
using Direct2dCad.Commands;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed class CadToolHelperTests
{
    private sealed record Item(long Id, string Name);

    private static readonly Item[] Items = [new(1, "Walls"), new(2, "Doors"), new(3, "walls"), new(42, "7"), new(7, "Seven")];

    [Fact]
    public void NamedLookupPrefersAnExactIdOverANameThatLooksLikeANumber()
    {
        Assert.Equal(7, Find(" 7 ")!.Id);
        Assert.Equal(2, Find("2")!.Id);
    }

    [Fact]
    public void NamedLookupMatchesNamesIgnoringCaseAndSurroundingSpace()
    {
        Assert.Equal(2, Find("  DOORS ")!.Id);
        Assert.Null(Find("Windows"));
    }

    [Fact]
    public void NamedLookupRejectsAmbiguousNamesAndListsTheCandidates()
    {
        var error = Assert.Throws<ArgumentException>(() => Find("WALLS"));

        Assert.Equal("Layer name 'WALLS' matches 2 items (IDs 1, 3). Use the ID to choose one.", error.Message);
    }

    [Fact]
    public void EnsureNameIsFreeRejectsCaseInsensitiveDuplicatesOnly()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            CadNamedItemLookup.EnsureNameIsFree(Items, " doors ", item => item.Name, item => item.Id, "layer"));

        Assert.Equal("A layer named 'doors' already exists (ID 2). Choose a different name.", error.Message);
        CadNamedItemLookup.EnsureNameIsFree(Items, "Windows", item => item.Name, item => item.Id, "layer");
    }

    [Fact]
    public void FiniteGuardAcceptsOrdinaryTransforms()
    {
        var document = CadDocument.Create("Guard");
        CadEntity[] entities = [document.AddLine(new CadPointD(1, 2), new CadPointD(3, 4)), document.AddCircle(new CadPointD(5, 5), 2)];

        CadTransformFiniteGuard.EnsureTranslation("move_entities", entities, new CadVectorD(1e6, -1e6));
        CadTransformFiniteGuard.EnsureRotation("rotate_entities", entities, new CadPointD(10, 10), 1.2);
        CadTransformFiniteGuard.EnsureScale("scale_entities", entities, CadPointD.Origin, 1e10);
        CadTransformFiniteGuard.EnsureMirror("mirror_entities", entities, new CadPointD(3, 3), 0.7);
    }

    // Results may reach CoordinateLimit (a quarter of the double range, so later arithmetic on them stays
    // finite) and must keep the entity's size: lengths below are large enough not to round away there.
    private const double Limit = CadTransformFiniteGuard.CoordinateLimit;

    [Fact]
    public void FiniteGuardRejectsTranslationsBeyondTheCoordinateLimit()
    {
        var document = CadDocument.Create("Guard move");
        var line = document.AddLine(new CadPointD(0.6 * Limit, 0), new CadPointD(0.9 * Limit, 0));

        var error = Assert.Throws<CadTransformRangeException>(() =>
            CadTransformFiniteGuard.EnsureTranslation("move_entities", [line], new CadVectorD(0.6 * Limit, 0)));

        Assert.StartsWith($"move_entities would move entity {line.Id.Value} beyond the finite coordinate range", error.Message);
        CadTransformFiniteGuard.EnsureTranslation("move_entities", [line], new CadVectorD(-0.6 * Limit, 0));
    }

    [Fact]
    public void FiniteGuardRejectsRotationsThatOverflow()
    {
        var document = CadDocument.Create("Guard rotate");
        var within = document.AddLine(new CadPointD(0.6 * Limit, 0.6 * Limit), new CadPointD(0.6 * Limit, 0.55 * Limit));
        var beyond = document.AddLine(new CadPointD(0.8 * Limit, 0.8 * Limit), new CadPointD(0.8 * Limit, 0.75 * Limit));

        CadTransformFiniteGuard.EnsureRotation("rotate_entities", [within], CadPointD.Origin, Math.PI / 4);
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureRotation("rotate_entities", [beyond], CadPointD.Origin, Math.PI / 4));
        CadTransformFiniteGuard.EnsureRotation("rotate_entities", [beyond], CadPointD.Origin, Math.PI);
    }

    [Fact]
    public void FiniteGuardRejectsScalesThatOverflowPointsOrSizes()
    {
        var document = CadDocument.Create("Guard scale");
        var line = document.AddLine(new CadPointD(1e300, 0), new CadPointD(1e300, 1e295));
        var circle = document.AddCircle(CadPointD.Origin, 1e300);

        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureScale("scale_entities", [line], CadPointD.Origin, 1e10));
        CadTransformFiniteGuard.EnsureScale("scale_entities", [line], new CadPointD(1e300, 0), 1e5);
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureScale("scale_entities", [circle], CadPointD.Origin, 1e10));
    }

    [Fact]
    public void FiniteGuardRejectsMirrorsAcrossAFarAxis()
    {
        var document = CadDocument.Create("Guard mirror");
        var line = document.AddLine(new CadPointD(0.8 * Limit, 0), new CadPointD(0.8 * Limit, 1e300));

        Assert.Throws<CadTransformRangeException>(() =>
            CadTransformFiniteGuard.EnsureMirror("mirror_entities", [line], new CadPointD(-0.8 * Limit, 0), Math.PI / 2));
        CadTransformFiniteGuard.EnsureMirror("mirror_entities", [line], CadPointD.Origin, 0);
        CadTransformFiniteGuard.EnsureMirror("mirror_entities", [line], new CadPointD(0.8 * Limit, 0), Math.PI / 2);
    }

    [Fact]
    public void FiniteGuardChecksTheRebuiltFrameOfRotatedRectangles()
    {
        var document = CadDocument.Create("Guard frame");
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0.38 * Limit, 0, 0.4 * Limit, 0.05 * Limit));

        Assert.Throws<CadTransformRangeException>(() =>
            CadTransformFiniteGuard.EnsureRotation("rotate_entities", [rectangle], new CadPointD(-0.5 * Limit, 0), Math.PI));
        CadTransformFiniteGuard.EnsureRotation("rotate_entities", [rectangle], new CadPointD(0.38 * Limit, 0), 0.1);
    }

    [Fact]
    public void FiniteGuardMeasuresRotationsAndScalesRelativeToAFarPivot()
    {
        var document = CadDocument.Create("Far pivot");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(1, 1));
        var far = new CadPointD(0.9 * Limit, 0.9 * Limit);

        // Half a turn, a negative scale or a mirror about a far pivot carries the line beyond the limit.
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureRotation("rotate_entities", [line], far, Math.PI));
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureScale("scale_entities", [line], far, -1));
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureMirror("mirror_entities", [line], new CadPointD(0, 0.9 * Limit), 0));
        // Even an identity transform about it is refused: the line's 1-unit size cannot survive being
        // measured from a pivot that far away, so the command would collapse it.
        Assert.Throws<CadTransformRangeException>(() => CadTransformFiniteGuard.EnsureRotation("rotate_entities", [line], far, 0));
        // About a pivot near the drawing, the same transforms are fine.
        CadTransformFiniteGuard.EnsureRotation("rotate_entities", [line], new CadPointD(5, 5), Math.PI);
        CadTransformFiniteGuard.EnsureScale("scale_entities", [line], new CadPointD(5, 5), -1);
    }

    [Fact]
    public void FiniteGuardRejectsAnEntityWhoseExtentOverflowsEvenIfItsCentreDoesNot()
    {
        var document = CadDocument.Create("Extent");
        var circle = document.AddCircle(new CadPointD(0.7 * Limit, 0), 0.2 * Limit);

        Assert.Throws<CadTransformRangeException>(() =>
            CadTransformFiniteGuard.EnsureTranslation("move_entities", [circle], new CadVectorD(0.15 * Limit, 0)));
        CadTransformFiniteGuard.EnsureTranslation("move_entities", [circle], new CadVectorD(0.05 * Limit, 0));
    }

    [Fact]
    public void SummarizeShortcutResult_ReturnsNullForNonObjectOrIncompletePayload()
    {
        Assert.Null(CadToolCommandLineService.SummarizeShortcutResult("create_document", null, """{"success":true,"result":null}"""));
        Assert.Null(CadToolCommandLineService.SummarizeShortcutResult("create_document", null, """{"success":true,"result":[1,2]}"""));
        Assert.Null(CadToolCommandLineService.SummarizeShortcutResult("save_document", null, """{"success":true,"result":{"document":{"name":"A"}}}"""));
        Assert.Null(CadToolCommandLineService.SummarizeShortcutResult("create_layer", null, """{"success":true,"result":{}}"""));
    }

    [Theory]
    [InlineData(@"C:\Drawings\plan.d2cad:stream")]
    [InlineData(@"C:\Drawings\CON:foo")]
    [InlineData(@"C:\Drawings\NUL:bar")]
    [InlineData(@"C:\Drawings\plan.d2cad.")]
    [InlineData(@"C:\Drawings\plan.d2cad ")]
    public void PathPolicyRejectsAlternateDataStreamsColonDevicesAndTrailingDotsOrSpaces(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Throws<ArgumentException>(() => CadToolPathPolicy.RequireLocalAbsolutePath(path, "file_path"));
    }

    private static Item? Find(string value) =>
        CadNamedItemLookup.Find(Items, value, item => item.Name, item => item.Id, "Layer");
}
