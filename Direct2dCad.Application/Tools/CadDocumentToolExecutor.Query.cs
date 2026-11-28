using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Direct2dCad.Db;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tools;

public sealed partial class CadDocumentToolExecutor
{
    private static readonly ConditionalWeakTable<Direct2dCad.Editor.CadEditor, CachedQuerySnapshot> QuerySnapshotCache = new();

    private sealed record CachedQuerySnapshot(long Version, Direct2dCad.Db.Cad.CadDocument Snapshot);

    internal async Task<string> QueryAsync(string name, JsonElement args, CancellationToken token)
    {
        var editor = session.CadEditor; var version = editor.DocumentChangeVersion;
        var selection = editor.Selection.EntityIds.ToHashSet(); var owner = editor.ActiveOwnerBlockId; var editingBlock = session.EditingBlockId;
        var options = CadEntityQueryProtocol.Parse(args, name == "list_entities", MaximumListedEntities);
        var pagingVersion = PagingVersion(version, owner, editingBlock, options.SelectedOnly ? selection : null);
        if (args.TryGetProperty("expected_document_version", out var expected) && expected.GetInt64() != pagingVersion)
            return QueryChanged("stale_document_version",
                $"The drawing, its active space or the block being edited changed after expected_document_version {expected.GetInt64()}; the current document_version is {pagingVersion}. " +
                "Pages from different versions cannot be combined: query again from offset 0 with the current document_version.", pagingVersion);
        bool Current() =>
            !session.IsDisposed
                && ReferenceEquals(editor, session.CadEditor)
                && version == editor.DocumentChangeVersion
                && owner == editor.ActiveOwnerBlockId
                && selection.SetEquals(editor.Selection.EntityIds);
        object result;
        try
        {
            var snapshot = QuerySnapshotCache.TryGetValue(editor, out var cached) && cached.Version == version
                ? cached.Snapshot
                : await new CadDocumentStorage().CreateIndependentSnapshotAsync(editor.Document,
                    new CadSnapshotCaptureOptions(Current, async ct => await Task.Delay(1, ct)), token);
            result = await Task.Run(
                () => name == "list_entities"
                    ? CadEntityQuery.CreatePage(snapshot, owner, selection, options, token)
                    : CadEntityQuery.CreateStatistics(snapshot, owner, selection, options, token),
                token);
            token.ThrowIfCancellationRequested();
            if (!Current()) throw new CadSnapshotChangedException();
            QuerySnapshotCache.AddOrUpdate(editor, new CachedQuerySnapshot(version, snapshot));
        }
        catch (CadSnapshotChangedException)
        {
            var current = session.IsDisposed ? pagingVersion : PagingVersion(session.CadEditor.DocumentChangeVersion, session.CadEditor.ActiveOwnerBlockId,
                session.EditingBlockId, options.SelectedOnly ? session.CadEditor.Selection.EntityIds : null);
            return QueryChanged("document_changed",
                $"The drawing, its active space or the selection changed while the query ran; the current document_version is {current}. Run the query again.",
                current);
        }
        var node = Direct2dCad.AI.Contracts.CadJson.SerializeToNode(result)!.AsObject(); node["document_version"] = pagingVersion;
        return Success(node);
    }

    /// <summary>
    /// The paging token returned as document_version. A page depends on the drawing, the active owner
    /// space, the block being edited and, for selected_only, the selection, so the token changes with
    /// any of them and a later page cannot silently mix spaces. It is kept to 53 bits so clients that
    /// read JSON numbers as doubles send it back unchanged.
    /// </summary>
    private static long PagingVersion(long documentVersion, BlockId owner, BlockId? editingBlock, IEnumerable<EntityId>? selection)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var text = new StringBuilder(string.Create(invariant, $"{documentVersion}|{owner.Value}|{editingBlock?.Value.ToString(invariant) ?? "-"}"));
        if (selection is not null)
            foreach (var id in selection.Select(id => id.Value).Order()) text.Append('|').Append(id.ToString(invariant));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return (long)(BinaryPrimitives.ReadUInt64LittleEndian(hash) & ((1UL << 53) - 1));
    }

    private static string QueryChanged(string code, string message, long currentVersion) =>
        Direct2dCad.AI.Contracts.CadJson.Serialize(new { success = false, code, error = message, document_version = currentVersion });
}
