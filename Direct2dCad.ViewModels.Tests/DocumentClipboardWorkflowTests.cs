using Direct2dCad.CommandLine;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Tests;

public sealed class DocumentClipboardWorkflowTests
{
    [Fact]
    public void CopyThenPasteAtAPointAddsASelectedUndoableCopy()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var source = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([source.Id]);

        var snapshot = vm.CopySelection();
        Assert.NotNull(snapshot);
        Assert.Equal(new CadPointD(10, 0), snapshot.BasePoint);
        Assert.True(vm.BeginPastePreview().Handled);
        Assert.True(vm.IsPastePreviewActive);
        Assert.Same(snapshot, vm.ActivePasteSnapshot);

        Assert.True(Submit(vm, new CadPointD(110, 50)));

        Assert.False(vm.IsPastePreviewActive);
        var pasted = Assert.IsType<CadLine>(vm.CadEditor.Document.GetEntity(Assert.Single(vm.CadEditor.Selection.EntityIds)));
        Assert.NotEqual(source.Id, pasted.Id);
        Assert.Equal(new CadPointD(100, 50), pasted.Start);
        Assert.Equal(new CadPointD(120, 50), pasted.End);

        vm.Undo();
        Assert.True(pasted.IsErased);
        Assert.False(source.IsErased);
    }

    [Fact]
    public void EscapeCancelsThePreviewWithoutChangingTheDocumentAndKeepsTheClipboard()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var source = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([source.Id]);
        var snapshot = vm.CopySelection();
        Assert.True(vm.BeginPastePreview().Handled);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        vm.Escape();

        Assert.False(vm.IsPastePreviewActive);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        // The copied content survives, so pasting again needs no new copy.
        vm.ClearSelection();
        Assert.True(vm.BeginPastePreview().Handled);
        Assert.Same(snapshot, vm.ActivePasteSnapshot);
    }

    [Fact]
    public void PasteWithNothingCopiedOrSelectedIsNotStarted()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);

        Assert.False(vm.BeginPastePreview().Handled);
        Assert.False(vm.BeginClipboardPastePreview().Handled);
        Assert.Null(vm.CopySelection());
        Assert.False(vm.IsPastePreviewActive);
    }

    [Fact]
    public void CutCopiesThenDeletesAndPasteBringsTheEntitiesBack()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = Prepare(context);
        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        var circle = vm.CadEditor.Document.AddCircle(new CadPointD(40, 0), 5);
        vm.SelectEntities([line.Id, circle.Id]);
        context.Publish();
        Assert.True(tab.CutSelectedEntitiesCommand.CanExecute(null));

        tab.CutSelectedEntitiesCommand.Execute(null);

        Assert.True(line.IsErased);
        Assert.True(circle.IsErased);
        tab.PasteEntitiesCommand.Execute(null);
        Assert.True(vm.IsPastePreviewActive);
        Assert.True(Submit(vm, new CadPointD(20, 0)));
        var pasted = vm.CadEditor.Document.Entities.Values.Where(entity => !entity.IsErased).ToArray();
        Assert.Equal(2, pasted.Length);
        Assert.Contains(pasted, entity => entity is CadLine);
        Assert.Contains(pasted, entity => entity is CadCircle);

        vm.Undo();
        vm.Undo();
        Assert.False(line.IsErased);
        Assert.False(circle.IsErased);
    }

    [Fact]
    public void CopiedEntitiesPasteIntoAnotherDocumentOnItsTargetLayer()
    {
        var store = new CadClipboardStore();
        using var sourceContext = new CadToolboxTestContext(store);
        using var targetContext = new CadToolboxTestContext(store);
        var source = Prepare(sourceContext);
        var target = Prepare(targetContext);
        var sourceLayer = source.CadEditor.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var line = source.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0), sourceLayer);
        source.SelectEntities([line.Id]);
        Assert.NotNull(source.CopySelection());
        var targetLayer = target.CadEditor.Document.CreateLayer("Paste here", CadColor.Blue, CadLineWeight.Default);
        target.DrawingLayerId = targetLayer;

        Assert.True(target.BeginPastePreview().Handled);
        Assert.Equal(targetLayer, target.PasteTargetLayerId);
        Assert.True(Submit(target, new CadPointD(10, 10)));

        var pasted = Assert.IsType<CadLine>(Assert.Single(target.CadEditor.Document.Entities.Values));
        Assert.Equal(targetLayer, pasted.LayerId);
        Assert.Equal(new CadPointD(0, 10), pasted.Start);
        Assert.Single(source.CadEditor.Document.Entities.Values);
        Assert.False(source.IsPastePreviewActive);
    }

    [Fact]
    public void PastingOntoALockedLayerWarnsAndKeepsThePreview()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([line.Id]);
        vm.CopySelection();
        Assert.True(vm.BeginPastePreview().Handled);
        vm.CadEditor.Document.GetLayer(vm.PasteTargetLayerId).SetLocked(true);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        Assert.False(Submit(vm, new CadPointD(50, 50)));

        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.True(vm.IsPastePreviewActive);
        var warning = context.Platform.SnackbarMessages[^1];
        Assert.Equal(CadMessageLevel.Warning, warning.Level);
    }

    [Fact]
    public void PasteWhileEditingABlockAddsTheCopyToThatBlock()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        var loose = document.AddLine(new CadPointD(100, 0), new CadPointD(120, 0));
        vm.SelectEntities([loose.Id]);
        vm.CopySelection();

        vm.EditBlockDefinition(reference.DefinitionBlockId);
        Assert.True(vm.IsEditingBlock);
        Assert.True(vm.BeginPastePreview().Handled);
        Assert.True(Submit(vm, new CadPointD(0, 0)));

        var pastedId = Assert.Single(vm.CadEditor.Selection.EntityIds);
        Assert.Equal(reference.DefinitionBlockId, document.GetEntity(pastedId).OwnerBlockId);
        Assert.Equal(2, document.GetBlock(reference.DefinitionBlockId).EntityIds.Count);
    }

    [Fact]
    public void PastingABlockIntoItselfIsRefusedWithoutChangingTheDocument()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        vm.SelectEntities([reference.Id]);
        vm.CopySelection();
        vm.EditBlockDefinition(reference.DefinitionBlockId);
        Assert.True(vm.BeginPastePreview().Handled);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        var placed = Submit(vm, new CadPointD(0, 0));

        Assert.False(placed);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.Single(document.GetBlock(reference.DefinitionBlockId).EntityIds);
        Assert.Contains(context.Platform.SnackbarMessages, message => message.Level == CadMessageLevel.Error);
    }

    [Fact]
    public void ClipboardImagePastesAsAnImageOnTheDrawingLayer()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardImage = new CadImageImportData(2, 1, 8, new byte[8], "image/png", "clip.png");

        Assert.True(vm.BeginClipboardPastePreview().Handled);
        Assert.True(Submit(vm, new CadPointD(5, 5)));

        var image = Assert.IsType<CadImage>(Assert.Single(vm.CadEditor.Document.Entities.Values));
        Assert.Equal("clip.png", image.SourceName);
        Assert.Equal(vm.DrawingLayerId, image.LayerId);
        // The pasted frame keeps the picture's 2:1 shape.
        Assert.Equal(2, image.FrameBounds.Width / image.FrameBounds.Height, 6);
        Assert.True(image.FrameBounds.Center.NearEquals(new CadPointD(5, 5), 1e-6));
    }

    [Fact]
    public void ASmallClipboardImageInATinyViewKeepsItsShape()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        // A view only a few millimetres across asks for an image smaller than the 1 mm minimum.
        vm.SetViewportSize(2, 2);
        context.Platform.ClipboardImage = new CadImageImportData(200, 100, 800, new byte[80000], "image/png", "clip.png");

        Assert.True(vm.BeginClipboardPastePreview().Handled);
        Assert.True(Submit(vm, CadPointD.Origin));

        var image = Assert.IsType<CadImage>(Assert.Single(vm.CadEditor.Document.Entities.Values));
        Assert.Equal(2, image.FrameBounds.Width / image.FrameBounds.Height, 6);
        Assert.True(image.FrameBounds.Height >= 1);
    }

    [Fact]
    public void ClipboardOleObjectTakesPriorityOverAnImage()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardOle = new CadOleImportData([1, 2, 3], "application/x-ole", "Sheet", 2.0);
        context.Platform.ClipboardImage = new CadImageImportData(1, 1, 4, new byte[4], "image/png", "clip.png");

        Assert.True(vm.BeginClipboardPastePreview().Handled);
        Assert.True(Submit(vm, CadPointD.Origin));

        var ole = Assert.IsType<CadOleObject>(Assert.Single(vm.CadEditor.Document.Entities.Values));
        Assert.Equal("Sheet", ole.SourceName);
        Assert.Equal(2, ole.Bounds.Width / ole.Bounds.Height, 6);
    }

    [Fact]
    public void ClipboardTextStartsTheTextToolWithThatText()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardText = "Hello";

        Assert.True(vm.BeginClipboardPastePreview().Handled);

        Assert.Equal(CadCanvasToolMode.Text, vm.CadCanvasToolMode);
        Assert.Equal("Hello", vm.DrawingDefaults.Text);
        Assert.False(vm.IsPastePreviewActive);
    }

    [Fact]
    public void AClipboardThatCannotBeReadFallsBackToTheCopiedSelection()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardFailure = new InvalidOperationException("clipboard busy");
        Assert.False(vm.BeginClipboardPastePreview().Handled);

        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([line.Id]);
        Assert.True(vm.BeginClipboardPastePreview().Handled);
        Assert.IsType<CadLineClipboardSnapshot>(Assert.Single(vm.ActivePasteSnapshot!.Items).Entity);
    }

    [Fact]
    public void AUserCopyWinsOverSystemClipboardContent()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([line.Id]);
        var copied = vm.CopySelection();
        context.Platform.ClipboardText = "ignored";

        Assert.True(vm.BeginClipboardPastePreview().Handled);

        Assert.Same(copied, vm.ActivePasteSnapshot);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
    }

    [Fact]
    public void CommandLineCopyAndPasteReportWhatWasCopied()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        ICadCommandLineContext commandLine = vm;
        Assert.Null(commandLine.CopySelection());

        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(20, 0));
        vm.SelectEntities([line.Id]);
        Assert.NotNull(commandLine.CopySelection());
        Assert.NotNull(commandLine.BeginPaste());
        Assert.True(vm.IsPastePreviewActive);
    }

    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    {
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        vm.IsObjectSnapEnabled = false;
        vm.IsGridSnapEnabled = false;
        return vm;
    }

    private static bool Submit(CadDocumentViewModel vm, CadPointD point) =>
        ((ICadCommandLineContext)vm).SubmitDrawingPoint(new(point.X, point.Y));
}
