using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadShapeText : CadEntity, ICadGraphicStyledEntity
{
    public const double DefaultInvertedMarginFactor = CadText.DefaultInvertedMarginFactor;
    private IReadOnlyList<CadStrokeTextSegment>? _strokeSegments;
    private CadRectD _textBounds;

    public string Text { get; private set; }
    public CadPointD Position { get; private set; }
    public double Height { get; private set; }
    public double RotationRadians { get; private set; }
    public double WidthFactor { get; private set; }
    public double CharacterSpacingFactor { get; private set; }
    public double ObliqueAngleRadians { get; private set; }
    public StyleId? GraphicStyleId { get; private set; }
    public bool IsInverted { get; private set; }
    public double InvertedMarginFactor { get; private set; }
    public CadShapeFontId ShapeFontId { get; private set; }

    public CadRectD TextBounds => _textBounds;
    public CadRectD InvertedBackgroundBounds => TextBounds.Inflate(GetInvertedMargin());

    public override CadRectD Bounds => IsInverted ? InvertedBackgroundBounds : TextBounds;

    internal CadShapeText(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        string text,
        CadPointD position,
        double height,
        double rotationRadians = 0,
        double widthFactor = CadStrokeFont.DefaultWidthFactor,
        double characterSpacingFactor = CadStrokeFont.DefaultCharacterSpacingFactor,
        double obliqueAngleRadians = CadStrokeFont.DefaultObliqueAngleRadians,
        string name = "",
        bool isInverted = false,
        double invertedMarginFactor = DefaultInvertedMarginFactor,
        CadShapeFontId shapeFontId = default)
        : base(id, layerId, ownerBlockId, name)
    {
        Text = text ?? string.Empty;
        Position = position;
        Height = GuardPositive(height, nameof(height));
        RotationRadians = GuardFinite(rotationRadians, nameof(rotationRadians));
        WidthFactor = GuardPositive(widthFactor, nameof(widthFactor));
        CharacterSpacingFactor = GuardNonNegative(characterSpacingFactor, nameof(characterSpacingFactor));
        ObliqueAngleRadians = GuardFinite(obliqueAngleRadians, nameof(obliqueAngleRadians));
        IsInverted = isInverted;
        InvertedMarginFactor = GuardNonNegative(invertedMarginFactor, nameof(invertedMarginFactor));
        ShapeFontId = CadShapeFontRegistry.GetOrDefault(shapeFontId).Id;
        RebuildDerivedGeometry();
    }

    public IReadOnlyList<CadStrokeTextSegment> CreateStrokeSegments()
    {
        return _strokeSegments ??= CadStrokeFont.CreateSegments(
            Text,
            Position,
            Height,
            WidthFactor,
            CharacterSpacingFactor,
            ObliqueAngleRadians,
            RotationRadians,
            ShapeFontId);
    }

    internal void SetText(string text)
    {
        Text = text ?? string.Empty;
        RebuildDerivedGeometry();
    }

    internal void SetPosition(CadPointD position)
    {
        Position = position;
        RebuildDerivedGeometry();
    }

    internal void SetHeight(double height)
    {
        Height = GuardPositive(height, nameof(height));
        RebuildDerivedGeometry();
    }

    internal void SetRotation(double rotationRadians)
    {
        RotationRadians = GuardFinite(rotationRadians, nameof(rotationRadians));
        RebuildDerivedGeometry();
    }

    internal void SetWidthFactor(double widthFactor)
    {
        WidthFactor = GuardPositive(widthFactor, nameof(widthFactor));
        RebuildDerivedGeometry();
    }

    internal void SetCharacterSpacingFactor(double characterSpacingFactor)
    {
        CharacterSpacingFactor = GuardNonNegative(characterSpacingFactor, nameof(characterSpacingFactor));
        RebuildDerivedGeometry();
    }

    internal void SetObliqueAngle(double obliqueAngleRadians)
    {
        ObliqueAngleRadians = GuardFinite(obliqueAngleRadians, nameof(obliqueAngleRadians));
        RebuildDerivedGeometry();
    }

    internal void SetInverted(bool isInverted) => IsInverted = isInverted;

    internal void SetShapeFont(CadShapeFontId shapeFontId)
    {
        ShapeFontId = CadShapeFontRegistry.GetOrDefault(shapeFontId).Id;
        RebuildDerivedGeometry();
    }

    internal void SetInvertedMarginFactor(double invertedMarginFactor)
    {
        InvertedMarginFactor = GuardNonNegative(invertedMarginFactor, nameof(invertedMarginFactor));
    }

    public double GetInvertedMargin()
    {
        return Height * InvertedMarginFactor;
    }

    internal void SetGeometry(
        CadPointD position,
        double height,
        double rotationRadians,
        double widthFactor,
        double characterSpacingFactor,
        double obliqueAngleRadians)
    {
        // Validate before assigning so a rejected value leaves the text unchanged.
        var checkedHeight = GuardPositive(height, nameof(height));
        var checkedRotation = GuardFinite(rotationRadians, nameof(rotationRadians));
        var checkedWidth = GuardPositive(widthFactor, nameof(widthFactor));
        var checkedSpacing = GuardNonNegative(characterSpacingFactor, nameof(characterSpacingFactor));
        var checkedOblique = GuardFinite(obliqueAngleRadians, nameof(obliqueAngleRadians));
        Position = position;
        Height = checkedHeight;
        RotationRadians = checkedRotation;
        WidthFactor = checkedWidth;
        CharacterSpacingFactor = checkedSpacing;
        ObliqueAngleRadians = checkedOblique;
        RebuildDerivedGeometry();
    }

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);

    private void RebuildDerivedGeometry()
    {
        _strokeSegments = CadStrokeFont.CreateSegments(
            Text,
            Position,
            Height,
            WidthFactor,
            CharacterSpacingFactor,
            ObliqueAngleRadians,
            RotationRadians,
            ShapeFontId);

        var bounds = CadRectD.Empty;
        foreach (var segment in _strokeSegments)
        {
            bounds = bounds
                .ExpandToInclude(segment.Start)
                .ExpandToInclude(segment.End);
        }

        _textBounds = bounds.IsEmpty
            ? CadRectD.FromCenter(Position, Height, Height)
            : bounds;
    }

    private static double GuardPositive(double value, string paramName)
    {
        return value <= 0 || double.IsNaN(value) || double.IsInfinity(value)
            ? throw new ArgumentOutOfRangeException(paramName)
            : value;
    }

    private static double GuardNonNegative(double value, string paramName)
    {
        return value < 0 || double.IsNaN(value) || double.IsInfinity(value)
            ? throw new ArgumentOutOfRangeException(paramName)
            : value;
    }

    private static double GuardFinite(double value, string paramName)
    {
        return double.IsNaN(value) || double.IsInfinity(value)
            ? throw new ArgumentOutOfRangeException(paramName)
            : value;
    }
}
