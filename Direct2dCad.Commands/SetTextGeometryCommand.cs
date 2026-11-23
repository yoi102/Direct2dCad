using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class SetTextGeometryCommand : ICadCommand
{
    private readonly EntityId _entityId;
    private readonly CadPointD _position;
    private readonly double _height;
    private readonly double _rotationRadians;
    private CadPointD? _previousPosition;
    private double? _previousHeight;
    private double? _previousRotationRadians;
    // SetHeight throws away the renderer's measured text bounds; undo puts them back.
    private CadRectD? _previousMeasuredLocalBounds;

    public string Name => "Set Text Geometry";

    public SetTextGeometryCommand(
        EntityId entityId,
        CadPointD position,
        double height,
        double rotationRadians)
    {
        _entityId = entityId;
        _position = position;
        _height = height;
        _rotationRadians = rotationRadians;
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityId);
        var text = GetText(document);
        // Check every value before changing anything, so a bad height or rotation cannot
        // leave the text moved with no history entry to undo it.
        Validate(_position, _height, _rotationRadians);
        _previousPosition = text.Position;
        _previousHeight = text.Height;
        _previousRotationRadians = text.RotationRadians;
        _previousMeasuredLocalBounds = text.RequiresBoundsMeasurement ? null : text.LocalBounds;
        Apply(text, _position, _height, _rotationRadians);
        return CadDocumentChangeSet.ForEntity(
            _entityId,
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_previousPosition is null || _previousHeight is null || _previousRotationRadians is null)
            return CadDocumentChangeSet.Empty;

        var text = GetText(document);
        Apply(text, _previousPosition.Value, _previousHeight.Value, _previousRotationRadians.Value);
        if (_previousMeasuredLocalBounds is { } bounds)
            text.SetLocalBounds(bounds);
        return CadDocumentChangeSet.ForEntity(
            _entityId,
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation);
    }

    private static void Validate(CadPointD position, double height, double rotationRadians)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y))
            throw new ArgumentOutOfRangeException(nameof(position), "Text position must be finite.");
        if (!double.IsFinite(height) || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "Text height must be finite and greater than zero.");
        if (!double.IsFinite(rotationRadians))
            throw new ArgumentOutOfRangeException(nameof(rotationRadians), "Text rotation must be finite.");
    }

    private static void Apply(CadText text, CadPointD position, double height, double rotationRadians)
    {
        text.SetPosition(position);
        // Changing only position or rotation keeps the measured bounds, which do not depend on them.
        if (!height.Equals(text.Height))
            text.SetHeight(height);
        text.SetRotation(rotationRadians);
    }

    private CadText GetText(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.GetEntity(_entityId) is CadText text
            ? text
            : throw new InvalidOperationException($"Entity is not text: {_entityId}");
    }
}
