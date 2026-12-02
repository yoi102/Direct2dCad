using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// Where a block reference puts a point of its definition: rotate(scale(p - base)) + position, as the screen renderer
/// draws it (Direct2DBlockReferenceRenderer.CreateWorldTransform). Holds the scale and turn explode applies, which
/// skips a scale within 1e-9 of 1 and a turn within 1e-12 of 0.
/// </summary>
internal readonly record struct CadBlockPlacement(
    CadPointD BasePoint,
    CadPointD Position,
    double RotationRadians,
    double ScaleX,
    double ScaleY)
{
    public static CadBlockPlacement Of(CadBlockDefinition definition, CadBlockReference reference)
    {
        var scale = Math.Abs(reference.ScaleX);
        if (Math.Abs(scale - 1.0) <= 1e-9)
            scale = 1.0;
        var rotation = Math.Abs(reference.RotationRadians) > 1e-12 ? reference.RotationRadians : 0.0;
        return new CadBlockPlacement(
            definition.BasePoint,
            reference.Position,
            rotation,
            reference.ScaleX < 0 ? -scale : scale,
            reference.ScaleY < 0 ? -scale : scale);
    }

    public bool IsMirrored => (ScaleX < 0) != (ScaleY < 0);

    public double UniformScale => Math.Abs(ScaleX);

    /// <summary>True when the reference only moves its content, which carries every fill along unchanged.</summary>
    public bool OnlyMoves => RotationRadians == 0 && ScaleX == 1 && ScaleY == 1;

    public CadVectorD MapVector(CadVectorD vector)
    {
        var x = vector.X * ScaleX;
        var y = vector.Y * ScaleY;
        var cosine = Math.Cos(RotationRadians);
        var sine = Math.Sin(RotationRadians);
        return new CadVectorD(x * cosine - y * sine, x * sine + y * cosine);
    }

    public CadPointD MapPoint(CadPointD point) => Position + MapVector(point - BasePoint);
}

/// <summary>
/// The frame a fill is drawn in: the entity's own turn about a centre, and the unturned bounds whose top-left corner
/// anchors a hatch (Direct2DEntityRenderer.TryGetGeometryRotation, Direct2DHatchRenderer.ResolveOrigin).
/// </summary>
internal readonly record struct CadFillFrame(StyleId FillStyleId, double RotationRadians, CadPointD Center, CadRectD Bounds)
{
    public static CadFillFrame Of(CadEntity entity, StyleId fillStyleId) => entity switch
    {
        CadEllipse ellipse => new(fillStyleId, ellipse.RotationRadians, ellipse.Center,
            CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2)),
        CadRectangle rectangle => new(fillStyleId, rectangle.RotationRadians, rectangle.FrameBounds.Center, rectangle.FrameBounds),
        CadCircle circle => new(fillStyleId, 0, circle.Center, CadRectD.FromCenter(circle.Center, circle.Radius * 2, circle.Radius * 2)),
        _ => new(fillStyleId, 0, entity.Bounds.Center, entity.Bounds)
    };

    public CadPointD ToWorld(CadPointD framePoint) => RotateAbout(framePoint, Center, RotationRadians);

    public CadPointD ToFrame(CadPointD worldPoint) => RotateAbout(worldPoint, Center, -RotationRadians);

    private static CadPointD RotateAbout(CadPointD point, CadPointD center, double angle) =>
        angle == 0 ? point : center + Rotate(point - center, angle);

    internal static CadVectorD Rotate(CadVectorD vector, double angle)
    {
        var cosine = Math.Cos(angle);
        var sine = Math.Sin(angle);
        return new CadVectorD(vector.X * cosine - vector.Y * sine, vector.X * sine + vector.Y * cosine);
    }
}

