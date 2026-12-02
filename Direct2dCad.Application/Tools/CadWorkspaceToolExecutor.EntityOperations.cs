using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Application.Tools;

/// <summary>Explode, Purge and Match Properties: the editing commands the UI and command line offer.</summary>
public sealed partial class CadWorkspaceToolExecutor
{
    private static void AddEntityOperationToolDefinitions(List<AiToolDefinition> tools)
    {
        tools.Add(Tool("explode_entities", CadWorkspaceToolPrompts.ToolDescriptions.ExplodeEntities,
            ObjectSchema(new Dictionary<string, object>
            {
                ["document_id"] = DocumentIdSchema(),
                ["entity_ids"] = EntityIdsSchema()
            }, ["entity_ids"])));
        tools.Add(Tool("purge_unused", CadWorkspaceToolPrompts.ToolDescriptions.PurgeUnused,
            ObjectSchema(new Dictionary<string, object>
            {
                ["document_id"] = DocumentIdSchema(),
                ["confirm"] = new { type = "boolean", @const = true }
            }, ["confirm"])));
        tools.Add(Tool("match_properties", CadWorkspaceToolPrompts.ToolDescriptions.MatchProperties,
            ObjectSchema(new Dictionary<string, object>
            {
                ["document_id"] = DocumentIdSchema(),
                ["source_entity_id"] = new { type = "integer", minimum = 1, description = "Entity whose properties are copied; it may be locked" },
                ["target_entity_ids"] = EntityIdsSchema()
            }, ["source_entity_id", "target_entity_ids"])));
    }

    private static object ExplodeEntities(CadDocumentToolExecutor executor, JsonElement arguments)
    {
        var ids = executor.ResolveEntityIdsForTool(arguments, allowSelectionFallback: false);
        // Like the command, entities that cannot explode are left alone; only a call where none can is an error.
        var explodable = ids.Where(id => ExplodeEntitiesCommand.CanExplode(executor.GetEntityForTool(id))).ToArray();
        if (explodable.Length == 0)
            throw new ArgumentException("None of entity_ids can be exploded. Only BlockReference, Polyline, Rectangle, " +
                "CompositePath and Region entities explode.");
        var command = new ExplodeEntitiesCommand(explodable);
        executor.ExecuteCommand(command);
        executor.Session.SelectEntities(command.CreatedEntityIds);
        return new
        {
            exploded_entity_ids = command.ExplodedEntityIds.Select(id => id.Value).ToArray(),
            created_entity_ids = command.CreatedEntityIds.Select(id => id.Value).ToArray(),
            skipped_entity_ids = ids.Except(explodable).Select(id => id.Value).ToArray()
        };
    }

    /// <summary>
    /// Runs the editor's own purge with the protection the host's Purge command uses. The purge is one command of its
    /// own rather than part of a tool batch; CadEditor.PurgeUnused runs nothing when there is nothing to purge, so an
    /// empty purge adds no undo step.
    /// </summary>
    private string PurgeUnused(JsonElement arguments)
    {
        if (!OptionalBool(arguments, "confirm", false))
            throw new ArgumentException("purge_unused requires confirm=true.");
        var document = ResolveDocument(arguments);
        var session = document.Session;
        ObjectDisposedException.ThrowIf(session.IsDisposed, session);
        var editor = session.CadEditor;
        if (editor.Document.IsReadOnly)
            throw new InvalidOperationException("The document is read-only, so nothing can be purged.");
        // Read on every execute and redo, like the Purge command, so a redo keeps what has become protected since.
        var command = editor.PurgeUnused(() =>
        {
            var protection = session.PurgeProtection;
            return new PurgeProtection(protection.BlockId, protection.LayerId, protection.StyleIds);
        });
        if (command.TotalPurgedCount > 0)
            session.RequestRender();
        return Success(new
        {
            document_id = document.DocumentId,
            result = new
            {
                changed = command.TotalPurgedCount > 0,
                purged_count = command.TotalPurgedCount,
                purged = new
                {
                    blocks = command.PurgedBlockCount,
                    layers = command.PurgedLayerCount,
                    styles = command.PurgedStyleCount,
                    hatch_patterns = command.PurgedHatchPatternCount,
                    line_types = command.PurgedLineTypeCount
                }
            }
        });
    }

    private string MatchProperties(JsonElement arguments)
    {
        var document = ResolveDocument(arguments);
        var executor = CreateDocumentExecutor(document);
        try
        {
            return executor.ExecuteAtomically(() =>
            {
                var cad = executor.Session.CadEditor.Document;
                var source = executor.GetEntityForTool(RequiredPositiveId(arguments, "source_entity_id"));
                // The command leaves the source out of its targets, so the source may also be listed.
                var targets = executor.ResolveEntityIdsForTool(arguments, "target_entity_ids").Where(id => id != source.Id).ToArray();
                if (targets.Length == 0)
                    throw new ArgumentException("target_entity_ids must name at least one entity other than source_entity_id.");
                var before = targets.Select(id => MatchedProperties.Of(cad.GetEntity(id))).ToArray();
                executor.ExecuteCommand(new MatchPropertiesCommand(source.Id, targets));
                var changed = targets.Where((id, index) => MatchedProperties.Of(cad.GetEntity(id)) != before[index]).ToArray();
                var result = new
                {
                    document_id = document.DocumentId,
                    result = new
                    {
                        source_entity_id = source.Id.Value,
                        target_entity_ids = targets.Select(id => id.Value).ToArray(),
                        changed = changed.Length > 0,
                        changed_entity_ids = changed.Select(id => id.Value).ToArray()
                    }
                };
                // Targets that already match get no undo step: the batch is rolled back and the call reports changed=false.
                if (changed.Length == 0)
                    throw new UnchangedResult(Success(result));
                executor.Session.SelectEntities(targets);
                return Success(result);
            });
        }
        catch (UnchangedResult unchanged)
        {
            return unchanged.Result;
        }
    }

    private static EntityId RequiredPositiveId(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || !value.TryGetInt64(out var id) || id <= 0)
            throw new ArgumentException($"{name} must be a positive integer.");
        return new EntityId(id);
    }

    /// <summary>Carries a successful no-change result out of its batch so the batch rolls back.</summary>
    private sealed class UnchangedResult(string result) : Exception("The tool changed nothing.")
    {
        public string Result { get; } = result;
    }

    /// <summary>The properties MatchPropertiesCommand assigns to a target.</summary>
    private readonly record struct MatchedProperties(
        LayerId LayerId,
        CadColorSource ColorSource,
        StyleId? GraphicStyleId,
        CadLineWeight? LineWeight,
        bool UseLayerLineWeight,
        CadStrokeStyle StrokeStyle,
        StyleId? FillStyleId,
        StyleId? TextStyleId,
        double? Opacity)
    {
        public static MatchedProperties Of(CadEntity entity) => new(
            entity.LayerId,
            entity.ColorSource,
            entity.GetGraphicStyleId(),
            entity.LineWeight,
            entity.UseLayerLineWeight,
            entity.StrokeStyle,
            entity.GetFillStyleId(),
            entity is CadText text ? text.TextStyleId : null,
            entity switch { CadImage image => image.Opacity, CadOleObject ole => ole.Opacity, _ => null });
    }
}
