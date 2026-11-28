using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    internal void RenderOverlays(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.Overlays);
    }

    private void DrawTransients(
        ID2D1DeviceContext deviceContext,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options)
    {
        if (scene is null || scene.IsEmpty)
            _oleRenderer.ClearTransient();
        else
            _oleRenderer.ReconcileTransient(scene);

        _transientSceneRenderer.Draw(
            deviceContext,
            document,
            viewport,
            scene,
            options,
            ole => _oleRenderer.DrawTransient(deviceContext, ole, viewport, options),
            reference => _entityReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference,
                options),
            reference => _blockReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference.DefinitionBlockId,
                reference.Position,
                 reference.RotationRadians,
                 reference.ScaleX,
                 reference.ScaleY,
                 reference.LayerId,
                 reference.ColorSource,
                reference.GraphicStyleId,
                options),
            group => IsInlineMoveGroup(group, options.HiddenEntityIds));
    }

    private static bool IsInlineMoveGroup(
        CadTransientGroup group,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        if (hiddenEntityIds.Count == 0 || group.Items.Count == 0)
            return false;

        var hasReference = false;
        foreach (var child in group.Items)
        {
            var sourceEntityId = child switch
            {
                CadTransientEntityReference reference => reference.EntityId,
                CadTransientBlockReference reference => reference.SourceEntityId,
                _ => null
            };
            if (sourceEntityId is not { } entityId)
                return false;

            hasReference = true;
            if (!hiddenEntityIds.Contains(entityId))
                return false;
        }

        return hasReference;
    }

    private bool PrepareTransientCache(
        ID2D1DeviceContext deviceContext,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options,
        bool buildStep)
    {
        if (options.HiddenEntityIds.Count > 0)
            return false;

        return _transientSceneRenderer.PrepareCache(
            deviceContext,
            document,
            viewport,
            scene,
            options,
            (reference, buildOptions) => _entityReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference,
                buildOptions),
            (reference, buildOptions) => _blockReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference.DefinitionBlockId,
                reference.Position,
                reference.RotationRadians,
                reference.ScaleX,
                reference.ScaleY,
                reference.LayerId,
                reference.ColorSource,
                reference.GraphicStyleId,
                buildOptions),
            buildStep);
    }

    private static System.Numerics.Matrix3x2 CreateViewportTransform(CadViewport viewport)
    {
        return System.Numerics.Matrix3x2.CreateScale((float)viewport.Zoom, (float)-viewport.Zoom) *
               System.Numerics.Matrix3x2.CreateTranslation(
                   (float)viewport.Offset.X,
                   (float)viewport.Offset.Y);
    }
}