/// <summary>
/// Gives the entities exploded out of a block reference the look the block drew them with: the colour a ByBlock child
/// took from the reference (Direct2DBlockReferenceStyleResolver) and fills turned, scaled and mirrored with the
/// reference. Styles and hatch patterns it has to add are recorded, so the command removes them on undo and adds the
/// same instances back on redo.
/// </summary>
internal sealed class ExplodeBlockAppearance(
    CadDocument document,
    List<CadStyle> createdStyles,
    List<CadHatchPatternDefinition> createdHatchPatterns)
{
    private const double Tolerance = 1e-9;
    private readonly Dictionary<(CadColor Color, CadLineWeight Weight, LineTypeId LineType), StyleId> _graphicStyles = [];
    private readonly Dictionary<HatchPatternId, HatchPatternId> _mirroredPatterns = [];

    /// <summary>The graphic style the renderer drew the child with: its own, else its layer's default.</summary>
    public CadGraphicStyle? ResolveDrawnGraphicStyle(CadEntity child)
    {
        var styleId = child.GetGraphicStyleId() ??
                      (document.TryGetLayer(child.LayerId, out var layer) ? layer?.DefaultGraphicStyleId : null);
        return styleId is { } id && document.TryGetStyle(id, out var style) ? style as CadGraphicStyle : null;
    }

    /// <summary>
    /// A ByBlock child is drawn in its reference's colour (an explicit reference's style colour, else the colour of
    /// the reference's layer) with its own line weight and line type. Outside the block ByBlock means the child's own
    /// layer colour, so the child gets that colour explicitly, or ByLayer when it sits on the reference's layer.
    /// </summary>
    /// <param name="drawnStyle">The style the child was drawn with inside the block, read before it changed layer.</param>
    public void ResolveByBlockColor(CadBlockReference reference, CadEntity child, CadGraphicStyle? drawnStyle)
    {
        if (child.ColorSource != CadColorSource.ByBlock)
            return;

        // Inside another block a ByBlock reference hands on the colour of whatever references that block, and a
        // ByBlock child in the same place takes that same colour.
        if (reference.ColorSource == CadColorSource.ByBlock &&
            document.TryGetBlock(reference.OwnerBlockId, out var owner) && owner is { IsSystem: false })
        {
            return;
        }

        if (child is not ICadGraphicStyledEntity)
        {
            child.SetColorSource(CadColorSource.ByLayer);
            return;
        }

        if (reference.ColorSource == CadColorSource.Explicit &&
            reference.GraphicStyleId is { } referenceStyleId &&
            document.TryGetStyle(referenceStyleId, out var style) &&
            style is CadGraphicStyle referenceStyle)
        {
            SetExplicitColor(child, referenceStyle.StrokeColor, drawnStyle, referenceStyle);
            return;
        }

        if (child.LayerId.Equals(reference.LayerId) || !document.TryGetLayer(reference.LayerId, out var referenceLayer) ||
            referenceLayer is null)
        {
            child.SetColorSource(CadColorSource.ByLayer);
            return;
        }

        SetExplicitColor(child, ResolveLayerStrokeColor(referenceLayer), drawnStyle, preferred: null);
    }

    /// <summary>Where the child's hatch or linear gradient is anchored before the reference's transform moves it.</summary>
    public CadFillFrame? CaptureFill(CadEntity child)
    {
        if (child.GetFillStyleId() is not { } fillStyleId ||
            !document.TryGetStyle(fillStyleId, out var style) ||
            style is not (CadHatchFillStyle or CadGradientFillStyle { IsSolid: false, GradientKind: CadGradientKind.Linear }))
        {
            return null;
        }

        return CadFillFrame.Of(child, fillStyleId);
    }

    /// <summary>
    /// The block drew the child's fill under its transform: turned, scaled and, on one axis, mirrored. Gives the
    /// exploded child a fill style (an existing equal one, or a new one) that draws the same in world space.
    /// </summary>
    public void TransformFill(CadEntity child, CadFillFrame before, CadBlockPlacement placement)
    {
        if (placement.OnlyMoves || !document.TryGetStyle(before.FillStyleId, out var style))
            return;

        var after = CadFillFrame.Of(child, before.FillStyleId);
        // A direction of the old fill frame, carried through the reference into the exploded child's fill frame.
        CadVectorD Carry(double angle) => CadFillFrame.Rotate(
            placement.MapVector(CadFillFrame.Rotate(new CadVectorD(Math.Cos(angle), Math.Sin(angle)), before.RotationRadians)),
            -after.RotationRadians);

        var replacement = style switch
        {
            CadHatchFillStyle hatch => TransformHatch(hatch, Carry(hatch.HatchAngle), before, after, placement),
            CadGradientFillStyle gradient => TransformGradient(gradient, Carry(gradient.GradientAngle)),
            _ => null
        };
        if (replacement is { } styleId && styleId != before.FillStyleId)
            child.SetFillStyleId(styleId);
    }

    private StyleId? TransformHatch(
        CadHatchFillStyle hatch,
        CadVectorD direction,
        CadFillFrame before,
        CadFillFrame after,
        CadBlockPlacement placement)
    {
        var angle = Math.Atan2(direction.Y, direction.X);
        var patternId = hatch.PatternId;
        if (placement.IsMirrored)
        {
            // A mirror is a turn plus a reflection of the pattern itself. Solid line families that the reflection
            // only turns (single families, grids, cross hatches through the origin) keep their pattern.
            if (!document.TryGetHatchPattern(patternId, out var pattern) || pattern is null)
                return null;
            if (TryGetMirrorTurn(pattern.Lines, out var turn))
                angle += turn;
            else
                patternId = GetMirroredPattern(pattern);
        }

        // The pattern starts at the fill frame's top-left bounds corner plus the style's origin; that point moves
        // with the reference and is measured again from the exploded child's own corner.
        var anchor = placement.MapPoint(before.ToWorld(new CadPointD(
            before.Bounds.MinX + hatch.HatchOrigin.X,
            before.Bounds.MaxY + hatch.HatchOrigin.Y)));
        var anchorInFrame = after.ToFrame(anchor);
        var origin = new CadPointD(anchorInFrame.X - after.Bounds.MinX, anchorInFrame.Y - after.Bounds.MaxY);
        var scale = hatch.HatchScale * placement.UniformScale;
        angle = NormalizeRadians(angle);

        bool Matches(CadHatchFillStyle candidate) =>
            candidate.PatternId == patternId &&
            candidate.ForegroundColor == hatch.ForegroundColor &&
            candidate.IsAnnotative == hatch.IsAnnotative &&
            Near(candidate.HatchScale, scale) &&
            NearAngle(candidate.HatchAngle, angle) &&
            Near(candidate.HatchOrigin.X, origin.X) &&
            Near(candidate.HatchOrigin.Y, origin.Y);

        if (Matches(hatch))
            return hatch.Id;
        var existing = document.Styles.Values.OfType<CadHatchFillStyle>().Where(Matches).MinBy(candidate => candidate.Id.Value);
        if (existing is not null)
            return existing.Id;

        return Track(document.CreateHatchFillStyle(
            UniqueStyleName(hatch.Name),
            patternId,
            hatch.ForegroundColor,
            scale,
            angle,
            origin,
            hatch.IsAnnotative));
    }

    private StyleId? TransformGradient(CadGradientFillStyle gradient, CadVectorD direction)
    {
        var angle = NormalizeRadians(Math.Atan2(direction.Y, direction.X));

        bool Matches(CadGradientFillStyle candidate) =>
            candidate.GradientKind == gradient.GradientKind &&
            candidate.Stops.SequenceEqual(gradient.Stops) &&
            candidate.GradientScale.Equals(gradient.GradientScale) &&
            candidate.GradientOrigin == gradient.GradientOrigin &&
            candidate.IsCentered == gradient.IsCentered &&
            NearAngle(candidate.GradientAngle, angle);

        if (Matches(gradient))
            return gradient.Id;
        var existing = document.Styles.Values.OfType<CadGradientFillStyle>().Where(Matches).MinBy(candidate => candidate.Id.Value);
        if (existing is not null)
            return existing.Id;

        return Track(document.CreateGradientFillStyle(
            UniqueStyleName(gradient.Name),
            gradient.GradientKind,
            gradient.Stops,
            angle,
            gradient.GradientScale,
            gradient.GradientOrigin,
            gradient.IsCentered));
    }

    private void SetExplicitColor(CadEntity child, CadColor color, CadGraphicStyle? drawnStyle, CadGraphicStyle? preferred)
    {
        // Only the colour came from the reference: the weight and line type stay those the child was drawn with.
        var weight = drawnStyle?.LineWeight ?? CadLineWeight.ByLayer;
        var lineType = drawnStyle?.LineTypeId ?? LineTypeId.Continuous;
        child.SetGraphicStyleId(FindOrCreateGraphicStyle(color, weight, lineType, drawnStyle, preferred));
        child.SetColorSource(CadColorSource.Explicit);
    }

    private StyleId FindOrCreateGraphicStyle(
        CadColor color,
        CadLineWeight weight,
        LineTypeId lineType,
        CadGraphicStyle? drawnStyle,
        CadGraphicStyle? preferred)
    {
        bool Matches(CadGraphicStyle candidate) =>
            candidate.StrokeColor == color && candidate.LineWeight == weight && candidate.LineTypeId == lineType;

        var key = (color, weight, lineType);
        if (drawnStyle is not null && Matches(drawnStyle))
            return drawnStyle.Id;
        if (preferred is not null && Matches(preferred))
            return preferred.Id;
        if (_graphicStyles.TryGetValue(key, out var cached) && document.Styles.ContainsKey(cached))
            return cached;

        var styleId = document.Styles.Values.OfType<CadGraphicStyle>().Where(Matches).MinBy(candidate => candidate.Id.Value)?.Id ??
                      Track(document.CreateGraphicStyle(
                          UniqueStyleName($"Entity stroke {color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}"),
                          color,
                          weight,
                          lineType));
        _graphicStyles[key] = styleId;
        return styleId;
    }

    private HatchPatternId GetMirroredPattern(CadHatchPatternDefinition pattern)
    {
        if (_mirroredPatterns.TryGetValue(pattern.Id, out var cached) && document.HatchPatterns.ContainsKey(cached))
            return cached;

        // Reflected across the pattern's x axis; the dashes keep their order along the reflected direction.
        var lines = pattern.Lines.Select(line => new CadHatchLineDefinition(
                NormalizeDegrees(-line.Angle),
                new CadPointD(line.Origin.X, Negate(line.Origin.Y)),
                new CadVectorD(line.Offset.X, Negate(line.Offset.Y)),
                line.DashPattern))
            .ToArray();
        var patternId = document.HatchPatterns.Values
                            .Where(candidate => candidate.Lines.SequenceEqual(lines))
                            .MinBy(candidate => candidate.Id.Value)?.Id ??
                        CreateHatchPattern(pattern, lines);
        _mirroredPatterns[pattern.Id] = patternId;
        return patternId;
    }

    private HatchPatternId CreateHatchPattern(CadHatchPatternDefinition source, CadHatchLineDefinition[] lines)
    {
        var name = UniqueName($"{source.Name} mirrored", candidate => document.HatchPatterns.Values.Any(pattern =>
            string.Equals(pattern.Name, candidate, StringComparison.OrdinalIgnoreCase)));
        var patternId = document.CreateHatchPattern(name, lines, source.Description);
        createdHatchPatterns.Add(document.GetHatchPattern(patternId));
        return patternId;
    }

    /// <summary>
    /// True when reflecting the pattern across its x axis gives the same lines as turning it, by the returned angle.
    /// Only solid families are compared, as sets of parallel lines: direction, spacing and where they cross a normal.
    /// </summary>
    internal static bool TryGetMirrorTurn(IReadOnlyList<CadHatchLineDefinition> lines, out double turnRadians)
    {
        turnRadians = 0;
        if (lines.Count == 0 || lines.Any(line => !line.IsSolidLine))
            return false;

        foreach (var turnDegrees in new[] { -2 * lines[0].Angle, 180 - 2 * lines[0].Angle })
        {
            if (lines.All(line => SameSolidFamily(Turn(line, turnDegrees), Reflect(line))))
            {
                turnRadians = turnDegrees * Math.PI / 180;
                return true;
            }
        }

        return false;
    }

    private static LineFamily Turn(CadHatchLineDefinition line, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new LineFamily(
            line.Angle + degrees,
            CadFillFrame.Rotate(line.Origin - CadPointD.Origin, radians),
            CadFillFrame.Rotate(line.Offset, radians));
    }

    private static LineFamily Reflect(CadHatchLineDefinition line) =>
        new(-line.Angle, new CadVectorD(line.Origin.X, -line.Origin.Y), new CadVectorD(line.Offset.X, -line.Offset.Y));

    private static bool SameSolidFamily(LineFamily first, LineFamily second)
    {
        var difference = PositiveModulo(first.AngleDegrees - second.AngleDegrees, 180);
        if (Math.Min(difference, 180 - difference) > Tolerance)
            return false;

        // Parallel families share a normal (up to sign); each is the set of lines whose normal coordinate is
        // origin + k * spacing.
        var radians = first.AngleDegrees * Math.PI / 180;
        var normal = new CadVectorD(-Math.Sin(radians), Math.Cos(radians));
        var spacing = Math.Abs(first.Offset.Dot(normal));
        var tolerance = Tolerance * Math.Max(1, spacing);
        if (spacing <= Tolerance || Math.Abs(spacing - Math.Abs(second.Offset.Dot(normal))) > tolerance)
            return false;
        var phase = PositiveModulo(first.Origin.Dot(normal) - second.Origin.Dot(normal), spacing);
        return Math.Min(phase, spacing - phase) <= tolerance;
    }

    // As Direct2DBlockReferenceStyleResolver.ResolveLayerStrokeColor: the layer's default style colour, else its colour.
    private CadColor ResolveLayerStrokeColor(CadLayer layer) =>
        layer.DefaultGraphicStyleId is { } styleId && document.TryGetStyle(styleId, out var style) && style is CadGraphicStyle graphic
            ? graphic.StrokeColor
            : layer.Color;

    private StyleId Track(StyleId styleId)
    {
        createdStyles.Add(document.Styles[styleId]);
        return styleId;
    }

    private string UniqueStyleName(string baseName) =>
        UniqueName(string.IsNullOrWhiteSpace(baseName) ? "Exploded style" : baseName.Trim(), candidate =>
            document.Styles.Values.Any(style => string.Equals(style.Name, candidate, StringComparison.OrdinalIgnoreCase)));

    private static string UniqueName(string baseName, Func<string, bool> exists)
    {
        if (!exists(baseName))
            return baseName;
        for (var index = 2; ; index++)
        {
            var name = $"{baseName} {index}";
            if (!exists(name))
                return name;
        }
    }

    private static bool Near(double first, double second) =>
        Math.Abs(first - second) <= Tolerance * Math.Max(1, Math.Max(Math.Abs(first), Math.Abs(second)));

    private static bool NearAngle(double first, double second) =>
        Math.Abs(Math.IEEERemainder(first - second, Math.PI * 2)) <= Tolerance;

    private static double NormalizeRadians(double angle)
    {
        var normalized = PositiveModulo(angle, Math.PI * 2);
        return normalized >= Math.PI * 2 - Tolerance ? 0 : normalized;
    }

    private static double NormalizeDegrees(double angle)
    {
        var normalized = PositiveModulo(angle, 360);
        return normalized == 0 || normalized >= 360 ? 0 : normalized;
    }

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result + 0.0;
    }

    private static double Negate(double value) => value == 0 ? 0 : -value;

    private readonly record struct LineFamily(double AngleDegrees, CadVectorD Origin, CadVectorD Offset);
}
