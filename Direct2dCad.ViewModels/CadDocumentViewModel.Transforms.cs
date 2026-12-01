using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private readonly List<EntityId> _transformTargets = [];
    private bool _transformReady;
    private CadPointD? _transformBasePoint;
    private double _transformScaleReference = 10;

    [ObservableProperty] public partial bool MirrorKeepSource { get; set; } = true;

    public bool IsTransformTool => IsTransformMode(CadCanvasToolMode);
    public bool HasMirrorParameters => CadCanvasToolMode == CadCanvasToolMode.Mirror;
    public bool HasEditHudSurface => IsCurveEditTool || IsTransformTool || IsMeasureTool || IsMatchPropertiesTool;
    public bool HasEditSelection => IsCurveEditTool || IsTransformTool;

    public static bool IsTransformMode(CadCanvasToolMode mode) =>
        mode is CadCanvasToolMode.Move
            or CadCanvasToolMode.Copy
            or CadCanvasToolMode.Rotate
            or CadCanvasToolMode.Scale
            or CadCanvasToolMode.Mirror;

    private int TransformDynamicPhase =>
        (_transformReady ? 1 : 0) + (_transformBasePoint is not null ? 2 : 0);

    private bool CanAdvanceTransform => IsTransformTool && CanEditDocument &&
        (!_transformReady ? _transformTargets.Count > 0 : CadCanvasToolMode == CadCanvasToolMode.Copy && _transformBasePoint is not null);

    private string TransformInstruction => CadUiText.Get(TransformPromptKey);
    private string TransformPrompt => CadUiText.Get(CadCanvasToolMode.ToString()) + ": " + TransformInstruction;

    private string TransformPromptKey
    {
        get
        {
            if (!_transformReady)
                return "TransformSelectObjects";
            if (_transformBasePoint is null)
                return CadCanvasToolMode == CadCanvasToolMode.Mirror ? "TransformMirrorFirst" : "TransformBasePoint";
            return CadCanvasToolMode switch
            {
                CadCanvasToolMode.Move => "TransformMoveDestination",
                CadCanvasToolMode.Copy => "TransformCopyDestination",
                CadCanvasToolMode.Rotate => "TransformRotateAngle",
                CadCanvasToolMode.Scale => "TransformScaleFactor",
                CadCanvasToolMode.Mirror => "TransformMirrorSecond",
                _ => "TransformBasePoint"
            };
        }
    }

    partial void OnMirrorKeepSourceChanged(bool value)
    {
        NotifyEditUx();
        RequestOverlayRender();
    }

    private void BeginTransformInteraction(CadCanvasToolMode mode)
    {
        ClearTransformInteraction();
        if (!IsTransformMode(mode))
            return;

        var document = CadEditor.Document;
        foreach (var id in CadEditor.Selection.EntityIds)
        {
            if (document.TryGetEntity(id, out var entity) &&
                entity is { IsErased: false } &&
                CanTransformEntity(mode, entity))
            {
                _transformTargets.Add(id);
            }
        }

        _transformReady = _transformTargets.Count > 0;
    }

    private void ClearTransformInteraction()
    {
        _transformTargets.Clear();
        _transformReady = false;
        _transformBasePoint = null;
        _transformScaleReference = 10;
    }

    private bool CanTransformEntity(CadCanvasToolMode mode, Db.Data.Entities.CadEntity entity)
    {
        if (mode == CadCanvasToolMode.Copy)
            return CadEntityAccessPolicy.CanAddToLayer(CadEditor.Document, entity.LayerId);
        return CadEntityAccessPolicy.IsEditable(CadEditor.Document, entity);
    }

    private bool PruneTransformTargets()
    {
        if (!IsTransformTool)
            return false;
        var document = CadEditor.Document;
        var removed = false;
        for (var i = _transformTargets.Count - 1; i >= 0; i--)
        {
            if (!document.TryGetEntity(_transformTargets[i], out var entity) ||
                entity is null || entity.IsErased ||
                !CanTransformEntity(CadCanvasToolMode, entity))
            {
                _transformTargets.RemoveAt(i);
                removed = true;
            }
        }
        if (!removed)
            return false;
        if (_transformTargets.Count == 0)
        {
            _transformReady = false;
            _transformBasePoint = null;
        }
        CadEditor.Selection.Replace(_transformTargets);
        return true;
    }

    private bool HandleTransformPoint(CadPointD world, bool explicitInput)
    {
        if (!IsTransformTool)
            return false;

        try
        {
            if (!_transformReady)
            {
                if (PickTransformEntity(world) is not { } id)
                {
                    StepInputError = CadUiText.Get("TransformSelectObjects");
                    NotifyDrawingUx();
                    return false;
                }
                var existingIndex = _transformTargets.IndexOf(id);
                if (existingIndex >= 0)
                    _transformTargets.RemoveAt(existingIndex);
                else
                    _transformTargets.Add(id);
                CadEditor.Selection.Replace(_transformTargets);
                StepInputError = "";
                NotifyDrawingUx();
                RequestOverlayRender(updateHandleScene: true);
                return true;
            }

            var snapped = explicitInput ? world : SnapWorld(world);
            if (_transformBasePoint is null)
            {
                _transformBasePoint = snapped;
                _transformScaleReference = ComputeTransformScaleReference(snapped);
                StepInputError = "";
                ClearDynamicInputLocks();
                NotifyDrawingUx();
                RequestOverlayRender(updateHandleScene: true);
                return true;
            }

            var pivot = _transformBasePoint.Value;
            switch (CadCanvasToolMode)
            {
                case CadCanvasToolMode.Move:
                    return CommitMoveTransform(snapped - pivot);
                case CadCanvasToolMode.Copy:
                    return CommitCopyTransform(snapped - pivot);
                case CadCanvasToolMode.Rotate:
                    var rotDelta = snapped - pivot;
                    var radians = rotDelta.Length > CadGeometryTolerance.Absolute ? Math.Atan2(rotDelta.Y, rotDelta.X) : 0;
                    return CommitRotateTransform(pivot, radians);
                case CadCanvasToolMode.Scale:
                    var factor = ResolveScaleFactorFromPoint(pivot, snapped);
                    return CommitScaleTransform(pivot, factor);
                case CadCanvasToolMode.Mirror:
                    var mirrorDelta = snapped - pivot;
                    if (mirrorDelta.Length <= CadGeometryTolerance.Absolute)
                    {
                        StepInputError = CadUiText.Get("EditAxisDegenerate");
                        NotifyDrawingUx();
                        return false;
                    }
                    return CommitMirrorTransform(pivot, Math.Atan2(mirrorDelta.Y, mirrorDelta.X));
                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            ReportEditError(ex);
            return false;
        }
    }

    private bool CommitMoveTransform(CadVectorD delta)
    {
        if (_transformTargets.Count == 0)
            return false;
        var targets = _transformTargets.ToArray();
        CadEditor.DocumentCommands.Execute(new MoveEntitiesCommand(targets, delta));
        SetToolMode(CadCanvasToolMode.Select);
        CadEditor.Selection.Replace(targets);
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private bool CommitCopyTransform(CadVectorD delta)
    {
        if (_transformTargets.Count == 0)
            return false;
        var command = new DuplicateEntitiesCommand(_transformTargets, delta, CadEditor.ActiveOwnerBlockId);
        CadEditor.DocumentCommands.Execute(command);
        StepInputError = "";
        ClearDynamicInputLocks();
        NotifyDrawingUx();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private bool CommitRotateTransform(CadPointD pivot, double angleRadians)
    {
        if (_transformTargets.Count == 0)
            return false;
        var targets = _transformTargets.ToArray();
        CadEditor.DocumentCommands.Execute(new RotateEntitiesCommand(targets, pivot, angleRadians));
        SetToolMode(CadCanvasToolMode.Select);
        CadEditor.Selection.Replace(targets);
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private bool CommitScaleTransform(CadPointD pivot, double factor)
    {
        if (_transformTargets.Count == 0)
            return false;
        if (!double.IsFinite(factor) || factor <= CadGeometryTolerance.Absolute)
        {
            StepInputError = CadUiText.Get("EditInvalidParameters");
            NotifyDrawingUx();
            return false;
        }
        var targets = _transformTargets.ToArray();
        CadEditor.DocumentCommands.Execute(new ScaleEntitiesCommand(targets, pivot, factor));
        SetToolMode(CadCanvasToolMode.Select);
        CadEditor.Selection.Replace(targets);
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private bool CommitMirrorTransform(CadPointD axisPoint, double axisAngleRadians)
    {
        if (_transformTargets.Count == 0)
            return false;
        var targets = _transformTargets.ToArray();
        var command = new MirrorEntitiesCommand(
            targets,
            axisPoint,
            axisAngleRadians,
            keepSource: MirrorKeepSource,
            ownerBlockId: CadEditor.ActiveOwnerBlockId);
        CadEditor.DocumentCommands.Execute(command);
        var selectedAfter = MirrorKeepSource && command.CreatedEntityIds.Count > 0
            ? command.CreatedEntityIds
            : targets;
        SetToolMode(CadCanvasToolMode.Select);
        CadEditor.Selection.Replace(selectedAfter);
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private bool TrySubmitTransformScalar(double value)
    {
        if (!IsTransformTool || !_transformReady || _transformBasePoint is not { } pivot || !double.IsFinite(value))
            return false;

        try
        {
            switch (CadCanvasToolMode)
            {
                case CadCanvasToolMode.Rotate:
                    return CommitRotateTransform(pivot, value * Math.PI / 180.0);
                case CadCanvasToolMode.Scale:
                    if (value <= 0)
                    {
                        StepInputError = CadUiText.Get("EditInvalidParameters");
                        return false;
                    }
                    return CommitScaleTransform(pivot, value);
                case CadCanvasToolMode.Move:
                case CadCanvasToolMode.Copy:
                    if (value <= 0)
                        return false;
                    var direction = ResolveTransformDirection(pivot);
                    var delta = direction * Millimetres(value);
                    return CadCanvasToolMode == CadCanvasToolMode.Move
                        ? CommitMoveTransform(delta)
                        : CommitCopyTransform(delta);
                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            ReportEditError(ex);
            return false;
        }
    }

    private CadVectorD ResolveTransformDirection(CadPointD pivot)
    {
        if (DynamicInputFields.FirstOrDefault(f => f.Key == "Angle" && f.IsLocked) is { } angleField &&
            double.TryParse(angleField.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) &&
            double.IsFinite(degrees))
        {
            var radians = degrees * Math.PI / 180.0;
            return new CadVectorD(Math.Cos(radians), Math.Sin(radians));
        }

        var delta = _dynamicInputPointer - pivot;
        return delta.Length > CadGeometryTolerance.Absolute ? delta.Normalize() : CadVectorD.UnitX;
    }

    private bool CompleteTransformInteraction()
    {
        if (!IsTransformTool)
            return false;

        StepInputError = "";
        if (!_transformReady)
        {
            if (_transformTargets.Count == 0)
            {
                StepInputError = CadUiText.Get("TransformSelectObjects");
                NotifyDrawingUx();
                return true;
            }
            _transformReady = true;
            NotifyDrawingUx();
            RequestOverlayRender(updateHandleScene: true);
            return true;
        }

        if (CadCanvasToolMode == CadCanvasToolMode.Copy && _transformBasePoint is not null)
        {
            SetToolMode(CadCanvasToolMode.Select);
            return true;
        }

        StepInputError = TransformInstruction;
        NotifyDrawingUx();
        return true;
    }

    private bool TryUndoTransformStep()
    {
        if (!IsTransformTool || _transformBasePoint is null)
            return false;

        _transformBasePoint = null;
        _lastCommandLineInputPoint = null;
        _dynamicInputStep = null;
        _objectSnap.Clear();
        StepInputError = "";
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private EntityId? PickTransformEntity(CadPointD world)
    {
        var document = CadEditor.Document;
        var tolerance = 8 / Math.Max(InteractionZoom, 1e-9);
        var bounds = CadRectD.FromCenter(world, tolerance * 2, tolerance * 2);
        return _entityBoundsQuery(CadEditor.ActiveOwnerBlockId, bounds)
            .Select(document.GetEntity)
            .Where(e => !e.IsErased && CanSelectEntity(e) && CanTransformEntity(CadCanvasToolMode, e))
            .OrderByDescending(e => document.DocumentSettings.LayerDrawingPriority.GetPriority(e.LayerId))
            .ThenByDescending(e => e.ZIndex)
            .ThenByDescending(e => document.GetEntityInsertionIndex(e.Id))
            .FirstOrDefault(e => Direct2dCad.HitTesting.CadEntityHitTester.HitTestEdge(document, e, world, tolerance, CreateHitTestOptions(), out _))?.Id;
    }

    private double ComputeTransformScaleReference(CadPointD pivot)
    {
        var document = CadEditor.Document;
        var union = CadRectD.Empty;
        foreach (var id in _transformTargets)
        {
            if (document.TryGetEntity(id, out var entity) && entity is { IsErased: false } && !entity.Bounds.IsEmpty)
                union = union.IsEmpty ? entity.Bounds : union.Union(entity.Bounds);
        }
        if (union.IsEmpty)
            return 10;
        var halfDiagonal = 0.5 * Math.Sqrt(union.Width * union.Width + union.Height * union.Height);
        return Math.Max(Math.Max(union.Center.DistanceTo(pivot), halfDiagonal), 10);
    }

    private double ResolveScaleFactorFromPoint(CadPointD pivot, CadPointD point)
    {
        var distance = point.DistanceTo(pivot);
        return distance / Math.Max(_transformScaleReference, 1e-6);
    }

    private double ResolveCurrentTransformAngleDegrees(CadPointD pointer)
    {
        if (DynamicInputFields.FirstOrDefault(f => f.Key == "Angle" && f.IsLocked) is { } locked &&
            double.TryParse(locked.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) &&
            double.IsFinite(typed))
        {
            return typed;
        }
        if (_transformBasePoint is not { } pivot)
            return 0;
        var delta = pointer - pivot;
        return delta.Length > CadGeometryTolerance.Absolute
            ? (Math.Atan2(delta.Y, delta.X) * 180.0 / Math.PI + 360.0) % 360.0
            : 0;
    }

    private double ResolveCurrentTransformScaleFactor(CadPointD pointer)
    {
        if (DynamicInputFields.FirstOrDefault(f => f.Key == "Scale" && f.IsLocked) is { } locked &&
            double.TryParse(locked.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) &&
            double.IsFinite(typed) && typed > 0)
        {
            return typed;
        }
        if (_transformBasePoint is not { } pivot)
            return 1;
        return Math.Max(ResolveScaleFactorFromPoint(pivot, pointer), 1e-4);
    }

    private void AddTransformPreview(List<CadTransientItem> items, CadPointD pointer)
    {
        if (!IsTransformTool)
            return;

        foreach (var id in _transformTargets)
            items.Add(new CadTransientEntityReference(id, default, EditSourceStyle, UseSourceAppearance: false));

        if (!_transformReady)
        {
            if (_currentMousePoint is not null && PickTransformEntity(ScreenToWorld(_currentMousePoint.Value)) is { } hovered)
                items.Add(new CadTransientEntityReference(hovered, default, EditSourceStyle, UseSourceAppearance: false));
            return;
        }

        if (_transformBasePoint is not { } pivot)
            return;

        AddEditPointMarker(items, pivot);
        items.Add(new CadTransientLine(pivot, pointer, CadTransientStyle.Construction));

        if (_transformTargets.Count == 0)
            return;

        CadMatrixD matrix;
        switch (CadCanvasToolMode)
        {
            case CadCanvasToolMode.Move:
            case CadCanvasToolMode.Copy:
                matrix = CadMatrixD.CreateTranslation(pointer - pivot);
                break;
            case CadCanvasToolMode.Rotate:
                var angle = ResolveCurrentTransformAngleDegrees(pointer) * Math.PI / 180.0;
                matrix = CadMatrixD.CreateRotation(angle, pivot);
                break;
            case CadCanvasToolMode.Scale:
                var factor = ResolveCurrentTransformScaleFactor(pointer);
                if (!double.IsFinite(factor) || factor <= 1e-6)
                    return;
                matrix = CadMatrixD.CreateScale(factor, factor, pivot);
                break;
            case CadCanvasToolMode.Mirror:
                var delta = pointer - pivot;
                if (delta.Length <= CadGeometryTolerance.Absolute)
                    return;
                var mirrorAngle = Math.Atan2(delta.Y, delta.X);
                items.Add(new CadTransientLine(pivot, pointer, EditSourceStyle));
                matrix = CreateMirrorMatrix(pivot, mirrorAngle);
                break;
            default:
                return;
        }

        var children = new CadTransientItem[_transformTargets.Count];
        for (var i = 0; i < _transformTargets.Count; i++)
            children[i] = new CadTransientEntityReference(_transformTargets[i], default, EditResultStyle, UseSourceAppearance: false);
        items.Add(new CadTransientGroup(children, matrix));
    }

    internal static CadMatrixD CreateMirrorMatrix(CadPointD axisPoint, double axisAngleRadians)
    {
        return CadMatrixD.CreateTranslation(-axisPoint.X, -axisPoint.Y) *
               CadMatrixD.CreateRotation(-axisAngleRadians) *
               CadMatrixD.CreateScale(1, -1) *
               CadMatrixD.CreateRotation(axisAngleRadians) *
               CadMatrixD.CreateTranslation(axisPoint.X, axisPoint.Y);
    }
}
