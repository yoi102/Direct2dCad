using Direct2dCad.Commands;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Services.Interactions;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class CadClipboardInteractionServiceTests
{
    [Fact]
    public void CrossDocumentPreviewShowsTheCopiedLineTypeNotTheTargetsSameId()
    {
        var (source, snapshot, hidden) = CreateHiddenLineSnapshot();

        // The target reuses the source's raw id for an unrelated line type.
        var target = CadDocument.Create("Target");
        var center = target.CreateLineType("Center", [8, -2, 2, -2]);
        Assert.Equal(hidden, center);
        var lineTypeCount = target.LineTypes.Count;

        var preview = PreviewLineType(target, snapshot);

        Assert.NotNull(preview);
        Assert.Equal("Hidden", preview.Name);
        Assert.Equal([2.0, -1.0], preview.DashPattern);
        // Moving the mouse must not create the line type; only the paste does.
        Assert.Equal(lineTypeCount, target.LineTypes.Count);

        var pasted = Paste(target, snapshot);
        Assert.Equal(preview.Name, pasted.Name);
        Assert.Equal(preview.DashPattern, pasted.DashPattern);
        Assert.NotSame(source, target);
    }

    [Fact]
    public void CrossDocumentPreviewUsesTheTargetsDefinitionWithTheSameName()
    {
        var (_, snapshot, _) = CreateHiddenLineSnapshot();
        var target = CadDocument.Create("Target");
        target.CreateLineType("Center", [8, -2, 2, -2]);
        var targetHidden = target.CreateLineType("HIDDEN", [3, -3]);

        var preview = PreviewLineType(target, snapshot);

        Assert.NotNull(preview);
        Assert.Equal(targetHidden, preview.Id);
        Assert.Equal(targetHidden, Paste(target, snapshot).Id);
    }

    [Fact]
    public void SameDocumentPreviewKeepsTheOriginalLineTypeEvenAfterItIsRenamed()
    {
        var (source, snapshot, hidden) = CreateHiddenLineSnapshot();
        // A rename after copying does not change which line type the paste uses.
        source.RenameLineType(hidden, "Renamed");

        var preview = PreviewLineType(source, snapshot);

        Assert.NotNull(preview);
        Assert.Equal(hidden, preview.Id);
        Assert.Equal(hidden, Paste(source, snapshot).Id);
    }

    [Fact]
    public void PreviewOfASnapshotWithoutALineTypeDefinitionIsContinuousLikeThePaste()
    {
        var (_, snapshot, _) = CreateHiddenLineSnapshot();
        var item = snapshot.Items[0];
        var legacy = snapshot with
        {
            Items =
            [
                item with
                {
                    GraphicStyle = ((CadGraphicStyleClipboardSnapshot)item.GraphicStyle!) with
                    {
                        LineType = null,
                        SourceStyleId = null
                    }
                }
            ]
        };
        var target = CadDocument.Create("Target");
        target.CreateLineType("Center", [8, -2, 2, -2]);

        Assert.Null(PreviewLineType(target, legacy));
        Assert.Equal(LineTypeId.Continuous, Paste(target, legacy).Id);
    }

    [Fact]
    public void PreviewIsEmptyWhenInactiveOrWithoutClipboard()
    {
        var (source, snapshot, _) = CreateHiddenLineSnapshot();
        var service = new CadClipboardInteractionService(new CadEditor(source));
        var items = new List<CadTransientItem>();

        service.AddPastePreview(items, snapshot, isPastePreviewActive: false, CadPointD.Origin, LayerId.Default);
        service.AddPastePreview(items, null, isPastePreviewActive: true, CadPointD.Origin, LayerId.Default);

        Assert.Empty(items);
    }

    [Fact]
    public void PreviewIsTranslatedToTheMouseAndSkipsHiddenTargetLayers()
    {
        var (source, snapshot, _) = CreateHiddenLineSnapshot();
        var service = new CadClipboardInteractionService(new CadEditor(source));
        var items = new List<CadTransientItem>();

        service.AddPastePreview(
            items,
            snapshot,
            isPastePreviewActive: true,
            snapshot.BasePoint + new CadVectorD(100, 50),
            LayerId.Default);

        var line = Assert.IsType<CadTransientLine>(Assert.Single(items));
        Assert.Equal(new CadPointD(100, 50), line.Start);
        Assert.Equal(new CadPointD(110, 50), line.End);

        var hiddenLayer = source.CreateLayer("Off", CadColor.Red, CadLineWeight.Default);
        source.GetLayer(hiddenLayer).SetVisible(false);
        items.Clear();
        service.AddPastePreview(items, snapshot, isPastePreviewActive: true, CadPointD.Origin, hiddenLayer);
        Assert.Empty(items);
    }

    [Fact]
    public void PastePreviewCarriesAGradientOfSeveralColours()
    {
        // Only one-colour gradients reached the paste preview, so a gradient-filled shape showed no fill until pasted.
        var source = CadDocument.Create("Source");
        CadGradientStop[] stops = [new(0, CadColor.Red), new(1, CadColor.Blue)];
        // The scale and centre too: the preview lays the gradient out as the pasted entity does.
        var fill = source.CreateGradientFillStyle("Gradient", CadGradientKind.Linear, stops, gradientAngle: 0.5,
            gradientScale: 0.25, gradientOrigin: new CadPointD(-4, 1), isCentered: false);
        var rectangle = source.AddRectangle(CadRectD.FromXYWH(0, 0, 20, 10), fillStyleId: fill);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [rectangle.Id]));
        var service = new CadClipboardInteractionService(new CadEditor(source));
        var items = new List<CadTransientItem>();

        service.AddPastePreview(items, snapshot, isPastePreviewActive: true, snapshot.BasePoint, LayerId.Default);

        // A rectangle previews inside a group that carries its rotation.
        var style = Assert.IsType<CadTransientRectangle>(Assert.Single(Assert.IsType<CadTransientGroup>(Assert.Single(items)).Items)).Style;
        Assert.Null(style.FillColor);
        var gradient = Assert.IsType<CadTransientGradientFill>(style.GradientFill);
        Assert.Equal(CadGradientKind.Linear, gradient.Kind);
        Assert.Equal(stops, gradient.Stops);
        Assert.Equal(0.5, gradient.GradientAngle);
        Assert.Equal(0.25, gradient.GradientScale);
        Assert.False(gradient.IsCentered);
        Assert.Equal(new CadPointD(-4, 1), gradient.GradientOrigin);
    }

    [Fact]
    public void PastePreviewKeepsTheLineTypeOfALineWithItsOwnCaps()
    {
        // The preview dropped the line type whenever the entity had its own stroke style; the renderer draws the
        // line type's dashes with the entity's caps and join.
        var source = CadDocument.Create("Source");
        var hidden = source.CreateLineType("Hidden", [2, -1]);
        var style = source.CreateGraphicStyle("Hidden style", CadColor.Blue, CadLineWeight.Default, hidden);
        var roundCaps = CadStrokeStyle.Default with
        {
            StartCap = CadStrokeCap.Round,
            EndCap = CadStrokeCap.Round,
            LineJoin = CadStrokeLineJoin.Round
        };
        new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style, strokeStyle: roundCaps).Execute(source);
        var line = Assert.Single(source.Entities.Values.OfType<CadLine>());
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [line.Id]));
        var service = new CadClipboardInteractionService(new CadEditor(source));
        var items = new List<CadTransientItem>();

        service.AddPastePreview(items, snapshot, isPastePreviewActive: true, snapshot.BasePoint, LayerId.Default);

        var preview = Assert.Single(items).Style;
        Assert.Equal(roundCaps, preview.StrokeStyle);
        Assert.Equal("Hidden", Assert.IsType<CadLineTypeDefinition>(preview.LineType).Name);
    }

    private static (CadDocument Source, CadClipboardSnapshot Snapshot, LineTypeId Hidden) CreateHiddenLineSnapshot()
    {
        var source = CadDocument.Create("Source");
        var hidden = source.CreateLineType("Hidden", [2, -1], "Hidden edges");
        var style = source.CreateGraphicStyle("Hidden style", CadColor.Blue, CadLineWeight.Default, hidden);
        var line = source.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [line.Id]));
        return (source, snapshot, hidden);
    }

    private static CadLineTypeDefinition? PreviewLineType(CadDocument target, CadClipboardSnapshot snapshot)
    {
        var service = new CadClipboardInteractionService(new CadEditor(target));
        var items = new List<CadTransientItem>();
        service.AddPastePreview(items, snapshot, isPastePreviewActive: true, snapshot.BasePoint, LayerId.Default);
        return Assert.Single(items).Style.LineType;
    }

    private static CadLineTypeDefinition Paste(CadDocument target, CadClipboardSnapshot snapshot)
    {
        var service = new CadClipboardInteractionService(new CadEditor(target));
        var created = service.CommitPaste(snapshot, snapshot.BasePoint, LayerId.Default);
        var line = Assert.IsType<CadLine>(target.Entities[Assert.Single(created)]);
        var style = Assert.IsType<CadGraphicStyle>(target.Styles[line.GraphicStyleId!.Value]);
        return target.GetLineType(style.LineTypeId);
    }
}
