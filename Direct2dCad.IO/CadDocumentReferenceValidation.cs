using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.IO.FileFormat.Sections;

namespace Direct2dCad.IO;

internal static class CadDocumentReferenceValidation
{
    internal static void ValidateExternalContent(CadBlockReferencesSection references,CadImagesSection images,CadDocumentLoadLimits limits,CancellationToken token)
    {
        var graph=references.BlockReferences.Where(r=>!r.Entity.IsErased).GroupBy(r=>r.Entity.OwnerBlockId).ToDictionary(g=>g.Key,g=>g.Select(r=>r.DefinitionBlockId).Distinct().ToArray());
        var depths=new Dictionary<long,int>();var visiting=new HashSet<long>();
        int Visit(long id,int depth)
        {
            token.ThrowIfCancellationRequested();
            if(depth>limits.MaximumBlockDepth) throw new InvalidDataException("The drawing exceeds the block nesting budget.");
            if(!visiting.Add(id)) throw new InvalidDataException("The drawing contains a circular block reference.");
            if(depths.TryGetValue(id,out var saved))
            {
                visiting.Remove(id);
                if(depth+saved>limits.MaximumBlockDepth) throw new InvalidDataException("The drawing exceeds the block nesting budget.");
                return saved;
            }
            var maximum=0;
            if(graph.TryGetValue(id,out var children)) foreach(var child in children) maximum=Math.Max(maximum,1+Visit(child,depth+1));
            visiting.Remove(id);depths[id]=maximum;
            if(maximum>limits.MaximumBlockDepth) throw new InvalidDataException("The drawing exceeds the block nesting budget.");
            return maximum;
        }
        foreach(var id in graph.Keys) Visit(id,0);
        foreach(var image in images.Images)
        {
            token.ThrowIfCancellationRequested();
            if(image.PixelWidth<=0 || image.PixelHeight<=0 || (long)image.PixelWidth*image.PixelHeight>limits.MaximumImagePixels || image.Stride<(long)image.PixelWidth*4 ||
                (long)image.Stride*image.PixelHeight>image.Pixels.Length) throw new InvalidDataException("Embedded image dimensions or pixel content exceed the budget or are incomplete.");
        }
    }
    internal static void ValidateKnownReferences(CadDocument document,CancellationToken token)
    {
        void Require(Direct2dCad.Db.StyleId? id)
        { if(id is { } value && !document.TryGetStyle(value,out _)) throw new InvalidDataException("The drawing contains an unresolved style reference."); }
        foreach(var layer in document.Layers.Values) {token.ThrowIfCancellationRequested();Require(layer.DefaultGraphicStyleId);}
        foreach(var entity in document.Entities.Values)
        {
            token.ThrowIfCancellationRequested();
            foreach(var id in StyleIds(entity)) Require(id);
        }
    }

    /// <summary>
    /// True when the entity's layer, owner block, block definition and styles all exist, so a
    /// saved copy of it loads again. Undo can leave erased entities that point at a layer,
    /// style or block it removed; redo puts those back first, but a saved file cannot.
    /// </summary>
    internal static bool HasResolvableReferences(CadDocument document, CadEntity entity) =>
        document.TryGetLayer(entity.LayerId, out _) &&
        document.TryGetBlock(entity.OwnerBlockId, out _) &&
        (entity is not CadBlockReference reference || document.TryGetBlock(reference.DefinitionBlockId, out _)) &&
        StyleIds(entity).All(id => id is not { } value || document.TryGetStyle(value, out _));

    /// <summary>
    /// True when the entity's owner block is written to the file. System blocks are not
    /// stored themselves: model space and the default paper space always exist, and a
    /// layout's paper space comes back with its layout. A deleted layout keeps its paper
    /// space in memory only so undo can restore it; entities in it would make the file
    /// fail to load, so they are not saved.
    /// </summary>
    internal static bool IsOwnerSaved(CadDocument document, CadEntity entity)
    {
        if (!document.TryGetBlock(entity.OwnerBlockId, out var owner) || owner is null)
            return false;
        return !owner.IsSystem ||
               owner.Id == Direct2dCad.Db.BlockId.ModelSpace ||
               owner.Id == Direct2dCad.Db.BlockId.PaperSpace ||
               document.Layouts.Values.Any(layout => layout.PaperSpaceBlockId == owner.Id);
    }

    private static IEnumerable<Direct2dCad.Db.StyleId?> StyleIds(CadEntity entity) => entity switch
    {
        CadLine e => [e.GraphicStyleId],
        CadCircle e => [e.GraphicStyleId, e.FillStyleId],
        CadEllipse e => [e.GraphicStyleId, e.FillStyleId],
        CadEllipseArc e => [e.GraphicStyleId],
        CadArc e => [e.GraphicStyleId],
        CadRectangle e => [e.GraphicStyleId, e.FillStyleId],
        CadPolyline e => [e.GraphicStyleId, e.FillStyleId],
        CadSpline e => [e.GraphicStyleId, e.FillStyleId],
        CadRegion e => [e.GraphicStyleId, e.FillStyleId],
        CadCompositePath e => [e.GraphicStyleId, e.FillStyleId],
        CadText e => [e.GraphicStyleId, e.TextStyleId],
        CadShapeText e => [e.GraphicStyleId],
        CadBlockReference e => [e.GraphicStyleId],
        _ => []
    };
}
