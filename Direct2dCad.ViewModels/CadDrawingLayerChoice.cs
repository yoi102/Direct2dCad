using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.ViewModels;

/// <summary>
/// The layers a document view model draws on and pastes onto. Either choice falls back to the
/// highest-priority layer when its layer has been deleted.
/// </summary>
internal sealed class CadDrawingLayerChoice
{
    /// <summary>The drawing layer as chosen, which may no longer exist.</summary>
    public LayerId DrawingLayerId { get; set; } = LayerId.Default;

    /// <summary>The paste target layer as chosen, which may no longer exist.</summary>
    public LayerId PasteTargetLayerId { get; set; } = LayerId.Default;

    /// <summary>The drawing layer, falling back (and remembering the fallback) when it no longer exists.</summary>
    public LayerId ResolveDrawingLayerId(CadDocument document)
    {
        if (document.TryGetLayer(DrawingLayerId, out var layer) && layer is not null)
            return DrawingLayerId;

        DrawingLayerId = ResolveFallback(document);
        return DrawingLayerId;
    }

    /// <summary>The paste target layer, falling back (and remembering the fallback) when it no longer exists.</summary>
    public LayerId ResolvePasteTargetLayerId(CadDocument document)
    {
        PasteTargetLayerId = ResolveExisting(document, PasteTargetLayerId);
        return PasteTargetLayerId;
    }

    /// <summary><paramref name="layerId"/> when the layer exists, otherwise the fallback layer.</summary>
    public static LayerId ResolveExisting(CadDocument document, LayerId layerId) =>
        document.TryGetLayer(layerId, out var layer) && layer is not null
            ? layerId
            : ResolveFallback(document);

    /// <summary>The layer drawn first by layer priority, then by id.</summary>
    public static LayerId ResolveFallback(CadDocument document) =>
        document.Layers.Values
            .OrderBy(x => document.DocumentSettings.LayerDrawingPriority.GetPriority(x.Id))
            .ThenBy(x => x.Id.Value)
            .FirstOrDefault()?.Id
        ?? throw new InvalidOperationException("Document must contain at least one layer.");

    /// <summary>Why new entities cannot go on the layer, or null when they can.</summary>
    public static string? DescribeRejection(CadDocument document, LayerId layerId)
    {
        if (CadEntityAccessPolicy.CanAddToLayer(document, layerId))
            return null;

        var layer = document.GetLayer(layerId);
        var resourceKey = layer.IsFrozen
            ? "LayerFrozenMessageFormat"
            : "LayerLockedMessageFormat";
        var fallback = layer.IsFrozen
            ? "Layer \"{0}\" is frozen."
            : "Layer \"{0}\" is locked.";
        var format = Strings.ResourceManager.GetString(resourceKey) ?? fallback;
        return string.Format(format, layer.Name);
    }
}
