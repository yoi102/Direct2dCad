using System.Text.Json;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Documents;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class Pass2RecoveryAndSaveTests
{
    [Fact]
    public async Task RecoveryStore_WithTrailingSeparatorDirectory_AndClockSkew_PreservesNewestSnapshot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"d2cad-pass2-rec-{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        try
        {
            using var store = new CadRecoveryStore(dir, trackSession: true) { RetainedVersions = 1 };
            var document = CadDocument.Create("Skew");
            document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
            var editor = new CadEditor(document);

            var first = await store.SaveAsync(editor, "");
            // Push first entry's SavedAt far into the future to simulate wall clock stepping backward before second save.
            var firstMetaPath = Path.Combine(dir, first.SnapshotName + ".recovery.json");
            var skewed = first with { SavedAt = DateTimeOffset.UtcNow.AddHours(2) };
            await File.WriteAllTextAsync(firstMetaPath, JsonSerializer.Serialize(skewed));

            editor.Execute(new Direct2dCad.Commands.AddLineCommand(new CadPointD(0, 10), new CadPointD(10, 10)));
            var newest = await store.SaveAsync(editor, "");

            var remaining = store.List();
            var kept = Assert.Single(remaining);
            Assert.Equal(newest.SnapshotName, kept.SnapshotName);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SaveSession_ConcurrentResetDuringSave_DoesNotThrowObjectDisposedException()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"d2cad-pass2-save-{Guid.NewGuid():N}.d2cad");
        try
        {
            var document = CadDocument.Create("ConcurrentReset");
            var editor = new CadEditor(document);
            using var session = new CadDocumentSaveSession(editor, new CadDocumentStorage());

            var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
            {
                for (var step = 0; step < 5; step++)
                {
                    if ((i & 1) == 0)
                    {
                        session.Reset(new CadEditor(CadDocument.Create("Reset")), "");
                    }
                    else
                    {
                        try
                        {
                            await session.SaveAsync(temp);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (CadFileConflictException)
                        {
                        }
                        catch (IOException)
                        {
                        }
                    }
                }
            }));

            await Task.WhenAll(tasks);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
